using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Exact permission decision presented to the host. The response contains only requested
/// sections. The host must enforce all filesystem, network, deny and strict-review constraints.</summary>
public sealed record CodexPermissionCheck(CodexApprovalRecord Request, string ActorId, string WorkingDirectory,
    string CurrentTurnId, JsonElement Permissions, bool SessionScope, bool StrictAutoReview)
{
    /// <inheritdoc />
    public override string ToString() => "CodexPermissionCheck [redacted]";
}

/// <summary>Ephemeral turn and session grants bound to one authenticated approval bridge.
/// Revocation prevents future admissions. It cannot cancel work already admitted by the host.
/// A restart discards grants and never replays a consumed decision.</summary>
public sealed class CodexScopedPermissions : IDisposable
{
    private readonly CodexApprovalRpcBridge bridge;
    private readonly CodexApprovalStore store;
    private readonly string thread;
    private readonly string? environment;
    private readonly string cwd;
    private readonly Func<CodexPermissionCheck, CancellationToken, ValueTask<bool>> authorize;
    private readonly Dictionary<Guid, CodexPermissionCheck> grants = [];
    private readonly object gate = new();
    private string? turn;
    private long generation;
    private bool disposed;

    internal CodexScopedPermissions(CodexApprovalRpcBridge bridge, CodexApprovalStore store,
        string thread, string? environment, string cwd,
        Func<CodexPermissionCheck, CancellationToken, ValueTask<bool>> authorize)
    {
        this.bridge = bridge;
        this.store = store;
        this.thread = thread;
        this.environment = environment;
        this.cwd = cwd;
        this.authorize = authorize;
    }

