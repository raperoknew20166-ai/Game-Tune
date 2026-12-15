# Recovery

## Internal trials (0.3.0-preview.2)

The [copied power trial](../src/GameTune.Recovery/CopiedPowerTrial.md) uses a separate checked journal and restores a selected trial to the exact original GUID. The internal [startup trial](../src/GameTune.Startup/StartupVmTrial.cs) is limited to one pre-created disposable-VM entry. It backs up the exact supported value and does not overwrite a concurrent replacement or automatically replay ambiguous writes. An interrupted VM test can require manual inspection or snapshot rollback; a fixture passing is not native proof. The portable app makes no new power-plan changes until native acceptance, and still offers explicit recovery for an existing legacy journal where applicable.

## 0.2.0 power-plan recovery

The first Windows operation uses the exact Power Saver and Balanced GUIDs. A versioned, checksummed journal on a fixed local NTFS/ReFS volume records the pre-image and intent before a write. A single writer holds path and lock handles across the trial. Recovery on the next start inspects the active plan and the journal. It does not continue a trial. If the expected target is still active, the user can request the prior plan. If another program has set a different plan, GameTune leaves it alone and flags a conflict.

No-gain, cancelled or unsafe trials attempt the inverse and read back the original GUID. If the journal cannot be updated or the state cannot be verified, GameTune reports the failure and leaves the recovery record for review. It cannot guarantee a rollback with insufficient disk space or denied OS permissions. The Windows plan setter has no cross-application atomic compare-and-set; the pre-write read narrows the race but cannot eliminate it. The journal is scoped to the current user and its checksum detects corruption; it is not a privileged or cryptographically authenticated store.

The recovery engine has been exercised with temporary real journal files and fake power profiles. Physical Windows writes and VM power-loss outcomes were not tested. Firmware recovery is outside its capability.

**Stage 1:** There are no GameTune-managed system changes to revert. History records diagnostic summaries. A broken/locked local database or unreadable settings file must not lead to a misleading report or unprompted deletion of existing data. Close the app before archiving local history and include associated SQLite sidecars if present. See [privacy](../PRIVACY.md) for local reset.

**Stage 2 fixture implementation:** The separate test project stores a checked pre-image and write intent before each mock write. Read-back and revision/owner comparison detect interrupted writes and conflict. A precise refusal before write may trigger pre-authorized compensation in reverse order. Unknown state, storage failure or drift block automatic compensation. After a process crash, reconciliation inspects and records what occurred without replaying changes; a rollback then requires a new transaction-bound grant. Separate inverse prerequisites allow exact restoration when an apply-only stability condition has deteriorated.

The fixture runner exercises actual child-process termination and corrupt files, plus injected disk-full and denied-access errors. Windows configuration writes, real privileged execution, and VM-level power-loss durability remain outside this prototype.

## Durable operation model

1. Create a transaction ID and choose a versioned, typed operation from a worker-side allowlist. Verify machine, provider, prerequisites, conflicts, privileges, and an available exact inverse before accepting user intent. Capture the exact typed pre-image, including value absence and ownership/identity; do not infer defaults.
2. Under a single protected writer, durably commit `Prepared` with pre-image, target, rule version, identity, order, and verification method **before** calling the change. If any durability, disk-space, ACL or rollback check fails, do not mutate. Keep a protected journal independent of the UI history database.
3. Apply one operation, then read the actual value back. Record `Verified`, `Failed`, `PendingReboot` or `NeedsReview` with bounded evidence. Do not presume a failing write had no effect. No automatic reboot; unresolved transactions block new work.
4. For rollback, record the intent durably, compare current value against the recorded expected state, restore verified change(s) in dependency-safe reverse order, and read back. If the current state has drifted, pause rather than overwrite a user's or administrator's subsequent changes. Record `RolledBack` only after verification.

## Restart reconciliation

- At launch, inspect unresolved entries before offering any additional changes. If the current value is the pre-image, record that no verified change is present; if it is the expected post-image, the write may have occurred and rollback can be offered after revalidating identity and prerequisites. Unknown/unreadable or third values go to manual review. Never replay the forward mutation automatically.
- Test process termination and VM power-cut simulation between durable state transitions and the external write; account for journal corruption, partial groups, version changes and reboots. OS configuration and SQLite are not a single atomic transaction. [SQLite atomic commit](https://www.sqlite.org/atomiccommit.html) depends on its filesystem and flush assumptions; simulate and document residual power-loss risk.
- The planned standalone recovery utility works independently of WPF on a supported booted Windows system; no promise of WinRE/offline or no-boot recovery. System Restore is optional defense in depth where enabled; it does not replace the typed pre-image. Firmware writes are forbidden. Manual BIOS advice must use exact OEM instructions, prepare model-specific profile restore and include clear no-boot limitations.

Both individual and group rollback require verification. Reject changes that do not have a documented, testable recovery path. See [rule requirements](OPTIMIZATION_RULES.md) and [tests](TESTING.md).
