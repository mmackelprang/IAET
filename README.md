# IAET — Internal API Extraction Toolkit

IAET is a toolkit for discovering, capturing, analyzing, and documenting undocumented APIs from web applications, Android APKs, and BLE devices. It intercepts HTTP traffic via the Chrome DevTools Protocol or a browser extension, decompiles APKs to extract endpoints and BLE services, traces data flows through source code, and persists everything to a local SQLite catalog for analysis and export.

Intended for educational and security research purposes only.

---

## Quick Start

### Install from source

```bash
# Build and install the iaet global tool
bash scripts/install.sh      # Linux / macOS / Git Bash
pwsh scripts/install.ps1     # Windows PowerShell
```

Or install manually:

```bash
dotnet pack src/Iaet.Cli/Iaet.Cli.csproj -c Release -o artifacts/
dotnet tool install -g Iaet.Cli --add-source artifacts/ --version 0.1.0
```

Verify:

```bash
iaet --version
```

### Web application investigation

```bash
# 1. Create a project
iaet project create --name my-target --url https://example.com --auth-required

# 2. Load the browser extension (extensions/iaet-capture/dist) in Chrome
# 3. Browse the target, click Stop, Export → saves capture.iaet.json

# 4. Import the capture
iaet import --file capture.iaet.json --project my-target

# 5. Generate outputs
iaet export openapi  --session-id <guid> --project my-target
iaet export narrative --session-id <guid> --project my-target
iaet export smart-client-prompt --project my-target
iaet analyze correlate --project my-target --session-id <guid>

# 6. Open the dynamic dashboard
iaet explore --db catalog.db --projects .iaet-projects
```

### Android APK + BLE device investigation

```bash
iaet project create --name my-device --url ble://device --target-type android
iaet apk decompile --project my-device --apk path/to/app.apk
iaet apk analyze   --project my-device --trace-dataflow
iaet apk ble       --project my-device --trace-dataflow
iaet apk ble       --project my-device --hci-log btsnoop_hci.log
iaet export smart-client-prompt --project my-device
iaet explore --db catalog.db --projects .iaet-projects
```

### Native code (APK `lib/*.so`, desktop binaries)

```bash
iaet doctor                                          # is zword / Ghidra / jadx / Playwright available?
iaet native analyze --project my-device              # auto-discovers lib/<abi>/*.so from the decompiled APK
iaet native analyze --project my-app --binary ./app.exe --decompile   # explicit binaries, with pseudocode
iaet native analyze --project my-app --app "C:/Program Files/Vendor App" --decompile   # a whole application folder
iaet export native-report --project my-app           # a readable document about the application
iaet native search  --project my-device --query frequency
iaet native function --project my-device --name Java_com_vendor_radio_NativeBridge_setFrequency
```

Static providers (ELF symbol tables, strings, URL/BLE-UUID extraction, JNI name decoding, library fingerprints) always run. Functions and pseudocode need one optional decompiler engine:

