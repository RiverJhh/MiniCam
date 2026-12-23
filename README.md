# MiniCam

**Ultra-minimal, GPU-accelerated floating screen recorder for Windows 10/11** — clean Bandicam-inspired core recording without bloat, watermarks, or time limits.

**极简、低占用的 Windows 10/11 悬浮录屏工具** — 只保留 Bandicam 最核心的录屏体验，无广告、无水印、无时长限制。

---

## Screenshots / 界面预览

### Floating Toolbar / 超迷你悬浮工具条
<p>
  <img src="assets/toolbar.jpg" alt="MiniCam Floating Toolbar" width="480" />
</p>

### Edge Auto-Dock Quick Pill / 贴边自动收起（免展开直接录/停）
<p>
  <img src="assets/edge-dock.jpg" alt="MiniCam Edge-Docked Quick Pill" width="120" />
</p>

### Region Capture Frame & Top Dock / 区域选区框与顶部停靠效果
<p>
  <img src="assets/region-frame.jpg" alt="MiniCam Region Capture Frame" width="760" />
</p>

---

## 核心特性（中文）

- **超迷你悬浮工具条与智能贴边收起**
  - 首次启动自动吸附在主屏顶部居中并亮蓝脉冲引导，移开鼠标后平滑滑入边缘收起为小巧的 `[ ● | ⌄ ]` 贴边胶囊。
  - **无需展开即可直接点红点开录/停止**，录制中自动显示紧凑实时计时（`[ ■ 01:23 | ⌄ ]`）；鼠标悬停小箭头即滑出完整工具条，支持吸附任意屏顶边及多屏外侧左右边。
  - 录制中自动开启系统防捕获标记（`WDA_EXCLUDEFROMCAPTURE`），工具条与选区框**绝不会进入成片**；待机时自动关闭，不影响微信、PixPin、Snipaste 等其他截图工具。
- **三种核心录制模式**
  - **全屏录制**：基于 `ddagrab` GPU 零拷贝桌面直采，支持多显示器一键切换并闪框提示当前屏幕。
  - **区域框选录制**：类似 Bandicam 的中空可拖拽选区框（待机亮蓝、录制醒目红、暂停琥珀黄），顶部自带实时物理像素尺寸与 `720p / 1080p / 2K` 快捷预设；**录制期间开启系统底层鼠标穿透**，鼠标滑到网页/游戏边缘绝不误抓边框。
  - **指定窗口录制**：跨多屏鼠标悬停高亮选窗，底层直接调用 Windows 原生 **WGC (Windows.Graphics.Capture)**，可稳定录制浏览器、微信、引擎编辑器等硬件加速窗口且无黄框。
- **原生音频内录、单窗口独立音频与分音轨**
  - 原生 WASAPI 系统内录 + 麦克风输入，**无需安装任何虚拟声卡**；支持实时音量调节、电平预览条与录制中一键静音。
  - **单窗口独立音频**：在 Windows 10 (20348+) / Windows 11 下录制指定窗口时，支持**只录制该目标窗口及其进程树的声音**，彻底屏蔽微信提示音、系统音效与其他软件背景声。
  - **独立分音轨保存**：可自由切换合并单轨或独立双音轨（轨 1 系统声音 + 轨 2 麦克风），方便后期剪辑。
- **全显卡自动硬编与极小体积压缩**
  - 自动探测本机驱动真正可用的硬件编码器：**NVIDIA NVENC**（H.264 / H.265 / AV1）、**AMD AMF**、**Intel QSV**，并自动兜底 CPU `x264`。
  - 支持 **MP4 / MKV**、无损分段暂停/续录、5 档画质（极高 → 超小体积）、`15 / 30 / 60 / 120 fps` 帧率及输出分辨率上限缩放（原画 / 2K / 1080p / 720p）。
- **开箱即用与中英双语**
  - 首次启动自动识别系统语言（**简体中文 / English**），设置内随时实时切换无需重启。
  - 若电脑未安装 FFmpeg，内置中文/英文一键自动下载安装引导窗（绿色免管理员权限，支持内网手动选择本地 `ffmpeg.exe`）。
  - 支持全局快捷键（默认 `F12` 开始/停止、`Shift+F12` 暂停/继续，可自由重绑）、开机自动启动，日志体积硬上限与启动自动清理残留临时文件。

