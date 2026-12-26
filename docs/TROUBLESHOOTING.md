# Troubleshooting & Limits

## Common Issues

| Symptom | What to check |
| --- | --- |
| **No host connected** | Check **Setup → Connection Doctor** for the exact failing hop. If using **Hachidori Browser Extension**, keep Anki and Chrome running, verify **Sharing through Anki** in Hachidori **Settings → Sharing**, and run `/hachidori reconnect`. Or switch **Dictionary Source** to **Built-in Dictionaries** in **Setup** to run without Chrome. |
| **Popups using ImGui instead of Hachidori Web** | Automatic on Linux, Steam Deck, and macOS (WebView2 + DirectComposition is Windows-only). On Windows, check **Popup → Look, Renderer & Size** in `/hachidori`, verify **Popup renderer** is set to **Hachidori Web (WebView2)** and **Microsoft Edge WebView2 Runtime** is installed, then click **Sync Web UI**. |
| **No popup on hover** | Check your **Scan key** in **Popup → Hover & Scanning**, verify FFXIV's text language is Japanese, and enable **Show hover target boxes (debug)** under **Popup → Hover & Scanning → Show advanced**. |
| **Speech bubbles not hovering** | Enable **Speech bubbles** in **Popup → Hover & Scanning**. Bubbles hidden behind foreground windows (such as ChatLog, Journal, or tooltips) are intentionally ignored so they don't hijack hover. |
| **Voiced dialogue blur not working / blurring dragons** | Toggle with `/hachidori blur` or check **Reader → Voiced Dialogue & Listening**. Run `/hachidori diag` to verify voice detection is active. Non-spoken audio (e.g., Dragonspeak) is skipped when **Except non-spoken audio** is on; add specific NPC names to **Excluded speakers** under **Show advanced**. |
| **Tooltip vanishes before hovering** | Press `Ctrl + Shift + F` (or run `/hachidori freeze`) while the tooltip is open to scan it in Freeze Frame. |
| **No chat popup** | Enable **Include chat** in **Popup → Hover & Scanning** and **Chat** in **Reader → Captured Text & Player Name**. Lines with inline icons can offset hover positions slightly. |
| **No pronunciation audio / MP3 fails on Linux/macOS** | Check audio API port `19633` and Hachidori audio sources. On Linux/Steam Deck/macOS, Wine's Media Foundation often lacks MP3/AAC codecs — click **Download FFmpeg** in **Mining → Card Media** / **Connection Doctor**, install host `ffmpeg`, or set its path (POSIX `/...` and `~/...` paths are auto-translated). |
| **Voice recording on Linux / macOS / older Win 10** | Uses direct FFXIV `.scd` voice + OST extraction matching your in-game sliders with no background-app bleed (works on Linux, Steam Deck, and macOS without system loopback). If native voice hooks are inactive after a patch, falls back to auto-reconnecting system loopback (Linux/Windows) or **TTS** in **Mining → Card Media**. |
| **Built-in or Offline dictionaries not answering** | Check **Setup → Connection Doctor** and **Connection** for warnings. In **Built-in Dictionaries** mode, ensure at least one dictionary is imported and enabled; in **Hachidori Browser Extension** mode, open Chrome with Hachidori once and click **Sync Now**. |
| **Yomitan settings import fails ("too large")** | Export Settings JSON from **Yomitan → Settings → Backup → Export Settings** (not a Dictionary Collection database dump). Import dictionary `.zip` files separately via **Import Yomitan `.zip`…**. |
| **High RAM or CPU spikes during cutscenes** | Open `/hachidori` → **Performance**, choose **Balanced** (uses on-demand clip encoding) or **Low / Steam Deck**, or click **Clear All Caches Now**. |
| **An API key is empty after moving to another PC** | Translation, AnkiConnect and Jiten keys are encrypted for your Windows account, so a copied config cannot be read elsewhere. Enter the key again. The same applies after going back to a plugin version from before this change. |
| **A pronunciation source stays silent in WebView2 popups** | The popup may only load audio from sources that are enabled in Hachidori's audio settings. Check that the source is enabled there; `/hachidori logs` lists blocked addresses. |
| **Voice cards miss sound effects** | **Voice source: Game files** contains only the voice and the music. Choose **Live recording** in **Mining → Card Media → Show advanced**. |
| **Controller still moves the game** | Enable **"Enable plugin gamepad input"** in Dalamud settings. |
| **GSM not connecting** | Check the **GSM** tab for a port-in-use warning and pick another port (`6677`, `2333`, `9001`, or custom). |
| **Old development build** | Disable any old local dev copy before installing the release build. `/hoshi` stays available as an alias and `Hoshidori.json` migrates automatically when possible. |

## Exporting Diagnostics

- Run `/hachidori diag` (alias `/hachidori health`) in-game for a one-command health summary of UI capture, speech bubbles, voiced blur, voice detection, WebView2, relay state, and MSQ index.
- Run `/hachidori logs` in-game to export a redacted diagnostic log locally (it also prints the path to the durable session log that survives crashes). Review the file before attaching it to a [GitHub issue](https://github.com/KonyAHS/HachidoriFfxiv/issues).

## Scope & Privacy

- Reads native FFXIV UI text directly rather than using video OCR.
- Lookups send hovered text to your configured local Hachidori host (or stay completely local in offline mode).
- Optional sentence translation sends the mined sentence and recent dialogue context only to the AI provider or local CLI you configure.
- Anki mining and NPC picture imports write to your Anki and Hachidori setup only when you request them.
