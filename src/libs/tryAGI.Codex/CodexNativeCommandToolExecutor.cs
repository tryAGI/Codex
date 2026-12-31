using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Resolved non-interactive command. Only a trusted host may select the
/// working directory, argv, effective policy and contained executor.</summary>
public sealed record CodexNativeCommandPlan(CodexCommandRequest Request,
    CodexApprovalLaunchScope Scope, ICodexCommandAdapter Executor)
{
    /// <inheritdoc/>
    public override string ToString() => "Native command plan [redacted]";
}

/// <summary>Admitted thread command handler. The host reviews the exact frozen action
/// and returns its durable approval ID or null for a definite refusal. The host owns
/// any additional tool policy and must never implicitly authorize a model command.</summary>
public sealed class CodexNativeCommandToolExecutor
{
    private readonly CodexApprovalDispatcher dispatcher;
    private readonly Func<CodexToolCall, CancellationToken, ValueTask<CodexNativeCommandPlan>> resolve;
    private readonly Func<CodexApprovalAction, CodexCommandRequest, CancellationToken, ValueTask<Guid?>> review;

    /// <summary>Bind a journal, trusted command resolver and authenticated reviewer.</summary>
    public CodexNativeCommandToolExecutor(CodexApprovalDispatcher dispatcher,
        Func<CodexToolCall, CancellationToken, ValueTask<CodexNativeCommandPlan>> resolve,
        Func<CodexApprovalAction, CodexCommandRequest, CancellationToken, ValueTask<Guid?>> review)
    {
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        this.review = review ?? throw new ArgumentNullException(nameof(review));
    }

    /// <summary>Publish command start before requesting approval. Never synthesize
    /// a completed item after an ambiguous launch, cancellation or lost receipt.</summary>
    public async Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        var context = call.NativeArtifacts ?? throw new UnauthorizedAccessException("Missing admitted tool scope.");
        if (call.Id != context.CallId || string.IsNullOrWhiteSpace(call.Id))
            throw new UnauthorizedAccessException("Command identity mismatch.");
        await context.ClaimInvocationAsync(cancellationToken).ConfigureAwait(false);
        var plan = await resolve(call, cancellationToken).ConfigureAwait(false);
        if (plan?.Scope is not { } scope || plan.Executor is null || scope.ItemId != call.Id ||
            scope.ThreadId != context.ThreadId.ToString("D") || scope.TurnId != context.TurnId.ToString("D"))
            throw new UnauthorizedAccessException("Command approval does not belong to this tool invocation.");
        var request = CodexApprovalLaunchIdentity.Freeze(plan.Request);
        if (request.Command.Count == 0 || string.IsNullOrWhiteSpace(request.Command[0]) ||
            request.Command.Any(arg => arg is null || arg.Contains('\0')) ||
            string.IsNullOrWhiteSpace(request.Cwd) || !Path.IsPathFullyQualified(request.Cwd) ||
            request.OutputBytesCap is < 1 or > 262144 || request.Timeout <= TimeSpan.Zero ||
            request.Timeout > TimeSpan.FromHours(1))
            throw new ArgumentException("Invalid bounded command request.");
        var action = CodexApprovalLaunchIdentity.CreateAction("command/exec", request, scope);
        // JSON argv is an unambiguous display string. Never parse it back into a shell.
        var display = new JsonArray(request.Command.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()).ToJsonString();
        JsonElement Item(string status, int? exit = null, string? output = null)
        {
            var item = new JsonObject
            {
                ["id"] = call.Id, ["type"] = "commandExecution", ["status"] = status,
                ["command"] = display, ["cwd"] = request.Cwd, ["processId"] = request.ProcessId,
                ["commandActions"] = new JsonArray(), ["exitCode"] = exit,
                ["aggregatedOutput"] = output, ["durationMs"] = null,
            };
            using var document = JsonDocument.Parse(item.ToJsonString());
            return document.RootElement.Clone();
        }
        await context.ObserveAsync(CodexNativeArtifactStage.Started, Item("inProgress"), cancellationToken)
            .ConfigureAwait(false);
        var approval = await review(action, request, cancellationToken).ConfigureAwait(false);
        if (approval is null)
        {
            await context.ObserveAsync(CodexNativeArtifactStage.Completed, Item("declined"), cancellationToken)
                .ConfigureAwait(false);
            return new("Command declined.") { Outcome = CodexToolOutcome.Blocked };
        }
        if (approval == Guid.Empty) throw new UnauthorizedAccessException("Invalid command approval.");
        using var buffer = new MemoryStream();
        var truncated = false;
        ValueTask Output(CodexCommandStream stream, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (buffer)
            {
                var count = Math.Min(data.Length, request.OutputBytesCap - (int)buffer.Length);
                buffer.Write(data.Span[..count]);
                truncated |= count != data.Length;
            }
            return ValueTask.CompletedTask;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(request.Timeout);
        int exitCode;
        await using (var process = await dispatcher.DispatchAsync(approval.Value, action,
            (_, token) => plan.Executor.StartAsync(request, Output, token), timeout.Token).ConfigureAwait(false))
        {
            exitCode = await process.Completion.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        var result = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        if (truncated) result += "\n[output truncated]";
        await context.ObserveAsync(CodexNativeArtifactStage.Completed,
            Item(exitCode == 0 ? "completed" : "failed", exitCode, result), cancellationToken).ConfigureAwait(false);
        return new(FormattableString.Invariant($"Exit code: {exitCode}\n{result}"))
        {
            Outcome = exitCode == 0 ? CodexToolOutcome.CompletedSuccess : CodexToolOutcome.CompletedUnsuccessful,
        };
    }
}
