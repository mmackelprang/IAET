# Prybar.Core

`Prybar.Core` is the contract and domain-model layer for the Prybar toolkit. It defines the interfaces and value types that all other assemblies depend on, and has **zero external NuGet dependencies** — only the .NET BCL.

## Key Interfaces

| Interface | Purpose |
|---|---|
| `ICaptureSession` | Start/stop a browser capture session and drain captured requests |
| `ICaptureSessionFactory` | Create `ICaptureSession` instances from `CaptureOptions` |
| `IEndpointCatalog` | Persist and query sessions, requests, and endpoint groups |
| `IStreamCatalog` | Persist and query `CapturedStream` records |
| `IApiAdapter` | Meant for knowledge about one target. Nothing calls it yet, see `docs/adapter-guide.md` |
| `IProtocolListener` | Attach to a CDP session to capture non-HTTP data streams |
| `IReplayEngine`, `IReplayAuthProvider` | Send stored requests again, with fresh sign-in data |
| `ISchemaInferrer` | Infer JSON schemas from response bodies |
| `IProjectStore`, `IKnowledgeStore`, `IRoundStore` | The files of an investigation project |
| `ISecretsStore`, `ISecretsRedactor` | The secrets of a project, and hiding them in text |
| `ICookieStore`, `ICookieCollector` | Cookie snapshots |
| `IToolProvider` | An optional external tool, with the check for `prybar doctor` |
| `IInvestigationAgent` | One agent of a round in `Prybar.Agents`. No command uses it yet |
| `ICdpSession` | Thin abstraction over a Chrome DevTools Protocol session |

## Domain Models

- **`CapturedRequest`** — immutable record of a single HTTP exchange: method, URL, sanitized headers, request/response bodies, status code, duration, and session linkage.
- **`CapturedStream`** — record of a data-stream channel (WebSocket, WebRTC, HLS, etc.) with a list of `StreamFrame` payloads and a `StreamProtocol` tag.
- **`EndpointSignature`** — normalized `METHOD /path/{id}` string derived by replacing numeric IDs, GUIDs, and hex tokens in path segments with `{id}`.
- **`EndpointGroup`** — aggregation of all observations sharing the same `EndpointSignature` within a session, plus first/last-seen timestamps.
- **`CaptureSessionInfo`** — metadata for a capture session (name, target app, profile, start/stop times, request count).
- **`EndpointDescriptor`** — what an `IApiAdapter` would say about an endpoint (name, category, whether it is destructive, notes).
- **`SchemaResult`**, **`ReplayResult`**: what schema inference and a replay return.
- **`Evidence`**, **`EvidenceKind`**, **`ResidualUnknown`**: how a finding is known, and what could not be answered.
- **`NativeBinaryInfo`**, **`AppInventory`**: one analyzed file, and the files of a desktop application.
- **`ProjectConfig`**: `project.json` of an investigation.

`Utilities/` has helpers that several libraries need, such as `FileInUse` for files that another program has open, and `TerminalText` for untrusted text on the console.

## Design Notes

`Prybar.Core` is intentionally dependency-free so it can be referenced by any project in the solution without dragging in Playwright, EF Core, or other heavy libraries. All concrete implementations live in sibling assemblies (`Prybar.Capture`, `Prybar.Catalog`, etc.) and are wired together by DI in `Prybar.Cli`.
