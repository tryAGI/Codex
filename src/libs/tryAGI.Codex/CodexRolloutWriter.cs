using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Atomic append to an authorized, LF-terminated uncompressed rollout.
/// Implementations must compare the whole expected checkpoint (null means absent),
/// preserve the exact prefix, and durably publish the suffix and checkpoint together.
/// Never replace an existing revision or expose partial writes.</summary>
public interface ICodexRolloutAppendStore
{
    /// <summary>False means a definite conflict. On exception reconcile the new revision before retry.</summary>
    Task<bool> TryAppendAsync(CodexRolloutReplayCheckpoint? expected, ReadOnlyMemory<byte> suffix,
        CodexRolloutReplayCheckpoint next, CancellationToken cancellationToken);
}

/// <summary>Export bounded native rollout batches using the same header, identity and
/// ordinal checks as import. No tool dispatch or implicit host storage.</summary>
public static class CodexRolloutWriter
{
    /// <summary>Use only trusted checkpoints for LF-terminated prefixes. A new rollout starts
    /// with session metadata. The host independently verifies any inherited history base.</summary>
    public static async Task<CodexRolloutReplayCheckpoint> AppendAsync(ICodexRolloutAppendStore store,
        Guid threadId, CodexRolloutReplayCheckpoint? expected, string nextRevision,
        IEnumerable<CodexRolloutRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentException.ThrowIfNullOrWhiteSpace(nextRevision);
        if (threadId == Guid.Empty || nextRevision.Length > 512 || nextRevision.Any(char.IsControl))
            throw new ArgumentException("Invalid rollout destination.");
        cancellationToken.ThrowIfCancellationRequested();
        CodexRolloutReplayFence? fence = null;
        if (expected is not null)
        {
            if (expected.Cursor is null || string.IsNullOrWhiteSpace(expected.Cursor.SourceRevision) ||
                expected.Cursor.SourceRevision == nextRevision)
                throw new ArgumentException("A new immutable revision is required.", nameof(nextRevision));
            fence = CodexRolloutReplayFence.RestoreCheckpoint(expected with
            {
                Cursor = expected.Cursor with { SourceRevision = nextRevision },
            }, threadId, nextRevision);
        }

        using var output = new MemoryStream();
        var count = 0;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(record);
            if (++count > 256 || !record.IsKnownType || (fence is not null && record.Type == "session_meta"))
                throw new InvalidDataException("Invalid rollout append batch.");
            var position = output.Length;
            using (var writer = new Utf8JsonWriter(output)) record.WriteTo(writer);
            var length = checked((int)(output.Length - position));
            if (length > CodexRolloutReader.MaximumLineBytes || output.Length + 1 > 32 * 1024 * 1024)
                throw new InvalidDataException("Rollout batch exceeds the export limit.");
            output.WriteByte(10);
            var offset = fence?.Cursor.ByteOffset ?? 0L;
            var line = fence?.Cursor.NextLineNumber ?? 1L;
            var cursor = new CodexRolloutReadCursor(nextRevision, checked(offset + length + 1), checked(line + 1));
            var entry = new CodexRolloutReadEntry(offset, line, cursor, true, CodexRolloutLineStatus.Record,
                output.GetBuffer().AsMemory((int)position, length), record);
            if (fence is null) fence = CodexRolloutReplayFence.Begin(entry, threadId);
            else fence.Observe(entry);
        }
        if (count == 0 || fence is null) throw new ArgumentException("Empty rollout append.", nameof(records));
        var next = fence.CaptureCheckpoint();
        cancellationToken.ThrowIfCancellationRequested();
        if (!await store.TryAppendAsync(expected, output.GetBuffer().AsMemory(0, (int)output.Length), next,
            cancellationToken).ConfigureAwait(false)) throw new CodexThreadConflictException();
        return next;
    }
}
