# Changelog

## Unreleased

- Navigation: "BIOS and memory" no longer gets cut off — the English label is now "BIOS & memory" and the side menu is wider.

## 0.5.0-preview.5

- Windows installer `GameTune-Setup-0.5.0-preview.5.exe` (NSIS, `installer/`): English, Russian and Ukrainian chosen
  from the Windows language; installs to Program Files\GameTune, Start menu shortcut and optional desktop shortcut,
  entry in Settings → Installed apps, waits for a running GameTune to close, optional launch at the end. The
  uninstaller removes only GameTune's own files; settings and the change journal are kept unless the user ticks the box.

- PayPal added to "Support the author": the button copies the author's PayPal e-mail and opens PayPal "Send".

## 0.5.0-preview.4

- "Support the author": crypto wallets for TRON (USDT/TRX, TRC-20), Ethereum (ETH/USDT, ERC-20), Bitcoin and Litecoin.
  Each card shows a QR code, the selectable address and a "Copy address" button; after copying, the app warns to send
  only on that network. QR images were generated from the addresses and checked by decoding them back; the addresses
  were checked against their network checksums (Base58Check, EIP-55, Bech32).
- One "Support" button per method: Diaka opens in the browser; PayPal copies the author's e-mail and opens PayPal "Send"
  (shown once the e-mail is filled in).

## 0.5.0-preview.3

- "Support the author" page: real payment methods instead of "Unavailable" placeholders. Diaka (card payment) opens in
  the browser; PayPal is supported by e-mail (copy button with instructions). Methods live in
  `src/GameTune.App/SupportLinks.cs`; only https links are opened and GameTune never handles payments itself.

## 0.5.0-preview.2

- The logo in the title bar is now drawn as vector graphics, so it stays sharp at any display scaling (WPF used the
  16×16 frame of the .ico and stretched it). The .ico now lists its 256 px frame first.
- A maximized window no longer extends under the taskbar: it is limited to the monitor work area, so the bottom bar
  with the "Support the author" button is visible again.
- "Support the author" is also available as a heart button in the title bar and in the tray menu.

## 0.5.0-preview.1

- App icon (gauge) in the EXE, window and title bar. Minimizing hides GameTune to the notification area; double-click
  restores it, right-click offers Open, Optimize, In-game overlay and Exit. The icon comes back after Explorer restarts.
- New "BIOS and memory" page: board, BIOS version and date, CPU, GPU power limit, Resizable BAR (from NVML BAR1),
  BitLocker, Secure Boot and TPM; every memory module with slot, channel, part number, current speed and the kit's
  rated XMP/EXPO speed decoded from the part number (Kingston, G.Skill, Corsair, TeamGroup, ADATA, Crucial, Patriot).
- BIOS check against the official MSI support API with the latest version, date and number of newer releases. Download
  with SHA-256 verification, unpacking, copy to a FAT32 flash drive (plus MSI.ROM for the Flash BIOS button), BitLocker
  suspend for 3 restarts, and step-by-step flashing instructions for MSI, ASUS, GIGABYTE and ASRock. GameTune never
  flashes firmware itself. ASUS, GIGABYTE and ASRock have no public API, so their model support page is opened.
- 33 advice rules for BIOS settings, memory and power: EXPO/XMP off, single channel, mixed kits, four DDR5 modules,
  AM5 1:1 / FCLK / SoC 1.3 V, Memory Context Restore, manual timings with testing, Intel 13/14th gen microcode 0x12F and
  Intel Default Settings, X3D tuning limits, PBO/Curve Optimizer, Resizable BAR, Secure Boot, TPM, PSU sizing, 12V-2x6.
  Menu paths are given per board vendor.
- Drivers page: motherboard drivers (chipset, audio, LAN, Wi-Fi, Bluetooth) from the MSI site compared with installed
  versions; download with checksum, signed installer, files deleted afterwards.
- 11 new hardware tests.

## 0.4.0-preview.4

- Animations across the app, all controlled by the existing "Animations" setting and the Windows animation setting:
  the Optimize button has a slowly rotating dashed ring, a pulse wave and a glow on hover; buttons grow slightly on hover
  and spring back on press; pages slide in; cards appear in a short cascade; switch knobs slide; menu items nudge on hover;
  the home background drifts slowly.
- Switches now show the new state immediately while a tweak or startup change is being applied, instead of jumping back.

## 0.4.0-preview.3

- New Monitoring page, like MSI Afterburner: 22 live metrics in seven groups (frames, graphics card, processor, memory,
  disk, network, time) with a one-minute graph on each tile.
- Sensors without kernel drivers: NVIDIA NVML (GPU temperature, core and memory clocks, load, power, fan, VRAM),
  Windows performance counters (CPU load, busiest thread, real CPU clock, disk, network, GPU load/VRAM for AMD and Intel),
  ACPI board temperature where the board exposes it. Exact Ryzen/Intel core temperature is not shown, because it needs a kernel driver.
- Live FPS, frame time and 1% low for the active window through a continuous PresentMon session (verified SHA-256),
  run only while FPS is needed. The busiest swap chain is used so Steam/Discord overlays do not distort the count.
