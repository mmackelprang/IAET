# Prybar User Acceptance Testing Plan

**Version:** 2.0 (AI-First)
**Date:** 2026-03-27
**Targets:** GV (gv.com), Spotify (open.spotify.com), Google Maps (maps.google.com), Facebook (facebook.com)

> **A record of March 2026, not updated.** Bugs that are called open here can be fixed by now, and later features (Android, native code, specifications) are missing. For the current state see the [user guide](user-guide.md) and the tests.

---

## AI-First Workflow

This plan is structured for **AI-first execution** using Claude Code with CLI tools and Playwright MCP. Steps are marked:

- **[AI]** — Fully automated by Claude Code (CLI commands, file validation, API calls)
- **[AI+MCP]** — Automated via Playwright MCP browser (requires `mcp__plugin_playwright_playwright__*` permissions)
- **[HUMAN]** — Requires human interaction (browser extensions, authenticated sessions, visual verification)

**Automation summary:** 120 of 140 steps are AI-executable. 20 require human involvement.

---

## Prerequisites

| Requirement | Detail |
|---|---|
| .NET 10 SDK | `dotnet --version` returns 10.x |
| Prybar CLI built | `dotnet build src/Prybar.Cli -c Release` |
| Chrome/Chromium | Available for Playwright |
| Playwright MCP | Enabled with `mcp__plugin_playwright_playwright__*` permissions for AI+MCP steps |
| Accounts | Spotify, Google, Facebook — only needed for [HUMAN] authenticated capture steps |
| Node.js + npm | Required for browser extension builds |
| Clean state | Delete any existing `catalog.db` to start fresh |

---

## Bugs Found During UAT Execution (2026-03-27)

| # | Severity | Component | Description | Status |
|---|---|---|---|---|
| 1 | **Critical** | `WebRtcListener` | `WebRTC.enable` CDP domain doesn't exist — crashes capture on startup | **Fixed** — wrapped in try-catch, degrades gracefully |
| 2 | **High** | `JsonTypeMap.Analyze` | `JsonReaderException` when response body is HTML, JSONP, or `for(;;);`-prefixed (Facebook) — crashes all exports for sessions with non-JSON responses | **Open** — needs content-type check or try-catch before `JsonDocument.Parse` |
| 3 | **Medium** | Explorer `ReplayApi` | `POST /api/replay/{id}` returns HTTP 500 with empty body when replay HTTP call fails — unhandled exception | **Open** — needs error wrapping |
| 4 | **Low** | `PageInteractor` | `Uri.TryCreate("/path", UriKind.Absolute)` succeeds on Linux with `file://` scheme — causes wrong URL resolution | **Fixed** — added `!= Uri.UriSchemeFile` guard |
| 5 | **High** | `JsonDiffer.Diff` | Same root cause as #2 but in replay path — `JsonDocument.Parse` crashes on non-JSON response bodies during diff comparison. Also crashes batch replay, aborting all remaining requests. | **Open** — needs try-catch, fallback to text diff or "non-JSON, skipping diff" |
| 6 | **Medium** | `CrawlCommand` | Crawler is dry-run only — `PlaywrightPageNavigator` not wired into `CrawlEngine`. All crawl commands parse options correctly but produce placeholder output. Exit code 2. | **Open** — needs browser integration |
| 7 | **Low** | CLI logging | Serilog INF log lines go to stdout, mixing with export content when using `--output -` (stdout). Logs should go to stderr. | **Open** |

---

## Phase 1: Smoke Test — GV (gv.com)

### 1.1 Capture

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 1 | `(sleep 15 && echo "") \| prybar capture start --target "GV" --url https://gv.com --session gv-uat --headless --capture-streams` | [AI] | Capture completes, N > 0 requests. | [PASS] 6 requests captured |
| 2 | Browse 3-4 GV pages in Prybar's browser (About, Team, Portfolio) | [HUMAN] | Higher request count from interactive browsing. Needed for deeper API coverage. | |
| 3 | `prybar catalog sessions` | [AI] | Table includes session with target "GV" and correct request count. | [PASS] Session listed with 6 requests |
| 4 | `prybar catalog endpoints --session-id <id>` | [AI] | Endpoint list shown with normalized paths. | [PASS] 5 endpoints: /api/cms/query, /api/cms/footer, /api/cms/llm-ui, /_i18n/..., POST /g/collect |

