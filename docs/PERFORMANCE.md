# Performance & Resource Use

What Hachidori for FFXIV costs in memory, CPU, GPU, disk and network, and which settings change it. Use it to decide whether the plugin fits your machine, and which features to turn off if it doesn't.

Figures come from the plugin's default settings and Windows 11 play sessions with WebView2 popups, offline mode, and 21 dictionaries (latest session: Hachidori 0.6.0 native engine, game-file voice, dialogue-scoped JPEG clip frames, and on-demand AVIF encoding). Measured values are marked *measured*. The others are worked out from buffer sizes in the code. Your numbers will differ with resolution, settings and dictionaries.

---

## At a Glance

| Part | Memory | CPU / GPU | Runs when | How to reduce it |
| --- | --- | --- | --- | --- |
| Text capture & hover lookups | A few MB | Tiny per frame; text is re-read only when it changes | Always | — |
| Popup window (WebView2, Windows) | ~300 MB private in separate processes while in use. Suspended after 20 s without a popup, when it holds ~22 MB of RAM (*measured*) | 0% when idle (*measured*) | From plugin load | Switch **Popup renderer** to **Built-in** |
| Voice lines | None with **Voice source: Game files** (default); ~11 MB (2-minute buffer) with **Live recording** | Reads the line's sound file when you mine | **Sentence audio** includes game voice | Keep **Game files** |
| Screenshots & voiced blur | One full-resolution copy of the game image in VRAM (continuous with **Voiced blur**; with **Animation** only around dialogue; screenshot-only uses one-shot captures) | One GPU copy per frame during those times | **Screenshot**, **Animation**, or **Voiced blur** on | Turn them off or use **Screenshot only** |
| Animated clips | ~16 MB with the default 4 clips cached, as JPEG frames | Screen sampling 12×/s while a dialogue line is being filmed; FFmpeg runs only when mining (default) | **Visual capture** set to an animation format | Smaller, shorter, lower FPS, or **Screenshot only** |
| Offline / Built-in dictionaries | Dictionary files mapped from disk, not copied into RAM | Prewarms in background at startup (16–42 ms warm, *measured*); only touches pages on lookups | Built-in mode, or whenever an up-to-date offline copy exists | — |
| Story text index | ~5.2 MB once a story line needs it (*measured*) | Built once per game version in ~2.7 s (376,868 lines, *measured*) on a low-priority thread; loads in <10 ms | A story line is on screen, or its voice or official translation is needed | Turn off **Prepare upcoming story lines** |
| Immersion stats | Small | Saves every 15 s, off the game thread | Always | — |

With everything on at default (**Balanced**) settings, expect up to **~48 MB at full caches** in the game process, plus **~300 MB in WebView2's own processes** while popups are in use (dropping to **~22 MB** after 20 s without a popup, or **~70 MB** total while idle; open `/hachidori` → **Performance** to see your live estimated ceiling scaled to your display aspect ratio and current cache usage). On Linux, Steam Deck and macOS the WebView2 part does not exist.

---

## Premade Presets

Open `/hachidori` → **Performance → Performance Presets** to switch hardware baselines in one click:

| Setting | Low / Steam Deck | Balanced *(default)* | High / Instant |
| --- | --- | --- | --- |
| **Popup renderer** | Built-in | WebView2 *(if supported)* | WebView2 *(if supported)* |
| **Animated clips** | Off | On (720 px, 12 FPS, 3 s) | On (960 px, 15 FPS, 4 s) |
| **Clip encoding** | On-demand | On-demand | On-demand |
| **Voice ring buffer** *(Live recording only)* | 45 s (~5 MB) | 120 s (~11 MB) | 240 s (~22 MB) |
| **Lookup / Segment / Audio caches** | 32 / 64 / 16 | 64 / 128 / 64 | 128 / 256 / 128 |
| **Line screenshot / Voice replay caches** | 8 / 8 | 24 / 24 | 60 / 60 |
| **Cached animated clips** | 2 | 4 | 20 |
| **Parallel FFmpeg encodes** | 1 | 1 | 2 |
| **History size** | 50 | 100 | 250 |
| **Est. ceiling (In-Game / Total w/ WebView2 active, 16:9)** | **~15 MB / ~15 MB** | **~48 MB / ~348 MB** | **~174 MB / ~474 MB** |
| **Est. ceiling w/ WebView2 asleep (after 20 s idle, 16:9)** | **~15 MB** | **~70 MB** | **~196 MB** |

