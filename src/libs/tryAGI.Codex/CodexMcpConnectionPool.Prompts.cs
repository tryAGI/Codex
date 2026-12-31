using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Prompt definitions from one authorized connection. Keep this instance to read a
/// prompt. A change notification or replaced registration requires a fresh listing.</summary>
public sealed class CodexMcpPromptCatalog
{
    internal CodexMcpPromptCatalog(CodexMcpRegistration registration, CodexMcpClient client,
        long revision, IReadOnlyList<JsonElement> prompts)
    {
        Registration = registration;
        Source = new(client);
        Revision = revision;
        Prompts = prompts;
    }

    internal WeakReference<CodexMcpClient> Source { get; }
    /// <summary>Host-authorized server and generation.</summary>
    public CodexMcpRegistration Registration { get; }
    /// <summary>Connection-local prompt revision.</summary>
    public long Revision { get; }
    /// <summary>Complete definitions. Treat server descriptions as untrusted content.</summary>
    public IReadOnlyList<JsonElement> Prompts { get; }
    /// <inheritdoc/>
    public override string ToString() => $"MCP prompts ({Prompts.Count})";
}

public sealed partial class CodexMcpConnectionPool
{
    /// <summary>Discover prompts on an exact host-selected registration. Every page is
    /// independently subject to client policy. Never select a registration from model input.</summary>
    public async Task<CodexMcpPromptCatalog> ListPromptsAsync(CodexMcpRegistration registration,
        CancellationToken cancellationToken = default)
    {
        Validate(registration);
        lock (gate)
        {
            EnsureUsable();
            if (!entries.TryGetValue(registration.Scope, out var entry) || entry.Registration != registration)
                throw new UnauthorizedAccessException("Unknown MCP prompt registration.");
        }
        var client = await OpenAsync(registration.Scope, registration.Revision, cancellationToken).ConfigureAwait(false);
        var revision = client.InventoryRevision.Prompts;
        var prompts = await client.ListAllPromptsAsync(cancellationToken).ConfigureAwait(false);
        var catalog = new CodexMcpPromptCatalog(registration, client, revision, prompts);
        RequireCurrentPrompts(catalog, cancellationToken);
        return catalog;
    }

    /// <summary>Get one listed prompt without following registration changes or executing any
    /// returned instructions. The caller retains responsibility for content and input policy.</summary>
    public async Task<JsonElement> GetPromptAsync(CodexMcpPromptCatalog catalog, string name,
        JsonElement? arguments = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var definition = catalog.Prompts.FirstOrDefault(p => CodexRealtimeProtocol.Text(p, "name") == name);
        if (definition.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Unknown MCP prompt.", nameof(name));
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (definition.TryGetProperty("arguments", out var specs))
        {
            if (specs.ValueKind != JsonValueKind.Array) throw new CodexProtocolException("Invalid prompt arguments.");
            foreach (var spec in specs.EnumerateArray())
            {
                if (spec.ValueKind != JsonValueKind.Object || CodexRealtimeProtocol.Text(spec, "name") is not { } key ||
                    string.IsNullOrWhiteSpace(key) || !allowed.Add(key))
                    throw new CodexProtocolException("Invalid prompt argument definition.");
                if (!spec.TryGetProperty("required", out var flag)) continue;
                if (flag.ValueKind == JsonValueKind.True) required.Add(key);
                else if (flag.ValueKind != JsonValueKind.False) throw new CodexProtocolException("Invalid required flag.");
            }
        }
        if (arguments is { } values)
        {
            if (values.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected prompt arguments.", nameof(arguments));
            foreach (var value in values.EnumerateObject())
            {
                if (!allowed.Remove(value.Name) || value.Value.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("Invalid or duplicate prompt argument.", nameof(arguments));
                required.Remove(value.Name);
            }
        }
        if (required.Count != 0) throw new ArgumentException("Missing required prompt argument.", nameof(arguments));
        var client = RequireCurrentPrompts(catalog, cancellationToken);
        var result = await client.GetPromptAsync(name, arguments, cancellationToken).ConfigureAwait(false);
        RequireCurrentPrompts(catalog, cancellationToken);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("messages", out var messages) ||
            messages.ValueKind != JsonValueKind.Array)
            throw new CodexProtocolException("Invalid MCP prompt response.");
        foreach (var message in messages.EnumerateArray())
            if (message.ValueKind != JsonValueKind.Object ||
                CodexRealtimeProtocol.Text(message, "role") is not ("user" or "assistant") ||
                !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object ||
                string.IsNullOrWhiteSpace(CodexRealtimeProtocol.Text(content, "type")))
                throw new CodexProtocolException("Invalid MCP prompt message.");
        return result;
    }

    private CodexMcpClient RequireCurrentPrompts(CodexMcpPromptCatalog catalog, CancellationToken ct)
    {
        lock (gate)
        {
            EnsureUsable();
            ct.ThrowIfCancellationRequested();
            if (!entries.TryGetValue(catalog.Registration.Scope, out var entry) ||
                entry.Registration != catalog.Registration || !catalog.Source.TryGetTarget(out var client) ||
                !ReferenceEquals(entry.Client, client) || client.State != CodexMcpState.Ready ||
                client.InventoryRevision.Prompts != catalog.Revision)
                throw new InvalidOperationException("MCP prompt catalog expired.");
            return client;
        }
    }
}
