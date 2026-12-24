# Prybar.JsAnalysis

JavaScript bundle analysis and URL extraction for Prybar investigations.

Reads JavaScript and compares values between endpoints.

| Type | Task | Used by |
|---|---|---|
| `UrlExtractor`, `FetchCallExtractor`, `WebSocketUrlExtractor` | Addresses and HTTP calls in JavaScript | `Prybar.Native`, for Electron applications |
| `CrossEndpointCorrelator` | Finds a value of one response again in another request or stream, and concludes what the field means | `prybar analyze correlate` |
| `ProtojsonAnalyzer`, `RecursiveProtojsonAnalyzer`, `ValueTypeInferrer`, `EndpointContextEnricher` | Names and types for the fields of protojson (arrays without names) | `Prybar.Schema` |
| `GraphQlExtractor`, `ConfigExtractor` | GraphQL queries and settings in a bundle | No command yet |

The names that it finds for protojson are conclusions, not facts.
