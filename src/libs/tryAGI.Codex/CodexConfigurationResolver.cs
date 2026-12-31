using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>The source of an effective raw configuration leaf.</summary>
public sealed record CodexConfigurationValueOrigin(CodexConfigurationLayerKind Kind, string Name);

/// <summary>Host-only merged raw settings and their provenance. This is not an authorization decision
/// or proof that an unknown key has a native execution consumer. Raw settings can contain secrets.</summary>
public sealed record CodexResolvedConfiguration(
    string Revision, JsonElement Config, IReadOnlyDictionary<string, CodexConfigurationValueOrigin> Origins)
{
    /// <summary>Explicit configured feature enablement; null means no override, not disabled.</summary>
    public bool? GetFeatureOverride(string name)
    {
        if (!Config.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Object ||
            !features.TryGetProperty(CodexConfigurationResolver.FeatureName(name), out var value)) return null;
        if (value.ValueKind == JsonValueKind.Object && !value.TryGetProperty(CodexConfigurationResolver.Toggle(name), out value)) return null;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
    }

    /// <inheritdoc />
    public override string ToString() => "CodexResolvedConfiguration [redacted]";
}

/// <summary>Resolves ordered configuration layers without performing I/O, activating features,
/// or granting execution permissions. Origins use escaped JSON pointer paths.</summary>
public static class CodexConfigurationResolver
{
    private static readonly HashSet<string> StructuredFeatures = new(StringComparer.Ordinal)
    {
        "code_mode", "guardianv2", "send_message_to_user_async", "guardianv3", "multi_agent_v2", "network_proxy", "sleep_tool", "runtime_agent_instances"
    };

