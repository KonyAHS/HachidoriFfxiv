# Changelog

All notable changes to **Hachidori for FFXIV** are documented in this file.

> **Release policy:** Every release MUST have a `## v<version>` section below with bullet-point feature descriptions. Both `./build.ps1 -Verify` and the GitHub Actions release workflow enforce this and refuse to publish releases without feature notes.

## v2.6.0

Cards save at once, voice comes straight from the game's sound files, popups sleep when idle, and a security hardening sweep locks down keys, downloads, WebView2, and CLI translation.

### Mining & Media
- **Cards save immediately:** The card button reacts at once and the card is saved with its text, while voice, screenshot, animated clip, and translation attach in the background.
- **Voice from the game files:** Voiced lines and their music are read directly from FFXIV's own `.scd` sound files by default instead of running a continuous live audio buffer. **Voice source → Live recording** brings back live recording with sound effects.
- **Lighter clips:** Dialogue-scoped screen capture films only around active dialogue and stores queued clip frames as JPEGs instead of raw bitmaps, drastically reducing RAM usage.
- **Optional official translation:** **Prefer the game's official translation** uses FFXIV's published English, German, or French text for story lines (off by default; AI translation remains the default).

### Lookups, Popups & Performance
- **Faster lookups with Chrome linked:** Reads dictionaries from the synced offline copy whenever it matches Hachidori's dictionaries, and updates the bundled native engine (`hdw_native.dll`) to Hachidori 0.6.0.
- **Prepared story lines:** Builds a compact game-text index (`story-text.bin`, ~5.2 MB) once per game patch and pre-splits upcoming cutscene lines into words before they appear.
- **Popup sleeps when unused:** Suspends the WebView2 page after 20 seconds without a popup (~366 MB → ~22 MB) and wakes it on the next lookup, with live sleep status shown in `/hachidori` → **Performance**.
- **Tighter cache defaults & updated estimates:** Smaller default lookup caches, on-demand clip encoding across all presets (including **High / Instant**), and updated performance figures in `docs/PERFORMANCE.md` calibrated from live sessions.
- **Cleaner Settings layout:** Moved rarely changed tuning options into **Show advanced** so everyday tabs stay focused.

### Security
- **Encrypted API keys:** Translation, AnkiConnect, and Jiten API keys are encrypted with Windows DPAPI for your local account. Re-enter them if you copy your config to another PC or downgrade to an older version.
- **Checked downloads & pinned CI:** Automatic popup UI updates only install releases reviewed for this plugin version, managed FFmpeg uses a fixed build verified by SHA-256, and release workflows pin GitHub Actions by commit SHA.
- **Restricted popup network access:** The WebView2 popup can only reach the local plugin bridge and audio sources enabled in Hachidori; themes and dictionary content cannot contact other sites.
- **Locked-down Codex CLI translation:** Runs without shell, file, browser, or plugin tools and ignores custom local Codex configuration.

## v2.5.0

Music under TTS now sits at a predictable level on every track, with simple presets and a preview you can hear.

### TTS + OST Balance
- **OST balance presets:** Choose **Subtle**, **Balanced** (default), **Prominent**, **Follow in-game sliders**, or a **Custom level** under **Mining → Card Media** instead of guessing a number.
- **Same loudness on every track:** Music is measured by perceived loudness (ITU-R BS.1770) and matched to the voice, so quiet, bass-heavy, and bright tracks all sit at the same level. Sudden swells are held back. Clean game-voice + BGM cards use the same matching.
- **Fixed OST that was too loud when matching in-game sliders:** A low in-game Voice slider could raise the music to the same loudness as the TTS voice. Equal sliders now give the Balanced level, and matching never goes above Prominent.
- **Audible preview:** **Test TTS** is now **Preview** and plays the sample line mixed with the current music, exactly as a card would save it.
- **Existing settings:** Slider matching and custom levels are kept. If you never changed the old default level (now Prominent), you move to Balanced.

## v2.4.1

Kechimochi auto-sync now works when Hachidori runs on more than one PC.

### Kechimochi Auto-Sync
- **Per-machine daily logs:** Each PC now owns its own daily Kechimochi log through a `[Hachidori sync:<machine>:YYYY-MM-DD]` note marker, so two PCs syncing the same day no longer overwrite each other and Kechimochi adds their totals together.
- **Copied history is counted once:** When stats.json was copied from another PC, days that machine already synced with identical totals are skipped instead of being logged twice.
- **Seamless upgrade from v2.4.0:** Logs created with the old machine-less marker are adopted and relabeled automatically, without creating duplicates.

## v2.4.0

Automatic daily immersion stats syncing to Kechimochi.

