# Prybar Architecture

## Assembly Dependency Diagram

An arrow goes from a library to the one that uses it.

```mermaid
graph TD
    Core["Prybar.Core
(contracts + domain models)
No external dependencies"]
    Capture["Prybar.Capture
Playwright + CDP"]
    Catalog["Prybar.Catalog
EF Core + SQLite"]
    Schema["Prybar.Schema
JSON/C#/OpenAPI generators
+ protojson detection
+ DeepFieldResolver"]
    Replay["Prybar.Replay
HttpReplayEngine · JsonDiffer"]
    Export["Prybar.Export
9 export formats + native report"]
    Crawler["Prybar.Crawler
BFS + RecipeRunner"]
    Explorer["Prybar.Explorer
Razor Pages + Minimal API
+ dynamic dashboard SPA"]
    Android["Prybar.Android
jadx decompilation
URL/auth/manifest extraction
BLE service discovery
L2CAP parser · HCI import
data flow tracing (Cronet)"]
    Native["Prybar.Native
ELF/PE/Mach-O detection · ELF reader
strings · JNI decoder · library fingerprints
zword / Ghidra engines + cache"]
    Specification["Prybar.Specification
facts · drafts · check
answers of the owner
PRD · design · test plan"]
    JsAnalysis["Prybar.JsAnalysis
Bundle analysis · URL extraction
CrossEndpointCorrelator
RecursiveProtojsonAnalyzer"]
    ProtocolAnalysis["Prybar.ProtocolAnalysis
WebSocket · SDP · SIP
WebRTC session reconstruction
HLS/DASH · state machines
not used by a command yet"]
    Agents["Prybar.Agents
rounds of an investigation
not used by a command yet"]
    Projects["Prybar.Projects
.prybar-projects/ store
auto-status detection"]
    Secrets["Prybar.Secrets
.env.prybar per project"]
    Cookies["Prybar.Cookies
Lifecycle + rotation"]
    Diagrams["Prybar.Diagrams
Sequence · DataFlow · StateMachine
DependencyGraph · ConfidenceAnnotator"]
    Cli["Prybar.Cli (dotnet global tool)"]

    Core --> Agents
    Projects --> Agents
    Secrets --> Agents
    Core --> Android
    JsAnalysis --> Android
    Core --> Capture
    Crawler --> Capture
    Core --> Catalog
    Core --> Cookies
    Capture --> Cookies
    Core --> Crawler
    Catalog --> Crawler
    Core --> Diagrams
    Android --> Diagrams
    Core --> Explorer
    Catalog --> Explorer
    Schema --> Explorer
    Replay --> Explorer
    Export --> Explorer
    Native --> Explorer
    Projects --> Explorer
    Secrets --> Explorer
    Core --> Export
    Catalog --> Export
    Schema --> Export
    Native --> Export
    Core --> JsAnalysis
    Core --> Native
    JsAnalysis --> Native
    Core --> Projects
    Core --> ProtocolAnalysis
    Core --> Replay
    Core --> Schema
    JsAnalysis --> Schema
    Core --> Secrets
    Core --> Specification
    Native --> Specification
    Export --> Specification
    Core --> Cli
    Capture --> Cli
    Catalog --> Cli
    Schema --> Cli
    Replay --> Cli
    Export --> Cli
    Crawler --> Cli
    Explorer --> Cli
    Projects --> Cli
    Secrets --> Cli
    Agents --> Cli
    Cookies --> Cli
    Diagrams --> Cli
    Android --> Cli
    Native --> Cli
    Specification --> Cli
```

## Data Flow

