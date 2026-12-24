# Prybar.ProtocolAnalysis

Protocol-level analysis (WebSocket, WebRTC, SIP) for Prybar investigations.

Analysis of captured streams: `WebSocketAnalyzer` (kinds of messages, heartbeats), `SipMessageParser` and `SipAnalyzer` (calls over
SIP), `SdpParser` and `WebRtcSessionReconstructor` (WebRTC sessions), `MediaManifestAnalyzer` (HLS and DASH), and
`StateMachineBuilder` (states from the order of messages).

**No command uses this library yet**, and no other project refers to it. To use it, refer to it from your own code. The agent
`agents/protocol-analyzer.md` works with the frames that `prybar streams` prints.
