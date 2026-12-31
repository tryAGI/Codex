using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Host identity for one resolved attempt. Target must identify the actual workspace,
/// tool registration or MCP connection generation. Policy binds all resolved grants and defaults.</summary>
public sealed record CodexEffectAttempt(string ConnectionId, Guid AttemptId, string Target, CodexApprovalLaunchScope Policy)
{
    /// <inheritdoc/>
    public override string ToString() => "Effect attempt [redacted]";
}

/// <summary>Immutable effect and exact action for the host approval journal. Dispatch only
/// through the same protected enforcement boundary that resolved the effect.</summary>
public sealed class CodexApprovedEffect<T>
{
    private readonly Func<CodexApprovalRecord, CancellationToken, Task<T>> execute;

    internal CodexApprovedEffect(CodexApprovalAction action, Func<CodexApprovalRecord, CancellationToken, Task<T>> execute)
    {
        Action = action;
        this.execute = execute;
    }

    /// <summary>Request approval for this exact action only.</summary>
    public CodexApprovalAction Action { get; }

    /// <summary>Consume once and recheck admission before executing. Never retry ambiguous outcomes.</summary>
    public Task<T> DispatchAsync(CodexApprovalDispatcher dispatcher, Guid approvalId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (approvalId == Guid.Empty) throw new ArgumentException("Missing approval identity.", nameof(approvalId));
        return dispatcher.DispatchAsync(approvalId, Action, execute, cancellationToken);
    }
}

/// <summary>Factory for native effects. Resolve the target and policy from trusted state before
/// constructing an attempt. The host enforces that target, policy and receipt expiry atomically
/// at the actual effect boundary. Preparing an effect never contacts an executor.</summary>
public static class CodexApprovedEffects
{
    private static readonly Encoding Strict = new UTF8Encoding(false, true);

