# Prybar

Prybar (formerly IAET) is a toolkit for discovering, capturing, analyzing, and documenting undocumented APIs from web applications, Android APKs, and BLE devices, and for writing down what an old program does. It intercepts HTTP traffic via the Chrome DevTools Protocol or a browser extension, decompiles APKs to extract endpoints and BLE services, traces data flows through source code, and persists everything to a local SQLite catalog for analysis and export.

Intended for educational and security research purposes only.

---

## Quick Start

### Install from source

```bash
# Build and install the prybar global tool
bash scripts/install.sh      # Linux / macOS / Git Bash
pwsh scripts/install.ps1     # Windows PowerShell
```

Or install manually:

```bash
dotnet pack src/Prybar.Cli/Prybar.Cli.csproj -c Release -o artifacts/
dotnet tool install -g Prybar.Cli --add-source artifacts/ --version 0.1.0
```

Verify:

```bash
prybar --version
```

### Web application investigation

```bash
# 1. Create a project
prybar project create --name my-target --url https://example.com --auth-required

# 2. Load the browser extension (extensions/prybar-capture/dist) in Chrome
# 3. Browse the target, click Stop, Export → saves capture.prybar.json

# 4. Import the capture
prybar import --file capture.prybar.json --project my-target

# 5. Generate outputs
prybar export openapi  --session-id <guid> --project my-target
prybar export narrative --session-id <guid> --project my-target
prybar export smart-client-prompt --project my-target
prybar analyze correlate --project my-target --session-id <guid>

# 6. Open the dynamic dashboard
prybar explore --db catalog.db --projects .prybar-projects
```

### Android APK + BLE device investigation

```bash
prybar project create --name my-device --url ble://device --target-type android
prybar apk decompile --project my-device --apk path/to/app.apk
prybar apk analyze   --project my-device --trace-dataflow
prybar apk ble       --project my-device --trace-dataflow
prybar apk ble       --project my-device --hci-log btsnoop_hci.log
prybar export smart-client-prompt --project my-device
prybar explore --db catalog.db --projects .prybar-projects
```

### Native code (APK `lib/*.so`, desktop binaries)

```bash
prybar doctor                                          # is zword / Ghidra / jadx / Playwright available?
prybar native analyze --project my-device              # auto-discovers lib/<abi>/*.so from the decompiled APK
prybar native analyze --project my-app --binary ./app.exe --decompile   # explicit binaries, with pseudocode
prybar native analyze --project my-app --app "C:/Program Files/Vendor App" --decompile   # a whole application folder
prybar native analyze --project my-app --program D:/tools/ShopFill.exe   # one .NET program in a folder with others
prybar export native-report --project my-app           # a readable document about the application
prybar native search  --project my-device --query frequency
prybar native function --project my-device --name Java_com_vendor_radio_NativeBridge_setFrequency
```

Static providers (ELF symbol tables, strings, URL/BLE-UUID extraction, JNI name decoding, library fingerprints) always run. Functions and pseudocode need one optional decompiler engine:

