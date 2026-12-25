# Native Programs, Step 2a: Better Analysis. Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Give a C or C++ program functions with real names, readable pseudocode and a mark for the program's own code, so that step 2b can write a specification from it.

**Architecture:** `EngineRun` picks Ghidra first for 32-bit x86 programs and lets zword read only the import and export tables. A new `DebugFiles` finds the program's PDB and hands it to `GhidraHeadlessRunner`, which puts it beside its copy of the program. The Ghidra script exports more, and `FunctionOrigin` turns source paths into "own", "library" or "unknown".

**Tech Stack:** .NET 10, `System.Reflection.PortableExecutable`, Ghidra 12.1 script (Java), xUnit, FluentAssertions.

**Spec:** `docs/superpowers/specs/2026-12-23-app-specification-design.md`, section "Native programs"

## What was tested before this plan

Ghidra 12.1.4 against zword 0.2.4, on a 32-bit debug program with a PDB and on `where.exe` in 32 and 64 bits:

| | Ghidra | zword |
|---|---|---|
| 32-bit | Calls with arguments and texts; finds functions behind jump tables | 477 calls with "unknown arguments" in 106 functions of `where.exe`; misses `main` of the debug program |
| 64-bit | 95 functions in 25 s | 105 functions in 1 s, 36 calls with "unknown arguments" |

- Ghidra finds a PDB beside the program by the name recorded in the program, also when the program was renamed. It refuses one with another GUID and one that is damaged. Prybar needs no PDB reader of its own.
- zword's `sweep-export` ignores a PDB, also after `types-load`. Only its `decompile` for one function uses it.
- With a PDB, Ghidra knows the source file of most functions. Without one, its Function ID marks known library functions.

## Global Constraints

- Prybar never starts the analyzed program. Names, paths and texts from it are untrusted: `TerminalText.Escape` for the console, the Markdown escaping of `NativeReportGenerator` for documents.
- Only paths that Prybar chose are given to `analyzeHeadless`.
- This repository is public. Tests and docs use invented examples, never content of a real application.
- Warnings are errors. No test over 5 seconds. Tests need no zword, Ghidra, Java or network.
- `--engine zword`, `--engine ghidra` and `--no-ghidra` keep their meaning.
- `ScriptVersion` becomes `"3"` in the runner and the Java script together.

## Review Focus

1. The recorded PDB path is a network path (`\\server\share`), a device path, or has `..`: it is never opened (Task 3).
2. A PDB is added after the first run: the next run uses it and serves no old cache entry (Task 3).
3. Ghidra is chosen for a 32-bit program and fails, or Java is missing: zword's functions are used and the reason is shown (Task 1).
4. More functions than `--max-functions`: the program's own functions are kept first (Task 2).
5. Knowledge files written before this change still load (Task 2).

## Files

| File | Change |
|---|---|
| `src/Prybar.Native/EngineRun.cs`, `NativeBinaryAnalyzer.cs` | Order of the engines, tables only, PDB, new fields |
| `src/Prybar.Native/DebugFiles.cs` | New: recorded PDB name, and where the file is |
| `src/Prybar.Native/Ghidra/FunctionOrigin.cs` | New: own, library or unknown |
| `src/Prybar.Native/Ghidra/{PrybarGhidraExport.java,GhidraExportParser.cs,GhidraHeadlessRunner.cs}` | More data, PDB beside the copy |
| `src/Prybar.Core/Models/NativeBinaryInfo.cs` | New fields |
| `src/Prybar.Cli/Commands/{NativeCommand.cs,NativeAppRun.cs,NativeBinaryCopies.cs}`, `src/Prybar.Export/Generators/NativeReportGenerator.cs` | Keep the PDB in the project, show the new data |

---

### Task 1: Ghidra first for 32-bit x86

**Files:** Modify `EngineRun.cs`, `NativeBinaryAnalyzer.cs`, `NativeCommand.cs`, `docs/user-guide.md`, `README.md`. Test: `tests/Prybar.Native.Tests/EngineOrderTests.cs` (uses `FakeZword` and `FakeGhidra`).

**Interfaces, produces:** `EngineRun` takes the `BinaryDetection` in place of `BinaryFormat format`. `internal static bool EngineRun.PrefersGhidra(BinaryDetection detection, NativeEngine engine)`: true for `Auto`, `Pe`, 32 bits and architecture x86, whatever name `BinaryFormatDetector` gives it.

