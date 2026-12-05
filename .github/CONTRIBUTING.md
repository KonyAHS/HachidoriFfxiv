# Contributing to Hachidori for FFXIV

Thank you for your interest in contributing to **Hachidori for FFXIV**! All contributions — bug reports, feature ideas, documentation improvements, FFXIV dictionary updates, and pull requests — are welcome.

By participating in this project, you agree to abide by our [Code of Conduct](CODE_OF_CONDUCT.md).

## Ways to Contribute

### Reporting Bugs
- Check [Troubleshooting & Limits](docs/TROUBLESHOOTING.md) and search [existing issues](https://github.com/KonyAHS/HachidoriFfxiv/issues) before opening a new one.
- Use the [Bug Report](https://github.com/KonyAHS/HachidoriFfxiv/issues/new?template=bug_report.yml) form and include your plugin version, OS/platform, dictionary source, and steps to reproduce.
- Include `/hachidori diag` output or an exported `/hachidori logs` file when helpful. Always review exported diagnostic logs before attaching them publicly to make sure no sensitive information is included.
- For security vulnerabilities, please follow [SECURITY.md](SECURITY.md) instead of opening a public issue.

### Suggesting Features
- Use the [Feature Request](https://github.com/KonyAHS/HachidoriFfxiv/issues/new?template=feature_request.yml) form.
- Describe the reading or mining workflow problem you are trying to solve, not just a proposed UI control.
- For larger changes or architectural refactors, open an issue first to align on the design before investing heavily in implementation.

### Documentation & FFXIV Dictionary
- Documentation improvements (`README.md`, `docs/`) are always welcome.
- For the optional FFXIV JP–EN dictionary, see [dictionaries/ffxiv/README.md](../dictionaries/ffxiv/README.md) for sources, attribution rules, and generator tooling.

## Development Setup

See [docs/DEVELOPMENT.md](../docs/DEVELOPMENT.md) for the full build, native engine, and release workflow.

### Prerequisites
- Windows with **.NET 10 SDK**
- **Dalamud API 15** development assemblies (typically `%APPDATA%/XIVLauncher/addon/Hooks/dev`)
- For rebuilding `hdw_native.dll`: **git**, **CMake 3.22+**, and Visual Studio's **C++ x64** workload (pass `-SkipNative` to reuse an existing `native/bin/hdw_native.dll`)

### Building and Verifying
Run the full local verification suite before submitting a pull request:

```powershell
./build.ps1 -Verify
```

This builds the plugin and runs:
- **`tests/HachidoriFfxiv.Checks`** — automated offline regression checks covering Anki mining, media capture, cursor/hover, NPC images, stats, offline lookups, WebView, trimming, and packaging.
- **`tests/HachidoriFfxiv.ArchCheck`** — architectural hygiene checks (`module-cycle`, `tangle`, `wide-directory`, `long-file`) checked against `.deslop.allow`.
- **`scripts/release-notes.ps1`** — changelog validation.

If you change offline dictionary logic or native bindings, also run the parity check against live Hachidori when possible:

```powershell
dotnet run -c Release --project tests/HachidoriFfxiv.Parity
```

### Architectural Hygiene
- Keep modules cohesive and dependency directions clean.
- Do **not** silence new `HachidoriFfxiv.ArchCheck` errors by appending entries to `.deslop.allow`. Resolve new cycles, tangles, or oversized files cleanly instead (for example, by passing narrow interfaces or callbacks instead of back-referencing `Plugin` or UI types).

### Testing in FFXIV
Automated offline checks do not replace testing native hover, cutscenes, screenshots, voice recording, controller mode, or real Anki saves in-game:
- Register the built `HachidoriFfxiv.dll` (with its adjacent dependency DLLs, including `hdw_native.dll`) in Dalamud's **Dev Plugin Locations** and disable any installed release copy.
- You can use `./scripts/deploy-local.ps1 -WhatIf` to verify deployment checks locally before replacing a running dev copy, and inspect `%APPDATA%/XIVLauncher/dalamud.log` to confirm a clean reload.

## Pull Request Guidelines

1. **Fork and branch** from `main` with a descriptive branch name.
2. **Keep PRs focused** on one logical fix or feature.
3. **Preserve existing capabilities** — avoid regressions across Anki mining, still & animated screenshots, voice recording, pronunciation audio, NPC pictures, native chat hover, controller mode, and offline mode.
4. **Update documentation** when changing user-facing commands, settings, or platform behavior. (Release entries in `docs/CHANGELOG.md` and `<Version>` bumps in `HachidoriFfxiv.csproj` are managed when cutting a release.)
5. **Keep personal data out of Git** — never commit personal plugin configs, diagnostic exports, crash dumps, debug symbols, or copyrighted FFXIV game assets. Consider configuring a GitHub no-reply commit email.
6. **Verify CI** — GitHub Actions runs `./build.ps1 -Verify` on pull requests against official Dalamud assemblies.

## Licensing

By submitting a contribution to this repository, you agree that your work will be licensed under the **GNU General Public License v3.0 or later (`GPL-3.0-or-later`)** as stated in [LICENSE](../LICENSE). FFXIV names, text, and images retain their original rights and are not affiliated with Square Enix.
