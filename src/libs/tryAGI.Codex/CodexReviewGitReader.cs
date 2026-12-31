using System.Collections.ObjectModel;
using System.Text;

namespace tryAGI.Codex;

/// <summary>Host lease over an immutable, read-only repository view. Pin the exact
/// account, operation, thread revision, index and worktree. The command adapter must
/// isolate Git configuration and environment, disable child helpers and network access,
/// and confine reads to the approved view and trusted runtime. Never use a live checkout.</summary>
public interface ICodexReviewRepositoryLease : IAsyncDisposable
{
    /// <summary>Absolute path to the trusted Git binary.</summary>
    string GitExecutable { get; }
    /// <summary>Absolute root of the approved snapshot.</summary>
    string Root { get; }
    /// <summary>Executor enforcing this lease on every invocation.</summary>
    ICodexCommandAdapter Commands { get; }
    /// <summary>Signal cancellation on loss of source identity or authorization.</summary>
    CancellationToken Revoked { get; }
}

/// <summary>Bounded Git diff reader for the native inline review runner.
/// Bind ReadAsync as the reader of CodexInlineReviewAdapter.</summary>
public sealed class CodexReviewGitReader
{
    private readonly Func<CodexReviewContext, CodexReviewTarget, long, CancellationToken,
        ValueTask<ICodexReviewRepositoryLease>> acquire;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Require an explicit repository authorization and snapshot provider.</summary>
    public CodexReviewGitReader(Func<CodexReviewContext, CodexReviewTarget, long, CancellationToken,
        ValueTask<ICodexReviewRepositoryLease>> acquire)
        => this.acquire = acquire ?? throw new ArgumentNullException(nameof(acquire));