```mermaid
graph TD
    Browser["Browser interaction
(extension or Playwright)"]
    Cdp["CdpNetworkListener
(Playwright CDP events)
raw IRequest / IResponse pairs"]
    Extension["Browser Extension
fetch/XHR/WebSocket/WebRTC/SSE
capture → .prybar.json"]
    Sanitizer["RequestSanitizer.SanitizeHeaders
credential headers → REDACTED"]
    CapturedReq["CapturedRequest
(immutable record)"]
    Catalog["IEndpointCatalog.SaveRequestAsync"]
    Normalizer["EndpointNormalizer.Normalize
path segment ID detection → placeholder
produces EndpointSignature"]
    InsertReq["INSERT CapturedRequestEntity"]
    UpsertGroup["UPSERT EndpointGroupEntity
(dedup + count)"]
    SQLite["SQLite
catalog.db"]
    Schema["Prybar.Schema → SchemaResult
protojson detection
DeepFieldResolver"]
    Native["Prybar.Native
ELF/PE/Mach-O detection · ELF reader
strings · JNI decoder · library fingerprints
zword / Ghidra engines + cache"]
    JsAnalysis["Prybar.JsAnalysis
CrossEndpointCorrelator
value tracing across endpoints"]
    Replay["Prybar.Replay → ReplayResult"]
    Export["Prybar.Export → OpenAPI / Postman / HAR
narrative / smart-client-prompt"]
    ApkAnalysis["Prybar.Android
APK decompile → static extract
BLE discovery · L2CAP · HCI import
data flow tracing (Cronet)"]
    NativeAnalysis["Prybar.Native
lib/*.so → ELF symbols · strings
JNI bridge · fingerprints
zword or Ghidra: functions · pseudocode"]
    Spec["Prybar.Specification
spec/evidence · spec.json · answers.json
output/prd.md · design.md
test-plan.md · questions.md"]
    Unknowns["knowledge/unknowns.json
residual-unknowns ledger"]
    Knowledge["knowledge/*.json
endpoints · protocols · BLE profile
correlations · dependencies"]
    Dashboard["Dashboard
static HTML or dynamic SPA
(prybar dashboard / prybar explore)"]
    Diagrams["Prybar.Diagrams
data flow (prybar apk)"]

    Browser --> Cdp
    Browser --> Extension
    Extension -->|import, headers as they are| CapturedReq
    Cdp --> Sanitizer
    Sanitizer --> CapturedReq
    CapturedReq --> Catalog
    Catalog --> Normalizer
    Catalog --> InsertReq
    Catalog --> UpsertGroup
    UpsertGroup --> SQLite
    SQLite --> Schema
    SQLite --> JsAnalysis
    SQLite --> Replay
    SQLite --> Export
    ApkAnalysis --> Knowledge
    ApkAnalysis -->|lib/*.so| NativeAnalysis
    NativeAnalysis --> Knowledge
    NativeAnalysis --> Unknowns
    Unknowns --> Dashboard
    Knowledge -->|one .NET program| Spec
    JsAnalysis --> Knowledge
    Knowledge --> Export
    Knowledge --> Dashboard
    Export --> Dashboard
    Diagrams --> Dashboard
```

## Design Decisions

### Dependency inversion via Prybar.Core
Every library depends on `Prybar.Core` and gets services of others through its interfaces. Some also use another library directly, as the diagram shows: `Prybar.Export` builds on the catalog, the schemas and the native findings, and `Prybar.Specification` on the export for its redaction. There are no cycles. Services are put together in two places: `Program.cs` for the commands, and `ExplorerApp` for the web host of `prybar explore`.

