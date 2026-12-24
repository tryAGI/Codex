# Protocol provenance

Reviewed upstream: OpenAI Codex `cc8ab2ea5654c15673ca3095fee461c88429a0c3` (`rust-v0.180.0`).
This fingerprint is the source-review target for the supported SDK contracts; it is not a
full functional or live-provider parity certificate.
Every file listed below is fingerprinted in `ProtocolBaseline.json`, and a daily workflow opens a
review issue when a newer stable release changes one of them.

Before changing the drift checker, run its offline regression suite:

```bash
python3 scripts/check-upstream-protocol.py --self-test
```

This checks stable-tag selection and report generation without network access or changes to the
reviewed protocol baseline. The regular check and update commands still require upstream access.

## Rust 0.180.0 scoped source review (#191)

[Upstream changes](https://github.com/openai/codex/compare/rust-v0.179.0...rust-v0.180.0)
affected 10 of 36 tracked sources. None of them adds or removes a wire symbol, and no
realtime source changed.

| Rust area | Native behavior reviewed |
| --- | --- |
| Responses completion | Rust now carries "interrupted" on its completed event. CodexResponseEvent.Interrupted already reports the same terminal, and an unexpected response.incomplete still fails closed. |
| Turn loop and compaction | Rust now reserves room for the incoming text before a turn. CodexThreadCompaction.ShouldCompact already counts the upcoming input. The new foreground fallback is a Rust scheduling choice. |
| Client | Access programs pinned to a saved owner are a Rust host service and stay outside the native subset. Sampling lineage metadata is sent to internal providers only and is not emitted. |
| Models, protocol, turn input and history | Shared string storage needs no wire change. MCP progress, message file environment and the output kind are additive optional fields of the App Server catalog. Keeping both structured and plain MCP content is an opt-in Rust mode; the host supplies tool output to this SDK. |

## Rust 0.179.0 scoped source review (#189)

[Upstream changes](https://github.com/openai/codex/compare/rust-v0.172.0...rust-v0.179.0)
affected 22 of 31 tracked sources. Five additional files now cover the two legacy
voice adapters, retention policy, engine timing and WebSocket correlation.

| Rust area | Native behavior reviewed |
| --- | --- |
| Protocol, conversation, realtime call and WebSocket adapters | V1 and V2 use cove and marin. V3 omits unset voice on both transports. Explicit voice overrides and the GPT-Live-1.2 SDK default are deliberate SDK choices. Existing-call attachment never resubmits the session. See RealtimeModelRouteTests and RealtimeApiCallTests. |
| Client, common, SSE and Responses socket | The transport keeps bounded pre-dispatch fallback, request IDs and no replay after dispatch. CodexResponseEvent exposes buffering, release and optional engine measurements. Independent timing scopes reject ambiguous or mismatched observations. See CodexResponsesWebSocketTests. |
| History, compaction, audio rejection and models | Preserve ordered audio and metadata when projecting unavailable files and budgeting decoded audio. Explicit pins bypass the soft carryover budget. Legacy feature pricing still applies to named outputs and developer logs. SelectChildPins projects authorized child evidence without automatically sharing history. See CodexRetainedContextTests and RetainedJournalMetadataTests. |
| Turn input and turn loop | Native turn RPC checks required fields against 0.179.0. It handles user message identity, root and parent lineage, steering, inline audio and retained tool input. Rust host services such as Guardian and world-state extensions remain outside this native subset. |
| Tool declarations and patch parser | The SDK uses host-provided declarations, with no oversized encrypted plugin schema rewrite or Responses Lite namespace hashing. Patch operations retain separate source and move destination checks. Rust byte buffer and path access refactors require no wire change. |

The independent 0.172.0 differential fixtures retain their original provenance.
They provide historical evidence only. This review does not certify the entire Rust CLI.

## Rust 0.172.0 scoped source review (#24)

The App Server catalog, native required-field contract fixture, realtime defaults and reviewed
protocol fingerprint use the same 0.172.0 source pin. The original drift check identified
11 changed files of 25 with no changed tracked wire literals.

| Changed Rust source | Supported SDK contract and evidence |
| --- | --- |
| `protocol/src/protocol.rs` | Version and destination-specific voice catalog, optional session override, attachment options and cancellation; `RealtimeModelRouteTests`, `CodexRealtimeAttachment`. |
| `core/src/realtime_conversation.rs` | Inherit thread voice only for eligible transports, distinguish explicit null, legacy AVAS default and reject existing-call session configuration; `RealtimeModelRouteTests`, `RustParityLifecycleTests`. |
| `core/src/client.rs` | Cache TTL/country and incremental continuation, explicit non-final response follow-up within the bounded agent loop; `CodexResponsesIdentityTests`, `CodexResponsesWebSocketTests`, `CodexAgentTests`. |
| `codex-api/src/endpoint/realtime_call.rs` | ChatGPT cove fallback, API adapter default, JSON vs multipart creation; `RealtimeModelRouteTests`, `CodexClient.CreateRealtimeCallAsync`. |
| `codex-api/src/endpoint/realtime_websocket/methods.rs` | Host-authorized fresh attachment headers, bounded transcript/replay handling; `CodexRealtimeAttachment`, `CodexRealtimeTranscriptAccumulator`. |
| `codex-api/src/endpoint/realtime_websocket/protocol.rs` | Optional voice resolution and version-specific defaults; `RealtimeModelRouteTests`. |
| `codex-api/src/common.rs` | Cache TTL, request country, bounded reasoning-removal diagnostics; `CodexObservedUsageTests`. |
| `codex-api/src/endpoint/realtime_websocket/methods_common.rs` | Destination voice selection before session update; `CodexRealtimeProtocol.Session`, `CodexRealtimeGaProtocol.Session`. |
| `core/src/compact_remote_v2_attempt.rs` | Project host-confirmed unavailable file audio before dispatch and preserve exact submitted input; `CodexCompactionTests`, `ThreadCompactionCheckpointTests`. |
| `core/src/compact_remote_v2.rs` | Capture original prefix separately from projected input, preserve metadata/accounting and CAS settlement; `CodexRetainedContextTests`, `ThreadCompactionCheckpointTests`. |
| `protocol/src/models.rs` | Raw optional string IDs and file-backed vs inline audio, preserving source items and opaque checkpoint data; `CodexRetainedContextTests`. |

The updated fingerprint also tracks request_country, turn_input, response_item_id,
Responses SSE parsing, the rejected-file-audio helper and the turn loop. The other 14
originally tracked source files (including device authorization, tools, apply_patch and
frameless wire contracts) were byte-identical across the releases.

Boundaries: the native SDK does not infer authorization for connector observation-body
enrichment or restricted provider access programs from untrusted items. Those require
explicit host/provider contracts. Availability is an immutable host-confirmed snapshot;
automatic provider rejection attribution/retry remains host-owned. Existing secure-routing
and journal identity differences remain visible in the separate Realtime parity matrix.
The source pin is aligned without marking any unverified matrix row passed or relaxing the
stable release gate.

Actual Rust App Server differential acceptance at `71b3e2f4b3eb3ef9ff711e99c7a133400fd90f73`:
[turn lifecycle](https://github.com/tryAGI/Codex/actions/runs/46383836711),
[turn interruption](https://github.com/tryAGI/Codex/actions/runs/46383841279), and
[tool continuation](https://github.com/tryAGI/Codex/actions/runs/46383845064).
All three receipt-producing scenarios passed with the pinned Rust archive in an isolated network
namespace. This is exact-revision interoperability evidence, not live-provider acceptance.
The global parity and stable publication gates remain unchanged.

Notes from the `rust-v0.166.0` review:

- `apply_patch` removed its LF-normalizing update mode and always preserves line endings, so
  `CodexPatch.Update` now defaults to `PreserveLineEndings`; `NormalizeToLf` reproduces older releases.
- The realtime WebSocket gained a transport-only close (a normal close frame without
  `session.close`) for observers of a frontend-owned call: `CodexRealtimeConnection.CloseTransportAsync`.
- Assistant messages may carry the new `partial_answer` phase, and output items gained optional
  `encrypted_content`/`status`; both pass through this library unchanged as raw JSON.
- Token refresh gained an optional diagnostic `refresh_reason` parameter; it is not sent.

The official TypeScript SDK invokes `codex exec`; a literal port would keep the binary dependency.
This library instead implements the relevant network contracts documented by the official Rust source:

- `codex-rs/codex-api/src/endpoint/realtime_call.rs`: ChatGPT JSON SDP/session creation,
  `realtime/calls?intent=quicksilver&architecture=avas`, response Location/call ID.
- `codex-rs/codex-api/src/endpoint/realtime_websocket/methods.rs`: sideband `/v1/live/{call_id}`.
- `methods_frameless_bidi.rs`, `protocol_frameless_bidi.rs`: session, delegation, transcript and
  UTF-8-safe 500-byte context appends.
- `realtime_websocket/methods_common.rs`: `conversation_item_create_message` maps frameless
  conversation text to `session.context.append`, discarding the role. `AppendUserTextAsync` uses this
  V3 route with the speakable channel; it promises no preserved user-item identity, provider
  acknowledgement, reply or physical effect.
- `codex-rs/core/src/realtime_conversation.rs`: `quicksilver=v2`, `gpt-live-1.1-codex` and the V3 lifecycle.
- `codex-rs/protocol/src/protocol.rs`: `RealtimeVoicesList::builtin`; V3 ChatGPT call creation defaults
  to `cove`; direct V3 and V2 adapters default to `marin`.
- `codex-rs/core/src/client.rs`: Responses stream, `store=false`, encrypted reasoning continuation.
- `codex-rs/core/src/compact_remote_v2_attempt.rs` and `compact_remote_v2.rs`: normal Responses with
  `compaction_trigger`, parallel tools and no output schema, exactly one compaction output, terminal
  response ID/usage. Additional output items are ignored, never executed by this client.
- `codex-rs/protocol/src/models.rs`: `compaction`, `compaction_summary` alias and payload-free
  `compaction_trigger`; `context_compaction` is a different item and is not accepted as a checkpoint.
  Function/custom call identity, freeform `input` and the corresponding output types.
- `codex-rs/tools/src/tool_spec.rs` and `responses_api.rs`: function/custom/namespace advertisements;
  `codex-rs/protocol/src/tool_name.rs`: default namespace aliases.
- `codex-rs/login/src/device_code_auth.rs` and `oauth/client.rs`: device authorization and token exchange.
- `codex-rs/apply-patch/src/parser.rs`, `streaming_parser.rs`, `seek_sequence.rs`, `text_file.rs`,
  `file_update.rs`: marker grammar, context indices, fuzzy/EOF lookup and line-ending-preserving
  reconstruction (plus the legacy LF mode of earlier releases). The C# implementation performs pure text operations only; path resolution, filesystem
  effects and process interception are the host's.
- `codex-rs/apply-patch/src/lib.rs`: sequential add/delete/update/move behaviour, including
  overwriting an existing add/move destination. `CodexWorkspacePatch.Plan` evaluates virtual byte
  contents and keeps every original hash/absence precondition. Net atomic planning differs from
  Rust's sequential writes and partial-effect delta.

Source: https://github.com/openai/codex/tree/3d86e43b075adeba2193ec5c22ac92f55afd82e6

OpenAI's source is Apache-2.0. This implementation is independently written from the protocol;
no upstream prompt, product policy or credential is copied. `CodexDeviceAuthorization.OfficialCodexClientId`
is the public OAuth client identifier the open-source Codex CLI ships with, not a secret.

These are internal Codex contracts and may change without notice. Unit tests cover the wire shapes;
a live authenticated run is a separate check.
