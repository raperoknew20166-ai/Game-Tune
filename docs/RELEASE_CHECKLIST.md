# Release checklist

## Stage 1 preview candidate

- [ ] Freeze source revision, build configuration and preview version. Record exact SDK/runtime and artifact path. Build from a clean source tree, run the standalone test executable, save outputs and record all limitations.
- [ ] Publish to separate directories so previous outputs cannot masquerade as single-file artifacts. Examples with the documented project layout:

```powershell
dotnet publish .\src\GameTune.App -c Release -r win-x64 --self-contained false -o .\artifacts\framework-dependent
dotnet publish .\src\GameTune.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false -o .\artifacts\portable
```

If using `scripts/build.ps1`, check its output directory before switching packaging modes. Artifacts from one mode must not be carried into the other. An EXE hash printed by the script is provenance evidence for that file, not a signature or a runtime test.

- [ ] Run the candidate EXE on a clean supported x64 Windows VM without Desktop Runtime, without accompanying app DLLs and as standard user. Framework-dependent output needs `Microsoft.WindowsDesktop.App`; it is not standalone. Check bundled native extraction and inbox APIs. PDBs/notices can be delivered separately; do not call it one EXE if it needs app DLLs beside it. See [Microsoft single-file documentation](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview).
- [ ] Follow [testing](TESTING.md); check offline launch, real read-only scan, cancellation, locale, SQLite/JSON writes only in the user profile, and absence of persistence or unexpected traffic. Collect evidence for tested cells only and verify actual screenshots before sharing.
- [ ] Enumerate shipped runtime and packages, confirm license obligations and bundle upstream notices; generate and validate the per-artifact SBOM, not the planning inventory. Audit packages and bundled runtime for known vulnerabilities. See [registry](DEPENDENCY_REGISTRY.md), [SBOM plan](SBOM.md) and [third-party notices](../THIRD_PARTY_NOTICES.md).
- [ ] Compute SHA-256 from the final delivered files with `Get-FileHash -Algorithm SHA256`. If an approved signing certificate is available, sign and timestamp first, then verify signer and recompute hashes. Otherwise label the preview unsigned explicitly; never instruct users to disable Windows protections.
- [ ] Publish only when checklist results, known limitations and exact artifact scope are reviewed. A build that runs locally is not a public release or proof of broader compatibility.

## Public release gates

- [ ] Verified install/upgrade/uninstall and documented data retention; trusted/signed update manifest, trusted distribution, rollback/downgrade policy, and no arbitrary executable rules.
- [ ] Independent security audit, hardened production worker, tested rollback, no open critical defects, and reproducible performance/stability evidence on documented hardware.
- [ ] Final localization and accessible UI; multi-PC matrix, final license/SBOM/privacy review and private vulnerability-reporting route. Support integration remains voluntary and may only expose verified author-controlled details.
