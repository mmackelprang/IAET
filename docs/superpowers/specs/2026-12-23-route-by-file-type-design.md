# Route application files to the right analyzer: design

**Date:** 2026-12-23
**Status:** For review

## Why

`prybar native analyze --app <folder>` lists every file of an application but reads only machine code. The logic of many
desktop applications is somewhere else: in .NET assemblies, in the JavaScript of an Electron archive, or in an APK. One
command should send each kind to the analyzer that can read it, and say per file which one did, or why none did and
what to install.

## Approaches considered

| Approach | Trade-off | Decision |
|---|---|---|
| New knowledge file and own store for "managed code" | Clean model, but repeats copying, stopping, keeping earlier results, unknowns, redaction, report, dashboard and prompt | Rejected |
| New commands (`prybar dotnet`, `prybar electron`) called by `--app` | More surface for the same result; the user asked for one command | Rejected |
| Same run, same store: a .NET or Electron file gives a `NativeBinaryInfo` with a `Kind` | The type name says "native" for things that are not. Everything around it works unchanged | **Chosen** |

For .NET, reading types and P/Invoke declarations out of decompiled C# with patterns was rejected. .NET's own
`System.Reflection.Metadata` reads them from the file as facts, without loading or running it. ILSpy adds what it alone
can do: readable source, and unpacking single-file programs.

## Design

`NativeAppRun` selects and copies .NET files, Electron archives and native files. `AppFileAnalyzer` picks the analyzer:

| Kind | Read by | Gives |
|---|---|---|
| `native` | as before | as before |
| `native` with .NET inside (single file) | as before, then `ilspycmd -d` unpacks it and its own assemblies are read as below | both |
| `dotNet` | `dotnet-metadata` (built in), then `ilspycmd -p` | Types, P/Invoke (as imports with their library), addresses in texts; C# source, HTTP calls in it |
| `electronArchive` | `asar-reader` (built in) and `Prybar.JsAnalysis` | Addresses and `fetch`, `XMLHttpRequest` and `WebSocket` calls, with file and line |
| `electronFolder`: `package.json` of an unpacked `resources/app` | Its scripts are packed into one archive in the project, which is read the same way | same |
| `android` (`.apk`) | Not here. The reason, the open question and the console name the `prybar apk` commands. When the project already holds the decompiled copy of the same file, the inventory says so | |
| others | as before | as before |

`ilspycmd` is optional and never downloaded: `--ilspy-path`, `PRYBAR_ILSPY_PATH`, then `PATH`. Without it, types, P/Invoke
and texts are still read, and the missing source is a limitation and an open question with the install command.
`--engine none` means no external tool, so it also turns ILSpy off. An `--ilspy-path` that does not exist is an error.

### Output

- `knowledge/native-binaries.json`: new fields `kind`, `types`, `typeTotal`, `sourceFolder`, `sourceFileCount`, and
  `declaredBy` on imports. Older files stay readable.
- `knowledge/app-inventory.json`: `analyzedBy` for each file.
- `knowledge/unknowns.json`: sources `ilspycmd`, `dotnet-metadata`, `asar-reader` and `app-inventory`. A later run that does
  not raise the question again closes it.
- `native/source/<file>/<hash>-<ilspycmd version>/`: the C# files. The folder is moved into place in one step, so it is
  complete when it exists. It is the cache too: later runs use it, also when ILSpy is gone or fails.

### Evidence

| Finding | Kind |
|---|---|
| Types, P/Invoke declarations, texts, archive entries, addresses in JavaScript | observation |
| C# source and addresses found only there | derivation |
| HTTP method and path of a call | inference: read from the text of the call. In C#, only when the same file declares the receiver as `HttpClient` |
| What could not be read | unknown |

## Limits

| What | Limit |
|---|---|
| Files per kind | `--max-files` (25) for native, .NET and Electron each. System and Microsoft assemblies come last |
| ILSpy, per process | `--ilspy-timeout` (10 minutes), 1 GB and 100,000 files on disk, 1 MB of kept messages |
| Single-file program | Its main assembly and up to 9 others that are not from System or Microsoft |
| Archive | 2 GB, 64 MB header, 200,000 entries, 100 folders deep, 32 MB per script, 256 MB of scripts |
| Stored | 5,000 types, 5,000 P/Invoke declarations and 2,000 addresses per file |

Everything over a limit is counted in the limitations.

## Untrusted input

- Nothing from a target is run. Archive entries are never written to disk, so their names are only labels. Names with
  path parts, links, offsets outside the file and overlapping entries are skipped and counted.
- ILSpy looks for referenced assemblies by name. A reference whose name holds a path could make it open a file elsewhere,
  even on another computer, so such an assembly is not given to ILSpy.
- ILSpy skips bundle entries that point outside its output folder. This was checked with 9.1.0, so older major versions
  are not used to unpack.
- ILSpy also follows the references of the files that it finds. So it gets the file in a folder of its own, and may look in the
  application folder only when no file there has such a reference. In an unpacked program these files are deleted first.
- A name in a table that is too long to be checked, or a table with more than 10,000 references, counts as unsafe.
- A resource can be called `Client.cs`. The project file that ILSpy writes tells resources from source.
- Only `.cs` files are kept. A project file from a hostile assembly could run commands when it is built.
- The scripts are matched line by line, and minified code is one long line, so no work may depend on line length twice.

## Non-goals

Java, scripts, V8 snapshots and compiled JavaScript; packages in `node_modules` and scripts in `app.asar.unpacked` (counted);
GraphQL and configuration values, which have no place in this store; running `prybar apk` automatically, because a project
holds one APK and the run would replace it; unpacked Electron applications on macOS; `--binary` with a .NET file.

## Changes after the acceptance test

- Packed programs: the order is main assembly, own libraries (type in `.deps.json`, company, first part of the name), others,
  well-known and package libraries; within a group by distance over references. `contents.json` next to the source holds what
  was read and what was not. A higher `--max-packed` unpacks again only when something was over the limit.
- Costura: the resources `costura*.dll.compressed` are unpacked within limits (64 MB each, 256 MB together) and then
  handled like the files of a bundle. Only simple names become files.
- Paths in a file with HTTP code count as sent to a server when the name of the variable or method around them says so. They
  are inferences with low confidence and have no method.
- Saving is delayed by at most five seconds after a slow save, and happens while the next file is analyzed.
- `ilspycmd` always gets `--disable-updatecheck`, unless it refuses the option.
- A library in a package is a part of .NET only with a public key token of Microsoft or as "runtimepack" in `.deps.json`. The
  name alone does not count, so an own `System.Shop.dll` is read or named.
- A constant is left out when no text that the code loads contains it. The compiler copies constants to where they are used
  and joins neighbours, so the metadata shows this without following names. The joined path is reported too.
- Packages of Microsoft share the public keys of .NET. Lists of the names that come with each framework decide, together
  with the version and the target framework; otherwise the report says "from Microsoft, can be a package".
- Credentials in code are found by following brackets and operators, not by a grammar, so parts of a file work too. Weak
  names such as `token` count only with a value that looks random. Tuned on decompiled Microsoft code for few wrong hits.
- An `--app` run refuses a folder that is empty, unreadable or lost more than half of the analyzed files, unless
  `--accept-missing` is given. A file with the same name in another folder counts as present, as after an update.
- A failed save does not end a run. Results stay in memory for the next save, and only the last one is an error.
- The search for JavaScript calls ends after 20,000 calls per script, with a limitation.