    /// <summary>Read an authorized immutable snapshot without running shell strings or
    /// admitting a model turn. No partial diff is returned on failure.</summary>
    public async ValueTask<CodexReviewDiff> ReadAsync(CodexReviewContext context, CodexReviewTarget target,
        long revision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(target);
        if (context.Method != "review/start" || context.OperationId == Guid.Empty || revision < 1 ||
            target.Type is not ("uncommittedChanges" or "commit" or "baseBranch"))
            throw new ArgumentException("Invalid repository review.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        await using var view = await acquire(context, target, revision, budget.Token).ConfigureAwait(false);
        if (view is null || !view.Revoked.CanBeCanceled || !Path.IsPathFullyQualified(view.GitExecutable) ||
            !Path.IsPathFullyQualified(view.Root) || view.Commands is null)
            throw new UnauthorizedAccessException("Repository view unavailable.");
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, view.Revoked);
        var ct = scope.Token;
        var remaining = 256 * 1024;
        async Task<(int Exit, string Output)> Run(bool allowDifference, params string[] args)
        {
            ct.ThrowIfCancellationRequested();
            if (remaining <= 0) throw new InvalidDataException("Review output limit exceeded.");
            string[] argv = [view.GitExecutable, "--no-pager", "--no-optional-locks", "--no-replace-objects",
                "--literal-pathspecs", "-c", "core.fsmonitor=false", "-c", "diff.submodule=short",
                "-c", "color.ui=false", .. args];
            var execution = Guid.NewGuid();
            var request = new CodexCommandRequest(execution, execution.ToString("N"), context.ConnectionId,
                Array.AsReadOnly(argv), view.Root, ReadOnlyDictionary<string, string?>.Empty,
                false, false, true, null, null, null, remaining, TimeSpan.FromSeconds(30));
            using var buffer = new MemoryStream();
            var error = false;
            ValueTask Capture(CodexCommandStream stream, ReadOnlyMemory<byte> data, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                ct.ThrowIfCancellationRequested();
                lock (buffer)
                {
                    if (data.Length > remaining) throw new InvalidDataException("Review output limit exceeded.");
                    remaining -= data.Length;
                    if (stream == CodexCommandStream.Stdout) buffer.Write(data.Span);
                    else if (!data.IsEmpty) error = true;
                }
                return ValueTask.CompletedTask;
            }
            await using var process = await view.Commands.StartAsync(request, Capture, ct).ConfigureAwait(false);
            var exit = await process.Completion.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (error || exit != 0 && !(allowDifference && exit == 1))
                throw new InvalidDataException("Confined Git read failed.");
            return (exit, Utf8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length)));
        }

        async Task<string> Git(bool allowDifference, params string[] args) =>
            (await Run(allowDifference, args).ConfigureAwait(false)).Output;

        static string ObjectId(string raw)
        {
            var id = raw.TrimEnd('\r', '\n');
            if (id.Length is not (40 or 64) || !id.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Expected one resolved Git object.");
            return id;
        }
        async Task<string> Resolve(string name) => ObjectId(await Git(false, "rev-parse",
            "--verify", "--end-of-options", name + "^{commit}").ConfigureAwait(false));

        string[] flags = ["--no-ext-diff", "--no-textconv", "--no-color", "--no-renames",
            "--ignore-submodules=dirty", "--src-prefix=a/", "--dst-prefix=b/"];
        if (target.Type == "commit")
        {
            if (target.Sha is not { Length: >= 4 and <= 64 } sha || !sha.All(char.IsAsciiHexDigit))
                throw new ArgumentException("Invalid commit ID.");
            var commit = await Resolve(sha).ConfigureAwait(false);
            var changes = await Git(false, ["diff-tree", "--root", "--no-commit-id", "--diff-merges=first-parent",
                "-r", "-p", .. flags, commit, "--"]).ConfigureAwait(false);
            return new(commit, changes);
        }
        if (target.Type == "baseBranch")
        {
            var head = await Resolve("HEAD").ConfigureAwait(false);
            var branch = target.Branch;
            if (string.IsNullOrWhiteSpace(branch) || branch.StartsWith('-') || branch.Contains("@{", StringComparison.Ordinal)
                || branch.Any(char.IsControl))
                throw new ArgumentException("Invalid branch name.");
            var reference = branch.StartsWith("refs/heads/", StringComparison.Ordinal) ||
                branch.StartsWith("refs/remotes/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;
            await Git(false, "check-ref-format", reference).ConfigureAwait(false);
            var baseline = await Resolve(reference).ConfigureAwait(false);
            var common = ObjectId(await Git(false, "merge-base", baseline, head).ConfigureAwait(false));
            return new(head, await Git(false, ["diff", .. flags, common, "--"]).ConfigureAwait(false));
        }
        var resolved = await Run(true, "rev-parse", "--verify", "--quiet", "--end-of-options",
            "HEAD^{commit}").ConfigureAwait(false);
        string source;
        if (resolved.Exit == 0) source = ObjectId(resolved.Output);
        else
        {
            // Unborn branch only. A broken object or detached HEAD must not
            // silently turn into a diff against the empty tree.
            var symbolic = (await Git(false, "symbolic-ref", "--quiet", "HEAD").ConfigureAwait(false))
                .TrimEnd('\r', '\n');
            if (!symbolic.StartsWith("refs/heads/", StringComparison.Ordinal) || symbolic.Any(char.IsControl))
                throw new InvalidDataException("Invalid unborn branch.");
            await Git(false, "check-ref-format", symbolic).ConfigureAwait(false);
            var exists = await Run(true, "show-ref", "--verify", "--quiet", "--", symbolic).ConfigureAwait(false);
            if (exists.Exit != 1) throw new InvalidDataException("Unresolvable branch tip.");
            source = "unborn:" + symbolic;
        }
        // With no explicit revision Git uses HEAD or, for an unborn branch, the empty tree.
        var staged = await Git(false, ["diff", "--cached", .. flags, "--"]).ConfigureAwait(false);
        var unstaged = await Git(false, ["diff", .. flags, "--"]).ConfigureAwait(false);
        var names = await Git(false, "ls-files", "--others", "--exclude-standard", "-z", "--").ConfigureAwait(false);
        var untracked = new StringBuilder();
        var count = 0;
        while (names.Length > 0)
        {
            var end = names.IndexOf('\0');
            if (end < 1 || ++count > 64) throw new InvalidDataException("Invalid or excessive untracked paths.");
            var name = names[..end];
            names = names[(end + 1)..];
            if (Path.IsPathRooted(name) || name.Split('/', '\\').Any(part => part is "" or "." or ".."))
                throw new InvalidDataException("Invalid repository path.");
            var patch = await Git(true, ["diff", "--no-index", .. flags, "--", "/dev/null", "./" + name])
                .ConfigureAwait(false);
            if (patch.Length == 0) throw new InvalidDataException("Missing untracked diff.");
            untracked.Append(patch);
        }
        ct.ThrowIfCancellationRequested();
        return new(source, unstaged, staged, untracked.ToString());
    }
}
