# GUI Control for DeepSeek Harness（桌面图形操控插件）

[English](README.md) | 简体中文

这是一个零第三方依赖的 MCP 插件包，为 [DeepSeek Harness](https://github.com/deepseek-ai) (DSH) 智能体提供 Windows 桌面的“眼睛与双手”：屏幕截图、窗口枚举与聚焦、鼠标点击 / 拖拽 / 滚轮、文本输入以及组合快捷键。

在智能体操控电脑期间，屏幕边缘会显示一条蓝色动态流光边框，顶部弹出当前操控状态条；如果你在 `cursors\` 目录放置了自定义 `.ani` 动态鼠标指针，也会同步切换。**随时按下 ESC 键即可立即急停**，并将鼠标控制权和指针皮肤还原给用户。

整个项目由纯 Node.js 和两个单文件 C# Win32 辅助程序组成，直接调用 Windows 系统自带的 .NET Framework 4.x 编译器即可构建：**无需 `npm install`、无网络请求、无任何第三方依赖。**

## 提供工具

| 工具名 | 功能说明 |
| --- | --- |
| `gui_screen` | 读取主屏幕分辨率与当前鼠标指针坐标。 |
| `gui_windows` | 列出顶层窗口（句柄 hwnd、标题、类名、进程名、屏幕矩形），支持关键词过滤。 |
| `gui_focus` | 将指定窗口切到前台并聚焦（若已最小化则自动恢复）。 |
| `gui_screenshot` | 截取全屏或单个窗口保存为 PNG；默认 `maxw: 1600` 缩放以节省 token。返回 `origin` 与 `scale`，用于把 PNG 像素换算为屏幕像素。 |
| `gui_click` | 平滑移动指针到指定像素并点击（支持左/右/中键，1–10 次点击）。支持 `space: "image"`。 |
| `gui_drag` | 按下、平滑拖拽到目标坐标并释放（适用于滑块、拖放、框选等）。 |
| `gui_scroll` | 滚动鼠标滚轮，可先移动指针到指定位置。 |
| `gui_type` | 向当前聚焦窗口输入文本；单行 ASCII 走模拟按键，中文/多行自动走剪贴板粘贴。 |
| `gui_key` | 发送组合快捷键，如 `ctrl+s`、`alt+f4`、`ctrl+shift+z`。 |
| `gui_overlay` | 手动显示、隐藏或查询桌面操控提示浮层状态。 |

核心设计细节：

- **拟人化鼠标轨迹**：移动采用三次缓动曲线（慢启、中段加速、慢停），并根据距离自适应 90–420 ms 时长，避免瞬间瞬移。
- **极速响应**：`gui-helper.exe` 以 `serve` 常驻模式通过管道通信，省去每次调用启动进程的开销，首调约 90 ms，后续单次调用仅约 1 ms。
- **节省 Token**：工具描述精炼、返回单行紧凑 JSON，且截图默认限制最大宽度为 1600 px（传 `maxw: 0` 可保留原生分辨率）。
- **无感非侵入浮层**：提示边框与顶部条使用 Win32 分层穿透窗口（`UpdateLayeredWindow` + `WS_EX_TRANSPARENT` + `WS_EX_NOACTIVATE`），不会抢焦点也不会挡点击。
- **全局可中断**：通过底层键盘钩子监听 `ESC`（仅观察不吞键），按下后立即停止后续操控并恢复原始鼠标指针。智能体自己发送的 ESC（例如用 `gui_key esc` 关闭对话框）带有标记，不会取消会话。
- **严格参数校验**：`512.5`、`"512"` 这类坐标会被四舍五入；非数字一律报错，而不是静默变成 `0` 去点击屏幕左上角。`count` 限制为 1–10，`repeat` 限制为 1–100。

## 运行环境

- Windows 10 或 Windows 11（x64）。提示框仅绘制在主显示器上。
- .NET Framework 4.x（Windows 10/11 系统内置）—— `build.ps1` 会用系统自带的 `csc.exe` 在本地编译两个 `.exe` 辅助程序（也可直接下载 GitHub Releases 预编译包）。
- Node.js 18 及以上版本（DSH 自带的 Node 运行时即可，`install.ps1` 会自动查找）。
- 支持加载本地插件包的 DSH 环境。

## 安装步骤

### 方式一：从源码安装（推荐）

本仓库仅保留干净源码，不把未签名的 `.exe` 提交进 Git 历史。运行安装脚本时，会自动调用系统内置 `csc.exe` 在约 1 秒内完成本地编译。

1. 将本仓库克隆或解压到一个**固定目录**（请勿放在容易被清理的临时目录中）。
2. 编译辅助程序并生成本机配置文件：双击 `install.cmd`，或在 PowerShell 中运行：

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
   ```

   `install.ps1` 会在缺少 `gui-helper.exe` / `gui-overlay.exe` 时自动调用 `build.ps1` 编译（传入 `-Rebuild` 可强制重新编译），同时自动查找本机 `node.exe` 并生成 `cordis.patch.yml`。如需指定 Node 路径，可传 `-NodePath 'C:\path\to\node.exe'`。

   `cordis.patch.yml` 包含本机绝对路径，已被 `.gitignore` 忽略；格式可参考 `cordis.patch.yml.example`。

3. 在 DSH 中启用该插件包：在 **Settings → Plugins → `@local/gui-control`** 中开启，或让智能体调用 `plugin_manager`：

   ```
   plugin_manager install_bundle  target: "link:<本文件夹的绝对路径>"
   plugin_manager set_bundle      target: "@local/gui-control"  enabled: true
   ```

4. 让智能体执行任意桌面操作，屏幕边缘出现蓝色流光边框即表示插件已生效。

### 方式二：下载 GitHub Release 预编译包

前往 **Releases** 页面下载 `DSH-GUI-Control-1.4.0-win-x64.zip`，解压到固定目录后双击运行 `install.cmd`（或 `install.ps1`）生成 `cordis.patch.yml`，随后按上方第 3 步在 DSH 中启用即可。

## 典型使用流程

智能体通常按以下循环配合操作：

```
gui_windows    →  查找目标窗口
gui_focus      →  切到前台并聚焦
gui_screenshot →  截图观察当前界面状态
gui_click / gui_drag / gui_type / gui_key
gui_screenshot →  再次截图确认操作结果
```

### 坐标

`gui_click`、`gui_drag`、`gui_scroll` 支持 `space` 参数：

- `space: "screen"`（默认）：物理屏幕像素，与 `gui_screen` 及 `gui_windows` 的 `rect` 一致。
- `space: "image"`：**最近一次** `gui_screenshot` 所得 PNG 的像素坐标，由服务端自动换算为屏幕像素（包括缩放和窗口截图的左上角偏移）。超出 PNG 范围的坐标会被拒绝。

截图默认缩放到 1600 px 宽，因此在 2880 × 1800 的屏幕上，1 个 PNG 像素等于 1.8 个屏幕像素。每次截图结果都包含 `origin` 和 `scale`（`屏幕坐标 = origin + PNG 坐标 × scale`）以及一条简短的 `coords` 提示。

## 急停取消与空闲超时

- 按下 **ESC** 会立即关闭提示浮层、恢复鼠标指针，并使下一次 GUI 输入工具返回“用户已取消”。取消状态为一次性防护：智能体必须停止并询问用户下一步指示，不得静默重试。
- 智能体通过 `gui_key` 或 `gui_type` 自己发送的 ESC 不会触发取消。
- 如果浮层进程被结束或崩溃，残留的锁文件会被识别（进程已不存在，或心跳超过 5 秒未更新），下一次操作会自动重新启动浮层，蓝色边框和 ESC 急停随之恢复。每个状态目录同一时间只运行一个浮层。
- 最后一次操作结束 8 秒后浮层会自动隐藏，下一次操作时自动重新激活。

## 自定义指针皮肤（可选）

如果你希望智能体操作时切换特定的动态鼠标样式，只需将 `.ani` 文件放入 `cursors\` 目录；若该目录中没有 `.ani` 文件，则保持系统原指针不变。

- 支持文件名：`Normal.ani`、`Text.ani`、`Link.ani`、`Busy.ani`、`Working.ani`、`Precision.ani`、`Unavailable.ani`、`Move.ani`，以及 `Horizontal`、`Vertical`、`Diagonal1`、`Diagonal2`、`Alternate`、`Help`、`Pin`、`Person`、`HandWriting`（详见 `cursors/README.md`）。
- 即使放置了 `.ani` 文件，启动 `gui-overlay.exe` 时传入 `--no-cursor` 也可禁用换肤。

## 配置项

| 配置 | 说明 |
| --- | --- |
| `DSH_OVERLAY_DIR` | 存放浮层锁文件（`overlay.lock`）、心跳（`overlay.alive`）与取消标记的目录，默认为 `%USERPROFILE%\.dsh\gui-overlay`。 |
| `DSH_OVERLAY_DEBUG` | 设为 `1` 时会在 `overlay.log` 记录首帧绘制调试日志。 |
| `--idle <seconds>` | 无操作自动隐藏浮层的空闲时间（默认 `8` 秒）。 |
| `--agent <name>` | 顶部提示条显示的智能体名称。 |
| `--no-cursor` | 禁用动态指针替换。 |

## 安全与隐私说明

- 本插件会赋予智能体本机键鼠控制和屏幕截图能力。
- 所有工具调用均通过本地 MCP `stdio` 通信，无任何联网行为或遥测上报。
- 建议仅在有人值守时使用，避免让智能体在无人看管状态下操作高权限窗口或敏感账户；遇到异常可随时按 **ESC** 急停。

## 已知限制

- 包含非 ASCII 字符或换行/制表符的文本通过剪贴板粘贴输入，会覆盖当前剪贴板内容。
- 在中文等输入法激活状态下，直接模拟 Unicode 按键会被输入法拦截，因此自动走剪贴板路径。
- 截图基于 GDI `CopyFromScreen`，无法截取独占全屏模式下的游戏画面。
- 多显示器环境下提示框仅绘制在主屏，坐标均为主屏物理像素。
- 仅支持 Windows 平台。

## 手动编译辅助程序

直接运行构建脚本：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

或使用系统自带 .NET Framework 4.x 编译器手动编译：

```powershell
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /target:exe /optimize+ /out:gui-helper.exe  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll gui-helper.cs
& $csc /nologo /target:exe /optimize+ /out:gui-overlay.exe /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll overlay.cs
```

## 目录结构

```
server.mjs                MCP 服务端（stdio JSON-RPC，提供 10 个工具并管理常驻进程）
gui-helper.cs             gui-helper.exe 源码（Win32 键鼠输入与截图后端）
overlay.cs                gui-overlay.exe 源码（流光边框、提示条、ESC 急停与指针皮肤）
build.ps1                 调用系统自带 csc.exe 编译两个辅助程序
install.ps1, install.cmd  安装脚本：按需编译、查找 Node 并生成 cordis.patch.yml
cordis.patch.yml.example  DSH 插件配置模板
cursors/README.md         可选自定义 .ani 指针皮肤说明
locale/*.json             中英文插件界面描述
icon.svg                  插件图标
LICENSE                   MIT 开源协议
README.md, README.zh-CN.md
```

## 1.4.0 更新内容

- `gui_click`、`gui_drag`、`gui_scroll` 新增 `space: "image"`；截图结果返回 `origin` 与 `scale`。修复了宽度超过 1600 px 的屏幕上点击位置偏移的问题。
- 智能体自己发送的 ESC 不再取消会话（`gui-helper.exe` 注入的输入带有标记）。
- 浮层进程被结束后不再导致提示边框和 ESC 急停永久失效；浮层会写入心跳，并且只允许单实例运行。
- `server.mjs` 与 `gui-helper.exe` 双重校验数值参数，非法值直接报错，不会再在 (0,0) 处执行操作。

## 开源协议

基于 [MIT License](LICENSE) 开源。
