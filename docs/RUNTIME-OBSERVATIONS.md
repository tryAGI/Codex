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

The v1 receipt identifies the thread, committed revision, timestamp, semantic edge and relevant turn/root-turn, dispatch or logical session identity. It contains no settings, prompts, transcripts, audio, tool arguments/results, credentials or attachment ownership tokens. The journal distinguishes admission from terminal dispatch settlement; neither is a physical-effect or provider-billing receipt. Ephemeral thread receipts explicitly carry `IsDurable=false`.

Each subscription has its own bounded sequence. A full buffer drops the incoming receipt rather than blocking a writer; `DroppedCount`, `LastSequence` and gaps in delivered sequences expose the loss. A subscriber can reconcile against authorized journal reads; the SDK does not synthesize historical events, replay effects, or start a producer on subscribe. Parallel write continuations can be observed out of revision order: use `ThreadRevision` and stable `EventId` rather than assuming commit order across threads. Disposing the subscription completes its reader. Up to eight concurrent subscriptions can select one exact thread or the store's own account.

This initial coverage includes thread registration/archive, turn state, dispatch admission/settlement, durable realtime session/attachment changes and backing mode transitions. Fork/import registration does not replay inherited turns. Wire-level speaking/listening, provider usage/quota, hook and mailbox transitions require their own authoritative producers; they are not inferred from journal receipts.
