# Direct voice with native reasoning

NativeVoice.RunAsync is a host integration example. The command-line sample never opens a microphone or starts a call automatically.

1. Obtain microphone consent and authorize the voice session. Supply an account-bound subscription client and a durable journal for that same account. Construct the agent and RPC host over the same journal. Enforce request limits and tool permissions independently of the model.
2. Persist a unique session ID, owner and end operation ID before calling the sample. Select a permitted reasoning model and provide voice instructions that allow delegation. No particular GPT Live model is inferred from the route.
3. Supply a cancellation-aware stream of paced 24 kHz mono PCM16 little-endian frames, typically 960 bytes every 20 ms. Keep it open until playback finishes or the user hangs up. The event callback receives session identity, transcript, delegation and audio events. Route audio to a bounded player. Keep credentials, provider payloads and private audio out of logs.
4. On an uncertain attach or close, inspect the durable session and the recorded operation before recovery. Never blindly replay the turn, a tool effect or a call. Release the host-owned devices and RPC resources separately.

WebRTC hosts own SDP negotiation and media playback. Use CreateRealtimeCallAsync once, persist its call ID, then use CreateRealtimeSessionController for sideband feedback. Disable DirectAudio and send microphone frames only over the media track. Detaching the sideband does not end the call. Coordinate final provider closure with media shutdown.

See [the realtime matrix](../../docs/REALTIME-PARITY.md) for the pinned upstream inventory. This sample provides no live acceptance evidence.

## WebRTC subscription call

[NativeWebRtcVoice.RunAsync](NativeWebRtcVoice.cs) takes ownership of one host media peer. Its offer must include the negotiated audio track. Apply the provider answer once, wait for ICE and DTLS, and keep the microphone muted until RunMediaAsync. That method owns paced media, decoded output and cancellation. Complete it on local hangup. DisposeAsync must release tracks and the peer even after a failed negotiation. Playback requires an actual output device receipt. Receiving packets alone establishes no playback.

Reserve the session and close operation before obtaining the offer. Persist the provider call ID in protected storage through saveCallId. Use a subscription client for the same account as the thread. The SDK checks the signaling credential and the sideband credential independently. Give the agent only the authorized tools for the voice turn. The caller retains the RPC host, thread store and subscription client.

If the creation POST has an uncertain outcome, reconcile it before starting another call. If registration fails after signaling, inspect the exact call ID and thread session. A detached session can be reattached to the same call after ownership checks. A pending end operation requires reconciliation with the same operation ID. A completed close write alone does not establish a remote hangup. Keep SDP, call IDs, transcripts and tokens out of diagnostics.

## Native App Server integration

Install one factory on the RPC host before accepting requests. Both factories require a CodexThreadAgent bound to the same journal. Keep the admission callback in trusted host code. Reject a request unless the thread, client, requested media, voice model, startup context and reasoning tools are authorized. For an existing call, verify its ownership independently of the supplied call ID.

| Factory | Media route | Required client |
| --- | --- | --- |
| EnableSubscriptionRealtime | Direct WebSocket, WebRTC offer, or existing call | ChatGPT subscription client for the journal account |
| EnableApiWebRtc | WebRTC offer or existing API call | Explicit ForRealtimeApi client with a separate media reservation |

Return a CodexNativeVoiceGrant only after recording the operation. Honor a supplied realtimeSessionId exactly, or allocate a fresh ID. Persist a unique end operation and owner. Keep the grant cancellation source alive beyond the start request. Supply an account-bound reasoning resolver, authorized tool callback, and a protected RecordProviderCall callback for newly created calls. The latter must persist the provider ID before returning. Set ApiMediaBudgetReserved only for the explicitly billed route. Do not retry a failed subscription request with an API key.

The remote peer handles the SDP answer and owns capture, playback and local interruption. The controller carries feedback and reasoning. Never mirror microphone audio onto the control socket for a WebRTC call. A client attaching to an existing call can detach without hanging up the owner. Stop the session explicitly on revocation, stop peer media, and reconcile any unconfirmed end operation before allowing another session. If the grant has expired and no sideband is held, a fresh grant is required to reconnect.

UseLegacyHistory is a host compatibility choice for V1 and V2. In that mode the RPC flushTranscriptTailOnSessionEnd flag controls legacy carryover. V3 and canonical history preserve the transcript tail independently of that flag.

## Native V3 media

For an explicitly authorized subscription session, set the grant's Video property to a
fresh CodexRealtimeVideoHandoff constructed with the reserved logical session ID.
Use native handoff management and resolve backing reasoning to gpt-6.3-astra.
The host owns camera consent, sample selection and encoding. Acquire a writer with
GetNativeWriter(sessionId) before encoding each sample. Skip capture when it returns
null. Pass a JPEG or PNG of at most 192 KiB to writer.TryCapture after encoding.
A false result discards work from a previous attachment. Dispose the track on
withdrawal and cancel the grant to stop in-flight work. Already transmitted data
cannot be recalled.

At delegation receipt the coordinator takes up to three recent frames in capture
order. Samples expire after ten seconds and are eligible only for the corresponding
Astra request. A duplicate or ambiguous question, a missing match after compaction,
a different model or a retired track can result in text-only input. The native journal
records the contextual question without the frame bytes. An image attached to a
reasoning request does not establish that the WebRTC provider decoded any video.

For direct PCM, bind a CodexRealtimePlayback through the grant's Playback property.
Use the same instance for local speech detection and device output. Call SpeechStarted
immediately on local speech onset. The device callback must stop and flush submitted
audio synchronously. Resume with BeginResponse only after confirming a new assistant
response. V3 output_audio.delta alone does not establish a response boundary.
For WebRTC, route decoded audio through the host media peer.
