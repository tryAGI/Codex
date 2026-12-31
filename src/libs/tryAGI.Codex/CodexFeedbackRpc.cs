using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Explicit model-data scope for a loaded thread and an available turn.</summary>
public sealed record CodexFeedbackShare(Guid ThreadId, Guid ThroughTurnId, string AccountId, string UserId)
{
    /// <summary>Exact local root turns authorized for consideration, oldest first.
    /// Never reconstruct a range from ThroughTurnId or include inherited history.</summary>
    public IReadOnlyList<Guid> TurnIds { get; internal init; } = Array.Empty<Guid>();
    /// <summary>Captured journal revision. The host must recheck identity and policy at dispatch.</summary>
    public long Revision { get; internal init; }

    /// <inheritdoc/>
    public override string ToString() => "Feedback share [redacted]";
}

/// <summary>Exact consent payload. File names are requests, not authority to read a path.
/// Logs, extra files and model-data sharing are disabled unless explicitly requested.</summary>
public sealed record CodexFeedbackRequest(string Classification, string? Reason, string? ThreadId,
    IReadOnlyDictionary<string, string> Tags, bool IncludeLogs, IReadOnlyList<string> ExtraLogFiles,
    CodexFeedbackShare? Share)
{
    /// <inheritdoc/>
    public override string ToString() => "Feedback request [redacted]";
}

/// <summary>Connection-scoped feedback endpoint. No default telemetry sink or ambient credentials.
/// Consent and upload are separate. The host must revalidate consent and access at dispatch,
/// confine and redact any attachments, and never automatically retry an uncertain submission.</summary>
public sealed class CodexFeedbackRpc
{
    private int uploads;
    private readonly string account;
    private readonly string user;
    private readonly CodexThreadRpc threads;
    private readonly Func<CodexFeedbackRequest, CancellationToken, ValueTask<bool>> consent;
    private readonly Func<CodexFeedbackRequest, CancellationToken, Task<CodexAppServerFeedbackUploadResponse>> upload;

    /// <summary>Provide authenticated identity, session, consent policy and an explicitly configured sink.</summary>
    public CodexFeedbackRpc(string account, string user, CodexThreadRpc threads,
        Func<CodexFeedbackRequest, CancellationToken, ValueTask<bool>> consent,
        Func<CodexFeedbackRequest, CancellationToken, Task<CodexAppServerFeedbackUploadResponse>> upload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        this.account = account;
        this.user = user;
        this.threads = threads ?? throw new ArgumentNullException(nameof(threads));
        this.consent = consent ?? throw new ArgumentNullException(nameof(consent));
        this.upload = upload ?? throw new ArgumentNullException(nameof(upload));
        Route = new("feedback/upload", UploadAsync);
    }

    /// <summary>Pass this route to the native dispatcher for explicitly enabled sessions.</summary>
    public CodexNativeRpcRoute Route { get; }

    private static CodexThreadRpcException Invalid() => new(-32602, "Invalid feedback parameters.");
    private static bool Token(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);

