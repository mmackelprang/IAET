# Prybar.Cli

`Prybar.Cli` is the `dotnet` global tool entry point for Prybar. It wires together the DI container and exposes all toolkit functionality through a [System.CommandLine](https://learn.microsoft.com/en-us/dotnet/standard/commandline/) command tree.

## Commands

| Commands | What for |
|---|---|
| `capture`, `crawl`, `import` | Get traffic into the catalog |
| `catalog`, `streams`, `schema`, `replay`, `analyze`, `cookies` | Look at it and analyze it |
| `apk`, `native` | Android apps, native and .NET programs, whole applications |
| `spec` | Specification of one program, with the answers of its owner |
| `export`, `dashboard`, `explore` | Documents, clients, prompts and web pages |
| `project`, `round`, `secrets`, `investigate`, `doctor` | Projects, their secrets, a guided start, a check of the tools |

`prybar <command> --help` and the [user guide](../../docs/user-guide.md) have all options.

Each command is a static class in `Commands/` with `Create(IServiceProvider)`. It creates a scope of its own for each run. `CliRunner` checks that the project exists, prints an expected error (`CliException` and errors of files, network and catalog) as one line, and ends with exit code 1. How to add a command: [developer guide](../../docs/developer-guide.md#adding-a-command).

## DI Host Builder

`Program.cs` builds a `Microsoft.Extensions.Hosting` host with:

- **Serilog**: standard error, and a file for each day (`logs/prybar-<date>.log` in the working directory)
- **`AddPrybar...()`** of each library that a command uses. The project folder is `.prybar-projects`, or `.iaet-projects` when only that exists
- **Configuration**: `Prybar:DatabasePath` (default: `catalog.db` in the working directory). `Iaet:DatabasePath` still works

Arguments are not passed to the host, because an answer such as `contentRoot=x` would otherwise change a setting.

## Tool Installation

```bash
bash scripts/install.sh      # Linux / macOS / Git Bash
pwsh scripts/install.ps1     # Windows PowerShell
```

The package is `Prybar.Cli`, the command `prybar`. It is not on NuGet. The tool needs the .NET 10 runtime. The version is always 0.1.0, so the scripts remove the old build before they install the new one.
