# tryAGI.Codex

[![Nuget package](https://img.shields.io/nuget/vpre/tryAGI.Codex)](https://www.nuget.org/packages/tryAGI.Codex/)
[![dotnet](https://github.com/tryAGI/Codex/actions/workflows/dotnet.yml/badge.svg?branch=main)](https://github.com/tryAGI/Codex/actions/workflows/dotnet.yml)
[![License: MIT](https://img.shields.io/github/license/tryAGI/Codex)](https://github.com/tryAGI/Codex/blob/main/LICENSE)
[![Discord](https://img.shields.io/discord/1115206893015662663?label=Discord&logo=discord&logoColor=white&color=d82679)](https://discord.gg/Ca2xhfBf3v)

A native C# client for the OpenAI Codex protocols, signed in with a ChatGPT account.

**It runs the Codex protocol in-process.** No `codex` executable, App Server process, Node.js or
remote worker is needed: the library speaks the same network contracts the official Rust client
uses. If you already run Codex, an optional `CodexAppServerClient` drives an installed
`codex app-server` over JSON-RPC too.

> **Preview.** These are internal Codex contracts and they change between Codex releases. The
> package is `0.x` and its API may change. See [Protocol versions](#protocol-versions).

### Features

- **Sign-in** — ChatGPT device authorization and token refresh (`CodexDeviceAuthorization`).
  The library never reads or copies another client's credential store.
- **Agent loop** — Codex Responses streaming with caller-defined function and freeform (custom)
  tools, encrypted-reasoning continuation and bounded tool concurrency (`CodexAgent`).
- **Threads** — durable thread/turn state, compaction checkpoints and a native implementation of
  the App Server thread/turn RPC surface (`CodexThreadStore`, `CodexThreadAgent`, `CodexThreadRpc`).
- **Realtime voice** — Codex realtime V3 calls (WebRTC SDP + sideband WebSocket) and a direct
  audio WebSocket session; the GA realtime protocol is also supported (`CodexClient`,
  `CodexRealtimeConnection`).
- **Patches** — the Codex `apply_patch` grammar (streaming parser, fuzzy context lookup) and a
  whole-workspace plan with byte-hash preconditions (`CodexPatch`, `CodexWorkspacePatch`).
  These are pure text operations; nothing is written to disk.
- **File system protocol** — the App Server `fs/*` methods with an explicitly bound root.
- **Usage** — account rate-limit windows, credits and per-request usage observation.
- **App Server client** — JSON-RPC over stdio, the Unix-socket proxy or WebSocket
  (`CodexAppServerClient`).
- **Trimming and NativeAOT** — no reflection-based serialization; every push publishes a probe
  with NativeAOT, failing on any trim or AOT warning, and runs it.

The host stays in charge: you define the tools, approvals, credential storage, reconnection and
persistence. There is no built-in shell, browsing, sandboxing or fallback to paid API-key inference.

## Installation

Install the published prerelease from NuGet.org:

```bash
dotnet add package tryAGI.Codex --prerelease
```

For reproducible builds, pin an exact published version. For an unpublished revision, the
`nuget-packages-Linux` artifact from a successful [CI run](https://github.com/tryAGI/Codex/actions/workflows/dotnet.yml)
is available as a local feed. The preview publisher uses the same exact package tested by the
credential-free offline consumer. Preview versions do not certify full Rust/provider parity;
stable publication remains subject to the combined parity gate.

Requires .NET 10. No dependencies: Codex `config.toml` layers are read by a small built-in TOML 1.0
parser (dates and times, which have no JSON form, are rejected).

## Quick start

### Sign in

```csharp
using tryAGI.Codex;

using var authorization = new CodexDeviceAuthorization();
var code = await authorization.BeginAsync();
Console.WriteLine($"Open {code.VerificationUri} and enter {code.UserCode}");

CodexOAuthTokens? tokens = null;
while (tokens is null)
{
    await Task.Delay(code.PollInterval);
    tokens = await authorization.PollAsync(code);
}

// Persist tokens securely; refresh before ExpiresAt:
// tokens = await authorization.RefreshAsync(tokens, CodexRefreshReason.ProactiveExpiry);
```

A host that must survive process replacement can call `authorization.ExportCheckpoint(code)` and
persist the result with authenticated encryption, then pass the decrypted value to a fresh client's
`RestoreCheckpoint(checkpoint)` before resuming `PollAsync`. The checkpoint contains the private
device handle: never log it or expose it through a UI/API. Keep the original expiry, honor
`PollInterval`, serialize polls across replicas, and delete the checkpoint after completion.
Restore validates the schema, client binding, size and expiry without contacting the issuer;
ordinary JSON serialization and `ToString()` still omit the private handle.

`CodexClient` asks an `ICodexCredentialProvider` for credentials before every request, so your
provider is where refresh and secure storage live:

```csharp
sealed class TokenStore(CodexOAuthTokens tokens) : ICodexCredentialProvider
{
    public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(tokens.Credentials);
}

using var client = new CodexClient(new TokenStore(tokens));
```

### Run a turn and stream events

```csharp
using System.Text.Json;

var agent = new CodexAgent(client);
var options = new CodexResponseOptions("gpt-6.1-sol", "You are a concise assistant.")
{
    Tools = [JsonDocument.Parse("""
        {"type":"function","name":"utc_now","description":"Returns the current UTC time.",
         "parameters":{"type":"object","properties":{},"additionalProperties":false},"strict":true}
        """).RootElement],
};
var history = new[]
{
    JsonDocument.Parse("""{"type":"message","role":"user","content":[{"type":"input_text","text":"What time is it in UTC?"}]}""").RootElement,
};

var result = await agent.RunAsync(
    options,
    history,
    execute: (call, ct) => Task.FromResult(DateTimeOffset.UtcNow.ToString("O")),
    observe: e =>
    {
        if (e.Type == "response.output_text.delta")
            Console.Write(e.Payload.GetProperty("delta").GetString());
    });

// result.History holds every output item, including encrypted reasoning:
// pass it back as the next turn's history.
```

Use a model your ChatGPT plan offers. For lower-level control, `client.StreamResponseAsync(...)`
yields every raw Responses event of a single request.

### When the plan's allowance runs out

An exhausted ChatGPT allowance is a normal state that clears by itself, so it surfaces as
`CodexUsageLimitException` (a `CodexProtocolException`) rather than an error to retry with backoff:

```csharp
while (true)
{
    try { result = await agent.RunAsync(options, history, execute); break; }
    catch (CodexUsageLimitException limit)
    {
        // ResetsAt is a hint: the delay is clamped to 1–15 minutes, so an early return is noticed
        // and a past or missing reset time never turns into a tight loop.
        await Task.Delay(limit.GetRecheckDelay(DateTimeOffset.UtcNow), cancellationToken);
    }
}
```

Through an installed App Server the same state arrives as a turn error;
`CodexUsageLimitException.IsAppServerUsageLimit(turnError)` recognizes it without string matching.

### Start a thread

`CodexThreadStore` keeps thread documents behind an `ICodexThreadStorage` you implement (a database,
files, …). `CodexThreadAgent` runs a turn against a stored thread with optimistic revisions, and
`CodexThreadRpc` serves the App Server thread/turn methods (`thread/start`, `turn/start`,
`turn/interrupt`, …) on top of them, so an App Server client can talk to your host without a
Codex process.

### Realtime session

```csharp
var session = new CodexRealtimeSessionOptions("You are a helpful voice assistant.");

// Direct audio WebSocket: you supply PCM16 input and play the output.
await using var realtime = await client.ConnectRealtimeWebSocketAsync(session);
await realtime.AppendUserTextAsync("Hello!");
await foreach (var e in realtime.ReadEventsAsync())
{
    if (e.Transcript is { Final: true } t) Console.WriteLine($"{t.Role}: {t.Text}");
    if (e.Delegation is { } delegation) { /* run the delegated task, then AppendContextAsync(...) */ }
}
```

For WebRTC, create the call with `CreateRealtimeCallAsync(offerSdp, session)`, hand the returned
SDP answer to your media stack, then `ConnectSidebandAsync(call.CallId)` for the control channel.
The media stack is intentionally yours. To end the call, `CloseSessionAsync()`; to stop observing it
while the call keeps running, `CloseTransportAsync()` sends a normal close frame and nothing else.

Read sideband events promptly, dispatch delegations separately, deduplicate delegation IDs
durably before acting, and keep every response output item in history. A failed call creation
can be ambiguous and is never retried automatically.

For an account-bound thread, `CodexRealtimeCoordinator` separates direct audio, control,
handoffs, reasoning feedback and observers. Each audio or observer queue holds at most
256 entries and 8 MiB. Handoffs allow 64 entries and 4 MiB, control and feedback each
64 entries and 1 MiB. These byte limits bound queued payloads, excluding one in-flight
callback per lane. A public all-event observer also sees audio. The native RPC adapter
routes decoded audio exclusively to its audio observer.

Check the return value of each `TryAppend` call. A full inbound observer queue ends the
pump with a fatal status. Inspect `LastQueueReport` after shutdown for per-lane refusals
(`Rejected`) and accepted work (`Processed` plus `Abandoned`). Completion counts callback
returns, not playback. Retired queues never replay pending frames on another attachment.

### Optional: drive an installed App Server

```csharp
await using var appServer = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions
{
    Endpoint = "stdio://",               // or unix://, ws://127.0.0.1:PORT, wss://host/path
    ServerRequestHandler = (request, ct) => // approvals and user-input requests
        ValueTask.FromResult(JsonDocument.Parse("""{"decision":"decline"}""").RootElement),
});

var thread = await appServer.RequestAsync("thread/start", new JsonObject());
var threadId = thread.GetProperty("thread").GetProperty("id").GetString();

await appServer.RequestAsync("turn/start", new JsonObject
{
    ["threadId"] = threadId,
    ["input"] = CodexUserInput.ToJsonArray([
        new CodexTextInput("What is in this screenshot?"),
        CodexImageInput.FromBytes(File.ReadAllBytes("screen.png"), "image/png"),
    ]),
});
// ... then read appServer.ReadNotificationsAsync() until "turn/completed".
```

The core thread and turn methods also have typed models:

```csharp
var turn = await appServer.RequestAsync(CodexAppServerMethods.TurnStart,
    CodexAppServerTurnStartParams.Create(threadId, [new CodexTextInput("Hello")]));

await foreach (var notification in appServer.ReadNotificationsAsync())
{
    if (CodexAppServerNotifications.AgentMessageDelta.TryRead(notification, out var delta)) Console.Write(delta.Delta);
    if (CodexAppServerNotifications.TurnCompleted.TryRead(notification, out var completed)) break;
}
```

The pinned catalog has typed descriptors for 197 client requests, 88 server notifications
and 10 server requests. Use `CodexAppServerRequests` in a host handler to read a callback
and write its result. The host still decides whether to approve a request.

The SDK combines hand-written models with contracts generated from the pinned schema.
Run `python3 scripts/generate-app-server-contracts.py` after updating the schema and use
`--check` to verify the generated file. Top-level models preserve unknown members in
`AdditionalProperties`. Some nested values and unions remain `JsonElement`. Use the raw
API when an exact payload matters, including the distinction between an omitted optional
field and an explicit null. These descriptors describe client interoperability. Native
execution coverage is tracked separately in the [global matrix](docs/GLOBAL-PARITY.md).

Envelopes are raw JSON, so new fields and notifications pass through. Overloaded requests
(`-32001`) are retried with backoff; plain `ws://` is accepted only for loopback hosts.

`CodexUserInput` models every `UserInput` variant (`text`, `image`, `localImage`, `audio`,
`localAudio`, `skill`, `mention`) and writes only the members a variant declares. `Parse`
reads them back, and a variant newer than this package is kept verbatim as `CodexUnknownInput`.

A runnable version of these snippets is in [`samples/tryAGI.Codex.Sample`](samples/tryAGI.Codex.Sample).

## Independent WebSocket calls

For unrelated full-input requests in a single trust boundary, share one
`CodexResponsesWebSocketSession { IndependentRequests = true }`. Use separate
instances for concurrent lanes and dispose them with the owning session.
The SDK checks the endpoint, model, authentication and routing headers on
every call. Turn-specific identity travels in each frame. This mode does
not retain inputs, output, sticky turn state or previous response links.
It reconnects after 45 seconds idle and never automatically replays a send.
The default turn-bound transport and incremental continuation are unchanged.

Use a fresh `CodexUntrustedContext` to render a supplied history in order.
Append each `RenderTurn` result to the same history. This API accepts no
developer authority. Transport reuse alone does not preserve conversation.

## Native additional context

On native `turn/start` and `turn/steer`, omit `additionalContext` or pass null to
keep the active set. A map replaces it and `{}` clears it. Historical inputs
remain in the journal. Retained selection carries the latest delivered set.
For example, `{"additionalContext":{"selection":{"kind":"untrusted","value":"text"}}}`
adds a standalone agent output without executing a tool. Developer context
(`kind: application`) requires a trusted host to authorize the exact thread,
tag and value via `CodexThreadRpc.AuthorizeApplicationContext`. Never delegate
that decision to the RPC caller. Native bounds are 64 entries and 1 MiB per map.
Like Rust 0.179, each value retains up to 10,000 approximate tokens (four
UTF-8 bytes each), split between the start and end on character boundaries.
The omission marker is outside this budget. Only changed rendered keys are
added to the history. An unchanged key keeps its existing history occurrence,
even when another key is removed. The host still authorizes every supplied
application entry before any deduplication.

## Protocol versions

| Surface | Checked against |
|---------|-----------------|
| Realtime catalog (models, voices) | `openai/codex` `rust-v0.180.0` (`ProtocolBaseline.json`) |
| Realtime V3, Responses, compaction, tools, device sign-in, `apply_patch` | `openai/codex` `rust-v0.180.0` scoped source review ([provenance](docs/UPSTREAM.md)) |
| Native thread/turn RPC (`CodexThreadRpc`) | App Server protocol `0.180.0` (required root fields checked in tests; native subset) |
| `CodexAppServerClient`, `CodexAppServerProtocol` | App Server protocol <!-- app-server-version -->0.180.0<!-- /app-server-version --> (method catalog packaged in the library) |

`CodexAppServerProtocol` lists every request and notification method of that App Server version, so
a host can check a method name before sending it. The shared upstream pin identifies the
reviewed SDK source and schema, not a guarantee that every Rust capability has native or live
provider acceptance. The independent [global parity gate](docs/GLOBAL-PARITY.md) governs stable releases.

The schemas are in [`specs/codex-app-server`](specs/codex-app-server). Regenerate one for your
installed version with `codex app-server generate-json-schema --experimental --out <dir>`.

### Staying current

A scheduled workflow checks the newest stable `@openai/codex` release every day. When a new App Server
version appears, it adds the schema snapshot, regenerates the packaged method catalog and opens a pull
request. The tests check that every method the library serves or sends still exists in the new
version; when they pass, the pull request merges automatically and a patch release is published.
A version that removes or renames a method this library depends on fails the tests and waits for a human.

The native clients have no schema to check, so a second daily workflow compares the upstream Rust
files they were reviewed against (fingerprinted in `ProtocolBaseline.json`) with the newest stable
`rust-v*` release. When one changed, it opens a review issue for that release, listing the changed
files and the wire event names (`session.*`, `response.*`, …) that were added or removed; an
unchanged release produces nothing. After the review, one command records it:

```bash
python3 scripts/check-upstream-protocol.py update --tag rust-vX.Y.Z
```

The protocol drift checker's tag parser and report can be tested offline, without credentials or network access:

```bash
python3 scripts/check-upstream-protocol.py --self-test
```

## Running the tests

```bash
dotnet test src/tests/tryAGI.Codex.Tests/tryAGI.Codex.Tests.csproj
```

Tests in the `Live` category are skipped unless `CODEX_LIVE_TESTS=1`. They start a real
`codex app-server` (set `CODEX_EXECUTABLE` if it is not on `PATH`) with an isolated `CODEX_HOME`;
the authenticated agent and usage checks also need `CODEX_ACCESS_TOKEN` and `CODEX_ACCOUNT_ID`, and
`CODEX_MODEL` overrides the model they use.

In CI the `Live` workflow runs the App Server test every Monday, without credentials. The authenticated
tests run on demand, at least before each minor release:

```bash
scripts/run-authenticated-live-tests.sh
```

It signs in with the device flow, keeps only the short-lived access token (the rotating refresh token
is discarded), stores it as a secret of the `live-authenticated` environment for that one run, and
deletes it when the run ends. In that run a missing credential fails the tests instead of skipping them.

## Support

Priority place for bugs: https://github.com/tryAGI/Codex/issues
Priority place for ideas and general questions: https://github.com/tryAGI/Codex/discussions
Discord: https://discord.gg/Ca2xhfBf3v

## License

MIT. OpenAI Codex is licensed under Apache-2.0; this library is independently written from the
published protocol and source, and copies no upstream prompts, policies or credentials. The JSON
schemas under `specs/` are generated by the Codex CLI. "Codex" and "ChatGPT" are trademarks of
OpenAI; this project is not affiliated with OpenAI.