- [ ] **Step 1: Write the failing tests**
  - `X86_program_gets_functions_from_Ghidra_and_tables_from_zword`: `Functions` has `FUN_1`, `Imports` has `Sleep`, `Providers` contains both, and `FakeZword` got no `sweep-export`
  - `X64_program_still_uses_zword_first`: `FakeGhidra` was not started
  - `Named_engine_wins_over_the_rule`: `--engine zword` on x86 does not start `FakeGhidra`
  - `Zword_steps_in_when_Ghidra_fails`: functions from zword; `Limitations` has one line with `Ghidra run failed` and one with `Used zword for functions because Ghidra failed.`
  - `X86_program_without_Ghidra_uses_zword`: functions from zword; `Limitations` contains `Ghidra gives better code for 32-bit programs`
- [ ] **Step 2:** Run `dotnet test tests/Prybar.Native.Tests --filter EngineOrder`. Expected: FAIL.
- [ ] **Step 3:** Split `AnalyzeInStoreAsync` so that import and `ReadTablesAsync(sweep: null)` can run without the sweep, and order the engines in `ExecuteAsync`. When zword read the tables and Ghidra the functions, an export is a function if its address is an entry address in `Functions`.
- [ ] **Step 4:** Run the tests of the project. Expected: PASS. Update the engine table in the user guide and the README, and the engine line that `NativeCommand` prints.
- [ ] **Step 5:** Commit `feat(native): use Ghidra first for 32-bit programs`.

### Task 2: Keep what Ghidra knows about a function

**Files:** Modify the script, the parser, `NativeBinaryInfo.cs`, `EngineRun.cs`. Create `FunctionOrigin.cs`. Tests: `GhidraExportParserTests.cs`, `FunctionOriginTests.cs`.

**Interfaces, produces:**

```csharp
public enum CodeOrigin { Unknown, Own, Library }
// new on NativeFunction, all optional
string? FullName;          // with namespace or class, when it differs from Name
string? Signature;
bool IsGeneratedName;      // FUN_00401000, sub_401000: made up by the engine
CodeOrigin Origin;
string? SourceFile;        // file name only, never the folder
// Prybar.Native.Ghidra
internal static class FunctionOrigin { static CodeOrigin Of(string? sourcePath, bool knownLibraryFunction, string fullName); }
// new on GhidraExport
bool DebugFileLoaded;
```

The script adds per function `fullName` (`getName(true)`), `nameSource` (`getSymbol().getSource()`), `sourcePaths` (all different paths of `getSourceFileManager().getSourceMapEntries(entry)`, because an inlined header or a function that the linker merged with another one can stand first) and `functionId` (a bookmark whose category contains `Function ID`), and for the program `pdbLoaded` (option `PDB Loaded` of `Program Information`). It writes functions in this order: own, unknown, library, thunks. Then `--max-functions` cuts the least useful ones.

For step 2b: an optimized library template can hold the program's own code, for example the body of a lambda. A specification must count and name such functions instead of leaving them out.

The source of a function is its first path outside the library folders, else its first path. A path in a name, such as that of a lambda, is cut to the file name.

Rules of `FunctionOrigin.Of`, first match wins. Compare in lower case with `/`. A wrong "Library" hides behaviour, so a folder is only listed when an owner's project is unlikely to have it:

| Input | Result |
|---|---|
| path contains `/vc/include/`, `/vc/tools/msvc/`, `/crt_bld/`, `/vc/crt/src/`, `/vc98/crt/src/`, `/vctools/crt`, `/crts/ucrt/`, `/windows kits/`, `/microsoft sdks/`, `/public/sdk/inc/`, `/vc/atlmfc/`, `/vc98/atl/`, `/vc98/mfc/`, `/vc98/include/` | Library |
| any other path | Own |
| no path, `knownLibraryFunction` | Library |
| no path, name starts with `std::` or `_RTC_` | Library |
| else | Unknown |

- [ ] **Step 1:** Failing tests: one `[InlineData]` per row above with invented paths (`/c:/work/shopfill/orders.cpp` is Own); `Parser_reads_names_origin_and_signature`; `Source_file_is_stored_without_its_folder`; `Old_export_without_the_new_fields_still_parses`; `Knowledge_written_before_loads_with_Origin_Unknown`; `Script_and_runner_have_the_same_version`.
- [ ] **Step 2:** Run them. Expected: FAIL.
- [ ] **Step 3:** Implement. `decompileError` becomes the function's `Status` value `failed`; a function with code gets no status. zword functions set only `IsGeneratedName`.
- [ ] **Step 4:** Run the tests of the project. Expected: PASS. Run the script once with real Ghidra on a copy of a 32-bit system program: exit 0, functions present, no `error:` in the log.
- [ ] **Step 5:** Commit `feat(native): tell a program's own functions from library code`.

### Task 3: Use the program's debug file

