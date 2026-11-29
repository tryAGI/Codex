using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Immutable, value-comparable settings collection; identical imports do not restart live voice.</summary>
[JsonConverter(typeof(CodexRealtimeInitialItems.Converter))]
public sealed class CodexRealtimeInitialItems : IReadOnlyList<CodexRealtimeInitialItem>, IEquatable<CodexRealtimeInitialItems>
{
    private readonly CodexRealtimeInitialItem[] items;
    /// <summary>Create an immutable, validated copy of the seed messages.</summary>
    public CodexRealtimeInitialItems(IEnumerable<CodexRealtimeInitialItem> items)
    {
        this.items = items.ToArray();
        CodexRealtimeStartupContext.ValidateInitialItems(this.items);
    }
    /// <summary>Number of initial messages.</summary>
    public int Count => items.Length;
    /// <summary>Get the message at the specified index.</summary>
    public CodexRealtimeInitialItem this[int index] => items[index];
    /// <summary>Enumerate the initial messages.</summary>
    public IEnumerator<CodexRealtimeInitialItem> GetEnumerator() => ((IEnumerable<CodexRealtimeInitialItem>)items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    /// <summary>Compare initial messages by value.</summary>
    public bool Equals(CodexRealtimeInitialItems? other) => other is not null && items.SequenceEqual(other.items);
    /// <summary>Compare initial messages by value.</summary>
    public override bool Equals(object? obj) => obj is CodexRealtimeInitialItems other && Equals(other);
    /// <summary>Get a hash of the initial message values.</summary>
    public override int GetHashCode() { var hash = new HashCode(); foreach (var item in items) hash.Add(item); return hash.ToHashCode(); }
    /// <summary>JSON converter for the bounded initial-message array.</summary>
    public sealed class Converter : JsonConverter<CodexRealtimeInitialItems>
    {
        /// <summary>Read and validate a JSON array of initial messages.</summary>
        public override CodexRealtimeInitialItems Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("initialItems must be an array.");
            var roleName = options.PropertyNamingPolicy?.ConvertName(nameof(CodexRealtimeInitialItem.Role)) ?? nameof(CodexRealtimeInitialItem.Role);
            var textName = options.PropertyNamingPolicy?.ConvertName(nameof(CodexRealtimeInitialItem.Text)) ?? nameof(CodexRealtimeInitialItem.Text);
            var result = new List<CodexRealtimeInitialItem>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new JsonException("initialItems entries must be objects.");
                string? role = null; string? text = null; var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in item.EnumerateObject())
                {
                    if (!seen.Add(property.Name) || property.Value.ValueKind != JsonValueKind.String) throw new JsonException("Invalid initial message property.");
                    if (property.Name == roleName) role = property.Value.GetString();
                    else if (property.Name == textName) text = property.Value.GetString();
                    else throw new JsonException("Unknown initial message property.");
                }
                if (role is null || text is null) throw new JsonException("Initial messages require role and text.");
                result.Add(new(role, text));
                if (result.Count > CodexRealtimeStartupContext.MaximumInitialItems) throw new JsonException("Too many initial messages.");
            }
            return new(result);
        }
        /// <summary>Write the initial-message array.</summary>
        public override void Write(Utf8JsonWriter writer, CodexRealtimeInitialItems value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var item in value.items)
            {
                writer.WriteStartObject();
                writer.WriteString(options.PropertyNamingPolicy?.ConvertName(nameof(CodexRealtimeInitialItem.Role)) ?? nameof(CodexRealtimeInitialItem.Role), item.Role);
                writer.WriteString(options.PropertyNamingPolicy?.ConvertName(nameof(CodexRealtimeInitialItem.Text)) ?? nameof(CodexRealtimeInitialItem.Text), item.Text);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
    }
}
