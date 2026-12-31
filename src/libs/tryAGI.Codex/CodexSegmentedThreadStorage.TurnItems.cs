using System.Text.Json;

namespace tryAGI.Codex;

public sealed partial class CodexSegmentedThreadStorage
{
    private static bool IsTurnCollection(CodexThreadHistoryCollection kind) =>
        kind is CodexThreadHistoryCollection.TurnInput or CodexThreadHistoryCollection.TurnOutput
            or CodexThreadHistoryCollection.TurnDispatches;

    private static string TurnField(CodexThreadHistoryCollection kind) => kind switch
    {
        CodexThreadHistoryCollection.TurnInput => "input",
        CodexThreadHistoryCollection.TurnOutput => "output",
        CodexThreadHistoryCollection.TurnDispatches => "dispatches",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static CodexThreadHistoryIndexEntry[]? BuildTurnItems(byte[] bytes)
    {
        var result = new List<CodexThreadHistoryIndexEntry>();
        var identities = new HashSet<Guid>();
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("Missing journal object.");
        var blocks = 0;
        while (ReadProperty(ref reader, out var name))
        {
            if (name != "turns") { reader.Skip(); continue; }
            if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("Expected turn list.");
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("Expected turn.");
                var fields = new HashSet<string>(StringComparer.Ordinal);
                var local = new List<CodexThreadHistoryIndexEntry>();
                var id = Guid.Empty;
                while (ReadProperty(ref reader, out var field))
                {
                    if (!fields.Add(field)) throw new InvalidDataException("Duplicate turn field.");
                    if (field == "id")
                    {
                        if (reader.TokenType != JsonTokenType.String || !reader.TryGetGuid(out id))
                            throw new InvalidDataException("Invalid turn ID.");
                        continue;
                    }
                    var kind = field switch
                    {
                        "input" => CodexThreadHistoryCollection.TurnInput,
                        "output" => CodexThreadHistoryCollection.TurnOutput,
                        "dispatches" => CodexThreadHistoryCollection.TurnDispatches,
                        _ => (CodexThreadHistoryCollection?)null,
                    };
                    if (kind is not { } collection) { reader.Skip(); continue; }
                    if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("Invalid turn records.");
                    AddHistoryArray(ref reader, bytes, collection, local);
                }
                if (id == Guid.Empty || !identities.Add(id) ||
                    !fields.Contains("input") || !fields.Contains("output") || !fields.Contains("dispatches"))
                    throw new InvalidDataException("Invalid or incomplete turn identity.");
                foreach (var entry in local)
                {
                    blocks += entry.Blocks.Length;
                    if (blocks > MaximumIndexEntries) return null;
                    result.Add(entry with { SessionId = id.ToString("D") });
                }
            }
            if (reader.TokenType != JsonTokenType.EndArray) throw new InvalidDataException("Incomplete turn array.");
        }
        return result.ToArray();
    }

    private static void ValidateTurnRanges(CodexThreadHistoryIndexEntry[] history, CodexThreadHistoryIndexEntry[] items)
    {
        var turns = history.SingleOrDefault(e => e.Collection == CodexThreadHistoryCollection.Turns);
        if (items.Length == 0) return;
        if (turns is null) throw new InvalidDataException("Turn item index without turns.");
        var position = 0;
        foreach (var range in items.SelectMany(item => item.Blocks).OrderBy(block => block.Offset))
        {
            while (position < turns.Blocks.Length &&
                turns.Blocks[position].Offset + turns.Blocks[position].Length <= range.Offset)
                position++;
            if (position == turns.Blocks.Length || range.Offset < turns.Blocks[position].Offset ||
                range.Offset + range.Length > turns.Blocks[position].Offset + turns.Blocks[position].Length)
                throw new InvalidDataException("Turn item range outside the turn index.");
        }
    }
}
