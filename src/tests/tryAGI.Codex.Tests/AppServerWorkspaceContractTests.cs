using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace tryAGI.Codex.Tests;

public sealed class AppServerWorkspaceContractTests
{
    [Fact]
    public void WorkspaceMethodsMatchPinnedRequestAndNotificationUnions()
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "specs", CodexAppServerProtocol.Version, "codex_app_server_protocol.schemas.json")));
        var definitions = document.RootElement.GetProperty("definitions");
        var methods = new HashSet<string>(StringComparer.Ordinal);
        var notifications = new HashSet<string>(StringComparer.Ordinal);

        Request(CodexAppServerMethods.FsReadFile, "fs/readFile");
        Request(CodexAppServerMethods.FsWriteFile, "fs/writeFile");
        Request(CodexAppServerMethods.FsCreateDirectory, "fs/createDirectory");
        Request(CodexAppServerMethods.FsCreateUniqueDirectory, "fs/createUniqueDirectory");
        Request(CodexAppServerMethods.FsGetMetadata, "fs/getMetadata");
        Request(CodexAppServerMethods.FsReadDirectory, "fs/readDirectory");
        Request(CodexAppServerMethods.FsRemove, "fs/remove");
        Request(CodexAppServerMethods.FsCopy, "fs/copy");
        Request(CodexAppServerMethods.FsWatch, "fs/watch");
        Request(CodexAppServerMethods.FsUnwatch, "fs/unwatch");
        Request(CodexAppServerMethods.CommandExec, "command/exec");
        Request(CodexAppServerMethods.CommandExecWrite, "command/exec/write");
        Request(CodexAppServerMethods.CommandExecTerminate, "command/exec/terminate");
        Request(CodexAppServerMethods.CommandExecResize, "command/exec/resize");
        Request(CodexAppServerMethods.ProcessSpawn, "process/spawn");
        Request(CodexAppServerMethods.ProcessWriteStdin, "process/writeStdin");
        Request(CodexAppServerMethods.ProcessKill, "process/kill");
        Request(CodexAppServerMethods.ProcessResizePty, "process/resizePty");
        Request(CodexAppServerMethods.FuzzyFileSearch, "fuzzyFileSearch");
        Request(CodexAppServerMethods.FuzzyFileSearchSessionStart, "fuzzyFileSearch/sessionStart");
        Request(CodexAppServerMethods.FuzzyFileSearchSessionUpdate, "fuzzyFileSearch/sessionUpdate");
        Request(CodexAppServerMethods.FuzzyFileSearchSessionStop, "fuzzyFileSearch/sessionStop");
        Notification(CodexAppServerNotifications.CommandExecOutputDelta, "command/exec/outputDelta");
        Notification(CodexAppServerNotifications.ProcessOutputDelta, "process/outputDelta");
        Notification(CodexAppServerNotifications.ProcessExited, "process/exited");
        Notification(CodexAppServerNotifications.FsChanged, "fs/changed");
        Notification(CodexAppServerNotifications.FuzzyFileSearchSessionUpdated, "fuzzyFileSearch/sessionUpdated");
        Notification(CodexAppServerNotifications.FuzzyFileSearchSessionCompleted, "fuzzyFileSearch/sessionCompleted");

        Check(CodexAppServerJson.Default.CodexAppServerFsReadDirectoryEntry);
        Check(CodexAppServerJson.Default.CodexAppServerProcessTerminalSize);
        Check(CodexAppServerJson.Default.CodexAppServerCommandExecTerminalSize);
        Check(CodexAppServerJson.Default.CodexAppServerFuzzyFileSearchResult);
        Assert.Equal(CodexAppServerProtocol.ClientRequests.Where(InScope).Order(), methods.Order());
        Assert.Equal(CodexAppServerProtocol.ServerNotifications.Where(InScope).Order(), notifications.Order());

        static bool InScope(string name) => name.StartsWith("fs/", StringComparison.Ordinal) ||
            name.StartsWith("process/", StringComparison.Ordinal) ||
            name.StartsWith("command/", StringComparison.Ordinal) ||
            name.StartsWith("fuzzyFileSearch", StringComparison.Ordinal);

        void Request<T, TResult>(CodexAppServerMethod<T, TResult> method, string expected)
        {
            Assert.Equal(expected, method.Name);
            Assert.True(methods.Add(method.Name));
            CheckUnion("ClientRequest", method.Name, method.ParamsType);
            Assert.Equal(typeof(T).Name[..^"Params".Length] + "Response", typeof(TResult).Name);
            Check(method.ResultType);
        }

        void Notification<T>(CodexAppServerNotificationType<T> notification, string expected)
        {
            Assert.Equal(expected, notification.Method);
            Assert.True(notifications.Add(notification.Method));
            CheckUnion("ServerNotification", notification.Method, notification.PayloadType);
            Assert.False(notification.TryRead(new("wrong/method", default), out _));
        }

        void CheckUnion(string union, string method, JsonTypeInfo info)
        {
            var row = Assert.Single(definitions.GetProperty(union).GetProperty("oneOf").EnumerateArray(),
                r => r.GetProperty("properties").GetProperty("method").GetProperty("enum")[0].GetString() == method);
            var path = row.GetProperty("properties").GetProperty("params").GetProperty("$ref").GetString();
            Assert.NotNull(path);
            Assert.Equal("CodexAppServer" + path.Split('/')[^1], info.Type.Name);
            Check(info);
        }

        void Check(JsonTypeInfo info)
        {
            var key = info.Type.Name["CodexAppServer".Length..];
            var schema = key.StartsWith("FuzzyFileSearch", StringComparison.Ordinal)
                ? definitions.GetProperty(key) : definitions.GetProperty("v2").GetProperty(key);
            var names = schema.TryGetProperty("properties", out var fields)
                ? fields.EnumerateObject().Select(p => p.Name).ToArray() : Array.Empty<string>();
            var required = schema.TryGetProperty("required", out var list)
                ? list.EnumerateArray().Select(p => p.GetString() ?? "").ToArray() : Array.Empty<string>();
            Assert.Single(info.Properties, p => p.IsExtensionData);
            var members = info.Properties.Where(p => !p.IsExtensionData).ToArray();
            Assert.Equal(names.Order(), members.Select(p => p.Name).Order());
            Assert.Equal(required.Order(), members.Where(p => p.IsRequired).Select(p => p.Name).Order());
            if (required.Length != 0)
                Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("{}", info));
        }
    }

    [Fact]
    public void ProcessSpawnDistinguishesDefaultsDisabledLimitsAndExplicitZero()
    {
        var type = CodexAppServerMethods.ProcessSpawn.ParamsType;
        var request = new CodexAppServerProcessSpawnParams(["fixture"], "/work", "handle",
            Env: new Dictionary<string, string?> { ["REMOVE"] = null, ["SET"] = "private-value" },
            Size: new(100, 40), StreamStdin: false);
        var inherited = JsonSerializer.SerializeToElement(request, type);
        Assert.False(inherited.TryGetProperty("timeoutMs", out _));
        Assert.False(inherited.TryGetProperty("outputBytesCap", out _));
        Assert.False(inherited.GetProperty("streamStdin").GetBoolean());
        Assert.Equal(JsonValueKind.Null, inherited.GetProperty("env").GetProperty("REMOVE").ValueKind);
        Assert.Equal(100, inherited.GetProperty("size").GetProperty("cols").GetInt32());
        Assert.DoesNotContain("private-value", request.ToString());
        var disabled = JsonSerializer.SerializeToElement(request with { TimeoutMs = new(null), OutputBytesCap = new(null) }, type);
        Assert.Equal(JsonValueKind.Null, disabled.GetProperty("timeoutMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, disabled.GetProperty("outputBytesCap").ValueKind);
        var restored = disabled.Deserialize(type);
        Assert.NotNull(restored);
        Assert.True(restored.TimeoutMs.IsSet);
        Assert.True(restored.OutputBytesCap.IsSet);
        Assert.Null(restored.TimeoutMs.Value);
        Assert.Null(restored.OutputBytesCap.Value);
        var explicitLimits = JsonSerializer.SerializeToElement(request with { TimeoutMs = new(0), OutputBytesCap = new(ulong.MaxValue) }, type);
        Assert.Equal(0L, explicitLimits.GetProperty("timeoutMs").GetInt64());
        Assert.Equal(ulong.MaxValue, explicitLimits.GetProperty("outputBytesCap").GetUInt64());
    }

    [Theory]
    [InlineData("timeoutMs", "\"1500\"")]
    [InlineData("timeoutMs", "1.5")]
    [InlineData("outputBytesCap", "-1")]
    [InlineData("outputBytesCap", "18446744073709551616")]
    [InlineData("size", "{\"cols\":65536,\"rows\":24}")]
    public void ProcessNumbersAreStrict(string key, string value)
    {
        var json = $$"""{"command":["fixture"],"cwd":"/work","processHandle":"h","{{key}}":{{value}}}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, CodexAppServerMethods.ProcessSpawn.ParamsType));
    }

    [Fact]
    public void DirectorySearchAndWatchKeepNestedExtensionsAndWireNames()
    {
        var directory = CodexAppServerMethods.FsReadDirectory.ResultType;
        const string body = """{"entries":[{"fileName":"demo","isDirectory":true,"isFile":false,"extra":7}],"cursor":"next"}""";
        var result = JsonSerializer.Deserialize(body, directory);
        Assert.NotNull(result);
        Assert.True(Assert.Single(result.Entries).IsDirectory);
        var encoded = JsonSerializer.SerializeToElement(result, directory);
        Assert.Equal("next", encoded.GetProperty("cursor").GetString());
        Assert.Equal(7, encoded.GetProperty("entries")[0].GetProperty("extra").GetInt32());
        var updated = CodexAppServerNotifications.FuzzyFileSearchSessionUpdated;
        using var search = JsonDocument.Parse("""
            {"sessionId":"s","query":"demo","files":[{"file_name":"demo","match_type":"directory",
            "path":"demo","root":"/work","score":42,"indices":[0,1],"extra":true}]}
            """);
        Assert.True(updated.TryRead(new(updated.Method, search.RootElement), out var payload));
        Assert.NotNull(payload);
        var match = Assert.Single(payload.Files);
        Assert.Equal("demo", match.FileName);
        Assert.Equal("directory", match.MatchType);
        Assert.Equal(42u, match.Score);
        Assert.True(JsonElement.DeepEquals(search.RootElement, JsonSerializer.SerializeToElement(payload, updated.PayloadType)));
        var changed = CodexAppServerNotifications.FsChanged;
        using var watch = JsonDocument.Parse("""{"watchId":"w","changedPaths":["/work/demo"]}""");
        Assert.True(changed.TryRead(new(changed.Method, watch.RootElement), out var paths));
        Assert.NotNull(paths);
        Assert.Equal("/work/demo", Assert.Single(paths.ChangedPaths));
    }

    [Fact]
    public void CommandAndProcessNotificationsRequireDifferentIdentities()
    {
        var command = CodexAppServerNotifications.CommandExecOutputDelta;
        var process = CodexAppServerNotifications.ProcessOutputDelta;
        using var delta = JsonDocument.Parse("""{"processId":"p","stream":"stdout","deltaBase64":"AQI=","capReached":false}""");
        Assert.True(command.TryRead(new(command.Method, delta.RootElement), out var output));
        Assert.NotNull(output);
        Assert.Equal("p", output.ProcessId);
        Assert.False(process.TryRead(new(command.Method, delta.RootElement), out _));
        Assert.Throws<JsonException>(() => delta.RootElement.Deserialize(process.PayloadType));
        var exited = CodexAppServerNotifications.ProcessExited;
        using var end = JsonDocument.Parse("""
            {"processHandle":"h","exitCode":-1,"stdout":"private","stderr":"","stdoutCapReached":true,
             "stderrCapReached":false,"outputDrainTimedOut":true,"future":42}
            """);
        Assert.True(exited.TryRead(new(exited.Method, end.RootElement), out var receipt));
        Assert.NotNull(receipt);
        Assert.True(receipt.OutputDrainTimedOut);
        Assert.True(receipt.StdoutCapReached);
        Assert.DoesNotContain("private", receipt.ToString());
        Assert.True(JsonElement.DeepEquals(end.RootElement, JsonSerializer.SerializeToElement(receipt, exited.PayloadType)));
    }
}
