# IAET Architecture

## Assembly Dependency Diagram

```mermaid
graph TD
    Core["Iaet.Core
(contracts + domain models)
No external dependencies"]
    Capture["Iaet.Capture
Playwright + CDP"]
    Catalog["Iaet.Catalog
EF Core + SQLite"]
    Schema["Iaet.Schema
JSON/C#/OpenAPI generators
+ protojson detection
+ DeepFieldResolver"]
    Replay["Iaet.Replay
HttpReplayEngine · JsonDiffer"]
    Export["Iaet.Export
9 export formats + native report"]
    Crawler["Iaet.Crawler
BFS + RecipeRunner"]
    Explorer["Iaet.Explorer
Razor Pages + Minimal API
+ dynamic dashboard SPA"]
    Android["Iaet.Android
jadx decompilation
URL/auth/manifest extraction
BLE service discovery
L2CAP parser · HCI import
data flow tracing (Cronet)"]
    Native["Iaet.Native
ELF/PE/Mach-O detection · ELF reader
strings · JNI decoder · library fingerprints
zword / Ghidra engines + cache"]
    JsAnalysis["Iaet.JsAnalysis
Bundle analysis · URL extraction
CrossEndpointCorrelator
RecursiveProtojsonAnalyzer"]
    ProtocolAnalysis["Iaet.ProtocolAnalysis
WebSocket · SDP · SIP
WebRTC session reconstruction
HLS/DASH · state machines"]
    Agents["Iaet.Agents
Lead Investigator protocol
11 specialist agents"]
    Projects["Iaet.Projects
.iaet-projects/ store
auto-status detection"]
    Secrets["Iaet.Secrets
.env.iaet per project"]
    Cookies["Iaet.Cookies
Lifecycle + rotation"]
    Diagrams["Iaet.Diagrams
Sequence · DataFlow · StateMachine
DependencyGraph · ConfidenceAnnotator"]
    Cli["Iaet.Cli (dotnet global tool)"]

    Core --> Capture
    Core --> Catalog
    Core --> Schema
    Core --> Replay
    Core --> Export
    Core --> Crawler
    Core --> Android
    Core --> Native
    Native --> Cli
    Native --> Export
    Native --> Explorer
    Core --> JsAnalysis
    Core --> ProtocolAnalysis
    Core --> Diagrams
    Projects --> Cli
    Secrets --> Cli
    Agents --> Cli
    Cookies --> Cli
    Catalog --> Export
    Schema --> Export
    Catalog --> Explorer
    Schema --> Explorer
    Replay --> Explorer
    Export --> Explorer
    JsAnalysis --> Cli
    ProtocolAnalysis --> Cli
    Android --> Cli
    Diagrams --> Cli
    Capture --> Cli
    Catalog --> Cli
    Schema --> Cli
    Replay --> Cli
    Export --> Cli
    Crawler --> Cli
    Explorer --> Cli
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
capture → .iaet.json"]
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
    Schema["Iaet.Schema → SchemaResult
protojson detection
DeepFieldResolver"]
    Native["Iaet.Native
ELF/PE/Mach-O detection · ELF reader
strings · JNI decoder · library fingerprints
zword / Ghidra engines + cache"]
    JsAnalysis["Iaet.JsAnalysis
CrossEndpointCorrelator
value tracing across endpoints"]
    Protocol["Iaet.ProtocolAnalysis
SipAnalyzer · WebRtcSessionReconstructor
WebSocketAnalyzer"]
    Replay["Iaet.Replay → ReplayResult"]
    Export["Iaet.Export → OpenAPI / Postman / HAR
narrative / smart-client-prompt"]
    ApkAnalysis["Iaet.Android
APK decompile → static extract
BLE discovery · L2CAP · HCI import
data flow tracing (Cronet)"]
    NativeAnalysis["Iaet.Native
lib/*.so → ELF symbols · strings
JNI bridge · fingerprints
zword or Ghidra: functions · pseudocode"]
    Unknowns["knowledge/unknowns.json
residual-unknowns ledger"]
    Knowledge["knowledge/*.json
endpoints · protocols · BLE profile
correlations · dependencies"]
    Dashboard["Dashboard
static HTML or dynamic SPA
(iaet dashboard / iaet explore)"]
    Diagrams["Iaet.Diagrams
sequence · data flow · state machine"]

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
    SQLite --> Protocol
    SQLite --> Replay
    SQLite --> Export
    ApkAnalysis --> Knowledge
    ApkAnalysis -->|lib/*.so| NativeAnalysis
    NativeAnalysis --> Knowledge
    NativeAnalysis --> Unknowns
    Unknowns --> Dashboard
    JsAnalysis --> Knowledge
    Protocol --> Knowledge
    Knowledge --> Export
    Knowledge --> Dashboard
    Export --> Dashboard
    Diagrams --> Dashboard
```

