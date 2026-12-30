using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex.Tests;

// This lane requires a digest-verified Rust release and an isolated network
// namespace. Ordinary unit tests never launch the optional Rust runtime.
[Trait("Category", "RustDifferential")]
public sealed class RustFileSystemDifferentialTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo directory;
        private readonly CodexFileSystem native;
        private readonly CodexAppServerClient rust;
        internal CodexAppServerClient Server => rust;
        internal string NativeRoot { get; }
        internal string RustRoot { get; }

        private Fixture(DirectoryInfo directory, CodexFileSystem native, CodexAppServerClient rust, string nativeRoot, string rustRoot)
        {
            this.directory = directory;
            this.native = native;
            this.rust = rust;
            NativeRoot = nativeRoot;
            RustRoot = rustRoot;
        }

        internal static async Task<Fixture> CreateAsync()
        {
            Assert.SkipUnless(Environment.GetEnvironmentVariable("CODEX_RUST_DIFFERENTIAL") == "1",
                "Use the explicit isolated Rust differential runner.");
            Assert.True(OperatingSystem.IsLinux(), "The initial differential lane requires Linux network isolation.");
            var executable = Environment.GetEnvironmentVariable("CODEX_RUST_DIFFERENTIAL_EXECUTABLE")
                ?? throw new InvalidOperationException("The pinned Rust executable is required.");
            Assert.False(string.IsNullOrWhiteSpace(executable));
            Assert.True(Path.IsPathFullyQualified(executable));
            Assert.True(File.Exists(executable));
            var parentNamespace = Environment.GetEnvironmentVariable("CODEX_RUST_DIFFERENTIAL_PARENT_NETNS")
                ?? throw new InvalidOperationException("The original network namespace is required.");
            Assert.False(string.IsNullOrWhiteSpace(parentNamespace));
            var currentNamespace = new FileInfo("/proc/self/ns/net").LinkTarget;
            Assert.False(string.IsNullOrWhiteSpace(currentNamespace));
            Assert.NotEqual(parentNamespace, currentNamespace);
            var interfaces = File.ReadAllLines("/proc/net/dev").Skip(2).Select(line => line.Split(':')[0].Trim()).ToArray();
            Assert.Equal(new[] { "lo" }, interfaces);

            var root = Directory.CreateTempSubdirectory("codex-rust-differential-");
            var nativeRoot = root.CreateSubdirectory("native").FullName;
            var rustRoot = root.CreateSubdirectory("rust").FullName;
            var codexHome = root.CreateSubdirectory("codex-home").FullName;
            var native = new CodexFileSystem((access, _) =>
            {
                Assert.Equal("differential-owner", access.ConnectionId);
                foreach (var path in access.ReadPaths.Concat(access.WritePaths))
                {
                    var relative = Path.GetRelativePath(nativeRoot, path);
                    if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
                        throw new UnauthorizedAccessException("The differential fixture permits only its temporary native root.");
                }
                return ValueTask.CompletedTask;
            }, (_, _, _) => ValueTask.CompletedTask);
            try
            {
                var rust = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions
                {
                    ExecutablePath = executable,
                    WorkingDirectory = rustRoot,
                    CodexHome = codexHome,
                    ClientName = "tryagi_differential",
                    ExperimentalApi = true,
                    InitializeTimeout = TimeSpan.FromSeconds(40),
                    MaxOverloadRetries = 0,
                }, Ct);
                return new Fixture(root, native, rust, nativeRoot, rustRoot);
            }
            catch
            {
                await native.DisposeAsync();
                root.Delete(recursive: true);
                throw;
            }
        }

        internal async Task<(JsonElement Native, JsonElement Rust)> CallAsync(string method, Func<string, JsonObject> parameters)
        {
            using var nativeParams = JsonDocument.Parse(parameters(NativeRoot).ToJsonString());
            var nativeResult = await native.HandleAsync("differential-owner", method, nativeParams.RootElement, Ct)
                .WaitAsync(TimeSpan.FromSeconds(20), Ct);
            var rustResult = await rust.RequestAsync(method, parameters(RustRoot), Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
            return (nativeResult, rustResult);
        }

        internal async Task CompareAsync(string method, Func<string, JsonObject> parameters)
        {
            var (nativeResult, rustResult) = await CallAsync(method, parameters);
            Assert.True(JsonElement.DeepEquals(nativeResult, rustResult),
                $"{method}: result differs between native SDK and pinned Rust App Server. Native: {nativeResult}; Rust: {rustResult}");
        }

        internal async Task CompareErrorAsync(string method, Func<string, JsonObject> parameters)
        {
            using var nativeParams = JsonDocument.Parse(parameters(NativeRoot).ToJsonString());
            var nativeError = await Assert.ThrowsAsync<CodexFileSystemException>(() =>
                native.HandleAsync("differential-owner", method, nativeParams.RootElement, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));
            var rustError = await Assert.ThrowsAsync<CodexAppServerException>(() =>
                rust.RequestAsync(method, parameters(RustRoot), Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));
            Assert.Equal(rustError.Code, nativeError.Code);
        }

        public async ValueTask DisposeAsync()
        {
            try { await rust.DisposeAsync(); }
            finally
            {
                await native.DisposeAsync();
                directory.Delete(recursive: true);
            }
        }
    }

    private static JsonObject PathParams(string root, string name) => new() { ["path"] = Path.Combine(root, name) };
    private static JsonObject WriteParams(string root, string name, string data) =>
        new() { ["path"] = Path.Combine(root, name), ["dataBase64"] = data };

    [Fact]
    public async Task BinaryWriteReadAndOverwriteMatchRust()
    {
        await using var f = await Fixture.CreateAsync();
        foreach (var bytes in new[] { Enumerable.Range(0, 257).Select(x => (byte)x).ToArray(), Array.Empty<byte>() })
        {
            var encoded = Convert.ToBase64String(bytes);
            await f.CompareAsync("fs/writeFile", root => WriteParams(root, "binary", encoded));
            var (native, rust) = await f.CallAsync("fs/readFile", root => PathParams(root, "binary"));
            Assert.True(JsonElement.DeepEquals(native, rust));
            Assert.Equal(encoded, native.GetProperty("dataBase64").GetString());
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(f.NativeRoot, "binary"), Ct));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(f.RustRoot, "binary"), Ct));
        }
    }

    [Fact]
    public async Task DirectoryAndMetadataProjectionMatchRust()
    {
        await using var f = await Fixture.CreateAsync();
        await f.CompareAsync("fs/createDirectory", root => PathParams(root, "child/nested"));
        await f.CompareAsync("fs/writeFile", root => WriteParams(root, "child/note", "eA=="));
        foreach (var name in new[] { "child", "child/note" })
        {
            var (native, rust) = await f.CallAsync("fs/getMetadata", root => PathParams(root, name));
            var expectedKeys = new[] { "createdAtMs", "isDirectory", "isFile", "isSymlink", "modifiedAtMs", "sizeBytes" };
            foreach (var result in new[] { native, rust })
            {
                Assert.Equal(expectedKeys, result.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal));
                Assert.True(result.GetProperty("createdAtMs").TryGetInt64(out _));
                Assert.True(result.GetProperty("modifiedAtMs").TryGetInt64(out _));
                var size = result.GetProperty("sizeBytes");
                if (name == "child") Assert.Equal(JsonValueKind.Null, size.ValueKind);
                else Assert.Equal(1UL, size.GetUInt64());
            }
            foreach (var key in new[] { "isDirectory", "isFile", "isSymlink" })
                Assert.Equal(rust.GetProperty(key).GetBoolean(), native.GetProperty(key).GetBoolean());
        }
        var (nativeList, rustList) = await f.CallAsync("fs/readDirectory", root => PathParams(root, "child"));
        static (string? Name, bool Directory, bool File)[] Entries(JsonElement result) =>
            result.GetProperty("entries").EnumerateArray()
                .Select(e => (e.GetProperty("fileName").GetString(), e.GetProperty("isDirectory").GetBoolean(), e.GetProperty("isFile").GetBoolean()))
                .OrderBy(e => e.Item1, StringComparer.Ordinal).ToArray();
        Assert.Equal(Entries(rustList), Entries(nativeList));
        Assert.Equal(2, Entries(nativeList).Length);
    }

    [Fact]
    public async Task InvalidBase64PreservesExistingFileAndMatchesRustError()
    {
        await using var f = await Fixture.CreateAsync();
        await f.CompareAsync("fs/writeFile", root => WriteParams(root, "preserve", "b2xk"));
        foreach (var invalid in new[] { "Zg", "Zh==", "____" })
            await f.CompareErrorAsync("fs/writeFile", root => WriteParams(root, "preserve", invalid));
        var (native, rust) = await f.CallAsync("fs/readFile", root => PathParams(root, "preserve"));
        Assert.True(JsonElement.DeepEquals(native, rust));
        Assert.Equal("b2xk", native.GetProperty("dataBase64").GetString());
    }

    [Fact]
    public async Task RelativePathsAreRejectedWithMatchingError()
    {
        await using var f = await Fixture.CreateAsync();
        await f.CompareErrorAsync("fs/readFile", _ => new JsonObject { ["path"] = "relative" });
    }

    [Fact]
    public async Task CopyAndRemoveHaveMatchingEffects()
    {
        await using var f = await Fixture.CreateAsync();
        await f.CompareAsync("fs/createDirectory", root => PathParams(root, "source/nested"));
        await f.CompareAsync("fs/writeFile", root => WriteParams(root, "source/nested/data", "AAEC"));
        await f.CompareAsync("fs/copy", root => new JsonObject
        {
            ["sourcePath"] = Path.Combine(root, "source"),
            ["destinationPath"] = Path.Combine(root, "destination"),
            ["recursive"] = true,
        });
        await f.CompareAsync("fs/readFile", root => PathParams(root, "destination/nested/data"));
        await f.CompareAsync("fs/remove", root => PathParams(root, "destination"));
        foreach (var root in new[] { f.NativeRoot, f.RustRoot })
        {
            Assert.False(Directory.Exists(Path.Combine(root, "destination")));
            Assert.Equal(new byte[] { 0, 1, 2 }, await File.ReadAllBytesAsync(Path.Combine(root, "source/nested/data"), Ct));
        }
    }
}

