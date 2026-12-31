using System.Text.Json;

namespace tryAGI.Codex;

public sealed partial class CodexClient
{
    internal void RequireRealtimeRoute(bool api)
    {
        if ((realtimeApiKeyProvider is not null) != api) throw new CodexRealtimeAccountMismatchException();
    }
}

/// <summary>Host-owned grant for one native voice session. The host reserves SessionId and
/// EndOperation before returning it and rejects repeated or ambiguous creation attempts.</summary>
public sealed record CodexNativeVoiceGrant(string SessionId, string OwnerId, Guid EndOperation,
    CancellationToken Revoked, Func<CodexThreadDocument, CodexResponseOptions> Reasoning,
    Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> Tool,
    Func<string, CancellationToken, Task> RecordProviderCall, int MaximumReasoningRequests = 8)
{
    /// <summary>Host-selected V1/V2 compatibility for a journal without canonical frame history.
    /// Leave false for canonical history. RPC input cannot disable canonical recording.</summary>
    public bool UseLegacyHistory { get; init; }

    /// <summary>Set only after reserving the paid API budget for this exact offer or attachment.
    /// A subscription grant cannot implicitly authorize API-key media.</summary>
    public bool ApiMediaBudgetReserved { get; init; }

    /// <summary>Optional caller-owned direct PCM output. Resume on a confirmed new response.</summary>
    public CodexRealtimePlayback? Playback { get; init; }

    /// <summary>Authorized V3 subscription samples for native Astra. Dispose on failed startup
    /// or media consent withdrawal. Ownership passes to the coordinator after binding.</summary>
    public CodexRealtimeVideoHandoff? Video { get; init; }

    /// <summary>Host-only verification of an existing authenticated media call and its
    /// current attachment. This never authorizes a tool or identifies a logical session.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<Guid, string, bool>? AttestExistingMediaCall { get; init; }

    /// <inheritdoc/>
    public override string ToString() => "Native voice grant [redacted]";
}

public sealed partial class CodexThreadRpc
{
    /// <summary>Install the native subscription transport on this RPC host. The host admits
    /// each exact request, including existing call ownership, media, tools and budget. It owns
    /// the peer and must retain the registration receipt until closure is reconciled.</summary>
    public void EnableSubscriptionRealtime(CodexClient voice, CodexThreadAgent agent,
        Func<CodexNativeRealtimeStart, CancellationToken, ValueTask<CodexNativeVoiceGrant>> authorize,
        Func<CodexThreadDocument, CancellationToken, Task<CodexRealtimeStartupMetadata?>>? startupContext = null)
        => EnableNativeVoice(voice, agent, authorize, startupContext, api: false);

    /// <summary>Install an explicitly billed WebRTC route using a ForRealtimeApi client.
    /// The host must approve and reserve media costs for each start independently from
    /// reasoning. There is no subscription fallback or direct WebSocket creation here.</summary>
    public void EnableApiWebRtc(CodexClient voice, CodexThreadAgent agent,
        Func<CodexNativeRealtimeStart, CancellationToken, ValueTask<CodexNativeVoiceGrant>> authorize,
        Func<CodexThreadDocument, CancellationToken, Task<CodexRealtimeStartupMetadata?>>? startupContext = null)
        => EnableNativeVoice(voice, agent, authorize, startupContext, api: true);