### Kechimochi Auto-Sync
- **Daily Kechimochi sync:** Keeps one Kechimochi log per logical day up to date with Hachidori's character count, active duration, line count, and mined-card count (syncs every 5 minutes while playing when changes are detected, with a manual **Sync now** button).
- **Safe coexistence with GSM:** Identifies Hachidori-created logs with a `[Hachidori sync:YYYY-MM-DD]` note marker so updates happen in place and logs written by other tools (such as GSM) for the same media title are left untouched.
- **Configurable target settings:** Added **Sync automatically**, **Kechimochi address**, and **Media title** (defaulting to `ファイナルファンタジーXIV`) under **Stats → Data → Auto-sync to Kechimochi**, automatically finding or creating the matching media entry in Kechimochi.

## v2.3.0

i+1 and unknown vocabulary highlighting powered by Jiten.moe and Anki, controller auto-focus targeting, one-click Known/Ignore popup actions with keybinds and Jiten sync, and aspect-aware performance memory estimates.

### Vocabulary Highlighting (i+1 & Jiten.moe)
- **i+1 & unknown word highlighting:** Highlights unknown and i+1 candidate words directly across native dialogue, subtitles, battle talk, speech bubbles, Reader, Dialogue Backlog, menus, and optionally the chat log, with customizable underline/background styles and colors for **i+1**, **Unknown**, **Due/Leech**, and **Learning** words.
- **Jiten.moe & Anki known-word sources:** Supports **Jiten.moe** (via API key), **Anki** (via AnkiConnect query + automatic tracking of words mined this session), or both combined, alongside optional Jiten frequency-rank caps, katakana word filtering, proper-noun filtering, and an **Only show in mining mode** toggle.
- **Controller auto-focus for mining targets:** Entering controller mode can automatically jump straight to the first highlighted i+1 or unknown word in dialogue, subtitles, battle talk, speech bubbles, or backlog without snapping to unrelated UI menus.

### Popup Known & Ignore Controls
- **One-click Known & Ignore buttons in popups:** Both native ImGui and embedded WebView2 popups can mark words as **Known** or **Ignored** (with individual toggles to show or hide each button), maintain local known and ignored word lists, and optionally sync changes directly to Jiten.moe (`neverForget` and `blacklist`).
- **Keyboard & controller popup shortcuts:** Added configurable keyboard shortcuts (`Mark word known`, `Ignore word`) and controller button bindings in **Keybinds** that work on any open popup even when the inline buttons are hidden, with brief on-screen confirmation notices.

