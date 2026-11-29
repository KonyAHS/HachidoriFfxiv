# Security Policy

## Supported Versions

Security fixes are provided for the latest release of **Hachidori for FFXIV** targeting the current stable Dalamud API.

| Version | Supported |
| --- | --- |
| Latest release | :white_check_mark: |
| Older releases | :x: |

Please update to the latest release via Dalamud before reporting an issue if possible.

## Reporting a Vulnerability

**Please do not report security vulnerabilities through public GitHub issues, pull requests, or comments.**

Instead, use **[GitHub Private Vulnerability Reporting](https://github.com/KonyAHS/HachidoriFfxiv/security/advisories/new)** on this repository so the issue can be investigated and fixed before public disclosure.

### What to Include
To help reproduce and resolve the report quickly, please include:
- A clear description of the vulnerability and its potential impact
- Affected plugin version and platform (Windows, Linux/Steam Deck, macOS)
- Step-by-step reproduction instructions or a minimal proof of concept
- Any suggested mitigations or fixes (optional)

### What to Expect
- **Acknowledgement:** We aim to acknowledge new reports within a few days.
- **Investigation & fix:** We will evaluate the severity, work on a patch, and coordinate disclosure timing with you once a fix is ready.
- **Credit:** With your permission, we are happy to credit you in the security advisory and release notes.

## Scope

Security reports are most relevant for components owned by this plugin, including:
- Local network/IPC bridges (AnkiConnect / Hachidori Relay communication, API key handling, local GSM WebSocket server)
- Embedded WebView2 host/bridge (`host.html`, `ffxiv-bridge.js`) and handling of untrusted dictionary HTML/CSS or imported Yomitan `.zip` archives
- Native offline engine bindings (`hdw_native.dll`) and external tool invocations (such as `ffmpeg` or local CLI translators)
- Diagnostic log redaction (`/hachidori logs`)

### Out of Scope
- Vulnerabilities exclusively in upstream projects — please report those directly to their maintainers ([Hachidori](https://github.com/bee-san/hachidori), [Hachidori Relay](https://github.com/bee-san/hachidori-anki), [AnkiConnect](https://github.com/FooSoft/anki-connect), [Dalamud](https://github.com/goatcorp/Dalamud), or Microsoft Edge WebView2).
- Non-security bugs or crashes without a security impact (please use the [Bug Report](https://github.com/KonyAHS/HachidoriFfxiv/issues/new?template=bug_report.yml) template instead).
