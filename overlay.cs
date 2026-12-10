// gui-overlay: the "an agent is driving your computer" indicator.
//
// Draws, over the whole desktop, without taking focus and without eating clicks:
//   * an animated blue gradient frame hugging the screen edge
//   * a banner at the top: "<agent> is using your computer  ·  ESC to cancel"
// While it runs it swaps in the .ani cursor scheme found in cursors\ next to the
// executable, so the pointer itself is the user's own animated set.
// Escape cancels: it writes cancel.flag and exits, leaving the pointer restored.
//
// Layered windows with per-pixel alpha (UpdateLayeredWindow) are used instead of
// one full-screen surface: only a few narrow strips are repainted per frame, so
// the animation stays cheap at 2880x1800.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

static class Native
{
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_EX_APPWINDOW = 0x00040000;

    public const int ULW_ALPHA = 0x00000002;
    public const byte AC_SRC_OVER = 0x00;
    public const byte AC_SRC_ALPHA = 0x01;

    public const int WH_KEYBOARD_LL = 13;
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int VK_ESCAPE = 0x1B;
    // dwExtraInfo stamped by gui-helper.exe on everything it injects; must match
    // GuiHelper.AgentTag. An Escape carrying it is the agent's, not the user's.
    public static readonly IntPtr AgentInputTag = new IntPtr(0x44534847);   // "DSHG"

    public const uint SPI_SETCURSORS = 0x0057;
    public const uint SPIF_SENDCHANGE = 0x02;
    public const uint OCR_NORMAL = 32512;

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
    [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; public SIZE(int x, int y) { cx = x; cy = y; } }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] public struct KBDLLHOOKSTRUCT { public int vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }
    public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref POINT dst, ref SIZE size,
        IntPtr srcDc, ref POINT src, int colorKey, ref BLENDFUNCTION blend, int flags);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr hmod, uint threadId);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] public static extern bool SetSystemCursor(IntPtr hcur, uint id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr LoadCursorFromFile(string path);
    [DllImport("user32.dll")] public static extern IntPtr CopyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")]
    public static extern bool SystemParametersInfo(uint action, uint param, IntPtr data, uint winIni);
    [DllImport("kernel32.dll")] public static extern bool FreeConsole();

    public static string DefaultOverlayDir()
    {
        string env = Environment.GetEnvironmentVariable("DSH_OVERLAY_DIR");
        if (!string.IsNullOrEmpty(env)) return env;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) home = Environment.GetEnvironmentVariable("USERPROFILE") ?? ".";
        return Path.Combine(home, ".dsh", "gui-overlay");
    }
}

/// A borderless, click-through, non-activating window that we paint with alpha.
sealed class Layered : NativeWindow
{
    public Layered()
    {
        var cp = new CreateParams();
        // WS_POPUP | WS_VISIBLE: UpdateLayeredWindow only supplies pixels, it does
        // not make a hidden window visible, so the style has to say so here.
        cp.Style = unchecked((int)0x90000000);   // WS_POPUP | WS_VISIBLE
        cp.ExStyle = Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW
                   | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE;
        cp.X = 0; cp.Y = 0; cp.Width = 1; cp.Height = 1;
        CreateHandle(cp);
    }

    public void Paint(Bitmap bmp, int x, int y)
    {
        if (Handle == IntPtr.Zero) return;
        IntPtr screenDc = Native.GetDC(IntPtr.Zero);
        IntPtr memDc = Native.CreateCompatibleDC(screenDc);
        IntPtr hBmp = bmp.GetHbitmap(Color.FromArgb(0));
        IntPtr old = Native.SelectObject(memDc, hBmp);
        try
        {
            var src = new Native.POINT(0, 0);
            var size = new Native.SIZE(bmp.Width, bmp.Height);
            var dst = new Native.POINT(x, y);
            var blend = new Native.BLENDFUNCTION
            {
                BlendOp = Native.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = Native.AC_SRC_ALPHA,
            };
            if (!Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, Native.ULW_ALPHA))
            {
                Log("UpdateLayeredWindow failed err=" + Marshal.GetLastWin32Error() + " size=" + size.cx + "x" + size.cy);
            }
            else if (!loggedOk && Environment.GetEnvironmentVariable("DSH_OVERLAY_DEBUG") == "1")
            {
                loggedOk = true;
                Log("first paint ok " + bmp.Width + "x" + bmp.Height + " at " + x + "," + y);
            }
        }
        finally
        {
            Native.SelectObject(memDc, old);
            Native.DeleteObject(hBmp);
            Native.DeleteDC(memDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    static bool loggedOk;
    static void Log(string msg)
    {
        try
        {
            string dir = Native.DefaultOverlayDir();
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "overlay.log"), DateTime.Now.ToString("HH:mm:ss.fff ") + msg + Environment.NewLine);
        }
        catch { }
    }

