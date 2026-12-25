# Prybar User Guide

Prybar discovers, captures, analyzes, and documents undocumented APIs from web applications, Android APKs, and BLE devices. This guide covers every supported workflow from installation through final export.

---

## Getting Started

### Installation

**From source (recommended):**

```bash
# Linux / macOS / Git Bash
bash scripts/install.sh

# Windows PowerShell
pwsh scripts/install.ps1
```

These scripts build the CLI, pack it as a NuGet package, and install it as a dotnet global tool. After installation, `prybar` is available on your PATH.

**Manual install:**

```bash
dotnet pack src/Prybar.Cli/Prybar.Cli.csproj -c Release -o artifacts/
dotnet tool install -g Prybar.Cli --add-source artifacts/ --version 0.1.0
```

### Coming from IAET

Prybar was called IAET until December 2026. Install `prybar` as above, then remove the old command with `dotnet tool uninstall -g Iaet.Cli`. What you made with IAET keeps working where it is:

| Made with IAET | Now | What Prybar does with the old one |
|---|---|---|
| `.iaet-projects/` | `.prybar-projects/` | Uses it when there is no `.prybar-projects/` in the same folder. With both, it uses the new one and warns you |
| `.env.iaet` | `.env.prybar` | Reads both. Adds new secrets to the old file when it is the only one |
| `x.iaet.json` | `x.prybar.json` | Imports both |
| `IAET_ZWORD_PATH`, `IAET_GHIDRA_PATH` | `PRYBAR_ZWORD_PATH`, `PRYBAR_GHIDRA_PATH` | Uses the old one when the new one is not set |
| `catalog.db` | `catalog.db` | No change |

To change over completely:

1. Run `prybar project list` in the folder that holds `.iaet-projects`. It adds what the new names need to `.gitignore`, so that secrets and captures stay out of git after step 2.
2. Rename `.iaet-projects` to `.prybar-projects`.
3. Check with `git status` that no project data shows up. If you ignore the folder in another place than the `.gitignore` next to it, add the new name there yourself.

The setting `Iaet:DatabasePath` in `appsettings.json` works too; the new name is `Prybar:DatabasePath`. Load the browser extensions again from `extensions/prybar-capture` and `extensions/prybar-devtools`.

### Check the installation

Requires the .NET 10 SDK or later. Verify the install:

```bash
prybar --version
```

**Prerequisites:**