[Trait("Category", "RustDifferential")]
public sealed class RustFileSearchDifferentialTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Start = "fuzzyFileSearch/sessionStart";
    private const string Update = "fuzzyFileSearch/sessionUpdate";
    private const string Stop = "fuzzyFileSearch/sessionStop";
    private const string Updated = "fuzzyFileSearch/sessionUpdated";
    private const string Completed = "fuzzyFileSearch/sessionCompleted";

    // Only this fixture creates entries, before the first traversal. No writers run during search.
    private sealed class StableFixtureLease : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Search : IAsyncDisposable
    {
        private readonly System.Threading.Channels.Channel<CodexAppServerNotification> events =
            System.Threading.Channels.Channel.CreateBounded<CodexAppServerNotification>(64);
        private readonly CodexFileSearch native;
        private readonly CodexAppServerClient rust;
        private readonly string root;
        // Rust starts walking at open. Its empty-query events may arrive before the first edit.
        private readonly HashSet<string> initial = new(StringComparer.Ordinal);

        internal Search(RustFileSystemDifferentialTests.Fixture fixture, params string[] files)
        {
            root = Directory.CreateDirectory(Path.Combine(fixture.RustRoot, "search")).FullName;
            foreach (var file in files)
            {
                var path = Path.Combine(root, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException());
                File.WriteAllText(path, "x");
            }
            rust = fixture.Server;
            var source = new CodexStableDirectoryFileSearchSource((request, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                if (request.ConnectionId != "owner" || request.Root != root) throw new UnauthorizedAccessException();
                return ValueTask.FromResult<IAsyncDisposable>(new StableFixtureLease());
            }, (_, _, _) => ValueTask.FromResult(false));
            native = new("owner", source,
                (method, body, ct) => events.Writer.WriteAsync(new(method, body.Clone()), ct),
                (failure, _) => throw new InvalidOperationException("Native search failed.", failure.Error));
        }

        private static JsonElement Element(JsonObject data)
        {
            using var document = JsonDocument.Parse(data.ToJsonString());
            return document.RootElement.Clone();
        }

        private async Task<JsonElement> CompareAsync(string method, JsonObject data)
        {
            var input = Element(data);
            var actual = await native.HandleAsync(method, input, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
            var expected = await rust.RequestAsync(method, input, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
            Assert.True(JsonElement.DeepEquals(expected, actual), $"{method}: Rust {expected}, native {actual}");
            return actual;
        }

        internal Task<JsonElement> OnceAsync() => CompareAsync("fuzzyFileSearch",
            new() { ["query"] = "abe", ["roots"] = new JsonArray(root), ["cancellationToken"] = "first" });
        internal async Task OpenAsync(string id)
        {
            await CompareAsync(Start, new() { ["sessionId"] = id, ["roots"] = new JsonArray(root) });
            Assert.True(initial.Add(id));
        }
        internal Task<JsonElement> StopAsync(string id) => CompareAsync(Stop, new() { ["sessionId"] = id });

        internal async Task MissingAsync(string id)
        {
            var input = Element(new() { ["sessionId"] = id, ["query"] = "alp" });
            var actual = await Assert.ThrowsAsync<CodexThreadRpcException>(() => native.HandleAsync(Update, input, Ct));
            var expected = await Assert.ThrowsAsync<CodexAppServerException>(() =>
                rust.RequestAsync(Update, input, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));
            Assert.Equal(-32600, expected.Code);
            Assert.Equal(expected.Code, actual.Code);
            Assert.Equal(expected.Message, actual.Message);
        }

        private async Task<JsonElement> SnapshotAsync(
            System.Threading.Channels.ChannelReader<CodexAppServerNotification> reader, string id, string query)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            JsonElement? latest = null;
            while (true)
            {
                var notice = await reader.ReadAsync(deadline.Token);
                if (notice.Method is not (Updated or Completed)) continue;
                var data = notice.Params ?? throw new InvalidDataException("Missing notification body.");
                var session = data.GetProperty("sessionId").GetString() ?? throw new InvalidDataException();
                if (ReferenceEquals(reader, rust.Notifications) && initial.Contains(session))
                {
                    if (notice.Method == Completed)
                    {
                        initial.Remove(session);
                        continue;
                    }
                    if (data.GetProperty("query").GetString() == "")
                    {
                        // The fixture contains at most two files in a streaming test.
                        Assert.InRange(data.GetProperty("files").GetArrayLength(), 0, 2);
                        continue;
                    }
                    initial.Remove(session);
                }
                Assert.Equal(id, session);
                if (notice.Method == Completed)
                    return latest ?? throw new InvalidDataException("Completion before snapshot.");
                Assert.Equal(query, data.GetProperty("query").GetString());
                Assert.InRange(data.GetProperty("files").GetArrayLength(), 0, 50);
                latest = data;
            }
        }

        internal async Task<JsonElement[]> EditAsync(string id, string query)
        {
            await CompareAsync(Update, new() { ["sessionId"] = id, ["query"] = query });
            var actual = await SnapshotAsync(events.Reader, id, query);
            var expected = await SnapshotAsync(rust.Notifications, id, query);
            Assert.True(JsonElement.DeepEquals(expected, actual), $"Rust {expected}, native {actual}");
            return actual.GetProperty("files").EnumerateArray().ToArray();
        }

        public ValueTask DisposeAsync() => native.DisposeAsync();
    }

    [Fact]
    public async Task OneShotTokenScoresAndIndicesMatchRust()
    {
        await using var fixture = await RustFileSystemDifferentialTests.Fixture.CreateAsync();
        await using var search = new Search(fixture, "abc", "abcde", "abexy", "zzz.txt", "👩‍💻/abce");
        var results = (await search.OnceAsync()).GetProperty("files");
        Assert.Equal(3, results.GetArrayLength());
        Assert.Equal("abexy", results[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task GraphemeCaseAndClearedSnapshotMatchRust()
    {
        await using var fixture = await RustFileSystemDifferentialTests.Fixture.CreateAsync();
        await using var search = new Search(fixture, "👩‍💻alpha.txt", "beta.txt");
        await search.OpenAsync("s");
        var file = Assert.Single(await search.EditAsync("s", "ALP"));
        Assert.Equal(new[] { 1, 2, 3 }, file.GetProperty("indices").EnumerateArray().Select(v => v.GetInt32()));
        Assert.Equal("beta.txt", Assert.Single(await search.EditAsync("s", "bet")).GetProperty("path").GetString());
        Assert.Empty(await search.EditAsync("s", ""));
        await search.StopAsync("s");
    }

    [Fact]
    public async Task MissingAndStoppedSessionErrorsMatchRust()
    {
        await using var fixture = await RustFileSystemDifferentialTests.Fixture.CreateAsync();
        await using var search = new Search(fixture, "alpha.txt");
        await search.MissingAsync("s");
        await search.OpenAsync("s");
        await search.StopAsync("s");
        await search.MissingAsync("s");
    }

    [Fact]
    public async Task StoppingOneSessionPreservesOtherSession()
    {
        await using var fixture = await RustFileSystemDifferentialTests.Fixture.CreateAsync();
        await using var search = new Search(fixture, "alpha.txt", "beta.txt");
        await search.OpenAsync("a");
        await search.OpenAsync("b");
        Assert.Single(await search.EditAsync("a", "alp"));
        Assert.Equal("beta.txt", Assert.Single(await search.EditAsync("b", "bet")).GetProperty("path").GetString());
        await search.StopAsync("a");
        await search.MissingAsync("a");
        Assert.Equal("alpha.txt", Assert.Single(await search.EditAsync("b", "alp")).GetProperty("path").GetString());
        await search.StopAsync("b");
    }
}
