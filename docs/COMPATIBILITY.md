# OS & Steam Deck Compatibility

FFXIV + Dalamud is primarily developed and tested on **Windows 10 (2004+) / Windows 11**, where every feature works natively. On **Linux** (XIVLauncher.Core / Wine / Proton), **Steam Deck** (SteamOS), **macOS** (XIV on Mac / Wine / CrossOver), and **older Windows 10**, the plugin detects your environment automatically and enables built-in fallbacks where Windows-only APIs are unavailable.

> **Note:** Non-Windows platforms run FFXIV and Dalamud through Wine/Proton compatibility layers and are supported on a best-effort basis. The **Setup** tab in `/hachidori` shows your detected environment and any active fallbacks.

## Feature Matrix

| Feature | Windows 10 (2004+) / 11 | Linux / Steam Deck (XIVLauncher.Core) | macOS (XIV on Mac) | Automatic fallback |
| --- | --- | --- | --- | --- |
| **Native hover, speech bubbles, chat, stats, reader, search, Anki mining** | Full | Full | Full | — |
| **Voiced dialogue blur (`/hachidori blur`)** | Full | Full | Full | Frosted viewport blur, or translucent scrim if GPU viewport capture is unavailable |
| **Popup rendering** | Hachidori Web (WebView2) | Built-in ImGui renderer | Built-in ImGui renderer | Skips WebView2/DirectComposition on Wine & Gamescope (or if WebView2 Runtime is missing) and renders bundled Hachidori themes via ImGui |
| **Built-in dictionaries & Offline mode (`hdw_native.dll`)** | Full | Full | Full | Statically linked CRT (no VC++ redist required); falls back to live Hachidori if loading fails |
| **Freeze Frame (tooltips)** | Full (`Ctrl + Shift + F`) | Full (`/hachidori freeze` or hotkey; `B`/`○` exits) | Full | Dim readable text cards if GPU viewport capture is unavailable; `KeyState` fallback under Wayland/Gamescope |
| **Voice lines on cards** | Game-file voice + OST (default), or FFXIV-only live recording (process loopback) | Clean game-file voice + OST extraction (no background-app bleed) | Clean game-file voice + OST extraction | Direct FFXIV `.scd` voice + OST mix (matches in-game sliders) → WASAPI system loopback with auto-reconnect → optional local TTS |
| **Pronunciation audio** | Ogg/Opus/WAV + Media Foundation (MP3/AAC) via WASAPI | Ogg/Opus/WAV built-in; MP3/AAC via FFmpeg (auto-detected or one-click Download FFmpeg) | Ogg/Opus/WAV built-in; MP3/AAC via FFmpeg (auto-detected or one-click Download FFmpeg) | Media Foundation → cached FFmpeg fallback; WASAPI output → cached WinMM (`waveOut`) fallback |
| **Screenshots & animations** | JPEG + FFmpeg AVIF/WebP (with one-click download) or GIF | JPEG + FFmpeg AVIF/WebP (host or one-click download) or GIF | JPEG + FFmpeg AVIF/WebP (host or one-click download) or GIF | Auto-detects Windows, `~/.local/bin`, Flatpak `/run/host/usr/bin`, Homebrew & managed FFmpeg; falls back to pure-C# GIF encoder |
| **Dictionary & config file browsing** | Native Windows file dialog | In-game ImGui file browser (works in Gamescope) + POSIX path paste (`/home/...`, `~/...`) | In-game ImGui file browser + POSIX path paste | Auto-translates `/...` and `~/...` paths to Wine `Z:\...`; Gamescope copies external URLs/folders to clipboard |
| **Controller reading mode (`/hachidori pad`, backlog & voice replay)** | Full (+ DualSense/DS4 HID touchpad) | Full (+ Steam Deck trackpads via Steam Input mouse) | Full | Left stick, D-pad, and mouse/trackpad virtual cursor work everywhere; Windows HID touchpad safely disabled on Steam Deck |

## Steam Deck & Linux Tips

- **Recommended Steam Deck workflow (Gaming Mode):** Fresh Steam Deck installs automatically start on the **Low / Steam Deck** preset. Either choose **Built-in Dictionaries** in `/hachidori` → **Setup** (browse with the in-game file picker, paste `~/Downloads/...`, or one-click install JMdict / FFXIV Dictionary — no browser required), or link native Linux **Anki** + **Chrome** once in **Desktop Mode** and enable **Offline Sync** in **Connection**.
- **Localhost sharing:** Wine/Proton shares `127.0.0.1` with the Linux/macOS host (including standard Flatpak Anki/Chrome installs), so keep default host `127.0.0.1` and ports `8771`, `19633`, and `8765`.
- **Cross-hotbar macros:** Bind `/hachidori pad` (Controller mode), `/hachidori backlog` (Dialogue backlog), `/hachidori replay` (Repeat voice line), `/hachidori blur` (Voiced dialogue blur), and `/hachidori freeze` (Freeze Frame for tooltips) to cross-hotbar macros. In Freeze Frame, press **B / ○** (or click **Exit**) to resume.
- **Gamepad blocking & trackpads:** Enable **"Enable plugin gamepad input"** in Dalamud settings so `/hachidori pad` blocks game inputs while active. On Steam Deck, trackpads automatically glide the virtual cursor when mapped to mouse in Steam Input.
- **FFmpeg for MP3 audio & AVIF/WebP:** Auto-detects host FFmpeg (`/usr/bin/ffmpeg`, `~/.local/bin/ffmpeg`, `/run/host/usr/bin/ffmpeg`, `/opt/homebrew/bin/ffmpeg`), or click the one-click **Download FFmpeg** button in **Mining** / **Connection Doctor** (even on immutable SteamOS / Flatpak Steam Deck installs) to install a portable copy in the plugin config folder.
