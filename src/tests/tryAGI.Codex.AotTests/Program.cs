using System.Text.Json;
using tryAGI.Codex;

// Each check exercises a path that breaks under trimming or NativeAOT when metadata is missing.
// Exit code 0 means every check passed in the native binary.
var failures = 0;

void Check(string name, Func<bool> check)
{
    bool passed;
    try
    {
        passed = check();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"{name}: {ex.GetType().Name}: {ex.Message}");
        passed = false;
    }

    Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}");
    failures += passed ? 0 : 1;
}

Check("embedded protocol baseline", () => CodexProtocolCatalog.Voices.Count > 0);
Check("embedded App Server catalog", () => CodexAppServerProtocol.IsClientRequest("turn/start"));
Check("user input round trip", () =>
{
    using var document = JsonDocument.Parse("""{"type":"image","fileId":"file_1","detail":"high"}""");
    return CodexUserInput.Parse(document.RootElement).ToJson().ToJsonString()
        == """{"type":"image","fileId":"file_1","detail":"high"}""";
});
Check("patch parser", () => CodexPatch.Parse("""
    *** Begin Patch
    *** Add File: a.txt
    +hello
    *** End Patch
    """).Hunks.Count == 1);
Check("source-generated thread JSON", () =>
{
    var info = CodexThreadJson.Default.CodexThreadDocument;
    return info.Properties.Count > 0;
});
Check("schema-derived App Server contracts", () =>
{
    var method = CodexAppServerMethods.ThreadSectionMove;
    var move = JsonSerializer.Deserialize("""{"threadId":"t","sectionId":null,"future":7}""", method.ParamsType);
    if (move is null) return false;
    var wire = JsonSerializer.SerializeToElement(move, method.ParamsType);
    return wire.GetProperty("sectionId").ValueKind == JsonValueKind.Null &&
        wire.GetProperty("future").GetInt32() == 7 && !wire.TryGetProperty("beforeThreadId", out _);
});
Check("App Server realtime and callback contracts", () =>
{
    var start = JsonSerializer.SerializeToElement(new CodexAppServerThreadRealtimeStartParams("audio", "t"),
        CodexAppServerMethods.ThreadRealtimeStart.ParamsType);
    var error = CodexAppServerRequests.DynamicToolCall.WriteResult(new(false, ErrorMessage: "declined"));
    return start.GetProperty("outputModality").GetString() == "audio" &&
        error.GetProperty("errorMessage").GetString() == "declined";
});

Check("typed App Server models", () =>
{
    var parameters = JsonSerializer.SerializeToElement(
        CodexAppServerTurnStartParams.Create("t1", [new CodexTextInput("hi")]), CodexAppServerMethods.TurnStart.ParamsType);
    using var document = JsonDocument.Parse("""{"threadId":"t1","turn":{"id":"u1","status":"completed","items":[],"later":1}}""");
    return parameters.GetProperty("input")[0].GetProperty("text").GetString() == "hi"
        && CodexAppServerNotifications.TurnCompleted.TryRead(new("turn/completed", document.RootElement.Clone()), out var completed)
        && completed.Turn.AdditionalProperties?.ContainsKey("later") == true;
});
Check("typed thread lifecycle models", () =>
{
    var archive = CodexAppServerMethods.ThreadArchive;
    var rename = CodexAppServerMethods.ThreadSetName;
    var request = JsonSerializer.SerializeToElement(new CodexAppServerThreadIdParams("t1"), archive.ParamsType);
    var name = JsonSerializer.SerializeToElement(new CodexAppServerThreadSetNameParams("t1", "name"), rename.ParamsType);
    using var document = JsonDocument.Parse("""{"threadId":"t1","threadName":"name","future":42}""");
    return request.GetProperty("threadId").GetString() == "t1"
        && name.GetProperty("name").GetString() == "name"
        && CodexAppServerNotifications.ThreadNameUpdated.TryRead(new("thread/name/updated", document.RootElement), out var update)
        && update.ThreadName == "name"
        && update.AdditionalProperties?.ContainsKey("future") == true
        && CodexAppServerMethods.ThreadUnarchive.ResultType.Properties.Count > 0;
});
Check("TOML configuration", () =>
{
    // Not the system temp folder: on macOS it sits behind a /var symlink, which the reader rejects by design.
    var home = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "codex-aot-" + Guid.NewGuid().ToString("N"))).FullName;
    try
    {
        File.WriteAllText(Path.Combine(home, "config.toml"), "model = \"probe-model\"\n[features]\nfast = true\n");
        var source = new CodexFileConfigurationSource(new CodexFileConfigurationOptions(home) { IgnoreProjectConfig = true });
        var snapshot = source.LoadAsync(new CodexThreadConfigurationContext("thread/start", null, home),
            new CodexThreadConfigurationSnapshot("account", []), CancellationToken.None).GetAwaiter().GetResult();
        return snapshot.Layers.Any(layer => layer.Config.TryGetProperty("model", out var model) && model.GetString() == "probe-model");
    }
    finally
    {
        Directory.Delete(home, recursive: true);
    }
});

return failures == 0 ? 0 : 1;
