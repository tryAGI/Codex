using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Host-verified role file from the same snapshot, keyed by layer index and
/// slash-separated path relative to the config folder. Supply parsed TOML as JSON.
/// File access and validation of execution settings remain with the authenticated host.</summary>
public sealed record CodexAgentRoleFile(int LayerIndex, string Path, JsonElement Config)
{
    /// <inheritdoc />
    public override string ToString() => "CodexAgentRoleFile [redacted]";
}

/// <summary>Role metadata. The source identifies the inherited settings file, never a permission grant.</summary>
public sealed record CodexAgentRole(string Description, IReadOnlyList<string>? NicknameCandidates,
    CodexAgentRoleFile? Source);

/// <summary>Resolved roles and content-free diagnostics for ignored definitions.</summary>
public sealed record CodexAgentRoles(IReadOnlyDictionary<string, CodexAgentRole> Roles,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Resolve declarations and recursively discovered agents/**/*.toml entries without filesystem access.</summary>
    public static CodexAgentRoles Resolve(CodexThreadConfigurationSnapshot snapshot,
        IReadOnlyList<CodexAgentRoleFile>? files = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        snapshot = snapshot with { Layers = snapshot.Layers.ToArray() };
        _ = CodexConfigurationResolver.Resolve(snapshot);
        var roles = new SortedDictionary<string, CodexAgentRole>(StringComparer.Ordinal);
        var warnings = new List<string>();
        var index = new Dictionary<(int Layer, string Path), CodexAgentRoleFile>();
        var bytes = 0L;
        files ??= [];
        if (files.Count > 1024) throw new ArgumentException("Too many role files.", nameof(files));
        foreach (var file in files)
        {
            if ((uint)file.LayerIndex >= (uint)snapshot.Layers.Count)
                throw new ArgumentException("Unknown role layer.", nameof(files));
            if (!snapshot.Layers[file.LayerIndex].Trusted) continue;
            var path = Key(file.Path);
            if (path is null || !index.TryAdd((file.LayerIndex, path), file with { Config = file.Config.Clone() }))
                throw new ArgumentException("Invalid or duplicate role file.", nameof(files));
            bytes += Encoding.UTF8.GetByteCount(file.Config.GetRawText());
            if (bytes > 1_048_576) throw new ArgumentException("Role files exceed their aggregate bound.", nameof(files));
        }

        for (var i = 0; i < snapshot.Layers.Count; i++)
        {
            var layer = snapshot.Layers[i];
            if (!layer.Trusted) continue;
            var used = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            void Add(string name, Fields fields, CodexAgentRoleFile? source)
            {
                if (!names.Add(name)) { warnings.Add("duplicate_role"); return; }
                roles.TryGetValue(name, out var previous);
                var description = fields.Description ?? previous?.Description;
                if (description is null) { warnings.Add("missing_description"); return; }
                roles[name] = new(description, fields.Names ?? previous?.NicknameCandidates, source ?? previous?.Source);
            }

            if (layer.Config.TryGetProperty("agents", out var agents))
            {
                if (agents.ValueKind != JsonValueKind.Object) warnings.Add("invalid_agents");
                else foreach (var entry in agents.EnumerateObject().OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    if (entry.Name is "enabled" or "max_threads" or "max_concurrent_threads_per_session"
                        or "max_depth" or "default_subagent_model" or "default_subagent_reasoning_effort"
                        or "job_max_runtime_seconds" or "interrupt_message") continue;
                    var name = entry.Name;
                    var value = entry.Value;
                    if (string.IsNullOrWhiteSpace(name) || Parse(value) is not { } fields ||
                        value.EnumerateObject().Any(p => p.Name is not ("description" or "nickname_candidates" or "config_file")))
                    {
                        warnings.Add("invalid_declaration");
                        continue;
                    }
                    CodexAgentRoleFile? source = null;
                    if (value.TryGetProperty("config_file", out var reference))
                    {
                        if (reference.ValueKind != JsonValueKind.String || Key(reference.GetString()) is not { } key ||
                            !index.TryGetValue((i, key), out source) || Parse(source.Config) is not { } fileFields)
                        {
                            warnings.Add("invalid_reference");
                            continue;
                        }
                        used.Add(key);
                        name = fileFields.Name ?? name;
                        fields = new(name, fileFields.Description ?? fields.Description, fileFields.Names ?? fields.Names);
                    }
                    Add(name, fields, source);
                }
            }
            foreach (var item in index.Where(p => p.Key.Layer == i).OrderBy(p => p.Key.Path, StringComparer.Ordinal))
            {
                var path = item.Key.Path;
                if (!path.StartsWith("agents/", StringComparison.Ordinal) ||
                    !path.EndsWith(".toml", StringComparison.Ordinal) || used.Contains(path)) continue;
                if (Parse(item.Value.Config, discovered: true) is { Name: { } name } fields)
                    Add(name, fields, item.Value);
                else warnings.Add("invalid_discovered_role");
            }
        }
        return new(new ReadOnlyDictionary<string, CodexAgentRole>(roles), warnings.AsReadOnly());
    }

    private static string? Key(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Any(char.IsControl)) return null;
        path = path.Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        return path.Split('/').Any(p => p is "" or "." or "..") ? null : path;
    }

    private sealed record Fields(string? Name, string? Description, IReadOnlyList<string>? Names);

    private static Fields? Parse(JsonElement value, bool discovered = false)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
        {
            if (!seen.Add(field.Name)) return null;
            if (field.Name is "name" or "description" or "developer_instructions" &&
                field.Value.ValueKind != JsonValueKind.String) return null;
        }
        if (value.TryGetProperty("developer_instructions", out var instructions)
            ? string.IsNullOrWhiteSpace(instructions.GetString()) : discovered) return null;
        var name = value.TryGetProperty("name", out var n) ? n.GetString()?.Trim() : null;
        var description = value.TryGetProperty("description", out var d) ? d.GetString()?.Trim() : null;
        if (description is "") return null;
        List<string>? names = null;
        if (value.TryGetProperty("nickname_candidates", out var candidates))
        {
            if (candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0) return null;
            names = [];
            seen.Clear();
            foreach (var candidate in candidates.EnumerateArray())
            {
                if (candidate.ValueKind != JsonValueKind.String || candidate.GetString()?.Trim() is not { Length: > 0 } s ||
                    !seen.Add(s) || s.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (' ' or '-' or '_'))) return null;
                names.Add(s);
            }
        }
        return new(name is "" ? null : name, description, names?.AsReadOnly());
    }
}
