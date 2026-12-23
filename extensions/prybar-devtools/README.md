# prybar-devtools

A Chrome DevTools panel extension that captures XHR/Fetch requests in real-time, groups them by normalized endpoint signature, and exports to `.prybar.json` format.

## Features

- Lists XHR/Fetch requests in real-time grouped by normalized endpoint (path IDs replaced with `{id}`)
- Inline tagging — click any request to assign a tag
- Filter presets to hide analytics/telemetry noise (Google Analytics, Segment, Mixpanel, Sentry, etc.)
- **Export to Prybar** button generates a `.prybar.json` file compatible with `prybar import`
- Request/response detail view with pretty-printed JSON bodies

## Build

```bash
npm install
npm run build
# Output in dist/
```

## Load in Chrome

1. Open Chrome → `chrome://extensions`
2. Enable **Developer mode**
3. Click **Load unpacked** → select the `dist/` folder (after running `npm run build`) or the `extensions/prybar-devtools/` folder directly (Vite copies `manifest.json` automatically)
4. Open DevTools (F12) → **Prybar** tab

## Usage

1. Open the Prybar panel in Chrome DevTools
2. Navigate the target application — XHR/Fetch requests appear automatically
3. Click an endpoint group to expand individual requests
4. Click a request to inspect headers and body
5. Add tags via the **Tag** field in the detail pane
6. Toggle **Hide analytics** to filter out telemetry noise
7. Enter a session name and click **Export to Prybar** to download a `.prybar.json` file

## Exporting to Prybar CLI

```bash
prybar import --file capture.prybar.json
```

Or stream to a running listener:

```bash
prybar import --listen --port 7474 &
# Then in the extension, use POST export
```
