# Preliminary software bill of materials

This is the Stage 0 source-level bill of materials. The self-contained build also generates `artifacts/win-x64/GameTune.cdx.json` from the selected runtime packs and ties it to the executable SHA-256. The file inventories the bundled framework packages at package level.

| Component set | Framework-dependent x64 | Self-contained single-file x64 | Version evidence |
| --- | --- | --- | --- |
| GameTune App, Diagnostics, Storage | Included | Included | Project metadata and immutable commit at build time |
| Microsoft `Microsoft.NETCore.App` and `Microsoft.WindowsDesktop.App` | External runtime prerequisites | Bundled runtime packs | `.deps.json`/restore and runtime pack records per candidate; do not infer from locally installed runtimes |
| Windows `winsqlite3.dll`, Win32, WMI/CIM | OS-provided | OS-provided | Windows build under test; not shipped |
| .NET SDK, test runner | Build/test only, not shipped | Build/test only, not shipped | [Registry](DEPENDENCY_REGISTRY.md) |
| Research utilities, third-party drivers | Not included | Not included | Confirm at publish and packaging review |

For release, generate machine-readable [CycloneDX](https://cyclonedx.org/specification/overview/) or SPDX from the exact source/publish outputs, resolving transitive and implicit packs before bundling. Include component identifiers, versions, license/notice data, supplier, scopes, hashes and relationships. Validate schema and compare against restore assets and published files, then tie each SBOM to its artifact SHA-256 and immutable commit. Record any measured inventory blind spot; a hand-written list does not replace this step.
