using System.Collections.ObjectModel;

namespace tryAGI.Codex;

/// <summary>Environment boundaries for model-reachable children. Adapter implementations
/// must start with a cleared environment and add only host-approved values.</summary>
public static class CodexProcessEnvironment
{
    // codex-rs/protocol/src/shell_environment.rs, rust-v0.180.0.
    private static readonly HashSet<string> Restricted = new(StringComparer.OrdinalIgnoreCase)
    {
        "CODEX_EXEC_SERVER_NOISE_AUTH_TOKEN",
        "NODE_REPL_AUTH_TOKEN",
        "CODEX_GUARDIAN_DECISIONS_API_KEY",
        "OPENAI_FEDERATION_RULE_ID",
        "OPENAI_IDENTITY_TOKEN_FILE",
        "OPENAI_IDENTITY_TOKEN_SOURCE",
        "OPENAI_SPIFFE_AUDIENCE",
        "OPENAI_SPIFFE_ID",
        "OPENAI_WORKLOAD_IDENTITY_CONTEXT",
    };

    /// <summary>Whether Rust excludes this name even after an explicit override.
    /// Other names still require independent authorization.</summary>
    public static bool IsNonInheritable(string name) => Restricted.Contains(name);

    internal static IReadOnlyDictionary<string, string?> Capture(IReadOnlyDictionary<string, string?> environment,
        bool windows)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var snapshot = new Dictionary<string, string?>(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        long length = 0;
        var count = 0;
        foreach (var (name, value) in environment)
        {
            if (++count > 256 || string.IsNullOrEmpty(name) || name.Contains('=') || name.Contains('\0') ||
                value?.Contains('\0') == true || (length += (long)name.Length + (value?.Length ?? 0)) > 131072)
                throw new ArgumentException("Invalid or oversized child environment.", nameof(environment));
            if (Restricted.Contains(name)) continue;
            if (!snapshot.TryAdd(name, value))
                throw new ArgumentException("Ambiguous environment variable name.", nameof(environment));
        }
        return new ReadOnlyDictionary<string, string?>(snapshot);
    }
}
