# GameTune working agreements

GameTune is an open-source, free, all-in-one optimizer for gaming PCs: one button runs a restore point, a Defender scan,
recommended Windows settings and junk cleanup; separate pages give full control. The app runs elevated (requireAdministrator).

## Product rules
- **Every change must be reversible.** Before touching the system, record the original state (registry value or its absence,
  service start type, scheduled task state, power plan) in the tweak journal (`tweaks-journal.json`). If an apply step fails,
  roll the whole tweak back. Never "revert" a setting GameTune did not change: without a journaled original there is nothing to return to.
- **No irreversible scripts.** Do not add tweaks that uninstall Windows components (Edge, OneDrive, Store apps), delete user data,
  disable Defender, Windows Update, SmartScreen, UAC or other security features, or change boot/firmware configuration.
- **Honest UI.** Describe the real effect of a setting, including side effects. No fake scans, fake percentages, placebo
  "internet boosters" or invented FPS gains. Missing data is "unavailable", not zero.
- **Show before doing.** The one-click flow lists what will happen and waits for "Start". Cleanup never touches user files;
  Recycle Bin, crash dumps and shader cache are opt-in.
- **Startup apps** are disabled the way Task Manager does it (StartupApproved), never deleted.
- **Anti-cheat safety.** No kernel drivers or game process injection by default. Optional monitoring drivers (e.g. PawnIO) must be
  opt-in with a clear warning.
- **Licensing.** The project is open source. Only copy code under licenses compatible with that and record it in
  `THIRD_PARTY_NOTICES.md`. Prefer official Windows/vendor APIs over third-party binaries.

## Engineering rules
- Do not block the WPF UI thread; system work runs in `Task.Run` and is cancellable.
- Keep UI text in `Strings.json` (en, ru, uk) and tweak text in `src/GameTune.Tuning/Catalog/tweaks.json` (en, ru, uk).
- The tweak engine works through `IRegistryStore` and `ISystemCommands`; tests use fakes and never touch the real system.
  Add a test to `tests/GameTune.Tuning.Tests` for every new kind of system change.
- Keep data local: no telemetry, accounts or network calls except Defender/Windows Update and explicitly requested downloads.
- Update `CHANGELOG.md` after verified changes.