Some parts are built and tested, but no command uses them yet. The [developer guide](developer-guide.md#built-but-not-connected) lists them.

### EF Core over raw SQLite
EF Core was chosen for migration management and LINQ query composition. The tradeoff is a larger binary; the benefit is that schema evolution (adding columns, indexes) is tracked in source-controlled migration files with zero manual SQL.

### Deduplication at write time
`EndpointGroup` rows are upserted every time a request is saved rather than computed on read. This keeps `GetEndpointGroupsAsync` O(1) per group and avoids full-table scans on large sessions.

### System.CommandLine (preview)
The CLI uses the `System.CommandLine` library for structured argument parsing, typed options, and built-in `--help` generation. The `System.CommandLine.Hosting` integration is not used; instead the DI host is built once in `Program.cs` and passed into each command factory, which keeps the host lifetime aligned with the process rather than the command.

### Redaction at the output, not in the catalog
The catalog holds the raw capture, because replay, schema inference and the comparison of a repeated import need the real values. `TrafficRedactor` in `Prybar.Export` hides credentials at every way out. `ExportContext.LoadAsync` infers schemas from the original data and gives the generators a redacted copy, so a generator cannot forget it. The Explorer reads the catalog through `RedactedCatalog` only, and a test calls every route that the application has. The static dashboard is generated from redacted copies of the project files.

Redaction must not change what a document says about the API. Only values change, JSON is edited in place, and a hidden id in a path stays an id, so requests still match their endpoint. When something cannot be read, it is hidden as a whole and the marker says so.

`TrafficRedactor` decides the format of a text once and gives it to one reader: JSON, form, multipart, HTTP message, server-sent events, markup, or plain text and scripts. A value that is a document of its own goes one level deeper, up to 8 levels, which bounds time and stack. `SecretNames` is the only list of names, `SecretValues` decides whether a value looks random, `KnownForms` has the token formats, and `KnownSecrets` finds stored and learned values. A mark is used wherever the type allows it. Only a JSON number becomes 0, because schemas and importers need a number there. The signature of an endpoint is made from the redacted URL, and the differences of a replay from two redacted bodies, so neither has rules of its own.

`RequestSanitizer` removes a few headers during a Playwright capture. It is not configurable. `prybar import` does not use it, so captures from the browser extension keep all headers.

### Playwright for capture
Playwright (Chromium via CDP) was chosen over raw proxy interception because it can capture traffic from single-page applications that make XHR/fetch calls inside complex authentication flows without requiring SSL certificate trust overrides on the host machine.

### Deep Field Resolver for protojson
Google APIs return protojson (positional JSON arrays with no field names). The Deep Field Resolver infers field names from the values. The code can also use the path of the endpoint, and field names that `ProtoFieldMapper` finds in decompiled source, but no command passes these yet. `prybar analyze correlate` compares values across endpoints on its own.

### L2CAP parsing for non-GATT BLE
Many BLE devices use L2CAP dynamic channels instead of GATT for high-throughput data transfer. The L2CAP protocol extractor parses connection-oriented channel frames from HCI snoop logs, enabling analysis of devices that do not expose standard GATT services.

### Evidence over assertion
Borrowed from REA ("Reverse Engineer Anything"): a finding is only as good as the statement of how it was established. `Evidence` records carry an `EvidenceKind` (observation, derivation, inference, unknown), the producing provider, the artifact and its SHA-256, a location, a confidence level and explicit limitations. Questions that could not be answered become `ResidualUnknown` entries in `knowledge/unknowns.json` (merged by id, hand-resolvable) rather than disappearing from the narrative. Agents label every claim with one of the four kinds.

### Native analysis delegates to zword or Ghidra, never reimplements them
`Prybar.Native` runs cheap static providers itself (format detection, ELF `.dynsym`/`.dynamic`, strings, JNI name decoding, library fingerprints) because they need no external tool and already answer most API-investigation questions (which hosts, which UUIDs, which Java methods cross into native code, which crypto library). Disassembly and decompilation are delegated to Ghidra's headless analyzer through a packaged post-script (`PrybarGhidraExport.java`) that exports functions with their full names, signatures and source files, callers/callees, referenced strings and pseudocode as JSON. It needs Ghidra 11.3 or later, which has the source file map. Ghidra is bring-your-own (located via `PRYBAR_GHIDRA_PATH`, `GHIDRA_INSTALL_DIR`, `GHIDRA_HOME` or PATH), works in a scratch project that is deleted afterwards, and never modifies the input.

Zword is the first choice when it is found, because it is one executable without Java and also reads PE and Mach-O import and export tables. The exception is a 32-bit x86 PE file: zword misses many call arguments there, so Ghidra recovers the functions and zword only reads the tables, without a sweep. `EngineRun.PrefersGhidra` holds this rule. It applies only when no engine is named, and zword does the sweep when Ghidra is missing, fails or finds no functions. `ZwordClient` runs its command line and checks every JSON reply: exit code 0 can still mean `not_found` or `partial`, and a reply it does not understand becomes a limitation, never an empty result. The adapter is tested with zword 0.2.4 only, so any other version adds a limitation. Zword's debug, patch and emulate commands are not used.

Tables are recorded as observations. Functions are derivations: high confidence for status `complete`, medium for `partial`. Referenced strings are taken from the pseudocode, where zword prints the address of each string it resolved. Its full string index gave almost the same strings for `rtlsdr.dll` but needs minutes for a file the size of `ntdll.dll`. Callers and callees cost one process per function, so `prybar native function` asks for them on demand.

`EarlierResults` compares a run with the stored result of the same bytes. Functions from Ghidra are not replaced by those of zword standing in, by a run that lost the debug file, or by one that ran out of time. An engine that the user named, or code that the user asked for, counts more. A result of an analysis that was stopped at its time limit is never cached.

### A debug file is found by Prybar and judged by Ghidra
`DebugFiles` reads the CodeView entry of a PE file (`RSDS`, and `NB10` of old linkers) and looks for the PDB beside the program, then in the recorded folder. The path is text from an untrusted file: only a plain name ending in `.pdb` is accepted, and the folder only on a fixed local drive, without links. The runner puts the file beside its copy of the program in the temporary folder, where Ghidra finds it and checks that it belongs to the build. Prybar has no PDB reader. Its hash is part of the cache key, so adding the file later does not serve the old result. If Ghidra fails with it, the run is repeated without it, because a debug file must never cost results.

Copies are in `native/debug-files/<program>/<content>/`, both folders named after the start of the SHA-256, so a new build never overwrites the file of an old one. The empty file `loaded` marks a copy that Ghidra has loaded, which then comes first. Nothing cleans up this folder.

### Own code or library code is an inference
`FunctionOrigin` sorts functions into own, library and unknown: by the folder of the source file, else by Ghidra's Function ID, else by names like `std::`. A wrong "library" would hide what the program does, so the list of library folders is short, one source file outside them makes a function "own", and everything else is "unknown". An optimized library template can still hold the program's own code, so readers get library functions as a count and never as proof. `PrybarGhidraExport.java` has the same rule and writes own functions first and stubs last, because `--max-functions` cuts from the end. Only the name of a source file is stored, and `NamePaths` cuts paths that clang writes into names of lambdas: a folder can hold the name of a person. The raw export in `native/work/cache/` still has the paths.

### Application inventory
`prybar native analyze --app` classifies files by their headers, never by extension: a PE file with a CLI header (data directory 14) is .NET, and an asar header marks Electron. A native program with the .NET bundle marker is a single-file .NET program, and `resources/app/package.json` next to `chrome_100_percent.pak` is an unpacked Electron application. It records every file it did not analyze with a reason, so the report cannot suggest that the application is smaller than it is. Links are not followed. The inventory describes one application, so each `--app` run drops earlier results under `native/app-binaries/`.

### Each file goes to the analyzer for its kind
`AppFileAnalyzer` sends .NET files to `DotNetAnalyzer` and Electron archives to `ElectronAnalyzer`. Their results are `NativeBinaryInfo` records with a `Kind`, so stopping, keeping earlier results, unknowns, redaction, the report and the dashboard work the same for all. Types and P/Invoke declarations are read with `System.Reflection.Metadata`, because they are facts in the file. Only the C# source needs ilspycmd. `AsarReader` checks every name, place and size in an archive and never writes an entry to disk. APKs are left to `prybar apk`, because a project holds one. See the [design](superpowers/specs/2026-12-23-route-by-file-type-design.md).

### Text from binaries is untrusted
Names, texts and pseudocode come from the analyzed file, and its author can put anything there. The Native tab builds its page with text nodes and event listeners, never with HTML strings. `NativeReportGenerator` escapes Markdown and picks code fences longer than any run of backticks in the content. `NativePromptSection` keeps such text in fenced blocks and tells the reader to treat it as data. The knowledge file can be many megabytes, so the Explorer serves it in parts: overview, one file, one function. The Report tab renders Markdown, so DOMPurify keeps only the elements that the report uses and only links to its own sections.

`SecretRedactor` hides common forms of credentials. It reads values with a scanner whose time grows linearly, because the text is hostile, and it is best effort by design.

### The specification is data, the documents are output
`Prybar.Specification` keeps what a program does in `spec/spec.json`: facts with a quote, and entries (features, requirements, design entries, tests, questions) that name the facts they rest on. The four documents are generated from it, so nobody edits them and nothing can be lost there. What the headers and attributes of the program file say about its build is read by `ProgramBuild`, which replaces the name of a user in the path of the PDB file before anything is stored. `FactsRun` reads the facts from redacted copies in `spec/evidence/` with Roslyn as a parser only. A fact keeps its id as long as its kind, subject and value are the same, whatever the file hash, line or decompiler version, so an answer of the owner stays valid after a new build. The same facts do not make every statement true: `CodeChanges` compares the copies of both builds member by member, and the entries with facts in changed code are warned about until they were looked at. `EvidenceSha256` in `spec.json` ties the file to its copies, and a run that was ended in between is put right by the next one.

Agents in Claude Code do the reasoning. Prybar calls no AI service, and trusts no draft: `DraftRun` takes all of it or nothing, and looks for each quote in the copy. `SpecCheck` proves that quotes exist and that statements name their evidence. It does not judge what a quote means, and says so. That is the task of a second agent that did not write the draft (`agents/spec-critic.md`).

The words of the owner are in `spec/answers.json`. Only `spec answer`, `correct` and `decide` write there, and they are stored exactly as given, because nobody can make them again. The documents call only these words "confirmed by you".

### Files that another program has open
`FileInUse` in `Prybar.Core` tells an error that can be over in a moment (a virus scanner, an editor, another run) from a damaged file or missing rights. It opens a file for reading and waits a moment for it, and it holds the lock files with which runs take turns, such as `spec/.lock`. A lock ends with its process, so a crash leaves none behind.

### Explorer access
The Explorer has no login. It listens on localhost and rejects other host names, which stops DNS rebinding. It opens a capture database for reading first and shows project data only when the tables do not fit.

### Content-addressed provider cache
Headless Ghidra runs take minutes. Results are cached under `<project>/native/work/cache/` keyed by SHA-256(binary) + operation + script version + options, so identical inputs are never re-analyzed while a rebuilt binary or a new script version always is.

For zword the cache holds the exported sweep file, keyed by binary and zword version. It does not depend on Prybar's options, so adding `--decompile` later does not sweep again. The cache exists because a second export from zword's store checks every stored function and took 85 s for `ntdll.dll`, against 2.5 s for the first sweep.

### Tool providers and `prybar doctor`
External engines implement `IToolProvider` (name, capabilities, `CheckAsync`). `prybar doctor [--json]` probes them together with jadx, apktool, Java, Node, Playwright and Python and reports which Prybar capabilities each unlocks, so an investigation knows up front what it can and cannot do. It is read-only and never installs anything.

### Dynamic dashboard SPA
The `prybar explore` command serves a thin SPA that reads project data live from the catalog database and `.prybar-projects/` directory, replacing the previous 430KB+ static HTML dashboard with an interactive experience that supports project selection, live refresh, and embedded Swagger UI. Without a capture database an empty in-memory catalog takes its place, so no database file is created.