Ceilings assume default **Game files** voice (add +5 / +11 / +22 MB when **Live recording** is enabled). With **Whole-line animations** (10 s cap) on a 21:9 ultrawide (`960×402`), the **High / Instant** ceiling is **~177 MB** in-game (**~477 MB** active / **~199 MB** with WebView2 asleep). Turn on **Show advanced** in **Performance** to tune any cache or buffer limit individually (setting a cache to `0` disables it), or click **Clear All Caches Now** to flush memory immediately.

---

## Frame Time

The plugin runs some work on every game frame. That work is kept small so it does not cost FPS:

- **Dialogue capture** reads the dialogue, subtitle and battle talk windows each frame. It compares the raw bytes with the previous frame and only parses text when they differ, so a line on screen costs one byte comparison per frame.
- **Hover lookups** only look at the game window directly under the mouse, not every window on screen. Controller mode and Freeze Frame scan more, but only while they are active.
- **Slow work stays off the game thread.** Lookups, dictionary loading, audio cutting, clip encoding, AnkiConnect calls and stats saving all run in the background. A slow Chrome, Anki or disk delays the popup or card, not your frame.
- **Mining does not wait for media.** The card button reacts at once and the card is saved with its text. Voice, screenshot, clip and translation are added to it in the background as each one is ready. *Measured* across 10 cards in a live session (TTS + OST, whole-line `960×402` AVIF, AI translation): initial card save median **~278 ms** (163–378 ms typical; occasional 3.4–4.6 s spikes when the browser extension fetches online audio/media), and full background media attachment finishes in **~2.0 s median** (1.6–2.5 s) off the game thread.

---

## Memory

### Popup window (WebView2)

On Windows, popups are drawn by a real Microsoft Edge WebView2 instance (the same engine as Edge), so Hachidori's themes match Chrome exactly. That is the largest single cost:

- Runs as about six `msedgewebview2.exe` child processes of FFXIV, not inside the game's own memory.
- *Measured:* ~300 MB private memory (~470 MB working set, which double-counts shared pages). Used 0 ms of CPU over 10 idle seconds. The overlay is hidden when no popup is open.
- After 20 seconds without a popup the page is suspended. *Measured:* working set 366 MB → 22 MB, and the next lookup reached the popup in 6–10 ms both awake and from suspended.
- Starts when WebView2 popups are enabled and shuts down immediately off-thread when switching to **Built-in** or the **Low / Steam Deck** preset, reclaiming the `msedgewebview2.exe` processes without needing a plugin reload.

**Built-in renderer instead:** In **Popup → Look, Renderer & Size** or **Performance → Quick Performance Controls**, switch **Popup renderer** to **Built-in (Themed)** or **Built-in (Minimal)**. Popups are then drawn with Dalamud's own UI, with no extra processes. You lose exact theme layout, custom CSS and theme scripts (see the [Feature Guide](FEATURES.md#popups--themes-webview2--imgui-fallback)). This renderer is always used on Linux, Steam Deck and macOS.

### Voice lines

**Voice source** under **Mining → Card Media → Show advanced** chooses where a card's voice comes from:

- **Game files** *(default)*: reads the line and its music from FFXIV's own sound files when you mine. Nothing is recorded, so it needs no buffer, the whole line is available before it has finished playing, and sound effects are left out.
- **Live recording**: keeps the last stretch of game audio and cuts the line out of it, sound effects included.

The live recording buffer:

- Stored as mono 16-bit 48 kHz audio at **~5.5 MB per minute** of buffer.
- Default buffer is 2 minutes, **~11 MB**. **Voice ring buffer (s)** under **Performance → Cache Sizes & Buffer Limits (Advanced)** sets it from 30 s to 5 min (**~3–28 MB**).
- The buffer has a fixed size and never grows. A shorter buffer means you cannot mine lines that played longer ago.

### Animated clips

The plugin films a few seconds of the screen when a dialogue line appears, so the line can become a short animated clip. It does not film between conversations.

