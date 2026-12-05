# 🚀 AniPlayer v1.0.1 Release Notes

> **AniPlayer — Minimalist, Ad-Free, Modern Hardware-Accelerated Media Player for Windows**

### 🛠️ What's Changed in v1.0.1
- **Upgraded Playlist Thumbnail Previews**:
  - Added fast, on-demand asynchronous thumbnail previews (powered by Windows Shell cache and a bounded in-memory LRU cache) to both the Media Library and the right-side Playlist drawer, with clear missing-file placeholders.
  - Added a 0.3s-debounced floating large thumbnail preview on hover with rounded corners tightly framed by the active theme border.
- **Fixed minor bugs when black bar cropping and background filling work together**:
  - **Decoupled States**: Fully separated Smart Fill (ambient blur) toggle and autocrop state machines to prevent mutual interference.
  - **Narrow-Edge Detection**: Added independent single-edge detection for thin bars (2–24px), preserving strict symmetric rules for larger bars.
  - **Watermark-Immune Memory Scanner**: Added raw memory screenshot scanning fallback (`screenshot-raw` via mpv) with logo tolerance filter, ensuring accurate black bar detection even with TV channel logos.
  - **Auto-Healing VO Crop Sync**: Registered `video-reconfig` and fill state observer in `autocrop.lua` to immediately self-heal and reapply crop on any aspect ratio change.
  - **On-Demand Recalculation**: Added hotkey `Shift+X` and right-click menu item for instant manual crop recalculation.
- **Playback & Usability Enhancements**:
  - **Resume-On-Load (断点续播) Reliability**: Optimized seek sequencing on large movie files using mpv native `start=` parameter and self-verifying retry logic to ensure robust resume across video switches.
  - **OSD Formatting Fix**: Fixed OSD bubble truncating hours (`01:07:58` instead of `07:58`).
  - **Deployment & Sync**: Enhanced `build-demo.ps1` with SHA-256 integrity verification against `C:\Program Files\AniPlayer\`, and added `grant-programfiles-sync.bat` for one-click permission setup.

### 📦 Downloads & Edition Selection

| Asset | Size | Recommended Environment |
| :--- | :---: | :--- |
| **`AniPlayer-v1.0.1-Win11-FrameworkDependent.zip`** | **~54 MB** | **Recommended for Windows 11**. Ultra-lightweight edition utilizing pre-installed .NET 8 desktop runtime. |
| **`AniPlayer-v1.0.1-Windows-x64-Self-Contained.zip`** | **~115 MB** | **Universal for Windows 10 & 11**. Bundled with complete self-contained .NET 8 runtime and Direct3D accelerators. Zero dependencies. |

---

### ✨ Key Highlights & Features

1. **Industrial-Grade Direct3D 11 / D3D11VA Hardware Acceleration**:
   - Powered by `libmpv` and FFmpeg rendering pipeline.
   - Smoothly decodes 4K / 8K / HDR / 10-bit HEVC, AV1, H.264, VP9, and WebM with 0 dropped frames and zero memory bloating.
2. **Comprehensive Network Streaming Protocols**:
   - Native support for **HLS (.m3u8)** with Adaptive Bitrate (ABR) and separated multi-audio track matching.
   - Support for **MPEG-DASH (.mpd)** and **HTTP-FLV** live streams.
   - Support for **RTSP / RTSPS** IPC security surveillance, **RTMP / RTMPS** broadcast streams, **SRT** broadcast-grade transport, and **UDP / RTP** multicast IPTV.
   - Pure RAM ring-buffering with adaptive caching and zero SSD wear.
3. **Modern XAML Dynamic Skinning & Theme Engine**:
   - Built-in themes: Esports Cyan, OLED Pure Black, Emerald Deep Forest, etc.
   - Full support for custom XAML/JSON skin packages with idle background video playback and background audio.
   - Built-in fault tolerance and automatic rollback to built-in themes upon syntax errors.
4. **Dedicated Vinyl Music Mode**:
   - Dedicated player view for MP3, FLAC, APE, WAV, and OGG lossless audio.
   - Dynamic turntable tonearm animation, LRC dynamic synchronized lyrics, and Night Mode dynamic range compression.
5. **Intelligent Black Bar Auto-Cropping & Ambient Blur Fill**:
   - Real-time video black bar detection to automatically crop cinematic and subtitle bars, combined with an ambient blurred background stretch mode (Smart Fill) to seamlessly eliminate black borders.
6. **Full Internationalization (i18n) & Zero Hardcoding**:
   - Out-of-the-box support for English and Simplified Chinese. 100% of UI texts and messages are externalized in JSON configuration files (`locales/`), allowing effortless community localization into any language.
7. **100% Clean, Ad-Free & Privacy-First**:
   - Zero built-in advertisements, no analytics, no background telemetry, and zero network connections during local playback (strictly requests network only when playing online streams or searching subtitles).
8. **Self-Contained & Portable**:
   - User configuration and playlists are safely stored in AppData. No registry modifications, fully green and portable.

---

### 🛡️ SHA-256 Checksums
```text
8673829d28689a60634c868bac58ea8362c6eb59f507207fbb376f9b342c38a7  AniPlayer-v1.0.1-Win11-FrameworkDependent.zip (Win11 Framework-Dependent)
3848eb763ec9d041de991d7aa58f15e30cf7633ee5b47c5ff129a3ecf7860d2e  AniPlayer-v1.0.1-Windows-x64-Self-Contained.zip (Self-Contained Standalone)
```

---

### 💬 Feedback & Community
- Official Website: [https://aniplayer.ai.studio/](https://aniplayer.ai.studio/)
- Issue Tracker: Feel free to submit feedback or bug reports on GitHub Issues!
