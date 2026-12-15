<p align="center">
  <img src="docs/images/logo.png" width="112" alt="GameTune logo">
</p>

<h1 align="center">GameTune</h1>

<p align="center">
  Free, open-source optimizer for gaming PCs on Windows 11.<br>
  One button, honest settings, every change reversible. No account, no ads, no telemetry.
</p>

<p align="center">
  <a href="https://github.com/raperoknew20166-ai/Game-Tune/releases/latest"><b>⬇ Download</b></a> ·
  <a href="README.ru.md">Русский</a> ·
  <a href="#support-the-project">Support the project</a>
</p>

<p align="center">
  <img alt="License: GPL-3.0" src="https://img.shields.io/badge/license-GPL--3.0-blue">
  <img alt="Windows 11 x64" src="https://img.shields.io/badge/Windows-11%20x64-0078D4">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4">
  <img alt="Status: preview" src="https://img.shields.io/badge/status-preview-orange">
</p>

<p align="center">
  <img src="docs/images/screenshots/home.png" alt="GameTune home screen with the Optimize button" width="900">
</p>

---

## What it does

- **One click** — creates a restore point, runs a quick Microsoft Defender scan with fresh definitions, applies the recommended Windows settings and cleans junk. You see the full list before anything starts.
- **Windows tuning** — 28 settings for games, performance, privacy, interface and network, each with an honest description of what it really does. The old value is written to a journal before every change, and "Undo all GameTune changes" puts everything back.
- **Protection** — Defender status, quick/full scan and removal of active threats.
- **Cleanup** — temporary files, update leftovers and error reports; shader cache, crash dumps and the Recycle Bin only if you tick them.
- **Startup apps** — enable or disable them like Task Manager does; nothing is deleted.
- **Drivers** — the latest NVIDIA Game Ready driver straight from NVIDIA, driver updates from Windows Update, and motherboard drivers (chipset, audio, LAN, Wi-Fi, Bluetooth) from the board maker's site. Downloads are checked by checksum and signature, a restore point is created first, and installers are deleted afterwards.
- **BIOS and memory** — checks your BIOS against the latest version on the board maker's site (automatically for MSI), downloads and verifies it, copies it to a USB stick and gives step-by-step flashing instructions for your board. Shows every memory module, channel and XMP/EXPO status, and gives BIOS, memory and power advice for your exact CPU, board and GPU. GameTune never flashes firmware itself.
- **Monitoring and in-game overlay** — GPU/CPU clocks, temperatures, load, power, VRAM, RAM, disk, network, FPS, frame time and 1% low. Pick any set of metrics; position, size, opacity and layout are adjustable; `Ctrl+Shift+F10` toggles it. No kernel drivers and nothing injected into games, so it is safe with anti-cheat.
- **Tray** — minimizing sends GameTune to the notification area, with quick actions on right-click.
- **Languages** — English, Russian and Ukrainian.

## Screenshots

| Windows tuning | Monitoring and overlay | Cleanup |
| --- | --- | --- |
| <img src="docs/images/screenshots/tuning.png" alt="Windows tuning page"> | <img src="docs/images/screenshots/monitoring.png" alt="Monitoring page with overlay settings"> | <img src="docs/images/screenshots/cleanup.png" alt="Cleanup page"> |

## Install

Windows 11 x64. Windows 10 x64 may work but is not tested yet.

