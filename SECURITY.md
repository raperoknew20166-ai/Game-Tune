# Security

## Reporting a vulnerability

Please do not post exploit details in a public issue. Use **GitHub private vulnerability reporting** (the "Security" tab → "Report a vulnerability"). If it is not available, open an issue that only says you have a security report, without details, and the maintainer will contact you.

Do not attach memory dumps, raw event logs, serial numbers, personal paths or payment details to any report.

## How GameTune stays safe

GameTune runs elevated (`requireAdministrator`) because it changes system settings. That is why its boundaries are strict:

- **Reversible changes.** Registry values, service start types, scheduled tasks and the power plan are recorded in the tweak journal before they change. A failed step rolls the whole tweak back. GameTune never "reverts" something it did not change.
- **Plan before action.** The one-click flow shows its full plan and creates a restore point first.
- **No irreversible actions.** No removal of Windows components, no disabling of Defender, firewall, Windows Update, SmartScreen, UAC, Secure Boot or TPM, no boot or firmware changes.
- **Firmware is never flashed by the app.** For BIOS updates GameTune only downloads the file from the board maker (`download.msi.com` for MSI), verifies its SHA-256, copies it to a USB stick and shows instructions. BitLocker is suspended only when the user clicks the button.
- **Verified downloads.** Drivers come only from official hosts (NVIDIA, Microsoft Update, board makers). Files are checked by vendor checksum and/or Authenticode signer before running, a restore point is created first, and downloaded installers are deleted afterwards.
- **No kernel drivers, no game injection.** Monitoring uses NVML, Windows performance counters and the official PresentMon CLI (SHA-256 pinned). The overlay is a separate click-through window; it does not read game memory and does not touch anti-cheat.
- **No shell text from outside.** Commands are fixed in code; nothing is downloaded and executed as a script.
- **Payments.** GameTune never handles payments. Support links open in the browser; crypto addresses are only copied.

The optional native maintenance worker (`src/GameTune.Maintenance.Worker`) is not included in the installer. If it is installed manually, the app checks its `Program Files` location, owners and ACLs before using it.

See also the [threat model](docs/THREAT_MODEL.md), [privacy](PRIVACY.md) and [recovery](docs/RECOVERY.md).
