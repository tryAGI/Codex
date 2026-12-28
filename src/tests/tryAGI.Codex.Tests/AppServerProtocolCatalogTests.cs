using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class AppServerProtocolCatalogTests
{
    private static readonly string SpecsDirectory = Path.Combine(AppContext.BaseDirectory, "specs");

    [Fact]
    public void NativeAndRealtimeDefaultsShareTheReviewedUpstreamPin()
    {
        var snapshot = CodexProtocolCatalog.Snapshot;
        Assert.Equal("rust-v0.180.0", snapshot.GetProperty("reviewedRelease").GetString());
        Assert.Equal(snapshot.GetProperty("reviewedRelease").GetString(), snapshot.GetProperty("realtimeDefaultsReviewedRelease").GetString());
        Assert.Equal("cc8ab2ea5654c15673ca3095fee461c88429a0c3", snapshot.GetProperty("upstreamCommit").GetString());
        Assert.Equal(snapshot.GetProperty("upstreamCommit").GetString(), snapshot.GetProperty("realtimeDefaultsUpstreamCommit").GetString());
    }

    [Fact]
    public void CatalogMatchesNewestSchemaSnapshot()
    {
        // The generated App Server catalog advances independently of the native/realtime source-review pin.
        var newest = Directory.GetDirectories(SpecsDirectory)
            .Select(Path.GetFileName)
            .OfType<string>()
            .MaxBy(Version.Parse);
        Assert.Equal(newest, CodexAppServerProtocol.Version);

        using var schema = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(SpecsDirectory, CodexAppServerProtocol.Version, "codex_app_server_protocol.schemas.json")));
        var definitions = schema.RootElement.GetProperty("definitions");
        Assert.Equal(Methods(definitions, "ClientRequest"), CodexAppServerProtocol.ClientRequests);
        Assert.Equal(Methods(definitions, "ClientNotification"), CodexAppServerProtocol.ClientNotifications);
        Assert.Equal(Methods(definitions, "ServerRequest"), CodexAppServerProtocol.ServerRequests);
        Assert.Equal(Methods(definitions, "ServerNotification"), CodexAppServerProtocol.ServerNotifications);
    }

    [Fact]
    public void EveryServedAndSentMethodExistsInTheCatalog()
    {
        // Counting through the predicates keeps one source of truth: a method removed or renamed
        // upstream drops the count and fails the drift pull request instead of merging it.
        Assert.Equal(57, CodexAppServerProtocol.ClientRequests.Count(CodexThreadRpc.Handles));
        Assert.Contains("collaborationMode/list", CodexAppServerProtocol.ClientRequests);
        Assert.True(CodexThreadRpc.Handles("collaborationMode/list"));
        Assert.True(CodexThreadRpc.Handles("thread/timeline/list"));
        Assert.Contains("thread/timeline/list", CodexAppServerProtocol.ClientRequests);
        foreach (var name in new[] { "thread/metadata/list", "thread/search", "thread/searchOccurrences" })
        {
            Assert.Contains(name, CodexAppServerProtocol.ClientRequests);
            Assert.True(CodexThreadRpc.Handles(name));
        }
        foreach (var name in new[] { "thread/search/stream", "thread/search/cancel", "thread/search/stream/cancel" })
            Assert.Contains(name, CodexAppServerProtocol.ClientRequests);
        Assert.Contains("thread/search/partial", CodexAppServerProtocol.ServerNotifications);
        foreach (var method in new[] { "threadSection/list", "threadSection/create", "threadSection/update", "threadSection/delete", "thread/section/move" })
        {
            Assert.Contains(method, CodexAppServerProtocol.ClientRequests);
            Assert.True(CodexThreadRpc.Handles(method));
        }
        Assert.Contains("thread/section/changed", CodexAppServerProtocol.ServerNotifications);
        foreach (var method in new[] { "project/create", "project/import", "project/delete", "project/list", "project/read", "project/update", "project/move" })
        {
            Assert.Contains(method, CodexAppServerProtocol.ClientRequests);
            Assert.True(CodexThreadRpc.Handles(method));
        }
        Assert.Contains("project/changed", CodexAppServerProtocol.ServerNotifications);
        Assert.Contains("thread/project/updated", CodexAppServerProtocol.ServerNotifications);
        Assert.Contains("thread/revert", CodexAppServerProtocol.ClientRequests);
        Assert.True(CodexThreadRpc.Handles("thread/revert"));
        Assert.Contains("thread/reverted", CodexAppServerProtocol.ServerNotifications);
        Assert.Contains("thread/goal/updated", CodexAppServerProtocol.ServerNotifications);
        Assert.Contains("thread/goal/cleared", CodexAppServerProtocol.ServerNotifications);
        foreach (var method in new[] { "set", "get", "clear" })
            Assert.True(CodexThreadRpc.Handles("thread/goal/" + method));
        Assert.Contains("thread/queue/changed", CodexAppServerProtocol.ServerNotifications);
        foreach (var method in new[] { "add", "list", "update", "delete", "reorder", "start" })
            Assert.True(CodexThreadRpc.Handles("thread/queue/" + method));
        Assert.True(CodexThreadRpc.Handles("thread/readState/update"));
        Assert.Contains("thread/readState/changed", CodexAppServerProtocol.ServerNotifications);
        Assert.True(CodexThreadRpc.Handles("thread/delete"));
        Assert.Contains("thread/deleted", CodexAppServerProtocol.ServerNotifications);
        Assert.True(CodexThreadRpc.Handles("thread/archive"));
        Assert.True(CodexThreadRpc.Handles("thread/unarchive"));
        Assert.Contains("thread/archived", CodexAppServerProtocol.ServerNotifications);
        Assert.Contains("thread/unarchived", CodexAppServerProtocol.ServerNotifications);
        Assert.True(CodexThreadRpc.Handles("thread/metadata/update"));
        Assert.Contains("thread/attachment/updated", CodexAppServerProtocol.ServerNotifications);
        Assert.True(CodexThreadRpc.Handles("thread/name/set"));
        Assert.Contains("thread/name/updated", CodexAppServerProtocol.ServerNotifications);
        Assert.True(CodexThreadRpc.Handles("thread/items/read"));
        foreach (var method in new[] { "start", "stop", "list", "listVoices", "appendAudio", "appendText", "appendSpeech" })
        {
            var name = "thread/realtime/" + method;
            Assert.True(CodexThreadRpc.Handles(name));
            Assert.Contains(name, CodexAppServerProtocol.ClientRequests);
        }
        Assert.Equal(9, CodexAppServerProtocol.ClientRequests.Count(CodexFileSystem.Handles));
        Assert.True(CodexAppServerProtocol.IsClientRequest("initialize"));
        Assert.Contains("initialized", CodexAppServerProtocol.ClientNotifications);
        Assert.Contains("turn/completed", CodexAppServerProtocol.ServerNotifications);
        Assert.Contains("fs/changed", CodexAppServerProtocol.ServerNotifications);
        Assert.False(CodexAppServerProtocol.IsClientRequest("no/such/method"));
    }

    private static string[] Methods(JsonElement definitions, string union) =>
        definitions.GetProperty(union).GetProperty("oneOf").EnumerateArray()
            .SelectMany(variant => variant.GetProperty("properties").GetProperty("method").GetProperty("enum").EnumerateArray())
            .Select(method => method.GetString() ?? "")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
}