    public void Hide()
    {
        using (var empty = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
            Paint(empty, -32000, -32000);
    }
}

sealed class OverlayContext : ApplicationContext
{
    // geometry
    const int Edge = 3;        // crisp inner line
    const int Glow = 42;       // soft outward glow depth
    readonly int screenW, screenH;

    // animation
    float phase;
    float dotPhase;
    readonly Timer timer;

    // windows
    readonly Layered topStrip = new Layered();
    readonly Layered bottomStrip = new Layered();
    readonly Layered leftStrip = new Layered();
    readonly Layered rightStrip = new Layered();
    readonly Layered banner = new Layered();

    readonly string stateDir;
    readonly string touchFile, lockFile, cancelFile, cursorFlag, aliveFile;
    readonly int idleSeconds;
    readonly string agentName;
    readonly bool changeCursor;
    IntPtr hook = IntPtr.Zero;
    Native.HookProc hookProc;   // keep alive
    DateTime started = DateTime.UtcNow;
    DateTime lastBeat = DateTime.MinValue;
    volatile bool cancelRequested;
    bool cleanedUp;

    public OverlayContext(string dir, int idle, string agent, bool cursor)
    {
        Native.SetProcessDPIAware();
        stateDir = dir;
        idleSeconds = idle;
        agentName = agent;
        changeCursor = cursor;
        Directory.CreateDirectory(stateDir);
        touchFile = Path.Combine(stateDir, "overlay.touch");
        lockFile = Path.Combine(stateDir, "overlay.lock");
        cancelFile = Path.Combine(stateDir, "cancel.flag");
        cursorFlag = Path.Combine(stateDir, "cursor.changed");
        aliveFile = Path.Combine(stateDir, "overlay.alive");

        screenW = Native.GetSystemMetrics(0);
        screenH = Native.GetSystemMetrics(1);

        try { File.Delete(cancelFile); } catch { }
        File.WriteAllText(touchFile, DateTime.UtcNow.ToString("o"));
        // Heartbeat before lock: whoever sees the lock can rely on the heartbeat.
        Heartbeat();
        File.WriteAllText(lockFile, System.Diagnostics.Process.GetCurrentProcess().Id.ToString());

        if (changeCursor) ApplyCursor();

        hookProc = OnKey;
        hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, hookProc, Native.GetModuleHandle(null), 0);

        Application.ApplicationExit += (s, e) => Cleanup();

        timer = new Timer { Interval = 33 };   // ~30 fps
        timer.Tick += (s, e) => Frame();
        timer.Start();
        Frame();
    }

