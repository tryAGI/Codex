using System.Security.Cryptography;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Identity of closed history only. No active boundary, model scope or dispatch
/// authority is implied. Revalidate the current revision before installing a projection.</summary>
public sealed record CodexIndexedCompactionPrefix(Guid ThreadId, long Revision, string DocumentSha256,
    int ThroughTurnCount, string HistorySha256);

public sealed partial class CodexSegmentedThreadStorage
{
    public sealed partial class HistorySnapshot
    {
        /// <summary>Compute the native compaction digest from verified v5 blocks without
        /// loading the document. The byte budget counts whole selected blocks, including
        /// records beyond the last requested turn in the final block. Carryover has a
        /// separate aggregate bound. Never dispatches or edits the journal.</summary>
        public async Task<CodexIndexedCompactionPrefix> ReadCompactionPrefixAsync(int throughTurnCount,
            long maximumBlockBytes, CancellationToken cancellationToken = default)
        {
            if (maximumBlockBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumBlockBytes));
            cancellationToken.ThrowIfCancellationRequested();
            if (owner.ReadRoot(id, root).Manifest is not { Version: 5, HistoryIndex: { } index } manifest)
                throw new NotSupportedException("Compaction requires a v5 indexed snapshot.");
            var turns = index.SingleOrDefault(e => e.Collection == CodexThreadHistoryCollection.Turns);
            if (throughTurnCount < 0 || throughTurnCount > (turns?.Count ?? 0))
                throw new ArgumentOutOfRangeException(nameof(throughTurnCount));

            async Task<JsonDocument> ReadBlockAsync(CodexThreadHistoryBlock block)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (block.Length > MaximumHistoryReadBytes || block.Length > maximumBlockBytes)
                    throw new InvalidOperationException("Compaction history budget exceeded.");
                maximumBlockBytes -= block.Length;
                var bytes = await owner.ReadHistoryRangeAsync(id, manifest, block, cancellationToken).ConfigureAwait(false);
                return ParseHistoryRange(bytes, block.Count);
            }

            // The inline journal prepends fork carryover to the sessions in source order.
            var pending = new Dictionary<int, List<JsonElement>>();
            int remaining = MaximumHistoryReadBytes;
            if (throughTurnCount > 0)
            {
                foreach (var entry in index.Where(e => e.Collection == CodexThreadHistoryCollection.InheritedRealtimeCarryover)
                    .Concat(index.Where(e => e.Collection == CodexThreadHistoryCollection.RealtimeCarryover)))
                {
                    foreach (var block in entry.Blocks)
                    {
                        if (block.Length > remaining)
                            throw new InvalidOperationException("Compaction carryover budget exceeded.");
                        remaining -= block.Length;
                        using var records = await ReadBlockAsync(block).ConfigureAwait(false);
                        foreach (var row in records.RootElement.EnumerateArray())
                        {
                            var item = row.Deserialize(CodexThreadJson.Default.CodexStoredRealtimeCarryover)
                                ?? throw new InvalidDataException("Missing carryover record.");
                            if (item.BeforeTurnCount < 0 || item.BeforeTurnCount > (turns?.Count ?? 0) ||
                                (entry.SessionId is not null && item.SessionId != entry.SessionId))
                                throw new InvalidDataException("Invalid carryover scope.");
                            if (item.BeforeTurnCount >= throughTurnCount) continue;
                            if (!pending.TryGetValue(item.BeforeTurnCount, out var list))
                                pending.Add(item.BeforeTurnCount, list = []);
                            list.Add(item.Input.Clone());
                        }
                    }
                }
            }

            using var digest = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, digest, CryptoStreamMode.Write);
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartArray();
                var inherited = index.SingleOrDefault(e => e.Collection == CodexThreadHistoryCollection.InheritedAgentHistory);
                if (inherited is not null)
                {
                    writer.WriteStartArray();
                    foreach (var block in inherited.Blocks)
                    {
                        using var items = await ReadBlockAsync(block).ConfigureAwait(false);
                        foreach (var item in items.RootElement.EnumerateArray()) item.WriteTo(writer);
                        writer.Flush();
                    }
                    writer.WriteEndArray();
                }
                int ordinal = 0;
                foreach (var block in turns?.Blocks ?? [])
                {
                    if (ordinal == throughTurnCount) break;
                    using var page = await ReadBlockAsync(block).ConfigureAwait(false);
                    foreach (var row in page.RootElement.EnumerateArray())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var turn = row.Deserialize(CodexThreadJson.Default.CodexStoredTurn)
                            ?? throw new InvalidDataException("Missing native turn.");
                        pending.Remove(ordinal, out var inputs);
                        CodexThreadCompaction.WriteClosedTurn(writer, turn, inputs ?? []);
                        if (++ordinal == throughTurnCount) break;
                    }
                }
                if (ordinal != throughTurnCount || pending.Count != 0)
                    throw new InvalidDataException("Truncated compaction prefix.");
                writer.WriteEndArray();
            }
            cancellationToken.ThrowIfCancellationRequested();
            stream.FlushFinalBlock();
            return new(id, Revision, DocumentSha256, throughTurnCount,
                Convert.ToHexStringLower(digest.Hash ?? throw new InvalidOperationException("Missing history digest.")));
        }
    }
}
