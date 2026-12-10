// gui-helper: Win32 input/capture backend for the DSH GUI tool plugin.
//
// Two modes:
//   gui-helper.exe serve   -- long-lived worker: one command per stdin line, one
//                             JSON reply per stdout line. Removes the per-action
//                             process start-up cost, so actions feel instant.
//   gui-helper.exe <args>  -- one command line, for debugging.
//
// Command lines are `name arg arg ...`; every string argument is base64 so that
// spaces, Chinese paths and quotes never need escaping.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

static class GuiHelper
{
    // ---------------------------------------------------------------- P/Invoke
    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    public struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public uint type; public INPUTUNION u; }

    const int INPUT_KEYBOARD = 1;
    const uint KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;
    const uint MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004;
    const uint MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010;
    const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040;
    const uint MOUSEEVENTF_WHEEL = 0x0800;

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, int dx, int dy, int data, IntPtr extra);
    [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    delegate bool EnumProc(IntPtr h, IntPtr p);

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    // ---------------------------------------------------------------- helpers
    static string J(string s)
    {
        if (s == null) return "null";
        var b = new StringBuilder("\"");
        foreach (char c in s)
        {
            switch (c)
            {
                case '\\': b.Append("\\\\"); break;
                case '"': b.Append("\\\""); break;
                case '\n': b.Append("\\n"); break;
                case '\r': b.Append("\\r"); break;
                case '\t': b.Append("\\t"); break;
                default:
                    if (c < 0x20) b.Append("\\u").Append(((int)c).ToString("x4"));
                    else b.Append(c);
                    break;
            }
        }
        return b.Append('"').ToString();
    }

    static string B64(string s) { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }

    static int IntAt(string[] a, int i, int fallback)
    {
        if (i >= a.Length) return fallback;
        int v;
        if (int.TryParse(a[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
        // Never fall back silently: a typo must not turn into a click at (0,0).
        throw new Exception("argument " + i + " is not an integer: '" + a[i] + "'");
    }

    static int ReqInt(string[] a, int i, string name)
    {
        if (i >= a.Length) throw new Exception(a[0] + " needs " + name);
        return IntAt(a, i, 0);
    }

    // Stamped into dwExtraInfo of every input this helper injects, so the overlay
    // can tell the agent's own Escape (closing a dialog) from the user's.
    // Keep in sync with Native.AgentInputTag in overlay.cs.
    static readonly IntPtr AgentTag = new IntPtr(0x44534847);   // "DSHG"

    // ---------------------------------------------------------------- entry
    static int Main(string[] argv)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        try { SetProcessDPIAware(); } catch { }

        if (argv.Length > 0 && argv[0].Equals("serve", StringComparison.OrdinalIgnoreCase))
        {
            using (var stdin = new System.IO.StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
            {
                var stdout = Console.OpenStandardOutput();
                string line;
                while ((line = stdin.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0) continue;
                    if (line == "quit") break;
                    string reply = Dispatch(line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
                    var bytes = new UTF8Encoding(false).GetBytes(reply + "\n");
                    stdout.Write(bytes, 0, bytes.Length);
                    stdout.Flush();
                }
            }
            return 0;
        }
        Console.WriteLine(Dispatch(string.Join(" ", argv).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)));
        return 0;
    }

    static string Ok(string body) { return "{\"ok\":true" + (body.Length > 0 ? "," + body : "") + "}"; }
    static string Fail(string msg) { return "{\"ok\":false,\"error\":" + J(msg) + "}"; }

    static string Dispatch(string[] a)
    {
        if (a.Length == 0) return Fail("no command");
        try
        {
            switch (a[0].ToLowerInvariant())
            {
                case "screen": return Screen();
                case "windows": return Windows(a);
                case "focus": return Focus(a);
                case "screenshot": return Screenshot(a);
                case "move": return Move(a);
                case "click": return Click(a);
                case "drag": return Drag(a);
                case "scroll": return Scroll(a);
                case "type": return TypeText(a);
                case "key": return Key(a);
                case "ping": return Ok("\"pong\":1");
                default: return Fail("unknown command: " + a[0]);
            }
        }
        catch (Exception e) { return Fail(e.GetType().Name + ": " + e.Message); }
    }

    // ---------------------------------------------------------------- easing
    /// Wedge/sigmoid curve: starts slow, accelerates in the middle, lands slow.
    static double EaseInOutCubic(double t)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;
        return t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
    }

    /// Glide the pointer along the curve; steps ~125 Hz so the motion reads smooth.
    static void GlideTo(int x, int y, int durationMs)
    {
        Point start;
        GetCursorPos(out start);
        int dx = x - start.X, dy = y - start.Y;
        if (durationMs <= 0 || (dx == 0 && dy == 0))
        {
            SetCursorPos(x, y);
            return;
        }
        const int stepMs = 8;
        int steps = Math.Max(1, durationMs / stepMs);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            double e = EaseInOutCubic(t);
            SetCursorPos(start.X + (int)Math.Round(dx * e), start.Y + (int)Math.Round(dy * e));
            int target = i * stepMs;
            int wait = target - (int)sw.ElapsedMilliseconds;
            if (wait > 0) Thread.Sleep(wait);
        }
        SetCursorPos(x, y);
    }

    /// Distance-aware duration: short hops stay snappy, long jumps stay readable.
    static int AutoDuration(int x1, int y1, int x2, int y2)
    {
        double dist = Math.Sqrt((double)(x2 - x1) * (x2 - x1) + (double)(y2 - y1) * (y2 - y1));
        return Math.Min(420, 90 + (int)(dist * 0.45));
    }

    static uint[] Buttons(string name)
    {
        switch ((name ?? "left").ToLowerInvariant())
        {
            case "left": return new uint[] { MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP };
            case "right": return new uint[] { MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP };
            case "middle": return new uint[] { MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP };
            default: throw new Exception("unknown button '" + name + "'");
        }
    }

    // ---------------------------------------------------------------- commands
    static string Screen()
    {
        Point p;
        GetCursorPos(out p);
        return Ok("\"w\":" + GetSystemMetrics(0) + ",\"h\":" + GetSystemMetrics(1) + ",\"x\":" + p.X + ",\"y\":" + p.Y);
    }

    static string WinJson(IntPtr h)
    {
        int len = GetWindowTextLength(h);
        var title = new StringBuilder(len + 2);
        GetWindowText(h, title, title.Capacity);
        var cls = new StringBuilder(256);
        GetClassName(h, cls, cls.Capacity);
        uint pid;
        GetWindowThreadProcessId(h, out pid);
        RECT r;
        GetWindowRect(h, out r);
        string exe = "";
        try { exe = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { }
        return "{\"hwnd\":" + h.ToInt64() + ",\"pid\":" + pid + ",\"exe\":" + J(exe)
            + ",\"title\":" + J(title.ToString()) + ",\"cls\":" + J(cls.ToString())
            + ",\"rect\":[" + r.Left + "," + r.Top + "," + (r.Right - r.Left) + "," + (r.Bottom - r.Top) + "]}";
    }

    static string Windows(string[] a)
    {
        string filter = a.Length > 1 ? B64(a[1]).ToLowerInvariant() : null;
        bool all = a.Length > 2 && a[2] == "all";
        var list = new List<string>();
        EnumWindows((h, p) =>
        {
            if (!all && !IsWindowVisible(h)) return true;
            if (GetWindowTextLength(h) == 0 && !all) return true;
            string json = WinJson(h);
            if (filter != null && !json.ToLowerInvariant().Contains(filter)) return true;
            list.Add(json);
            return true;
        }, IntPtr.Zero);
        return Ok("\"fg\":" + GetForegroundWindow().ToInt64() + ",\"n\":" + list.Count
            + ",\"windows\":[" + string.Join(",", list.ToArray()) + "]");
    }

    static IntPtr ResolveWindow(string[] a, int i)
    {
        if (i >= a.Length) return GetForegroundWindow();
        string kind = a[i].ToLowerInvariant();
        if (kind == "hwnd")
        {
            var h = new IntPtr(long.Parse(a[i + 1]));
            if (!IsWindow(h)) throw new Exception("no window with hwnd " + a[i + 1]);
            return h;
        }
        if (kind == "title")
        {
            string want = B64(a[i + 1]).ToLowerInvariant();
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, p) =>
            {
                if (!IsWindowVisible(h)) return true;
                int len = GetWindowTextLength(h);
                if (len == 0) return true;
                var sb = new StringBuilder(len + 2);
                GetWindowText(h, sb, sb.Capacity);
                if (sb.ToString().ToLowerInvariant().Contains(want)) { found = h; return false; }
                return true;
            }, IntPtr.Zero);
            if (found == IntPtr.Zero) throw new Exception("no visible window whose title contains that text");
            return found;
        }
        throw new Exception("window selector must be 'hwnd <n>' or 'title <b64>'");
    }

    static string Focus(string[] a)
    {
        IntPtr h = ResolveWindow(a, 1);
        if (IsIconic(h)) ShowWindow(h, 9);
        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
        uint ourThread = GetCurrentThreadId();
        bool attached = false;
        try
        {
            if (fgThread != ourThread) { AttachThreadInput(ourThread, fgThread, true); attached = true; }
            BringWindowToTop(h);
            SetForegroundWindow(h);
        }
        finally { if (attached) AttachThreadInput(ourThread, fgThread, false); }
        Thread.Sleep(40);
        string inner = WinJson(h);
        return Ok(inner.Substring(1, inner.Length - 2) + ",\"focused\":" + (GetForegroundWindow() == h ? "true" : "false"));
    }

    static string Screenshot(string[] a)
    {
        if (a.Length < 2) throw new Exception("screenshot needs an output path");
        string path = B64(a[1]);
        int x = 0, y = 0, w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        bool hasWindow = a.Length > 2 && (a[2] == "hwnd" || a[2] == "title");
        if (hasWindow)
        {
            IntPtr wh = ResolveWindow(a, 2);
            if (IsIconic(wh)) ShowWindow(wh, 9);
            if (GetForegroundWindow() != wh) { SetForegroundWindow(wh); Thread.Sleep(160); }
            RECT r;
            GetWindowRect(wh, out r);
            x = r.Left; y = r.Top; w = r.Right - r.Left; h = r.Bottom - r.Top;
        }
        if (w <= 0 || h <= 0) throw new Exception("empty capture area");
        // maxw <px>: downscale before saving. Screen captures are the biggest
        // token cost for the model, so shrinking them here saves real money.
        int maxw = 0;
        for (int i = 2; i < a.Length - 1; i++) if (a[i] == "maxw") maxw = IntAt(a, i + 1, 0);
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(bmp))
                g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
            int outW = w, outH = h;
            if (maxw > 0 && w > maxw) { outW = maxw; outH = (int)Math.Round(h * (double)maxw / w); }
            if (outW != w)
            {
                using (var small = new Bitmap(outW, outH, PixelFormat.Format32bppArgb))
                {
                    using (var g2 = Graphics.FromImage(small))
                    {
                        g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g2.DrawImage(bmp, 0, 0, outW, outH);
                    }
                    small.Save(path, ImageFormat.Png);
                }
            }
            else bmp.Save(path, ImageFormat.Png);
            return Ok("\"path\":" + J(path) + ",\"x\":" + x + ",\"y\":" + y
                + ",\"w\":" + outW + ",\"h\":" + outH + ",\"srcW\":" + w + ",\"srcH\":" + h);
        }
    }

    static string Move(string[] a)
    {
        int x = ReqInt(a, 1, "x"), y = ReqInt(a, 2, "y");
        Point p; GetCursorPos(out p);
        int dur = IntAt(a, 3, AutoDuration(p.X, p.Y, x, y));
        GlideTo(x, y, dur);
        GetCursorPos(out p);
        return Ok("\"x\":" + p.X + ",\"y\":" + p.Y + ",\"ms\":" + dur);
    }

    static string Click(string[] a)
    {
        int x = ReqInt(a, 1, "x"), y = ReqInt(a, 2, "y");
        string button = a.Length > 3 ? a[3] : "left";
        int count = IntAt(a, 4, 1);
        if (count < 1 || count > 10) throw new Exception("count must be 1-10");
        var b = Buttons(button);
        Point p; GetCursorPos(out p);
        int dur = IntAt(a, 5, AutoDuration(p.X, p.Y, x, y));
        GlideTo(x, y, dur);
        Thread.Sleep(12);
        for (int i = 0; i < count; i++)
        {
            mouse_event(b[0], 0, 0, 0, AgentTag);
            Thread.Sleep(18);
            mouse_event(b[1], 0, 0, 0, AgentTag);
            if (i + 1 < count) Thread.Sleep(60);
        }
        GetCursorPos(out p);
        return Ok("\"x\":" + p.X + ",\"y\":" + p.Y + ",\"count\":" + count + ",\"ms\":" + dur);
    }

    static string Drag(string[] a)
    {
        int x1 = ReqInt(a, 1, "x1"), y1 = ReqInt(a, 2, "y1"), x2 = ReqInt(a, 3, "x2"), y2 = ReqInt(a, 4, "y2");
        string button = a.Length > 5 ? a[5] : "left";
        var b = Buttons(button);
        int dur = IntAt(a, 6, AutoDuration(x1, y1, x2, y2));
        GlideTo(x1, y1, Math.Min(160, dur));
        Thread.Sleep(50);
        mouse_event(b[0], 0, 0, 0, AgentTag);
        Thread.Sleep(50);
        GlideTo(x2, y2, dur);
        Thread.Sleep(60);
        mouse_event(b[1], 0, 0, 0, AgentTag);
        return Ok("\"from\":[" + x1 + "," + y1 + "],\"to\":[" + x2 + "," + y2 + "],\"ms\":" + dur);
    }

    static string Scroll(string[] a)
    {
        int delta = ReqInt(a, 1, "delta");
        if (a.Length == 3) throw new Exception("scroll needs both x and y, or neither");
        if (a.Length >= 4) { SetCursorPos(ReqInt(a, 2, "x"), ReqInt(a, 3, "y")); Thread.Sleep(30); }
        mouse_event(MOUSEEVENTF_WHEEL, 0, 0, delta, AgentTag);
        return Ok("\"delta\":" + delta);
    }

    static INPUT UnicodeInput(char c, bool up)
    {
        var i = new INPUT { type = INPUT_KEYBOARD };
        i.u.ki.wScan = c;
        i.u.ki.dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0);
        i.u.ki.dwExtraInfo = AgentTag;
        return i;
    }

    static INPUT VkInput(ushort vk, bool up)
    {
        var i = new INPUT { type = INPUT_KEYBOARD };
        i.u.ki.wVk = vk;
        i.u.ki.dwFlags = up ? KEYEVENTF_KEYUP : 0;
        i.u.ki.dwExtraInfo = AgentTag;
        return i;
    }

    static void Send(List<INPUT> inputs)
    {
        var arr = inputs.ToArray();
        uint sent = SendInput((uint)arr.Length, arr, Marshal.SizeOf(typeof(INPUT)));
        if (sent != arr.Length) throw new Exception("SendInput delivered " + sent + " of " + arr.Length);
    }

    static string TypeText(string[] a)
    {
        if (a.Length < 2) throw new Exception("type needs base64 text");
        string text = B64(a[1]);
        if (text.Length == 0) throw new Exception("nothing to type");
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char c in text) { inputs.Add(UnicodeInput(c, false)); inputs.Add(UnicodeInput(c, true)); }
        Send(inputs);
        return Ok("\"len\":" + text.Length);
    }

    static readonly Dictionary<string, ushort> Vk = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
    {
        {"ctrl",0x11},{"control",0x11},{"alt",0x12},{"shift",0x10},{"win",0x5B},
        {"enter",0x0D},{"return",0x0D},{"tab",0x09},{"esc",0x1B},{"escape",0x1B},{"space",0x20},
        {"backspace",0x08},{"delete",0x2E},{"del",0x2E},{"insert",0x2D},{"home",0x24},{"end",0x23},
        {"pageup",0x21},{"pagedown",0x22},{"pgup",0x21},{"pgdn",0x22},
        {"up",0x26},{"down",0x28},{"left",0x25},{"right",0x27},
        {"f1",0x70},{"f2",0x71},{"f3",0x72},{"f4",0x73},{"f5",0x74},{"f6",0x75},
        {"f7",0x76},{"f8",0x77},{"f9",0x78},{"f10",0x79},{"f11",0x7A},{"f12",0x7B},
        {"capslock",0x14},{"numlock",0x90},{"scrolllock",0x91},{"printscreen",0x2C},
        {"-",0xBD},{"=",0xBB},{"[",0xDB},{"]",0xDD},{"\\",0xDC},{";",0xBA},{"'",0xDE},
        {",",0xBC},{".",0xBE},{"/",0xBF},{"`",0xC0},
    };

    static string Key(string[] a)
    {
        if (a.Length < 2) throw new Exception("key needs a combo");
        string combo = B64(a[1]);
        int repeat = IntAt(a, 2, 1);
        if (repeat < 1 || repeat > 100) throw new Exception("repeat must be 1-100");
        var vks = new List<ushort>();
        foreach (var raw in combo.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string name = raw.Trim();
            ushort vk;
            if (Vk.TryGetValue(name, out vk)) { vks.Add(vk); continue; }
            if (name.Length == 1)
            {
                char c = char.ToUpperInvariant(name[0]);
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) { vks.Add((ushort)c); continue; }
            }
            throw new Exception("unknown key '" + name + "'");
        }
        if (vks.Count == 0) throw new Exception("empty key combo");
        var inputs = new List<INPUT>();
        foreach (var vk in vks) inputs.Add(VkInput(vk, false));
        for (int i = vks.Count - 1; i >= 0; i--) inputs.Add(VkInput(vks[i], true));
        for (int r = 0; r < repeat; r++) Send(inputs);
        return Ok("\"combo\":" + J(combo) + ",\"repeat\":" + repeat);
    }
}
