using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Optional services bound by a trusted host to the same authenticated connection.
/// No service is implicitly created. Session ownership transfers only on successful construction.</summary>
public sealed record CodexNativeSessionServices(
    CodexThreadRpc? Threads = null,
    CodexModelCatalogRpc? Models = null,
    CodexModelProviderRpc? Providers = null,
    CodexAccountRpc? Accounts = null,
    CodexDeviceLoginRpc? Login = null,
    CodexAccountSessionsRpc? AccountsDirectory = null,
    CodexConfigurationReadRpc? ReadConfiguration = null,
    CodexConfigurationWriteRpc? WriteConfiguration = null,
    CodexRuntimeFeatureRpc? Features = null,
    CodexMemoryRpc? Memory = null,
    Func<Guid>? MemoryOperation = null,
    CodexFileSearch? Search = null,
    CodexMacOsRootedFileSystem? RootedFiles = null,
    Func<CodexFileSystemAccess, CancellationToken, ValueTask<IAsyncDisposable>>? DirectoryLease = null,
    CodexFileSystem? Files = null,
    CodexCommandExecution? Commands = null,
    CodexProcessExecution? Processes = null,
    CodexRemoteControlRpc? RemoteControl = null,
    CodexReviewRpc? Reviews = null,
    Func<JsonElement, string, JsonElement, CancellationToken, ValueTask<CodexReviewIdentity>>? ReviewIdentity = null,
    CodexHookInventoryRpc? Hooks = null,
    CodexSkillRpc? Skills = null,
    CodexPluginCatalogRpc? Plugins = null,
    CodexMcpAppServer? Mcp = null,
    CodexFeedbackRpc? Feedback = null,
    CodexAccountVoiceRpc? Voices = null,
    CodexWorkspaceMessagesRpc? WorkspaceMessages = null,
    CodexAppsRpc? Apps = null,
    bool AllowProviderConfiguration = false,
    CodexPluginManagementRpc? PluginManagement = null,
    CodexPluginReconciliationRpc? PluginReconciliation = null,
    Func<CodexFileSystemAccess, CancellationToken, ValueTask<ICodexMacOsWriteLease>>? WriteLease = null,
    Func<CodexFileSystemAccess, CancellationToken, ValueTask<IAsyncDisposable>>? RemovalLease = null,
    Func<CodexFileSystemAccess, CancellationToken, ValueTask<IAsyncDisposable>>? UniqueDirectoryLease = null,
    Func<string, CodexFsChanged, CancellationToken, ValueTask>? SendFileChange = null,
    CodexCloudAccountRpc? CloudAccounts = null,
    IReadOnlyList<CodexThreadHooks>? OwnedHookSessions = null,
    CodexHandleRootedFileSystem? HandleRootedFiles = null,
    bool EnableHandleMutations = false)
{
    /// <inheritdoc/>
    public override string ToString() => "Native connection services [redacted]";
}

/// <summary>One native App Server connection. Close cancels admitted calls and drains owned
/// processes, commands, threads, MCP subscriptions, search and rooted handles. Ordinary filesystem
/// services and shared backing stores remain host-owned. Use a serialized response/notification writer.</summary>
public sealed class CodexNativeAppServerSession : IAsyncDisposable
{
    private readonly CodexNativeSessionServices services;
    private readonly CodexThreadHooks[] hookSessions;
    private readonly CodexNativeRpcDispatcher dispatcher;
    private readonly CodexNativeExecutionRpc execution;
    private readonly CancellationTokenSource disconnect = new();
    private readonly Lazy<Task> close;
    private readonly object gate = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int requests;
    private bool stopping;

