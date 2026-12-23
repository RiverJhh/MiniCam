# MiniCam

**Ultra-minimal, GPU-accelerated floating screen recorder for Windows 10/11** — clean Bandicam-inspired core recording without bloat, watermarks, or time limits.

**极简、低占用的 Windows 10/11 悬浮录屏工具** — 只保留 Bandicam 最核心的录屏体验，无广告、无水印、无时长限制。

---

## Features / 核心特性

- **Ultra-Minimal Floating Pill & Edge Auto-Dock** / **超迷你悬浮条与智能贴边收起**
  - Docks cleanly to the top or outer left/right edges of multi-monitor desktops, slides smoothly into a compact `[ ● | ⌄ ]` quick-record pill with live recording timer (`[ ■ 01:23 | ⌄ ]`), and glides out on hover.
  - Automatically hides itself and the region frame from recordings (`WDA_EXCLUDEFROMCAPTURE` active only while recording, so other screenshot tools work normally when idle).
- **Three Capture Modes** / **三种录制模式**
  - **Full Screen** (`ddagrab` GPU zero-copy capture with 1-click multi-monitor switching).
  - **Region Frame**: Bandicam-style hollow click-through frame (blue when idle, vivid red while recording, amber when paused) with `720p / 1080p / 2K` quick presets; 100% OS-level click-through during recording so mouse edges never grab the border in games.
  - **Single Window**: Hover-to-highlight window picker backed by native **Windows Graphics Capture (WGC)** — captures hardware-accelerated browsers, editors, and games cleanly without yellow borders.
- **Native Audio Isolation & Multi-Track** / **原生音频内录、单窗口独立声音与分音轨**
  - **Zero virtual audio drivers needed** (WASAPI Loopback + Microphone with independent volume sliders and live VU meters).
  - **Window-Only Audio Isolation**: On Windows 10 (20348+) / Windows 11, captures audio exclusively from the target window's process tree, blocking system pings and background apps.
  - **Separate Audio Tracks**: Optional toggle to save System Audio (Track 1) and Microphone (Track 2) independently for post-editing, or mix cleanly into one track.
- **Hardware Encoding & Compact File Sizes** / **全显卡自动硬编与极小体积压缩**
  - Auto-probes real working GPU encoders: **NVIDIA NVENC** (H.264 / H.265 / AV1), **AMD AMF**, **Intel QSV**, with automatic CPU `x264` fallback.
  - Supports **MP4 / MKV**, lossless Pause/Resume segment concatenation, 5 quality tiers (`Ultra High` → `Tiny`), `15 / 30 / 60 / 120 fps`, and output downscaling (`Original / 1440p / 1080p / 720p`).
- **One-Click FFmpeg Setup & Bilingual UI** / **内置 FFmpeg 一键下载 & 中英双语**
  - Automatically detects system language on first run (**简体中文 / English**) with instant live switching in Settings.
  - If FFmpeg is not installed, prompts with a built-in one-click downloader (portable, no admin required) or local `ffmpeg.exe` picker.
  - Global hotkeys (`F12` Start/Stop, `Shift+F12` Pause/Resume, customizable) via low-level keyboard hook, plus optional Launch at Windows Startup.

---

## Download / 下载使用

Grab the latest binary from [Releases](https://github.com/RiverJhh/MiniCam/releases):

| Edition | File | Size | Requirements |
| :--- | :--- | :---: | :--- |
| **Standalone (Recommended)** / **独立免环境版** | `MiniCam-Standalone.exe` | ~71.5 MB | Windows 10/11 x64 (self-contained .NET 9, ready to run) |
| **Lite** / **极简轻量版** | `MiniCam-Lite.exe` | ~2.0 MB | Windows 10/11 x64 + [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/9.0) |

> Both editions automatically detect FFmpeg on startup and provide a one-click portable installer if missing.

---

## Build from Source / 从源码构建

### Prerequisites
- Windows 10/11 x64
- [.NET 9 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/9.0)

### Build Both Editions
```powershell
.\build-releases.ps1
```

Outputs:
- `releases\MiniCam-Standalone\MiniCam.exe` (self-contained compressed single-file)
- `releases\MiniCam-Lite\MiniCam.exe` (framework-dependent single-file, < 2 MB)

---

## License

MIT © [RiverJhh](https://github.com/RiverJhh)