    /// <summary>Enter an authenticated turn. A change discards previous turn grants and in-flight decisions.</summary>
    public void BeginTurn(string turnId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(turnId);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (turn == turnId) return;
            turn = turnId;
            generation++;
            foreach (var pair in grants)
                if (!pair.Value.SessionScope || !store.IsUnexpired(pair.Value.Request)) grants.Remove(pair.Key);
        }
    }

    /// <summary>Admit an authenticated response to a previously registered permission request.
    /// Supports exact requested sections or a subset of sections, never an expanded section.
    /// Use the bridge's ordinary response method to decline an empty grant.</summary>
    public async Task<Guid> GrantAsync(JsonElement requestId, CodexApprovalAction action, long revision,
        string actorId, JsonElement parameters, JsonElement response, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorId);
        cancellationToken.ThrowIfCancellationRequested();
        long epoch;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (turn is null || action.TurnId != turn || action.ThreadId != thread || action.EnvironmentId != environment)
                throw Denied();
            epoch = generation;
        }
        parameters = parameters.Clone();
        response = response.Clone();
        var pending = await bridge.MatchPermissionsAsync(requestId, action, revision, parameters, response,
            cancellationToken).ConfigureAwait(false);
        if (Text(parameters, "cwd") != cwd) throw Denied();
        Only(parameters, "threadId", "turnId", "itemId", "environmentId", "startedAtMs", "permissions", "cwd", "reason");
        var requested = parameters.GetProperty("permissions");
        var granted = response.GetProperty("permissions");
        ValidateProfile(requested);
        ValidateProfile(granted);
        if (requested.TryGetProperty("fileSystem", out var filesystem) && filesystem.ValueKind != JsonValueKind.Null &&
            !granted.TryGetProperty("fileSystem", out _)) throw Denied();
        foreach (var section in granted.EnumerateObject())
            if (!requested.TryGetProperty(section.Name, out var original) || !JsonElement.DeepEquals(original, section.Value))
                throw Denied();
        var session = response.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
            scope.GetString() == "session";
        var strict = response.TryGetProperty("strictAutoReview", out var review) && review.ValueKind == JsonValueKind.True;
        var check = new CodexPermissionCheck(pending, actorId, cwd, action.TurnId ?? throw Denied(), granted, session, strict);
        if (!await authorize(check, cancellationToken).ConfigureAwait(false)) throw Denied();
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate) if (disposed || generation != epoch) throw Denied();
        var consumed = await store.ConsumePermissionDecisionAsync(pending, actorId, cancellationToken).ConfigureAwait(false);
        check = check with { Request = consumed };
        if (!await authorize(check, cancellationToken).ConfigureAwait(false)) throw Denied();
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (disposed || generation != epoch || !store.IsUnexpired(consumed)) throw Denied();
            grants.Add(consumed.Id, check);
            return consumed.Id;
        }
    }

    /// <summary>Resolve one grant for one immediate use. The host must recheck its execution
    /// boundary and enforce the returned constraints. Never cache this result as authority.</summary>
    public async ValueTask<CodexPermissionCheck> ResolveAsync(Guid grantId, string turnId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CodexPermissionCheck check;
        long epoch;
        lock (gate)
        {
            if (disposed || turnId != turn || !grants.TryGetValue(grantId, out var grant) ||
                !store.IsUnexpired(grant.Request)) throw Denied();
            check = grant with { CurrentTurnId = turnId };
            epoch = generation;
        }
        if (!await authorize(check, cancellationToken).ConfigureAwait(false)) throw Denied();
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (disposed || generation != epoch || !grants.ContainsKey(grantId) || !store.IsUnexpired(check.Request))
                throw Denied();
            return check;
        }
    }

    /// <summary>Remove an issued grant and fence any concurrent decision for this session.</summary>
    public bool Revoke(Guid grantId)
    {
        lock (gate)
        {
            generation++;
            return grants.Remove(grantId);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            grants.Clear();
        }
    }

    private static UnauthorizedAccessException Denied() => new("Permission grant is unavailable or outside the authorized scope.");

    private static string Text(JsonElement value, string key)
    {
        if (!value.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.String ||
            field.GetString() is not { } text || string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl))
            throw Denied();
        return text;
    }

    private static void Only(JsonElement value, params string[] keys)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Denied();
        foreach (var property in value.EnumerateObject())
            if (!keys.Contains(property.Name, StringComparer.Ordinal)) throw Denied();
    }

    private static void ValidateProfile(JsonElement profile)
    {
        Only(profile, "fileSystem", "network");
        var any = false;
        if (profile.TryGetProperty("network", out var network) && network.ValueKind != JsonValueKind.Null)
        {
            Only(network, "enabled");
            if (!network.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True) throw Denied();
            any = true;
        }
        if (profile.TryGetProperty("fileSystem", out var fs) && fs.ValueKind != JsonValueKind.Null)
        {
            Only(fs, "entries", "globScanMaxDepth", "read", "write");
            if (fs.TryGetProperty("globScanMaxDepth", out var depth) && depth.ValueKind != JsonValueKind.Null &&
                (depth.ValueKind != JsonValueKind.Number || !depth.TryGetUInt32(out var limit) || limit == 0)) throw Denied();
            foreach (var key in new[] { "read", "write", "entries" })
            {
                if (!fs.TryGetProperty(key, out var entries) || entries.ValueKind == JsonValueKind.Null) continue;
                if (entries.ValueKind != JsonValueKind.Array) throw Denied();
                foreach (var entry in entries.EnumerateArray())
                {
                    if (key == "entries") ValidateEntry(entry);
                    else if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { } path ||
                        !Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path) throw Denied();
                    any = true;
                }
            }
        }
        if (!any) throw Denied();
    }

    private static void ValidateEntry(JsonElement entry)
    {
        Only(entry, "access", "path");
        var access = Text(entry, "access");
        if (access is not ("read" or "write" or "deny") || !entry.TryGetProperty("path", out var path) ||
            path.ValueKind != JsonValueKind.Object) throw Denied();
        switch (Text(path, "type"))
        {
            case "path":
                Only(path, "type", "path");
                var absolute = Text(path, "path");
                if (!Path.IsPathFullyQualified(absolute) || Path.GetFullPath(absolute) != absolute) throw Denied();
                break;
            case "glob_pattern":
                Only(path, "type", "pattern");
                if (access != "deny") throw Denied();
                _ = Text(path, "pattern");
                break;
            case "special":
                Only(path, "type", "value");
                if (!path.TryGetProperty("value", out var special)) throw Denied();
                Only(special, "kind", "subpath");
                var kind = Text(special, "kind");
                if (kind is not ("root" or "minimal" or "project_roots" or "tmpdir" or "slash_tmp")) throw Denied();
                if (special.TryGetProperty("subpath", out var subpath) && subpath.ValueKind != JsonValueKind.Null)
                {
                    var relative = Text(special, "subpath");
                    if (kind != "project_roots" || Path.IsPathRooted(relative) || relative.Contains(':') ||
                        relative.Split('/', '\\').Any(part => part is "" or "." or "..")) throw Denied();
                }
                break;
            default: throw Denied();
        }
    }
}