- In-game overlay: a click-through topmost window, nothing injected into games. Each metric can be switched on or off;
  position (4 corners), text size, opacity, dark background, one line or a line per device, device names. Ctrl+Shift+F10 toggles it.
  Settings are kept in monitor-settings.json. Sensors run only while the page is open or the overlay is on.
- 8 new tests: PresentMon parsing by column names, FPS/1% low maths, busiest swap chain, bad lines, sliding window, settings, names.

## 0.4.0-preview.2

- New Drivers page. NVIDIA: the latest WHQL Game Ready driver is looked up through NVIDIA's official driver service,
  downloaded only over https from nvidia.com hosts, checked for a valid NVIDIA Corporation signature, installed silently
  (or through NVIDIA's own installer if the user wants to pick components), then the package and its extraction folder are deleted.
  AMD and Intel GPUs get a link to the vendor's official tool; neither vendor offers a public update service.
- Other drivers come from Windows Update through the built-in update agent. Graphics drivers from Windows Update are not
  preselected. After installation the Windows Update download cache is cleaned.
- A restore point is created before any driver installation. Cancelling is blocked while a driver is being installed.
- Four new tests: NVIDIA names/versions/GPU table, parsing of a real lookup answer and refusal of non-nvidia.com or http links,
  GPU detection (virtual adapters skipped, laptops detected), Windows Update result parsing.

## 0.4.0-preview.1

- New direction: GameTune actually optimizes now. The main button opens a one-click flow: Windows restore point →
  quick Microsoft Defender scan with fresh databases → recommended Windows settings → junk cleanup, with a list of
  what will happen and a "Start" button.
- New module `GameTune.Tuning`: 28 settings in five groups (games, performance, privacy, interface, network) with
  en/ru/uk descriptions. The original state is journaled before every change; a failed step rolls the tweak back;
  "Undo all" returns every changed value. Ultimate Performance is skipped on laptops and dual-CCD X3D CPUs.
- New pages: Windows tuning, Protection (Defender status, quick/full scan, threat removal), Cleanup (size estimate,
  temp files, update cache, error reports; opt-in shader cache, crash dumps, Recycle Bin), Startup apps (Task Manager-style
  enable/disable). Recovery page can create a restore point and open System Restore.
- The app now requests administrator rights. The previous Codex analysis flow (repair advice and BIOS notes) moved to Tools.
- 13 new engine tests on a fake registry (apply/revert, failure rollback, created keys, services, tasks, power plans, journal reload).
- `AGENTS.md` rewritten: the old read-only restrictions blocked the product's purpose.

## 0.3.0-preview.2

- Restore bounded per-monitor window placement and keep normal startup working when a saved monitor disappears. The second-screen-only audit reports why it skipped instead of falling through to primary.
- Add explicit PresentMon capture for one confirmed PID, paired in-memory summaries, frame time percentiles, FPS lows and a long-interval heuristic. The optional CLI package is pinned and independently verified.
- Add a distinct native UAC helper for three fixed DISM/SFC verification commands, Windows Settings links, local-gateway measurement, Windows CPU topology and NVIDIA global DRS reads. No repair is advertised.
- Add internal/VM-only copied power-plan and startup-entry transactions with verified restore on test adapters. Disable new production power changes until native acceptance; leave explicit recovery of an existing old journal available.

## 0.3.0-preview.1

- Add a live preflight snapshot to the main action and an on-demand Tools action: saved AC/DC power indices, NVIDIA driver sensors, and bounded per-process CPU/working-set sampling.
- Measure buffer-copy throughput, dependent-read time, and two memory patterns without exceeding 32 MiB of allocation. Skip under low available memory; block the existing power experiment if the probe finds a mismatch.
- Keep equipment and process readings in memory only. These values do not certify stability or establish a gain in gaming performance. This is not the full 0.3.0 acceptance release.

## 0.2.0 experiment preview

- Separate the main optimization flow from read-only diagnostics. Add exact Windows power-plan eligibility, explicit consent, synthetic baseline/retest and a guarded inverse.
- Add the durable power recovery journal and a local experiment history without hardware identifiers.
- Add official BIOS references for matched hardware, repair assessment, DXGI dedicated VRAM, a CPU benchmark and loopback-only network measurements.

## 0.1.1 local preview

- Add dark native language options, explicit language apply, clearer keyboard focus, larger main action, and separate real scan counts from diagnostic limitations.
- Separate startup inventory from the event scan. Bound helper I/O, retain partial results, cancel and await background work before normal close, and keep incomplete history rows distinct from completed reports.
- Document the unexpected-shutdown finding and correlate records across the Windows event providers.
- Add a separate Stage 2 transaction prototype and crash/fault runner for temporary fixtures. The published application does not use it to change system settings.

## 0.1.0 local preview

- Record the Stage 0 architecture, risk controls, platform targets, support policy, tool research, documentation and evidence gates.
- Add the native WPF app, real Windows inventory and event findings, cancellable scans, on-demand CPU/RAM measurements, SQLite scan history and JSON preferences.
- Add Ukrainian, English and Russian interface resources, recovery and payment availability pages, and the self-contained x64 publish script with SHA-256 and runtime BOM.

Release entries should identify an immutable commit, exact version, verified changes, known limitations and artifact evidence. Keep planned features in the [roadmap](docs/ROADMAP.md).