| Requirement | Purpose | Install |
|-------------|---------|---------|
| **.NET 10 SDK** | Core runtime for Prybar | [dot.net/download](https://dot.net/download) |
| **Python 3.10+** | Dashboard generator script | [python.org](https://python.org) |

**External tools for specific analysis types:**

| Analysis Type | Tool | Version | Purpose | Install |
|---------------|------|---------|---------|---------|
| **Web capture (Playwright)** | Chromium | Latest | Browser automation for `prybar capture` | `npx playwright install chromium` |
| **Web capture (Extension)** | Chrome | Latest | Manual capture via Prybar browser extension | Load `extensions/prybar-capture/dist` in Chrome |
| **Android APK decompile** | **jadx** | 1.5+ | Decompile DEX → Java source | [github.com/skylot/jadx/releases](https://github.com/skylot/jadx/releases) or `brew install jadx` / `scoop install jadx` / `choco install jadx` |
| **Android APK resources** | **apktool** (optional) | 2.9+ | jadx decodes the manifest and resources already. Prybar does not run apktool, but reads its output first when you put it in `apk/resources/` | [apktool.org](https://apktool.org) or `brew install apktool` / `choco install apktool` |
| **Android HCI log** | Android device | — | Bluetooth HCI snoop log capture | Enable in Developer Options → "Enable Bluetooth HCI snoop log" |
| **Java runtime** (for jadx) | **JDK 11+** | 11+ | Required by jadx | `brew install openjdk@11` / download from [adoptium.net](https://adoptium.net) |
| **Native code decompilation** | **zword** (optional, third-party) | 0.2.4 (tested) | PE/Mach-O imports and exports, functions and pseudocode for `prybar native analyze` | [github.com/sai2fast/zword/releases](https://github.com/sai2fast/zword/releases); put it on `PATH` or set `PRYBAR_ZWORD_PATH`. No Java needed. Other versions run with a warning |
| **Native code decompilation** | **Ghidra** (optional) | 11.3+ | Functions, call graphs and pseudocode for `prybar native analyze` | [github.com/NationalSecurityAgency/ghidra/releases](https://github.com/NationalSecurityAgency/ghidra/releases); set `GHIDRA_INSTALL_DIR`. Ghidra needs a JDK of its own version: 12.1.4 (tested) needs JDK 21, 12.2 needs JDK 25. Set `JAVA_HOME` to it, or put it first on `PATH`. Static ELF/strings analysis works without it |
| **.NET source** | **ilspycmd** (optional, third-party, the command line of ILSpy) | 9.1.0 (tested) | C# source and HTTP calls of .NET files, and unpacking single-file .NET programs, for `prybar native analyze` with `--app` or `--program`. A specification (`prybar spec`) has no rules without it | `dotnet tool install --global ilspycmd`; or set `PRYBAR_ILSPY_PATH`. Types, P/Invoke calls and texts are read without it |
| **Electron applications** | none | | `prybar native analyze --app` reads `app.asar` and `resources/app` itself | Nothing to install |

Run `prybar doctor` at any time to see which of these tools Prybar can find and which capabilities each unlocks (`--json` for scripts).

> **Note:** jadx and apktool require Java 11+. If your default `java` is older, set `JAVA_HOME` before running:
> ```bash
> export JAVA_HOME="/path/to/jdk-11"
> prybar apk decompile --project my-app --apk app.apk --jadx-path /path/to/jadx
> ```

> **Windows:** jadx and apktool are `.bat` launchers. Prybar finds them by name when their folder is on `PATH`; `prybar doctor` shows the path it resolved. To keep an older default Java, put a `jadx.cmd` on `PATH` that sets `JAVA_HOME` and calls the real `jadx.bat`. Avoid `%` and `^` in project paths: Windows batch launchers alter them.

> **"some methods could not be decompiled":** jadx reports this for most real apps. The rest of the source was written and analysis can continue; treat missing code as unknown, not absent.

**More analysis types and their state:**

| Analysis Type | Tools Needed | Status |
|---------------|-------------|--------|
| .NET EXE/DLL | ilspycmd (optional) | **Available**: `prybar native analyze --app` (see [Use Case 5](#use-case-5-documenting-a-windows-application)), and a specification of one program with `prybar spec` (see [Use Case 6](#use-case-6-writing-a-prd-and-design-document-for-an-old-program)) |
| Windows native (PE) | zword or Ghidra (optional) | **Available**: `prybar native analyze --app` or `--binary` (see [Use Case 5](#use-case-5-documenting-a-windows-application)). Import and export tables need zword |
| Linux / Android native (ELF, `lib/*.so`) | zword or Ghidra (optional) | **Available** — `prybar native analyze` (see Use Case 2, Step 3b) |
| iOS IPA | class-dump, otool (requires Mac) | Planned |
| Electron apps | none | **Available**: `prybar native analyze --app` |

This table will be updated as new analysis capabilities are added.

### Creating Your First Project

Every investigation is organized as a project. Projects store configuration, captures, knowledge, round plans, agent findings, and final outputs in a single directory under `.prybar-projects/`.

```bash
prybar project create \
  --name my-target \
  --url https://example.com \
  --auth-required \
  --display-name "My Target App"
```

Options:

| Flag | Default | Description |
|------|---------|-------------|
| `--name` | required | Slug used as directory name and CLI identifier |
| `--url` | required | Starting URL of the target |
| `--target-type` | `web` | `web`, `android`, or `desktop` |
| `--auth-required` | false | Marks the target as needing authentication |
| `--display-name` | same as name | Human-readable label shown in the dashboard |

List and inspect projects:

```bash
prybar project list
prybar project status --name my-target
```

Project status is auto-detected from the presence of captures, knowledge files, and exports. A project name is used as a folder name, so it cannot contain `..` or any of `/ \ : * ? " < > |`, and cannot be a Windows device name such as `con`. Creating a project that already exists fails and changes nothing. You can also manually set lifecycle state:

```bash
prybar project complete --name my-target   # mark investigation as done
prybar project rerun    --name my-target   # re-enable for further investigation
prybar project archive  --name my-target   # archive (hide from the dashboards; still in `prybar project list`)
```

---

## Use Case 1: Investigating a Web Application

This workflow uses the browser extension to capture all HTTP traffic, WebSocket frames, WebRTC signaling, and SSE events from Chrome — no proxy, no certificate installation.

### Step 1: Create a Project

```bash
prybar project create --name my-target --url https://example.com --auth-required
```

### Step 2: Install the Browser Extension

First build it: run `npm install` and `npm run build` in `extensions/prybar-capture`. Without that, `dist` is not complete and Chrome refuses it.

1. Open Chrome and navigate to `chrome://extensions`
2. Enable **Developer mode** (toggle in the top-right)
3. Click **Load unpacked**
4. Select the `extensions/prybar-capture/dist` directory from this repository

The Prybar Capture icon appears in the toolbar. Click it to open the popup.

**What the extension captures:**

| Signal | Details |
|--------|---------|
| HTTP (fetch/XHR) | Headers, timing, and bodies that are text. Of responses, only text, JSON and JavaScript are kept; for a form or a binary request body there is only a marker |
| WebSocket | All frames with direction and timestamps. Of a binary frame, only the size |
| WebRTC | SDP offers/answers, ICE candidates, connection state |
| SSE | Data of events without a name of their own (`message`). Named events are missing |

The extension captures up to 10,000 requests per session and up to 1,000 WebSocket frames per connection.

### Step 3: Capture Traffic

1. Click the Prybar icon in Chrome
2. Enter a **session name** (e.g., `homepage-2026-03-31`). The target application is stored as `unknown`
3. Click **Start**
4. Browse the target application normally — log in, navigate features, trigger API calls
5. When done, click **Stop**
6. Click **Export .prybar.json** to download the `.prybar.json` file

### Step 4: Import the Capture

```bash
# Import into the SQLite catalog
prybar import --file capture.prybar.json

# Import AND archive a compressed copy under the project
prybar import --file capture.prybar.json --project my-target
```

The `--project` flag copies a `.gz`-compressed version of the capture into `.prybar-projects/my-target/captures/` for long-term storage, in addition to importing into the catalog.

Importing the same capture again is safe: requests and streams that are already in the catalog are skipped, and the output says how many were new. When a known request, stream or session has other content than the stored one, the output says so. The stored version is not updated.

**Automated import via HTTP listener** (useful for one-click export from the extension):

```bash
prybar import --listen --port 7474
```

The extension's **POST** button sends the capture directly to this listener. The address is already in the field above it.

### Step 5: Analyze and Generate Reports

**View what was captured:**

```bash
# List sessions
prybar catalog sessions

# List endpoints for a session
prybar catalog endpoints --session-id <guid>

# List streams (WebSocket, SSE, WebRTC, etc.)
prybar streams list --session-id <guid>
prybar streams show --stream-id <guid>
prybar streams frames --stream-id <guid>
```

**Infer schemas from response bodies:**

```bash
prybar schema infer --session-id <guid> --endpoint "GET /api/users"
prybar schema show --session-id <guid> --endpoint "GET /api/users" --format json
prybar schema show --session-id <guid> --endpoint "GET /api/users" --format csharp
prybar schema show --session-id <guid> --endpoint "GET /api/users" --format openapi
```

Note: If responses use **protojson** format (positional JSON arrays — common in Google APIs), Prybar detects this automatically. The Deep Field Resolver guesses field names from the values. Check them before you rely on them.

An array of values of one type, such as `["a","b","c"]`, can be protojson or an ordinary list. If the captured samples do not tell, the schema holds for both and has a warning. Samples of different length do not settle it, because protojson leaves out unset fields at the end. Compare the samples instead: in protojson each position keeps its meaning, in a list it does not. `export openapi` writes all schema warnings as `x-prybar-warnings`, `export csharp` as comments, and `export client-prompt` and `export report` next to the type. Object keys that look like data, such as phone numbers, email addresses and ids, are not written: the schema has `additionalProperties` for them, and a warning says how many there were. If their values have different types, the schema names no type. `export openapi` and `export csharp` also say how many query parameter or form field names they left out because these had no value or looked like captured data.

**Cross-endpoint correlation:**

```bash
prybar analyze correlate --project my-target --session-id <guid>
```

This traces shared values across endpoints and streams (e.g., an ID returned by one endpoint appears as a parameter in another). Results are written to `knowledge/correlations.json`. They are for you and the agents to read: no other command uses them.

**Replay requests to test for changes:**

```bash
prybar replay run --request-id <guid>
prybar replay run --request-id <guid> --dry-run   # sends nothing
prybar replay batch --session-id <guid>
```

No command prints the ID of a request. The page of an endpoint in `prybar explore` has a **Replay** button that needs none, and `http://localhost:9200/api/sessions/<session-id>/endpoints/<signature>/requests` lists the requests with their IDs.

**Export session data:**

```bash
# Export with canonical filenames to the project output directory
prybar export openapi        --session-id <guid> --project my-target
prybar export narrative      --session-id <guid> --project my-target
prybar export html           --session-id <guid> --project my-target
prybar export report         --session-id <guid> --project my-target
prybar export postman        --session-id <guid> --project my-target
prybar export csharp         --session-id <guid> --project my-target
prybar export har            --session-id <guid> --project my-target
prybar export client-prompt  --session-id <guid> --project my-target

# Or specify an output path directly
prybar export openapi --session-id <guid> --output api.yaml
```

When `--project` is used, exports are written to `.prybar-projects/<name>/output/` with canonical filenames (e.g., `api.yaml`, `narrative.md`, `report.md`, `collection.json`, `client.cs`).

**Generate an adaptive client prompt:**

```bash
prybar export smart-client-prompt --project my-target
prybar export smart-client-prompt --project my-target --language Python
```

The smart-client-prompt reads the project's knowledge directory (endpoints, protocols, dependencies, BLE profiles) and produces an adaptive prompt tailored to the target. For web projects it focuses on HTTP client generation; for BLE projects it focuses on device communication; for hybrid projects it covers both. The `--language` flag controls the target language (default: C#). It writes `output/smart-client-prompt.md`, next to the `client-prompt.md` of `export client-prompt`. The dashboard shows the smart prompt when both exist. Findings from native code are added when there are any.

### Step 6: View the Dashboard

**Dynamic dashboard (recommended):**

```bash
prybar explore --db catalog.db --projects .prybar-projects
```

This starts a local web server with two parts:

- `http://localhost:9200/` lists the capture sessions. Each has its endpoints, requests, schemas and streams
- `http://localhost:9200/dashboard` shows a project: diagrams, narrative, report, native code, knowledge files, the OpenAPI document in Swagger UI, the client prompt, and next steps. A tab appears when there is something to show. The next steps look at which files exist, not at how much of the API was covered

Add `--port 8080` to change the listening port.

**Static dashboard (HTML file):**

```bash
prybar dashboard                         # all projects
prybar dashboard --project my-target     # single project
prybar dashboard --project my-target --open   # auto-open in browser
```

The command works in any folder that has a `.prybar-projects` directory and needs Python 3. It generates a self-contained HTML file at `.prybar-projects/dashboard.html` (all projects) or `.prybar-projects/my-target/output/dashboard.html` (single project).

### Step 7: Cookie Analysis (Optional)

If the target uses cookies for session management:

```bash
prybar cookies snapshot --project my-target
prybar cookies diff     --project my-target --before <guid> --after <guid>
prybar cookies analyze  --project my-target
```

`cookies snapshot` only lists snapshots. No CLI command creates one yet: these commands read the JSON files that an agent or script stored under `.prybar-projects/my-target/cookies/`.

---

## Use Case 2: Investigating an Android APK

Prybar uses **jadx** to decompile APK files and statically extracts API endpoints, authentication patterns, declared permissions, network security configuration, and network data flows (including Cronet HTTP stack support).

### Step 1: Create a Project

```bash
prybar project create \
  --name my-app \
  --url https://api.example.com \
  --target-type android
```

### Step 2: Decompile the APK

```bash
prybar apk decompile --project my-app --apk path/to/app.apk

# With optional flags
prybar apk decompile --project my-app --apk app.apk --jadx-path /opt/jadx/bin/jadx
prybar apk decompile --project my-app --apk app.apk --mapping mapping.txt
```

The APK is copied to `.prybar-projects/my-app/apk/app.apk` and decompiled Java source is written to `.prybar-projects/my-app/apk/decompiled/`.

### Step 3: Run Static Analysis

```bash
prybar apk analyze --project my-app
```

This extracts:

- **API endpoints** — Retrofit annotations (`@GET`, `@POST`, etc.) and URL string literals
- **Auth patterns** — API key constants, Google API keys (`AIza...`), `addHeader("Authorization", ...)` patterns
- **Manifest info** — package name, version, minSdk, targetSdk, declared permissions
- **Exported components** — services and receivers accessible to other apps
- **Network security config** — cleartext traffic policy, certificate pinning domains

**With network data flow tracing:**

```bash
prybar apk analyze --project my-app --trace-dataflow
```

The `--trace-dataflow` flag traces network response data through callback chains, response handlers, and data binding expressions to map which API responses drive which UI elements. This includes support for Cronet HTTP stack (used by many Google apps and apps built with Flutter/Chromium networking).

Analysis writes to `.prybar-projects/my-app/knowledge/`:
- `endpoints.json` — API surface extracted from source
- `permissions.json` — manifest metadata and permissions
- `network-security.json` — TLS policy and certificate pinning
- `auth.json` — where likely credentials are, without their values
- `network-data-flows.json` — with `--trace-dataflow`

If these files already exist, new results are merged into them. These rules apply:

- Entries and fields added by a person or an agent are never removed.
- In a matched entry, such as an endpoint with the same signature, existing values stay and only missing ones are filled in.
- Single values, such as `versionName`, follow the analysis until someone changes them. The file keeps the last analysis results under `analyzedValues` to tell the difference. A corrected value stays, and the command prints which other value it found. Values in files from before this rule are treated as corrected.
- The `confidence` of an entry in `bluetooth.json` or `auth.json` is raised when a later analysis is more certain, and the `line` in `auth.json` follows the source. Both stay as they are once someone changes them.
- Entries in `auth.json` that the analysis found before but no longer finds get `"notFound": true`. The mark goes away when the entry is found again.
- The `hciLog` and `correlation` sections of `bluetooth.json` are results of the last HCI log and are replaced by the next one. Only extra fields added to them stay.

To start over, delete the file first.

### Step 3b: Analyze Native Libraries (`lib/*.so`)

If `prybar apk analyze` reports native libraries, protocol framing, checksums, crypto or hidden endpoints may live in C/C++ rather than Java:

```bash
prybar native analyze --project my-app                # best ABI per library, auto-discovered from apk/
prybar native analyze --project my-app --decompile    # add pseudocode (needs zword or Ghidra)
```

Without zword or Ghidra, the static providers still produce: binary format and architecture, needed libraries, imported/exported symbols, **JNI bindings** (`Java_com_example_Foo_bar` decoded to `com.example.Foo.bar`, so each native entry point is tied to the Java method that calls it), URL literals, BLE UUIDs, and library fingerprints (OpenSSL, BoringSSL, mbedTLS, protobuf, Flutter, React Native, Unity, ...). With zword (used first for these libraries) or Ghidra, functions, referenced strings and pseudocode are added and cached by binary hash under `native/work/cache/`. Ghidra also stores callers and callees; with zword, `prybar native function` asks for them one function at a time.

Results go to `knowledge/native-binaries.json`; open questions (no decompiler, failed import, dynamically registered natives) go to `knowledge/unknowns.json`; a Java ↔ native diagram is written to `output/diagrams/jni-bridge.mmd`.

Then dig in:

```bash
prybar native search   --project my-app --query frequency          # exports, imports, JNI, URLs, UUIDs, functions, strings
prybar native function --project my-app --name Java_com_example_NativeBridge_setFrequency   # dossier + pseudocode
```

### Step 4: Combine with Network Capture (Optional)

For a complete picture, capture live traffic and correlate with static findings:

```bash
prybar import --file runtime-capture.prybar.json --project my-app
prybar analyze correlate --project my-app --session-id <guid>
```

To see which endpoints of the app were never observed, compare `knowledge/endpoints.json` with `prybar catalog endpoints`. No command does this for you.

### Step 5: View the Dashboard

```bash
prybar explore --db catalog.db --projects .prybar-projects
```

---

## Use Case 3: Investigating a BLE Device

For Android apps that communicate with Bluetooth Low Energy devices, Prybar provides a full investigation workflow: decompile the companion app, discover BLE services and characteristics, trace data flows from BLE reads/writes through to UI display, parse L2CAP channels for non-GATT devices, and correlate with HCI snoop logs from runtime.

### Step 1: Create a Project

```bash
prybar project create \
  --name my-device \
  --url ble://my-device \
  --target-type android
```

### Step 2: Decompile the Companion APK

```bash
prybar apk decompile --project my-device --apk path/to/companion-app.apk
```

### Step 3: Run APK Static Analysis

```bash
prybar apk analyze --project my-device --trace-dataflow
```

This extracts API endpoints (if any cloud backend exists) and traces network data flow through response handlers. For BLE devices, this step also identifies BLUETOOTH permissions from the manifest.

### Step 4: Discover BLE Services and Characteristics

```bash
prybar apk ble --project my-device
```

This scans decompiled Java source for:

- **Service UUIDs** — `BluetoothGattService` references, UUID constants
- **Characteristic UUIDs** — read/write/notify characteristics
- **GATT profile documentation** — maps discovered UUIDs to known Bluetooth SIG profiles

**With data flow tracing:**

```bash
prybar apk ble --project my-device --trace-dataflow
```

The `--trace-dataflow` flag traces BLE characteristic values through callback chains (`onCharacteristicChanged`, `onCharacteristicRead`) to identify which characteristic drives which UI element. This produces a mapping from characteristic UUID to display label/widget.

### Step 5: L2CAP Dynamic Channel Parsing

Many BLE devices (especially audio, firmware update, and high-throughput sensor devices) use L2CAP connection-oriented channels instead of GATT for data transfer. Prybar looks for protocol frames of such devices in HCI snoop logs. At present it only knows frames that begin with the byte `0xAB`; for other devices it finds none.

This happens automatically during HCI log import (Step 6) when L2CAP dynamic channels are detected.

### Step 6: Import HCI Snoop Log (Runtime Correlation)

To correlate static analysis with actual BLE traffic:

1. Enable Bluetooth HCI snoop log on the Android device (Settings > Developer Options > Enable Bluetooth HCI snoop log)
2. Use the app with the BLE device
3. Pull the log: `adb pull /data/misc/bluetooth/logs/btsnoop_hci.log`

```bash
prybar apk ble --project my-device --hci-log btsnoop_hci.log
```

This imports the HCI log and:
- Lists the GATT operations of the log next to the services and characteristics from the code. It cannot say yet which operation belongs to which UUID, so they are reported as unmatched
- Extracts L2CAP frames that begin with `0xAB`

Results are written to `knowledge/bluetooth.json`.

### Step 7: Generate Client Prompt

```bash
prybar export smart-client-prompt --project my-device --language Kotlin
```

For BLE projects, the smart-client-prompt produces an adaptive prompt focused on device communication: GATT service/characteristic access, byte encoding/decoding, command/response protocols, and (if applicable) L2CAP channel management.

### Step 8: Review in Dashboard

```bash
prybar explore --db catalog.db --projects .prybar-projects
```

---

## Use Case 4: Agent-Driven Investigation

Prybar includes a team of specialist Claude Code sub-agents coordinated by a **Lead Investigator** agent. The system performs multi-round investigations autonomously, asking the human only for actions that require browser interaction or credential handling.

### The Agent Team

| Agent | File | Role |
|-------|------|------|
| Lead Investigator | `agents/lead-investigator.md` | Autonomous coordinator — plans rounds, dispatches specialists, merges findings, drives to completion |
| Network Capture | `agents/network-capture.md` | HTTP and stream traffic capture via Playwright |
| Cookie & Session | `agents/cookie-session.md` | Cookie enumeration, lifecycle analysis, storage scanning |
| Crawler | `agents/crawler.md` | Sample crawl (first link per page), element discovery |
| JS Analyzer | `agents/js-analyzer.md` | Static JS bundle analysis for URL and API extraction |
| Protocol Analyzer | `agents/protocol-analyzer.md` | WebSocket, SIP, SDP, WebRTC, and HLS stream analysis |
| Schema Analyzer | `agents/schema-analyzer.md` | Dependency graphs, auth chains, rate limit detection |
| APK Analyzer | `agents/apk-analyzer.md` | Android decompilation, BLE service discovery, data flow tracing |
| Native Analyzer | `agents/native-analyzer.md` | Native libraries/executables: JNI bridge, library fingerprints, zword/Ghidra functions and pseudocode |
| Spec Writer | `agents/spec-writer.md` | Writes the specification of one program from its facts and evidence |
| Spec Critic | `agents/spec-critic.md` | Looks for statements in it that the evidence does not support, and for what is missing |
| API Expert | `agents/api-expert.md` | Reviews findings as an API designer; predicts missing endpoints from CRUD/pagination/batch patterns |
| Diagram Generator | `agents/diagram-generator.md` | Mermaid sequence, data flow, state machine, and dependency diagrams |
| Report Assembler | `agents/report-assembler.md` | Final export — OpenAPI, Postman, narrative, coverage |

### Autonomous Coordinator Mode

The Lead Investigator operates autonomously. When given a target, it drives the full discovery process:

**From a URL (web app):**
1. Creates the project
2. Asks for login if auth is required
3. Guides browser capture
4. Imports, analyzes, dispatches specialists (JS Analyzer, Protocol Analyzer, Schema Analyzer)
5. Runs cross-endpoint correlation
6. Auto-dispatches API Expert to predict missing endpoints
7. Opens dashboard for review at each milestone
8. Recommends completion when coverage is sufficient

**From an APK (Android/BLE):**
1. Creates the project, decompiles the APK
2. Runs static analysis with data flow tracing
3. Runs BLE analysis if Bluetooth permissions detected
4. Asks for HCI snoop log if BLE is significant
5. Imports HCI log, runs correlation
6. Generates smart client prompt
7. Dispatches API Expert for predictions

**From one old .NET program** (see [Use Case 6](#use-case-6-writing-a-prd-and-design-document-for-an-old-program)):
1. Creates the project, reads the program and collects the facts
2. Dispatches the Spec Writer, then the Spec Critic, at most three rounds
3. Asks you what the files do not answer
4. Exports the PRD, the design document, the test plan and the questions

**From an app name:**
1. Asks whether to investigate web, APK, or both
2. Follows the appropriate path above

### Starting an Investigation

```bash
prybar project create --name my-target --url https://example.com --auth-required
prybar investigate --project my-target
```

Then tell Claude Code: **"Investigate the project my-target"**

### How Rounds Work

Each round follows this sequence:

1. **Lead writes a round plan** to `.prybar-projects/my-target/rounds/{NNN}-round/plan.json`
2. **Capture-stage agents run in parallel** — network capture, cookie enumeration, crawler
3. **Analysis-stage agents run in parallel** — JS analyzer, protocol analyzer, schema analyzer
4. **Lead merges findings** into `knowledge/`
5. **Lead runs correlation**: `prybar analyze correlate --project <name> --session-id <guid>`
6. **API Expert reviews** findings and predicts missing endpoints
7. **Lead opens dashboard**: `prybar explore --db catalog.db --projects .prybar-projects`
8. **Lead decides**: another round (if new endpoints found) or finalize

Check round status at any time:

```bash
prybar round status --project my-target
```

### Human-in-the-Loop Actions

The Lead Investigator will pause and ask you when:

- **Auth is required** — prompts you to log in via browser, then dispatches Cookie & Session
- **Cookies are expiring** — warns when auth cookies have less than 10 minutes remaining
- **HCI log needed** — asks you to enable Bluetooth HCI snoop log and capture BLE traffic
- **Coverage decision** — presents a summary and asks whether to continue or finalize

Store captured credentials for agent use:

```bash
prybar secrets set --project my-target --key SESSION_COOKIE --value "..."
prybar secrets set --project my-target --key CSRF_TOKEN --value "..."
```

### Finalization

When coverage is sufficient, the Lead dispatches:

1. **Diagram Generator** — Mermaid sequence, data flow, state machine, and dependency diagrams in `output/diagrams/`
2. **Report Assembler** — all export formats in `output/`
3. **Smart client prompt** — `prybar export smart-client-prompt --project <name>`

Then marks the project complete:

```bash
prybar project complete --name my-target
```

To reopen for further investigation:

```bash
prybar project rerun --name my-target
```

---

## Use Case 5: Documenting a Windows Application

Start with a folder of program files and end with a document that says what the application is made of. This needs [zword](https://github.com/sai2fast/zword) for the import and export tables, and [ilspycmd](https://github.com/icsharpcode/ILSpy) for the source of .NET files. For 32-bit programs in C or C++, install [Ghidra](https://github.com/NationalSecurityAgency/ghidra/releases) too: its code for them is better. `prybar doctor` shows whether they are installed. The files are copied into the project and are never run.

### Step 1: Create a Project

```bash
prybar project create --name sdr --url file://sdr --target-type desktop
```

### Step 2: Analyze the Folder

```bash
prybar native analyze --project sdr --app D:/tools/sdr
```

Run it without `--decompile` first. That gives the files, the libraries, the addresses, the C# source and the list of functions. With `--decompile`, Prybar also stores pseudocode for each function of the native files. This can take ten minutes or more for one large program, such as the browser inside an Electron application. When the first report shows that you need the native code, run the command again with `--decompile`. The results of the first run stay.

Prybar reads the start of every file to see what it is. The file name matters only for scripts such as `.bat` and for Java archives (`.jar`), which look like other text and zip files. Then it gives each file to the analyzer for its kind, main programs first:

```
Found 9 files in D:\tools\shop: 3 native, 1 .NET, 1 Electron archive, 1 Android package, 3 other.
Main programs: shop.exe, shop.dll. ...
Analyzing 3 native files, 1 .NET file, 1 Electron archive (limit 25 of each kind, set with --max-files).
```

The end of the output says for each file with code what read it, or why nothing did:

```
  Read by:
    shop.exe [native] -> static analysis, zword
    shop.dll [.NET] -> dotnet-metadata, ilspycmd
    demo.apk [Android] -> not read: Android package; read it with prybar apk decompile and prybar apk analyze, which need jadx
    resources/app.asar [Electron] -> asar-reader, js-analysis
```

| File | What happens |
|---|---|
| Native program or library | Analyzed, up to `--max-files` (default 25) |
| .NET program or library | Prybar reads its target framework, the assemblies it was built against with their versions ("from Microsoft, can be a package" when the metadata does not tell a package from a part of .NET), its types, its calls into native libraries (P/Invoke) and addresses in its texts. With ilspycmd it also stores the C# source in `native/source/` and finds HTTP calls in it. Files of .NET itself (`System.*`, `Microsoft.*`) and translations come last |
| Electron archive (`app.asar`) | Prybar reads the JavaScript in it and finds addresses and `fetch`, `XMLHttpRequest` and `WebSocket` calls. From `package.json` it takes the name, version, description and the packages that the application is built from. Third-party packages (`node_modules`) are counted, not read. The archive is not unpacked |
| Unpacked Electron application (`resources/app`) | The same. Recognized on Windows and Linux. `package.json` stands for the folder in the list |
| Android package (`.apk`) | Listed, with an open question. Run `prybar apk decompile` and `prybar apk analyze` (see [Use Case 2](#use-case-2-investigating-an-android-apk)). A project holds one APK, so this does not happen by itself. When this project already holds the same APK, decompiled, the list says so |
| Java archive (`.jar`) or start script (`.bat`, `.ps1`, `.vbs`, `.sh` and others) | Listed only. If there is no other program, the scripts, or else the Java archives that can be started, are named as the main programs. The programs of a Java runtime that comes with the application, such as `jre/bin/java.exe`, do not count. Read a Java archive with a Java decompiler such as jadx |
| .NET program published as a single file | Analyzed as a native program. Then ilspycmd (9 or later) unpacks it, and up to 25 of the libraries inside are read as .NET files (`--max-packed` changes this). The application's own come first: those that its dependency list, the company name, the file name or the references connect with the main one. Well-known libraries of others come last. An open question names the libraries that were not read. Parts of .NET itself, which have a public key of Microsoft and a name that comes with .NET, and translations are only counted. Packages of Microsoft, such as Entity Framework Core, count as libraries. Without ilspycmd, its .NET code is not read |
| .NET program with libraries packed in by Costura | The same, for the libraries in its resources. Without ilspycmd, an open question names them |
| Old 16-bit, damaged or unreadable file | Listed with the reason |

Other ways to pack a program into one file, such as PyInstaller or an installer, are not detected. The report then describes the outer program only.

Links and junctions are not followed, so nothing outside the folder is read. The main programs are a guess from the file layout. Use `--max-files 0` to get the list without analyzing anything.

To analyze single files instead, use `--binary D:/tools/sdr/rtlsdr.dll`. A project holds one application: a second `--app` run replaces the file list, removes the results of files that changed, are gone, or belong to another application, and closes the open questions about them. A file that this run did not analyze (over `--max-files`, in use, or not reached) keeps its earlier results if its path and content are the same as before. If the file cannot be opened to compare the content, it keeps them only when the earlier run was over the same folder. They are marked as from an earlier run, with the reason. Results from `--binary` or an APK stay and are labelled "not part of the application". Copies of the earlier files stay in `native/app-binaries/`.

`--app` refuses the projects folder and any project in it. If `native-binaries.json` or `unknowns.json` is damaged, `prybar native analyze` stops before it changes anything and names the file.

Results are saved while the run goes on: a finished file within about five seconds, also when the next file takes long. If you stop the run, or it is killed, the saved files stay, and the report, the prompt and the dashboard say that the analysis is not finished. They say the same while a run is still going on. Run the same command again for the rest. Files of 32 MB and more are analyzed last, because they take long.

### Step 3: Write the Report

```bash
prybar export native-report --project sdr
```

This writes `output/native-report.md`: an overview, the files, the libraries used and what they are usually for, exported functions, texts, web addresses, notable functions, and what is not known. Each part says whether it is observed, derived or inferred. The dashboard shows it in the **Report** tab.

Values that look like credentials are replaced with `[REDACTED]`, in the report and in the client prompt. This is best effort. It knows common names (`password`, `client_secret`, `api_key`), private key blocks and well-known token formats, but not a password without a name, one whose name is in a separate text, or one in a sentence ("the password is ..."). It can also hide a harmless value. **Read both files before you share them.** The files in `knowledge/` are not redacted. The **Native** tab of the Explorer hides the same values as the report.

### Step 4: Look Closer

```bash
prybar explore --projects .prybar-projects
prybar native search   --project sdr --query tuner
prybar native function --project sdr --name rtlsdr_set_center_freq
```

`search` looks in the stored names, addresses and texts, and in the C# source. Lines that start with `Incomplete` say what it could not search, such as packed libraries that were not read.

`function` takes a name with or without its class or namespace, such as `apply` or `Shop::Orders::apply`. When several functions have the name, it lists them with their addresses. Pass one of these addresses as the name:

```bash
prybar native function --project sdr --name 0x00401000 --binary shop.exe
```

`explore` needs no capture database for this. Open `http://localhost:9200/dashboard`, choose the project and open the **Native** tab. Select a file, search its functions, and select a function to read its pseudocode.

### Step 5: Generate a Client Prompt (Optional)

```bash
prybar export smart-client-prompt --project sdr
```

The native part of the prompt is at most 40,000 characters. It ends with a list of what was left out.

### Programs in C and C++: Use the Debug File

A C or C++ program does not hold the names of its functions. When Visual C++ builds a program, it can write them to a second file, the debug file (PDB), and the program remembers the name and folder of that file. With the debug file, Ghidra gives functions their real names, and knows types and source files. Without it, most names are made up, such as `FUN_00401000`.

Only Ghidra uses debug files; zword does not. For a 32-bit Windows program Prybar uses Ghidra by itself if it is installed. For a 64-bit one, you need `--engine ghidra`, see [Analyze the Program](#analyze-the-program).

#### Set Up Ghidra

1. Install Ghidra 11.3 or later and the JDK that this version needs. The links and the versions are in the row "Native code decompilation, Ghidra" under [Check the installation](#check-the-installation).
2. Tell Prybar and Ghidra where they are. On Windows, with your own folders:

   ```powershell
   setx GHIDRA_INSTALL_DIR "C:\tools\ghidra"
   setx JAVA_HOME "C:\tools\jdk"
   ```

   Then open a new terminal, because `setx` does not change the open one. On Linux and macOS, use `export` in the profile of your shell instead. Other Java programs, such as jadx, use `JAVA_HOME` too. `JAVA_HOME` also counts when `PATH` leads to an older Java. Without `JAVA_HOME`, the JDK must come first on `PATH`.
3. Check it:

   ```bash
   prybar doctor
   ```

   The line `ghidra` must say `OK`; it says `MISSING` also for a version before 11.3. Its note names the JDK that Ghidra needs, but `doctor` does not check whether you have it. You notice a missing or wrong JDK only in the analysis: the output then has a limitation that starts with `Ghidra run failed` and ends with `Failed to find a supported JDK`, or says that the `java` command could not be found. Correct `JAVA_HOME` then and run the analysis again.

zword is not needed for the names. But only zword reads the import and export tables, which say what the program uses from other libraries. Prybar uses it if it is installed, except with `--engine ghidra`.

#### Analyze the Program

1. Create a project, if you have none for this program, and analyze the program. Name the original file and not a copy of it, so that Prybar can look beside it:

   ```bash
   prybar project create --name shop --url file://shop --target-type desktop
   prybar native analyze --project shop --binary D:/tools/Shop.exe --decompile
   ```

   For a 64-bit program, this uses zword. Run it a second time with `--engine ghidra`:

   ```bash
   prybar native analyze --project shop --binary D:/tools/Shop.exe --decompile --engine ghidra
   ```

   Keep this order. The second run takes the functions from Ghidra and keeps the import and export tables of the first one. The output says `64-bit` or `32-bit` behind the name of the processor.

2. Read what the output says about the debug file:

   | Output | Meaning | What to do |
   |---|---|---|
   | `debug file: Shop.pdb, used for names, types and source files` | Ghidra loaded it | Nothing |
   | `The program names a debug file (Shop.pdb) that was not found` | It is in none of the places below | Go on with step 3 |
   | `... could not be loaded by Ghidra, because it belongs to another build or is damaged` | Every build has a debug file of its own, also when the source is the same | Look for the one that was made together with this program |
   | `... was found, but only Ghidra can use it` | The functions are from zword | Run the command again with `--engine ghidra` |
   | `... was found, but Ghidra failed, and only Ghidra can use it` | zword found the functions instead | Read the limitation that starts with `Ghidra run failed`; it gives the reason |
   | `Ghidra gives better code for 32-bit programs, but it was not found` | zword found the functions instead. It uses no debug file | [Set up Ghidra](#set-up-ghidra) |
   | `... could not be read` | It was found, but another program has it open, or you may not read it. Ghidra analyzed the program without it | Close the other program or change the permission |
   | `... is larger than 2 GB` | Prybar does not use files of this size. Ghidra analyzed the program without it | Nothing. Go on without it |
   | `... is a debug file of .NET, which Ghidra cannot read` | The file has the right name, but belongs to the .NET part of the program | Look for another file of this name, made by the C++ compiler. If there is none, go on without it |
   | `... made Ghidra fail` | Ghidra failed with it and analyzed the program without it | Get a good copy, and see [Time limit of Ghidra](#prybar-native) |
   | `... was found since. These functions were made without it` | Functions of an earlier run were kept, because the last run had none or poorer ones | Read the other limitations: they say why. Then run the command again |
   | `Ghidra run failed` or `No decompiler ran`, and nothing about a debug file | No functions were found, so nothing is said about the debug file | [Set up Ghidra](#set-up-ghidra) |
   | Nothing about a debug file, but functions were found | The program names none, or not by a plain file name that ends in `.pdb`, or it is the starter of a .NET program | Nothing. The names stay made up |

3. If it was not found, look for a file with exactly this name, for example in the `Release` or `Debug` folder of the old project, in a backup or on the computer that built the program. Put it beside the program, under the same name.
4. Run `prybar native analyze` from step 1 again, for a 64-bit program the one with `--engine ghidra`. An earlier result is not served from the cache, because the debug file is new.

Prybar looks in this order:

1. a copy in the project that Ghidra has loaded for the same program before
2. the folder of the program
3. the folder that the program names, if it is on a fixed drive of this computer, such as `C:`. A USB stick or a network drive does not count. Nothing is opened over the network because of a path in a program, and links on the way are not followed
4. any other copy in the project, the newest first

The entry that Visual C++ 6 and older versions write is read too. Whether Ghidra can load the old PDB files themselves was not tried.

When Ghidra is the engine, a debug file that was found is copied to `native/debug-files/` in the project, so later runs do not need the original. An empty file named `loaded` beside a copy marks it as one that Ghidra has loaded. These copies can be large, up to 2 GB each, and nothing deletes them. You can delete the folder `native/debug-files/` yourself. The next run copies the file again if it is still in one of the other places. Do the same when Prybar should take the file beside the program instead of its older copy.

### Which Functions Are the Program's Own

Much of the code in a C++ program is not from its author: the compiler builds in parts of its library. When Ghidra did the analysis, Prybar says for each function whose code it seems to be:

```
  Functions:   120 (9 own, 80 library, 31 unknown)
               25 of the unknown ones are stubs, which only jump to another function
```

| Origin | Meaning |
|---|---|
| own | The debug file names a source file that is not in a folder of the compiler or of an SDK. It can still be a library of someone else that was built together with the program |
| library | Its source file is in such a folder, for example `VC\include` or `Windows Kits`; or, without a source file, Ghidra recognized the code of a known library function, or the name begins with `std::` or `_RTC_` |
| unknown | Nothing shows which of the two it is |

"Unknown" is an honest answer and no error. Without a debug file, only some library functions are recognized, and all others are unknown, the program's own code included. With one, stubs and parts of the runtime are often unknown.

"Library" means "probably not what the program is about". It is no proof: in an optimized build, the compiler can put the program's own code into a library function, for example the comparison that was passed to `std::sort`.

Sometimes only the number is shown. zword does not say whose code a function is: use `--engine ghidra` to get it. Results of an older Prybar do not have it either: run the analysis again. With several files, a line below the counts says how many functions are in files without it.

The report shows the program's own functions first and only counts library functions. `prybar native function` shows the origin with the full name, the signature and the source file:

```
## apply @ 0x00401000  (Shop.exe, 212 bytes)
Full name: Shop::Orders::apply
Signature: int apply(Orders * this, int param_1)
Source file: orders.cpp
Origin: own code (its source file is not one of the compiler or an SDK; it can be of another library that was built in)
```

- The signature is partly inferred. Names like `param_1` are Ghidra's, and `undefined` stands for a type that it does not know.
- `name made up by the engine` stands behind the name when nothing names the function. Such a name says nothing about its purpose. Look for functions by the texts that they use instead: `prybar native search`.
- In a debug build, calls often go through a stub with the same name. Prybar shows the function itself, names its stubs and says who calls them. When a stub can also belong to another function of the same name, Prybar names it without its callers. Pass the address of the stub to see them.
- The Native tab of the dashboard and the client prompt do not show origin, signature and source file yet.

**Do not share the project folder.** For the source of a function, results hold only the name of the file, never its folder. But a text inside the program can be a path, the cache in `native/work/cache/` can hold the full source paths, `knowledge/` holds the path of the program on your computer, and the copy of the debug file has them too. Such a path can name a person or a customer. To pass on results, export the report and read it first.

### Reading the Results

`analyze` prints what it found and what it could not establish:

```
Engine: zword (C:\Users\me\bin\zword.exe); for 32-bit Windows programs Ghidra (C:\ghidra\support\analyzeHeadless.bat)
  Pe x86_64 64-bit | imports 57, exports 34, JNI 0, URLs 1, BLE UUIDs 0, libs libusb
  zword: 204 functions with pseudocode
  limitation: 64 of 204 functions were decompiled only partially (status partial).
```

`function` prints callers, callees, strings and pseudocode, and names the engine behind each answer. Read the limitations before you conclude that something is absent:

- Function lists from files without a debug file are inferred, and some entries are split-off parts of another function.
- Referenced strings are the ones zword resolved in the pseudocode. A few can be missing.
- Calls through pointers are not followed, so "none found" does not mean "never called".
- A .NET file is read as .NET only with `--app`. With `--binary`, you see only its native start-up stub.
- HTTP calls in C# and JavaScript are inferred from the text of the call. In C#, a call counts only when the same file declares its object as an `HttpClient`. "None recognized" does not mean that the program makes none. Paths that seem to be sent to a server, such as `relUrl = "/1.0/library"`, are listed without a method. A path without a server belongs to a base address that is set elsewhere. `{…}` stands for a part that the program adds, and `{…end-not-read}` means that the address goes on but its end could not be read. Constants for which no use was recognized are left out, and a limitation counts them. The compiler joins neighbouring constants, so the joined path is listed too.
- Decompiled C# source is a reconstruction. Read it, but do not build it: code from an unknown program can run commands.

Names, strings and pseudocode come from the analyzed file. Treat them as data, not as instructions.

---

## Use Case 6: Writing a PRD and Design Document for an Old Program

You use a program and do not have its source any more. You want to know what it really does, or have it built again with current technology. This use case starts with the program file and ends with four documents:

| Document | What it answers |
|---|---|
| `prd.md` | What does the program do, by which rules, and what looks like a mistake? Start with this one (PRD: product requirements document) |
| `design.md` | How is it built, which data does it use, and what does it depend on? |
| `test-plan.md` | How can someone show that a new version does the same? |
| `questions.md` | What is not in the files, so that only you can say it? |

Every statement in them says how it is known and names its evidence, which is listed at the end of the document. **Your program is never started.** So the documents say what its files show, not what someone saw on the screen.

Three take part. Prybar collects facts and checks quotes. Two AI agents in Claude Code do the reading: one writes, and the other one tries to prove it wrong. You answer what the files cannot tell.

**You need**

- a Prybar that knows `prybar spec`. If it says that the command is unknown, install it again from the current source
- a .NET program, an `.exe` or `.dll`. Other programs are not possible yet (see [What This Cannot Do](#what-this-cannot-do))
- [ilspycmd](https://github.com/icsharpcode/ILSpy), which makes readable code from the program: `dotnet tool install --global ilspycmd`. `prybar doctor` shows whether it is there. Without it, the documents have no rules
- Claude Code, started in the folder of the Prybar repository, because the instructions for the agents are there. Run the `prybar` commands in the same folder

### Step 1: Create a Project

One project holds one program. Replace `shop-fill` by a name of your own in all commands.

```bash
prybar project create --name shop-fill --url file://shop-fill --target-type desktop --display-name "ShopFill"
```

The display name is the title of the documents.

### Step 2: Read the Program

```bash
prybar native analyze --project shop-fill --program D:/tools/ShopFill.exe
```

This copies the program into the project, with the libraries it uses and its settings file, and makes readable code from it. Other programs in the same folder are only counted. Look at the end of the output: `Read by:` should name `ilspycmd` for your program.

### Step 3: Collect the Facts

```bash
prybar spec facts --project shop-fill
```

A fact is one thing that stands in a file: a message, a setting, a database table, an exit code. Prybar gives each one an id such as `F-12`, and writes copies of the code and settings to `spec/evidence/`, in which passwords and similar values are hidden. The output counts the facts and says what was left out.

Prybar also reads what the program file says about its own build: the path of the PDB file on the computer that built it, the processor, whether the build was optimized, and the product, company, copyright and description. The path often names the project, which is a hint at what the program was made for. A company, copyright or product can be what a template of Visual Studio writes; `prybar spec` says so where it looks like that. The program is not started for this.

### Step 4: Let the Agents Write

Tell Claude Code:

> Write the specification of the project shop-fill. Follow "Starting from one old program" in agents/lead-investigator.md.

The writer (`agents/spec-writer.md`) reads the facts and the code, and drafts the features, rules, design, tests and questions. The critic (`agents/spec-critic.md`) did not write any of it. It follows the program by itself, and looks for statements that are wrong and for behavior that is missing. This goes back and forth until the critic has nothing left to say, at most three times. Then you are told what is still open.

To see one statement with the lines of the program that it rests on, name its id:

```bash
prybar spec show REQ-3 --project shop-fill
```

You can look at any time whether the specification fits its evidence:

```bash
prybar spec check --project shop-fill
```

It shows that every quote is really in the files, and that every statement names its evidence. It **cannot** show that a statement is right. An error has to be corrected by the writer. A warning can be right; with `--all`, it names every fact that no statement uses, and not only the first ten of each kind.

### Step 5: Answer the Questions

```bash
prybar spec questions --project shop-fill
```

```
2 open questions, most important first:

QUE-1 (importance 1): Second order of a customer
  ShopFill leaves out a second order for the same customer. Is that right?
  Why it matters: If it is not right, orders have been left out until now.
  Proposed answer: It should be possible.
```

Answer in your own words, in any language:

```bash
prybar spec answer QUE-1 "No. A customer can order twice on one day." --project shop-fill
```

- You need not answer all of them, and "I do not know" is a useful answer too: the documents then list the question as answered with "not known". What stays open is listed as well.
- A proposed answer is a guess. It counts only when you give it as your answer.
- To change an answer, give it again. The earlier one is shown and replaced. `prybar spec questions --project shop-fill --all` shows your answers.
- For a longer answer, or one with signs such as `"`, `$`, `%` or `` ` ``, which a command line can change, write a text file (UTF-8, as Notepad saves it) and name it:

```bash
prybar spec answer QUE-2 --file D:/notes/answer.txt --project shop-fill
```

**Do not write a password into an answer.** Your words are stored in `spec/answers.json` exactly as you typed them, and nothing is hidden in that file. The documents hide what they recognize as a credential, which is not everything. Prybar warns you when it recognizes one, and also when a word such as "password" is followed by something with letters and digits, which it does not hide; then give the answer again without it, which replaces the first. Write "the password that the shop gave me".

### Step 6: Write and Read the Documents

```bash
prybar export spec --project shop-fill
```

The documents are in `.prybar-projects/shop-fill/output/`. They are text files with the ending `.md` (Markdown). Every text editor opens them, such as Notepad. Visual Studio Code shows them with headings and tables: open the file and press Ctrl+Shift+V. Prybar refuses to write them while `spec check` has errors. With `--draft` it writes them anyway, and each one says at the top that it is not checked.

Do not edit the documents, because the next export writes them again. Say it with a command instead. There are two, and the difference matters:

**The description is wrong: `correct`.** The program does something else than the document says. Your text takes the place of the old one:

```bash
prybar spec correct REQ-2 "The customer must exist. When one is missing, I add it and start the program again." --project shop-fill
```

It works for features (`FEA-`), rules (`REQ-`), design entries (`DES-`) and tests (`TST-`).

**The description is right, and you say what a new version should do: `decide`.** It works for rules (`REQ-`):

```bash
prybar spec decide REQ-1 keep --project shop-fill
prybar spec decide REQ-3 change "A customer can have many orders." --project shop-fill
prybar spec decide REQ-9 drop "I have never used this." --project shop-fill
prybar spec decide REQ-9 undecided --project shop-fill    # takes the decision back
```

With `change`, write what you want instead; without it, nothing is stored. Until you decide, a rule is listed as undecided, and the tests describe what the program does today.

Run `prybar export spec` again afterwards. It can show warnings, such as facts that no statement uses. They do not stop it. The documents show your words as a quotation, "confirmed by you", next to what the agent had written. When your answers change what the agents concluded, tell Claude Code: "I answered questions in the project shop-fill. Bring the specification up to date."

**Before you share a document, read it.** Passwords with a known name or form are hidden, others are not, and neither are names of people, servers and customers. Look at the path under "The program file" in `design.md` too: Prybar replaces the name of a user after `\Users\`, `\Documents and Settings\` and `/home/` by `(user)`, also where the same name comes again as a folder or as the file, but any other folder can have the name of a person or a customer. When you find a value that should not be there, store it with `prybar secrets set --project shop-fill --key OLD_PASSWORD --value "<the value>"` (the key is a name of your choice), and run steps 3 and 6 again. Facts whose lines hold the value are gone then. If step 3 names statements that rest on them, do step 4 before step 6.

### After a New Build of the Program

When the file at the same place was replaced by a new build, run the same commands as before:

```bash
prybar native analyze --project shop-fill --program D:/tools/ShopFill.exe
prybar spec facts --project shop-fill
```

What did not change keeps its id, and your answers stay. The output says what is different:

- **The code that changed, is new or is gone,** by the names of its parts, such as `Program.Load`. Prybar compares the readable code of both builds. Comments, spaces and line breaks do not count.
- **Statements and tests that may no longer be true,** because the code behind them changed. They stay in the documents with this remark, and `prybar spec check` warns about each one, until an agent compared it with the code and sent it again. What you say does not end this.
- **Statements that are perhaps not true any more,** because the code behind them calls something that changed. This is only a hint for the agent. `prybar spec check` does not repeat it.
- **New facts,** with their ids. Something new can make an old statement false, too.
- **Statements whose evidence is gone** (the first 40; `prybar spec check --project shop-fill` shows all of them).
- **What you said and have to look at again:** answers, decisions and corrections, because something behind them changed.

Then tell Claude Code to bring the specification up to date (step 4), answer (step 5) and export (step 6). **Keep this order.** Until the agent compared a statement with the changed code, it can be false. You can decide about it or correct it all the same, and your words are stored. But a decision says what you want and does not make the statement true, and nobody compared a correction with the changed code yet: the remark stays until the agent has worked. The agent cannot change your correction. When the code says something else, it asks you a question about it. The documents in `output/` describe the earlier build until you export again.

`prybar spec questions --project shop-fill` shows your earlier words and why you are asked again. **When they are still right, give them again:** the same answer, correction or decision confirms it for the new build. A decision is asked again when the statement that you decided about has another text now, and it shows the earlier one. A correction is never replaced by an agent. When yours is not right any more, correct it again. A question that you answered can be about something that the new build does not do any more. An agent can then take the question back or ask another one. The old question and your answer stay in `questions.md` under "Earlier questions".

When you run `prybar spec facts` again for the same program, it shows once more what the last new build changed in the code.

When the program file is the same and only Prybar was updated, the output says that Prybar reads the program differently now. That is no change of your program.

**Another computer, or another version of ilspycmd,** can write the code of the same program a little differently. Prybar then finds most facts again. Quotes that an agent chose may not be found any more, and need another round with the agents. After a new build, use the same version of ilspycmd as before, or more parts of the code look changed than really are.

If `spec facts` stops because the code of an assembly is missing, ilspycmd did not run this time. Run `prybar doctor`, then step 2 and 3 again. Only when the code can really not be read any more, go on without it:

```bash
prybar spec facts --project shop-fill --accept-missing
```

All facts from that code are then given up for good. Step 4 follows: the writer has to look at each statement that lost its evidence. `prybar spec check --project shop-fill` shows all of them, and Prybar writes no checked documents until none is left.

**Another version that you want to compare,** or a similar program in another folder, gets a project of its own. Do steps 1 to 4 for it, and tell Claude Code to use the same words for the same questions as in the first project. Then copy the answers that fit:

```bash
prybar spec answer --from shop-fill --project shop-fill-2
```

This copies the answers to questions with exactly the same text, and replaces none. Questions with an id or a hidden value in them are not copied, because they can mean something else there. The answers were given about another program, so read the list that is printed.

### What This Cannot Do

- **Only .NET programs** for now. For others, see [Use Case 5](#use-case-5-documenting-a-windows-application).
- **Methods that are called through reflection,** by a name that is put together while the program runs, are not recognized as called.
- **Messages in resources** of the program are not found. The documents then lack what the program shows.
- **What is not in the files:** the code of database procedures, the real structure of the database, sample data and example runs. `questions.md` lists what would help.
- **A password without a known name or form** is not hidden, for example one in the middle of a sentence.
- **The agents can be wrong,** also after three rounds. The tests are the best proof: run them with the old program first, on a copy of the data.

Everything about your program stays in `.prybar-projects/shop-fill/`, which git ignores. Claude Code sends what the agents read to the AI service that you use it with.

---

## Browser Extension

### Installing

First build it: run `npm install` and `npm run build` in `extensions/prybar-capture`. Without that, `dist` is not complete and Chrome refuses it.

1. Navigate to `chrome://extensions` in Chrome
2. Enable **Developer mode**
3. Click **Load unpacked**
4. Select `extensions/prybar-capture/dist`

Run the same two commands again after you changed something:

```bash
cd extensions/prybar-capture
npm install
npm run build
```

### Captured Signal Types

| Type | Implementation | Notes |
|------|---------------|-------|
| HTTP fetch | `window.fetch` wrapper in inject.ts | Headers, and bodies that are text |
| HTTP XHR | `XMLHttpRequest` wrapper in inject.ts | Headers, and bodies that are text |
| WebSocket | `WebSocket` wrapper in inject.ts | Text frames, and the size of binary frames |
| WebRTC | `RTCPeerConnection` wrapper in inject.ts | SDP offers/answers, ICE candidates |
| SSE | `EventSource` wrapper in inject.ts | Data of `message` events. Named events are missing |

**Limits:**
- Maximum 10,000 requests per session
- Maximum 1,000 WebSocket frames per connection

### Exporting Captures

**Export as file:**
- Click **Export .prybar.json** in the popup — saves a `.prybar.json` file to your downloads folder

**Send directly to Prybar:**
- Start the import listener: `prybar import --listen --port 7474`
- Click **POST** in the popup — the capture is imported immediately

### The .prybar.json Format

```json
{
  "prybarVersion": "1.0",
  "exportedAt": "2026-03-31T12:00:00.000Z",
  "session": {
    "id": "<uuid>",
    "name": "my-session",
    "targetApplication": "Example App",
    "startedAt": "...",
    "stoppedAt": "..."
  },
  "requests": [ /* PrybarRequest[] */ ],
  "streams":  [ /* PrybarStream[] */ ]
}
```

See `docs/capture-format.md` for the complete schema specification.

---

## Dashboard

### Dynamic Dashboard (prybar explore)

The recommended way to view investigation results:

```bash
prybar explore --db catalog.db --projects .prybar-projects
prybar explore --db catalog.db --projects .prybar-projects --port 8080
```

Opens a local web server. `http://localhost:9200/` (default port) lists the capture sessions with their endpoints and streams. The dashboard of a project is at `http://localhost:9200/dashboard`:

- **Project selector** — choose any project from the `.prybar-projects/` directory
- **Diagrams**, **Narrative**, **Knowledge**, **Prompt**: the files of the project
- **Swagger UI** — embedded OpenAPI spec browser for generated `api.yaml`
- **Next Steps** — commands to run next, from the files that are there or missing
- **Report**: the document from `prybar export native-report`
- **Native**: application files, and for each analyzed file its limitations, exports, imports by library, and searchable functions with pseudocode (shown when the project has native findings)

The address of the page holds the project and the tab, so reload, Back and bookmarks work. With the keyboard, Tab reaches the row of tabs, the arrow keys, Home and End move in it, and Enter opens one.

The page loads the parts that draw diagrams, format Markdown and show Swagger UI from the internet. Without a connection, diagrams and documents are shown as plain text, and everything else works as usual.

Without a capture database the capture views are empty and the project data still works.

Archived projects are not offered in the selector.

### Static Dashboard (prybar dashboard)

Generates a self-contained HTML file:

```bash
prybar dashboard                                    # all projects → .prybar-projects/dashboard.html
prybar dashboard --project my-target                # single project
prybar dashboard --project my-target --open         # generate and open in browser
```

Archived projects are left out, unless you name one with `--project`.

Credentials are hidden in the file, see [What is hidden](#what-is-hidden-and-what-is-not). Running `scripts/generate-dashboard.py` yourself does not hide them.

### Swagger UI for OpenAPI Specs

If a project has a generated `output/api.yaml`, both the dynamic and static dashboards embed a Swagger UI for it. Generate the spec first:

```bash
prybar export openapi --session-id <guid> --project my-target
```

---

## CLI Reference

Complete listing of all commands with their options.

Every command exits with 0 when it did its work, and with 1 after an error. Errors are one line on standard error. A stack trace after `Unexpected error:` means a defect in Prybar.

### `prybar project`

```bash
prybar project create   --name <slug> --url <url>
                      [--target-type web|android|desktop]
                      [--auth-required]
                      [--display-name <name>]

prybar project list

prybar project status   --name <name>        # auto-detects status from captures/knowledge

prybar project archive  --name <name>

prybar project complete --name <name>        # mark investigation as done

prybar project rerun    --name <name>        # re-enable for further investigation
```

### `prybar capture`

```bash
prybar capture start    --target <name> --url <url> --session <name>
                      [--profile <browser-profile-name>]
                      [--headless]
                      [--capture-streams]          # default: enabled
                      [--capture-samples]          # capture raw frame payloads
                      [--capture-duration <sec>]
                      [--capture-frames <n>]       # max frames per stream (default: 1000)

prybar capture run      --recipe <path.ts> --session <name>   # prints the command for the recipe; run it yourself
```

`capture start` and `investigate` record the address of WebSocket, SSE, HLS/DASH and gRPC-Web streams, and how many messages a WebSocket had. The messages themselves are stored only by `capture start` with `--capture-samples`. They do not record WebRTC, because Chromium does not offer it to them. Use the browser extension for WebRTC and for the events of SSE.

### `prybar import`

```bash
prybar import --file <path.prybar.json>   [--project <name>]
prybar import --listen                  [--port <n>]    # default: 7474
```

The `--project` flag saves a compressed (`.prybar.json.gz`) archive copy in the project's `captures/` directory in addition to importing into the catalog. The project has to exist.

The listener answers a repeated capture with status 200. In the response, `requestCount` is the number of requests in the capture, `newRequestCount` the number that were not in the catalog yet, and `differingRequestCount` the number of known ones with other content than the stored version.

### `prybar catalog`

```bash
prybar catalog sessions
prybar catalog endpoints  --session-id <guid>
```

### `prybar streams`

```bash
prybar streams list    --session-id <guid>
prybar streams show    --stream-id <guid>
prybar streams frames  --stream-id <guid>    # requires --capture-samples during capture
```

### `prybar schema`

```bash
prybar schema infer  --session-id <guid> --endpoint "GET /api/path"
prybar schema show   --session-id <guid> --endpoint "GET /api/path"
                   --format <json|csharp|openapi>
```

Prybar automatically detects **protojson** responses and uses the Deep Field Resolver to infer field names from
their values: timestamps, IDs, URLs and similar forms. The names are guesses.

### `prybar replay`

```bash
prybar replay run    --request-id <guid>  [--dry-run]
prybar replay batch  --session-id <guid>  [--dry-run]
```

Rate limits: 10 requests/minute, 100 requests/day. Retries count. `batch` waits for the next minute when it reaches the per-minute limit, and exits 1 if any request could not be replayed. It skips requests whose URL is not http or https, such as `data:` URLs, and prints how many. Uses Polly for retry and circuit breaking. Only safe methods such as GET are retried, never POST, PUT, PATCH or DELETE.

### `prybar export`

All standard export subcommands accept `--session-id <guid>` and optionally `--output <path>` or `--project <name>`:

```bash
prybar export report              --session-id <guid>  [--output <path>]  [--project <name>]
prybar export html                --session-id <guid>  [--output <path>]  [--project <name>]
prybar export openapi             --session-id <guid>  [--output <path>]  [--project <name>]
prybar export postman             --session-id <guid>  [--output <path>]  [--project <name>]
prybar export csharp              --session-id <guid>  [--output <path>]  [--project <name>]
prybar export har                 --session-id <guid>  [--output <path>]  [--project <name>]
prybar export narrative           --session-id <guid>  [--output <path>]  [--project <name>]
prybar export client-prompt       --session-id <guid>  [--output <path>]  [--project <name>]
```

When `--project` is specified (without `--output`), the export is written to the project's `output/` directory with a canonical filename.

**Adaptive smart-client-prompt:**

```bash
prybar export smart-client-prompt --project <name>  [--language <lang>]
```

Reads the project's knowledge directory and generates an adaptive prompt for LLM-based client code generation. The prompt adapts to the project type:
- **Web projects** — HTTP client with auth, rate limiting, endpoint methods
- **BLE projects** — device communication with GATT services, byte encoding, command protocols
- **Hybrid projects** — both HTTP and BLE client generation
- **Projects with native findings**: exports, imports, texts and pseudocode, marked as untrusted data. This part is at most 40,000 characters, starts with the limitations, and lists known omissions. Functions without pseudocode appear by name. Hiding credentials is best effort, so read the prompt before you share it. A project with only native findings works too

**Specification of one program:** `prybar export spec --project <name>` writes four documents. See [`prybar spec`](#prybar-spec).

**Report about native code:**

```bash
prybar export native-report --project <name>  [--output <path>]
```

Writes a readable Markdown document from `knowledge/native-binaries.json` and `knowledge/app-inventory.json`, by default to `output/native-report.md` (`--output -` prints it). Values that look like credentials are hidden, but this cannot catch all of them, so read the document before you share it. Exits with code 1 when the project has no native findings.

Default language is C#. Supported values include C#, Python, Kotlin, TypeScript, and others.

### `prybar analyze`

```bash
prybar analyze correlate  --project <name>  --session-id <guid>
```

Traces values across endpoints and streams to find data dependencies and what a protojson field can mean. Writes `knowledge/correlations.json`, which no other command reads.

There is one entry for each source position, consumer and context. `matches` counts how often a shared value was found there. `value` is one example for each source position; it is `null` in entries that share the position but not the example.

### `prybar crawl`

Visits pages and writes a report. Nothing of a crawl goes into the catalog.

```bash
prybar crawl --url <url>
           [--target <name>]
           [--session <name>]
           [--max-depth <n>]
           [--max-pages <n>]
           [--max-duration <seconds>]
           [--headless]
           [--blacklist <pattern>]...     # e.g. "/logout" "/admin/*"
           [--exclude-selector <css>]...  # skip elements matching selector
           [--output <path>]             # write crawl report JSON
```

**Current limits:** the crawl follows only the first link on each page, and then goes on with the page behind it. It clicks buttons only on pages without a usable link. Elements that share a selector, such as several links without an id or class, count as one element in the report. A crawl is therefore a sample and not an inventory of the site; use a capture for that.

Pages that cannot be loaded, or that redirect while they are being read, are listed under `FailedUrls` in the report.

### `prybar apk`

```bash
prybar apk decompile --project <name> --apk <path>
                   [--jadx-path <path>]   # default: "jadx" on PATH
                   [--mapping <path>]     # ProGuard mapping.txt

prybar apk analyze   --project <name>
                   [--trace-dataflow]     # trace network responses → UI bindings (Cronet support)

prybar apk ble       --project <name>
                   [--trace-dataflow]     # trace BLE characteristic values → UI bindings
                   [--hci-log <path>]     # btsnoop_hci.log for runtime BLE correlation
```

**`apk analyze`** writes `endpoints.json`, `permissions.json`, `network-security.json`, and `auth.json` to `.prybar-projects/<name>/knowledge/`. `auth.json` lists where likely credentials and auth headers are in the source (name, file, line). Entries with `"notFound": true` are no longer there. It leaves out their values. Check entries with `confidence` `low` in the source: they can be ordinary constants. Constants that only name something, such as `KEY_USER = "user"`, are not listed, but the command prints how many there were. Both `apk analyze` and `apk ble` merge into existing files instead of replacing them, and fail when there is no decompiled source.

**`apk ble`** writes `bluetooth.json` to `.prybar-projects/<name>/knowledge/` containing:
- Discovered service and characteristic UUIDs, with a `confidence`. `low` marks a number in BLE code that nothing calls a UUID, or one in a file that never mentions GATT, a service or a characteristic. Diagrams and `export smart-client-prompt` do not count these as BLE. If there is nothing better, `export smart-client-prompt` prints how many it left out
- GATT profile mapping (Bluetooth SIG standard profiles)
- L2CAP frames that begin with `0xAB`, and the GATT operations of the log (with `--hci-log`)

With `--trace-dataflow` it also writes `ble-data-flows.json`: characteristic → callback → UI.

Because results are merged, wrong UUIDs from an earlier Prybar version stay in `bluetooth.json`. Delete them by hand, or delete the file and run `apk ble` again.

### `prybar native`

```bash
prybar native analyze  --project <name> [--binary <path>]... [--app <folder>] [--program <file>] [--max-files <n>] [--accept-missing]
                     [--engine auto|zword|ghidra|none] [--zword-path <path>] [--zword-timeout <minutes>]
                     [--ilspy-path <path>] [--ilspy-timeout <minutes>] [--max-packed <n>]
                     [--ghidra-path <dir>] [--decompile] [--max-functions <n>] [--no-ghidra] [--no-cache]
                     [--language <ghidra-lang-id>] [--ghidra-timeout <minutes>]
prybar native search   --project <name> --query <text> [--limit <n>]
prybar native function --project <name> --name <name|full name|0xaddress> [--binary <file>] [--zword-path <path>] [--zword-timeout <minutes>]
```

`analyze` auto-discovers `lib/<abi>/*.so` under the project's `apk/` directory (one ABI per library, preferring arm64-v8a) unless `--binary` is given; explicit binaries are copied to `native/binaries/`.

`--app <folder>` lists all files of an application in `knowledge/app-inventory.json` and gives each to the analyzer for its kind; `analyzedBy` names it. It cannot be combined with `--binary`. `--max-files` (default 25) limits how many of each kind (native, .NET, Electron) are analyzed; `0` only lists. Files over 512 MB, or Electron archives over 2 GB, are listed and not analyzed. The inventory holds up to 2,000 files; the rest are counted. Copies go to `native/app-binaries/`, and files with the same name get different names there. See [Use Case 5](#use-case-5-documenting-a-windows-application).

A run removes the results and the C# source of files that are gone or changed. If the folder holds no files, none that can be read, or fewer than half of the files that were analyzed before, the run stops with exit code 1 and changes nothing: a network drive that is not connected looks the same. Pass `--accept-missing` when the files are really gone. Files in a folder that cannot be read keep their earlier results, with a remark.

`--program <file>` analyzes one .NET program in a folder that can hold many unrelated ones, for example a shared `bin\Debug`:

```bash
prybar native analyze --project shopfill --program D:/tools/ShopFill.exe
```

- Prybar reads the program and follows its references to assemblies next to it, through any number of levels. A file counts only when the name in its metadata, and its key if the reference names one, are the right ones. When the program and its libraries refer to two assemblies with the same name, such as two versions with different keys, only the one that fits the file next to the program is followed, and the other one is not named as missing. The files with which it starts (the native starter, `.runtimeconfig.json` and `.deps.json`) are listed and not analyzed. All other files in the folder are counted (`otherFiles` in the inventory) and not read.
- For the native `.exe` that starts a current .NET program, the `.dll` with the same name is the program. Other native programs are refused; use `--app` or `--binary` for them.
- The settings file (`ShopFill.exe.config`, or `appsettings.json` when there is no such file and `ShopFill.runtimeconfig.json` exists) is copied to `native/settings/`, up to 4 MB. The copy can hold passwords. No export contains it, and old copies stay until you delete them. When both files exist, only the first is copied, and an open question names the other.
- References for which there is no file become an open question. Parts of .NET itself are left out. Native libraries, translations, files in subfolders, and assemblies that the program loads by a name at run time are not found.
- A project holds one program. If it has results of another program or of a whole folder, the run stops and changes nothing. Use a project of its own, or `--accept-missing` to replace the results. `--app` stops in the same way in a project that holds one program. The same program is the file with the same name in the same folder, also as a new build, or in another folder with the same content. A file with the same name but other content in another folder is another program. The protection against missing files counts for all of them.
- `--program` cannot be combined with `--app` or `--binary`. The other options work as with `--app`.

Each `--binary` file has one copy and one entry in the project:

- The same source path replaces its own entry, for example after a rebuild. Prybar says when the bytes changed.
- The same file name with the same bytes, wherever it is, uses the existing entry. When the first of these files changes later, it gets an entry of its own, so the shared one stays for the others.
- Another file with the same name gets a new name, such as `b_core.dll` for `b/core.dll`. Prybar prints it, and the report, the prompt and the dashboard show `core.dll (stored as b_core.dll)`. An entry written before Prybar recorded source paths counts as another file, and so does a file you put in `native/binaries/` yourself.

If a run finds no functions or tables (`--engine none`, a missing or a failing engine) and the bytes are unchanged, the results of the earlier run stay with their limitations, and a limitation says so. An engine that starts but returns no functions counts as failing.

Functions from Ghidra also stay when a later run over the same bytes has poorer ones, unless they are from an analysis that reached its time limit. A limitation then gives the reason, and the new import and export tables are used. This is so when

- Ghidra fails or is not found later, and zword stands in for it for a 32-bit Windows program
- the earlier run used the debug file and the later one did not
- Ghidra finished its analysis earlier and ran out of time later

They are replaced when you pass `--engine zword` or `--no-ghidra`, except by a run that finds no functions. They are also replaced when you ask for code with `--decompile` and they have none.

When a run without `--decompile` changes the engine, the pseudocode of the earlier engine is removed, and a limitation says so.

Results are saved while a run goes on. If a run is stopped or still going on, also one over single files or an APK, the report, the prompt, the exports and the dashboard say that it is not finished. They say how many files were not reached and how many of those have results of an earlier run. The remark goes away when a later run has analyzed these files.

Several runs can work on one project at the same time. They take turns when they save their results. When a save fails, for example because another program has a file open, Prybar prints a warning, keeps the results and tries again with the next save. The last save waits up to 30 seconds; if it fails too, the run ends with exit code 1 and names the file and the cause. Only one `--app` or `--program` run can work on a project at a time; a second one stops at once.

If no section or segment of a file is marked as code and it has no entry point, as in a DLL with only resources, a limitation says so. Prybar does not look for code inside resources or data. That such a file yields no functions is not an error and records no question; an engine that breaks down on it is still reported.

Paths on your computer, such as the one of zword, are printed on the console but not written to the results. Exceptions are the folder of the application and the source paths of `--binary` files, which stay in `knowledge/`; the report and the prompt do not show them.

`--engine` selects the decompiler:

| Value | Behaviour |
|---|---|
| `auto` (default) | zword if found, else Ghidra, else static analysis only. If zword fails, Ghidra is used when installed, and the failure is listed as a limitation |
| `auto`, 32-bit Windows (x86) program | Ghidra if found, because its code for these programs is better: zword leaves out many arguments of calls. This takes longer, about half a minute for a small program. zword, if found, reads the import and export tables. If Ghidra fails or finds no functions, zword looks for them, and the reason is listed as a limitation. Without Ghidra, zword is used, and a limitation says so. A .NET file given with `--binary` does not count as such a program |
| `zword`, `ghidra` | Only that engine. If it is not found, Prybar prints an error, records an unknown, saves the static results and exits with code 1. It also exits with 1 when the engine runs but recovers no functions from one of the files that has code. With `--app`, it exits with 1 when the engine is missing, breaks down or times out on a file, when a file could not be copied or analyzed, or when it finds functions in none of the files with code |
| `none` | Static analysis only. No external tool runs, so .NET files are read without ilspycmd |

`--no-ghidra` means Ghidra is never used, not for 32-bit programs and not as the fallback. `--zword-path` only says where zword is; to use zword for 32-bit programs too, pass `--engine zword`. A `--zword-path` that does not exist is an error too. A `PRYBAR_ZWORD_PATH` without zword gives a warning, and `PATH` is searched instead.

Zword is located via `--zword-path`, `PRYBAR_ZWORD_PATH` (file or folder) or PATH. Its store is `native/work/zword-store/<version>/`. The exported sweep is cached, so later runs with other options are quick; `--no-cache` analyzes again in an empty temporary store, which is deleted afterwards, and leaves the cache as it was. `--zword-timeout` (default 10 minutes) limits each zword command. Large files need more: zword 0.2.4 analyzed a 42 MB program with 87,000 functions in about 2 minutes, but writing the result file was not finished after 10 minutes and would have taken an estimated 25 to 40. Repeating a run that was cut off does not help, because the file is written from the start, so pass for example `--zword-timeout 60`. Without the list, `native function` can still be asked for single functions. `function` prints stored data and asks zword for the parts that are not stored. Without zword it prints what is stored and says what is missing. Callees marked "from the pseudocode" are calls that zword's own list does not have. For the name of a .NET type, `function` names its C# source file. `search` looks only at stored data and names each binary whose data is incomplete. Both hide credentials as an export does, and say when they hid something; the stored files are not changed. In code, a text counts as a credential when it is assigned to, compared with or passed next to a name such as `password` or `apiKey`. Texts that only describe one, such as `passwordLabel = "Password:"`, stay.

Ilspycmd is located via `--ilspy-path`, `PRYBAR_ILSPY_PATH` (file or folder) or PATH, and `--app` and `--program` use it. An `--ilspy-path` that does not exist is an error with exit code 1; the files are still read without source. `--ilspy-timeout` (default 10 minutes) limits each command. Prybar tells ilspycmd not to look for updates, so it does not contact a server. A version that refuses this option runs without it. It can write at most 1 GB or 100,000 files. The source stays in `native/source/<file>/`, and later runs over the same bytes use it again; `--no-cache` makes it again. That is also the way to better source when a limitation says that ILSpy did not look at the other files. So does a higher `--max-packed` for a packed program with more libraries. The source of files that changed or are gone is deleted when a run finishes. An assembly that refers to another one by a path is not given to ILSpy. If you kill Prybar instead of stopping it with Ctrl+C, a running ilspycmd goes on until it is done; the next run deletes what it wrote.

`--max-functions` (default 2,000) limits how many functions of a file are stored. From Ghidra, the program's own functions are stored first, then those of unknown origin, then library code, and stubs that only jump to another function last. So the limit cuts what says least about the program. From zword, they are stored in the order of their addresses.

Ghidra must be version 11.3 or later, with the Java that this version needs (see [Check the installation](#check-the-installation)). It is located via `--ghidra-path`, `PRYBAR_GHIDRA_PATH`, `GHIDRA_INSTALL_DIR`, `GHIDRA_HOME` or PATH. It works on a copy of the file in your temporary folder, which is deleted afterwards. Ghidra refuses a folder path with a part that starts with a dot, and on Windows its launcher also breaks on characters such as `&`, `(` or `,`. Prybar says so when your temporary folder has one; set `TMP` (Linux and macOS: `TMPDIR`) to another folder then. When Ghidra ends with an error, the message quotes the line that most likely names it, and the full output is in `native/work/work/<start of the file's SHA-256>/ghidra.log`. A run that reaches the time limit leaves no log.

**Time limit of Ghidra.** `--ghidra-timeout` is in minutes (default 30) and counts for one run of Ghidra over one file. After this time Ghidra is stopped, and there are no functions from it.

- The analysis gets a third of this time, but at least 10 minutes. The rest is for the start and for writing the functions. So only a value above 30 gives it more: `--ghidra-timeout 90` gives it 30 minutes. A value of 10 or less can stop Ghidra as a whole before the analysis has used its 10 minutes.
- When the analysis reaches its share, Ghidra writes what it has. A limitation says that functions, calls and names can be missing. Such a result is not cached, so the next run analyzes again.
- When Ghidra fails with a debug file, or runs out of time before it has loaded it, Prybar runs Ghidra a second time without the file. This run has the full time limit again, so the whole can take twice as long. Each later run tries the file again and loses that time again; only the result without the file comes from the cache. The output of the run with the file is kept in the folder of `ghidra.log` as `ghidra-with-debug-file.log`. To save the time, move the debug file away and delete its copy in `native/debug-files/`.

`analyze` writes `knowledge/native-binaries.json`, merges into `knowledge/unknowns.json` (a question that a later run answered is closed with `resolvedBy: analyzer` and reopens if it comes back; one you closed yourself stays closed), and emits `output/diagrams/jni-bridge.mmd` when JNI exports exist.

### `prybar spec`

The specification of one .NET program. [Use Case 6](#use-case-6-writing-a-prd-and-design-document-for-an-old-program) shows the way from the program to the documents.

```bash
prybar spec facts     --project <name> [--accept-missing]
prybar spec apply     --project <name> --file <draft.json> [--update] [--ids]
prybar spec show      [<id> ...] --project <name> [--facts | --entries]
prybar spec check     --project <name> [--all]
prybar spec questions --project <name> [--all]
prybar spec answer    <QUE-id> "<text>" --project <name>      # or --file <path> instead of the text; or only --from <other project>
prybar spec correct   <id> "<text>" --project <name>          # or --file <path> instead of the text
prybar spec decide    <REQ-id> <keep|change|drop|undecided> ["<reason>"] --project <name>   # or --file <path> instead of the reason
prybar export spec    --project <name> [--draft]
```

| Command | What it does |
|---|---|
| `spec facts` | Reads facts from the results of `native analyze --program` into `spec/spec.json`, and writes redacted copies of the source and settings to `spec/evidence/`. A fact that was found before keeps its id. It stops, and changes nothing, when an assembly had C# source before and has none now; `--accept-missing` goes on and gives up the facts from its code. After a new build it compares the code with that of the build before, and names the types and members that changed, are new or are gone, the new facts, the entries and tests that may no longer be true or that lost evidence, and the answers, corrections and decisions to ask the owner about again. Entries on code that only calls a changed method are named as "perhaps". A second run for the same program shows the changes of the last new build again |
| `spec apply` | Takes in the draft of an agent. All problems are listed at once, and a draft with any problem changes nothing. An entry that the draft leaves out is retired, except when you said something about it. The text of an entry that you answered, corrected or decided about cannot change. There is one exception: when the code behind a decision changed or a fact behind it is gone, the draft can change the text; your decision stays, and you are asked again. The format is in `agents/spec-writer.md`. With `--update`, facts and entries that the draft does not name stay as they are, and its list `remove` names ids to retire; what you said something about cannot be removed. The output names each entry and fact that changed, with what was changed or dropped, and says when only the order of the entries changed. `--ids` shows all other lists in full, also that of the new ids, and not only the first 40 of each |
| `spec show` | Prints facts and entries, each entry with the lines of the program that it rests on and what you said about it. With ids, only these; with `--facts` or `--entries`, only one of the two. Credentials are hidden, and nothing is changed |
| `spec check` | Compares the specification with the copies in `spec/evidence/` and changes nothing. Exits with 1 when there is an error. After a new build it warns about each entry whose code changed and that nobody sent again since then. `--all` names every fact that no entry uses |
| `spec questions` | Shows the open questions, most important first, and the decisions and corrections to look at again after a new build. It says when the agent has to compare texts with the changed code first. `--all` also shows the answered ones |
| `spec answer` | Stores your answer. An earlier one is replaced and shown. `--from` copies the answers of another project to questions with the same text and replaces none |
| `spec correct` | Stores what is right instead of the text of a feature, requirement, design entry or test |
| `spec decide` | Stores what a new version does with a requirement. `change` needs the text of what you want instead. `undecided` takes the decision back. The same answer, correction or decision again confirms it for a new build |
| `export spec` | Writes `prd.md`, `design.md`, `test-plan.md` and `questions.md` to `output/`. Refused while `spec check` finds errors; with `--draft` each document says at the top that it has errors |

`answer`, `correct` and `decide` write only `spec/answers.json`, and no other command writes there. The words are stored exactly as given, also a credential in them. When something in them looks like one, Prybar warns you: only what it recognizes is hidden in the output and the documents, the rest is shown as typed, and the same command with another text replaces your words. A text needs quotation marks. For one that a command line could change, use `--file` with a text file in UTF-8. Prybar prints what it stored.

Runs on one project take turns. A damaged file is reported with its path and never overwritten.

### `prybar doctor`

```bash
prybar doctor [--json]
```

Probes dotnet, Java, jadx, apktool, Node, Playwright Chromium, Python, zword, ilspycmd and Ghidra, and lists which Prybar capabilities each unlocks with an install hint for anything missing. It notes when zword or ilspycmd is a version other than the tested one. Read-only.

### `prybar cookies`

```bash
prybar cookies snapshot --project <name>               # list stored snapshots (does not create one)
prybar cookies diff     --project <name>
                      --before <guid>
                      --after <guid>
prybar cookies analyze  --project <name>               # lifecycle + rotation analysis
```

### `prybar secrets`

```bash
prybar secrets set   --project <name> --key <key> --value <value>
prybar secrets get   --project <name> --key <key>
prybar secrets list  --project <name>                  # shows keys only, values hidden
prybar secrets audit --project <name>                  # says which values are too short to be removed from exports
```

The project must exist. A name cannot contain `=` or a line break, or begin with `#`. A value can be any text.

Secrets are stored in `.prybar-projects/<name>/.env.prybar`. This file is added to `.gitignore` automatically on first project creation.

### `prybar round`

```bash
prybar round status  --project <name>
```

Shows the current round number, plan rationale, dispatch count, and received findings count.

### `prybar dashboard`

```bash
prybar dashboard                         # all projects (static HTML)
prybar dashboard --project <name>        # single project (static HTML)
prybar dashboard --project <name> --open # auto-open in browser
```

### `prybar explore`

```bash
prybar explore --db catalog.db                                    # default port: 9200
prybar explore --db catalog.db --port 8080
prybar explore --db catalog.db --projects .prybar-projects          # with project data
prybar explore --projects .prybar-projects                          # project data only
```

Without `--db`, Prybar opens `catalog.db` in the current folder if it exists. When there is no database, or the given one is not found, it shows project data only and creates no file. The same happens with a file that is empty, is not a capture database or has tables of another version; the file is not changed. To update a database from an older version, run `prybar catalog sessions` in the folder that holds `catalog.db`. It stops with an error when the projects folder is missing as well.

The server answers only requests for `localhost`, `127.0.0.1` or `[::1]`. This keeps other websites from reading your captures through your browser.

Starts the Prybar Explorer web UI — a dynamic SPA for browsing sessions, endpoints, schemas, streams, project knowledge, and BLE profiles. Includes embedded Swagger UI for OpenAPI specs.

### `prybar investigate`

```bash
prybar investigate                       # guided interactive wizard (no project)
prybar investigate --project <name>      # agent-based workflow for a specific project
```

Without `--project`: interactive menu-driven wizard (capture, analyze, export). With `--project`: sets up context for the Lead Investigator agent team.

---

## Project Structure

### `.prybar-projects/` Layout

```
.prybar-projects/
  dashboard.html               <- root dashboard (all projects, static)
  my-target/
    project.json               <- project config (name, URL, target type, status)
    .env.prybar                  <- secrets (gitignored, never committed)
    captures/
      20260331-190108-capture.prybar.json.gz   <- compressed capture archives
    rounds/
      001-round/
        plan.json              <- Lead Investigator's round plan
        findings-<agent>.json  <- findings of one specialist. `prybar round status` counts these
    knowledge/
      endpoints.json           <- accumulated endpoint inventory
      cookies.json             <- cookie lifecycle summary
      protocols.json           <- stream/protocol inventory
      dependencies.json        <- auth chains and call ordering
      correlations.json        <- cross-endpoint value correlations
      permissions.json         <- APK permissions (android projects)
      auth.json                <- where likely credentials are, without values (android projects)
      network-security.json    <- cert pinning config (android projects)
      bluetooth.json           <- BLE services/characteristics (android projects)
      native-binaries.json     <- native libraries: symbols, JNI bridge, URLs, fingerprints, zword/Ghidra functions, .NET types, addresses in JavaScript
      app-inventory.json       <- files of a desktop application, from native analyze --app
      unknowns.json            <- residual-unknowns ledger (open questions + suggested actions)
    output/
      narrative.md             <- investigation narrative
      report.md                <- Markdown report
      native-report.md         <- report about native code
      prd.md, design.md, test-plan.md, questions.md   <- specification of one program (export spec)
      api.yaml                 <- OpenAPI 3.1 spec
      collection.json          <- Postman collection
      client.cs                <- typed C# client
      client-prompt.md         <- prompt from one session (export client-prompt)
      smart-client-prompt.md   <- prompt from project knowledge (export smart-client-prompt)
      diagrams/                <- Mermaid diagrams (.mmd)
      dashboard.html           <- single-project static dashboard
    apk/                       <- android projects only
      app.apk
      mapping.txt
      decompiled/              <- jadx Java output
      resources/               <- optional: your own apktool output, read before the resources from jadx (decompiled/resources/)
    native/                    <- projects with native code
      binaries/                <- copies of explicitly passed --binary files
      app-binaries/            <- copies of the files analyzed with --app
      source/                  <- C# source of .NET files, made by ilspycmd
      work/cache/              <- content-addressed cache of zword and Ghidra results
      work/zword-store/        <- zword's own data, one folder per zword version
    spec/                      <- specification of one program
      spec.json                <- facts, features, requirements, design, tests, questions; written by Prybar
      answers.json             <- your answers, corrections and decisions, exactly as given; NOT redacted
      evidence/                <- copies of source and settings with credentials hidden
    spec-draft.json            <- last draft of the Spec Writer
    investigation.log          <- append-only agent activity log
```

### `project.json` Schema

```json
{
  "name": "my-target",
  "displayName": "My Target App",
  "targetType": "web",
  "entryPoints": [
    { "url": "https://example.com", "label": "Main" }
  ],
  "authRequired": true,
  "authMethod": "browser-login",
  "focusAreas": [],
  "currentRound": 3,
  "status": "investigating",
  "createdAt": "2026-03-31T...",
  "lastActivityAt": "2026-03-31T..."
}
```

Status is auto-detected from project contents when running `prybar project status`. Possible values: `new`, `investigating`, `complete`, `archived`.

### Secrets Management

Secrets are stored in `.prybar-projects/<name>/.env.prybar` as `KEY=value` pairs, one per line. Prybar's `secrets` commands manage this file.

- The file is added to `.gitignore` automatically
- **Nothing else is added.** `catalog.db`, `captures/`, `knowledge/` and `spec/` hold raw data and what you said. When your folder is a git repository, add `.prybar-projects/` and `catalog.db` to `.gitignore` yourself
- Agent prompts explicitly forbid including secret values in findings or knowledge files
- A line break or a space at the end of a value is stored as `KEY=json:"..."`. Files from earlier versions load as before
- Stored values are removed from all exports, see below. So storing a secret is the way to hide one that Prybar does not recognize

### What Is Hidden and What Is Not

Everything that leaves Prybar passes through one redaction: all `prybar export` formats, both client prompts, `prybar dashboard`, and the pages and API of `prybar explore`. The files on your disk are not changed. **`catalog.db`, `.prybar.json` files, `captures/`, `knowledge/` and `native/` hold the raw data**, because replay needs the real values, and `spec/answers.json` holds your words exactly as you typed them. Do not share them.

This lowers the risk that a file gives away a secret. It does not replace reading the file: Prybar recognizes names and forms, and does not understand what a text says.

A value is hidden when

- it is stored with `prybar secrets set` in any project under `.prybar-projects` of the current folder, also URL-encoded, JSON-escaped, HTML-escaped or in Base64
- its name says so: `password`, `access_token`, `client_secret`, `csrf`, `session_id`, `pin`, `Authorization`, `Cookie` and similar names, in headers, URLs, JSON, forms, multipart, XML, HTML fields and server-sent events
- it has a known form, such as a JWT, a private key, or a key of AWS, GitHub, Google, Slack or Stripe
- it was hidden for one of these reasons elsewhere in the same session, has at least 12 characters and looks random. So an access token is also hidden in a path or in an array. For files of a project (`knowledge/`, `output/`), Prybar looks in all sessions of the catalog. Without a catalog, only the other rules apply there
- it is a long random part of a path (32 characters or more), or a code after a part such as `reset`, `verify`, `invite` or `activate`: digits (4 to 8), capitals, groups such as `WDJB-MJHT`, or letters and digits mixed (6 characters or more). A code of letters only is found when it has 8 or more and changes often between small and capital. Others look like words and stay, and so do groups in mixed case, such as `Ab3-dE9-xY2`

Stored values have limits. Fewer than 4 characters, or only the address of a server such as `https://api.example.com`, are not looked for, and the export says how many that were. From a connection string such as `postgres://user:password@server/db`, the password is also looked for on its own. A short value or a plain word (`prybar secrets set` says when it is one) is hidden only where it is a whole word, and not in names, types, Base64 or the name of a server.

In the **Native** tab, `native-report` and the native part of the smart prompt, stored and learned values are hidden, and what looks like a credential in texts and pseudocode.

**Text without a fixed format is best effort**: scripts, Markdown, log messages and GraphQL queries. Prybar finds `name = value`, `"name": "value"`, table rows and similar forms there. In scripts, it also follows where a text begins and ends, so it finds `r["token"] = "..."`, `x ? "..." : "..."` and `password === "..."`. It does not run scripts: a password that a script puts together from several parts can stay. Documents inside each other, such as JSON in a URL in JSON, are read 8 levels deep. What is deeper is hidden as a whole.

| Where | What you see instead |
|---|---|
| Headers | `<REDACTED>` |
| Bodies and text | `[REDACTED]`, or `[REDACTED:KEY]` for a stored secret |
| URLs | `REDACTED_SECRET`, or `redacted-secret` in the name of a server |
| Ids in a path, numbers in JSON | zeros. So a `0` can stand for a hidden number |
| Content that is not text, such as protobuf | a sentence that says it was not searched |

Names, JSON structure and types stay, and schemas are inferred from the real values. After each export, Prybar prints how many places show that something was hidden.

**Not hidden:**

- personal data, such as names, phone numbers, email addresses and messages
- a secret without a telling name or form, for example an opaque token in an array of values that has no name anywhere in the session, or a header such as `X-Access`. Store it with `prybar secrets set`
- a password in a sentence or in two cells of an HTML table, and one that a script puts together from parts. In C# code and in SQL, each part of `password = "a" + "b"` is hidden. With a variable between them, as in `SetPassword("a" + name + "b")`, the parts that are passed to a method stay
- in SQL, a password outside the usual forms. Hidden are `PASSWORD = '...'`, `N'...'` and `(N'...')`, `DECLARE @pwd nvarchar(50) = '...'`, `IDENTIFIED BY '...'`, `ALTER USER ann PASSWORD '...'`, `PASSWORD('...')` in capitals, `WHERE Password IN ('...')`, the password in `OPENROWSET('...', 'server';'user';'...')`, the passwords of `sp_addlogin`, `sp_password`, `sp_addlinkedsrvlogin` and the procedures for application roles, and the texts under a `Password` column in `INSERT INTO t (..., Password) VALUES (...)`, also with `OUTPUT`. Not hidden are an `INSERT` without the names of its columns or with `SELECT`, a number without quotes, a procedure of the program itself such as `EXEC AddUser 'ann', '...'`, a comparison such as `Password LIKE '...'`, and a statement that code puts together from several texts
- a password that looks like the address of a server, such as `db.example.com:1433`, where the name of the setting says that it is a server or a connection
- a second copy of a secret that does not look random. A GUID (often a session id), short groups such as `A1b2-C3d4-E5f6`, letters only, or a value that begins with `/` are hidden next to their name, but stay visible in other places. The same goes for the password inside `Authorization: Basic`, and for parts of other `Authorization` values. Store such a value with `prybar secrets set`
- a one-time code under the plain name `code` in JSON, and one of 4 digits in a form. A number of up to 3 digits under `pin` stays too, because boards have pins
- in best-effort text: a Markdown table or CSV file with a "Password" column, YAML lists, `curl -u name:password`, and "the session id is `x`"
- what follows a mistake in JSON, such as `NaN`, is read as text too, so lists of tokens and objects with cookies can stay visible there
- in XML, a value that comes before the element with its name
- in the **Native** tab, `set("X-Api-Key", "x")` and `csrf = "x"` in pseudocode
- names in other languages than English
- a hash of 32, 40, 56, 64, 96 or 128 hex digits, or a GUID, in a path: these are nearly always ids
- in `.env.prybar` files that you write by hand, a value of the form `json:"..."` is read as JSON. Use `prybar secrets set` for a secret that begins like that
- what other commands print in the terminal (`prybar streams`, `prybar schema`, `prybar replay`), and log files in `logs/`

A harmless value can be hidden too, such as one that looks like an address. **Read a file before you share it.**

### Capture Archival

When you run `prybar import --project <name>`, the original `.prybar.json` file is compressed and saved as a timestamped `.gz` file under the project's `captures/` directory, unless an identical capture is already there. This lets you re-import or audit raw captures later without bloating the SQLite catalog.

---

## Data Stream Support

Prybar captures and catalogs non-HTTP data channels as `CapturedStream` objects with `StreamFrame` records:

| Protocol | Value | Browser Extension | Playwright Capture |
|----------|-------|-------------------|-------------------|
| WebSocket | `WebSocket` | Yes | Yes |
| Server-Sent Events | `ServerSentEvents` | Yes (`message` events) | Address only, no events |
| WebRTC | `WebRtc` | Yes (SDP/ICE) | No |
| HLS media segments | `HlsStream` | No | Yes |
| MPEG-DASH segments | `DashStream` | No | Yes |
| gRPC-Web | `GrpcWeb` | No | Yes |

### Protocol Analysis

`prybar streams show` and `prybar streams frames` print what was captured, and the Protocol Analyzer agent reads it. The library `Prybar.ProtocolAnalysis` can take SIP, SDP, WebRTC and WebSocket streams apart, but no command uses it yet.

How to extend Prybar, and which parts are not connected yet: [developer guide](developer-guide.md).

---

## Legal & Ethical Guidelines

- **Rate limiting** — introduce deliberate delays between automated actions; never hammer an endpoint.
- **Credential handling**: `catalog.db`, `.prybar.json` files and `captures/` hold the raw traffic, passwords and tokens included. Only the Playwright capture leaves out a few headers (`Authorization`, `Cookie`, `Set-Cookie`, CSRF tokens). The browser extension and `prybar import` leave out nothing. Exports, prompts, dashboards and the Explorer hide credentials when they are written or shown. See [What is hidden](#what-is-hidden-and-what-is-not).
- **Single-account research** — only use accounts you own or have explicit written permission to test.
- **No credential publishing** — never commit capture databases, session files, `.env.prybar`, or logs that contain authentication material.

Use Prybar only on systems you own or have explicit permission to test. Unauthorized access to computer systems is illegal in most jurisdictions.
