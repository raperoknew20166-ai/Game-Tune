# Benchmark changelog

## Unreleased

- Added a bounded offline CPU benchmark and noise-aware comparison. No game performance or hardware tuning claims are made.
- Local verification, 2026-11-28: Windows x64 build 26300, SDK 10.0.404, runtime 10.0.15. Standalone Release build: zero warnings or errors. Standalone runner with `--live`: 9/9 passed (exit 0), including one real synthetic run that took 24.2 ms wall time in the runner. This is smoke-test evidence only, not a performance target or a cross-machine validation.
- Tested benchmark DLL SHA-256: `EB8E6D168C799BEFD9E4469ECC10BC7DB6F8C51585785938EBBA12B747201F3F`.