- Each frame is stored as a JPEG of about 0.3 bytes per pixel. At the default 720 px wide on a 16:9 screen, that is **~85–90 KB per frame**.
- Filming keeps the clip length plus one second. Defaults (3 s at 12 FPS) mean ~48 frames, **~4 MB**, dropped again once no line needs them.
- High settings (1280 px, 24 FPS, 8 s) mean ~216 frames of ~270 KB, **~57 MB**, plus up to 96 MB of recent clips.
- By default (**On-demand when mining**), recent lines (4 by default, configurable via **Cached animated clips**) keep their frames in RAM and FFmpeg only runs when you mine. The clip is added after the card is saved, so you do not wait for it. *Measured* across 9 whole-line `960×402` AVIF clips (75–142 frames at 12–14 FPS): **~428 ms median** (331–453 ms) to encode, **65–283 KB** output (**~153 KB** median). **Pre-encode every line** runs FFmpeg for every line, mined or not.

### Offline & built-in dictionaries

Built-in and synced offline dictionaries are memory-mapped: Windows reads pages from disk when a lookup touches them, and can drop them under memory pressure. A large dictionary collection does not become an equal amount of RAM. Dictionaries prewarm on a background thread at startup so the first lookup has no cold stall (*measured* for 21 dictionaries: **16–42 ms** warm, ~1.0 s on a cold OS file cache).

With Chrome linked, lookups are answered from the offline copy whenever it holds the same dictionaries as Hachidori (**Setup → Dictionary Source → Read dictionaries from the offline copy when it is up to date**). *Measured* time to split a line into words: **6 ms** median from the offline copy vs **29 ms** through the browser in controlled tests; in a live 21-dictionary session averaging ~39 characters per line, **~14 ms** median for short lines (≤25 chars) and **~29 ms** median overall locally (vs **~43 ms** median through the browser), while upcoming story lines are pre-split before they appear. Settings, statistics, audio and cards still go through Hachidori.

### Story text index

Finds the game's own text row for a story line. It lets the plugin split the next few lines into words before they appear, find a line's voice file, and offer the official translation if you turn that on. The index (`story-text.bin`, **5.2 MB**, 376,868 lines) is built once per game version in **~2.7 s** (*measured*) and loads in under **10 ms** (*measured*).

### Everything else

Lookup results (64 by default), word segments (128), pronunciation audio (64), line screenshots (24), voice replays (24), and line history (100) are all capped and configurable under **Performance → Cache Sizes & Buffer Limits (Advanced)**. Stats keep capped lists (500 mined cards, 200 recent dialogue lines) and grow slowly with days played. *Measured:* **~625 KB** on disk for `stats.json` (plus optional `history.csv` ~1.1 MB and SQLite ~2.8 MB after extended play). Together these stay in the low tens of MB.

---

## CPU

- **Idle:** close to zero. With **Live recording**, the voice recorder thread wakes for each small packet of game audio. The stats saver wakes every 15 seconds and only writes if something changed.
- **Each dialogue line:** split into words in the background for stats. This is the same work as a lookup. For story lines, the next eight are prepared as well; turn that off with **Prepare upcoming story lines**.
- **Animated clips** default to **on-demand encoding** (`EagerEncodeClips = false`): recent line frames stay in RAM and FFmpeg only runs when you actually click `+` to mine, eliminating continuous CPU spikes during cutscenes. Cards are saved before the clip is ready in both modes, so pre-encoding does not make mining faster.
- **Performance Presets & Cache Limits:** Open `/hachidori` → **Performance** to pick a premade preset (**Low / Steam Deck**, **Balanced**, or **High / Instant**), view live cache usage, clear caches immediately, or tune lookup, segment, pronunciation audio, line screenshot, voice replay, and clip cache caps individually.
- **AI sentence translation** only runs when you mine a card. Local models (Ollama, LM Studio) use your own CPU/GPU for that moment.

---

## GPU

- **Screenshot, Animation, or Voiced dialogue blur on:** the plugin keeps a copy of the game image from before plugin windows are drawn, so cards show no popups and voiced blur samples the live scene cleanly. The copy is refreshed each frame while it is needed: all the time for **Voiced blur**, around dialogue for **Animation**, once per picture for **Screenshot**. It costs one full-resolution texture in VRAM (**~15 MB at 1440p, ~33 MB at 4K**) and a texture copy per frame. Both are freed about ten seconds after the last clip needed them.
- **Animation on:** the image is also scaled down and read back to system memory 12 times a second (at the default FPS) while a line is being filmed.
- **WebView2 popups** use their own GPU process. It only draws while a popup is visible.