**Files:** Create `DebugFiles.cs`, `tests/Prybar.Native.Tests/DebugFilesTests.cs`. Modify `GhidraHeadlessRunner.cs`, `EngineRun.cs`, `NativeBinaryAnalyzer.cs`, `NativeAppRun.cs`, `NativeBinaryCopies.cs`, `NativeBinaryInfo.cs`.

**Interfaces, produces:**

```csharp
public enum DebugFileState { NotRecorded, NotFound, Refused, Used, NotUsed }   // NotUsed: found, but the engine was not Ghidra
public sealed record DebugFileInfo(string Name, DebugFileState State, string? Sha256);
NativeBinaryInfo.DebugFile : DebugFileInfo?

public static class DebugFiles {
  static string? RecordedPath(string programPath);                         // CodeView entry; null when there is none or it is damaged
  static FileInfo? Find(string programPath, string? sourceFolder);         // sourceFolder first, then the recorded folder
  static string? CopyIntoProject(FileInfo pdb, string programSha256, string nativeDirectory); } // native/debug-files/<sha12>/<name>
NativeAnalysisOptions.DebugFilePath : string?
GhidraRunOptions.DebugFilePath : string?
```

- The name is the last part of the recorded path. It must end in `.pdb` and hold only letters, digits, space, `.`, `_`, `-`, `+`; otherwise nothing is searched.
- The recorded folder is only used when it is `<letter>:\` on a drive of type `Fixed`, without `..`. Nothing is opened over the network because of a path in a program.
- The runner copies the PDB beside `program.bin` under its recorded name. `ParameterKey()` gets `;pdb=<sha256>`.
- `Used` and `Refused` come from `DebugFileLoaded`.

- [ ] **Step 1:** Failing tests. A small PE with a CodeView entry is built in the test with `DebugDirectoryBuilder` and `PEBuilder`.
  - `Finds_the_file_next_to_the_program`, `Finds_the_file_in_the_recorded_folder`
  - `Never_looks_at_a_path_that_is_not_a_local_folder` with `\\server\share\a.pdb`, `\\?\C:\a.pdb`, `C:\x\..\a.pdb`, `a.pdb`
  - `Refuses_a_name_that_a_batch_file_could_misread` with `a&b.pdb`
  - `Runner_puts_the_file_beside_the_program_under_its_recorded_name`
  - `Adding_the_file_later_does_not_serve_the_old_result`
  - `State_is_Refused_when_Ghidra_did_not_load_it`
  - `Later_run_without_the_original_folder_uses_the_copy_in_the_project`
- [ ] **Step 2:** Run them. Expected: FAIL.
- [ ] **Step 3:** Implement. The limitation texts are: `The program names a debug file (<name>) that was not found; function names are made up by the engine.` and `The debug file <name> belongs to another build and was not used.`
- [ ] **Step 4:** Run the tests of the project. Expected: PASS.
- [ ] **Step 5:** Commit `feat(native): use a matching PDB for names and types`.

### Task 4: Show it

**Files:** Modify `NativeCommand.cs`, `NativeReportGenerator.cs`, `docs/user-guide.md`, `docs/architecture.md`, `README.md`, `agents/native-analyzer.md`, the design document. Tests: `tests/Prybar.Cli.Tests/{NativeAndDoctorCommandTests,NativeFunctionLookupTests}.cs`, `tests/Prybar.Export.Tests/.../NativeGeneratorTests.cs`.

- [ ] **Step 1:** Failing tests.
  - `Analyze_prints_origin_counts`: `Functions:   120 (9 own, 80 library, 31 unknown)`
  - `Function_prints_full_name_signature_and_source_file`, and `name made up by the engine` for a generated one
  - `Function_is_found_by_its_full_name_and_by_its_short_name`; several matches are listed with addresses
  - `Report_lists_own_functions_first_and_library_functions_only_as_a_count`
  - `Report_names_the_state_of_the_debug_file`
- [ ] **Step 2:** Run them. Expected: FAIL.
- [ ] **Step 3:** Implement. In the design document, replace the sentence about testing Ghidra with the result above.
- [ ] **Step 4:** Run all test projects. Expected: PASS. Then run `prybar native analyze --decompile` with real tools on a 32-bit program with its PDB, the same without it, and a 64-bit program. Expected: `main` has its name and is own code; without the PDB the limitation names the missing file; the 64-bit program uses zword.
- [ ] **Step 5:** Commit `docs(native): describe engines, debug files and origin of functions`.

## Afterwards: step 2b

A pull request and plan of its own, written when this one is merged: `--program` for C and C++ programs, pseudocode as evidence in its own folder, facts from imports, texts, call arguments and error branches, a rule that nothing from pseudocode counts as "observed", the wording of both agents, and the trial on a program whose source is known.