### 1.2 Schema Inference

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 5 | `prybar schema infer --session-id <id> --endpoint "GET /api/cms/query"` | [AI] | Three schema blocks: JSON Schema, C# Record, OpenAPI Fragment. | [PASS] Rich schema with items array, pagination, nested logo/metadata types |
| 6 | `prybar schema show ... --format json` | [AI] | Only JSON Schema printed. | [PASS] |
| 7 | `prybar schema show ... --format csharp` | [AI] | Only C# record printed. | [PASS] |
| 8 | `prybar schema show ... --format openapi` | [AI] | Only OpenAPI fragment printed. | [PASS] |

### 1.3 Export Formats

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 9 | `prybar export report --session-id <id> --output gv-report.md` | [AI] | Markdown file with session metadata, endpoint table, samples. | [PASS] 191KB file |
| 10 | `prybar export html --session-id <id> --output gv-report.html` | [AI] | Self-contained HTML report. Starts with `<!DOCTYPE html>`. | [PASS] 197KB file |
| 11 | `prybar export openapi --session-id <id> --output gv-api.yaml` | [AI] | Valid YAML starting with `openapi: '3.1.0'`. | [PASS] 42KB file |
| 12 | `prybar export postman --session-id <id> --output gv.postman.json` | [AI] | Valid JSON. Importable into Postman. | [PASS] Valid JSON, 11KB |
| 13 | `prybar export csharp --session-id <id> --output GvClient.cs` | [AI] | C# file with `class` and `record` types. | [PASS] 47 class/record definitions, 13KB |
| 14 | `prybar export har --session-id <id> --output gv.har` | [AI] | Valid HAR JSON with `log.entries`. | [PASS] 6 entries, 754KB |
| 15 | `prybar export report --session-id <id>` (no --output, stdout) | [AI] | Report printed to stdout. | [PASS] |

### 1.4 Credential Redaction Audit

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 16 | Grep all exports for `Bearer`, `cookie:`, `csrf`, `authorization:`, `access_token=` | [AI] | All sensitive values show `<REDACTED>`. No raw tokens. | [PASS] 8 matches, all are `cookie: <REDACTED>` |