## Design Decisions

### Dependency inversion via Iaet.Core
All concrete assemblies depend on `Iaet.Core`, never on each other. This keeps `Iaet.Capture` and `Iaet.Catalog` independently testable and swappable. The CLI is the only composition root.

### EF Core over raw SQLite
EF Core was chosen for migration management and LINQ query composition. The tradeoff is a larger binary; the benefit is that schema evolution (adding columns, indexes) is tracked in source-controlled migration files with zero manual SQL.

### Deduplication at write time
`EndpointGroup` rows are upserted every time a request is saved rather than computed on read. This keeps `GetEndpointGroupsAsync` O(1) per group and avoids full-table scans on large sessions.

### System.CommandLine (preview)
The CLI uses the `System.CommandLine` library for structured argument parsing, typed options, and built-in `--help` generation. The `System.CommandLine.Hosting` integration is not used; instead the DI host is built once in `Program.cs` and passed into each command factory, which keeps the host lifetime aligned with the process rather than the command.

### Redaction at the output, not in the catalog
The catalog holds the raw capture, because replay, schema inference and the comparison of a repeated import need the real values. `TrafficRedactor` in `Iaet.Export` hides credentials at every way out. `ExportContext.LoadAsync` infers schemas from the original data and gives the generators a redacted copy, so a generator cannot forget it. The Explorer reads the catalog through `RedactedCatalog` only, and a test calls every route that the application has. The static dashboard is generated from redacted copies of the project files.

Redaction must not change what a document says about the API. Only values change, JSON is edited in place, and a hidden id in a path stays an id, so requests still match their endpoint. When something cannot be read, it is hidden as a whole and the marker says so.

`TrafficRedactor` decides the format of a text once and gives it to one reader: JSON, form, multipart, HTTP message, server-sent events, markup, or plain text and scripts. A value that is a document of its own goes one level deeper, up to 8 levels, which bounds time and stack. `SecretNames` is the only list of names, `SecretValues` decides whether a value looks random, `KnownForms` has the token formats, and `KnownSecrets` finds stored and learned values. A mark is used wherever the type allows it. Only a JSON number becomes 0, because schemas and importers need a number there. The signature of an endpoint is made from the redacted URL, and the differences of a replay from two redacted bodies, so neither has rules of its own.

`RequestSanitizer` removes a few headers during a Playwright capture. It is not configurable. `iaet import` does not use it, so captures from the browser extension keep all headers.

### Playwright for capture
Playwright (Chromium via CDP) was chosen over raw proxy interception because it can capture traffic from single-page applications that make XHR/fetch calls inside complex authentication flows without requiring SSL certificate trust overrides on the host machine.

### Deep Field Resolver for protojson
Google APIs return protojson (positional JSON arrays with no field names). The Deep Field Resolver combines three strategies to infer field names: value-type heuristics, cross-endpoint correlation (shared values across responses), and ProtoFieldMapper (matching against `.proto` field names extracted from decompiled APK source).

### L2CAP parsing for non-GATT BLE
Many BLE devices use L2CAP dynamic channels instead of GATT for high-throughput data transfer. The L2CAP protocol extractor parses connection-oriented channel frames from HCI snoop logs, enabling analysis of devices that do not expose standard GATT services.

### Evidence over assertion
Borrowed from REA ("Reverse Engineer Anything"): a finding is only as good as the statement of how it was established. `Evidence` records carry an `EvidenceKind` (observation, derivation, inference, unknown), the producing provider, the artifact and its SHA-256, a location, a confidence level and explicit limitations. Questions that could not be answered become `ResidualUnknown` entries in `knowledge/unknowns.json` (merged by id, hand-resolvable) rather than disappearing from the narrative. Agents label every claim with one of the four kinds.

