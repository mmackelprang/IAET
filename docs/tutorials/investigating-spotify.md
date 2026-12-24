# Tutorial: Investigating the Spotify Web Player API

This tutorial walks through a complete Prybar investigation of the Spotify Web Player.
By the end you will have captured all HTTP traffic and WebSocket streams, viewed the
endpoint catalog, inferred JSON schemas, and exported the results as both an OpenAPI
specification and a Markdown report.

---

## Prerequisites

- .NET 10 SDK
- A Spotify account (free or premium)
- The Chromium of Playwright: `npx playwright install chromium`

---

## Step 1 — Install Prybar

Prybar is installed from its source. In the folder of the repository:

```bash
bash scripts/install.sh      # or: pwsh scripts/install.ps1
prybar --version
```

---

## Step 2 — Start a Capture Session

Open a capture session targeting the Spotify Web Player. Prybar will launch a
Chromium instance with the Chrome DevTools Protocol (CDP) attached so that every
HTTP request and WebSocket connection is intercepted and stored.

> **Known defect:** `prybar capture start` ends with `FOREIGN KEY constraint failed` when the page opened a data stream (WebSocket, SSE, WebRTC, HLS/DASH or gRPC-Web) and stream capture is on, which it is by default. The requests are saved, the streams are not. Until this is fixed, add `--capture-streams false`, and use the browser extension for WebSocket, WebRTC and SSE.
>
> Spotify opens a WebSocket, so this affects this tutorial. Step 5 needs a capture from the extension.

```bash
prybar capture start \
  --target "Spotify" \
  --url https://open.spotify.com \
  --session spotify-2026-03-26 \
  --capture-streams false
```

Expected output:

```
Starting capture session 'spotify-2026-03-26' for Spotify...
Browser will open. Perform actions, then press Enter to stop.
Recording... Session ID: a1b2c3d4-e5f6-7890-abcd-ef1234567890
```

In the browser, log in, play a song, open the search page, and navigate to your
library. Each UI action triggers additional API calls. When you are satisfied, press
Enter in the terminal.

```
Captured 312 requests.
```

---

## Step 3 — List Capture Sessions

```bash
prybar catalog sessions
```

```
ID                                     Name                  Target               Requests   Started
--------------------------------------------------------------------------------------------------------------
a1b2c3d4-e5f6-7890-abcd-ef1234567890   spotify-2026-03-26    Spotify              312        3/26/2026 14:05
```

Copy the session ID for use in subsequent commands.

---

## Step 4 — View Discovered Endpoints

```bash
prybar catalog endpoints --session-id a1b2c3d4-e5f6-7890-abcd-ef1234567890
```

```
Endpoint                                           Count    First Seen             Last Seen
---------------------------------------------------------------------------------------------------------
GET /v1/me                                         4        3/26/2026 14:05:12     3/26/2026 14:08:01
GET /v1/me/player                                  18       3/26/2026 14:05:14     3/26/2026 14:09:45
GET /v1/me/playlists                               2        3/26/2026 14:05:16     3/26/2026 14:06:02
GET /v1/search                                     5        3/26/2026 14:06:30     3/26/2026 14:07:50
GET /v1/tracks/4iV5W9uYEdYUVa79Axb7Rh               1       3/26/2026 14:05:20     3/26/2026 14:09:30
PUT /v1/me/player/play                             3        3/26/2026 14:06:01     3/26/2026 14:08:55
PUT /v1/me/player/pause                            2        3/26/2026 14:07:10     3/26/2026 14:09:00
```

Prybar replaces numbers, GUIDs and hexadecimal text of 8 or more characters in a path with
`{id}`. The IDs of Spotify have other letters too, so each track is an endpoint of its own.

---

## Step 5 — View WebSocket Streams

Spotify uses a persistent WebSocket connection to push real-time state changes —
track progress, playback events, and remote device updates — back to the browser.

```bash
prybar streams list --session-id a1b2c3d4-e5f6-7890-abcd-ef1234567890
```

The list has the protocol, the address, the start and the metadata of each stream, but not its ID. Find the ID in
`prybar explore`: open the session, then **Streams**.

```bash
prybar streams show --stream-id f7a3b291-cc12-4e56-9012-3456789abcde
```

**Both commands print the address as it was captured, with its `access_token`.** The same is true for
`catalog.db`. Do not share either. The exports and the Explorer hide credentials as well as they can;
read them before you share them.

---

## Step 6 — Infer Schemas from Response Bodies

```bash
prybar schema infer \
  --session-id a1b2c3d4-e5f6-7890-abcd-ef1234567890 \
  --endpoint "GET /v1/me"
```

```
=== JSON Schema ===
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "id": { "type": "string" },
    "display_name": { "type": "string" },
    "email": { "type": "string" },
    "country": { "type": "string" },
    "product": { "type": "string" }
  }
}

=== C# Record ===
public sealed record GetV1MeResponse(
    string? Id,
    string? DisplayName,
    string? Email,
    string? Country,
    string? Product
);

=== OpenAPI Fragment ===
type: object
properties:
  id:
    type: string
  display_name:
    type: string
  ...
```

---

## Step 7 — Export as OpenAPI

Generate a full OpenAPI 3.1 YAML specification from the entire session:

```bash
prybar export openapi \
  --session-id a1b2c3d4-e5f6-7890-abcd-ef1234567890 \
  --output spotify-api.yaml
```

```
OpenAPI spec written to spotify-api.yaml
```

Open `spotify-api.yaml` in [Swagger Editor](https://editor.swagger.io/) or import
it into Postman to explore the discovered API interactively.

---

## Step 8 — Export as Investigation Report

Generate a human-readable Markdown report that summarizes all findings:

```bash
prybar export report \
  --session-id a1b2c3d4-e5f6-7890-abcd-ef1234567890 \
  --output spotify-report.md
```

```
Markdown report written to spotify-report.md
```

The report contains:

- Session metadata (date, target, request count)
- Full endpoint catalog table
- Per-endpoint detail sections with example request/response and inferred C# record
- Data stream summary (WebSocket connections captured)
- Generation timestamp

For a self-contained HTML version suitable for sharing with a team:

```bash
prybar export html \
  --session-id a1b2c3d4-e5f6-7890-abcd-ef1234567890 \
  --output spotify-report.html
```

---

## What to Try Next

- Export a Postman collection and run the requests in Postman:
  `prybar export postman --session-id <id> --output spotify.postman_collection.json`
- Export a typed C# client to use the API in a .NET project:
  `prybar export csharp --session-id <id> --output SpotifyClient.cs`
- Export a HAR file for use in browser DevTools or external analysis tools:
  `prybar export har --session-id <id> --output spotify.har`
- Write a client prompt for an AI: `prybar export client-prompt --session-id <id>`