    /// <summary>Merges trusted layers and records the source of each effective leaf.</summary>
    public static CodexResolvedConfiguration Resolve(CodexThreadConfigurationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrWhiteSpace(snapshot.Revision) || snapshot.Revision.Length > 512 ||
            snapshot.Revision.Any(char.IsControl) || snapshot.Layers.Count > 32)
            throw Invalid("Invalid configuration snapshot.");
        var raw = new JsonObject();
        var origins = new Dictionary<string, CodexConfigurationValueOrigin>(StringComparer.Ordinal);
        var previous = CodexConfigurationLayerKind.Package;
        var bytes = 0;
        foreach (var layer in snapshot.Layers.ToArray())
        {
            if (!Enum.IsDefined(layer.Kind) || layer.Kind < previous || string.IsNullOrWhiteSpace(layer.Name) ||
                layer.Name.Length > 512 || layer.Name.Any(char.IsControl))
                throw Invalid("Configuration layers must be bounded and ordered by precedence.");
            previous = layer.Kind;
            if (!layer.Trusted)
            {
                if (layer.Kind != CodexConfigurationLayerKind.Project)
                    throw Invalid("Only project configuration can be disabled by project trust.");
                continue;
            }
            if (layer.Config.ValueKind != JsonValueKind.Object) throw Invalid("Invalid configuration layer object.");
            bytes = checked(bytes + Encoding.UTF8.GetByteCount(layer.Config.GetRawText()));
            if (bytes > 1_048_576) throw Invalid("Configuration layers exceed their aggregate bound.");
            Validate(layer.Config, 0);
            Merge(raw, CanonicalLayer(layer.Config), "", new(layer.Kind, layer.Name), origins);
        }
        using var document = JsonDocument.Parse(raw.ToJsonString());
        return new(snapshot.Revision, document.RootElement.Clone(),
            new ReadOnlyDictionary<string, CodexConfigurationValueOrigin>(origins));
    }

    private static void Validate(JsonElement value, int depth)
    {
        if (depth > 32) throw Invalid("Configuration nesting exceeds its bound.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                if (!seen.Add(field.Name)) throw Invalid("Duplicate configuration setting.");
                Validate(field.Value, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) Validate(item, depth + 1);
    }

    internal static bool ValidProviderConstraint(JsonProperty requirement)
    {
        static bool Valid(JsonElement value) => value.ValueKind == JsonValueKind.String &&
            value.GetString() is { Length: > 0 and <= 256 } id && !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl);
        return requirement.Name switch
        {
            "required_model_provider" => Valid(requirement.Value),
            "allowed_model_providers" => requirement.Value.ValueKind == JsonValueKind.Array &&
                requirement.Value.GetArrayLength() <= 256 && requirement.Value.EnumerateArray().All(Valid),
            _ => false,
        };
    }

    internal static string Toggle(string name) => name == "send_message_to_user_async" ? "root_agent" : "enabled";
    internal static bool SupportsTable(string name) => StructuredFeatures.Contains(name);

    // features/src/legacy.rs at rust-v0.180.0. Apply only inside feature tables.
    internal static string FeatureName(string key) => key switch
    {
        "connectors" => "apps",
        "enable_experimental_windows_sandbox" => "experimental_windows_sandbox",
        "experimental_use_unified_exec_tool" => "unified_exec",
        "request_permissions" => "exec_permission_approvals",
        "web_search" => "web_search_request",
        "imagegenext" => "image_generation",
        "collab" => "multi_agent",
        "memory_tool" => "memories",
        "telepathy" => "chronicle",
        "codex_hooks" => "hooks",
        _ => key,
    };

    internal static void NormalizeFeatures(JsonObject flags)
    {
        foreach (var (name, value) in flags.ToArray())
        {
            var key = FeatureName(name);
            if (name == key) continue;
            if (flags.TryGetPropertyValue(key, out var existing))
            {
                if (!JsonNode.DeepEquals(existing, value))
                    throw Invalid("Conflicting feature names in one configuration layer.");
                flags.Remove(name);
                continue;
            }
            flags.Remove(name);
            flags[key] = value;
        }
    }

    // Normalize before overlay so an upper alias can replace a lower canonical value.
    private static JsonElement CanonicalLayer(JsonElement layer)
    {
        if (!(layer.TryGetProperty("tui", out _) || layer.TryGetProperty("agents", out _) ||
              layer.TryGetProperty("memories", out _) || layer.TryGetProperty("features", out _) ||
              layer.TryGetProperty("profiles", out _))) return layer;
        var root = JsonNode.Parse(layer.GetRawText())?.AsObject() ?? throw Invalid("Expected configuration.");
        if (root["features"] is JsonObject flags) NormalizeFeatures(flags);
        if (root["profiles"] is JsonObject profiles)
            foreach (var profile in profiles)
                if (profile.Value is JsonObject settings && settings["features"] is JsonObject overrides)
                    NormalizeFeatures(overrides);
        Rename("agents", "max_threads", "max_concurrent_threads_per_session");
        Rename("memories", "no_memories_if_mcp_or_web_search", "disable_on_external_context");
        Rename("tui", "whimsy", "starfield", "effects");
        using var doc = JsonDocument.Parse(root.ToJsonString());
        return doc.RootElement.Clone();

        void Rename(string section, string legacy, string canonical, string? parent = null)
        {
            if (root[section] is not JsonObject table || !table.TryGetPropertyValue(legacy, out var value)) return;
            table.Remove(legacy);
            if (parent is not null)
            {
                if (!table.ContainsKey(parent)) table[parent] = new JsonObject();
                if (table[parent] is not JsonObject nested) return;
                table = nested;
            }
            if (!table.ContainsKey(canonical)) table[canonical] = value;
        }
    }

    private static string DomainKey(string value)
    {
        var host = value.Trim();
        if (host.StartsWith('[') && host.IndexOf(']') is > 0 and var end) host = host[1..end];
        else if (host.IndexOf(':') is >= 0 and var colon && colon == host.LastIndexOf(':')) host = host[..colon];
        host = string.Create(host.Length, host, static (buffer, input) =>
        {
            for (var i = 0; i < input.Length; i++)
                buffer[i] = input[i] is >= 'A' and <= 'Z' ? (char)(input[i] + 32) : input[i];
        }).TrimEnd('.');
        var scope = host.IndexOf("%25", StringComparison.Ordinal);
        return scope > 0 && System.Net.IPAddress.TryParse(host[..scope], out _)
            ? host[..scope] + "%" + host[(scope + 3)..] : host;
    }

    // Compare configured source names only. Rust evaluates an existing provider's
    // replacement env list before removing lower providers that claim the same source.
    private static void ReconcileProviders(JsonObject target, JsonElement overlay, string path,
        Dictionary<string, CodexConfigurationValueOrigin> origins)
    {
        var owners = new Dictionary<string, string?>(StringComparer.Ordinal);
        static string Fold(string key) => string.Create(key.Length, key, static (buffer, input) =>
        {
            for (var i = 0; i < input.Length; i++)
                buffer[i] = input[i] is >= 'a' and <= 'z' ? (char)(input[i] - 32) : input[i];
        });
        foreach (var provider in overlay.EnumerateObject())
        {
            if (provider.Value.ValueKind != JsonValueKind.Object ||
                !provider.Value.TryGetProperty("env", out var names) || names.ValueKind != JsonValueKind.Array) continue;
            foreach (var name in names.EnumerateArray())
            {
                if (name.ValueKind != JsonValueKind.String || name.GetString() is not { } value) continue;
                var key = Fold(value);
                if (owners.TryGetValue(key, out var existing) && existing != provider.Name) owners[key] = null;
                else owners[key] = provider.Name;
            }
        }
        if (owners.Count == 0) return;
        foreach (var (id, provider) in target.ToArray())
        {
            bool Conflicts(string name) => owners.TryGetValue(Fold(name), out var owner) && owner != id;
            var conflict = overlay.TryGetProperty(id, out var replacement) && replacement.ValueKind == JsonValueKind.Object
                && replacement.TryGetProperty("env", out var names)
                ? names.ValueKind == JsonValueKind.Array && names.EnumerateArray().Any(item =>
                    item.ValueKind == JsonValueKind.String && item.GetString() is { } name && Conflicts(name))
                : provider is JsonObject table && table["env"] is JsonArray prior && prior.Any(item =>
                    item is JsonValue value && value.TryGetValue<string>(out var name) && Conflicts(name));
            if (conflict) RemoveMember(target, path, id, origins);
        }
    }

    private static void Merge(JsonObject target, JsonElement source, string path, CodexConfigurationValueOrigin origin,
        Dictionary<string, CodexConfigurationValueOrigin> origins, bool overlay = false)
    {
        const string credentials = "/credentials";
        if (overlay && path.EndsWith(credentials, StringComparison.Ordinal) && IsStructuredFeature(path[..^credentials.Length]))
            ReconcileProviders(target, source, path, origins);
        var domains = path == "/application/network/domains" ||
            (path.StartsWith("/permissions/", StringComparison.Ordinal) && path.EndsWith("/network/domains", StringComparison.Ordinal) &&
             path.Count(ch => ch == '/') == 4);
        var filters = path == "/shell_environment_policy/filters";
        // Rust normalizes both maps only when merging two tables. A single layer retains spelling.
        string Key(string input) => domains ? DomainKey(input) : input.ToLowerInvariant();
        var normalize = overlay && (domains || filters);
        if (normalize)
        {
            var prior = target.ToArray();
            target.Clear();
            var saved = new Dictionary<string, CodexConfigurationValueOrigin>(StringComparer.Ordinal);
            foreach (var pair in prior)
            {
                var oldPath = Child(path, pair.Key);
                var newPath = Child(path, Key(pair.Key));
                MoveOrigins(pair.Value, oldPath, newPath);
                target[Key(pair.Key)] = pair.Value;
            }
            foreach (var pair in saved) origins[pair.Key] = pair.Value;

            void MoveOrigins(JsonNode? node, string from, string to)
            {
                if (origins.Remove(from, out var sourceOrigin)) saved[to] = sourceOrigin;
                if (node is JsonObject table)
                    foreach (var child in table)
                        MoveOrigins(child.Value, Child(from, child.Key), Child(to, child.Key));
            }
        }
        foreach (var field in source.EnumerateObject())
        {
            var key = normalize ? Key(field.Name) : field.Name;
            var pointer = Child(path, key);
            var incoming = field.Value;
            target.TryGetPropertyValue(key, out var existing);

            // The pinned Rust merge treats structured feature booleans as an update of
            // the toggle member rather than replacing the whole feature configuration.
            if (IsStructuredFeature(pointer))
            {
                if (existing is JsonValue scalar && scalar.TryGetValue<bool>(out var enabled) &&
                    incoming.ValueKind == JsonValueKind.Object)
                {
                    origins.Remove(pointer, out var inheritedOrigin);
                    if (inheritedOrigin is not null) origins[Child(pointer, Toggle(key))] = inheritedOrigin;
                    existing = new JsonObject { [Toggle(key)] = enabled };
                    target[key] = existing;
                }
                else if (existing is JsonObject feature && incoming.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    var enabledPath = Child(pointer, Toggle(key));
                    if (feature.TryGetPropertyValue(Toggle(key), out var oldEnabled)) RemoveOrigins(oldEnabled, enabledPath, origins);
                    feature[Toggle(key)] = incoming.GetBoolean();
                    origins.Remove(pointer);
                    origins[enabledPath] = origin;
                    continue;
                }
            }

            // This provider selection is an indivisible identity, not a recursive overlay.
            if (pointer == "/tui/status_line_provider")
            {
                if (origin.Kind is CodexConfigurationLayerKind.Package or CodexConfigurationLayerKind.Project) continue;
                RemoveOrigins(existing, pointer, origins);
                var value = JsonNode.Parse(incoming.GetRawText());
                target[key] = value;
                RecordOrigins(value, pointer, origin, origins);
                continue;
            }
            if (pointer == "/tui" && origin.Kind is CodexConfigurationLayerKind.Package or CodexConfigurationLayerKind.Project &&
                incoming.ValueKind == JsonValueKind.Object && incoming.EnumerateObject().All(value => value.Name == "status_line_provider"))
                continue;

            if (incoming.ValueKind == JsonValueKind.Object)
            {
                if (existing is not JsonObject nested)
                {
                    RemoveOrigins(existing, pointer, origins);
                    nested = new JsonObject();
                    target[key] = nested;
                }
                // Replacing the filter representation also removes incompatible lower fields.
                if (pointer == "/shell_environment_policy")
                {
                    if (incoming.TryGetProperty("filters", out _))
                    {
                        RemoveMember(nested, pointer, "exclude", origins);
                        RemoveMember(nested, pointer, "include_only", origins);
                    }
                    else if (incoming.TryGetProperty("exclude", out _) || incoming.TryGetProperty("include_only", out _))
                        RemoveMember(nested, pointer, "filters", origins);
                }
                Merge(nested, incoming, pointer, origin, origins, existing is JsonObject);
                if (nested.Count == 0)
                {
                    if (!origins.ContainsKey(pointer)) origins[pointer] = origin;
                }
                else origins.Remove(pointer);
            }
            else
            {
                RemoveOrigins(existing, pointer, origins);
                target[key] = JsonNode.Parse(incoming.GetRawText());
                origins[pointer] = origin;
            }
        }
    }

    private static bool IsStructuredFeature(string pointer)
    {
        var parts = pointer.Split('/');
        return (parts.Length == 3 && parts[1] == "features" ||
                parts.Length == 5 && parts[1] == "profiles" && parts[3] == "features") &&
            StructuredFeatures.Contains(parts[^1]);
    }

    private static string Child(string path, string key) =>
        path + "/" + key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static void RemoveMember(JsonObject target, string path, string key,
        Dictionary<string, CodexConfigurationValueOrigin> origins)
    {
        if (target.TryGetPropertyValue(key, out var value))
        {
            RemoveOrigins(value, Child(path, key), origins);
            target.Remove(key);
        }
    }

    private static void RemoveOrigins(JsonNode? node, string pointer, Dictionary<string, CodexConfigurationValueOrigin> origins)
    {
        origins.Remove(pointer);
        if (node is JsonObject table)
            foreach (var field in table) RemoveOrigins(field.Value, Child(pointer, field.Key), origins);
    }

    private static void RecordOrigins(JsonNode? node, string pointer, CodexConfigurationValueOrigin origin,
        Dictionary<string, CodexConfigurationValueOrigin> origins)
    {
        if (node is JsonObject table && table.Count != 0)
            foreach (var field in table) RecordOrigins(field.Value, Child(pointer, field.Key), origin, origins);
        else origins[pointer] = origin;
    }

    private static CodexThreadRpcException Invalid(string message) => new(-32602, message);
}
