# CDBurner10

**A free, 100% open-source 64-bit CD, DVD, and Blu-ray burning, ripping, and DVD archiving suite for Windows 10 and Windows 11.**

Built from the ground up on **.NET 10** and **WinUI 3**, CDBurner10 replaces aging 32-bit disc utilities with a fast, modern native app with zero adware, zero closed-source DLLs, and drop-in compatibility for classic CDBurnerXP projects and scripts.

**Report issues** if you encounter any problems or have suggestions for improvement. Please do not report issues on unofficial sites or forums.

## Caution: The only official site is cdburner10.com. Do not fall for scams.

[Website](https://cdburner10.com/) · [Download Releases](https://github.com/Stevekk11/CDBurner10/releases) · [CLI Reference](CLI.md) · [License (GPLv3)](LICENSE)

![CDBurner10 Home Screen](docs/assets/screenshot-home.jpg)

## At a Glance

- ✅ **Burn Data Discs** — CD, DVD, and Blu-ray (ISO9660/Joliet & UDF 1.02–2.60), multi-session import, disc spanning, and El Torito bootable discs.
- ✅ **Burn & Convert Images** — Burn and verify `.iso` images, convert `BIN` / `NRG` / `B5I` to `.iso`, and quick/full-erase rewritable media.
- ✅ **Burn & Rip Audio CDs** — Gapless DAO-96 (with CD-Text) or TAO burning, ReplayGain, crossfading, `CUE`/`M3U`/`WPL`/`NRA` playlists, and CD-DA track ripping.
- ✅ **Author Video DVDs** — Create PAL/NTSC Video DVDs from `VIDEO_TS` folders or MP4/MKV files with embedded or external `.srt` subtitles.
- ✅ **Convert DVDs to MP4** — DVD → MP4 from discs, `.iso`, `VIDEO_TS`, or `.mpg` with GPU H.264 encoding, deinterlacing, and VobSub-to-SRT subtitle OCR (burn-in or selectable MP4 track).
- ✅ **Read Scratched & Protected DVDs** — Resilient `libdvdnav`/`libdvdread`/`libdvdcss` reading for damaged sectors and 99-title discs and ARccOS protected disks.
- ✅ **Recover & Finalize Unfinalized DVDs** — Extract video directly from open `DVD-R`, `DVD+R`, and `DVD-RW` camcorder/recorder discs, or finalize unfinalized DVD-R discs in place by synthesizing a standard UDF 1.02 / ISO9660 + `VIDEO_TS` filesystem and closing the disc.
- ✅ **LAN Multi-Machine Control** — Discover & pair CDBurner10 PCs over TLS, then run Burn ISO, Data Disc, Copy Disc, Erase Disc, or DVD-to-MP4 across LAN directly from each sidebar tool.
- ✅ **Covers, Automation & Upscaling** — Built-in Cover & Label Designer, `cdbxpcmd.exe` CLI, `.dxp`/`.axp` & `UserSettings.ini` import, in-app auto-updater, sleep prevention while burning/copying, portable mode, and companion 2×/4× GPU video upscaler.

---

## Supported as of now:
 - ✅ Data, ISO & Bootable Discs
 - ✅ Audio CDs & Ripping
 - ✅ Video DVDs & MP4 Conversion
 - ✅ Covers, Automation & Upscaling
 - ✅ CSS protection
 - ✅ ARccOS protection
 - ✅ RipGuard protection
 - ✅ Fake title protection
 - ✅ Blu-ray authoring 
 - ✅ Unfinalized DVD-R finalization (UDF 1.02 / ISO9660 + `VIDEO_TS`)
 - ✅ **Disables Riplock on Hitachi-LG Drives.**
- --
### Not supported:
- ⛔ Blu-ray ripping (better use MakeMKV)
### Won't be implemented:
- ⛔ LightScribe (Reason: Obsolete since 2013.)
- --

## Star History

<a href="https://www.star-history.com/?repos=stevekk11%2Fcdburner10&type=date&legend=top-left">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=stevekk11/cdburner10&type=date&theme=dark&legend=top-left" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=stevekk11/cdburner10&type=date&legend=top-left" />
   <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=stevekk11/cdburner10&type=date&legend=top-left" />
 </picture>
</a>

## Features

### Data, ISO & Bootable Discs
- Burn **CD, DVD, and Blu-ray** data discs using **ISO9660/Joliet** or **UDF 1.02–2.60**.
- Create **El Torito bootable discs**, import/append **multi-session discs**, and span large backups across multiple discs.
- Burn and create `.iso` images with sector-by-sector verification, quick/full disc erasing, and built-in **BIN / NRG / B5I → ISO** conversion.

### Audio CDs & Ripping
- Burn Red Book **Audio CDs** in gapless **DAO-96** (with CD-Text) or **TAO** mode.
- Play, preview, normalize (**ReplayGain**), and crossfade audio files; import `CUE`, `M3U`, `WPL`, and `NRA` playlists.
- **Rip Audio CDs** cleanly to disk with metadata and track export.

### Video DVDs, MP4 Conversion & Disc Recovery
- **Author Video DVDs** from `VIDEO_TS` folders or MP4/MKV files (PAL/NTSC, UDF 1.02 bridge, embedded and external `.srt` subtitles).
- **DVD → MP4 with VobSub-to-SRT OCR** directly from an optical drive, `.iso`, `VIDEO_TS` folder, or `.mpg` with automatic GPU H.264 encoding (NVENC / Quick Sync / AMF → CPU `libx264` fallback), deinterlacing, and Tesseract OCR for DVD bitmap subtitles (burn into video or mux as a selectable `mov_text` track; bundled English + one-click language downloads).
- **Resilient DVD & Damaged-Disc Reading** powered by 64-bit `libdvdnav`, `libdvdread`, and `libdvdcss` — handles scratched discs, bad sectors, and 99-title copy-protected discs (with an optional Menu VM Title Probe in Settings).
- **Unfinalized DVD Recovery & Finalization** recovers video directly from open or unfinalized `DVD-R`, `DVD+R`, and `DVD-RW` camcorder/recorder discs that Windows Explorer cannot read — or uses the built-in **Finalize DVD** tool to synthesize a standard UDF 1.02 / ISO9660 bridge filesystem and `VIDEO_TS.IFO`/`VIDEO_TS.BUP` manager into open reserved Track 1 and close/finalize the disc via SCSI MMC-5.

### LAN Multi-Machine Control
- **LAN Control** manages TLS 1.3/1.2 security, shared Cluster Passphrase pairing, peer discovery/trust, and quick tray Eject/Load across machines on your local network.
- Run distributed operations directly from the sidebar tools you already use — **Burn ISO Image**, **Data Disc**, **Copy Disc** (1-to-many master duplication, peer-to-ISO, or disc-to-disc), **Erase Disc**, and **DVD to MP4** — via each tool's **Across LAN...** button, and monitor all peers in real time in the **LAN Progress** window.

### Productivity & CDBurnerXP Compatibility
- **Cover & Label Designer** with live 300 DPI print preview, auto-populated tracklists, and PNG export.
- **Copy Movies from Disc** with recursive scanning and parallel legacy-to-MP4 conversion, plus a floating **DropBox** for drag-and-drop staging.
- **In-App Auto-Update & Sleep Prevention**: Automatically downloads and installs GitHub Release MSIs from the update banner, and prevents the PC from sleeping while burning, copying, erasing, or converting.
- Opens legacy **`.dxp` / `.axp`** compilations, imports **`UserSettings.ini`**, supports **portable mode**, and remembers Audio Compilation and temp-rip sessions across restarts.

---

## Getting Started

### Requirements
- **OS:** Windows 10 or Windows 11 (64-bit `x64`)
- **FFmpeg (optional, recommended):** Required for DVD → MP4, MP4/MKV → DVD authoring, and extra audio codecs. Install easily via WinGet:
  ```powershell
  winget install Gyan.FFmpeg
  ```
  *(CDBurner10 automatically detects `ffmpeg.exe` and `ffprobe.exe` on `PATH`, in WinGet packages, or next to `CDBurner10.exe`.)*

### Installation
1. Download the latest `CDBurner10-*-win-x64.msi` from [GitHub Releases](https://github.com/Stevekk11/CDBurner10/releases).
2. Run the installer (optionally enable **Add CLI (`cdbxpcmd`) to System PATH**).

> **Portable Mode:** Place an empty `portable.flag` file next to `CDBurner10.exe` (or `cdbxpcmd.exe`) to store `settings.json` in the application folder instead of `%LOCALAPPDATA%\CDBurner10`.

---

## Command-Line Interface (`cdbxpcmd.exe`)

`cdbxpcmd.exe` brings scriptable automation with classic `cdbxpcmd` syntax compatibility plus DVD-to-MP4 support:

```powershell
# List optical drives
cdbxpcmd.exe --list-drives

# Burn an ISO image and verify sectors
cdbxpcmd.exe --burn-iso -device:0 "-file:D:\Images\backup.iso" -close -eject

# Burn a folder as a verified UDF 2.50 disc
cdbxpcmd.exe --burn-data -device:E "-folder[\Backup]:D:\Backups" -udf:2.5 -name:ARCHIVE_$year -close -verify

# Convert a DVD in drive E: to MP4 using GPU encoding
cdbxpcmd.exe --dvd-to-mp4 -device:E "-out:D:\Videos\Movie.mp4"

# Inspect or finalize an unfinalized DVD-R from a standalone recorder
cdbxpcmd.exe --finalize -device:E -scanonly
cdbxpcmd.exe --finalize -device:E -name:HOME_VIDEO
```

See the full **[CLI Reference (`CLI.md`)](CLI.md)** for every command, flag, label variable, and exit code.

---

## Companion App: CDBurner10 Upscaler

**CDBurner10 Upscaler** (`CDBurner10.Upscaler.exe`) is an offline 2×/4× GPU video upscaler designed for DVD rips, animation, and archived home videos:

- **Anime4K v4 GLSL Shaders** (`libmpv` offscreen OpenGL): Fast and HQ tiers for modes `A`, `B`, `C`, `A+`, `B+`, `C+`.
- **ArtCNN Neural Upscaling** (ONNX Runtime DirectML / CPU): Tiled neural upscaling for live-action and animation.
- **H.264 / HEVC Output** (`.mp4` or `.mkv`) with GPU encoding (`nvenc` / `qsv` / `amf`), automatic deinterlacing, BT.709 color tagging, and preserved aspect ratio, audio, and subtitles.
- **Requirements:** `ffmpeg` + `ffprobe` on `PATH`, plus `libmpv-2.dll` next to the executable (or configured in Upscaler Settings) for Anime4K GLSL presets.

```powershell
# Upscale a video via CLI using Anime4K B+
CDBurner10.Upscaler.exe --cli-upscale "D:\Movies\film.mp4" Anime4K_B_Plus "D:\Upscaled" mp4
```

Need cloud GPU acceleration or Linux support? Use **`src/CDBurner10.Upscaler.Cli`** or the ready-to-run **[Google Colab Notebook](colab/CDBurner10_Upscaler_Colab.ipynb)** (A100/L4/T4).

---

## Building from Source

Requires the **.NET 10 SDK** on Windows (`win-x64`). Building the `.msi` installer additionally requires **WiX Toolset**.

```powershell
# Build the solution
dotnet build CDBurner10.sln -c Release -p:Platform=x64

# Build from source with telemetry completely excluded at compile time
dotnet build CDBurner10.sln -c Release -p:Platform=x64 -p:EnableTelemetry=false

# Run the automated test suite
dotnet test tests/CDBurner10.Tests/CDBurner10.Tests.csproj -c Release -p:Platform=x64

# Publish self-contained 64-bit binaries to ./deploy
dotnet publish src/CDBurner10.App/CDBurner10.App.csproj -c Release -p:Platform=x64 -o deploy
dotnet publish src/CDBurner10.Cli/CDBurner10.Cli.csproj -c Release -p:Platform=x64 -o deploy
dotnet publish src/CDBurner10.Upscaler/CDBurner10.Upscaler.csproj -c Release -p:Platform=x64 -o deploy

# Build the 64-bit MSI installer
.\installer\build-msi.ps1 -Version 10.x.x.x
```

---

## Project Structure

| Path | Description |
| --- | --- |
| [`src/CDBurner10.App`](src/CDBurner10.App) | WinUI 3 + Mica desktop application (`CDBurner10.exe`) |
| [`src/CDBurner10.Core`](src/CDBurner10.Core) | Core burning, SCSI/IMAPI2, audio, DVD recovery, and conversion library |
| [`src/CDBurner10.Cli`](src/CDBurner10.Cli) | Command-line tool (`cdbxpcmd.exe`) |
| [`src/CDBurner10.WinUI`](src/CDBurner10.WinUI) | Shared WinUI 3 controls and helpers |
| [`src/CDBurner10.Upscaler`](src/CDBurner10.Upscaler) | Companion GPU video upscaler desktop app (`CDBurner10.Upscaler.exe`) |
| [`src/CDBurner10.Upscaler.Cli`](src/CDBurner10.Upscaler.Cli) | Cross-platform CUDA/CPU ArtCNN upscaler CLI (Windows & Linux) |
| [`tests/CDBurner10.Tests`](tests/CDBurner10.Tests) | xUnit automated test suite |

---

## License

**CDBurner10** is free software licensed under the **GNU General Public License v3.0 or later (`GPL-3.0-or-later`)**. See [LICENSE](LICENSE) for full details.

---

## Telemetry & Privacy

### Thanks to it, I can investigate burning and ripping failures in the app from other users. It helps me a lot😊.
CDBurner10 includes optional, privacy-first **PostHog** product telemetry that is **strictly opt-in and disabled by default** (`TelemetryEnabled: false` in `settings.json`):

- **Consent & Control:** On first launch, a neutral prompt asks whether you want to **Allow** or **Decline** anonymous reports. You can toggle telemetry on or off anytime in **Settings → Telemetry & Privacy**, or click **Reset Anonymous ID** to rotate your random ID without linking old and new IDs. Opting out stops capture immediately and clears the stored ID.
- **What Is Sent (Only When Opted In):** A randomly generated app-scoped UUID (never derived from hardware, OS accounts, or machine names), app version, OS version, selected UI language, portable mode flag, and high-level allowlisted operation/feature outcomes (`app_launched`, `operation_completed`, `feature_action`). Every event sets `$ip: null` and `$geoip_disable: true`, with automatic exception capture and autocapture disabled so stack traces and inputs cannot leak.
- **What Is Never Sent:** Personal information, IP addresses, CSS keys, DVD titles/names, local file paths, hardware or disc serial numbers, user-generated content, or raw CLI arguments.
- **Compile-Time Exclusion:** You can exclude the PostHog SDK, `telemetry.config.json`, consent prompt, and telemetry UI completely at compile time via `<EnableTelemetry>` / `ENABLE_TELEMETRY` in [`Directory.Build.props`](Directory.Build.props):
  ```powershell
  dotnet build CDBurner10.sln -c Release -p:Platform=x64 -p:EnableTelemetry=false
  ```

---
- **Privacy & Network Access:** Telemetry is strictly opt-in and off by default (see [Telemetry & Privacy](#telemetry--privacy)). Update checks (when enabled) perform a read-only HTTPS request to the public GitHub Releases API, and optional LAN pairing communicates strictly over your local network.
