# Privacy

GameTune has no account, no ads, no analytics and no telemetry. It never uploads information about your PC.

## What stays on your PC

| Data | Where |
| --- | --- |
| Settings, overlay layout, language, window position | `%LOCALAPPDATA%\GameTune` |
| Tweak journal (original values needed to undo changes), run history | `%LOCALAPPDATA%\GameTune` |
| Downloaded driver installers (deleted after installation) | `%ProgramData%\GameTune\Downloads` |
| Downloaded BIOS files | `%USERPROFILE%\Downloads\GameTune BIOS` |

Hardware details (CPU, GPU, board, BIOS, memory modules, drivers) are read locally to show them and to pick advice. They are not saved to a report and not sent anywhere. Serial numbers, user names, IP/MAC addresses, documents and browser data are not collected.

## When GameTune goes online

Only when you use a feature that needs it:

| Feature | Contacts | What is sent |
| --- | --- | --- |
| NVIDIA driver check | `gfwsl.geforce.com`, NVIDIA download servers | GPU model ID, Windows version, language |
| GPU name table refresh | `raw.githubusercontent.com` (ZenitH-AT/nvidia-data) | Nothing except the request |
| Windows Update drivers, Defender definitions | Microsoft, through Windows itself | What Windows normally sends |
| BIOS and board drivers (MSI) | `www.msi.com` support API, `download.msi.com` | Board model name |
| "Open support page", help links | The vendor or documentation site in your browser | What the browser normally sends |
| Support the author | Diaka / PayPal in your browser | Nothing from GameTune |

Uninstalling GameTune keeps the files above unless you tick "Also delete settings, history, the change journal and downloaded files". Deleting the journal does not undo Windows changes — use "Undo all GameTune changes" first.