### Native analysis delegates to zword or Ghidra, never reimplements them
`Iaet.Native` runs cheap static providers itself (format detection, ELF `.dynsym`/`.dynamic`, strings, JNI name decoding, library fingerprints) because they need no external tool and already answer most API-investigation questions (which hosts, which UUIDs, which Java methods cross into native code, which crypto library). Disassembly and decompilation are delegated to Ghidra's headless analyzer through a packaged post-script (`IaetGhidraExport.java`) that exports functions, callers/callees, referenced strings and pseudocode as JSON. Ghidra is bring-your-own (located via `IAET_GHIDRA_PATH`, `GHIDRA_INSTALL_DIR`, `GHIDRA_HOME` or PATH), works in a scratch project that is deleted afterwards, and never modifies the input.

Zword is the first choice when it is found, because it is one executable without Java and also reads PE and Mach-O import and export tables. `ZwordClient` runs its command line and checks every JSON reply: exit code 0 can still mean `not_found` or `partial`, and a reply it does not understand becomes a limitation, never an empty result. The adapter is tested with zword 0.2.4 only, so any other version adds a limitation. Zword's debug, patch and emulate commands are not used.

Tables are recorded as observations. Functions are derivations: high confidence for status `complete`, medium for `partial`. Referenced strings are taken from the pseudocode, where zword prints the address of each string it resolved. Its full string index gave almost the same strings for `rtlsdr.dll` but needs minutes for a file the size of `ntdll.dll`. Callers and callees cost one process per function, so `iaet native function` asks for them on demand.

### Application inventory
`iaet native analyze --app` classifies files by their headers, never by extension: a PE file with a CLI header (data directory 14) is .NET, and an asar header marks Electron. A native program with the .NET bundle marker is a single-file .NET program, and `resources/app/package.json` next to `chrome_100_percent.pak` is an unpacked Electron application. It records every file it did not analyze with a reason, so the report cannot suggest that the application is smaller than it is. Links are not followed. The inventory describes one application, so each `--app` run drops earlier results under `native/app-binaries/`.

### Text from binaries is untrusted
Names, texts and pseudocode come from the analyzed file, and its author can put anything there. The Native tab builds its page with text nodes and event listeners, never with HTML strings. `NativeReportGenerator` escapes Markdown and picks code fences longer than any run of backticks in the content. `NativePromptSection` keeps such text in fenced blocks and tells the reader to treat it as data. The knowledge file can be many megabytes, so the Explorer serves it in parts: overview, one file, one function. The Report tab renders Markdown, so DOMPurify keeps only the elements that the report uses and only links to its own sections.

`SecretRedactor` hides common forms of credentials. It reads values with a scanner whose time grows linearly, because the text is hostile, and it is best effort by design.

### Explorer access
The Explorer has no login. It listens on localhost and rejects other host names, which stops DNS rebinding. It opens a capture database for reading first and shows project data only when the tables do not fit.

### Content-addressed provider cache
Headless Ghidra runs take minutes. Results are cached under `<project>/native/work/cache/` keyed by SHA-256(binary) + operation + script version + options, so identical inputs are never re-analyzed while a rebuilt binary or a new script version always is.

For zword the cache holds the exported sweep file, keyed by binary and zword version. It does not depend on IAET's options, so adding `--decompile` later does not sweep again. The cache exists because a second export from zword's store checks every stored function and took 85 s for `ntdll.dll`, against 2.5 s for the first sweep.

### Tool providers and `iaet doctor`
External engines implement `IToolProvider` (name, capabilities, `CheckAsync`). `iaet doctor [--json]` probes them together with jadx, apktool, Java, Node, Playwright and Python and reports which IAET capabilities each unlocks, so an investigation knows up front what it can and cannot do. It is read-only and never installs anything.

### Dynamic dashboard SPA
The `iaet explore` command serves a thin SPA that reads project data live from the catalog database and `.iaet-projects/` directory, replacing the previous 430KB+ static HTML dashboard with an interactive experience that supports project selection, live refresh, and embedded Swagger UI. Without a capture database an empty in-memory catalog takes its place, so no database file is created.
