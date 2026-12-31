using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>One host-selected delegation protocol per native caller. The same binding supplies
/// the model schema and handles admitted calls throughout a turn.</summary>
public sealed class CodexThreadAgentTools
{
    private readonly Func<CodexThreadStore, Guid, bool> matches;
    private readonly IReadOnlyList<JsonElement> tools;
    internal Func<CodexToolCall, bool> Handles { get; }
    internal Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> Execute { get; }

    /// <summary>Install the legacy agent namespace.</summary>
    public CodexThreadAgentTools(CodexAgentToolsV1 binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        matches = binding.Matches;
        tools = binding.Tools;
        Handles = binding.Handles;
        Execute = binding.ExecuteAsync;
    }

    /// <summary>Install the task-path protocol.</summary>
    public CodexThreadAgentTools(CodexAgentToolsV2 binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        matches = binding.Matches;
        tools = binding.Tools;
        Handles = binding.Handles;
        Execute = binding.ExecuteAsync;
    }

    internal IReadOnlyList<JsonElement> Attach(CodexThreadStore store, Guid thread, IReadOnlyList<JsonElement> existing)
    {
        if (!matches(store, thread))
            throw new UnauthorizedAccessException("Delegation binding belongs to another caller or store.");
        var combined = existing.Concat(tools).Select(item => item.Clone()).ToArray();
        CodexToolCalls.Advertised(combined, allowCustom: true);
        return Array.AsReadOnly(combined);
    }
}
