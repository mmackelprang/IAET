# Prybar.Export

Generates documentation and API artifacts from captured Prybar session data.

---

## Purpose

`Prybar.Export` aggregates HTTP requests, endpoint groups, WebSocket/SSE streams, and
inferred JSON schemas from a capture session into an `ExportContext`, then renders
that context to one of eight output formats. `LoadAsync` hides credentials with
`TrafficRedactor` after it has inferred the schemas, so generators only see redacted data. What is found and
what is not: `docs/user-guide.md`, "What Is Hidden and What Is Not".

---

## ExportContext

`ExportContext` is the shared data loader. It resolves all data for a session in a
single `LoadAsync` call:

```csharp
var ctx = await ExportContext.LoadAsync(
    sessionId,
    catalog,        // IEndpointCatalog
    streamCatalog,  // IStreamCatalog
    schemaInferrer  // ISchemaInferrer
);
```

| Property | Type | Description |
|---|---|---|
| `Session` | `CaptureSessionInfo` | Session metadata (name, target, date, request count) |
| `Requests` | `IReadOnlyList<CapturedRequest>` | All HTTP requests captured in the session |
| `EndpointGroups` | `IReadOnlyList<EndpointGroup>` | Deduplicated, normalized endpoint groups |
| `Streams` | `IReadOnlyList<CapturedStream>` | WebSocket, SSE, and other stream connections |
| `SchemasByEndpoint` | `IReadOnlyDictionary<string, SchemaResult>` | Inferred JSON Schema keyed by normalized endpoint |

---

## Generators

All generators are static classes with a single `Generate(ExportContext ctx)` method
that returns a string.

| Generator | Output | Format |
|---|---|---|
| `MarkdownReportGenerator` | Investigation report | Markdown |
| `HtmlReportGenerator` | Self-contained report | HTML with inline CSS |
| `OpenApiGenerator` | API specification | OpenAPI 3.1 YAML |
| `PostmanGenerator` | Request collection | Postman v2.1.0 JSON |
| `CSharpClientGenerator` | Typed HTTP client | C# source |
| `HarGenerator` | HTTP archive | HAR 1.2 JSON |
| `InvestigationNarrativeGenerator` | Story of the investigation | Markdown |
| `ClientPromptGenerator` | Prompt for an AI that writes a client | Markdown |

Two more work from a project's native findings (`NativeKnowledge`) and need no session. They escape names and
texts, because those come from the analyzed files.

| Generator | Output | Format |
|---|---|---|
| `NativeReportGenerator` | Report about an application or its native files | Markdown |
| `NativePromptSection` | Native part of the smart client prompt, limited in size | Markdown |

`CoverageReportGenerator`, `HumanActionItemsGenerator` and `SecretsAuditGenerator` exist, but no command uses them.

The four documents of `prybar export spec` are written by `Prybar.Specification`.

---

## Redaction

| Type | For |
|---|---|
| `TrafficRedactor` | Captured traffic, settings files and native findings: decides the format of a text and gives it to one reader |
| `SecretRedactor` | Free text and code, scripts of web pages, connection strings and SQL |
| `SecretNames`, `SecretValues`, `KnownForms` | Which names hold a secret, which values look random, and the forms of known tokens |

It is best effort. A new way out of Prybar needs one of them and a test. Why it works this way: `docs/architecture.md`, "Redaction at the output, not in the catalog".

---

## DI Registration

```csharp
services.AddPrybarExport();
```

`AddPrybarExport` is currently a no-op registration hook — the generators are static
and have no DI dependencies. The method exists so that future service registrations
(e.g. pluggable template providers) can be added without breaking callers.

---

## CLI Usage

Each format is exposed as a subcommand of `prybar export`. The `--output` flag accepts
a file path or `-` (default) to write to stdout.

```bash
# Markdown report to stdout
prybar export report --session-id <guid>

# HTML report to file
prybar export html --session-id <guid> --output report.html

# OpenAPI 3.1 YAML
prybar export openapi --session-id <guid> --output api.yaml

# Postman Collection v2.1.0
prybar export postman --session-id <guid> --output collection.json

# Typed C# HTTP client
prybar export csharp --session-id <guid> --output client.cs

# HAR 1.2 HTTP archive
prybar export har --session-id <guid> --output session.har

# Narrative, and a prompt for an AI that writes a client
prybar export narrative --session-id <guid>
prybar export client-prompt --session-id <guid>
prybar export smart-client-prompt --project <name>

# Report about native code (project knowledge, no session)
prybar export native-report --project <name>   # redaction is best effort: read it before you share it
```