    private async Task<JsonElement> UploadAsync(JsonElement? value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var active = Interlocked.Increment(ref uploads);
        try
        {
            if (active > 3) throw new CodexThreadRpcException(-32001, "Three feedback uploads are already in progress.");
            return await UploadCoreAsync(value, ct).ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref uploads); }
    }

    private async Task<JsonElement> UploadCoreAsync(JsonElement? value, CancellationToken ct)
    {
        if (value is not { ValueKind: JsonValueKind.Object } body ||
            Encoding.UTF8.GetByteCount(body.GetRawText()) > 262144) throw Invalid();
        CodexCommandExecution.EnsureUniqueFields(body);
        foreach (var field in body.EnumerateObject())
            if (field.Name is not ("classification" or "reason" or "threadId" or "tags" or "includeLogs" or
                "extraLogFiles" or "modelRequestShare") || field.Name == "includeLogs" && field.Value.ValueKind == JsonValueKind.Null)
                throw Invalid();
        var wire = CodexAppServerContractsJson.Default;
        var args = CodexInventoryParams.Read(body, wire.CodexAppServerFeedbackUploadParams);
        if (!Token(args.Classification, 256) || args.ThreadId is not null && (!Guid.TryParseExact(args.ThreadId, "D", out var supplied) || supplied == Guid.Empty)) throw Invalid();
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        if (args.Tags is { } fields)
        {
            if (fields.ValueKind != JsonValueKind.Object) throw Invalid();
            foreach (var field in fields.EnumerateObject())
                if (!Token(field.Name, 256) || field.Value.ValueKind != JsonValueKind.String ||
                    field.Value.GetString() is not { Length: <= 4096 } text || !tags.TryAdd(field.Name, text) || tags.Count > 128)
                    throw Invalid();
        }
        // Never let caller-supplied metadata stand in for rollout or session facts.
        tags.Remove("cot_removed");
        tags.Remove("prompt_hash");
        tags.Remove("prompt_version");
        tags.Remove("root_session_id");
        var include = args.IncludeLogs == true;
        var files = args.ExtraLogFiles?.ToArray() ?? Array.Empty<string>();
        if (files.Length > 32 || files.Any(path => !Token(path, 4096)) || files.Length > 0 && !include) throw Invalid();

        CodexFeedbackShare? share = null;
        if (args.ModelRequestShare is { } requested)
        {
            if (requested.ValueKind != JsonValueKind.Object) throw Invalid();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in requested.EnumerateObject())
                if (property.Name is not ("chatgptAccountId" or "userId") || !names.Add(property.Name)
                    || property.Value.ValueKind != JsonValueKind.String) throw Invalid();
            if (names.Count != 2) throw Invalid();
            if (include && Guid.TryParseExact(args.ThreadId, "D", out var thread) &&
                tags.TryGetValue("turn_id", out var turnText) && Guid.TryParse(turnText, out var turn) && turn != Guid.Empty)
            {
                tags["turn_id"] = turn.ToString("D");
                if (requested.GetProperty("chatgptAccountId").GetString() == account &&
                    requested.GetProperty("userId").GetString() == user)
                    share = await threads.CaptureFeedbackAsync(account, user, thread, turn, ct).ConfigureAwait(false);
            }
        }

        var request = new CodexFeedbackRequest(args.Classification, args.Reason, args.ThreadId,
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(tags), include, Array.AsReadOnly(files), share);
        if (!await consent(request, ct).ConfigureAwait(false))
            throw new CodexThreadRpcException(-32000, "Feedback submission denied.");
        if (share is not null)
        {
            var current = await threads.CaptureFeedbackAsync(account, user, share.ThreadId, share.ThroughTurnId, ct)
                .ConfigureAwait(false);
            if (current is null || current.Revision != share.Revision || !current.TurnIds.SequenceEqual(share.TurnIds))
                throw new CodexThreadRpcException(-32000, "Feedback scope changed.");
        }
        ct.ThrowIfCancellationRequested();
        var receipt = await upload(request, ct).ConfigureAwait(false);
        if (!Token(receipt.ThreadId, 512) || receipt.PromptHash is not null && !Token(receipt.PromptHash, 512))
            throw new InvalidDataException("Invalid feedback receipt.");
        return JsonSerializer.SerializeToElement(receipt, wire.CodexAppServerFeedbackUploadResponse);
    }
}

public sealed partial class CodexThreadRpc
{
    internal async ValueTask<CodexFeedbackShare?> CaptureFeedbackAsync(string account, string user,
        Guid threadId, Guid turnId, CancellationToken ct)
    {
        const int maximumTurns = 10_000;
        if (threadId == Guid.Empty || turnId == Guid.Empty || Volatile.Read(ref stopping) ||
            !loaded.ContainsKey(threadId)) return null;
        var document = await store.ReadAsync(threadId, ct).ConfigureAwait(false);
        if (document.AccountId != account || document.Id != threadId ||
            !loaded.ContainsKey(threadId) || Volatile.Read(ref stopping)) return null;

        // One immutable snapshot avoids stitching pages across a rollback. ForkAsync
        // clears commit order for the inherited prefix, including nested forks.
        var first = Math.Max(0, document.Turns.Length - maximumTurns);
        var selected = false;
        var ids = new List<Guid>();
        for (var i = first; i < document.Turns.Length; i++)
        {
            var turn = document.Turns[i];
            if (turn.Id != turn.RootTurnId || turn.Id == Guid.Empty ||
                document.ForkedFromId is not null && turn.CommitOrder is null) continue;
            ids.Add(turn.Id);
            if (turn.Id != turnId) continue;
            selected = true;
            break;
        }
        if (!selected) return null;
        return new(threadId, turnId, account, user)
        {
            TurnIds = ids.AsReadOnly(),
            Revision = document.Revision,
        };
    }
}