    /// <summary>Compose exactly the supplied services. Rooted operations never fall back to path-based access.</summary>
    public CodexNativeAppServerSession(string connectionId, CodexNativeSessionServices services)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        this.services = services ?? throw new ArgumentNullException(nameof(services));
        hookSessions = services.OwnedHookSessions?.Distinct().ToArray() ?? [];
        if (hookSessions.Any(binding => binding is null)) throw new ArgumentException("Invalid hook session.", nameof(services));
        if (services.RootedFiles is not null && services.Files is not null ||
            services.HandleRootedFiles is not null && (services.RootedFiles is not null || services.Files is not null) ||
            services.EnableHandleMutations && services.HandleRootedFiles is null)
            throw new ArgumentException("Choose one filesystem authority.", nameof(services));
        var routes = new List<CodexNativeRpcRoute>();
        if (services.CloudAccounts is { } cloud) routes.AddRange(cloud.Routes(services.AllowProviderConfiguration));
        if (services.Memory is { } memory) routes.AddRange(memory.CreateRoutes(services.MemoryOperation));
        if (services.Mcp is { } mcp) routes.AddRange(mcp.Routes);
        if (services.Plugins is { } plugins) routes.AddRange(plugins.Routes);
        if (services.PluginManagement is { } management) routes.AddRange(management.Routes);
        if (services.PluginReconciliation is { } reconciliation) routes.AddRange(reconciliation.Routes);
        if (services.Hooks is { } hooks) routes.AddRange(hooks.Routes);
        if (services.Skills is { } skills)
            routes.Add(new("skills/list", (args, ct) => skills.InvokeAsync("skills/list", args, ct)));
        if (services.Feedback is { } feedback) routes.Add(feedback.Route);
        if (services.Voices is { } voices) routes.AddRange(voices.Routes);
        if (services.WorkspaceMessages is { } messages) routes.Add(messages.Route);
        if (services.Apps is { } apps) routes.AddRange(apps.Routes);
        if (services.Providers is { } providers)
        {
            foreach (var method in new[] { "modelProvider/list", "modelProvider/capabilities/read",
                "modelProvider/default/set", "modelProvider/config/write" })
            {
                if (!services.AllowProviderConfiguration && method is "modelProvider/default/set" or "modelProvider/config/write")
                    continue;
                routes.Add(new(method, (args, ct) => providers.InvokeAsync(method, args, ct)));
            }
        }
        if (services.Search is { } search)
            foreach (var method in CodexAppServerProtocol.ClientRequests.Where(CodexFileSearch.Handles))
                routes.Add(new(method, (args, ct) => search.HandleAsync(method, Require(args), ct)));
        if (services.HandleRootedFiles is { } rootedHandles)
        {
            routes.AddRange(rootedHandles.Routes(connectionId, services.EnableHandleMutations));
            if (services.SendFileChange is { } handleNotify)
            {
                watches = rootedHandles.CreateWatches(connectionId, handleNotify);
                routes.AddRange(watches.Routes);
            }
        }
        if (services.RootedFiles is { } rooted)
        {
            foreach (var method in new[] { "fs/readFile", "fs/getMetadata", "fs/readDirectory" })
                routes.Add(new(method, (args, ct) => rooted.HandleAsync(connectionId, method, Require(args), ct)));
            if (services.DirectoryLease is { } lease) routes.Add(rooted.CreateDirectoryRoute(connectionId, lease));
            if (services.WriteLease is { } write) routes.AddRange(rooted.CreateWriteRoutes(connectionId, write));
            if (services.RemovalLease is { } remove) routes.Add(rooted.CreateRemoveRoute(connectionId, remove));
            if (services.UniqueDirectoryLease is { } unique) routes.Add(rooted.CreateUniqueDirectoryRoute(connectionId, unique));
            if (services.SendFileChange is { } notify)
            {
                watches = rooted.CreateWatches(connectionId, notify).Watches;
                routes.AddRange(watches.Routes);
            }
        }
        else if (services.DirectoryLease is not null || services.WriteLease is not null ||
            services.RemovalLease is not null || services.UniqueDirectoryLease is not null || services.SendFileChange is not null && services.HandleRootedFiles is null)
            throw new ArgumentException("Filesystem leases and watches require a pinned filesystem root.", nameof(services));
        dispatcher = new(services.Threads, services.Models, services.Accounts, services.Login, services.AccountsDirectory,
            services.ReadConfiguration, services.WriteConfiguration, services.Features, routes);
        execution = new(dispatcher, connectionId, services.Processes, services.Commands, services.Files,
            services.RemoteControl, services.Reviews, services.ReviewIdentity);
        close = new Lazy<Task>(CloseAsync);
    }

    private readonly ICodexRootedWatches? watches;

    /// <summary>Process a host invalidation for this connection, observing disconnect and shutdown.</summary>
    public Task RefreshWatchesAsync(CancellationToken cancellationToken = default) =>
        RunAsync(async ct =>
        {
            if (watches is null) throw new InvalidOperationException("File watching is disabled.");
            await watches.RefreshAsync(ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    private static JsonElement Require(JsonElement? args) => args is { ValueKind: JsonValueKind.Object } body
        ? body : throw new CodexThreadRpcException(-32602, "Object parameters required.");

    /// <summary>Registered methods. Underlying authorities and platform constraints remain mandatory.</summary>
    public IReadOnlyList<string> Methods => execution.Methods;

    /// <summary>Enable after negotiating support for partial thread search notifications.</summary>
    public void EnableStreamingSearch() => dispatcher.EnableStreamingSearch();

    /// <summary>Send exactly one response or propagate a failed transport write.</summary>
    public Task DispatchAsync(JsonElement request, Func<JsonElement, CancellationToken, ValueTask> send,
        CancellationToken cancellationToken = default) =>
        RunAsync(async ct =>
        {
            await execution.DispatchAsync(request, send, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    /// <summary>Continue an admitted device login only after its response has been delivered.</summary>
    public Task<bool> RunPendingLoginAsync(Guid id, CancellationToken cancellationToken = default) =>
        RunAsync(ct => dispatcher.RunPendingLoginAsync(id, ct), cancellationToken);

    private async Task<bool> RunAsync(Func<CancellationToken, Task<bool>> run, CancellationToken ct)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopping, this);
            requests++;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disconnect.Token);
            linked.Token.ThrowIfCancellationRequested();
            return await run(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
                if (--requests == 0 && stopping) drained.TrySetResult();
        }
    }

    private async Task CloseAsync()
    {
        lock (gate)
        {
            stopping = true;
            if (requests == 0) drained.TrySetResult();
        }
        static async Task DisposeServiceAsync(IAsyncDisposable? service)
        {
            if (service is not null) await service.DisposeAsync().ConfigureAwait(false);
        }
        try
        {
            await Task.WhenAll(disconnect.CancelAsync(), DisposeServiceAsync(execution), drained.Task,
                services.Threads?.StopAsync() ?? Task.CompletedTask).ConfigureAwait(false);
        }
        finally
        {
            disconnect.Dispose();
            try
            {
                try
                {
                    await Task.WhenAll(hookSessions.Select(binding => DisposeServiceAsync(binding))).ConfigureAwait(false);
                }
                finally
                {
                    await Task.WhenAll(DisposeServiceAsync(services.Mcp), DisposeServiceAsync(services.Search),
                        DisposeServiceAsync(watches)).ConfigureAwait(false);
                }
            }
            finally
            {
                await Task.WhenAll(DisposeServiceAsync(services.RootedFiles),
                    DisposeServiceAsync(services.HandleRootedFiles)).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => new(close.Value);
}
