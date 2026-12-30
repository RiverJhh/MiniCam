# MiniCam

Ultra-minimal, GPU-accelerated floating screen recorder for Windows 10/11 — no bloat, no watermarks, no time limits.  
极简、低占用的 Windows 10/11 悬浮录屏工具 —— 无广告、无水印、无时长限制。

---

## Screenshots / 界面预览

<p>
  <img src="assets/toolbar.jpg" alt="Floating Toolbar" width="460" />
</p>
<p>
  <img src="assets/edge-dock.jpg" alt="Edge Auto-Dock Pill" width="110" />
</p>
<p>
  <img src="assets/region-frame.jpg" alt="Region Capture Frame" width="720" />
</p>

---

## Features / 核心特性

- **Floating Pill & Edge Auto-Dock / 极简悬浮条与贴边收起**  
  Auto-docks into a compact `[ ● | ⌄ ]` pill with live timer; click the red dot to start/stop directly, hover to expand, and auto-hides itself during recordings.  
  自动贴边收起为 `[ ● | ⌄ ]` 小胶囊，免展开直接点红点录/停并显示计时，悬停滑出，录制中自动防入画。

- **3 Capture Modes / 三种录制模式**  
  Full Screen (multi-monitor GPU capture), click-through Region Frame (blue idle → red recording, 100% mouse pass-through while recording), and WGC Single Window capture.  
  全屏（多屏切换）、区域框选（待机蓝/录制红，录屏期间完全鼠标穿透防误触）、单窗口原生 WGC 录制。

- **Native Audio & Window Isolation / 原生内录与单窗口独立音频**  
  Zero virtual audio drivers; isolates audio from the target window only (Win10/11), with optional separate System + Mic audio tracks.  
  免虚拟声卡，支持单窗口模式仅录目标窗口音效（屏蔽其他提示音），可选系统声与麦克风独立分音轨保存。

- **GPU Encoding & Built-in Media Editor / 全显卡硬编与内置剪辑压缩**  
  Auto-detects NVIDIA NVENC (H.264 / H.265 / AV1), AMD AMF, Intel QSV, or CPU x264; includes a non-destructive post-recording editor for trimming, ratio-based size compression, audio toggle, MP4/MKV/GIF conversion with target MB budget, and side-by-side preview.  
  自动探测 N/A/I 显卡硬编，支持 MP4/MKV 与暂停无损续录；内置无损剪辑压缩工坊，可对录像裁剪长度、按比例压缩体积、开关音轨或一键转目标体积 GIF 并多版本同屏对比。

- **Zero-Setup & Bilingual / 开箱即用与中英双语**  
  Built-in one-click portable FFmpeg installer, auto-detected Chinese/English UI, global hotkeys (`F12` / `Shift+F12`), and optional launch at startup.  
  缺少 FFmpeg 自动弹窗一键安装，自动匹配中英双语（随时实时切换），支持全局快捷键与开机自启。

---

## Download / 下载使用

Download from [Releases](https://github.com/RiverJhh/MiniCam/releases):

| Edition / 版本 | File / 文件 | Size / 大小 | Notes / 说明 |
| :--- | :--- | :---: | :--- |
| **Standalone / 独立版** | `MiniCam-Standalone.exe` | ~71.8 MB | Recommended · Self-contained .NET 9 / 推荐，内嵌运行库双击即用 |
| **Lite / 轻量版** | `MiniCam-Lite.exe` | ~2.4 MB | Requires [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/9.0) / 需已装 .NET 9 |

---

## Build / 从源码构建

Requires Windows 10/11 x64 and [.NET 9 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/9.0):

```powershell
.\build-releases.ps1
```

## License

MIT © [RiverJhh](https://github.com/RiverJhh)