---

## Features (English)

- **Ultra-Minimal Floating Pill & Edge Auto-Dock**
  - Auto-docks on first run to the top-center of your primary screen, smoothly slides into a compact `[ ● | ⌄ ]` edge pill on mouse leave, and glides back out on hover.
  - Click the red dot directly on the docked pill to start/stop recording without expanding; displays a compact live timer (`[ ■ 01:23 | ⌄ ]`) while active.
  - Automatically excludes itself and the region frame from recordings (`WDA_EXCLUDEFROMCAPTURE` enabled only during active capture, leaving third-party screenshot tools unaffected while idle).
- **Three Capture Modes**
  - **Full Screen**: Zero-copy GPU `ddagrab` capture with one-click multi-monitor switching and brief monitor highlight indicator.
  - **Region Frame**: Bandicam-style hollow click-through frame (blue idle, vivid red recording, amber paused) with `720p / 1080p / 2K` quick presets; 100% OS-level mouse click-through while recording so cursor edges never snag the border in games.
  - **Single Window**: Multi-monitor hover-to-highlight picker backed by native **Windows Graphics Capture (WGC)** — cleanly records hardware-accelerated browsers, editors, and games without yellow capture borders.
- **Native Audio Isolation & Multi-Track**
  - **Zero virtual audio drivers needed** (WASAPI Loopback + Microphone with independent volume sliders, live VU meters, and live mute toggles).
  - **Window-Only Audio Isolation**: On Windows 10 (20348+) / Windows 11, captures audio exclusively from the target window's process tree, filtering out system notifications and background apps.
  - **Separate Audio Tracks**: Optional toggle to save System Audio (Track 1) and Microphone (Track 2) independently for post-editing, or mix cleanly into one track.
- **Hardware Encoding & Compact File Sizes**
  - Automatically probes real working GPU encoders: **NVIDIA NVENC** (H.264 / H.265 / AV1), **AMD AMF**, **Intel QSV**, with automatic CPU `x264` fallback.
  - Supports **MP4 / MKV**, lossless Pause/Resume segment concatenation, 5 quality tiers (`Ultra High` → `Tiny`), `15 / 30 / 60 / 120 fps`, and output downscaling (`Original / 1440p / 1080p / 720p`).
- **One-Click FFmpeg Setup & Bilingual UI**
  - Auto-detects Windows UI language on first launch (**简体中文 / English**) with instant live switching in Settings.
  - Prompts with a built-in one-click portable FFmpeg downloader (no admin required) or local `ffmpeg.exe` picker if FFmpeg is not found.
  - Low-level global hotkeys (`F12` Start/Stop, `Shift+F12` Pause/Resume, customizable), optional Launch at Startup, size-capped logs, and automatic stale temp cleanup.

---

## Download / 下载使用

Grab the latest release from [Releases](https://github.com/RiverJhh/MiniCam/releases):

| Edition / 版本 | File / 文件 | Size / 大小 | Requirements / 环境要求 |
| :--- | :--- | :---: | :--- |
| **Standalone (Recommended)** / **独立免环境版** | `MiniCam-Standalone.exe` | ~71.5 MB | Windows 10/11 x64 (self-contained .NET 9, ready to run / 内嵌 .NET 9，双击即用) |
| **Lite** / **极简轻量版** | `MiniCam-Lite.exe` | ~2.0 MB | Windows 10/11 x64 + [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/9.0) |

> Both editions automatically detect FFmpeg on startup and provide a one-click portable installer if missing.  
> 两个版本均会自动检测 FFmpeg，缺失时弹窗支持一键绿色下载安装。

---

## Build from Source / 从源码构建

### Prerequisites / 环境准备
- Windows 10/11 x64
- [.NET 9 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/9.0)

### Build Both Editions / 一键构建双版本
```powershell
.\build-releases.ps1
```

Outputs / 构建产物:
- `releases\MiniCam-Standalone\MiniCam.exe` (self-contained compressed single-file / 独立压缩单文件)
- `releases\MiniCam-Lite\MiniCam.exe` (framework-dependent single-file, < 2 MB / 极简轻量单文件)

---

## License

MIT © [RiverJhh](https://github.com/RiverJhh)