    internal static CodexApprovalAction Bind(CodexEffectAttempt attempt, CodexApprovalKind kind,
        string method, IEnumerable<string?> values)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentException.ThrowIfNullOrWhiteSpace(attempt.ConnectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(attempt.Target);
        var policy = attempt.Policy;
        ArgumentNullException.ThrowIfNull(policy);
        if (attempt.AttemptId == Guid.Empty || policy.EffectivePolicySha256 is not { Length: 64 } digest ||
            !digest.All(char.IsAsciiHexDigit)) throw new ArgumentException("Invalid effect identity.", nameof(attempt));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Append(string? value)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, value is null ? -1 : Strict.GetByteCount(value));
            hash.AppendData(length);
            if (value is not null) hash.AppendData(Strict.GetBytes(value));
        }
        Append("codex.native.effect.v1");
        Append(method);
        Append(attempt.ConnectionId);
        Append(attempt.AttemptId.ToString("D"));
        Append(attempt.Target);
        Append(digest);
        Append(policy.ThreadId);
        Append(policy.TurnId);
        Append(policy.ItemId);
        Append(policy.EnvironmentId);
        foreach (var field in values) Append(field);
        return new(kind, attempt.ConnectionId, attempt.AttemptId.ToString("D"),
            Convert.ToHexStringLower(hash.GetHashAndReset()), policy.ThreadId, policy.TurnId, policy.ItemId, policy.EnvironmentId);
    }

    /// <summary>Bind a function or custom call after all hook transformations. A host delegate
    /// must be pinned to the resolved tool and must not route by a subsequently changed catalog.</summary>
    public static CodexApprovedEffect<CodexToolOutput> Tool(CodexEffectAttempt attempt, CodexToolCall call,
        Func<CodexToolCall, CodexApprovalRecord, CancellationToken, Task<CodexToolOutput>> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return new(ToolAction(attempt, call), (receipt, token) => execute(call, receipt, token));
    }

    /// <summary>Dispatch a final call through the strict-review and durable approval fence together.
    /// The executor must check policy revision and expiry at the actual host handoff.</summary>
    public static Task<CodexToolOutput> DispatchGuardedToolAsync(CodexEffectAttempt attempt, CodexToolCall call,
        CodexGuardianTurnPolicy policy, Guid approvalId, CodexGuardianReviewJournal reviews, string? reviewId,
        Func<CodexApprovalAction, CancellationToken, ValueTask> authorize,
        Func<CodexToolCall, CodexGuardianTurnState, CodexApprovalRecord, CancellationToken, Task<CodexToolOutput>> execute,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(execute);
        if (approvalId == Guid.Empty) throw new ArgumentException("Missing approval identity.", nameof(approvalId));
        return policy.DispatchAsync(approvalId, ToolAction(attempt, call), reviews, reviewId, authorize,
            (state, receipt, ct) => execute(call, state, receipt, ct), cancellationToken);
    }

    /// <summary>Prepare the same scoped action for review and dispatch.</summary>
    public static CodexApprovalAction ToolAction(CodexEffectAttempt attempt, CodexToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentException.ThrowIfNullOrWhiteSpace(call.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(call.Name);
        ArgumentNullException.ThrowIfNull(call.Input);
        if (call.Kind == CodexToolCallKind.Function)
        {
            using var document = JsonDocument.Parse(call.Input);
            ValidateObject(document.RootElement);
        }
        else if (call.Kind != CodexToolCallKind.Custom) throw new ArgumentException("Unknown tool kind.", nameof(call));
        return Bind(attempt, CodexApprovalKind.Tool, call.Kind == CodexToolCallKind.Function ? "function" : "custom",
            [call.Id, call.Namespace, call.Name, call.Input, call.Status]);
    }

    internal static void ValidateObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected an argument object.");
        Check(value);
        static void Check(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
                foreach (var item in node.EnumerateArray()) Check(item);
            if (node.ValueKind != JsonValueKind.Object) return;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in node.EnumerateObject())
            {
                if (!seen.Add(field.Name)) throw new ArgumentException("Duplicate tool argument.");
                Check(field.Value);
            }
        }
    }

    /// <summary>Freeze a dry-run plan from a host-protected snapshot. At commit the host must
    /// compare every original hash, absence and permission under the same root before any write.
    /// A conflict burns this attempt. No path-based fallback is provided.</summary>
    public static CodexApprovedEffect<T> Patch<T>(CodexEffectAttempt attempt, string root, string patch,
        IReadOnlyList<CodexWorkspaceFile> originals, CodexWorkspacePatchOptions options,
        Func<string, CodexWorkspacePatchPlan, IReadOnlyList<CodexWorkspacePatchPrecondition>, CodexApprovalRecord,
            CancellationToken, Task<T>> commit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(patch);
        ArgumentNullException.ThrowIfNull(originals);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(commit);
        if (options.EnvironmentId != attempt.Policy.EnvironmentId)
            throw new UnauthorizedAccessException("Patch environment changed.");
        var stable = originals.Select(x => x with
        {
            Contents = x.Contents is { } bytes ? new ReadOnlyMemory<byte>(bytes.ToArray()) : (ReadOnlyMemory<byte>?)null,
        }).ToArray();
        var planned = CodexWorkspacePatch.Plan(patch, stable, options);
        var comparer = options.CaseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var byPath = stable.ToDictionary(x => x.Path, comparer);
        var conditions = Array.AsReadOnly(planned.Preconditions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new CodexWorkspacePatchPrecondition(pair.Key, pair.Value, byPath[pair.Key].Permissions)).ToArray());
        var plan = new CodexWorkspacePatchPlan(Array.AsReadOnly(planned.Changes.ToArray()),
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, string?>(
                planned.Preconditions.ToDictionary(x => x.Key, x => x.Value, comparer)));
        var fields = new List<string?> { root, patch, options.UpdateMode.ToString(), options.CaseSensitivePaths ? "exact" : "fold" };
        foreach (var condition in conditions)
        {
            fields.Add("before");
            fields.Add(condition.Path);
            fields.Add(condition.Sha256);
            fields.Add(condition.Permissions?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        foreach (var change in plan.Changes)
        {
            fields.Add("after");
            fields.Add(change.Path);
            fields.Add(change.Operation);
            fields.Add(change.BeforeSha256);
            fields.Add(change.AfterSha256);
            fields.Add(change.Permissions?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        var action = Bind(attempt, CodexApprovalKind.FileChange, "apply_patch", fields);
        return new(action, (receipt, token) => commit(root, plan, conditions, receipt, token));
    }
}
