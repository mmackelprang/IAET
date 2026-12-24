# Prybar Developer Guide

For people and agents who change Prybar itself. How to use it is in the [user guide](user-guide.md), and why it is built this way in the [architecture](architecture.md).

## Build and test

You need the .NET 10 SDK (`global.json`). No other tool is needed for the build or the .NET tests: zword, Ghidra, jadx and ilspycmd are optional for users too.

```bash
dotnet build Prybar.slnx
dotnet test  Prybar.slnx
```

- Warnings are errors, and all analyzers are on (`Directory.Build.props`).
- CI (`.github/workflows/ci.yml`) builds, tests and packs in Release on Linux. Most development happens on Windows, so mind line endings, path separators and capital letters in file names.
- `tests/dashboard_tests.py` tests the older script `scripts/generate-dashboard.py`: `python -m pytest tests/dashboard_tests.py`. CI does not run it.

To try your build as the global tool, run `bash scripts/install.sh` or `pwsh scripts/install.ps1`. The version is always 0.1.0, so `dotnet tool update` keeps the old build. The scripts remove the tool first. `prybar --version` shows the commit.

## Where things are

| Folder | Content |
|---|---|
| `src/Prybar.Core` | Interfaces, models and small helpers. No NuGet packages |
| `src/Prybar.Cli` | The `prybar` command. `Program.cs` puts the services of the commands together. `ExplorerApp` in `Prybar.Explorer` does it for `prybar explore`: register a service in both when both need it |
| `src/Prybar.*` | One library for each task. Each has a README with its main types |
| `tests/Prybar.*.Tests` | One xUnit project for each library, and `tests/Shared` |
| `agents/` | Instructions for the agents in Claude Code. They are text, not code |
| `extensions/` | The browser extensions (TypeScript, built with npm) |
| `docs/superpowers/` | Designs and plans from the time a feature was built. They are not updated later |
| `docs/plans/`, `docs/investigations/`, `docs/uat-plan.md` | Records of earlier work, also not updated |

## Built, but not connected

These have tests, but no command uses them. Do not promise them to users, and connect them before you build something similar:

| Type | State |
|---|---|
| `Prybar.ProtocolAnalysis` (all of it) | No other project refers to it. The agent `protocol-analyzer.md` reads frames with `prybar streams` |
| `Prybar.Agents` (all of it) | Registered in `Program.cs`, used by no command. Claude Code runs the agents |
| `IApiAdapter` | Only the interface. See the [adapter guide](adapter-guide.md) |
| Sequence, state machine, dependency and confidence diagrams in `Prybar.Diagrams` | Only `DataFlowDiagramGenerator` is used, by `prybar apk` |
| `CookieCollector`, `StorageScanner` | No command uses them |
| `CoverageReportGenerator`, `HumanActionItemsGenerator`, `SecretsAuditGenerator` in `Prybar.Export` | No command uses them |
| `GraphQlExtractor`, `ConfigExtractor` in `Prybar.JsAnalysis`, `ApktoolRunner` and `ProtoFieldMapper` in `Prybar.Android` | No command uses them. `JsonSchemaInferrer` can take field names from `ProtoFieldMapper`, but nobody passes them, nor the path of the endpoint |
| Your own `IProtocolListener` | Registering it has no effect: `CaptureCommand` and `InvestigateCommand` each have a fixed list. Add it to both |

## Adding a command

1. Write a static class with `Create(IServiceProvider services)` in `src/Prybar.Cli/Commands`, and add it to the `RootCommand` in `Program.cs`. Take services from a scope of your own for each run.
2. For a mistake that the user can correct, throw `CliException`. `CliRunner` prints it as one line and exits with 1. Anything unexpected is shown with its stack trace, because it is a defect.
3. Write results to standard output and everything else to standard error, so that output can be redirected. The log goes to standard error too.
4. Text from an analyzed file or a capture is untrusted. Pass it through `TerminalText.Escape` before you print it.
5. Update the user guide, the command tree in `README.md`, and `AGENTS.md` when agents use the command.

## Adding an export

A generator for captured traffic is a static class with `Generate(ExportContext ctx)`. `ExportContext.LoadAsync` has already hidden credentials, so read from it and never from the catalog. Whatever does not come through it needs `TrafficRedactor` or `SecretRedactor`, and a test with a secret in it. `tests/Shared/CredentialProbes.cs` has forms to test with.

## Adding an external tool

Implement `IToolProvider`, so that `prybar doctor` can find it and say what it unlocks. Prybar never installs a tool. It must work without it, and what is missing then is a limitation in the result, never silence. Add the tool with its tested version to the prerequisites in the user guide.

## Working on `prybar spec`

Read the [module page](../src/Prybar.Specification/README.md) first.

- **A new kind of fact:** `FactKind` in `Models.cs`, its name in `FactNames.cs`, and a reader in `Facts/`. Kind, subject and value decide whether a fact is the same as before, so keep them free of anything that changes with each build. The quote must be in the redacted copy, letter for letter.
- **The documents:** the synthetic program ShopFill in `tests/Prybar.Specification.Tests/Samples` has the expected documents in `ShopFill/expected`. When you change a document on purpose, change these too and read the difference.
- **Agent files:** `AgentFileTests` in two test projects check them, so a renamed command or field in `agents/spec-writer.md` can fail a test.
- **File formats:** `spec.json` and `answers.json` have a `version`. Answers cannot be made again, so a change must still read the older files.

## Rules

- Prybar never runs or changes an analyzed program.
- Nothing found in a real program or capture goes into this repository: no names, paths, code or descriptions, also not in tests, commit messages or pull requests. Make a synthetic sample.
- Every finding says how it is known (`Evidence`, `EvidenceKind`). What was not read is named with a reason.
- Work on a branch and open a pull request. Update the documentation in the same one.