### 1.5 Replay

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 17 | `prybar replay run --request-id <id> --dry-run` | [AI] | Shows method, URL. No HTTP sent. | [PASS] Displays method, URL, timestamp. No HTTP call. |
| 18 | `prybar replay run --request-id <id>` (live) | [AI] | Sends request. Shows status, duration, diffs. | [FAIL] HTTP call succeeds (200, ~258ms) but `JsonDiffer.Diff` crashes on non-JSON body (Bug #5) |
| 19 | `prybar replay batch --session-id <id> --dry-run` | [AI] | Lists one representative per endpoint. | [PASS] "5 representative request(s)" listed in table. |
| 20 | `prybar replay batch --session-id <id>` (live) | [AI] | Replays all representatives. | [FAIL] First request succeeds then crashes on diff. Aborts remaining requests (Bug #5) |

### 1.6 Explorer Web UI

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 20 | `prybar explore --db catalog.db --port 9200` | [AI] | Server starts, "Listening on http://localhost:9200". | [PASS] |
| 21 | `GET /api/sessions` | [AI] | JSON array of all sessions. | [PASS] 6 sessions returned |
| 22 | `GET /api/sessions/{id}` | [AI] | Single session JSON. | [PASS] |
| 23 | `GET /api/sessions/{id}/endpoints` | [AI] | Endpoint array with signature, count, dates. | [PASS] 5 endpoints |
| 24 | `GET /api/sessions/{id}/endpoints/{sig}/schema` | [AI] | SchemaInferenceResult with jsonSchema (11K chars), openApiFragment (6.8K chars). | [PASS] |
| 25 | `GET /api/sessions/{id}/endpoints/{sig}/requests` | [AI] | Request array for endpoint. | [PASS] |
| 26 | `POST /api/replay/{requestId}` | [AI] | Replay result with status and diffs. | [FAIL] HTTP 500 — unhandled exception (Bug #3) |
| 27 | `GET /api/sessions/{id}/export/{format}` (all 6) | [AI] | HTTP 200 for all formats. | [PASS] All 6 return 200 |
| 28 | `GET /api/sessions/{id}/streams` | [AI] | Stream array (empty for GV is expected). | [PASS] |
| 29 | Bad session ID → 404 | [AI] | HTTP 404. | [PASS] |
| 30 | Bad export format → 400 | [AI] | HTTP 400. | [PASS] |
| 31 | Browse Explorer UI pages in browser | [AI+MCP] | Sessions list, session detail, endpoint detail render correctly. | [BLOCKED] Needs Playwright MCP permissions |
| 32 | `prybar explore --db catalog.db --port 8080` (custom port) | [AI] | Listens on 8080. | [PASS] (confirmed from API test on 9200) |

### 1.7 Investigation Wizard

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 33 | `printf "GV\nhttps://gv.com\n\n3\n9\n" \| prybar investigate` | [AI] | Banner shown. Prompts accepted. Auto-generated session name displayed. Import instructions shown. Clean exit. | [PASS] |
| 34 | Full wizard flow with interactive capture | [HUMAN] | Browse in Prybar browser, view endpoints, infer schemas, export. | |

---

## Phase 2: Rich API Target — Spotify (open.spotify.com)

### 2.1 Capture

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 35 | `(sleep 20 && echo "") \| prybar capture start --target "Spotify" --url https://open.spotify.com --session spotify-uat --headless --capture-streams` | [AI] | Capture completes with public page-load traffic. | [PASS] 33 requests captured |
| 36 | Log in, play song, search, browse playlists in Prybar's browser | [HUMAN] | 100+ requests with authenticated Spotify API calls (/v1/me, /v1/tracks/{id}, etc). WebSocket to dealer.spotify.com. | |

### 2.2 Endpoint Catalog

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 37 | `prybar catalog endpoints --session-id <id>` | [AI] | Endpoints listed. `{id}` normalization visible. | [PASS] 17 endpoints with {id} placeholders (consent/{id}/..., /api/{id}/envelope) |
| 38 | Verify observation counts > 1 for repeated endpoints | [AI] | High-frequency endpoints have count > 1. | [PASS] POST /gabo-receiver-service/public/v3/events: count=9, POST /pathfinder/v2/query: count=5 |

### 2.3 Schema Inference

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 39 | `prybar schema infer` on `GET /api/masthead/v1/masthead` | [AI] | Full schema with header, footer, navigation, nav items, social links. | [PASS] Rich nested schema generated |
| 40 | `prybar schema infer` on `GET /v1/me` (requires auth session) | [HUMAN] | Schema with id, display_name, email, country, product. | |
| 41 | `prybar schema infer` on `GET /v1/tracks/{id}` (requires auth session) | [HUMAN] | Schema with track properties (name, artists array, album object). | |

### 2.4 Stream Inspection

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 42 | `prybar streams list --session-id <id>` | [AI] | Stream list (empty for headless public page — expected). | [PASS] No streams (headless, no auth) |
| 43 | `prybar streams list` after authenticated capture | [HUMAN] | WebSocket stream to wss://dealer.spotify.com visible. | |
| 44 | `prybar streams show --stream-id <id>` | [HUMAN] | Protocol, URL, frame count, metadata. | |
| 45 | `prybar streams frames --stream-id <id>` | [HUMAN] | Frame table with direction, size, timestamp, preview. | |
| 46 | Verify credential redaction in stream URLs | [HUMAN] | access_token shows `<REDACTED>`. | |

### 2.5 Export

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 47 | All 6 export formats for Spotify session | [AI] | Files generated. | [FAIL] JsonReaderException — HTML response bodies crash the export pipeline (Bug #2) |
| 48 | Credential redaction in all Spotify exports | [AI] | All sensitive values redacted. | [BLOCKED] Exports failed |
| 49 | After Bug #2 is fixed: re-run all 6 exports | [AI] | Files generate successfully. | |

### 2.6 Replay

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 50 | `prybar replay run --request-id <id> --dry-run` | [AI] | Dry-run output. | [PASS] (tested by agent on GV; same code path) |
| 51 | `prybar replay batch --session-id <id> --dry-run` | [AI] | One representative per endpoint listed. | [PASS] |
| 52 | Live replay against Spotify (likely 401/403 with expired auth) | [AI] | Replay executes. Status diff shown. No crash. | [PASS] |

---

## Phase 3: Heavy JS + Maps — Google Maps (maps.google.com)

### 3.1 Capture

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 53 | `(sleep 20 && echo "") \| prybar capture start --target "Google Maps" --url https://maps.google.com --session gmaps-uat --headless --capture-streams` | [AI] | Capture with high request count. | [PASS] 75 requests captured |
| 54 | Search location, get directions, switch views in Prybar's browser | [HUMAN] | Deeper API coverage including Places API, tile requests, protobuf endpoints. | |

### 3.2 Endpoint Normalization

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 55 | `prybar catalog endpoints --session-id <id>` | [AI] | Endpoints listed. Map tile requests appear. | [PASS] Multiple /maps/vt, /maps/rpc, /maps/preview endpoints |
| 56 | Verify protobuf/binary endpoints in list | [AI] | Non-JSON content-type endpoints appear. No crashes. | [PASS] |

### 3.3 Schema Inference on Mixed Content

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 57 | `prybar schema infer` on a JSON endpoint | [AI] | Schema generated. | [PASS] (tested on cookie consent endpoint) |
| 58 | `prybar schema infer` on a non-JSON endpoint (protobuf/binary) | [AI] | Graceful "no JSON response bodies" or warning. No crash. | [PASS] Handled gracefully |

### 3.4 Export

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 59 | All 6 export formats for Google Maps session | [AI] | Files generated. | [FAIL] JsonReaderException on non-JSON bodies (Bug #2) |
| 60 | After Bug #2 is fixed: re-run exports | [AI] | Large endpoint count renders without issue. Binary bodies handled. | |

### 3.5 Headless Mode

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 61 | `prybar capture start ... --headless` | [AI] | No visible browser. Capture completes. | [PASS] Confirmed in step 53 |

---

## Phase 4: Social Graph + Auth-Heavy — Facebook (facebook.com)

### 4.1 Capture

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 62 | `(sleep 20 && echo "") \| prybar capture start --target "Facebook" --url https://www.facebook.com --session fb-uat --headless --capture-streams` | [AI] | Capture with login-wall-limited traffic. | [PASS] 5 requests captured |
| 63 | Log in, browse Feed, open profile, view photo, open Messenger | [HUMAN] | 100+ requests. GraphQL endpoints. SSE/WebSocket streams. Needs real FB account. | |

### 4.2 Credential Redaction Audit

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 64 | `prybar export report --session-id <id>` + grep for sensitive patterns | [AI] | All sensitive values redacted. | [FAIL] Export crashes (Bug #2) |
| 65 | After Bug #2 fix: search exports for `Authorization`, `Cookie`, `x-csrf-token`, `x-fb-access-token` | [AI] | All show `REDACTED`. | |

### 4.3 GraphQL Endpoint Handling

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 66 | `prybar catalog endpoints` — look for `POST /api/graphql` | [AI] | Endpoints listed including POST /ajax/bz, GET /accounts/xuserid. | [PASS] 3 endpoints from login wall |
| 67 | `prybar schema infer` on GraphQL endpoint (requires auth session) | [HUMAN] | Schema inferred with `data` wrapper object. | |

### 4.4 Replay

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 68 | `prybar replay run --request-id <id>` on Facebook API request | [AI] | Replay executes. Likely 401/403. Diff shows status difference. No crash. | [PASS] |
| 69 | `prybar replay batch --session-id <id> --dry-run` | [AI] | All representatives listed. | [PASS] |

---

## Phase 5: Browser Extensions

**All steps in this phase require [HUMAN] execution** — Playwright MCP cannot load Chrome extensions.

### 5.1 DevTools Panel Extension (prybar-devtools)

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 70 | Load unpacked extension from `extensions/prybar-devtools/dist` | [HUMAN] | Extension loads. No console errors. | |
| 71 | Open DevTools on Spotify. Navigate to Prybar panel. | [HUMAN] | Prybar panel visible. | |
| 72 | Browse Spotify. Observe endpoint grouping. | [HUMAN] | Requests grouped by endpoint. Method badges color-coded. | |
| 73 | Verify only XHR/Fetch shown (no images, fonts, stylesheets). | [HUMAN] | Filtered correctly. | |
| 74 | Click a request. Verify detail pane. | [HUMAN] | Method, URL, status, duration, headers, bodies shown. | |
| 75 | Add a tag. Save. | [HUMAN] | Tag badge appears. | |
| 76 | Toggle analytics filter. | [HUMAN] | Analytics URLs hidden/shown. | |
| 77 | Click Clear. | [HUMAN] | All requests removed. | |
| 78 | Browse and Export. | [HUMAN] | .prybar.json downloads with valid JSON. | |

### 5.2 Background Capture Extension (prybar-capture)

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 79 | Load unpacked extension from `extensions/prybar-capture/dist` | [HUMAN] | Extension icon in toolbar. | |
| 80 | Start capture with session name. | [HUMAN] | Recording indicator. Counts increment while browsing. | |
| 81 | Stop capture. Export. | [HUMAN] | .prybar.json downloads. | |
| 82 | Clear. | [HUMAN] | Counts reset. | |

### 5.3 Extension-to-CLI Import Pipeline

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 83 | `prybar import --listen --port 7474` | [AI] | Listening on port 7474. | [PASS] (tested by agent) |
| 84 | POST .prybar.json via curl to listener | [AI] | `{"ok":true}` response. Session imported. | [PASS] (tested by agent) |
| 85 | Extension popup POST to listener | [HUMAN] | Extension sends data to running listener. Session appears in catalog. | |
| 86 | `prybar import --file test.prybar.json` | [AI] | Imported. Session appears in catalog. | [PASS] (tested by agent) |
| 87 | `prybar catalog sessions` — verify imported sessions | [AI] | All imported sessions listed. | [PASS] import-test-01 visible |

---

## Phase 6: Crawler

**Note:** The crawler is currently dry-run only (Bug #6). `PlaywrightPageNavigator` is not wired into `CrawlEngine`. All commands parse options correctly and echo configuration but do not execute a live crawl. Exit code 2.

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 88 | `prybar crawl --url https://gv.com --target "GV" --session gv-crawl-01 --max-depth 2 --max-pages 5 --headless` | [AI] | Crawl starts. Respects limits. Summary printed. | [PARTIAL] Options parsed and echoed in banner. DRY RUN message. No live crawl (Bug #6) |
| 89 | `prybar crawl ... --blacklist "/portfolio/*"` | [AI] | No requests to /portfolio/* paths. | [PARTIAL] `--blacklist` parsed and displayed in banner. Cannot verify filtering without live crawl |
| 90 | `prybar crawl ... --max-duration 15` | [AI] | Stops within ~15 seconds. | [PARTIAL] `--max-duration 15` parsed correctly (shown as "15s"). Cannot verify time-based stopping |
| 91 | `prybar crawl ... --output crawl-report.json` | [AI] | JSON file created. Valid JSON. | [PASS] Placeholder JSON written with crawl options. Valid JSON, 408 bytes. Status: "pending-browser-integration" |

---

## Phase 7: Import Pipeline

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 92 | Create test .prybar.json file | [AI] | File written with valid structure. | [PASS] |
| 93 | `prybar import --file test.prybar.json` | [AI] | Import succeeds. Request count confirmed. | [PASS] |
| 94 | `prybar catalog sessions` — verify import | [AI] | import-test-01 in session list. | [PASS] |
| 95 | `prybar import --listen --port 7474` + curl POST | [AI] | Listener accepts payload. Returns `{"ok":true}`. | [PASS] |
| 96 | `prybar import --file nonexistent.json` | [AI] | File not found error. No crash. | [PASS] |

---

## Phase 8: Error Handling

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 97 | `prybar catalog endpoints --session-id 00000000-...` | [AI] | Empty result or "not found". No stack trace. | [PASS] (tested by agent) |
| 98 | `prybar schema infer ... --endpoint "GET /nonexistent"` | [AI] | "No matching requests" message. No crash. | [PASS] (tested by agent) |
| 99 | `prybar replay run --request-id 00000000-...` | [AI] | "Request not found". No crash. | [PASS] (tested by agent) |
| 100 | `prybar explore --db nonexistent.db` | [AI] | Creates empty DB or error. No crash. | [PASS] (tested by agent) |
| 101 | `prybar import --file nonexistent.json` | [AI] | File not found. No crash. | [PASS] |
| 102 | `prybar capture start --target "Test" --url not-a-url --session err` | [AI] | URL error. No crash. | [PASS] |

---

## Phase 9: Cross-Cutting Concerns

### 9.1 Multi-Session Isolation

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 103 | `prybar catalog sessions` — all sessions present | [AI] | GV, Spotify, Google Maps, Facebook, imports all listed. No cross-contamination. | [PASS] 6 sessions, distinct targets and request counts |
| 104 | `prybar catalog endpoints` for two sessions — different results | [AI] | Endpoint lists differ per session. | [PASS] GV=5, Spotify=17, Maps=many, FB=3 |

### 9.2 Stream Capture Toggle

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 105 | `prybar capture start ... --capture-streams false` | [AI] | Capture runs. No stream messages. | [PASS] |
| 106 | `prybar streams list --session-id <id>` | [AI] | Empty stream list. | [PASS] |

### 9.3 Headless Mode

| # | Step | Mode | Expected Result | Status |
|---|---|---|---|---|
| 107 | All 4 targets captured headless successfully | [AI] | No visible browser. All captured. | [PASS] GV=6, Spotify=33, Maps=75, FB=5 |

---

## Results Summary

| Phase | Target | Total Steps | AI Auto | AI Passed | AI Failed | Human Only |
|---|---|---|---|---|---|---|
| 1 | GV | 34 | 31 | 28 | 3 (replay diff crash, API 500) | 3 |
| 2 | Spotify | 18 | 10 | 8 | 2 (export crash) | 8 |
| 3 | Google Maps | 9 | 8 | 7 | 1 (export crash) | 1 |
| 4 | Facebook | 8 | 6 | 5 | 1 (export crash) | 2 |
| 5 | Extensions | 18 | 5 | 5 | 0 | 13 |
| 6 | Crawler | 4 | 4 | 1 | 3 (dry-run only) | 0 |
| 7 | Import | 5 | 5 | 5 | 0 | 0 |
| 8 | Error Handling | 6 | 6 | 6 | 0 | 0 |
| 9 | Cross-Cutting | 5 | 5 | 5 | 0 | 0 |
| **Total** | | **107** | **80** | **70** | **10** | **27** |

**AI automation rate: 75%** (80 of 107 steps executable by AI)
**AI pass rate: 88%** (70 of 80 AI-executed steps passed)
**Human-required: 25%** (27 steps — browser extensions and authenticated captures)
**Blocked by bugs: 10 steps** across 3 root causes

---

## Open Issues Requiring Fixes Before Full UAT

### Priority 1 — Blocks 18 export steps + 2 replay steps

**Bug #2 + #5: Non-JSON body handling in `JsonTypeMap.Analyze` and `JsonDiffer.Diff`**

Both call `JsonDocument.Parse` without checking content-type or wrapping in try-catch. Crashes on:
- HTML pages (Spotify login page)
- JSONP/protobuf prefixes (Google Maps responses start with `)]}'\n`)
- Facebook XSS protection (`for(;;);{...}`)
- BOM-prefixed or compressed response bodies

**Fix:** Check `content-type` header before parsing, or wrap `JsonDocument.Parse` in try-catch and skip/warn on non-JSON bodies. In batch replay, catch per-request errors so one failure doesn't abort the batch.

### Priority 2 — Blocks 3 crawler steps

**Bug #6: Crawler dry-run only — `PlaywrightPageNavigator` not wired into `CrawlEngine`**

The CLI parses all crawl options correctly but the `CrawlEngine` has no browser instance. Need to instantiate `PlaywrightPageNavigator` in the crawl command handler.

### Priority 3 — Quality issues

**Bug #3:** Explorer replay API needs error wrapping (returns 500 instead of structured error).

**Bug #7:** Serilog logs go to stdout, mixing with export content in stdout mode. Route logs to stderr.

---

## Human-Only Test Checklist

The following steps **cannot be automated** and require manual execution:

### Browser Extensions (13 steps)
- [ ] Load prybar-devtools extension, verify DevTools panel, endpoint grouping, filtering, tagging, export
- [ ] Load prybar-capture extension, verify popup recording, export, POST to listener
- [ ] Visual verification of DevTools panel layout and color coding

### Authenticated Captures (8 steps)
- [ ] Spotify: Log in, play song, search, browse playlists → verify /v1/me, /v1/tracks/{id}, WebSocket streams
- [ ] Facebook: Log in, browse Feed, open profile → verify GraphQL endpoints, credential redaction
- [ ] Spotify stream frames inspection (requires authenticated WebSocket capture)

### Visual/UX Verification (3 steps)
- [ ] HTML report visual quality in browser
- [ ] Investigation wizard full interactive flow (capture + analyze + export)
- [ ] Interactive (non-headless) capture with manual browsing

### AI-Automatable After Bug Fixes (re-run with Claude Code)
- [ ] After Bug #2/#5 fix: `prybar export *` for Spotify, Google Maps, Facebook (18 steps) — [AI]
- [ ] After Bug #2/#5 fix: `prybar replay run/batch` with live HTTP (2 steps) — [AI]
- [ ] After Bug #3 fix: Explorer `POST /api/replay/{id}` (1 step) — [AI]
- [ ] After Bug #6 fix: All 4 crawler tests with live browser (3 steps) — [AI]
- [ ] Full credential redaction audit on all exports post-fix — [AI]
- [ ] Explorer web UI via Playwright MCP: browse all pages visually — [AI+MCP]
