# Prybar.Explorer

`Prybar.Explorer` hosts a local ASP.NET Core web application that reads from the Prybar SQLite catalog and lets you browse, inspect, and interact with captured API data directly in a browser — no external tooling required.

## Features

- **Sessions list** — browse all captured sessions with metadata
- **Endpoint browser** — table of discovered endpoints with method, normalized path, and observation count
- **Request viewer** — expandable request/response detail cards with headers and bodies
- **Schema viewer** — inferred JSON Schema, C# record, and OpenAPI fragment tabs
- **Replay** — one-click replay of any captured request with live diff results
- **Export downloads** — download session data as Markdown report, HTML, OpenAPI YAML, Postman collection, C# client, or HAR
- **Native tab** (dashboard): application files, exports, imports, and searchable functions with pseudocode
- **Report tab** (dashboard): `output/native-report.md`, when it exists
- **Streams viewer** — WebSocket, SSE, and other captured data stream details with frame history

## Usage

```bash
# Launch with the CLI (default port 9200)
prybar explore --db catalog.db

# Project data only, without a capture database
prybar explore --projects .prybar-projects

# Use a custom port
prybar explore --db catalog.db --port 8080
```

Then open `http://localhost:9200` in your browser.

## API Endpoints

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/sessions` | List all sessions |
| GET | `/api/sessions/{id}` | Get a single session |
| GET | `/api/sessions/{id}/endpoints` | List endpoint groups |
| GET | `/api/sessions/{id}/endpoints/{sig}/requests` | Requests for an endpoint |
| GET | `/api/sessions/{id}/endpoints/{sig}/schema` | Inferred schema |
| GET | `/api/sessions/{id}/streams` | Streams for a session |
| POST | `/api/replay/{requestId}` | Replay a captured request |
| GET | `/api/sessions/{id}/export/{format}` | Export (report/html/openapi/postman/csharp/har) |
| GET | `/api/projects` | List projects (`?includeArchived=true` for all) |
| GET | `/api/projects/{name}` | One project |
| GET | `/api/projects/{name}/files` | Names of its knowledge, output and diagram files |
| GET | `/api/projects/{name}/knowledge/{file}` | One knowledge file |
| GET | `/api/projects/{name}/output/{file}` | One output file |
| GET | `/api/projects/{name}/diagrams/{file}` | One diagram |
| POST | `/api/projects/{name}/status` | Change the status of a project |
| GET | `/api/projects/{name}/native` | Application files, open questions and the list of analyzed files |
| GET | `/api/projects/{name}/native/binary?path=` | One file, with its functions but without pseudocode |
| GET | `/api/projects/{name}/native/function?path=&address=` | One function with pseudocode |

## Programmatic Use

```csharp
var app = ExplorerApp.Build("catalog.db", port: 9200);
await app.RunAsync();
```

## Architecture

The Explorer is an ASP.NET Core library (`OutputType=Library`) with:

- `ExplorerApp.cs` — static `Build(dbPath, port)` factory
- `Api/` — Minimal API endpoint registrations (SessionsApi, EndpointsApi, StreamsApi, SchemaApi, ReplayApi, ExportApi, ProjectsApi, NativeApi)
- `Pages/` — Razor Pages UI (Index, Session, Endpoint, Streams)
- `wwwroot/css/site.css` — minimal CSS
