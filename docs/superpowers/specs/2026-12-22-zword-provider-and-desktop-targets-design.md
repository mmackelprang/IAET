# Zword provider and desktop targets: design

**Date:** 2026-12-22
**Status:** Approved direction (owner chose "provider inside `iaet native`", delivered in the order below)

## Why

IAET should document and explain executables as well as web apps and APKs. Today `iaet native analyze` on a Windows
DLL finds no imports, exports or functions, because PE tables are not parsed and Ghidra is rarely installed.
[Zword](https://github.com/sai2fast/zword) (Apache-2.0, one executable, no JVM) decompiled every function of
`rtlsdr.dll` (204) in 2.6 s on the owner's machine.

## Approaches considered

| Approach | Trade-off | Decision |
|---|---|---|
| Register `zword-mcp` and its skill only | Almost no code, but findings bypass IAET's knowledge, evidence and reports | Rejected |
| Provider inside `iaet native` | Findings are recorded; costs an adapter against a young, fast-moving tool | **Chosen** |
| Replace jadx and Ghidra | Zword's DEX output is register-level, and IAET's Android extractors match Java source | Rejected |

## Constraints

- **Bring your own engine.** IAET never downloads or installs zword. It is located, probed and reported.
- **Zword is young** (first release 2026-12-07, one maintainer). Record the tested version (0.2.4). A different version
  works but adds a limitation, and `doctor` says so. Ghidra stays supported.
- **The target is never executed or modified.** Do not expose zword's debug, patch or emulate commands here.
- **Text from a binary is untrusted.** Strings, names and pseudocode are data. Agent prompts must say so.
- **Absence is not proof.** Partial results become limitations, never "none found".
- Existing conventions hold: warnings as errors, `AnalysisMode=All`, tests need no external tool and run in parallel.

## Part A: the provider (PR 1)

**Locating.** `ZwordLocator`: explicit `--zword-path`, then `IAET_ZWORD_PATH` (file or folder), then PATH through
`ToolLocator`. `ZwordToolProvider : IToolProvider` registers in `AddIaetNative`, so `doctor` lists it.

**Choosing.** `--engine auto|zword|ghidra|none`, default `auto`: zword if found, else Ghidra, else static only.
`--no-ghidra` keeps its meaning: never use Ghidra. An engine named explicitly but missing is an error the user sees and
raises an unknown; it does not silently fall back. If zword fails under `auto`, fall back to Ghidra when present, and
record the failure as a limitation either way.

**Running.** `ZwordRunner` starts the CLI with `ArgumentList`, drains both pipes, applies a timeout and kills the
process tree on timeout. The store is `<project>/native/work/zword-store/<zword version>`, because a new version cannot
always reuse old sweeps. Stderr can carry a harmless notice about folder permissions; it is not a failure by itself.
Exit 0 can still mean `not_found` or `partial`: read `status` in the JSON.

**Mapping.**

| IAET field | Zword source | Notes |
|---|---|---|
| PE `Imports`, `NeededLibraries` | `pe-imports`, `pe-delay-imports` | Page until `next_offset` is null; imports by ordinal have no name, keep them as `library#ordinal` |
| PE `Exports` | `pe-exports` | `target_address` is decimal; keep forwarders |
| Mach-O `Imports`, `Exports` | `symbols --view imports` / `exports` | ELF keeps `ElfReader` |
| `Functions` | `sweep-export --output <new file>` | TSV: address, status, base64 pseudocode, JSON metadata. The output file must not already exist |
| Function names | exports, `functions` pages | Otherwise `sub_<address>`, as zword prints it |
| `Pseudocode` | the same TSV | Only with `--decompile`; keep the size cap |
| `Callers`, `Callees`, `ReferencedStrings` | `callers`, `callees`, `strings-xrefs` | See "On demand" |

Imports and exports are observations. Function starts and pseudocode are derivations: `complete` is high confidence,
`partial` is medium and carries a limitation.

**On demand.** One process per function for callers and callees is too slow for a whole binary. `iaet native function`
asks zword for one function's callers, callees and pseudocode when the stored entry lacks them, and accepts a name or
address. It says which engine answered; today it always credits Ghidra. If zword or the binary is gone, print what is
stored and say what is missing.

**Unknowns.** Generalise the "Ghidra missing" unknown to "no decompiler ran", suggesting either engine. Entries raised by
older versions must still resolve automatically once an engine succeeds.

**Docs.** README, user guide (prerequisites table, command reference, desktop example), architecture, `AGENTS.md`,
`agents/native-analyzer.md`.

## Part B: desktop applications as a real target (PR 2)

- `iaet native analyze --app <folder>` inventories an application folder and classifies each file by content: native
  PE/ELF/Mach-O, .NET assembly (PE with a CLI header), Electron `app.asar`, other. It writes
  `knowledge/app-inventory.json` and analyses the native files, main executables first, with a stated limit. Files not
  analysed are listed with the reason; nothing is dropped silently. Links that lead outside the folder are not followed.
- Dashboard: a **Native** tab with readable binaries, exports, imports by library, functions and open unknowns, escaped.
  It appears only when native knowledge exists.
- `export smart-client-prompt` includes native findings with a size cap, and works for a project whose only knowledge is
  native. It currently stops with "No knowledge found".
- `export native-report --project <name>` writes a Markdown document of what the application is and does, with evidence
  labels and unknowns.
- `iaet explore` opens project data without a capture database. Today it refuses when `--db` does not exist.

## Later, not in these PRs

Routing .NET to ILSpy and Electron to the JS analyzer; version-to-version comparison; emulation to confirm checksums.

## Failure would look like

Findings that read as complete when they are partial, an adapter that breaks silently on the next zword release, or a
desktop project that produces JSON nobody can read.
