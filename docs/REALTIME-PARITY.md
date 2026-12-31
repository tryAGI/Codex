# Independent GPT Live / backing reasoning parity acceptance

Tracking: [meta #25](https://github.com/tryAGI/Codex/issues/25), [inventory #54](https://github.com/tryAGI/Codex/issues/54), [fixtures #49](https://github.com/tryAGI/Codex/issues/49), [upstream drift #24](https://github.com/tryAGI/Codex/issues/24).

Reference: Rust `rust-v0.180.0` / `cc8ab2ea5654c15673ca3095fee461c88429a0c3`. This is the **acceptance target**, independent of the packaged 0.180.0 source review. Source-review alignment does not certify independent matrix rows or live-provider acceptance.

The [0.172.0 inventory and review overlays](https://github.com/tryAGI/Codex/tree/c133cc002a06486602db5bcf75c2058201867540/docs)
remain available with their original receipts. The new inventory starts with pending
decisions. Existing scenario and typed contract references are navigation aids only.
A pass requires new evidence bound to the 0.180.0 revision.

The [0.179.0 matrices](https://github.com/tryAGI/Codex/tree/0e44515e7c9310247e03873d6de9a18c48aa4a1b/docs) remain available for comparison. No runtime passes were carried forward.

A second scan of the 102 pinned sources found 778 distinct named Rust tests. Four had comments between the test attribute and function, including one ignored manual compaction case counted as skipped. The expanded inventory adds those four tests, 24 source-scoped wire literals and 150 transport function candidates. Repeated function names within one transport file use occurrence suffixes within the pin. No new row inherits a pass. The resulting 1,862 candidates include 45 explicitly excluded declarations. Test parameter combinations are grouped by Rust function name.

## Reproduce

```sh
python3 scripts/realtime-parity.py check
python3 scripts/realtime-parity.py self-test
python3 scripts/realtime-parity.py report
python3 scripts/realtime-parity.py gate
dotnet test src/tests/tryAGI.Codex.Tests/tryAGI.Codex.Tests.csproj --filter FullyQualifiedName~RustParityFixtureTests
```

Use the machine-wide build admission wrapper on a shared Advantage host. The checker and report require no credentials or network. Only `refresh` fetches the pinned public Rust tree and source files. The generator records SHA-256 for each source and stable row IDs with source-line links. Use `review` after editing `realtime-parity-reviews.json`. Keep source review (#24) separate from this revision-bound acceptance gate.

## What is counted

- Wire: distinct source-scoped literal messages, types and fields, then individually reviewed schema/configuration scenarios.
- Behavior: Rust test and function candidates and explicitly mapped state-transition scenarios.
- Live: direct WebSocket, ChatGPT WebRTC sideband and API WebRTC sideband; connect, delegation/real tool loop, follow-up, interruption, reconnect, reasoning-initiated speech and shutdown are separate required scenarios. An unavailable route remains unverified until an upstream-supported N/A rationale is reviewed.
- Candidate extraction is deliberately over-inclusive. It is lexical, not a Rust AST or proof of exhaustive semantics. Review every applicable row, add omitted dynamic/generated messages, configuration values, error cases and state transitions, and justify unrelated tests/functions as N/A. Multiple source references to one behavior are not independent passed E2E scenarios. The current denominator is provisional until `inventoryReviewed` is true and no applicability is pending. The initial 0.180.0 scope review compared 1,684 IDs against 0.172.0. The 69 new IDs include legacy voice configuration, gateway authentication, upload backpressure, Responses continuation, usage, MCP content and compaction. They remain in scope, as do shared backing-thread dependencies. Only the separately justified fuzzy-search and memory-summarization contracts are excluded here. The matrix retains applicability across same-pin refreshes. This classification carries no test results across pins and does not establish semantic completeness. Keep `inventoryReviewed` false until the independent completeness review.
- Candidate C# paths are navigation hints only. Add exact implementation and test references before accepting a row. Source review, a mock result, an unverified test, a skipped test and an actual live result are distinct. A pass requires a reviewed applicable row, exact C# revision and a recorded matching test receipt. A live row must use live evidence and explicitly distinguish received audio from actual playback.
- The release gate fails while any applicable row is not passed, applicability is pending, an evidence record is invalid, the inventory is not independently reviewed, or a lane has no applicable rows.

The fixture bundle `src/tests/tryAGI.Codex.Tests/Fixtures/RustRealtimeParity.v1.json` uses only synthetic data from pinned Rust test assertions. The fake socket replays JSON messages through the C# connection and compares event ordering, raw payloads and explicitly projected semantics. Fake HTTP compares selected Rust request assertions and replays SSE output. The V1 reference raw trace remains unchanged; a separate valid PCM16 fixture covers typed audio, input transcripts and the legacy handoff. V2 handoff/noop fixtures and exact outbound request sequences for V1/V2/V3 include standalone context and transport-close semantics. The prior V2 typed input delta divergence (#31) must be re-tested on a clean revision. The fake socket does not verify DNS, TLS, actual WebSocket handshake, WebRTC negotiation, provider behavior or playback. No model wording, timestamps or private production data are golden fixtures.

## Revision-bound offline evidence

```sh
python3 -B scripts/realtime_parity_evidence.py self-test
python3 -B scripts/realtime_parity_evidence.py run --host-admission --output /tmp/realtime-parity-offline-receipt.json
```

Omit `--host-admission` only on a standalone CI runner not sharing the owner's build queue. The runner selects only explicitly reviewed credential-free test classes. It refuses dirty build inputs before testing, parses the completed TRX, and records exact xUnit case display names/outcomes, the TRX digest, the Git commit and the source-tree fingerprint. A compile failure creates no receipt. A failed test run or a change in build inputs during testing can create a diagnostic receipt, but cannot certify rows; the latter is explicitly marked `acceptanceEligible: false`. The independent lifecycle suite uses the native session controller and in-memory transport/storage, including a two-session no-observer case; it is not provider E2E evidence.

The offline suite also includes `SegmentedThreadStorageTests` (#143), using in-memory root CAS and immutable-page fixtures for manifest integrity, concurrent writes, lost receipts, selective replay and persistent projection recovery. This evidence does not establish production storage activation, bounded authoritative writes or removal of the full-document limit.

Review the generated receipt before checking it in under `docs/realtime-parity-evidence/`. After independently reviewing an applicable row and its exact C# assertions, record its evidence explicitly:

```sh
python3 -B scripts/realtime-parity.py accept --receipt docs/realtime-parity-evidence/receipt.json --row 'scenario:reviewed-id' --dry-run
# Repeat without --dry-run only after checking the reviewed mapping.
```

The acceptance command does not auto-select rows. It validates the tested commit, source fingerprint, mapped symbols and exact passed cases before updating the overlay and generated matrix. Truncated xUnit theory names can collide; such cases retain their distinct TRX test IDs and cannot be accepted through an ambiguous name-only mapping. Method-wide mappings still require every case. In the row review, use `status: passed` only with exact implementation and test references and evidence containing `lane: offline`, `outcome: passed`, `csharpCommit`, `receipt` (repo-relative path), `receiptSha256` and `cases` (the exact passed xUnit display names). Method-wide mappings require all its discovered theory cases; use a complete xUnit display name when mapping just one case. No skipped or failed case counts. The checker verifies the receipt digest and its source fingerprint against the claimed Git revision. The report marks accepted evidence stale if build inputs change; dirty source also prevents release. CI must fetch history for this validation. Live rows remain closed to offline receipts and fail closed until the separate native live evidence verifier is implemented.

### Revalidate existing reviewed mappings without starting over

```sh
python3 -B scripts/realtime-parity.py rebind --receipt docs/realtime-parity-evidence/receipt.json --dry-run
```

Rebind considers only previously accepted, now-stale offline rows. It requires a fresh receipt matching the clean checkout's complete source fingerprint and uses the existing exact-case acceptance checks. For each row it compares the mapped implementation and test paths against its previously tested revision. Unchanged paths may be revalidated together; changed paths or a non-ancestor revision require explicit source re-review and a separate `--row '<id>'` for each confirmed mapping. The dry run lists the rows that still need review. Repeat without `--dry-run` to persist the verified mappings and regenerated matrix. This never certifies new rows, live scenarios, skipped tests or an unrelated source revision, and does not weaken the release gate.

## Release and live safety

The parity report workflow checks matrix consistency, executes the credential-free conformance suite and records JSON report/receipt artifacts. Basic SDK integration is supported by the versioned package artifact from successful main CI, including a clean-package consumer smoke check. The artifact is not full Rust/provider parity certification. The owner approved a separate prerelease publication lane on 2026-11-29: `workflow_dispatch` with `publish_preview: true`, or main pushes with `NUGET_PREVIEW_RELEASES=true`. This lane requires successful CI, trusted-publishing policy verification, and the exact smoke-tested prerelease package identity and SHA-256. Stable publication still requires combined parity readiness and `NUGET_RELEASES=true`; leave that switch false until the full acceptance/release decision. An ordinary green build or published preview is not final parity acceptance.

Do not perform live tests automatically in this workflow. Run the opt-in native direct and WebRTC tests only after offline acceptance, using the specifically authorized provider/credential domain, bounded call count and usage budget. Store sanitized correlated test evidence, not credentials, raw customer media or arbitrary model text. A received PCM frame is not proof of playback. Preserve #25 open until all applicable scenarios, CI, provenance and the actual NuGet package are verified.

### Credential-free WebRTC media preflight (#52)

The test media peer uses the same owned packages as Advantage: `tryAGI.WebRTC` 0.2.10-dev.66 (ICE/DTLS/SRTP/Opus RTP/SCTP) and `tryAGI.OpusSharp` 1.0.2 (libopus PCM encoding/decoding). They are pinned test dependencies, not a mandatory runtime dependency of the signaling SDK. No browser, Codex executable, provider credentials or external signaling is used by the local test.

```sh
host-build-admission -- dotnet test src/tests/tryAGI.Codex.Tests/tryAGI.Codex.Tests.csproj --filter 'Category=OfflineWebRtcMedia'
```

Two native peers on loopback exchange SDP, establish an authenticated media connection and open the event data channel. This suite covers both concurrent and peer-initiated graceful shutdown. Run it explicitly with the filter above and in full CI; enrollment in the dedicated offline receipt runner awaits the control-side class approval transition (HavenDV/Advantage#1416). They send separately encoded synthetic PCM tones in both directions. The test requires actual authenticated Opus RTP bytes and non-silent PCM decoded by libopus, with no synthetic PLC/FEC output. The local probe does not play audio. Private and special-use provider ICE destinations are refused; local test peers accept loopback only.

### WebRTC sideband probe (#52)

The separate opt-in `Category=LiveRealtimeWebRtcParity` uses the same bounded native reasoning/tool/host-speech probe as the direct route. The native tryAGI media peer owns transport and codec state; C# SDK owns the single ChatGPT OAuth call creation and sideband attachment. Audio is sent exclusively through RTP, with the data-channel input drained without a second reasoning dispatcher. The probe detaches/reattaches the same call between turns, verifies the new attachment fence and continued media, then admits one durable end and closes the media peer. It records actual RTP and non-silent decoded PCM counts by stage, not audible playback. It does not claim unclean-loss reconnect or interruption. The shared diagnostic inspector verifies the exact route-specific TRX, authenticated RTP/Opus counters, actual non-silent decoded PCM, original/successor attachment identities and the same hashed call ID. It does not issue a live acceptance receipt or prove physical playback or unclean recovery.

If signaling returns a known call ID but local registration or media setup fails before any normal attachment attempt, the probe admits at most one compensation against that exact call under the same ChatGPT account. It never retries call creation or replays an ambiguous attach/end. Failure-only traces distinguish a completed close write from an unconfirmed outcome; neither is proof of remote hangup. The normal durable controller owns closure after attachment admission.

After the local media preflight and required offline acceptance, use the same explicit revision, two clips, reasoning model, separate fresh private trace/results and short-lived ChatGPT OAuth prerequisites described below. Supply `CODEX_NATIVE_WEBRTC_LOCAL_IP` with the chosen active non-loopback IPv4 interface. Only explicit authenticated signaling and its admitted public ICE destinations are used; no automatic STUN/TURN or credential fallback. Select only this test with `CODEX_NATIVE_WEBRTC_LIVE=1` and `--filter 'Category=LiveRealtimeWebRtcParity'`. Never retry a failed signaling POST automatically.

### Live Decisions extension (separate from pinned Rust parity)

`CodexRealtimeEvent.Decision` projects only explicitly V3, completed, correlated choice receipts. A host can supply an immutable `CodexLiveDecisionPolicy` for an observed input-transcript trigger ID, the exact enrolled questions and a complete mapping of routing choices to Reasoning, Speech or None. The host supplies the actual observed source event and the completed decision to `CodexRealtimeCoordinator.AdmitLiveDecisionAsync`. It requires the same current connection feedback generation, an exact source ID/type and trigger ID, and a complete configured answer set. It commits the selected route and source/answer digests through the existing thread CAS before returning a fresh admission. Duplicates, conflicting receipts, retired attachments, ambiguous commits and exhausted journal capacity cannot authorize replay. It never fabricates a provider delegation, dispatches tools or automatically starts an additional model request. None is recorded without effects. Upgrade all readers/writers before enrolling this optional receipt field; old snapshots without it remain readable.

This is a host-directed routing admission primitive. Actual provider trigger availability, delegation-mode response shape, completed-utterance correlation and execution of the selected native reasoning/speech route remain separate acceptance requirements. A synthetic receipt or successful serialization is not provider support evidence. Do not route every partial transcript decision as a new reasoning turn.

### Scoped tools on subscribed Realtime V3 (#168)

The [versioned protocol investigation](https://github.com/tryAGI/Codex/issues/168)
distinguishes the frameless client delegation protocol from the public Realtime
GA and Responses contracts. A successful raw event write is not evidence of
provider admission, argument production, or result awareness.

| Capability | Subscribed V3 WebRTC | Public Realtime GA V2 | Responses |
| --- | --- | --- | --- |
| Dynamic tool declarations | Tested native declaration shapes rejected; no supported scoped tool API | Session tools and response-level tools/tool choice | Request tools and supported `additional_tools` history items |
| Arguments | Client delegation text, not a typed function-call guarantee | Structured function-call arguments | Structured function-call arguments |
| Insert executed call into history | Tested function-call item rejected | Conversation items and function-call output wire contract | Function-call and correlated output items |
| Correlated result | Text context append using the delegation item ID | Function-call output using call ID | Function-call output using call ID |
| Scope expiry | Not established for arbitrary tools | Response overrides apply to the response; session tools are separate | Do not assume automatic expiry of history declarations |

The V2/Responses columns describe their distinct public wire contracts, not
an assertion of native V3 support or a new SDK parity acceptance. See the
[Realtime tools guide](https://developers.openai.com/api/docs/guides/realtime-mcp)
and [Responses prefix guidance](https://developers.openai.com/api/docs/guides/keep-prefix-unchanged).
The pinned frameless adapter only encodes text context and reads client
delegation text; see the upstream and SDK source references in #168.
Native V3 declarations and arbitrary structured tool calls must not be
advertised on the basis of `SendEventAsync` or successful transport writes.

On 2026-11-29 the owner-authorized [isolated subscribed WebRTC matrix](https://github.com/tryAGI/Codex/issues/168#issuecomment-7256137622)
ran through the normal Advantage backend subscription route. Source
`eee8faff916ef8a98453f75a4ba6a03358c35b81` was verified in serving image
`b93d1da381dae340b0c37362a94df753a19df5f3`. Requested model:
`gpt-live-1.1-codex`; the provider did not echo model identity.

| Tested shape | Observed provider result | Schema write (ms) |
| --- | --- | ---: |
| Baseline | Assistant turn confirmed; 22,560 decoded non-silent samples | — |
| `response.create` with response tools | `unknown_parameter: response` | 17.6194 |
| `session.context.append` with additional_tools | `missing_required_parameter` (parameter unreported) | 0.1399 |
| `conversation.item.create` with additional_tools | `invalid_value: type` | 0.1283 |
| Post-start `session.update` with initial_items | `unknown_parameter: session.initial_items` | 0.1004 |
| Insert executed function_call into history | `invalid_value: type`; output not sent | 0.5506 |
| Text schema in commentary, client delegation | Delegation received; strict schema/nonce validation failed | 5.0945 |

The seven isolated sessions confirmed establishment in 2.267–2.521 seconds;
all close writes completed. The text delegation was observed 6.104 seconds
after its scenario began, including the schema observation window and
synthetic audio input. No valid arguments were admitted, so no synthetic
result was submitted and result awareness or expiry could be measured.
Transport writes are not schema acknowledgements or inference latency.
These exact negative results do not prove that every conceivable provider
extension or a startup initial_items declaration is impossible.

The [follow-up structured delegation matrix](https://github.com/tryAGI/Codex/issues/168#issuecomment-7258511900)
ran on the verified serving image `9790af5d568714f4794576936230581309a9d4d9`
at 15:56–15:57 UTC on the same date. A separate baseline passed (21,600
decoded non-silent samples). All four client-delegation variants returned the
same 35-character synthetic user transcript: not JSON, exact normalized
input match, no independently generated schema nonce.

| Schema delivery | Schema write (ms) | Delegation observed (ms from scoped stage start) |
| --- | ---: | ---: |
| Original commentary | 4.0085 | 5861.4541 |
| Compact commentary in one text frame | 0.5901 | 5520.1155 |
| Speakable context | 0.1561 | 6726.2462 |
| Startup instructions (control, not dynamic scope) | — | 5060.4111 |

All five sessions established (2.287–2.680 seconds); all close writes
completed without event overflow or outer transport failure. The provider
again did not echo the requested model identity. None yielded typed
arguments; no result was submitted and result awareness/expiry were not
exercised. Observed call timing includes the observation window and
synthetic audio, not isolated model inference. The four tested delivery
methods provide no verified structured fallback. Keep client delegation
as text, not a function-call API. Direct host execution is possible only
when independently available arguments are complete and schema-validated
under the usual admission and consent rules; otherwise retain the
existing reasoning path. No additional model request is necessary merely
to repeat the schema.

Reproduce the host-side matrix only on the already-authorized subscription
backend with the owner's explicit approval and bounded synthetic input:

```sh
python3 -B scripts/codex-scoped-tools-probe.py --confirm-live --scenario all
# Run only the baseline and structured delegation variants:
python3 -B scripts/codex-scoped-tools-probe.py --confirm-live --scenario fallback
```

This runner lives in HavenDV/Advantage, not in this SDK. It does not read or
export OAuth credentials, call a real tool, use the owner's microphone,
attach to an active voice call, or fall back to API-key billing. Keep the
standard client-delegation/backing-reasoning path for strict arbitrary
arguments unless a host has separately obtained and validated the complete
arguments. Treat text schemas as experimental: a delegation is not a native
function call, unvalidated text must not authorize execution, and the host
must enforce schema, identity, one-shot scope, consent and duplicate/stale
receipt rejection.

### Private single-login native runner (#51/#52)

### Route selection and evidence

The runner prepares one immutable set of clips and binaries per execution directory.
Each mode requires its own authorization. The following modes describe intended
coverage. Their presence in the runner supplies no live evidence.

| Prepare route | Media credentials | Additional constraints |
| --- | --- | --- |
| direct | ChatGPT OAuth | Direct V3 WebSocket |
| webrtc | ChatGPT OAuth | One subscription offer and same-call sideband reattachment |
| both | ChatGPT OAuth | Only direct and subscription WebRTC, in that order |
| direct-interrupt | ChatGPT OAuth | Additional standalone speech and a fourth backing turn within the five-request ceiling |
| api-webrtc | Separate short-lived API key | One billed media offer, explicit media approval, subscription reasoning |

For direct-interrupt, the probe takes the first complete 20 ms block with at least
48 PCM16 samples of absolute magnitude 512 or greater from the follow-up fixture.
During a live standalone utterance it must receive non-silent PCM before turn
completion, flush the local buffer, reject a previous writer, and submit that block
and the remainder of the clip. The fourth turn must retain the phrase, produce a
fresh delegation and return audio. This diagnostic measures SDK buffer interruption.
Physical playback and provider cancellation require independent observations.

For api-webrtc, the run command additionally requires the --confirm-api-media flag
after separate authorization and budget reservation. Enter the media credential
only at the private terminal prompt. Reasoning uses the independent ChatGPT login.
The runner never substitutes credentials or retries an offer. The 90-second
deadline bounds the active probe. It cannot establish a provider billing cap or
prove remote termination after a lost receipt. Reconcile uncertain calls before
authorizing another attempt.

On the selected macOS development host, prepare one owner-only output directory outside the checkout. The runner checks clean immutable source, creates synthetic PCM locally (Samantha through `say` and `afconvert`, or two explicit raw PCM files), builds both the native test and the existing credential-only sample through host admission, executes the local native media and guard tests and hashes the actual release assemblies/dependencies. On a registered workspace slot, pass `--build-artifacts` with its exact host-admitted cache/artifacts path. Only the compiled runtime directories are copied into the private envelope and both source and copied hashes are checked. No credentials or provider requests are used during preparation.

```sh
python3 -B scripts/run-native-realtime-probe.py prepare --route both --model <supported-model> --local-ip <selected-local-ipv4> --output <new-private-directory>
```

After offline acceptance is complete and the owner has authorized the exact route(s) and bounded reasoning-request budget, run interactively on the same host:

```sh
python3 -B scripts/run-native-realtime-probe.py run --output <prepared-private-directory> --confirm-live
```

The runner checks current offline parity, source, artifact hashes and exact preflight TRX **before** OAuth. The existing sample displays its one-time device login locally and stores only short-lived credentials in a temporary owner-only directory; those files are removed before the test launch. Each requested route is attempted at most once with an exact test-case filter and the same prepared assembly; no new build or paid fallback is allowed after login. Failure stops subsequent routes. The exclusive attempt marker prevents a replay from that preparation. Raw test logs/TRX remain private; diagnostic JSON reports sanitized provider evidence and binary hash, not independent attestation or complete live acceptance. Do not upload credentials, raw logs or private traces to CI. A new attempt requires a new preparation and explicit authorization.

### Direct WebSocket probe (#51)

The compiled opt-in test **NativeRealtimeLiveAcceptanceTests.DirectAudioDelegationToolFollowupAndHostInitiatedSpeech** uses the public direct WebSocket factory, an account-bound native thread/coordinator, one local effect-free tool and the native thread RPC. It has its own xUnit category, LiveRealtimeParity; the existing Category=Live workflow and the credential-free parity runner do not select it.

Prepare two short, synthetic spoken prompts with an approved local media source:

1. "Ask the backing agent for the verification phrase."
2. "Ask the backing agent to repeat the same verification phrase from the previous turn."

Convert each recording locally to raw little-endian signed PCM16, 24 kHz, mono, at most eight seconds. For example, use `ffmpeg -i first.wav -f s16le -ac 1 -ar 24000 first.pcm`. Do not use customer recordings or a WAV container as the PCM input.

Only after offline acceptance and separate authorization of the exact route and its cost limits, supply the existing short-lived ChatGPT credentials privately as CODEX_ACCESS_TOKEN and CODEX_ACCOUNT_ID; do not print them, use shell literals containing them, or commit them. Set an explicit supported CODEX_MODEL. Set CODEX_NATIVE_REALTIME_PCM_FIRST and CODEX_NATIVE_REALTIME_PCM_FOLLOWUP to the prepared input files and CODEX_NATIVE_REALTIME_TRACE to a fresh, private output path. Set CODEX_NATIVE_REALTIME_RESULTS to a fresh private results directory. The test will not overwrite a trace.

The manual runner command (on the shared development host) is:

```sh
export CODEX_NATIVE_REALTIME_REVISION="$(git rev-parse HEAD)"
# Set the separate opt-in only after the offline gate and provider budget authorization.
CODEX_NATIVE_REALTIME_LIVE=1 host-build-admission -- dotnet test src/tests/tryAGI.Codex.Tests/tryAGI.Codex.Tests.csproj --filter 'Category=LiveRealtimeParity' --results-directory "$CODEX_NATIVE_REALTIME_RESULTS" --logger 'trx;LogFileName=probe.trx'
```

The probe limits execution to one direct session, two paced input clips, five admitted reasoning requests, one tool invocation, 90 seconds of active test time and bounded cleanup. These are dispatch/time bounds, **not** a provider-enforced monetary or token/credit cap. Do not run if a strict provider-side usage ceiling is required and not separately enforced. There is no automatic credential fallback or new-session retry. The backing reasoning transport in this probe is SSE; Responses WebSocket acceptance is a separate test. The two delegated turns must share one stored thread; the tool returns a randomized phrase, the backing reasoning output and assistant transcript must contain that phrase, and provider PCM must actually be received. A third, host-triggered ordinary reasoning turn must produce standalone speech without any new voice input or delegation. This is not evidence of autonomous event delivery by another application.

The sanitized trace contains hashed provider session/delegation/request/response IDs, local thread and turn IDs, input digests, actual observed PCM counts, explicit reported usage (or null), and cleanup state. It excludes raw credentials, audio, arbitrary transcripts and model text. The process-local CAS test journal is not production crash-recovery storage. The trace deliberately marks interruption and reconnect as not-run and does not claim audio playback. A declared revision in a trace is not sufficient certification: retain the exact successful test artifact, verify the immutable source and review the actual coverage. Inspect a completed trace and its exact single-case TRX without contacting any provider:

```sh
python3 -B scripts/realtime_parity_live_probe.py inspect \
  --trace "$CODEX_NATIVE_REALTIME_TRACE" \
  --trx "$CODEX_NATIVE_REALTIME_RESULTS/probe.trx" \
  --commit "$CODEX_NATIVE_REALTIME_REVISION"
```

The diagnostic inspector rejects unknown or duplicate fields, incomplete stages, reused turn/delegation/request identities, inconsistent request accounting, invalid PCM sizes, missing terminal phrase evidence, and failed/skipped/mixed TRX cases. It preserves absent token counters as unknown and reports missing provider response correlation separately. Its declared source fingerprint verifies only that the named Git commit exists; it is not proof of which binary was executed. The inspector never issues an acceptance receipt, never upgrades PCM receipt to playback, and never claims that authorization or a provider cost ceiling was verified. The live gate remains fail-closed until an independently reviewed execution envelope and all required route/scenario evidence are available.