- **[zword](https://github.com/sai2fast/zword)** (used first, except for 32-bit Windows programs, when found on `PATH`, in `PRYBAR_ZWORD_PATH` or by `--zword-path`): one executable, no Java. It also reads the import and export tables of PE and Mach-O files. Zword is a young third-party project; Prybar is tested with version 0.2.4 and warns about any other.
- **Ghidra** 11.3 or later with the Java it needs (`GHIDRA_INSTALL_DIR` or `--ghidra-path`): used first for 32-bit Windows (x86) programs, because its code for them is better; zword then reads the tables, and finds the functions if Ghidra fails. Also used when zword is not found or fails, or when you pass `--engine ghidra`. With the debug file (PDB) of a C or C++ program, functions get their real names, and Prybar tells the program's own code from library code as far as the source files show it. See [the user guide](docs/user-guide.md#programs-in-c-and-c-use-the-debug-file).

With `--app`, other kinds of files go to their own analyzers: .NET files to **[ilspycmd](https://github.com/icsharpcode/ILSpy)** (optional: `dotnet tool install --global ilspycmd`, `PRYBAR_ILSPY_PATH` or `--ilspy-path`; types and P/Invoke calls are read without it), and Electron applications to Prybar's own reader. APKs are listed with the `prybar apk` commands to run.

Prybar installs none of these tools, and the target binary is never run or changed.

`prybar explore --projects .prybar-projects` shows the results in the Native tab. It needs no capture database. The [desktop walkthrough](docs/user-guide.md#use-case-5-documenting-a-windows-application) goes through all steps.

### Specification of an old program (.NET)

```bash
prybar project create --name shop-fill --url file://shop-fill --target-type desktop
prybar native analyze --project shop-fill --program D:/tools/ShopFill.exe
prybar spec facts     --project shop-fill       # facts, each with a quote from the program
# In Claude Code: "Write the specification of the project shop-fill"
prybar spec questions --project shop-fill       # what only you can answer
prybar spec answer QUE-1 "I start it every morning." --project shop-fill
prybar export spec    --project shop-fill       # prd.md, design.md, test-plan.md, questions.md
```

For a program whose source is lost, and that you want to understand or build again. Two agents do the reading: one writes, the other tries to prove it wrong. Prybar checks that every quote exists, and never runs the program. See the [walkthrough](docs/user-guide.md#use-case-6-writing-a-prd-and-design-document-for-an-old-program).

### Agent-driven investigation

```bash
prybar project create --name my-target --url https://example.com --auth-required
prybar investigate --project my-target
# Then tell Claude Code: "Investigate the project my-target"
# The Lead Investigator drives the process autonomously
```

See **[docs/user-guide.md](docs/user-guide.md)** for comprehensive step-by-step instructions covering all workflows.

---

## Features

- **Browser extension** — captures HTTP (fetch/XHR), WebSocket (text frames, and the size of binary ones), WebRTC (SDP/ICE), and SSE from any Chrome tab without a proxy
- **Playwright-based capture** — CDP session recording with stream monitoring (addresses of WebSocket, SSE, HLS, DASH and gRPC-Web streams, and WebSocket messages with `--capture-samples`)
- **Android APK analysis** — jadx decompilation, endpoint extraction, auth pattern detection, manifest permissions, network security config (cert pinning), network data flow tracing (Cronet support)
- **Native binary analysis** — ELF/PE/Mach-O identification, ELF import/export tables, JNI bridge decoding (`Java_*` → `class.method`), URL and BLE UUID literals, library fingerprints (OpenSSL, protobuf, Flutter, ...), PE/Mach-O import and export tables through zword, functions and pseudocode through an optional zword or Ghidra engine, with a content-addressed cache
- **Application inventory**: `prybar native analyze --app <folder>` lists every file of a desktop application as native, .NET, Electron, Android or other and gives each to the right analyzer: types, P/Invoke calls, HTTP calls and C# source of .NET files, and addresses and HTTP calls in the JavaScript of Electron applications. It names the analyzer of each file, or the reason why none read it
- **Specification of a program**: `prybar spec` and `prybar export spec` turn one .NET program into a PRD, a design document, a test plan and questions to its owner. Each statement names its evidence and says how certain it is, and answers of the owner are kept when the program changes
- **Evidence contract** — findings carry `observation | derivation | inference | unknown`, provider, artifact SHA-256, location, confidence and limitations; open questions are tracked in `knowledge/unknowns.json`
- **Environment check** — `prybar doctor [--json]` probes jadx, apktool, Java, Node, Playwright, zword, ilspycmd and Ghidra and lists which capabilities each unlocks
- **BLE device analysis** — service/characteristic UUID discovery from decompiled source, L2CAP dynamic channel parsing for non-GATT devices, BLE data flow tracing (characteristic to UI mapping), HCI snoop log import for runtime correlation
- **Protocol analysis**: field names for protojson, guessed from the values. A library for SIP, WebRTC and WebSocket streams is there too, but no command uses it yet
- **Cross-endpoint correlation** — value tracing across endpoints and streams to find data dependencies and the meaning of protojson fields
- **Agent investigation system** — autonomous multi-round investigation with 14 Claude Code agents including APK Analyzer, Native Analyzer, Spec Writer, Spec Critic, API Expert, and Lead Investigator with autonomous coordinator mode
- **SQLite endpoint catalog** — persistent storage with automatic deduplication and observation counting
- **Schema inference** — JSON Schema (draft-07), C# records, and OpenAPI 3.1 fragments; detects protojson
- **HTTP replay** — field-level JSON diff, pluggable auth provider, rate limiting, Polly retry + circuit breaker, dry-run mode
- **Export** — Markdown report, HTML, OpenAPI 3.1 YAML, Postman v2.1.0, typed C# client, HAR 1.2, narrative, AI client-generation prompt, adaptive smart-client-prompt (web, BLE, hybrid or native), native-report, specification of a program
- **Dynamic dashboard** — `prybar explore --db catalog.db --projects .prybar-projects` serves a live SPA with project selection, Native and Report tabs, Swagger UI, and next-steps recommendations. Without a capture database it shows project data only
- **Static dashboard** — `prybar dashboard` generates a self-contained HTML overview
- **Research state management** — `prybar project complete` and `prybar project rerun` for marking investigation lifecycle; auto-detect project status from captures and knowledge
- **Canonical export filenames** — `--project` flag on export commands writes outputs to the project's `output/` directory with consistent names
- **Compressed capture archival** — `prybar import --project` stores captures as `.prybar.json.gz`
- **Secrets management** — per-project `.env.prybar` file; never committed to git
- **Semi-autonomous crawler**: follows the first link on each page, with configurable depth, blacklists, and TypeScript recipe execution
- **Cookie analysis** — lifecycle tracking, rotation detection, expiry warnings across snapshots
- **Diagrams**: Mermaid. `prybar apk` draws data flows, and the Diagram Generator agent writes sequence, state and dependency diagrams

---

## CLI Reference

```
prybar
├── project
│   ├── create   --name <slug>  --url <url>
│   │            [--target-type web|android|desktop]  [--auth-required]
│   │            [--display-name <name>]
│   ├── list
│   ├── status   --name <name>
│   ├── archive  --name <name>
│   ├── complete --name <name>
│   └── rerun    --name <name>
│
├── capture
│   ├── start  --target <name>  --url <url>  --session <name>
│   │          [--profile <name>]  [--headless]
│   │          [--capture-streams]  [--capture-samples]
│   │          [--capture-duration <seconds>]  [--capture-frames <n>]
│   └── run    --recipe <path>  --session <name>
│
├── import     --file <path.prybar.json>  [--project <name>]
│             |--listen  [--port <n>]   (default port: 7474)
│
├── catalog
│   ├── sessions
│   └── endpoints  --session-id <guid>
│
├── streams
│   ├── list    --session-id <guid>
│   ├── show    --stream-id <guid>
│   └── frames  --stream-id <guid>
│
├── schema
│   ├── infer  --session-id <guid>  --endpoint <signature>
│   └── show   --session-id <guid>  --endpoint <signature>
│              --format <json|csharp|openapi>
│
├── replay
│   ├── run    --request-id <guid>  [--dry-run]
│   └── batch  --session-id <guid>  [--dry-run]
│
├── export
│   ├── report              --session-id <guid>  [--output <path>]  [--project <name>]
│   ├── html                --session-id <guid>  [--output <path>]  [--project <name>]
│   ├── openapi             --session-id <guid>  [--output <path>]  [--project <name>]
│   ├── postman             --session-id <guid>  [--output <path>]  [--project <name>]
│   ├── csharp              --session-id <guid>  [--output <path>]  [--project <name>]
│   ├── har                 --session-id <guid>  [--output <path>]  [--project <name>]
│   ├── narrative           --session-id <guid>  [--output <path>]  [--project <name>]
│   ├── client-prompt       --session-id <guid>  [--output <path>]  [--project <name>]
│   ├── smart-client-prompt --project <name>  [--language <lang>]
│   ├── native-report       --project <name>  [--output <path>]
│   └── spec                --project <name>  [--draft]
│
├── analyze
│   └── correlate  --project <name>  --session-id <guid>
│
├── crawl      --url <url>  [--target <name>]  [--session <name>]
│              [--max-depth <n>]  [--max-pages <n>]  [--max-duration <seconds>]
│              [--headless]  [--blacklist <pattern>]...
│              [--exclude-selector <css>]...  [--output <path>]
│
├── apk
│   ├── decompile  --project <name>  --apk <path>
│   │              [--jadx-path <path>]  [--mapping <mapping.txt>]
│   ├── analyze    --project <name>  [--trace-dataflow]
│   └── ble        --project <name>  [--trace-dataflow]  [--hci-log <path>]
│
├── native
│   ├── analyze   --project <name>  [--binary <path>]...  [--app <folder>]  [--program <file>]  [--max-files <n>]  [--accept-missing]
│   │             [--engine auto|zword|ghidra|none]
│   │             [--zword-path <path>]  [--zword-timeout <minutes>]  [--ghidra-path <dir>]
│   │             [--ilspy-path <path>]  [--ilspy-timeout <minutes>]  [--max-packed <n>]
│   │             [--decompile]  [--max-functions <n>]  [--no-ghidra]  [--no-cache]
│   │             [--language <ghidra-lang-id>]  [--ghidra-timeout <minutes>]
│   ├── search    --project <name>  --query <text>  [--limit <n>]
│   └── function  --project <name>  --name <fn|0xaddr>  [--binary <file>]
│                 [--zword-path <path>]  [--zword-timeout <minutes>]
│
├── spec
│   ├── facts      --project <name>  [--accept-missing]
│   ├── apply      --project <name>  --file <draft.json>  [--update]  [--ids]
│   ├── show       [<id> ...]  --project <name>  [--facts | --entries]
│   ├── check      --project <name>  [--all]
│   ├── questions  --project <name>  [--all]
│   ├── answer     <QUE-id>  "<text>"|--file <path>  --project <name>
│   │              |--from <other project>  --project <name>
│   ├── correct    <id>  "<text>"|--file <path>  --project <name>
│   └── decide     <REQ-id>  keep|change|drop|undecided  ["<reason>"|--file <path>]  --project <name>
│
├── doctor     [--json]
│
├── cookies
│   ├── snapshot  --project <name>
│   ├── diff      --project <name>  --before <guid>  --after <guid>
│   └── analyze   --project <name>
│
├── secrets
│   ├── set    --project <name>  --key <key>  --value <value>
│   ├── get    --project <name>  --key <key>
│   ├── list   --project <name>
│   └── audit  --project <name>
│
├── round
│   └── status  --project <name>
│
├── dashboard  [--project <name>]  [--open]
├── explore    [--db <path>]  [--port <n>]  [--projects <path>]
└── investigate [--project <name>]
```

---

## Architecture

See **[docs/architecture.md](docs/architecture.md)** for the full dependency diagram, the data flow and the reasons behind the design.

---

## Legal & Ethical Guidelines

- **Rate limiting** — introduce deliberate delays between automated actions.
- **Credential handling**: `catalog.db`, `.prybar.json` files and `captures/` hold the raw traffic, passwords and tokens included. Only the Playwright capture leaves out a few headers (`Authorization`, `Cookie`, `Set-Cookie`, CSRF tokens). The browser extension and `prybar import` leave out nothing. Exports, prompts, dashboards and the Explorer hide credentials when they are written or shown. See [What is hidden](docs/user-guide.md#what-is-hidden-and-what-is-not).
- **Single-account research** — only use accounts you own or have explicit written permission to test.
- **No credential publishing** — never commit capture databases, session files, `.env.prybar`, or logs that contain authentication material.

Use Prybar only on systems you own or have explicit permission to test. Unauthorized access to computer systems is illegal in most jurisdictions.

---

## Development

```bash
git clone https://github.com/mmackelprang/Prybar.git
cd Prybar

dotnet build Prybar.slnx
dotnet test  Prybar.slnx

# Pack NuGet packages
pwsh scripts/build.ps1 -Target pack
```

Artifacts are written to `artifacts/`.

The **[developer guide](docs/developer-guide.md)** says where things are, how to add a command, an export or a tool, and which parts are not connected yet.

---

## License

MIT — see [LICENSE](LICENSE).
