# Native runtime observations (preview)

The account-bound native thread store exposes a prospective, opt-in typed stream. It is independent of App Server transport, does not execute a hook, make provider calls, or grant tool authority.

```csharp
using var subscription = store.SubscribeRuntimeObservations(threadId, capacity: 256);
await foreach (var receipt in subscription.Reader.ReadAllAsync(cancellationToken))
{
    // Process bounded metadata outside the journal writer.
    Console.WriteLine($"{receipt.Kind} {receipt.ThreadRevision} {receipt.State}");
}
```

The v1 receipt identifies the thread, committed revision, timestamp, semantic edge and relevant turn/root-turn, dispatch or logical session identity. It contains no settings, prompts, transcripts, audio, tool arguments/results, credentials or attachment ownership tokens. The journal distinguishes admission from terminal dispatch settlement; neither is a physical-effect or provider-billing receipt. Ephemeral thread receipts and live provider observations explicitly carry `IsDurable=false`. `Source` distinguishes the journal, Responses diagnostics, realtime provider events, durable mailbox operations, committed agent topology, and local hook lifecycles. Only journal receipts have a nonzero `ThreadRevision`; mailbox receipts carry their independent `SourceRevision` and topology receipts carry the digest of the opaque preimage revision, not a fabricated post-commit revision.

Each subscription has its own bounded sequence. A full buffer drops the incoming receipt rather than blocking a writer; `DroppedCount`, `LastSequence` and gaps in delivered sequences expose the loss. A subscriber can reconcile against authorized journal reads; the SDK does not synthesize historical events, replay effects, or start a producer on subscribe. Parallel write continuations can be observed out of revision order: use `ThreadRevision` and stable `EventId` rather than assuming commit order across threads. Disposing the subscription completes its reader. Up to eight concurrent subscriptions can select one exact thread or the store's own account.

Coverage includes thread registration/archive, turn state, dispatch admission/settlement, durable realtime session/attachment changes, handoff decisions, backing mode transitions, committed context observations, and mailbox mutations. Fork/import registration does not replay inherited turns. The thread agent composes its existing response diagnostic observer when a runtime subscriber is present at turn entry; provider tokens and quota headers are observed without initiating extra requests or changing budget admission. Realtime emits only explicit provider lifecycle/usage event names, never raw media or inferred listening/speaking state. Provider observations are prospective; a stable realtime provider event ID permits consumer deduplication, otherwise identity is local to delivery. Agent topology receipts are emitted only after confirmed graph commits; atomic named spawn also emits the initial thread and mailbox receipts. Opt into hook observation by initializing `CodexHookRuntime.RuntimeObservationStore` with the account-bound store. Hooks emit attempted/running, actual admitted, terminal and async capacity-rejected receipts without invoking additional handlers or exposing their paths, payloads or output. Hook receipts are not durable and do not alter ordinary authorization, synchronous blocking or asynchronous isolation. A host must supply the matching account and exact native thread identity; nonnative or foreign hooks are excluded.
