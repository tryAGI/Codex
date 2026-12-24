# Realtime model and voice selection

The [Rust 0.179.0 frameless session](https://github.com/openai/codex/blob/rust-v0.179.0/codex-rs/codex-api/src/endpoint/realtime_websocket/methods_frameless_bidi.rs)
leaves voice selection to the provider. This applies to both WebSocket session
updates and [WebRTC call creation](https://github.com/openai/codex/blob/rust-v0.179.0/codex-rs/codex-api/src/endpoint/realtime_call.rs).

| Adapter | Default model | Default voice sent |
| --- | --- | --- |
| V1 | gpt-realtime-1.5 | cove |
| V2 conversational | gpt-realtime-1.5 | marin |
| V3 | gpt-live-1.2 | omitted |

V3 omits the entire audio object when no voice is requested. The SDK still
supports explicit built-in and saved custom voices. An omitted Voice inherits
ConfiguredVoice. Setting Voice to null cancels that inheritance. RequestedVoice
reports the requested built-in voice. Voice and ResolveVoice retain historical
display defaults for compatibility (cove on ChatGPT calls, marin otherwise).
To keep the previous V3 wire behavior, set Voice explicitly for each route.
Existing-call attachments do not apply session configuration. A requested model
or voice does not establish what the provider actually used.

Rust 0.180.0 still selects gpt-live-1.1-codex for V3. Set Model explicitly to use that upstream default.