### Performance Estimates, Diagnostics & Repo Hygiene
- **Aspect-aware memory estimates & pooled frame diagnostics:** Scales animated clip memory ceilings to the live display aspect ratio, refines eager-encode clip RAM estimates across presets, and adds pooled frame-buffer stats to diagnostic exports.
- **Repository organization (#30):** Moved contributor guidelines, changelog, third-party notices, and local deploy scripts into dedicated `.github/`, `docs/`, `licenses/`, and `scripts/` directories.

## v2.2.0

Visual Keybinds tab, whole-line dialogue animations, responsive Settings UI, and a core module refactor with a broad performance sweep across capture, hover, popups, and diagnostics.

### Keybinds, Setup & UI
- **Visual Keybinds tab (#29):** New **Keybinds** tab with an interactive controller diagram showing every mapping, conflict detection, remappable controller buttons, keyboard shortcuts, macro commands, and one-click keybind reset.
- **Streamlined Setup flow (#29):** **Setup** now includes performance presets and offline dictionary management, controller and GSM options are grouped with their related tabs, and setup status and accent styling are clearer.
- **Responsive Settings & controller hint placement:** Config controls and text layout adapt to narrow windows and larger fonts, and controller hints gain configurable positioning (**Auto** by default) plus a compact mode.

### Whole-Line Animations
- **Whole-line dialogue animations (#28):** Optional mode that records an animated clip from the start of a dialogue line until it ends, voice playback settles, or a configurable duration limit is reached, with bounded frame and raw clip memory, measured capture FPS used when encoding, and matching performance estimates and diagnostics.
- **FFXIV dictionary update (#28):** Refreshed the bundled FFXIV custom dictionary assets.

### Refactor & Performance
- **Core module refactor (#29):** Split oversized implementations across capture, media, Anki, and UI into focused components and extracted shared host utilities and stats aggregation (~27k fewer lines).
- **Non-blocking D3D11 frame readback (#29):** Animated capture now pipelines GPU frame readback and pools frame buffers, removing large-object-heap churn from the clip ring (237 MB → ~16 KB allocated in benchmarks).
- **Faster hover, chat, and popups (#29):** TTL-cached hover layouts, decoding only visible native chat rows, UTF-8 sound path filtering, a cached offline snapshot, no per-frame RichText/font cache thrashing, and prewarmed offline dictionaries and Anki state at startup so the first popup opens faster (18-dictionary load: 594 ms on first lookup → 27 ms at startup).
- **Lower per-frame overhead (#29):** Batched asynchronous diagnostic log writes and trimmed per-frame draw and polling work; the headless benchmark suite runs ~4.5× faster with ~90% fewer managed allocations.

## v2.1.3

Security hardening sweep across WebView2, downloads, offline dictionaries, CLI/URL handling, and diagnostic logs, alongside live MSQ progress tracking and voiced dialogue blur toggle controls.

### Security Hardening
- **WebView2 sandbox, origin & RPC bridge hardening:** Added a strict Content-Security-Policy to the embedded WebView2 host (`host.html`), disabled page-world user scripts and `customJavaScript` / `new Function` execution, gated WebView2 DevTools behind `DEBUG` builds, enforced exact `https://ffxiv-host.local/host.html` origin checks on navigation and `WebMessageReceived`, routed `NewWindowRequested` through sanitized external URL handling, stripped `anki.apiKey` and `userScripts` from projected settings snapshots, and enforced an explicit RPC `(target, type)` allowlist.
- **Bundle & FFmpeg download integrity and zip-bomb defense:** Verified SHA-256 checksums for managed FFmpeg downloads (`.sha256`) and GitHub Hachidori bundle releases (`asset.digest`), restricted downloads and redirects to trusted HTTPS hosts, enforced streaming byte and file count caps during downloads and zip extraction, rejected path traversal and reparse points/symlinks, verified PE `"MZ"` magic bytes for extracted `ffmpeg.exe`, and strictly validated local Chromium extension manifests.
- **Offline path confinement, stream caps & SSRF protection:** Confined offline dictionary folders and imported Yomitan `.zip` staging paths strictly inside their base directories, added streaming size caps for offline sync downloads/extractions, WebSocket frames (64 MB), audio fetches (16 MB), and FFmpeg decoded PCM output, and blocked remote `custom-json` audio providers from redirecting to loopback or private network addresses.
- **CLI injection, URL validation, Anki `{url}`, log redaction & SIMD bounds:** Validated CLI translator model names against a strict allowlist and blocked batch metacharacters on `.cmd`/`.bat` wrappers, enforced credential-free `http://`/`https://` URLs across translation, AnkiConnect, and GSM imports/pushes (requiring HTTPS for non-loopback translation endpoints with API keys), restricted Anki `{url}` anchor links to HTTP/HTTPS, extended diagnostic log redaction to DeepL and Groq keys, added explicit bounds checks to SIMD `GameFrames.ToRgba`, and added the `SecurityChecks` regression test suite.

### Live MSQ Tracking & Voiced Blur Controls
- **Live MSQ progress & expansion/patch-arc estimates:** Resolves expansion and patch-arc Japanese character estimates directly from installed FFXIV game data and automatically tracks your current MSQ quest position in **Stats → Goals**.
- **Controller & keyboard voiced dialogue blur toggles:** Added configurable controller button/combo and keyboard shortcut bindings to either toggle global voiced dialogue blur on/off or reveal/re-blur the active voiced dialogue line with foreground status feedback.

## v2.1.2

Major Unix, Linux, Steam Deck (SteamOS / Gamescope), and macOS compatibility improvements, plus Anki mining and media/capture reliability hardening.

### Linux, Steam Deck & macOS Compatibility
- **Clean game-file voice + OST extraction on Unix & macOS:** When Windows per-process audio loopback is unavailable (Linux, Steam Deck, macOS, and pre-2004 Windows 10), confirmed voiced lines now extract clean voice + OST directly from FFXIV `.scd` game files matching your in-game sliders—eliminating Discord/browser audio bleed, enabling voice cards out of the box on macOS, and skipping the ~23 MB loopback ring buffer when native voice hooks are active.
- **Auto-reconnecting audio loopback:** `GameAudioRecorder` now reconnects with bounded backoff if the audio output stream is interrupted (e.g., Bluetooth headphones, HDMI dock changes, or Steam Deck suspend/resume) instead of stopping permanently.
- **In-game ImGui file browser & POSIX path support:** Dictionary `.zip`, Yomitan settings `.json`, and GSM `config.json` browsing now uses Dalamud's in-game `FileDialogManager` under Wine/Gamescope (starting in `Downloads` / `~/.config`), and all path inputs auto-translate pasted `/...` and `~/...` POSIX paths to Wine `Z:\...` paths.
- **One-click managed FFmpeg & expanded Unix discovery:** Enables the one-click **Download FFmpeg** button under Wine/Proton (essential for immutable SteamOS and Flatpak Steam Deck installs), checks the real plugin config directory (`~/.xlcore/...`), scans `~/.local/bin/ffmpeg`, Flatpak `/run/host/usr/bin/ffmpeg`, Homebrew, and Nix paths, and detects extensionless GSM `ffmpeg`.
- **Steam Deck defaults, viewport clamping & Gamescope hygiene:** Fresh Steam Deck installs automatically start on the **Low / Steam Deck** preset, popups and Settings/Stats/NPC Capture windows clamp cleanly to 1280×800 screens, external URLs and folder paths copy directly to the clipboard in Gamescope instead of opening hidden Wine windows, Windows HID touchpad polling is disabled on Steam Deck (where trackpads work via Steam Input mouse), and Windows-only WebView2 controls are hidden on Wine.
- **Wine/Wayland input, audio, WIC & privacy fixes:** Added `L*`/`R*` modifier fallbacks to `GamepadNavigator.IsOsKeyDown` for chorded keybinds under Wayland/Gamescope, cached failed Wine Media Foundation and WASAPI backends per session to eliminate per-click pronunciation latency, added a Wine WIC `ImageQuality` screenshot retry fallback, auto-detected host Unix GSM/SubMiner/Telly databases, and redacted Unix host home paths (`$HOME`, `Z:\home\...`, `/Users/...`) in `/hachidori logs`.

### Reliability, Anki Mining & Media Hardening
- **Anki mining & media pipeline hardening:** Hardened offline Anki mining (`OfflineAnkiMiner`), AnkiConnect error/media handling, capture/hover stability, WebView2 lifecycle & bundle sync, dictionary image loading, touchpad/freeze-frame/controller cleanup, and added stress regression test coverage.
- **Documentation updates:** Updated README GSM forwarding docs, refreshed the Setup tab screenshot, and updated compatibility, feature, performance, and troubleshooting guides.

## v2.1.1

Performance optimization sweep across the Low / Steam Deck and High / Instant extremes, accurate performance preset memory estimation, configurable Voice / BGM audio mixing for mined cards, and comprehensive diagnostic log exports.

### Performance Sweep (Low & High Extremes)
- **Low / Steam Deck & per-frame optimizations (#24):** Releases the persistent `AutoUpdate` GPU backbuffer copy when animations and voiced blur are off (using one-shot captures for screenshots), shuts down `msedgewebview2.exe` off-thread immediately when switching to Built-in / Low (~300 MB reclaimed without reload), replaces FIFO caches with O(1) bounded LRU caches that trim immediately on preset/limit changes without wiping warm entries, eliminates per-frame GC allocations across `LineTimeline`, `RichText`, `EntryView`, `PopupManager`, `GamepadNavigator`, `NativeTextHover`, `NameKana`, and `Japanese.DistributeFurigana`, and fixes an O(gap) AFK silent-gap clearing stall in `AudioRing`.
- **High / Instant & media encoding pipeline optimizations (#25):** Adds generation-aware bounded LRU caches for offline WebView2 RPCs (`HachidoriWebAdapter`), zero-allocation WebView2 idle checks and immutable rect snapshots, AVX2/SSSE3 SIMD `GameFrames.ToRgba` packing (~5.5× faster at 960p), single-write FFmpeg frame piping (540× fewer syscalls per clip), an event-driven encode pool honoring `MaxConcurrentEncodes` with bounded queued raw frames, SIMD audio DSP, and a 2.8–5.5× faster built-in `GifEncoder`.
- **Accurate performance preset memory estimation & switching (#26):** Accounts for in-flight raw RGBA clips during eager encoding (`min(MaxCachedClips, MaxConcurrentEncodes)`), scales encoded clip estimates by format (AVIF / WebP / GIF) and dimensions, matches `GameFrames` even-height rounding (`& ~1`), scales screenshot cache estimates by width/quality, displays live per-preset MB estimates on all three preset tiles, restores `CaptureGif` and `FollowHachidoriTheme` cleanly when switching back from Low / Minimal, and wires immediate performance updates to advanced sliders.

### Voice / BGM Audio Mixing & Detailed Diagnostics
- **Configurable Voice / BGM mix on mined voice cards:** Lets you keep FFXIV's live in-game audio mix (`Same as in-game`), extract clean voice + clean OST from game files at a custom BGM level (`Clean voice + custom BGM level`), or extract pure dry dialogue voice (`Clean voice only`), and adds live in-game BGM / Voice slider matching for clean SCD fallbacks and TTS OST mixing.
- **Detailed diagnostic log exports (schema v2):** Expands `/hachidori logs` and **Export Debug Log** with per-frame timing & slow-frame hitch telemetry (`PerfTelemetry`), GC & ThreadPool health, cache hit/miss/eviction metrics, live buffer footprints vs configured caps, UI addon interop health, a dedicated warnings/errors ring that survives debug traffic, and rotating session log files on disk (`DiagnosticReport`).

## v2.1.0

Major feature and usability release introducing a guided Setup & Settings overhaul, Chrome-free Built-in Dictionaries with Yomitan and GSM settings import, voiced dialogue blur for listening practice, overhead speech bubble hover, a Performance presets tab, and 36 immersion achievements.

### Setup Overhaul, Built-in Dictionaries & Standalone Anki Mining
- **Guided Setup tab, Settings Search & Connection Doctor (#21, #22):** Redesigned `/hachidori` with a **Setup** onboarding tab (**Dictionary Source** picker, **Mining Style** presets — *Keep GSM*, *Lightweight*, *Full Media* — and one-click **Connection Doctor**), live cross-tab **Settings Search**, and contextual tab filtering that hides irrelevant options.
- **Standalone Built-in Dictionaries (no Chrome required) (#21):** Import Yomitan `.zip` dictionaries directly into `hdw_native.dll` via file picker or path, toggle/reorder/remove local dictionaries in **Connection**, and install **JMdict (EN)** or the **FFXIV Custom Dictionary** in one click.
- **Unified Anki Card Mapping & Dry-Run Preview (#21):** Adds live AnkiConnect deck, note type, and field dropdowns with one-click presets (**Lapis**, **JPMN**, **Senren**, **Kaishi**, **Smart Auto-Map**), inline SVG pitch-accent graphs (`{pitch-accent-graphs}` / `{pitch-accent-graphs-jj}`), offline `overwrite` duplicate updates, and **Dry-Run Preview** to inspect a sample card before adding a note.
- **One-click managed FFmpeg download (Windows) (#21):** Downloads and extracts `ffmpeg.exe` directly into the plugin config folder from **Mining → Card Media** or **Connection Doctor** for AVIF/WebP animated clips.

### Yomitan & GameSentenceMiner (GSM) Import
- **Import Yomitan settings JSON (`Import Yomitan settings…`):** Imports Yomitan Settings backups (*Settings → Backup → Export Settings*) from **Setup**, **Connection**, or **Mining → Anki Card Mapping** to copy your Anki deck, note type, field templates (translating Yomitan and JPMN/Lapis Handlebars markers), duplicate/tag settings, scan preferences, and dictionary priority order — with multi-profile switching.
- **Dedicated GSM tab & full GSM Anki field mapping:** Promotes **GSM** to an always-visible settings tab with **Import Settings from GSM** (auto-detecting `%AppData%\GameSentenceMiner\config.json` or browsing to a portable install) to copy GSM's Anki note type, fields, media/translation targets, AI provider/keys/prompts, AnkiConnect URL, and FFmpeg path alongside the live WebSocket bridge.

### Listening Practice & Overhead Speech Bubbles
- **Voiced dialogue blur & voice-finished indicator (`/hachidori blur`, #23):** Renders a click-through frosted-glass blur over native voiced dialogue (`Talk`, `TalkSubtitle`, and optionally `_BattleTalk`, synced with the Reader overlay) with hover reveal, reveal-after-voice, adjustable blur strength and scrim opacity, automatic exemption for non-spoken audio tracks (such as Dragonspeak), custom excluded speakers, and a default green check pip when a voiced line finishes. Also adds **Hide screen tint while active** in controller mode.
- **Native hover for overhead speech bubbles:** Discovers visible `_MiniTalk` and `Balloon` speech-bubble addons and scans their text nodes with UI depth-layer checks so bubbles behind foreground windows (ChatLog, Journal, tooltips) do not hijack hover, configurable via **Popup → Hover & Scanning → Speech bubbles**.

### Performance Controls, Immersion Achievements & Docs
- **Performance tab, presets & on-demand clip encoding (#21):** Adds a dedicated **Performance** tab with **Low / Steam Deck**, **Balanced**, and **High / Instant** presets, live estimated RAM/VRAM footprint and cache counts, **Clear All Caches Now**, granular cache/buffer limits (Advanced), and defaults animated clips to **on-demand encoding** (`EagerEncodeClips = false`) to eliminate background FFmpeg CPU spikes during cutscenes.
- **Expanded Immersion Achievements (36 milestones across 5 categories):** Expands `/hachidori stats` achievements across *Reading Milestones*, *Dialogue & NPCs*, *Kanji & Vocabulary*, *Anki Mining*, and *Streaks & Habits*, evaluated retroactively from all-time history.
- **Refreshed screenshots & documentation:** Refreshed README screenshots in WebP and updated feature, performance, compatibility, troubleshooting, and FFXIV dictionary guides to cover all new tabs and workflows.

## v2.0.5

Quick dialogue voice replay, controller dialogue backlog, durable build-stamped diagnostics, consistent Anki template resolution, and expanded FFXIV raid dictionary coverage.

### Voice Replay & Controller Dialogue Backlog
- **Quick voice line replay (`/hachidori replay` / `/hachidori repeat`):** Caches recent voiced lines for instant replay via slash command, a configurable keyboard/mouse/back-paddle keybind (e.g., `F13`–`F24`, Mouse 4/5, or modifier chords), a dedicated cutscene gamepad button/combo (`Press` or `Hold` trigger style, cutscene-only option), or inside controller mode and the dialogue backlog.
- **Controller-first dialogue backlog (`/hachidori backlog` / `/hachidori history`):** On-demand dialogue history drawer for scanning, looking up, replaying voice lines, and mining previous lines with cached screenshot previews and media badges (works with both gamepad and mouse). Includes configurable bindings (`L3` history, `R3` replay voice by default) and options for auto-opening backlog, pinning on dialogue advance, and including chat lines.
- **Improved dialogue capture:** Refined dialogue and voice line capture heuristics to preserve lines cleanly across dialogue transitions and associate cached media reliably.

### Anki Mining & FFXIV Dictionary
- **Consistent Anki template resolution across backends:** Passes the selected Anki template ID through status, preflight, submit, and browse across both live Hachidori and Offline Mode, and closes open popups cleanly when switching backends.
- **Expanded FFXIV JP–EN dictionary (`2026.11.24.1`, 37,840 entries):** Added Japanese raid calls, localized Savage mechanic names (Eden's Promise and Asphodelos), Ninja/gameplay terms, treasure map grades (`G1`–`G14`), and expanded materia entries.

### Diagnostics & Release Hygiene
- **Durable build-stamped diagnostics:** Persists session logs (stamped with plugin commit/dirty state, DLL SHA-256, FFXIV version, Dalamud version, and native engine manifest) to survive crashes, forwards throttled errors/warnings to `dalamud.log`, correlates requests with operation IDs and durations, and fingerprints repeated exceptions.
- **Enforced release feature logs:** Added `CHANGELOG.md` and automated release-notes validation in `./build.ps1 -Verify`, `scripts/package-release.ps1`, and `.github/workflows/release.yml` so every release must include curated feature descriptions before publishing.

## v2.0.4

Reliability, controller navigation, audio isolation, and patch-day resilience release for Hachidori for FFXIV.

### Controller & Embedded WebView2 Popup
- **Controller dive in WebView2 popups (#8):** Navigate definitions inside browser-style WebView2 popups with a gamepad, dive into nested child popups, step back layer by layer, auto-scroll active entries, and display the controller cursor underline above the overlay.
- **WebView2 DOM resilience & automatic rollback (#14):** Added shadow-root and geometric popup detection fallbacks so mouse hover and hit-testing survive upstream Hachidori CSS/tag renames. A hidden post-boot lookup smoke test now verifies rendering before marking a bundle healthy, automatically rolling back to the last known-good bundle (with cache-busting) if an update breaks.

### Voice Recording, Mining & AnkiConnect
- **Clean voice recording without pronunciation bleed (#8):** Tracks plugin and WebView2 pronunciation playback (`PluginAudioTracker`) and extracts clean game voice audio directly from FFXIV `.scd` files via Lumina (`ScdVoiceExtractor`) whenever pronunciation overlaps a voiced line, while masking pronunciation audio from the RMS fallback detector.
- **Complete AnkiConnect API key support (#8):** Propagates Hachidori's configured `anki.apiKey` (plus an optional override in *Settings → Mining → Advanced → AnkiConnect & Fields*) across `MediaMiner`, `AnkiCardFeed`, connection tests, and offline batched `multi` media uploads.
- **Resilient voice detection & hot-patch overrides (#14):** Increased `SoundManager.SoundDataPool` polling to ~25 Hz as a responsive co-primary detector alongside native hooks, added an amber status indicator in *Settings → Mining* if voice hooks fail to attach, and exposed optional signature override fields for patch-day fixes without a rebuild.

### Patch-Day Resilience, Diagnostics & Future Expansions
- **New `/hachidori diag` command (#14):** Prints a one-command in-game health summary covering UI capture nodes, voice detection mode, WebView2 smoke test/fallback status, relay protocol state, and MSQ index (also included in exported diagnostic logs).
- **Hardened FFXIV UI capture (#14):** Switched `AddonTalk` to geometric text-node selection (preserving short lines and transition frames), added `AddonTalkSubtitle` fallback, dynamically discovers all loaded `ChatLogPanel` addons, and uses `DepthLayer` alongside name heuristics for tooltip detection.
- **Hachidori Relay protocol hardening (#14):** Added protocol version range negotiation, capability checks, actionable handshake mismatch errors mentioning Offline Mode fallback, and a 2-second close-handshake timeout to prevent stalled disconnects.
- **8.0+ expansion readiness & Canary CI (#14):** Dynamically registers future MSQ expansions from Lumina's `ExVersion` sheet with updated JP/EN quest genre filtering, and adds a daily Canary CI workflow testing against Dalamud staging (`stg`) and the latest upstream Hachidori web releases.

### Stability & Architecture
- **Shutdown cleanup fix (#8):** Fixed mismatched event unsubscriptions in `HachidoriService.Dispose()`.
- **Zero-debt layered architecture & codebase cleanup (#15–#20):** Extracted `DalamudServices`, eliminated all namespace and type dependency cycles into a strict layered DAG, organized `Media` and `ConfigWindow` into cohesive modules, simplified popup/relay/OST internals, and enforced architectural rules in CI with `HachidoriFfxiv.ArchCheck`.
- **Curated release notes workflow:** Updated `.github/workflows/release.yml` to publish annotated tag notes automatically on release tags.

## v2.0.3

Sentence mining and dictionary glossary accuracy release for Hachidori for FFXIV.

### Anki Mining & Lookup Context
- **Mine full FFXIV sentences:** Normalizes the hovered text box (joining line wraps, keeping paragraph breaks as spaces, and trimming whitespace), remaps the lookup offset before opening the popup, and restores the full text-box sentence during Anki preflight, batch preflight, and submission when Yomitan/Hachidori splits at a terminator.
- **Preserve all dictionary glossaries:** Restores every dictionary's glossary when a per-dictionary theme narrows `term.glossaries`, keeping the clicked dictionary first for `{glossary-first}` templates.
- **Accurate popup anchoring:** Anchors the hidden lookup target with an inline before/target layout so the embedded popup lines up precisely with the hovered Japanese character.
- **Regression coverage:** Added automated checks covering lookup context normalization and Anki mining enrichment.

## v2.0.2

Native game voice detection, BGM OST tracking fixes, batched Anki preflight, configurable controller triggers, and early-encounter FFXIV character descriptions.

### Voice Detection & BGM OST Injection
- **Native game voice line detection:** Hooks `LoadSoundFile` and `PlaySpecificSound` (paired with `SoundManager` pool monitoring) to detect real cutscene and battle voice lines directly from FFXIV instead of relying only on RMS loudness heuristics.
- **Lumina `.scd` voice duration reading:** Reads voice `.scd` durations directly from game headers so consecutive voiced lines and loud background music record clean game audio rather than falling back to TTS.
- **BGM OST tracking fix:** Fixed `BGMSystem` scene detection (stopped treating `PlayState == 0` as paused, ignored inactive `BgmId == 0` and sentinel `9999`, and prioritized active Orchestrion playback) so game OST injection mixes cleanly behind TTS clips.

### Anki Mining & Controller Mode
- **Batched Anki preflight & mine notifications:** Batches Anki duplicate/preflight checks for faster popup responses and adds an optional Dalamud toast notification when a card is mined (`Show notification when a card is created`).
- **Configurable controller triggers & manual scan mode:** Added **Hold** vs **Press** controller trigger modes, an optional keyboard/mouse/back-paddle toggle keybind (`F13`–`F24`, Mouse 4/5, modifier chords), and a toggle to disable automatic cursor scanning so you can move the cursor freely and press a dedicated Look up button (`A / ✕` by default).

### Dictionary & Documentation
- **Early-encounter FFXIV character descriptions (`2026.11.23.1`):** Added 192 spoiler-conscious character introductions drawn from each character's first encounters (also surfaced on matching name variants) to `FFXIV-Hachidori-JP-EN.zip`.
- **Performance & resource guide:** Added `docs/PERFORMANCE.md` documenting memory, CPU, GPU, disk, and network costs for each feature along with lightweight presets for low-end PCs and Steam Deck.

## v2.0.1

### What's Changed
- **Dalamud installer polish:** Shortened the `/hachidori` help text shown in `/xlplugins` (use `/hachidori help` for the full command list), set the GitHub repository icon in the plugin manifest, and removed the unused **Open** button from the installer entry.
- **Reader overlay off by default:** Automatically disables the optional reader overlay once when migrating settings from earlier builds so native hover is the clean default.

## v2.0

Major release introducing the embedded Hachidori Web popup, Freeze Frame tooltip scanning, cross-platform compatibility fallbacks, and an expanded Immersion Stats suite.

### Embedded Hachidori Web Popup & Freeze Frame
- **Real Hachidori Web popup (#3):** Runs Hachidori's web frontend inside FFXIV via an embedded WebView2 host and bridge with automatic bundle sync, delivering full theme, layout, audio, and nested-lookup parity.
- **Freeze Frame capture (`Ctrl + Shift + F`) (#3):** Freezes the screen and visible item, skill, and status tooltips so you can hover and mine them without them vanishing, with configurable hotkeys and improved native chat alignment and segmentation caching.

### Cross-Platform Compatibility & Dictionary Shortcut
- **Linux (Wine/Proton), Steam Deck & macOS fallbacks (#3):** Automatic platform detection with ImGui popup fallback, WinMM/FFmpeg audio fallbacks, and system loopback recording.
- **In-game FFXIV dictionary shortcut:** Added detection and a direct download shortcut for `FFXIV-Hachidori-JP-EN.zip` in settings.

### Immersion Stats & Ecosystem Support
- **Expanded stats dashboard:** Adds Goals, MSQ/expansion progress, NPCs, Words, Anki, and Achievements tabs.
- **Ecosystem import/export:** Supports exSTATic, Rubi, GSM, Kechimochi, Tidepool, Telly, and SubMiner with a live `history.csv` and SQLite log.
- **Persistence & responsiveness:** Single-writer persistence with duplicate-safe batch retries, `VACUUM INTO` SQLite exports (capturing WAL rows), full `Clear all` cleanup, and off-draw-thread snapshots and file actions.

### Media, Versioning & Docs
- **Game OST injection for TTS:** Optionally blends the active game BGM behind generated TTS clips.
- **Encoder throttling:** Limits concurrent background animation encodes to two and cancels encodes for evicted clips.
- **2.x versioning & docs:** Switched to `2.x` versioning (`v2.0`, assembly `2.0.0.0`) and refreshed `README.md` with demo visuals and dedicated feature, compatibility, and troubleshooting guides under `docs/`.

## v0.1.7.3

Major feature release adding Offline Mode, built-in Anki media mining, Hachidori popup themes, Controller Reading Mode, Immersion Stats, and the Patch 7.58 FFXIV dictionary.

### Offline Mode & Native Engine
- **Built-in native lookup engine (`hdw_native.dll`):** Compiles Hachidori's lookup engine (`hoshidicts` + `bindings.cpp`) natively with matching result tie-breaking order and bundled KANJIDIC/kanwa furigana tables.
- **Automatic sync & seamless fallback:** Syncs dictionaries and settings whenever Chrome/Hachidori is linked, then keeps lookups, URL/JSON pronunciation audio, and Anki mining (via AnkiConnect using your Hachidori template and glossary renderer) working when Chrome is closed.
- **Native source publishing:** Publishes `native-source.zip` with the patched native sources alongside release assets.

### In-Game Anki Media Mining & AI Translation
- **Game media capture (no GSM required):** Captures clean game screenshots (plugin UI hidden), records game-only voice lines via Windows process loopback (speech-trimmed, leveled, Ogg Opus), generates VOICEVOX/custom-URL TTS for unvoiced lines, and background-encodes animated line clips (720p / 12fps AVIF or WebP via FFmpeg, with built-in GIF89a fallback).
- **Sentence translation:** Supports Gemini, Groq, OpenAI-compatible APIs, Ollama, LM Studio, Z.ai, DeepL, and local Codex/Claude Code CLIs with GSM prompt templates and **Import from GSM**.

### Hachidori Themes & SVG Images
- **Hachidori popup themes (#1):** Follows your selected Hachidori theme (Default palettes, Nazeka, Plain, JL, Bee's Theme, Crystal), opacity, and custom CSS, with a new **Theme** settings tab and automatic 4.5:1 text contrast adjustment.
- **SVG dictionary images:** Renders SVG assets such as Daijirin badges and KanjiVG stroke diagrams directly in popups.

### Controller Mode & Immersion Stats
- **Controller reading mode (`/hachidori pad`):** Step word-by-word or character-by-character over dialogue, battle talk, and subtitles with D-pad/stick, navigate UI windows with a virtual cursor/touchpad, dive into nested popups, and customize controller bindings.
- **Immersion Stats & Anki card feed:** Dedicated window tracking reading, lookups, NPCs, and mining activity alongside recent Anki cards and settings reset controls.

### Hover, Chat, Dictionary & Performance
- **Native chat hover fixes (#2):** Restricted hover to the active chat tab/panel, aligned hitboxes with native chat rows while scrolling, and improved line-wrapped segmentation, interior particle handling, character-mode lookup, and popup scroll reset.
- **NPC pictures & Patch 7.58 dictionary:** Consolidates NPC portraits into a single Hachidori dictionary and updates `FFXIV-Hachidori-JP-EN.zip` (now attached directly to releases) to `2026.11.22.1` (Patch 7.58) with expanded character coverage and optimized portraits.
- **Settings & performance:** Added an **Advanced settings** toggle to keep everyday options uncluttered, reused capture buffers, computed themes asynchronously, and trimmed unused audio library code.

## v0.1.7.0

### What's Changed
- **Crisp Japanese text at every size:** Rasterizes the Japanese face of Noto Sans CJK at each exact pixel size drawn rather than scaling a single font texture (fixing blurriness below 25px with Dalamud's default AXIS font).
- **Consistent rendering:** Applies across headwords, definitions, furigana, and chips in both popups and the reader overlay, with whole-pixel bold offsets for cleaner rendering.

## v0.1.6.0

### What's Changed
- **Chat hover fix:** Read chat text directly from `ChatLogPanel` addons (fixing cases where hovering the outer `ChatLog` window returned no text) and treat each chat message as its own sentence for cleaner lookups and sentence extraction.
- **Opt-in GameSentenceMiner (GSM) text feed:** Added a loopback WebSocket feed with content and port presets (off by default).
- **Documentation:** Expanded `README.md` with feature overview and credits.

## v0.1.5.0

Initial custom-repository release of **Hachidori for FFXIV** (Dalamud API 15, Windows).

### Highlights
- **Native hover lookups:** Hover Japanese dialogue, subtitles, battle talk, and chat directly in game for dictionary popups with furigana, pitch accent, frequency tags, kanji info, and nested lookups powered by Hachidori via Hachidori Relay.
- **Flexible scanning & overlays:** Plain hover or optional scan key (`Shift`/`Ctrl`/`Alt`), plus an optional reader/history overlay (`/hachidori reader`) and manual search window (`/hachidori search`).
- **Pronunciation & Anki mining:** Play dictionary audio and mine words straight to Anki using your configured Hachidori template.
- **NPC pictures & player names:** Crop NPC screenshots into a linked Hachidori dictionary and render natural katakana readings for your character's name.
- **Optional FFXIV JP–EN dictionary:** Includes the build tooling and dataset in `dictionaries/ffxiv/` for FFXIV names and terminology.
