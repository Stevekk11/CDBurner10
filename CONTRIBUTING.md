# Contributing to CDBurner10

Thanks for contributing to **CDBurner10**! Whether you're reporting a bug, translating UI strings, improving docs, or submitting code, this guide covers how the project is organized and what to expect.

## Reporting Bugs & Requesting Features

Please open issues directly on [GitHub Issues](https://github.com/Stevekk11/CDBurner10/issues) (not on unofficial sites or forums).

- **Upload media directly on GitHub:** Email replies strip video attachments, so drag and drop screenshots or recordings into a comment in your browser.
- **Include helpful details:**
  - CDBurner10 version (and whether you use the **MSI installer** or **Portable ZIP**).
  - Windows version (Windows 10 / 11 build).
  - Optical drive model and media type (for burning, ripping, or recovery issues).
  - Steps to reproduce.
  - Diagnostic logs (enable logging in **Settings → Open Logs Folder**, or check `%LOCALAPPDATA%\CDBurner10\Logs\` / `<app folder>\Logs\` in portable mode).
- **Crashes & unexpected errors:** Starting in `v11.2.0`, the unhandled exception dialog includes a **Report on GitHub** button that copies the full details to your clipboard and pre-fills a new issue with the stack trace.

## Labels

Issues and pull requests use GitHub's standard labels plus:

- **Areas:** `area: app-ui`, `area: burning`, `area: audio`, `area: dvd-video`, `area: blu-ray`, `area: cli`, `area: lan`, `area: upscaler`, `area: installer`, `area: localization`
- **Triage:** `crash`, `needs-info`, `cannot-reproduce`

## Development Setup

- **OS:** Windows 10 or Windows 11 (`x64`)
- **SDK:** [.NET 10 SDK](https://dotnet.microsoft.com/download)
- **Optional:**
  - **FFmpeg** (`winget install Gyan.FFmpeg`) for DVD/Video conversion tests.
  - **WiX Toolset** for building `.msi` installers locally.

### Common Commands

```powershell
# Build the solution
dotnet build CDBurner10.sln -c Release -p:Platform=x64

# Build without telemetry at compile time
dotnet build CDBurner10.sln -c Release -p:Platform=x64 -p:EnableTelemetry=false

# Build individual apps
dotnet build src/CDBurner10.App/CDBurner10.App.csproj -c Debug -p:Platform=x64
dotnet build src/CDBurner10.Upscaler/CDBurner10.Upscaler.csproj -c Debug -p:Platform=x64

# Run automated tests
dotnet test tests/CDBurner10.Tests/CDBurner10.Tests.csproj -c Release -p:Platform=x64
```

## Project Layout

| Path | Description |
| --- | --- |
| `src/CDBurner10.App` | WinUI 3 desktop application (`CDBurner10.exe`) |
| `src/CDBurner10.Core` | Core burning, SCSI/IMAPI2, audio, DVD recovery, LAN, telemetry, and updater logic |
| `src/CDBurner10.Cli` | Command-line tool (`cdbxpcmd.exe`) |
| `src/CDBurner10.WinUI` | Shared WinUI 3 controls, helpers, and `LocalizationService` |
| `src/CDBurner10.Upscaler` | Companion GPU video upscaler (`CDBurner10.Upscaler.exe`) |
| `src/CDBurner10.Upscaler.Cli` | Cross-platform CUDA/CPU ArtCNN upscaler CLI |
| `tests/CDBurner10.Tests` | xUnit test suite |
| `docs/` | Source for [cdburner10.com](https://cdburner10.com/) |
| `installer/` | WiX definitions, MSI/portable build scripts, and website sync script |

## Localization (Important)

Both `CDBurner10.App` and `CDBurner10.Upscaler` share the same runtime localization system (`LocalizationService` / `Loc` in `src/CDBurner10.WinUI/Services/LocalizationService.cs`) and the same JSON string tables in `src/CDBurner10.App/Strings/`:

- `cs-CZ.json` (Czech)
- `de-DE.json` (German)
- `es-ES.json` (Spanish)
- `pl-PL.json` (Polish)
- `sk-SK.json` (Slovak)

Whenever you add or change a user-facing string (in XAML or code-behind via `Loc.T` / `Loc.F`), **translate it in all 5 locale files** and keep format placeholders (`{0}`, `{1}`, etc.) identical across locales.

## Guidelines & Conventions

- **Keep PRs focused:** One logical fix or feature per pull request, matching existing C# and XAML conventions.
- **Do not bump installer versions in PRs:** Changing `installer/build-msi.ps1` or `installer/build-upscaler-msi.ps1` triggers automated release workflows on push to `main`.
- **Keep privacy guarantees intact:** Telemetry is strictly opt-in and off by default. Never include file paths, disc labels, track/video titles, CSS keys, IP addresses, or raw exception messages/stack traces in telemetry events.
- **Test your changes:** Run the relevant unit tests in `tests/CDBurner10.Tests` and build each project you touch before opening a PR.
- **WinUI 3 safety:** Guard `VisualTreeHelper` calls to `UIElement` instances, avoid `async void` mutations on synchronous drag-and-drop `DataPackage` objects, and use `Loc.T` / `Loc.F` for user-facing strings.

## Releases & Website

- Main app releases (`vX.Y.Z`) bundle both the MSI installer and the portable ZIP on a single GitHub Release and automatically update `cdburner10.com`.
- Upscaler releases (`upscaler-vX.Y.Z`) publish separately with `--latest=false` so the main app remains marked **Latest**.
- Pushing to `main` automatically runs `update-website.yml` to regenerate release notes and deploy `docs/` to Cloudflare Pages.

## License

By contributing to CDBurner10, you agree that your contributions will be licensed under the **GNU General Public License v3.0 or later (`GPL-3.0-or-later`)**. See [LICENSE](LICENSE) for details.
