# Contributing

Use x64 Windows and the selected [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). See the [README](README.md) for the expected build and standalone runner. Keep tests off the real system configuration; use fake providers, temporary per-user storage and non-admin smoke tests.

- Describe the change, scope and evidence in review. Change a provider independently when possible; update fixtures, localization keys, capability documentation and known limitations together.
- Reference primary documentation. For new dependencies, review exact versions, redistribution and transitive terms, ABI/security differences, provenance, update plan and license notices before a package enters a build.
- Add an ADR for important deployment, architecture, security or persistence choices. Discuss privilege, OS writes, networking or new data collection before implementation.
- Test UK/EN/RU and first-run defaults, keyboard and mixed DPI when changing UI. Include repro steps and observed results, not just a screenshot.
- New opt-in operations must pass the evidence gates in [optimization rules](docs/OPTIMIZATION_RULES.md) and [recovery](docs/RECOVERY.md). Stage 1 changes cannot apply them.

GameTune is licensed under [GPL-3.0](LICENSE). By contributing you agree that your contribution is released under the same license. Keep upstream notices in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and `licenses/` up to date when you reuse code.