1. Download `GameTune-Setup-<version>.exe` from [Releases](https://github.com/raperoknew20166-ai/Game-Tune/releases/latest).
2. Run it. The installer picks your Windows language, installs to `Program Files\GameTune`, adds a Start menu shortcut (desktop shortcut optional) and appears in **Settings → Apps → Installed apps**.

> [!NOTE]
> The installer is not code-signed yet, so Windows SmartScreen may say "Windows protected your PC". Click **More info → Run anyway**. You can compare the file with the SHA-256 published in the release.

GameTune runs with administrator rights (it changes system settings), so Windows asks for permission at every start.

**Uninstalling** removes only GameTune's own files. Your settings and the change journal stay unless you tick the box. Removing the app does **not** undo its changes to Windows — use "Undo all GameTune changes" first if you want Windows back as it was.

## Safety principles

- **Reversible.** Every change is journaled with the original value; failed steps roll back.
- **No irreversible scripts.** GameTune never removes Windows components (Edge, OneDrive, Store apps) and never disables Defender, Windows Update, SmartScreen, UAC or other protection.
- **Honest.** No fake scans, fake percentages or placebo "boosts".
- **Plan first.** You see what will be done before it happens.
- **Official sources only.** Drivers and BIOS come from NVIDIA, Microsoft and board makers, checked by hash or signature.

More in [Security](SECURITY.md), [Privacy](PRIVACY.md) and [Known issues](KNOWN_ISSUES.md).

## Build from source

Requirements: Windows 11 x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (`global.json` selects 10.0.404 with patch roll-forward).

```powershell
dotnet build .\GameTune.slnx -c Release
dotnet run --project .\src\GameTune.App -c Release

# tests (standalone runners)
dotnet run --project .\tests\GameTune.Tuning.Tests -c Release
dotnet run --project .\tests\GameTune.Monitor.Tests -c Release
dotnet run --project .\tests\GameTune.Hardware.Tests -c Release

# single-file x64 build into artifacts\win-x64
.\scripts\build.ps1
```

The installer is built with [NSIS 3](https://nsis.sourceforge.io): `installer/build-installer.sh <version> <x.x.x.x> <build folder>` (works on Linux and on Windows with Git Bash). See [`installer/GameTune.nsi`](installer/GameTune.nsi).

## Project layout

| Folder | What's inside |
| --- | --- |
| `src/GameTune.App` | WPF app: pages, tray, overlay, localization (`Strings.json`) |
| `src/GameTune.Tuning` | Tweak engine and journal, Defender, cleanup, startup apps, drivers |
| `src/GameTune.Hardware` | Hardware inventory, BIOS/driver checks on vendor sites, advice rules |
| `src/GameTune.Monitor` | Sensors (NVML, PDH) and FPS via PresentMon |
| `tests/` | Standalone test runners |
| `installer/` | NSIS installer script and artwork |
| `docs/` | Design notes, architecture, research and older preview reports |

## Support the project

GameTune is free and will stay free. If it helped you, you can support development — completely voluntary:

- **Card (Diaka):** https://top-hipe.diaka.ua/donate
- **PayPal:** `raperoknew20166@gmail.com` (Send → Friends and family)
- **Crypto** — send only on the network shown:

| Coin | Network | Address |
| --- | --- | --- |
| USDT / TRX | TRON (TRC-20) | `TSKvfmh4CXXrmTSfaJQqEcxAGXNRDinqu2` |
| ETH / USDT | Ethereum (ERC-20) | `0x1FfA1F91A44c4B8eECC0C61B74C3659B671F4db7` |
| BTC | Bitcoin | `bc1q5hrj2xfp8tv3m52qz2xh2c8ys9e8mt8ulas83g` |
| LTC | Litecoin | `ltc1qpqe3rh2lnx05qgz6mxu2hyz3l5g0ahjmnzuecu` |

The same options, with QR codes, are on the "Support the author" page inside the app.

## Contributing

Bug reports and ideas are welcome in [Issues](https://github.com/raperoknew20166-ai/Game-Tune/issues). Before a pull request, read [CONTRIBUTING.md](CONTRIBUTING.md) and the rules in [AGENTS.md](AGENTS.md) — the most important one: every system change must be reversible.

## License

GameTune is licensed under the [GNU General Public License v3.0](LICENSE). You may use, study, change and share it; modified versions you distribute must stay open under the same license.

Third-party components and their licenses are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
