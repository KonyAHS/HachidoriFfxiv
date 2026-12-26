# Feature Guide

Detailed setup and behavior for Hachidori for FFXIV. For installation and a visual overview, see the [README](../README.md).

---

## Setup Tab, Settings Search & Connection Doctor

Open `/hachidori` (or `/hachidori config`) to access the settings window. The top bar includes live **Settings Search** (filtering across every tab), a **Show advanced** toggle to keep everyday options uncluttered, and per-tab reset controls.

The **Setup** tab opens automatically on first install and walks through four steps:

1. **Dictionary Source:** Choose **Built-in Dictionaries** (import Yomitan `.zip` dictionaries directly into the plugin with no browser extension required) or **Hachidori Browser Extension** (link with Chrome/Chromium via Hachidori Relay). Irrelevant settings stay hidden across the rest of the UI, and you can switch anytime.
2. **Mining Style:** Pick a starting preset:
   - **Keep GSM:** `Shift` hover + GSM WebSocket feed enabled; built-in media capture is collapsed so GSM doesn't duplicate captures.
   - **Lightweight:** `Shift` hover, still screenshots, and voice line clips with low CPU usage.
   - **Full Media:** Instant hover, on-demand animated clips, voice lines, and WebView2 popups.
3. **Dictionaries & FFXIV Pack:** Import Yomitan `.zip` archives, run **Import Yomitan settings…**, install **JMdict (EN)** or the **FFXIV Custom Dictionary** (37,840 terms & 190 portraits) in one click, or click **Try Sample Sentence** to test popups immediately.
4. **Connection Doctor:** Live multi-hop diagnostics for dictionaries, AnkiConnect, Hachidori Relay (when using Extension mode), WebView2, and FFmpeg — with one-click fixes including **Download FFmpeg** on Windows.

---

## Native Hover, Overhead Speech Bubbles & Popups

Hover directly over FFXIV dialogue (`Talk`), cutscene subtitles (`TalkSubtitle`), battle talk, quest tracker, chat logs, and **overhead NPC/player speech bubbles** (`_MiniTalk` / `Balloon`).

- **Overhead speech bubbles:** Toggleable via **Popup → Hover & Scanning → Speech bubbles**. Scanning respects UI depth layers so bubbles hidden behind foreground windows (such as ChatLog, Journal, or tooltips) do not hijack hover.
- **Scan key & advanced scanning:** Configure plain hover or a scan key (`Shift`, `Ctrl`, `Alt`) in **Popup → Hover & Scanning**. Turn on **Show advanced** for whole-word tokenizer hover, experimental other-window hover, scan length, max results, nested popup depth, and **Show hover target boxes (debug)**.

### Popups & Themes (WebView2 + ImGui Fallback)

By default on Windows, popups render **Hachidori's real browser UI** inside FFXIV via Microsoft Edge WebView2 over a click-through DirectComposition overlay (clicking or scrolling never steals OS focus from FFXIV):

