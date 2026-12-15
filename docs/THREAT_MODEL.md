# Threat model

**Status:** Design for Stage 0; controls are requirements until verified. Stage 1 does not expose privileged IPC or accept remote input. It does not defend against administrators, malware already able to act as the user, a compromised OS or physical access.

**Assets:** Windows and hardware state; ability to boot and recover; diagnostic confidentiality and integrity; local history/preferences; executable and dependency provenance; future signer and payment configuration.

**Trust boundaries:** Standard-user WPF process; native OS DLLs and local providers; non-authoritative files in the user profile; the build/deployment channel. Future boundaries are explicitly separate: privileged worker and its protected journal, update channel, external payment browser, and consent-scoped benchmarking data.

| Threat and failure | Required control | Verification |
| --- | --- | --- |
| Provider hangs, floods, or emits malformed data | Allowlisted queries/properties, bounded read windows and output, cancellation/timeouts, sanitization, typed unknown state; no raw output in persisted history | Timeout/failure fixtures; standard-user partial reports and UI responsiveness |
| Native library or process search hijack | Load inbox native libraries from trusted system locations; if executing an inbox helper, use a trusted absolute path, predefined read-only invocation, no untrusted interpolation, no user profile script, bounded output/lifetime | Static allowlist and local DLL/path impersonation checks in an isolated test environment |
| User-scope files are corrupted, locked, tampered with or redirected | Bound and validate input; parameterized SQL; no use as privilege authority; no destructive fallback; future elevated writer refuses unsafe/reparse paths and does not consume a user-writable journal | Fault and concurrent-access tests; validate fail-closed behavior before allowing writes outside app data |
| Private metadata leaks through events, dumps, logs or export | Only allowlisted result fields, no raw events/dumps persisted, no Stage 1 export/telemetry, deliberate preview and consent before any future transfer | Review actual files/per-user data and verify no app-initiated network on a clean host |
| Modified build or dependency | Approved sources, pinned inputs, artifact manifests, hashes, SBOM and later publisher signatures | Compare exact artifact with trusted release record; verify signature if claimed |
| Future privilege escalation, shared identities or replay | On-demand elevation; local-only IPC with access restrictions and verified available token/session; authenticated endpoints, bounded versioned messages, request freshness, operation-specific authorization and strict parameter capability checks; no arbitrary commands | Reject unauthorized, oversized, stale, wrong-session, wrong-version and unknown operation requests |
| Future interrupted operation or concurrent conflicting writes | Durable per-operation preimage; single writer and conflict checks; startup reconciliation; no automatic replay of unsafe work | Simulate process kill and VM power loss at each state transition; verify exact recovery only where possible |
| Future unsafe measurement or anti-cheat incompatibility | Explicit bounded capture, isolation, stop and cleanup, no injection or protected-process access; fail closed if unsupported | Exercise real game compatibility per build without bypasses; drop invalid samples |
| Future payment destination or update channel tampering | Author-reviewed immutable destination allowlist or signed configuration; browser checkout; signed update manifest with publisher and anti-downgrade checks; no client secrets | Reject substituted destination, revoked/invalid signatures, replayed and downgraded manifests |

Stage 2 design reference: [Windows named pipe access control](https://learn.microsoft.com/en-us/windows/win32/ipc/named-pipe-security-and-access-rights). Pipe ACLs are not authorization for each dispatched operation. Review executable path trust and message integrity independently before worker design is finalized.
