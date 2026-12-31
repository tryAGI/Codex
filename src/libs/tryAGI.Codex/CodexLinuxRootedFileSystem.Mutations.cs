using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace tryAGI.Codex;

public sealed partial class CodexHandleRootedFileSystem
{
    private sealed record Step(string Path, Metadata Entry, string? Destination, Metadata? Prior, string? Temporary);

    private Task<JsonElement> MutateAsync(string method, JsonElement? args, CancellationToken ct)
    {
        var json = CodexFileSystemJson.Default;
        var empty = JsonSerializer.SerializeToElement(new CodexFsEmpty(), json.CodexFsEmpty);
        Task<JsonElement> Run(string path, Func<Task> action, string? source = null)
        {
            _ = Relative(path);
            return ExecuteAsync(new(connection, method, source is null ? [] : [source], [path]), ct, async () =>
            {
                await action().ConfigureAwait(false);
                return empty;
            });
        }

        switch (method)
        {
            case "fs/createDirectory":
                var mkdir = Parse(args, json.CodexFsCreateDirectory, "path", "recursive");
                return Run(mkdir.Path, () => MakeDirectoriesAsync(method, mkdir.Path, mkdir.Recursive ?? true, ct));
            case "fs/createUniqueDirectory":
                var unique = Parse(args, CodexAppServerJson.Default.CodexAppServerFsCreateUniqueDirectoryParams,
                    "path", "resolveSymlinksThrough", "subdirectories");
                _ = Relative(unique.Path);
                return ExecuteAsync(new(connection, method, [], [unique.Path]), ct, () => UniqueAsync(unique, ct));
            case "fs/writeFile":
                var write = Parse(args, json.CodexFsWriteFile, "path", "dataBase64");
                if (write.DataBase64 is null || write.DataBase64.Length > (MaxBytes + 2) / 3 * 4)
                    throw Invalid("Invalid write size.");
                byte[] bytes;
                try { bytes = Convert.FromBase64String(write.DataBase64); }
                catch (FormatException) { throw Invalid("Invalid write encoding."); }
                if (bytes.Length > MaxBytes || Convert.ToBase64String(bytes) != write.DataBase64)
                    throw Invalid("Invalid write encoding.");
                return Run(write.Path, async () =>
                {
                    var temporary = await AuthorizeTemporaryAsync(method, write.Path, ct).ConfigureAwait(false);
                    await ReplaceAsync(write.Path, Lookup(Relative(write.Path)), bytes, temporary, ct).ConfigureAwait(false);
                });
            case "fs/copy":
                var copy = Parse(args, json.CodexFsCopy, "sourcePath", "destinationPath", "recursive");
                _ = Relative(copy.SourcePath);
                _ = Relative(copy.DestinationPath);
                if (copy.SourcePath == copy.DestinationPath ||
                    copy.DestinationPath.StartsWith(copy.SourcePath + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                    copy.SourcePath.StartsWith(copy.DestinationPath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw Invalid("Overlapping copy roots.");
                return Run(copy.DestinationPath, () => TreeAsync(method, copy.SourcePath, copy.DestinationPath,
                    copy.Recursive, false, ct), copy.SourcePath);
            case "fs/remove":
                var remove = Parse(args, json.CodexFsRemove, "path", "force", "recursive");
                return Run(remove.Path, () => TreeAsync(method, remove.Path, null,
                    remove.Recursive ?? true, remove.Force ?? true, ct));
            default: throw Invalid("Unsupported mutation.");
        }
    }

    private SafeFileHandle Parent(string path)
    {
        var directory = path[..path.LastIndexOf(Path.DirectorySeparatorChar)];
        return Open(handle, Relative(directory, true), Directory | PathOnly) ?? throw new DirectoryNotFoundException();
    }

    private static string Leaf(string path) => path[(path.LastIndexOf(Path.DirectorySeparatorChar) + 1)..];

    private static bool TryMakeDirectory(SafeFileHandle parent, string name)
    {
        if (OperatingSystem.IsWindows())
        {
            using var folder = OpenWindows(parent, name, CreateFolder, false);
            return folder is not null;
        }
        if (Mkdir(parent, name, PrivateDirectory) == 0) return true;
        var code = Marshal.GetLastPInvokeError();
        if (code == Exists) return false;
        throw Error(code);
    }

    private static void DeleteEntry(SafeFileHandle parent, string name, Metadata identity)
    {
        if (OperatingSystem.IsWindows()) RemoveWindows(parent, name, identity);
        else if (Unlink(parent, name, identity.IsDirectory ? 0x200 : 0) != 0)
            throw Error(Marshal.GetLastPInvokeError());
    }

    private async Task MakeDirectoriesAsync(string method, string path, bool recursive, CancellationToken ct)
    {
        if (path == root && recursive) return;
        var current = root;
        var missing = new List<string>();
        foreach (var name in Relative(path).Split(Path.DirectorySeparatorChar))
        {
            current += Path.DirectorySeparatorChar + name;
            ct.ThrowIfCancellationRequested();
            if (Lookup(Relative(current)) is { } prior)
            {
                if (!prior.IsDirectory || !recursive && current == path) throw new IOException("Directory conflict.");
                continue;
            }
            if (!recursive && current != path) throw new DirectoryNotFoundException();
            await authorize(new(connection, method, [], [current]), ct).ConfigureAwait(false);
            missing.Add(current);
        }
        foreach (var target in missing)
        {
            ct.ThrowIfCancellationRequested();
            CheckRoot();
            using var parent = Parent(target);
            if (!TryMakeDirectory(parent, Leaf(target))) throw new IOException("Directory already exists.");
        }
    }

    private async Task<JsonElement> UniqueAsync(CodexAppServerFsCreateUniqueDirectoryParams args, CancellationToken ct)
    {
        const string method = "fs/createUniqueDirectory";
        if (args.ResolveSymlinksThrough is { } ancestor)
        {
            _ = Relative(ancestor, true);
            if (!args.Path.StartsWith(ancestor + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw Invalid("Expected a rooted ancestor.");
        }
        var children = args.Subdirectories ?? Array.Empty<string>();
        if (Utf8.GetByteCount(Leaf(args.Path)) > 218 || children.Count > 16 ||
            children.Distinct(StringComparer.Ordinal).Count() != children.Count)
            throw Invalid("Invalid unique directory request.");
        foreach (var child in children) ValidateName(child);
        var owner = args.Path[..args.Path.LastIndexOf(Path.DirectorySeparatorChar)];
        await MakeDirectoriesAsync(method, owner, true, ct).ConfigureAwait(false);
        using var parent = Parent(args.Path);
        for (var i = 1; i <= 105; i++)
        {
            var candidate = i == 1 ? args.Path : args.Path + "-" +
                (i <= 100 ? i.ToString(CultureInfo.InvariantCulture) : Guid.NewGuid().ToString("D"));
            _ = Relative(candidate);
            await authorize(new(connection, method, [], [candidate]), ct).ConfigureAwait(false);
            foreach (var child in children)
            {
                var target = candidate + Path.DirectorySeparatorChar + child;
                _ = Relative(target);
                await authorize(new(connection, method, [], [target]), ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            CheckRoot();
            if (!TryMakeDirectory(parent, Leaf(candidate))) continue;
            using var selected = Open(parent, Leaf(candidate), PathOnly | Directory) ?? throw new IOException();
            var complete = true;
            foreach (var child in children)
            {
                ct.ThrowIfCancellationRequested();
                try { if (!TryMakeDirectory(selected, child)) complete = false; }
                catch (IOException) { complete = false; }
            }
            return JsonSerializer.SerializeToElement(new CodexAppServerFsCreateUniqueDirectoryResponse(candidate, complete),
                CodexAppServerJson.Default.CodexAppServerFsCreateUniqueDirectoryResponse);
        }
        throw new IOException("No free directory name.");
    }

    private async Task TreeAsync(string method, string path, string? destination, bool recursive, bool force,
        CancellationToken ct)
    {
        var plan = new List<Step>();
        var visited = new HashSet<(ulong, ulong)>();
        ulong total = 0;
        async Task Walk(string source, string? target, int depth)
        {
            ct.ThrowIfCancellationRequested();
            if (depth > 64 || plan.Count >= MaxEntries) throw Invalid("Tree exceeds operation limits.");
            var relative = Relative(source);
            if (target is not null) _ = Relative(target);
            await authorize(new(connection, method, target is null ? [] : [source], [target ?? source]), ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var found = Lookup(relative);
            if (found is null && depth == 0 && force) return;
            var entry = found ?? throw new FileNotFoundException();
            if (!visited.Add((entry.Mount, entry.Inode))) throw Invalid("Duplicate tree identity.");
            var prior = target is null ? null : Lookup(Relative(target));
            if (prior is { } old && (old.IsDirectory != entry.IsDirectory || old.Same(entry)))
                throw Invalid("Invalid copy destination.");
            var temporary = target is not null && !entry.IsDirectory
                ? await AuthorizeTemporaryAsync(method, target, ct).ConfigureAwait(false) : null;
            plan.Add(new(source, entry, target, prior, temporary));
            if (!entry.IsDirectory)
            {
                if (target is not null)
                {
                    if (entry.Size > MaxBytes - total) throw Invalid("Copy exceeds byte budget.");
                    total += entry.Size;
                }
                return;
            }
            if (!recursive)
            {
                if (target is not null) throw Invalid("Directory copy requires recursive mode.");
                return;
            }
            using var directory = Reopen(relative, entry);
            foreach (var name in Names(directory, MaxEntries - plan.Count, ct))
                await Walk(source + Path.DirectorySeparatorChar + name, target is null ? null : target + Path.DirectorySeparatorChar + name, depth + 1)
                    .ConfigureAwait(false);
        }

        await Walk(path, destination, 0).ConfigureAwait(false);
        if (destination is null) plan.Reverse();
        foreach (var step in plan)
        {
            ct.ThrowIfCancellationRequested();
            CheckRoot();
            var relative = Relative(step.Path);
            if (Lookup(relative) is not { } now || !now.Same(step.Entry)) throw new IOException("Source changed.");
            if (step.Destination is not { } target)
            {
                using var parent = Parent(step.Path);
                DeleteEntry(parent, Leaf(step.Path), step.Entry);
            }
            else if (step.Entry.IsDirectory)
            {
                RequireDestination(target, step.Prior);
                if (step.Prior is not null) continue;
                using var parent = Parent(target);
                if (!TryMakeDirectory(parent, Leaf(target))) throw new IOException("Directory already exists.");
            }
            else
            {
                using var input = Reopen(relative, step.Entry);
                var data = await ReadBytesAsync(input, step.Entry, ct).ConfigureAwait(false);
                await ReplaceAsync(target, step.Prior, data,
                    step.Temporary ?? throw new IOException("Missing staging grant."), ct).ConfigureAwait(false);
            }
        }
    }

    private void RequireDestination(string path, Metadata? expected)
    {
        var current = Lookup(Relative(path));
        if (expected is { } prior ? current is null || !prior.Same(current.Value) : current is not null)
            throw new IOException("Destination changed.");
    }

    private async Task<string> AuthorizeTemporaryAsync(string method, string path, CancellationToken ct)
    {
        var temp = ".codex-" + Guid.NewGuid().ToString("N");
        var staging = path[..(path.LastIndexOf(Path.DirectorySeparatorChar) + 1)] + temp;
        _ = Relative(staging);
        await authorize(new(connection, method, [], [staging]), ct).ConfigureAwait(false);
        return staging;
    }

    private async Task ReplaceAsync(string path, Metadata? prior, byte[] bytes, string staging, CancellationToken ct)
    {
        if (prior is { IsDirectory: true }) throw Invalid("Expected a file.");
        var temp = Leaf(staging);
        ct.ThrowIfCancellationRequested();
        CheckRoot();
        using var parent = Parent(path);
        using var file = Open(parent, temp, CreateExclusive) ?? throw new IOException();
        var moved = false;
        try
        {
            var identity = Inspect(file);
            await RandomAccess.WriteAsync(file, bytes, 0, ct).ConfigureAwait(false);
            RandomAccess.FlushToDisk(file);
            ct.ThrowIfCancellationRequested();
            CheckRoot();
            RequireDestination(staging, identity);
            RequireDestination(path, prior);
            if (OperatingSystem.IsWindows()) RenameWindows(file, parent, Leaf(path), prior is not null);
            else if (Rename(parent, temp, parent, Leaf(path), prior is null ? 1U : 0U) != 0)
                throw Error(Marshal.GetLastPInvokeError());
            moved = true;
        }
        finally
        {
            if (!moved && Lookup(Relative(staging)) is { } current && current.Same(Inspect(file)))
                DeleteEntry(parent, temp, current);
        }
    }
}