    // ------------------------------------------------------------ input
    IntPtr OnKey(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam.ToInt32() == Native.WM_KEYDOWN || wParam.ToInt32() == Native.WM_SYSKEYDOWN))
        {
            var info = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
            // The agent pressing Escape itself (gui_key esc) must not cancel the agent.
            if (info.vkCode == Native.VK_ESCAPE && info.dwExtraInfo != Native.AgentInputTag)
            {
                try { File.WriteAllText(cancelFile, DateTime.UtcNow.ToString("o")); } catch { }
                cancelRequested = true;
            }
        }
        return Native.CallNextHookEx(hook, nCode, wParam, lParam);   // never swallow the key
    }

    /// Liveness signal for server.mjs: a lock without a fresh heartbeat is stale.
    void Heartbeat()
    {
        lastBeat = DateTime.UtcNow;
        try { File.WriteAllText(aliveFile, System.Diagnostics.Process.GetCurrentProcess().Id.ToString()); } catch { }
    }

    void BeginExit()
    {
        try { timer.Stop(); } catch { }
        Cleanup();
        ExitThread();
    }

    // ------------------------------------------------------------ cursor
    /// Swap in the user's animated cursor scheme (the .ani pack they supplied).
    /// Each file is loaded separately because SetSystemCursor consumes the handle,
    /// and CopyIcon must not be used: it flattens an animated cursor into its
    /// first frame.
    void ApplyCursor()
    {
        try
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cursors");
            if (!Directory.Exists(dir)) dir = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "cursors");
            if (!Directory.Exists(dir)) return;

            // file name (case-insensitive) -> system pointer id it replaces
            var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
            {
                { "Normal",      32512 },   // OCR_NORMAL      arrow
                { "Text",        32513 },   // OCR_IBEAM       text caret
                { "Busy",        32514 },   // OCR_WAIT        hourglass
                { "Precision",   32515 },   // OCR_CROSS       crosshair
                { "Unavailable", 32648 },   // OCR_NO          forbidden
                { "Link",        32649 },   // OCR_HAND        link hand
                { "Working",     32650 },   // OCR_APPSTARTING arrow + hourglass
                { "Move",        32646 },   // OCR_SIZEALL     move
                { "Horizontal",  32519 },   // OCR_SIZEWE      horizontal resize
                { "Vertical",    32520 },   // OCR_SIZENS      vertical resize
                { "Diagonal1",   32517 },   // OCR_SIZENWSE
                { "Diagonal2",   32518 },   // OCR_SIZENESW
                { "Alternate",   32516 },   // OCR_UP          alternate select
                { "Help",        32651 },   // OCR_HELP
                { "Pin",         32671 },   // OCR_PIN
                { "Person",      32672 },   // OCR_PERSON
                { "HandWriting", 32631 },   // OCR_NWPEN
            };
            bool any = false;
            foreach (var f in Directory.GetFiles(dir, "*.ani"))
            {
                uint id;
                if (!map.TryGetValue(Path.GetFileNameWithoutExtension(f), out id)) continue;
                IntPtr cur = Native.LoadCursorFromFile(f);
                if (cur == IntPtr.Zero) continue;
                if (Native.SetSystemCursor(cur, id)) any = true;
            }
            if (any) File.WriteAllText(cursorFlag, "1");
        }
        catch { /* a custom pointer is cosmetic; never fail the overlay over it */ }
    }

    void RestoreCursor()
    {
        try
        {
            if (File.Exists(cursorFlag))
            {
                Native.SystemParametersInfo(Native.SPI_SETCURSORS, 0, IntPtr.Zero, Native.SPIF_SENDCHANGE);
                File.Delete(cursorFlag);
            }
        }
        catch { }
    }

    // ------------------------------------------------------------ painting
    static Color Lerp(Color a, Color b, float t)
    {
        t = t < 0 ? 0 : (t > 1 ? 1 : t);
        return Color.FromArgb(
            (int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
            (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }

    static readonly Color Deep = Color.FromArgb(46, 124, 246);
    static readonly Color Bright = Color.FromArgb(150, 220, 255);

    /// Strip hugging one edge: the gradient travels along it and fades away from
    /// that edge. reverse flips the travel direction; flipDepth mirrors the depth
    /// fade so the crisp line still sits on the physical screen border (needed for
    /// the bottom and right edges, where depth counts inward from the inner side).
    Bitmap MakeStrip(int w, int h, bool horizontal, bool reverse, bool flipDepth)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        var buf = new byte[Math.Abs(data.Stride) * h];
        int len = horizontal ? w : h;
        int depth = horizontal ? h : w;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int along = horizontal ? x : y;
                int into = horizontal ? y : x;
                if (flipDepth) into = depth - 1 - into;                      // 0 at the screen edge either way
                float u = (float)along / Math.Max(1, len - 1);
                if (reverse) u = 1f - u;
                float tIn = (float)into / Math.Max(1, depth - 1);          // 0 at the screen edge
                // travelling highlights
                float wave = 0.5f + 0.5f * (float)Math.Sin(2 * Math.PI * (u * 1.6f - phase));
                wave = wave * wave * (3 - 2 * wave);                        // smoothstep
                float glow = (float)Math.Pow(1 - tIn, 2.2);                 // fade inward
                float a = glow * (0.30f + 0.70f * wave);
                if (into < Edge) a = Math.Max(a, 0.92f - 0.25f * tIn);       // crisp inner line
                Color c = Lerp(Deep, Bright, wave);
                byte alpha = (byte)(a * 255);
                // premultiplied
                buf[(y * w + x) * 4 + 0] = (byte)(c.B * alpha / 255);
                buf[(y * w + x) * 4 + 1] = (byte)(c.G * alpha / 255);
                buf[(y * w + x) * 4 + 2] = (byte)(c.R * alpha / 255);
                buf[(y * w + x) * 4 + 3] = alpha;
            }
        }
        Marshal.Copy(buf, 0, data.Scan0, buf.Length);
        bmp.UnlockBits(data);
        return bmp;
    }

    Bitmap MakeBanner()
    {
        const int h = 46;
        const float leftDot = 58f, dotGap = 26f, rightPad = 46f;
        string main = agentName + " is using your computer";
        const string hint = "ESC to cancel";
        int w;
        using (var f = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Point))
        using (var probe = new Bitmap(1, 1))
        using (var pg = Graphics.FromImage(probe))
        {
            float wMain = pg.MeasureString(main, f).Width;
            float wDot = pg.MeasureString("·", f).Width;
            float wHint = pg.MeasureString(hint, f).Width;
            w = (int)Math.Ceiling(leftDot + wMain + dotGap + wDot + dotGap + wHint + rightPad);
        }
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.Transparent);
            var rr = new Rectangle(1, 1, w - 3, h - 3);
            using (var path = new GraphicsPath())
            {
                int r = (h - 2) / 2;
                path.AddArc(rr.X, rr.Y, r * 2, r * 2, 180, 90);
                path.AddArc(rr.Right - r * 2, rr.Y, r * 2, r * 2, 270, 90);
                path.AddArc(rr.Right - r * 2, rr.Bottom - r * 2, r * 2, r * 2, 0, 90);
                path.AddArc(rr.X, rr.Bottom - r * 2, r * 2, r * 2, 90, 90);
                path.CloseFigure();
                using (var br = new LinearGradientBrush(rr, Color.FromArgb(250, 47, 123, 246), Color.FromArgb(250, 29, 90, 214), 0f))
                {
                    g.FillPath(br, path);
                }
                float pulse = 0.5f + 0.5f * (float)Math.Sin(dotPhase);
                using (var pen = new Pen(Color.FromArgb((int)(90 + 90 * pulse), 190, 226, 255), 1.4f))
                {
                    g.DrawPath(pen, path);
                }
            }
            float p2 = 0.5f + 0.5f * (float)Math.Sin(dotPhase * 2);
            using (var b = new SolidBrush(Color.FromArgb((int)(170 + 85 * p2), 235, 246, 255)))
            {
                g.FillEllipse(b, 26, h / 2f - 5, 10, 10);
            }
            using (var f = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Point))
            using (var white = new SolidBrush(Color.FromArgb(252, 255, 255, 255)))
            using (var dim = new SolidBrush(Color.FromArgb(225, 219, 235, 255)))
            {
                float yMain = h / 2f - g.MeasureString(main, f).Height / 2f;
                float yHint = h / 2f - g.MeasureString(hint, f).Height / 2f;
                float x = leftDot;
                g.DrawString(main, f, white, x, yMain);
                x += g.MeasureString(main, f).Width + dotGap;
                g.DrawString("·", f, dim, x, yHint);
                x += g.MeasureString("·", f).Width + dotGap;
                g.DrawString(hint, f, dim, x, yHint);
            }
        }
        return bmp;
    }

    void Frame()
    {
        if (cancelRequested) { BeginExit(); return; }
        // stop if the caller stopped us or stopped touching the session
        bool stop = false;
        try
        {
            if (!File.Exists(lockFile)) stop = true;
            else
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(touchFile);
                if (age.TotalSeconds > idleSeconds) stop = true;
            }
        }
        catch { }
        if (!stop && (DateTime.UtcNow - started).TotalMinutes > 30) stop = true;
        if (stop) { BeginExit(); return; }
        if ((DateTime.UtcNow - lastBeat).TotalMilliseconds >= 1000) Heartbeat();

        phase += 0.006f; if (phase > 1f) phase -= 1f;
        dotPhase += 0.09f;

        using (var t = MakeStrip(screenW, Glow, true, false, false)) topStrip.Paint(t, 0, 0);
        using (var b = MakeStrip(screenW, Glow, true, true, true)) bottomStrip.Paint(b, 0, screenH - Glow);
        using (var l = MakeStrip(Glow, screenH, false, false, false)) leftStrip.Paint(l, 0, 0);
        using (var r = MakeStrip(Glow, screenH, false, true, true)) rightStrip.Paint(r, screenW - Glow, 0);

        using (var bn = MakeBanner()) banner.Paint(bn, (screenW - bn.Width) / 2, 44);
    }

    void Cleanup()
    {
        if (cleanedUp) return;
        cleanedUp = true;
        try { timer.Stop(); } catch { }
        if (hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
        RestoreCursor();
        try { if (File.Exists(lockFile)) File.Delete(lockFile); } catch { }
        try { if (File.Exists(touchFile)) File.Delete(touchFile); } catch { }
        try { if (File.Exists(aliveFile)) File.Delete(aliveFile); } catch { }
        foreach (var w in new[] { topStrip, bottomStrip, leftStrip, rightStrip, banner })
        {
            try { w.Hide(); w.DestroyHandle(); } catch { }
        }
    }
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        string dir = Native.DefaultOverlayDir();
        string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "start";
        int idle = 8;
        string agent = "DeepSeek Harness";
        bool cursor = true;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--idle" && i + 1 < args.Length) int.TryParse(args[++i], out idle);
            else if (args[i] == "--agent" && i + 1 < args.Length) agent = args[++i];
            else if (args[i] == "--no-cursor") cursor = false;
        }
        Directory.CreateDirectory(dir);
        string lockFile = Path.Combine(dir, "overlay.lock");
        string cancelFile = Path.Combine(dir, "cancel.flag");
        string cursorFlag = Path.Combine(dir, "cursor.changed");
        string aliveFile = Path.Combine(dir, "overlay.alive");

        if (cmd == "restore")
        {
            // safety path: put the user's pointer scheme back and clear stale state
            Native.SystemParametersInfo(Native.SPI_SETCURSORS, 0, IntPtr.Zero, Native.SPIF_SENDCHANGE);
            foreach (var f in new[] { lockFile, Path.Combine(dir, "overlay.touch"), cancelFile, cursorFlag, aliveFile })
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
            Console.WriteLine("{\"ok\":true,\"restored\":true}");
            return 0;
        }
        if (cmd == "status")
        {
            bool running = File.Exists(lockFile);
            // A lock without a fresh heartbeat was left by a killed overlay.
            try { running = running && (DateTime.UtcNow - File.GetLastWriteTimeUtc(aliveFile)).TotalSeconds < 5; } catch { running = false; }
            string pidText = "";
            try { if (running) pidText = File.ReadAllText(lockFile).Trim(); } catch { }
            bool cancelled = File.Exists(cancelFile);
            Console.WriteLine("{\"ok\":true,\"running\":" + (running ? "true" : "false")
                + ",\"pid\":" + (pidText == "" ? "null" : pidText)
                + ",\"cancelled\":" + (cancelled ? "true" : "false") + "}");
            return 0;
        }
        if (cmd == "stop")
        {
            try { if (File.Exists(lockFile)) File.Delete(lockFile); } catch { }
            Console.WriteLine("{\"ok\":true,\"stopped\":true}");
            return 0;
        }
        if (cmd == "touch")
        {
            try { File.WriteAllText(Path.Combine(dir, "overlay.touch"), DateTime.UtcNow.ToString("o")); } catch { }
            Console.WriteLine("{\"ok\":true,\"touched\":true}");
            return 0;
        }
        if (cmd != "start")
        {
            Console.WriteLine("{\"ok\":false,\"error\":\"unknown command: " + cmd + "\"}");
            return 2;
        }

        // One overlay per state directory. The OS releases the mutex when the
        // owner dies, so a killed overlay never blocks a new one; a second
        // launch while one is alive just exits and lets the live one carry on.
        bool firstInstance;
        var single = new System.Threading.Mutex(true, "Local\\dsh-gui-overlay-" + Fnv1a(Path.GetFullPath(dir).ToLowerInvariant()), out firstInstance);
        if (!firstInstance) return 0;

        // A previous run that was killed leaves its lock and possibly a swapped
        // pointer behind; clear that state before drawing a new session.
        if (File.Exists(cursorFlag))
        {
            Native.SystemParametersInfo(Native.SPI_SETCURSORS, 0, IntPtr.Zero, Native.SPIF_SENDCHANGE);
            try { File.Delete(cursorFlag); } catch { }
        }
        try { if (File.Exists(cancelFile)) File.Delete(cancelFile); } catch { }

        // This binary is a console app so the helper commands can print JSON;
        // showing the overlay must not leave a console window on screen.
        Native.FreeConsole();

        Application.Run(new OverlayContext(dir, idle, agent, cursor));
        GC.KeepAlive(single);
        return 0;
    }

    static string Fnv1a(string s)
    {
        uint h = 2166136261;
        foreach (char c in s) { h ^= c; h *= 16777619; }
        return h.ToString("x8");
    }
}