    private void EnableNativeVoice(CodexClient voice, CodexThreadAgent agent,
        Func<CodexNativeRealtimeStart, CancellationToken, ValueTask<CodexNativeVoiceGrant>> authorize,
        Func<CodexThreadDocument, CancellationToken, Task<CodexRealtimeStartupMetadata?>>? startupContext, bool api)
    {
        ArgumentNullException.ThrowIfNull(voice);
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(authorize);
        voice.RequireRealtimeRoute(api);
        if (!agent.IsBoundTo(store)) throw new ArgumentException("Expected this RPC journal.", nameof(agent));
        if (startupContext is null) EnableRealtime(BindAsync);
        else EnableRealtime(BindAsync, startupContext);

        async Task<CodexNativeRealtimeBinding> BindAsync(CodexNativeRealtimeStart request, CancellationToken ct)
        {
            var thread = request.Thread;
            if (thread.Settings.TryGetProperty("ephemeral", out var ephemeral) && ephemeral.ValueKind == JsonValueKind.True ||
                thread.RealtimeSessions?.Any(s => s.State != "ended") == true)
                throw Invalid("A durable thread without a live session is required.");
            var direct = request.CoordinatorOptions.DirectAudio;
            if (api && direct) throw Invalid("The installed media provider only accepts WebRTC.");
            var transport = direct ? default : request.Parameters.GetProperty("transport");
            var create = !direct && Text(transport, "type") == "webrtc";
            var existing = direct || create ? null : Text(transport, "callId");
            if (existing is not null && (CodexRealtimeProtocol.CallId(existing) != existing ||
                thread.RealtimeSessions?.Any(s => s.CallId == existing) == true))
                throw Invalid("Invalid or previously registered call.");
            var grant = await authorize(request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (grant is null || !grant.Revoked.CanBeCanceled || grant.ApiMediaBudgetReserved != api || string.IsNullOrWhiteSpace(grant.SessionId) || string.IsNullOrWhiteSpace(grant.OwnerId) ||
                grant.OwnerId.Length > 512 || grant.OwnerId.Any(char.IsControl) || grant.EndOperation == Guid.Empty || grant.MaximumReasoningRequests is < 1 or > 32 ||
                grant.Tool is null || grant.Reasoning is null || grant.RecordProviderCall is null ||
                request.SessionOptions.SessionId is { } required && required != grant.SessionId ||
                thread.RealtimeSessions?.Any(s => s.SessionId == grant.SessionId || s.EndOperationId == grant.EndOperation) == true)
                throw new UnauthorizedAccessException("Invalid or reused voice admission.");
            if (grant.AttestExistingMediaCall is not null && (direct || create || existing is null))
                throw new UnauthorizedAccessException("Media attestation requires an existing call.");
            if (grant.Video is not null && (api || request.SessionOptions.Protocol != "v3" ||
                request.CoordinatorOptions.ClientManagedHandoffs) || grant.Playback is not null && !direct)
                throw new UnauthorizedAccessException("Incompatible native media grant.");
            using var start = CancellationTokenSource.CreateLinkedTokenSource(ct, grant.Revoked);
            ct = start.Token;
            ct.ThrowIfCancellationRequested();
            var id = grant.SessionId;
            var owner = grant.OwnerId;
            var options = request.SessionOptions with { SessionId = id };
            CodexRealtimeProtocol.ValidateSessionIdentity(id, nameof(grant.SessionId));
            var coordinatorOptions = request.CoordinatorOptions with
            {
                MaximumReasoningRequests = grant.MaximumReasoningRequests,
                Revoked = grant.Revoked,
                Video = grant.Video,
                AttestExistingMediaCall = grant.AttestExistingMediaCall,
                Playback = grant.Playback,
            };
            var reconnect = new CodexRealtimeReconnectOptions { MaximumAttempts = 1, Timeout = TimeSpan.FromSeconds(15),
                DrainTimeout = TimeSpan.FromSeconds(5) };
            CodexRealtimeAttachmentOptions Attachment(DateTimeOffset? before = null) => new()
            {
                SessionId = id, VoiceSessionId = options.VoiceSessionId, ExpectedAccountId = api ? null : thread.AccountId,
                SidebandBaseUri = api ? new Uri("wss://api.openai.com/v1") : null,
                Protocol = options.Protocol, StartBefore = before,
            };

            CodexRealtimeCall? created = null;
            async Task EndOwnedAsync(CodexRealtimeConnection? connection, CancellationToken token)
            {
                var call = created ?? throw new InvalidOperationException("Cannot close a caller-owned call.");
                if (connection is not null)
                {
                    await connection.CloseSessionAsync(token).ConfigureAwait(false);
                    return;
                }
                // Revocation permits closing an already-held connection only. Opening
                // another authenticated connection requires new authority.
                using var attach = CancellationTokenSource.CreateLinkedTokenSource(token, grant.Revoked);
                attach.Token.ThrowIfCancellationRequested();
                await using var sideband = await voice.AttachExistingRealtimeCallAsync(call.CallId,
                    Attachment(DateTimeOffset.UtcNow.AddSeconds(5)), attach.Token).ConfigureAwait(false);
                if (sideband.CallId != call.CallId) throw new CodexProtocolException("Remote call identity changed.");
                await sideband.Connection.CloseSessionAsync(token).ConfigureAwait(false);
            }

            CodexRealtimeSessionController? controller = null;
            var registering = false;
            try
            {
                if (create)
                {
                    var offer = Text(transport, "sdp") ?? throw Invalid("Missing SDP.");
                    created = api
                        ? await voice.CreateRealtimeCallAsync(offer, options, ct).ConfigureAwait(false)
                        : await voice.CreateSubscriptionRealtimeCallAsync(offer, options, thread.AccountId, ct)
                            .ConfigureAwait(false);
                    using var receipt = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await grant.RecordProviderCall(created.CallId, receipt.Token).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                registering = true;
                var mode = !grant.UseLegacyHistory || options.Protocol == "v3"
                    ? CodexRealtimeHistoryMode.Canonical
                    : request.FlushTranscriptTailOnSessionEnd
                        ? CodexRealtimeHistoryMode.LegacyFlush : CodexRealtimeHistoryMode.LegacyNoFlush;
                controller = direct
                    ? voice.CreateDirectRealtimeSessionController(store, thread.Id, id, owner, options, reconnect)
                    : voice.CreateRealtimeSessionController(store, thread.Id, id, owner, Attachment(), reconnect);
                await store.RegisterSubscriptionVoiceAsync(thread.Id, thread.Revision, id, direct ? null :
                    created?.CallId ?? existing ?? throw Invalid("Missing call."), options.Protocol, owner, mode, ct)
                    .ConfigureAwait(false);
                var coordinator = new CodexRealtimeCoordinator(store, agent, this, controller, thread.Id, id, owner,
                    thread.AccountId, grant.Reasoning, grant.Tool, coordinatorOptions);
                return new CodexNativeRealtimeBinding(coordinator, created?.AnswerSdp, create ? EndOwnedAsync : null)
                {
                    ReservedEndOperation = grant.EndOperation, GrantRevoked = grant.Revoked,
                };
            }
            catch
            {
                if (controller is not null) await controller.DisposeAsync().ConfigureAwait(false);
                if (created is not null)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    if (!registering || (await store.ReadAsync(thread.Id, cleanup.Token).ConfigureAwait(false))
                        .RealtimeSessions?.Any(s => s.CallId == created.CallId) != true)
                        await EndOwnedAsync(null, cleanup.Token).ConfigureAwait(false);
                }
                throw;
            }
        }
    }
}