- **Full upstream parity:** Every theme in Hachidori **Settings → Design** (Default and palettes, Nazeka, Plain, JL, Bee's Theme, Crystal with Grey/Beige/Retro Blue, and future upstream themes), opacity, custom popup CSS, pitch accent graphs, and dictionary images/SVGs render identically to Chrome.
- **Automatic bundle sync & smoke-test rollback:** Keeps a cached copy of Hachidori's web frontend matched to your host version (checking local Chrome/Edge/Brave/Vivaldi extensions first, otherwise downloading from `bee-san/hachidori` Releases), verifies rendering via a hidden post-boot lookup smoke test, and rolls back automatically if an update breaks.
- **In-game renderer & theme overrides:** Open `/hachidori` → **Popup → Look, Renderer & Size** to choose between **Hachidori Web (WebView2)**, **Built-in (Themed)**, and **Built-in (Minimal)**, or override the theme and colour variant for FFXIV only. Turn on **Show advanced** to add FFXIV-only CSS, point to a custom extension folder, or click **Sync Web UI**.
- **Built-in ImGui fallback:** Used automatically on Linux/Steam Deck/macOS, if WebView2 Runtime is missing, while syncing, or when a **Built-in** renderer is selected. Interprets bundled theme stylesheets for colors, vertical gradients, borders, shadows, Crystal's frame/crest, and headword styling (layout rules like flex/grid, CSS images, and theme JS are ignored). Maintainers can refresh fallback stylesheets with:

```powershell
python -I scripts/sync_hachidori_themes.py <extension folder>
```

---

## Voiced Dialogue Blur & Listening Practice

Practice listening comprehension by concealing FFXIV's native dialogue box whenever a line has localized voice acting:

- **Quick toggle:** Run `/hachidori blur` in chat or enable **Blur dialogue box when voiced** under **Reader → Voiced Dialogue & Listening**.
- **Frosted-glass overlay:** Blurs native `Talk`, `TalkSubtitle`, and optionally `_BattleTalk` boxes (and stays synced with the optional Reader overlay).
- **Non-spoken audio exemption:** Automatically skips non-spoken tracks such as Dragonspeak and creature audio whose `.scd` files are language-independent (configurable via **Except non-spoken audio**). Under **Show advanced**, you can also list specific **Excluded speakers**.
- **Reveal & tuning controls:** Choose **Reveal on mouse hover** (with a brief leave grace period), **Reveal when voice finishes**, **Include battle talk**, **Blur strength**, and **Scrim opacity**.
- **Voice-finished indicator:** Enabled by default under **Reader → Voiced Dialogue & Listening** (`Show indicator when voice line finishes`). Draws a small green check pip near the corner of the dialogue box once a voiced clip finishes, so you know when it is safe to advance without auto-advance.

---

## Freeze Frame for Tooltips

FFXIV hover tooltips (items, actions, traits, statuses) vanish as soon as you move the mouse away. **Freeze Frame** captures them for scanning:

1. Hover any item, skill, or UI element so its Japanese tooltip is visible.
2. Press **`Ctrl + Shift + F`** or run `/hachidori freeze`. (Change the hotkey in **Popup → Hover & Scanning → Freeze frame (tooltips)**: `Ctrl + Shift + F`, `Alt + F`, `Ctrl + Space`, `Pause / Break`, `F9`, `Shift + Middle Click`, or command-only.)
3. The plugin captures the screen and all visible native Japanese text blocks, prioritizing tooltips (`ItemDetail`, `ActionDetail`, `Tooltip`, `*Detail`, `*Tooltip`).
4. Hover any word on the frozen tooltip to look up, play audio, or mine to Anki. Use the top bar to **Show/Hide Boxes**, **Send to Search**, or **Exit**.
5. Press **`Esc`**, **`B / ○`** (gamepad), right-click outside a popup, or press the hotkey again to resume the game.

---

## Immersion Stats & Anki Card Feed

Run `/hachidori stats` to view progress across **Session**, **Today**, **7 Days**, **30 Days**, and **All Time**:

- **Rank, streaks & KPIs:** FFXIV immersion rank with lifetime character XP bar, current/best daily streaks, total Japanese characters (with kanji % and reading equivalents), lines & pace (chars/hr and active time), Anki cards mined, and unique kanji encountered (% of Joyo kanji).
- **Overview & Goals:** Daily characters bar chart (marking mining days), 30-day heatmap, 24-hour Immersion Clock with reading persona, source breakdown (Dialogue, Battle Talk, Chat), and MSQ/expansion progress goals.
- **NPC Dialogue:** Chattiest NPCs leaderboard (click any NPC to open their dictionary entry & portrait) plus a filterable, hoverable Recent NPC Dialogue Feed.
- **Top Words & Kanji:** **Most Parsed Non-Trivial Words** (filters particles, pronouns, auxiliaries, and single kana), **Most Looked Up / Nemesis Words**, and a clickable **Kanji Encountered** grid.
- **Anki Cards:** Browse cards mined in FFXIV (`IMG`, `AUDIO`, `ANIM`, `TL` badges, pitch/frequency, hoverable sentence, **Open in Anki**) or switch to the live **Latest from AnkiConnect** feed.
- **Achievements (36 milestones across 5 categories):** Retroactively evaluated from all-time stats across **Reading Milestones**, **Dialogue & NPCs**, **Kanji & Vocabulary**, **Anki Mining**, and **Streaks & Habits**.
- **Data import & export:** Import/export reading history for **exSTATic**, **Rubi**, **GSM**, **Kechimochi**, **Tidepool**, **Telly**, and **SubMiner**, plus live `history.csv`, SQLite (`VACUUM INTO`), and JSON exports.

---

## Built-in Dictionaries, Yomitan Import & Offline Mode

You can run completely standalone using the bundled `hdw_native.dll` engine (`hoshidicts`), or link with Hachidori in Chrome with optional offline sync.

### Standalone (Built-in Dictionaries)

1. In `/hachidori` → **Setup** or **Connection → Built-in Dictionaries**, click **Import Yomitan `.zip`…** (or paste a `.zip` path under **Show advanced**) to compile Yomitan dictionaries directly into the native engine, or click **Install JMdict (EN)** and **Install FFXIV Dictionary** for one-click setup.
2. Manage imported dictionaries in **Connection → Built-in Dictionaries**: toggle enabled state, reorder priority (`↑` / `↓`), or remove (`×`).
3. **Import Yomitan settings (`Import Yomitan settings…`):** Import a Yomitan Settings JSON backup (**Yomitan → Settings → Backup → Export Settings**) from **Setup**, **Connection**, or **Mining → Anki Card Mapping**. Copies your Anki deck, note type, field mappings (translating standard Yomitan and JPMN/Lapis Handlebars markers), duplicate/tag settings, scan preferences, and dictionary priority order — with multi-profile switching when the backup contains multiple profiles.

### Hachidori Extension + Offline Sync

1. With Hachidori linked via Hachidori Relay, open **Setup** or **Connection → Hachidori Browser Extension** and click **Enable Offline Sync** (or **Sync Now** later).
2. On each reconnect, the plugin compares dictionary revisions, downloads only changes, and keeps lookups, audio, and Anki mining working when the browser is closed.
3. While the browser is linked, lookups use the offline copy as long as it matches Hachidori's dictionaries, because that is faster. Turn off **Read dictionaries from the offline copy when it is up to date** in **Setup → Dictionary Source** to always ask the browser.

### Engine parity & caveats

- **Engine parity:** Uses Hachidori's compiled `hoshidicts` engine (`hdw_native.dll`) with matching ranking order and bundled KANJIDIC/kanwa furigana tables.
- **Anki mining:** Renders either your Hachidori template or the plugin's built-in **Standalone Template** (with presets for **Lapis**, **JPMN**, **Senren**, **Kaishi**, and **Smart Auto-Map**) and writes directly via AnkiConnect — including inline SVG `{pitch-accent-graphs}` / `{pitch-accent-graphs-jj}` and `overwrite` duplicate updates.
  - Duplicate checking in offline/standalone mode uses Anki's first-field check rather than Hachidori's word index.
  - Templates using *Smaller Anki cards* still require Chrome.
- **Audio:** Uses Audio URL and Yomitan JSON sources directly (defaults to JapanesePod101 in standalone mode; browser speech requires Chrome).
- **Other limits:** Lookup counts sync on the next Chrome link; NPC picture edits require Chrome. If Hachidori updates to a newer dictionary format than the bundled engine, incompatible dictionaries stay live-only until the plugin updates.

---

## Card Media: Screenshot, Voice, TTS, Animation & Translation

Configure card media under `/hachidori` → **Mining → Card Media**:

- **Visual capture:** Choose **Off**, **Screenshot only (lightweight)**, **Animated AVIF (smallest)**, **Animated WebP**, or **Animated GIF (no FFmpeg needed)** — plugin windows (popups, reader, stats) are automatically excluded. Optionally check **Also keep still screenshot (uses separate GIF field)** so animations don't replace your picture field.
- **One-click managed FFmpeg:** AVIF and WebP auto-detect FFmpeg on `PATH`, WinGet, GSM's folder, `~/.local/bin`, Flatpak `/run/host/usr/bin`, Homebrew, or host Linux/macOS paths under Wine. If FFmpeg isn't installed yet (including on immutable SteamOS / Flatpak Steam Deck setups), click **Download FFmpeg** in **Mining → Card Media** or **Setup → Connection Doctor** to install a portable copy into the plugin config folder (`bin/ffmpeg.exe`). Without FFmpeg, animations fall back to the built-in GIF encoder.
- **Mining does not wait:** The card is saved with its text right away. Voice, screenshot, clip and translation are added to it in the background.
- **Sentence audio (Voice line + TTS):** Takes voiced FFXIV lines and their music straight from the game's own `.scd` sound files, on every platform and without recording. Set **Voice source** to **Live recording** (Show advanced) to cut the line out of the game's sound instead, sound effects included; that isolates FFXIV's audio on Windows 10 2004+ and otherwise uses auto-reconnecting WASAPI loopback. Optionally falls back to **VOICEVOX**-compatible local TTS (VOICEVOX, AivisSpeech, etc.) or a custom TTS URL for unvoiced lines.
- **Game OST injection for TTS:** Enable under **Mining → Card Media** (when TTS is active) to blend FFXIV's active background music / Orchestrion track behind generated TTS clips. Pick an **OST balance** (Subtle, Balanced, Prominent, follow in-game sliders, or a custom level); every track is matched by perceived loudness and swells are held back so the voice stays clear, and **Preview** plays the result. Optionally respects game BGM mute.
- **Card creation toast:** Enable **Show notification when a card is created** for a Dalamud toast confirmation on every mined card.
- **AI sentence translation (`Mining → AI Sentence Translation`):** Uses GSM-style prompts with surrounding dialogue context via **Gemini**, **Groq**, **OpenAI-compatible APIs**, **Ollama**, **LM Studio**, **Z.ai**, **DeepL**, or your local **Codex** / **Claude Code** CLI login. Both CLIs run without tools, and Codex ignores your own Codex configuration.
- **Official translation (off by default):** **Prefer the game's official translation** uses the published English, German or French text for story lines and your AI provider for everything else. The localisation often says something quite different from the Japanese line.

### Anki Card Mapping

Open **Mining → Anki Card Mapping** to configure [AnkiConnect](https://ankiweb.net/shared/info/2055492159) (`2055492159`) with live deck, note type, and field dropdowns:

- **One-click presets & importers:** Apply **Lapis**, **JPMN**, **Senren**, **Kaishi**, or **Smart Auto-Map**, or import directly via **Import Yomitan settings…** or **Import Settings from GSM**.
- **Media & translation fields:** Map *Sentence Audio*, *Animation / GIF*, and *Translation* fields directly via live AnkiConnect dropdowns (or leave on Auto-detect).
- **Dry-Run Preview:** Click **Dry-Run Preview** to inspect exactly what a sample FFXIV card will write to every field before adding a real note.
- **Advanced AnkiConnect settings:** Turn on **Show advanced** to configure custom AnkiConnect URLs and **AnkiConnect API key**.

---

## GameSentenceMiner (GSM) Integration

Open the dedicated **GSM** tab in `/hachidori`:

### Import from GameSentenceMiner

Click **Import Settings from GSM** (auto-detects `%AppData%\GameSentenceMiner\config.json`) or **Browse config.json…** for portable installs. Copies your GSM:
- **Anki Card Mapping:** Note type, deck, `available_fields` smart auto-map, and explicit field bindings (word, sentence, sentence furigana, picture, sentence audio, video/animated clip, game name, and translation).
- **AI translation settings:** Provider, models, API keys, prompts, and target field.
- **AnkiConnect URL & FFmpeg path.**

### Live Text Feed (WebSocket Bridge)

If you want [GameSentenceMiner](https://github.com/bpwhelan/GameSentenceMiner) (or another local hook consumer) to receive live game text:

1. Open **GSM → Live Text Feed (WebSocket Bridge)** and enable **Publish text for GSM**.
2. Choose a preset (toggling checkboxes switches to **Custom**; optionally prepend speaker names):

   | Preset | Sends |
   | --- | --- |
   | Dialogue only | Dialogue, cutscene subtitles, battle talk |
   | Dialogue & popups *(recommended)* | Above + yes/no prompts and choice menus |
   | Everything including chat | Above + selected chat channels (including other players) |

3. Keep port `6677` (`Textractor`) if free, or pick `2333` (`LunaTranslator`), `9001` (`Agent`), or a custom port.
4. Confirm a connected client in the **GSM** tab, then click **Send test line**.

Lines are sent locally as `{"sentence":"…"}`. Website origins are refused, while local programs can connect.

---

## Controller Mode, Dialogue Backlog & Voice Replay

Read dialogue and UI windows from the couch with a gamepad. While active, the plugin captures controller input so FFXIV ignores it, and returns control on exit.

### Entering & requirements

- **Recommended:** Bind `/hachidori pad` to a cross-hotbar macro so FFXIV doesn't react to the activation press.
- **Controller trigger:** Hold or press **Back / Select** (customizable button/combo and **Hold** vs **Press** style under `/hachidori` → **Controller**). Using the same trigger again exits controller mode.
- **Toggle keybind:** Optional single-press keyboard / extra-button bind under **Show advanced** (supports `F13`–`F24`, mouse 4/5, and modifier chords — ideal for controller back paddles or Steam Deck grip buttons).
- **Dalamud setting:** Enable **"Enable plugin gamepad input"** in Dalamud settings so controller mode can block game input (the hint bar warns if off).

### Cutscene Voice Repeat (`/hachidori replay`)

Replay the latest cached voiced dialogue line instantly without opening controller mode:

- Configure a dedicated gamepad button/combo (**Press** or **Hold**, optional **Only during cutscenes / dialogue**) under **Controller → Cutscene Voice Repeat**.
- Under **Show advanced**, bind a keyboard/mouse/back-paddle replay keybind (`F13`–`F24`, Mouse 4/5, modifier chords) or remap the in-controller-mode replay button (`R3` by default).
- Also available via `/hachidori replay` (alias `/hachidori repeat`) and inside the Dialogue Backlog.

### Dialogue Backlog (`/hachidori backlog`)

On-demand dialogue history drawer (alias `/hachidori history`) for scanning, looking up, replaying voice lines, and mining earlier lines with cached screenshot previews and media badges (works with both gamepad and mouse):

- Open inside controller mode with **L3** (remappable) or anytime with `/hachidori backlog`.
- Under **Controller → Display & Behavior → Show advanced**, configure **Auto-open backlog in cutscenes** (when opening controller mode with no dialogue box on screen), **Pin line on auto-advance**, **Include chat in backlog**, and **Hide screen tint while active** (removes Dalamud's dark overlay tint during controller mode).

### Default controls

All action bindings and PlayStation/Xbox labels are customizable under **Controller → Remap Controller Buttons (Advanced)**.

| Input (Xbox / PlayStation) | Action |
| --- | --- |
| **Left Stick** | Glide virtual cursor across visible dialogue and UI windows |
| **Touchpad** *(optional)* | Direct virtual cursor steering (DualSense / DualShock 4) |
| **D-pad** | Step word by word (◀▶) and line by line (▲▼) |
| **Right Stick** | Scroll popup |
| **A / ✕** | Look up word *(when auto-scan is off)*, or add entry to Anki |
| **X / □** | Play pronunciation audio |
| **Y / △** | Toggle word / character mode |
| **LT / L2** · **RT / R2** | Previous / next dictionary entry |
| **RB / R1** | Dive into popup for nested lookups (supports WebView2 child popups) |
| **LB / L1** | Cycle open UI windows (or back out of a nested popup layer) |
| **L3** | Open / close Dialogue Backlog |
| **R3** | Replay current / latest voice line |
| **B / ○** | Close popup *(when auto-scan is off)*, back out of nested popup, or leave mode |
| **Back / Start** | Leave mode |

Turn off **Auto-scan under cursor** under **Controller → Display & Behavior** if you prefer moving the cursor freely and pressing a button (**A / ✕** by default, remappable) to open the popup. Exits automatically when dialogue closes (configurable).

---

## Performance Presets & Cache Controls

Open `/hachidori` → **Performance** to tune memory and CPU use without hunting through tabs:

- **Premade presets:** Switch between **Low / Steam Deck**, **Balanced**, and **High / Instant** in one click.
- **Live footprint & cache clearing:** View estimated in-game buffer RAM, WebView2 process RAM, and live cached counts (lookups, audio, screenshots, clips, voice replays), or click **Clear All Caches Now**.
- **Clip encoding mode:** Defaults to **On-demand when mining (Low CPU)** so FFmpeg only encodes when you actually mine a card. The clip is added after the card is saved, so **Pre-encode every line** does not make mining faster.
- **Granular limits (Advanced):** Tune individual cache caps (lookup, word segment, pronunciation audio, line screenshots, voice replays, animated clips, parallel FFmpeg encodes, voice ring buffer, and history size) — set any cache to `0` to disable it. See [Performance & Resource Use](PERFORMANCE.md) for full details.

---

## NPC Pictures, Reader & Diagnostics

- **NPC pictures (`/hachidori pictures`):** Click the camera button on a popup to crop an NPC screenshot into one shared **FFXIV NPC pictures** dictionary on your Hachidori host. `/hachidori pictures` lists, removes, and merges older single-picture dictionaries. Source images live in the plugin's `npc-pictures` config folder and rebuild the dictionary on each edit (requires Hachidori linked dictionary import support).
- **Katakana player name:** Configure your character's katakana reading in **Reader → Captured Text & Player Name** so sentences, TTS, and mined cards read naturally.
- **Health check & crash-surviving diagnostics:** Run `/hachidori diag` (alias `/hachidori health`) for an instant in-game status summary of UI capture, speech bubbles, voiced blur, voice detection, WebView2, relay protocol, and MSQ index. Run `/hachidori logs` to export a redacted debug log and locate the durable session log that persists across crashes.
