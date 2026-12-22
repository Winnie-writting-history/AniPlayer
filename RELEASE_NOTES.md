# 🚀 AniPlayer v1.0.1 Release Notes

> **AniPlayer — Minimalist, Ad-Free, Modern Hardware-Accelerated Media Player for Windows**

### 🛠️ What's Changed in v1.0.1
- **Resumable & Encrypted HLS Stream Saving**:
  - Added persistent resumable downloading (`.anni_part` + atomic `.anni_part.meta.json` sidecar) for Direct HTTP/HTTPS, HLS (`.m3u8`), and DASH (`.mpd`) streams, preserving partial progress across app exits, track switches, and transient network errors.
  - Added **2 MB overlap-rewind HTTP Range verification** (`ETag` + `TotalBytes` + leading 64 KB prefix match) and local tail SHA-256 checkpoints to prevent tail corruption.
  - Added full **HLS `#EXT-X-KEY:METHOD=AES-128` + `#EXT-X-MEDIA-SEQUENCE`** automatic CBC decryption with cached 16-byte keys, preventing encrypted `.m3u8` streams from being saved as unreadable ciphertext.
  - Added **GBK / GB18030 smart URL percent-decoding** so Chinese stream titles in query strings save with clean filenames instead of garbled text.
  - Tuned checkpoint writes to gentle **10s / 32 MB (min 3s gap)** intervals with a **256 KB** write buffer for smooth, low-overhead SSD I/O.
- **Media Library Sorting, Import & Multi-Select**:
  - Added Name and Date ascending/descending sort toggles in the Media Library.
  - Added deduplicated **"From Playlists"** import inside playlist Edit mode.
  - Enabled multi-select in the left playlist pane with batch play/delete/clear actions and confirmation dialogs.
- **UI & Usability Refinements**:
  - Unified windowed and fullscreen bottom control bars to a compact **68px** height (preserving icon sizes), rounded the inactive progress bar right cap, and unified top/bottom bar divider beams (`ThemeFlareBeamBrush`).
  - Added clock emoji (`🕒`) prefix to the top-right clock display and localized the brightness reset button tooltip.
  - Fixed autocrop window aspect-ratio auto-fitting race condition, restored `Ctrl+V` clipboard paste on custom idle-video/slideshow skins, and fixed `popupIdleHint` focus/Z-order handling so it hides cleanly when AniPlayer loses focus or minimizes.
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
| **`AniPlayer-v1.0.1-Win11-FrameworkDependent.zip`** | **~53 MB** | **Recommended for Windows 11**. Ultra-lightweight edition utilizing pre-installed .NET 8 desktop runtime. |
| **`AniPlayer-v1.0.1-Windows-x64-Self-Contained.zip`** | **~112 MB** | **Universal for Windows 10 & 11**. Bundled with complete self-contained .NET 8 runtime and Direct3D accelerators. Zero dependencies. |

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
85d2a0441e11ab527e7ef782796d7168e0a1ec1dc38f1dd4314c5b1d2802fd39  AniPlayer-v1.0.1-Win11-FrameworkDependent.zip (Win11 Framework-Dependent)
4d8f9f5b78e6e6e1d3ebfc056746bc14d9b02517a41bc34ba378ceea06c1231b  AniPlayer-v1.0.1-Windows-x64-Self-Contained.zip (Self-Contained Standalone)
```

---

### 💬 Feedback & Community
- Official Website: [https://aniplayer.ai.studio/](https://aniplayer.ai.studio/)
- Issue Tracker: Feel free to submit feedback or bug reports on GitHub Issues!