- **[zword](https://github.com/sai2fast/zword)** (used first when found on `PATH`, in `IAET_ZWORD_PATH` or by `--zword-path`): one executable, no Java. It also reads the import and export tables of PE and Mach-O files. Zword is a young third-party project; IAET is tested with version 0.2.4 and warns about any other.
- **Ghidra** (`GHIDRA_INSTALL_DIR` or `--ghidra-path`): used when zword is not found or fails, or when you pass `--engine ghidra`.

IAET installs neither, and the target binary is never run or changed.

`iaet explore --projects .iaet-projects` shows the results in the Native tab. It needs no capture database. The [desktop walkthrough](docs/user-guide.md#use-case-5-documenting-a-windows-application) goes through all steps.

### Agent-driven investigation

```bash
iaet project create --name my-target --url https://example.com --auth-required
iaet investigate --project my-target
# Then tell Claude Code: "Investigate the project my-target"
# The Lead Investigator drives the process autonomously
```

See **[docs/user-guide.md](docs/user-guide.md)** for comprehensive step-by-step instructions covering all workflows.

---

## Features

- **Browser extension** — captures HTTP (fetch/XHR), WebSocket (with binary frame decoding), WebRTC (SDP/ICE), and SSE from any Chrome tab without a proxy
- **Playwright-based capture** — CDP session recording with stream monitoring (WebSocket, SSE, WebRTC, HLS, DASH, gRPC-Web)
- **Android APK analysis** — jadx decompilation, endpoint extraction, auth pattern detection, manifest permissions, network security config (cert pinning), network data flow tracing (Cronet support)
- **Native binary analysis** — ELF/PE/Mach-O identification, ELF import/export tables, JNI bridge decoding (`Java_*` → `class.method`), URL and BLE UUID literals, library fingerprints (OpenSSL, protobuf, Flutter, ...), PE/Mach-O import and export tables through zword, functions and pseudocode through an optional zword or Ghidra engine, with a content-addressed cache
- **Application inventory**: `iaet native analyze --app <folder>` lists every file of a desktop application as native, .NET, Electron archive or other, analyzes the native ones, and gives the reason for each file it did not analyze
- **Evidence contract** — findings carry `observation | derivation | inference | unknown`, provider, artifact SHA-256, location, confidence and limitations; open questions are tracked in `knowledge/unknowns.json`
- **Environment check** — `iaet doctor [--json]` probes jadx, apktool, Java, Node, Playwright, zword and Ghidra and lists which capabilities each unlocks
- **BLE device analysis** — service/characteristic UUID discovery from decompiled source, L2CAP dynamic channel parsing for non-GATT devices, BLE data flow tracing (characteristic to UI mapping), HCI snoop log import for runtime correlation
- **Protocol analysis** — SipAnalyzer for SIP-over-WebSocket signaling, WebRTC session reconstruction from SDP/ICE, protojson field name inference (Deep Field Resolver with endpoint context and APK source)
- **Cross-endpoint correlation** — value tracing across endpoints and streams to resolve protojson field names and discover data dependencies
- **Agent investigation system** — autonomous multi-round investigation with 12 specialist Claude Code agents including APK Analyzer, Native Analyzer, API Expert, and Lead Investigator with autonomous coordinator mode
- **SQLite endpoint catalog** — persistent storage with automatic deduplication and observation counting
- **Schema inference** — JSON Schema (draft-07), C# records, and OpenAPI 3.1 fragments; detects protojson with ProtoFieldMapper for name recovery from decompiled APK source
- **HTTP replay** — field-level JSON diff, pluggable auth provider, rate limiting, Polly retry + circuit breaker, dry-run mode
- **Export** — Markdown report, HTML, OpenAPI 3.1 YAML, Postman v2.1.0, typed C# client, HAR 1.2, narrative, AI client-generation prompt, adaptive smart-client-prompt (web, BLE, hybrid or native), native-report
- **Dynamic dashboard** — `iaet explore --db catalog.db --projects .iaet-projects` serves a live SPA with project selection, Native and Report tabs, Swagger UI, and next-steps recommendations. Without a capture database it shows project data only
- **Static dashboard** — `iaet dashboard` generates a self-contained HTML overview
- **Research state management** — `iaet project complete` and `iaet project rerun` for marking investigation lifecycle; auto-detect project status from captures and knowledge
- **Canonical export filenames** — `--project` flag on export commands writes outputs to the project's `output/` directory with consistent names
- **Compressed capture archival** — `iaet import --project` stores captures as `.iaet.json.gz`
- **Secrets management** — per-project `.env.iaet` file; never committed to git
- **Semi-autonomous crawler**: follows the first link on each page, with configurable depth, blacklists, and TypeScript recipe execution
- **Cookie analysis** — lifecycle tracking, rotation detection, expiry warnings across snapshots
- **Diagrams** — Mermaid sequence, data flow, state machine, dependency graph, and confidence-annotated diagrams

---

## CLI Reference

```
iaet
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
├── import     --file <path.iaet.json>  [--project <name>]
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
│   └── smart-client-prompt --project <name>  [--language <lang>]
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
│   ├── analyze   --project <name>  [--binary <path>]...  [--app <folder>]  [--max-files <n>]
│   │             [--engine auto|zword|ghidra|none]
│   │             [--zword-path <path>]  [--zword-timeout <minutes>]  [--ghidra-path <dir>]
│   │             [--decompile]  [--max-functions <n>]  [--no-ghidra]  [--no-cache]
│   │             [--language <ghidra-lang-id>]  [--ghidra-timeout <minutes>]
│   ├── search    --project <name>  --query <text>  [--limit <n>]
│   └── function  --project <name>  --name <fn|0xaddr>  [--binary <file>]
│                 [--zword-path <path>]  [--zword-timeout <minutes>]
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

See **[docs/architecture.md](docs/architecture.md)** for the full dependency diagram and data flow.

---

## Legal & Ethical Guidelines

- **Rate limiting** — introduce deliberate delays between automated actions.
- **Credential handling**: `catalog.db`, `.iaet.json` files and `captures/` hold the raw traffic, passwords and tokens included. Only the Playwright capture leaves out a few headers (`Authorization`, `Cookie`, `Set-Cookie`, CSRF tokens). The browser extension and `iaet import` leave out nothing. Exports, prompts, dashboards and the Explorer hide credentials when they are written or shown. See [What is hidden](docs/user-guide.md#what-is-hidden-and-what-is-not).
- **Single-account research** — only use accounts you own or have explicit written permission to test.
- **No credential publishing** — never commit capture databases, session files, `.env.iaet`, or logs that contain authentication material.

Use IAET only on systems you own or have explicit permission to test. Unauthorized access to computer systems is illegal in most jurisdictions.

---

## Development

```bash
git clone https://github.com/mmackelprang/IAET.git
cd IAET

dotnet build Iaet.slnx
dotnet test  Iaet.slnx

# Pack NuGet packages
pwsh scripts/build.ps1 -Target pack
```

Artifacts are written to `artifacts/`.

---

## License

MIT — see [LICENSE](LICENSE).
