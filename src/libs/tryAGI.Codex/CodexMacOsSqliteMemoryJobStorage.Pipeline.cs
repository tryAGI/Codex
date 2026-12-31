namespace tryAGI.Codex;

/// <summary>One authorized, versioned consolidation input. Never log extracted content.</summary>
public sealed record CodexMemoryPipelineInput(CodexMemorySelectedSnapshot Snapshot, CodexMemoryExtractionOutput Output)
{
    /// <inheritdoc/>
    public override string ToString() => "Memory consolidation input [redacted]";
}

/// <summary>Persist these identifiers before sampling. Reconcile ambiguous settlements
/// with ReadReceiptAsync instead of generating another attempt for the same claim.</summary>
public sealed record CodexMemoryPipelineDispatch(CodexMemorySamplingAdmission Admission, Guid SettlementId)
{
    /// <inheritdoc/>
    public override string ToString() => "Memory pipeline dispatch [redacted]";
}

/// <summary>Only definitive sampling outcomes. A null consolidation indicates no fresh grant.</summary>
public sealed record CodexMemoryPipelineResult(IReadOnlyList<CodexMemorySamplingResult> Extractions,
    CodexMemorySamplingResult? Consolidation);

public sealed partial class CodexMacOsSqliteMemoryJobStorage
{
    /// <summary>Explicit, bounded startup pass. The host must authorize each job, persist
    /// dispatch identifiers and enforce budget and revocation in both sampling delegates.
    /// Extraction receives an exact thread and watermark. No background polling or replay.
    /// Consolidation runs only for a pending global job and uses immutable selected outputs.</summary>
    public async Task<CodexMemoryPipelineResult> RunMemoryPipelineAsync(Guid currentThreadId,
        CodexMemoryStartupPolicy policy, DateTimeOffset cutoff,
        Func<CodexMemoryJobKey, CancellationToken, ValueTask> authorizeJob,
        Func<CodexMemoryPipelineDispatch, CancellationToken, ValueTask> recordDispatch,
        Func<CodexMemorySamplingAdmission, CancellationToken, Task<string?>> extract,
        Func<string, string> redact,
        Func<CodexMemorySamplingAdmission, IReadOnlyList<CodexMemoryPipelineInput>, CancellationToken,
            Task<IReadOnlyList<CodexMemoryFile>>> consolidate,
        int maximumInputs = 100, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(authorizeJob);
        ArgumentNullException.ThrowIfNull(recordDispatch);
        ArgumentNullException.ThrowIfNull(extract);
        ArgumentNullException.ThrowIfNull(redact);
        ArgumentNullException.ThrowIfNull(consolidate);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumInputs, 1);
        CheckMaintenanceLimit(maximumInputs);
        if (currentThreadId == Guid.Empty) throw new ArgumentException("Invalid worker.", nameof(currentThreadId));
        var global = new CodexMemoryJobKey(scope, null);
        async ValueTask RequireAccess(CodexMemoryJobKey key, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            await authorizeJob(key, ct).ConfigureAwait(false);
            if (await ReadThreadMemoryModeAsync(currentThreadId, ct).ConfigureAwait(false) != CodexThreadMemoryMode.Enabled ||
                (key.ThreadId is { } sourceId &&
                 await ReadThreadMemoryModeAsync(sourceId, ct).ConfigureAwait(false) != CodexThreadMemoryMode.Enabled))
                throw new UnauthorizedAccessException("Memory processing disabled.");
            ct.ThrowIfCancellationRequested();
        }

        await RequireAccess(new(scope, currentThreadId), cancellationToken).ConfigureAwait(false);
        var jobs = new CodexMemoryJobs(scope, this, RequireAccess, clock);
        var startup = new CodexMemoryStartup(scope, jobs, this, clock);
        var worker = new CodexMemorySamplingWorker(jobs, this, clock);
        var batch = await startup.ClaimAsync(currentThreadId, policy, cancellationToken).ConfigureAwait(false);
        var extractions = new List<CodexMemorySamplingResult>(batch.Claims.Count);
        foreach (var claim in batch.Claims)
        {
            var dispatch = new CodexMemoryPipelineDispatch(claim.CreateAdmission(Guid.NewGuid()), Guid.NewGuid());
            await recordDispatch(dispatch, cancellationToken).ConfigureAwait(false);
            var result = await worker.RunStage1Async(dispatch.Admission, dispatch.SettlementId, async (admission, ct) =>
            {
                await RequireAccess(admission.Key, ct).ConfigureAwait(false);
                var sample = await extract(admission, ct).ConfigureAwait(false);
                await RequireAccess(admission.Key, ct).ConfigureAwait(false);
                return sample;
            }, redact, cancellationToken: cancellationToken).ConfigureAwait(false);
            extractions.Add(result);
        }

        var completed = extractions.AsReadOnly();
        var observed = await jobs.ReadAsync(global, cancellationToken).ConfigureAwait(false);
        if (observed.State is null || observed.State.LastSuccessWatermark >= observed.State.InputWatermark)
            return new(completed, null);
        var planned = jobs.PrepareClaim(observed, currentThreadId, Guid.NewGuid(), policy.Lease ?? TimeSpan.FromHours(1));
        if (planned.Change is not { } change || change.Next.ClaimedWatermark is not { } watermark)
            return new(completed, null);
        CodexMemoryJobReceipt receipt;
        try { receipt = await jobs.ApplyAsync(change, cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new CodexMemoryStartupSettlementException(batch, change, error);
        }
        if (receipt.Settlement != CodexMemoryJobSettlement.Applied) return new(completed, null);
        var phase = new CodexMemoryPipelineDispatch(
            new(global, currentThreadId, change.OperationId, watermark, Guid.NewGuid()), Guid.NewGuid());
        await recordDispatch(phase, cancellationToken).ConfigureAwait(false);
        var outcome = await worker.RunPhase2Async(phase.Admission, phase.SettlementId, async (admission, ct) =>
        {
            await RequireAccess(global, ct).ConfigureAwait(false);
            var selected = await SelectPhase2InputsAsync(cutoff, maximumInputs, ct).ConfigureAwait(false);
            var inputs = new List<CodexMemoryPipelineInput>(selected.Count);
            foreach (var snapshot in selected)
            {
                await RequireAccess(new(scope, snapshot.ThreadId), ct).ConfigureAwait(false);
                var output = await ReadExtractionAsync(snapshot, ct).ConfigureAwait(false);
                if (output is null || output.SourceWatermark != snapshot.SourceWatermark)
                    throw new InvalidDataException("Selected memory extraction expired.");
                inputs.Add(new(snapshot, output));
            }
            await RequireAccess(global, ct).ConfigureAwait(false);
            var files = await consolidate(admission, inputs.AsReadOnly(), ct).ConfigureAwait(false);
            foreach (var snapshot in selected)
                await RequireAccess(new(scope, snapshot.ThreadId), ct).ConfigureAwait(false);
            await RequireAccess(global, ct).ConfigureAwait(false);
            return await StageMemoryArtifactAsync(admission, selected, files, ct).ConfigureAwait(false);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new(completed, outcome);
    }
}