---

## Disk

| Item | Size | Notes |
| --- | --- | --- |
| Plugin + offline engine | ~8.4 MB (*measured*) | `HachidoriFfxiv.dll` (~2.9 MB), `hdw_native.dll` (~4.1 MB), and bundled audio/WebView2 libraries (~3.0 MB zipped) |
| Offline / Built-in dictionaries | Same as in Hachidori / Yomitan | *Measured:* 21 dictionaries ≈ 766 MB (18 dictionaries ≈ 620 MB). Only changed dictionaries are downloaded on each sync. |
| WebView2 data | ~71–140 MB (*measured*) | Browser cache and profile in the plugin config folder (~71 MB in the latest session) |
| Hachidori Web bundle | ~4.5 MB per version (*measured*) | Cached copy of Hachidori's popup UI (~8.7 MB when keeping one previous version for rollback) |
| Story text index | ~5.2 MB (*measured*) | `story-text.bin` (376,868 lines), rebuilt after each game patch |
| Managed FFmpeg *(optional)* | ~130 MB (~115 MB download) | Only present if you click **Download FFmpeg** (`bin/ffmpeg.exe`); works on Windows and Wine/SteamOS |
| Stats | Hundreds of KB to a few MB | *Measured:* `stats.json` ~625 KB (saved every 15 s when changed). Optional `history.csv` (~1.1 MB) and SQLite (~2.8 MB) exports append as you read. |

All of it lives under `%AppData%\XIVLauncher\pluginConfigs\HachidoriFfxiv`. Screenshots, audio and clips are not saved there. They go straight to Anki through AnkiConnect. FFmpeg uses one short-lived temporary file per encode.

---

## Network

By default all traffic stays on your machine (`127.0.0.1`): Hachidori Relay in Anki, AnkiConnect, and a local TTS server if you set one up. Traffic leaves your machine only when:

- **Hachidori Web bundle sync** downloads Hachidori's popup UI from GitHub, if no matching browser extension is installed. It only installs releases checked for this plugin version, by SHA-256; **Sync Web UI** can install a newer one if GitHub's published digest matches. Turn off **Auto-sync Hachidori Web when Hachidori updates** (**Popup → Look, Renderer & Size → Show advanced**) to stop this.
- **One-click downloads** you trigger explicitly: **Install JMdict (EN)**, **Install FFXIV Dictionary**, or **Download FFmpeg** (a fixed build with a built-in SHA-256).
- **Pronunciation audio** sources point to online servers (e.g., JapanesePod101 or your configured Hachidori audio sources).
- **Sentence translation** uses a cloud provider (Gemini, Groq, OpenAI-compatible, Z.ai, DeepL). Only the sentence and nearby dialogue are sent, and only when you mine. **Prefer the game's official translation** (off by default) uses the game's own text for story lines instead.
- **The popup page itself** can only reach the plugin and the audio sources you have enabled in Hachidori. Themes and dictionary content cannot contact other sites. An enabled custom JSON audio source can name any site, so with one enabled the page may load from any site.
- **The GSM text feed** is off by default. When on, it listens on a local port (`6677`).

---

## Lighter Setups

**One-click presets:** Open `/hachidori` → **Performance** and pick **Low / Steam Deck**, or choose **Lightweight** / **Keep GSM** in **Setup**.

**Low RAM (8–16 GB):** Switch **Popup renderer** to **Built-in** (saves ~300 MB), keep animation on **Screenshot only** or default size with on-demand encoding, and leave **Voice source** on **Game files**.

**Weak CPU / Steam Deck:** Use the **Low / Steam Deck** preset (disables animations and WebView2, shrinks caches). If you still want animations, set GIF at 8 FPS and 480 px with **On-demand when mining**. Built-in / offline dictionaries avoid keeping Chrome open, which usually saves more than they cost.

**Lookups only, no mining:** Set **Visual capture** and **Sentence audio** to **Off** in **Mining → Card Media**. What remains is text capture, the popup and stats, which cost very little on their own.
