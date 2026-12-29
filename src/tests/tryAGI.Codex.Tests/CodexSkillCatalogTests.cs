using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class CodexSkillCatalogTests
{
    private static readonly CodexSkillDiscoveryContext Context = new("account", "connection", "/repo",
        "grants-1", "config-1", "thread", "env");
    private static CodexSkillRoot Root(string path, string fs = "host", bool enabled = true) =>
        new(new(fs, path), CodexSkillScope.Repo, Enabled: enabled);
    private static CodexSkillDocument Skill(string name, string path, string? alias = null, bool implicitAllowed = true) =>
        new(name, "Description", path, alias, AllowImplicitInvocation: implicitAllowed);
    private static CodexSkillRootInventory Inventory(params CodexSkillDocument[] documents) => new(documents, []);
    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task SkillRootsHonorProjectBoundaryAndSortAfterDiscovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var plan = new CodexSkillRootPlan(
            [Root("/project"), Root("/admin") with { Scope = CodexSkillScope.Admin },
             Root("/system") with { Scope = CodexSkillScope.System }],
            [Root("/plugin") with { Scope = CodexSkillScope.User, PluginId = "plugin" }],
            [new("host", "/plugin"), new("host", "/extra")],
            [new("remote", "/parent"), new("remote", "/cwd")], false, true);
        Assert.Equal(new[] { "/project", "/admin", "/system", "/plugin", "/extra", "/cwd" },
            plan.SelectRoots().Select(r => r.Identity.Path));
        Assert.Equal("plugin", plan.SelectRoots()[3].PluginId);
        Assert.DoesNotContain((plan with { RepositoryEnabled = false }).SelectRoots(), r => r.Scope == CodexSkillScope.Repo);
        var pool = new CodexSkillCatalogPool(2);
        var rpc = new CodexSkillRpc(Context, (_, _, _) => Task.FromResult(pool.Bind(Context,
            plan with { HasProjectMarker = true }, [])), (request, _) =>
            {
                var path = request.Root.Identity.Path;
                return Task.FromResult(Inventory(Skill(path[1..], path + "/SKILL.md")));
            }, context => context == Context);
        var response = await rpc.InvokeAsync("skills/list", cancellationToken: ct);
        Assert.Equal(new[] { "cwd", "parent", "project", "extra", "plugin", "system", "admin" },
            response.GetProperty("data")[0].GetProperty("skills").EnumerateArray()
                .Select(s => s.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task DirectoryPoolSeparatesCwdsAndFencesChangedGrantsAndEviction()
    {
        var ct = TestContext.Current.CancellationToken;
        var pool = new CodexSkillCatalogPool(2);
        var plan = new CodexSkillRootPlan([Root("/a")], [], [], [], false, true);
        var first = pool.Bind(Context, plan, []);
        var snapshot = await first.Catalog.DiscoverAsync(Context, first.Roots, [],
            (_, _) => Task.FromResult(Inventory()), ct);
        var second = pool.Bind(Context with { WorkingDirectory = "/b" }, plan, []);
        Assert.NotSame(first.Catalog, second.Catalog);
        Assert.Same(first.Catalog, pool.Bind(Context, plan, []).Catalog);
        var changed = pool.Bind(Context with { AccessKey = "changed" }, plan, []);
        Assert.NotSame(first.Catalog, changed.Catalog);
        Assert.False(first.Catalog.IsCurrent(snapshot));
        var next = await changed.Catalog.DiscoverAsync(changed.Context, changed.Roots, [],
            (_, _) => Task.FromResult(Inventory()), ct);
        pool.Bind(Context with { WorkingDirectory = "/c" }, plan, []);
        Assert.True(changed.Catalog.IsCurrent(next));
        pool.Bind(Context with { WorkingDirectory = "/d" }, plan, []);
        Assert.False(changed.Catalog.IsCurrent(next));
        pool.Invalidate();
    }

    [Fact]
    public async Task PrepareTurnInputMatchesRustSkillFragmentAndFencesImplicitReads()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new CodexSkillCatalog();
        var snapshot = await catalog.DiscoverAsync(Context, [Root("/root")], [],
            (_, _) => Task.FromResult(Inventory(Skill("demo", "skills/demo/SKILL.md", "/alias", false),
                Skill("implicit", "skill://p/b"), Skill("explicitonly", "/restricted", implicitAllowed: false),
                Skill("denied", "/denied"))), ct);
        var reads = new List<string>();
        var result = await catalog.PrepareTurnInputAsync(Context, snapshot,
            [new CodexSkillInput("demo", "/alias"), new CodexTextInput("$demo")],
            [new("other", "skill://p/b"), new("host", "/restricted"), new("host", "skill://p/b"),
             new("host", "skill://p/b"), new("host", "/denied")],
            (request, _) =>
            {
                var name = request.Skill.Document.Name;
                reads.Add(name);
                if (name == "denied") throw new UnauthorizedAccessException("private-detail");
                return Task.FromResult("body");
            }, cancellationToken: ct);
        Assert.Equal(new[] { "demo", "implicit", "denied" }, reads);
        Assert.DoesNotContain("private-detail", Assert.Single(result.Errors).Message);
        Assert.Equal(2, result.Messages.Count);
        var message = result.Messages[0];
        Assert.Equal("message", message.GetProperty("type").GetString());
        Assert.Equal("user", message.GetProperty("role").GetString());
        var content = Assert.Single(message.GetProperty("content").EnumerateArray());
        Assert.Equal("input_text", content.GetProperty("type").GetString());
        // Rust core/src/context_manager/history_tests.rs, drop_last_n_user_turns_ignores_session_prefix_user_messages
        Assert.Equal("<skill>\n<name>demo</name>\n<path>skills/demo/SKILL.md</path>\nbody\n</skill>",
            content.GetProperty("text").GetString());
        Assert.Contains("<path>skill://p/b</path>", result.Messages[1].GetProperty("content")[0].GetProperty("text").GetString());
        catalog.Invalidate();
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.PrepareTurnInputAsync(Context, snapshot,
            [], [], (_, _) => Task.FromResult("stale"), cancellationToken: ct));
    }

    [Fact]
    public async Task SkillsListPreservesRequestedCwdOrderAndProjectsOnlyPublicFields()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new CodexSkillCatalog();
        var root = Root("/plugin") with { PluginId = "p" };
        var loads = 0;
        var rpc = new CodexSkillRpc(Context, (cwd, _, _) => cwd == "denied"
            ? throw new UnauthorizedAccessException("private-detail")
            : Task.FromResult(new CodexSkillListingScope(catalog, Context, [root],
                [new("host", "skill://plugin/a")])),
            (_, _) =>
            {
                loads++;
                return Task.FromResult(Inventory(Skill("alpha", "skill://plugin/a", "/alias") with
                {
                    Metadata = Json("""
                        {"private":"private-detail","enabled":true,"path":"wrong","interface":{"displayName":"Alpha","iconSmallUrl":"private-detail"},
                         "dependencies":{"tools":[{"type":"mcp","value":"calendar","private":"private-detail"}]}}
                        """),
                }));
            }, context => context == Context);
        var response = await rpc.InvokeAsync("skills/list", Json("""{"cwds":[".","denied","."],"forceReload":true}"""), ct);
        var data = response.GetProperty("data");
        Assert.Equal(new[] { ".", "denied", "." }, data.EnumerateArray().Select(x => x.GetProperty("cwd").GetString()));
        Assert.Equal(1, loads);
        Assert.Single(data[1].GetProperty("errors").EnumerateArray());
        Assert.Empty(data[1].GetProperty("skills").EnumerateArray());
        Assert.DoesNotContain("private-detail", response.GetRawText());
        var item = data[0].GetProperty("skills")[0];
        Assert.False(item.GetProperty("enabled").GetBoolean());
        Assert.Equal("skill://plugin/a", item.GetProperty("path").GetString());
        Assert.Equal("repo", item.GetProperty("scope").GetString());
        Assert.Equal("p", item.GetProperty("pluginId").GetString());
        Assert.Equal("Alpha", item.GetProperty("interface").GetProperty("displayName").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("interface").GetProperty("iconSmallUrl").ValueKind);
        Assert.Equal("calendar", item.GetProperty("dependencies").GetProperty("tools")[0].GetProperty("value").GetString());
    }

    [Fact]
    public async Task SkillsListDefaultsToSessionAndRefreshesOnForceOrGrantChange()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new CodexSkillCatalog();
        var current = Context;
        var calls = 0;
        var rpc = new CodexSkillRpc(Context, (cwd, reload, _) =>
        {
            Assert.Equal(Context.WorkingDirectory, cwd);
            return Task.FromResult(new CodexSkillListingScope(catalog, current,
                [Root("/system") with { Scope = CodexSkillScope.System }], [], ConfigToolsEnabled: reload));
        }, (_, _) =>
        {
            calls++;
            return Task.FromResult(Inventory(Skill("match-settings-to-the-task", "/settings")));
        }, context => context == current);
        var first = await rpc.InvokeAsync("skills/list", cancellationToken: ct);
        Assert.Empty(first.GetProperty("data")[0].GetProperty("skills").EnumerateArray());
        await rpc.InvokeAsync("skills/list", Json("""{"cwds":[]}"""), ct);
        Assert.Equal(1, calls);
        var refreshed = await rpc.InvokeAsync("skills/list", Json("""{"forceReload":true}"""), ct);
        Assert.Single(refreshed.GetProperty("data")[0].GetProperty("skills").EnumerateArray());
        Assert.Equal(2, calls);
        current = current with { AccessKey = "changed" };
        await rpc.InvokeAsync("skills/list", cancellationToken: ct);
        Assert.Equal(3, calls);
        current = current with { AccountId = "foreign" };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rpc.InvokeAsync("skills/list", cancellationToken: ct));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task SkillsListFencesPriorDirectoriesAndRejectsInvalidInputBeforeDiscovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new CodexSkillCatalog();
        var resolutions = 0;
        var rpc = new CodexSkillRpc(Context, (cwd, _, _) =>
        {
            resolutions++;
            if (cwd == "second") first.Invalidate();
            return Task.FromResult(new CodexSkillListingScope(cwd == "first" ? first : new(),
                Context with { WorkingDirectory = cwd }, [Root("/root")], []));
        }, (_, _) => Task.FromResult(Inventory()), _ => true);
        foreach (var invalid in new[] { """{"cwds":["first",false]}""", """{"forceReload":1}""",
            """{"cwds":[],"cwds":[]}""", """{"accessKey":"untrusted"}""" })
        {
            var error = await Assert.ThrowsAsync<CodexThreadRpcException>(() => rpc.InvokeAsync("skills/list", Json(invalid), ct));
            Assert.Equal(-32602, error.Code);
        }
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rpc.InvokeAsync("skills/list", cancellationToken: canceled.Token));
        Assert.Equal(0, resolutions);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rpc.InvokeAsync("skills/list",
            Json("""{"cwds":["first","second"]}"""), ct));
    }

    [Fact]
    public async Task RootOrderDeduplicationAndDisabledRootsDoNotLoad()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new CodexSkillCatalog();
        var roots = new[] { Root("/first"), Root("/disabled", enabled: false), Root("/first"), Root("/second") };
        var loaded = new List<string>();
        Task<CodexSkillRootInventory> Load(CodexSkillLoadRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            loaded.Add(request.Root.Identity.Path);
            return Task.FromResult(request.Root.Identity.Path == "/first"
                ? Inventory(Skill("alpha", "/a/SKILL.md"), Skill("beta", "/b/SKILL.md"))
                : Inventory(Skill("duplicate", "/a/SKILL.md"), Skill("gamma", "/c/SKILL.md")));
        }
        var snapshot = await catalog.DiscoverAsync(Context, roots, [], Load, ct);
        Assert.Equal(new[] { "/first", "/second" }, loaded);
        Assert.Equal(new[] { "alpha", "beta", "gamma" }, snapshot.Entries.Select(entry => entry.Document.Name));
        Assert.Same(snapshot, await catalog.DiscoverAsync(Context, roots, [], Load, ct));
        Assert.Equal(2, loaded.Count);
        var newContext = Context with { AccessKey = "grants-2" };
        Assert.NotSame(snapshot, await catalog.DiscoverAsync(newContext, roots, [], Load, ct));
        Assert.Equal(4, loaded.Count);
    }

    [Fact]
    public async Task StructuredAndLinkedPathsWinOverPlainNamesInRustOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new CodexSkillCatalog();
        var snapshot = await catalog.DiscoverAsync(Context, [Root("/root")], [],
            (_, _) => Task.FromResult(Inventory(
                Skill("alpha", "/a/SKILL.md", "/alias/SKILL.md"), Skill("beta", "/b/SKILL.md"),
                Skill("gamma", "/c/SKILL.md"))), ct);
        var selected = snapshot.Select([new CodexTextInput("$beta $alpha [$gamma](skill:///c/SKILL.md)"),
            new CodexSkillInput("alpha", "/alias/SKILL.md")]);
        Assert.Equal(new[] { "alpha", "gamma", "beta" }, selected.Select(entry => entry.Document.Name));
    }

    [Fact]
    public async Task AmbiguousNamesAndConnectorConflictsRequireExactPaths()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new CodexSkillCatalog();
        var snapshot = await catalog.DiscoverAsync(Context, [Root("/root")], [],
            (_, _) => Task.FromResult(Inventory(
                Skill("dup", "/one/SKILL.md"), Skill("dup", "/two/SKILL.md"),
                Skill("calendar", "/cal/SKILL.md"), Skill("PATH", "/path/SKILL.md"))), ct);
        var connectors = new Dictionary<string, int> { ["calendar"] = 1 };
        Assert.Empty(snapshot.Select([new CodexTextInput("$dup $calendar $PATH")], connectors));
        Assert.Empty(snapshot.Select([new CodexTextInput("[$calendar](app://calendar) [$dup](plugin://dup)")], connectors));
        Assert.Equal(new[] { "/two/SKILL.md", "/cal/SKILL.md" },
            snapshot.Select([new CodexTextInput("[$dup](/two/SKILL.md) [$calendar](/cal/SKILL.md)")], connectors)
                .Select(entry => entry.Identity.Path));
    }

    [Fact]
    public async Task DisabledAndMissingStructuredSelectionNeverFallsBackByName()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new CodexSkillCatalog();
        var snapshot = await catalog.DiscoverAsync(Context, [Root("/root")], [new("host", "/disabled/SKILL.md")],
            (_, _) => Task.FromResult(Inventory(Skill("alpha", "/enabled/SKILL.md"),
                Skill("alpha", "/disabled/SKILL.md", "/alias/SKILL.md"))), ct);
        Assert.Single(snapshot.Select([new CodexTextInput("$alpha")]));
        Assert.Empty(snapshot.Select([new CodexSkillInput("alpha", "/missing/SKILL.md"), new CodexTextInput("$alpha")]));
        Assert.Empty(snapshot.Select([new CodexSkillInput("alpha", "/alias/SKILL.md"), new CodexTextInput("$alpha")]));
        Assert.Empty(snapshot.Select([new CodexTextInput("[$alpha](/missing/SKILL.md)")]));
    }

    [Fact]
    public async Task SamePathDifferentFilesystemsCannotAliasWithoutExplicitResolver()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new CodexSkillCatalog();
        var snapshot = await catalog.DiscoverAsync(Context, [Root("/root", "host"), Root("/root", "executor")], [],
            (_, _) => Task.FromResult(Inventory(Skill("shared", "/same/SKILL.md"))), ct);
        Assert.Equal(2, snapshot.Entries.Count);
        Assert.Empty(snapshot.Select([new CodexSkillInput("shared", "/same/SKILL.md")]));
        var selected = Assert.Single(snapshot.Select([new CodexSkillInput("shared", "file:///same/SKILL.md")],
            resolvePath: _ => new CodexSkillPath("executor", "/same/SKILL.md")));
        Assert.Equal("executor", selected.Identity.FileSystemId);
        Assert.Empty(snapshot.Select([new CodexSkillInput("shared", "/same/SKILL.md")], resolvePath: _ => null));
    }

    [Fact]
    public async Task InstructionsRequireCurrentAuthorityAndNoImplicitInvocationWhenDisabled()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new CodexSkillCatalog();
        var snapshot = await catalog.DiscoverAsync(Context, [Root("/root")], [],
            (_, _) => Task.FromResult(Inventory(Skill("alpha", "/a/SKILL.md", implicitAllowed: false),
                Skill("beta", "/b/SKILL.md"))), ct);
        Assert.Null(snapshot.FindImplicitDocument(new("host", "/a/SKILL.md")));
        Assert.Equal("beta", snapshot.FindImplicitDocument(new("host", "/b/SKILL.md"))!.Document.Name);
        var selected = snapshot.Select([new CodexTextInput("$alpha $beta")]);
        var instructions = await catalog.ReadInstructionsAsync(Context, snapshot, selected, (request, token) =>
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(Context, request.Context);
            if (request.Skill.Document.Name == "beta") throw new UnauthorizedAccessException();
            return Task.FromResult("Exact skill contents");
        }, ct);
        Assert.Equal("Exact skill contents", Assert.Single(instructions.Items).Contents);
        Assert.Single(instructions.Errors);
        catalog.Invalidate();
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ReadInstructionsAsync(Context, snapshot, selected,
            (_, _) => throw new InvalidOperationException("Stale snapshot must not read."), ct));
    }

    [Fact]
    public async Task InFlightDiscoveryAndReadCannotPublishAfterInvalidation()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new CodexSkillCatalog();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = catalog.DiscoverAsync(Context, [Root("/root")], [], async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Inventory(Skill("alpha", "/a/SKILL.md"));
        }, ct);
        await entered.Task.WaitAsync(ct);
        catalog.Invalidate();
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        var snapshot = await catalog.DiscoverAsync(Context, [Root("/root")], [],
            (_, _) => Task.FromResult(Inventory(Skill("alpha", "/a/SKILL.md"))), ct);
        var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = catalog.ReadInstructionsAsync(Context, snapshot, snapshot.Entries, async (_, token) =>
        {
            readEntered.TrySetResult();
            await readRelease.Task.WaitAsync(token);
            return "Stale content";
        }, ct);
        await readEntered.Task.WaitAsync(ct);
        catalog.Invalidate();
        readRelease.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reading);
    }

    [Fact]
    public async Task NewAuthorityFencesPreviousScanBeforeWaitingForItsCompletion()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new CodexSkillCatalog();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = catalog.DiscoverAsync(Context, [Root("/root")], [], async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Inventory(Skill("old", "/old/SKILL.md"));
        }, ct);
        await entered.Task.WaitAsync(ct);
        var newer = catalog.DiscoverAsync(Context with { AccessKey = "revoked" }, [Root("/root")], [],
            (_, _) => Task.FromResult(Inventory()), ct);
        release.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => old);
        Assert.Empty((await newer).Entries);
    }

    [Fact]
    public void FrontmatterExtractsOnlyLeadingYamlAndNormalizesDecodedScalars()
    {
        var result = CodexSkillFrontmatter.Parse("---\r\nname: omitted\r\ndescription: |\r\n  long description\r\n---\r\nDo not parse the body.", "fallback", yaml =>
        {
            Assert.Equal("name: omitted\ndescription: |\n  long description", yaml);
            return Json("""{"description":"  long\n description ","metadata":{"short-description":" short  desc "}}""");
        });
        Assert.Equal(new CodexSkillFrontmatterMetadata("fallback", "long description", "short desc"), result);
        Assert.Throws<FormatException>(() => CodexSkillFrontmatter.Parse("No frontmatter", "fallback",
            _ => throw new InvalidOperationException("No decoder call.")));
        Assert.Throws<FormatException>(() => CodexSkillFrontmatter.Parse("---\na\n---", "fallback", _ => Json("{}")));
        Assert.Throws<FormatException>(() => CodexSkillFrontmatter.Parse("---\na\n---", new string('a', 65),
            _ => Json("""{"description":"x"}""")));
    }
}
