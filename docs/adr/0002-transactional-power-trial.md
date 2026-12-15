# ADR 0002: A bounded real Windows power-plan trial

**Status:** implemented in the 0.2.0 experiment preview. Windows reads and isolated write/restore fixtures are verified. Physical Windows writes and VM power interruption are pending.

## Decision

Use a single documented, user-level write to select an existing Windows scheme. Eligibility is Windows 11 client x64, confirmed AC, the exact standard Power Saver GUID, an existing Balanced GUID, enough diagnostic evidence and no unresolved transaction. Native code constrains both the allowed platform and GUIDs; the higher-level workflow checks health, evidence freshness and explicit per-run confirmation. No firmware, shell commands, external SDKs, or elevation are required for this rule.

Preserve exact input/output GUIDs and durable intent in a separate, current-user journal. Apply and inverse read the live setting immediately before and after a write. The recovery service never replays a forward operation after a restart. The experimental flow keeps the new plan only after a conservative before/after CPU comparison and a fresh event-based review. App history stores a summary but has no recovery authority.

## Consequences

The host plan may intentionally be custom; unsupported plans are left unchanged. Windows exposes no atomic compare-and-set for this setting. The engine rejects observed drift and reports uncertainty if recovery cannot be verified. No software guarantee can cover another application changing the same value between a read and a write. Power loss and corrupted storage are separate from forced process termination. A positive CPU sample cannot establish improved gaming FPS or prove system stability.

[Microsoft power scheme APIs](https://learn.microsoft.com/en-us/windows/win32/power/managing-power-schemes) · [Current-user activation](https://learn.microsoft.com/en-us/windows/win32/api/powersetting/nf-powersetting-powersetactivescheme) · [Windows product-type verification](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-verifyversioninfow)
