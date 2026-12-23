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

## Features / 核心特性

- **Ultra-Minimal Floating Pill & Edge Auto-Dock / 超迷你悬浮工具条与智能贴边收起**
  - Docks cleanly to the top or outer left/right edges of multi-monitor desktops, smoothly slides into a compact `[ ● | ⌄ ]` quick-record pill with a live timer (`[ ■ 01:23 | ⌄ ]`) without expanding, and glides out on hover.  
    首次启动自动吸附主屏顶边，移开鼠标平滑滑入边缘收起为 `[ ● | ⌄ ]` 胶囊，**无需展开即可直接点红点开录/停止**并显示实时计时（`[ ■ 01:23 | ⌄ ]`），悬停小箭头即滑出完整工具条。
  - Automatically hides itself and the region frame during recordings (`WDA_EXCLUDEFROMCAPTURE` active only while recording), leaving other screenshot tools unaffected when idle.  
    录制期间自动隐藏工具条与选区框（绝不入画），待机时自动关闭防捕获标记，不影响微信、PixPin、Snipaste 等其他截图工具。

- **Three Capture Modes / 三种核心录制模式**
  - **Full Screen / 全屏录制**：Zero-copy GPU `ddagrab` desktop capture with one-click multi-monitor switching and screen highlight indicator. / 基于 `ddagrab` GPU 零拷贝直采，支持多显示器一键切换并闪框提示当前屏幕。
  - **Region Frame / 区域框选录制**：Bandicam-style hollow frame (blue idle, red recording, amber paused) with `720p / 1080p / 2K` quick presets and 100% OS-level mouse click-through while recording. / 中空可拖拽选区框（待机亮蓝、录制醒目红、暂停琥珀黄），自带 `720p / 1080p / 2K` 预设；**录制期间底层完全鼠标穿透**，网页/游戏边缘绝不误抓边框。
  - **Single Window / 指定窗口录制**：Multi-monitor hover-to-highlight window picker powered by native **Windows Graphics Capture (WGC)** without yellow capture borders. / 跨屏悬停高亮选窗，原生 WGC 稳定捕获浏览器、微信、引擎编辑器等硬件加速窗口且无黄框。

- **Native Audio Isolation & Multi-Track / 原生内录、单窗口独立声音与分音轨**
  - **Zero Virtual Drivers / 免虚拟声卡**：Native WASAPI system loopback + microphone with independent volume sliders, live VU meters, and live mute toggles. / 原生 WASAPI 系统内录与麦克风输入，支持独立音量调节、实时电平预览条与录制中一键静音。
  - **Window-Only Audio Isolation / 单窗口独立音频**：On Windows 10 (20348+) / Windows 11, isolates audio exclusively from the target window's process tree, blocking system pings and background apps. / 录制指定窗口时可只录该目标窗口及其进程树声音，彻底屏蔽微信提示音、系统音效与其他软件背景声。
  - **Separate Audio Tracks / 独立分音轨保存**：Toggle between single mixed track and separate System Audio (Track 1) + Microphone (Track 2) tracks for post-editing. / 可自由切换单轨混音或独立双音轨保存（轨 1 系统声 + 轨 2 麦克风），方便后期剪辑。

- **Hardware Encoding & Compact File Sizes / 全显卡自动硬编与极小体积压缩**
  - Auto-probes real working GPU encoders: **NVIDIA NVENC** (H.264 / H.265 / AV1), **AMD AMF**, **Intel QSV**, with automatic CPU `x264` fallback.  
    自动探测本机驱动真正可用的硬件编码器（NVIDIA NVENC / AMD AMF / Intel QSV），自动兜底 CPU `x264`。
  - Supports **MP4 / MKV**, lossless Pause/Resume segment concatenation, 5 quality tiers (`Ultra High` → `Tiny`), `15 / 30 / 60 / 120 fps`, and output downscaling (`Original / 1440p / 1080p / 720p`).  
    支持 **MP4 / MKV**、无损分段暂停/续录、5 档画质（极高 → 超小体积）、`15 / 30 / 60 / 120 fps` 及输出分辨率上限缩放（原画 / 2K / 1080p / 720p）。

- **Zero-Setup & Bilingual UI / 开箱即用与中英双语**
  - Auto-detects Windows UI language on first run (**简体中文 / English**) with instant live switching in Settings, plus built-in one-click portable FFmpeg downloader if missing.  
    首次启动自动识别系统语言并支持设置内实时切换（无需重启）；缺 FFmpeg 时自动弹窗一键绿色下载安装（免管理员权限，支持内网手动指定 `ffmpeg.exe`）。
  - Global low-level hotkeys (`F12` Start/Stop, `Shift+F12` Pause/Resume, customizable), optional Launch at Startup, size-capped logs, and automatic stale temp cleanup.  
    支持全局快捷键（默认 `F12` 录/停、`Shift+F12` 暂停/续录，可重绑）、开机自启、日志体积硬上限与启动自动清理残留临时文件。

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
