using System.Runtime.InteropServices;

namespace tryAGI.Codex;

/// <summary>Explicit migration of a private Unix rollout to its sibling representation.
/// The host must hold exclusive authority over both names, the regular source file and
/// the stable directory tree for the entire operation, including subsequent append.
/// Use only owner-controlled stores without extended ACLs. Never pass an untrusted path.</summary>
public static partial class CodexRolloutMigration
{
    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int PublishLink(string staging, string destination);

    /// <summary>Publish a plain .jsonl from a .jsonl.zst or a compressed .jsonl.zst from
    /// a .jsonl. Validate the exact source SHA-256 and length under a host-supplied exclusive
    /// lease. The lease covers the plain path and its compressed sibling. Neither an existing
    /// destination nor the source is ever replaced. On uncertain completion inspect both
    /// representations before resuming, never automatically append or retire the source.</summary>
    public static async Task<CodexRolloutRepresentation> PublishSiblingAsync(
        this CodexRolloutZstandard codec, string sourcePath, long expectedSourceBytes, string expectedSourceSha256,
        long maximumOutputBytes, Func<string, CancellationToken, ValueTask<IAsyncDisposable>> acquireExclusive,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(acquireExclusive);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentNullException.ThrowIfNull(expectedSourceSha256);
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedSourceBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumOutputBytes, 1);
        if (OperatingSystem.IsWindows() || (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())) throw new PlatformNotSupportedException();
        if (expectedSourceSha256.Length != 64 || !expectedSourceSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Expected a SHA-256 digest.", nameof(expectedSourceSha256));
        if (!Path.IsPathFullyQualified(sourcePath) || Path.GetFullPath(sourcePath) != sourcePath)
            throw new ArgumentException("Expected an absolute normalized rollout path.", nameof(sourcePath));
        var encode = sourcePath.EndsWith(".jsonl", StringComparison.Ordinal);
        if (!encode && !sourcePath.EndsWith(".jsonl.zst", StringComparison.Ordinal))
            throw new ArgumentException("Unsupported rollout suffix.", nameof(sourcePath));
        var plain = encode ? sourcePath : sourcePath[..^4];
        var directory = Path.GetDirectoryName(plain) ?? throw new ArgumentException("Missing rollout directory.");
        var destination = encode ? plain + ".zst" : plain;
        cancellationToken.ThrowIfCancellationRequested();
        await using var lease = await acquireExclusive(plain, cancellationToken).ConfigureAwait(false)
            ?? throw new UnauthorizedAccessException("Exclusive rollout lease required.");
        cancellationToken.ThrowIfCancellationRequested();
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (CodexFileSystem.Canonical(sourcePath) != sourcePath ||
            (File.GetUnixFileMode(directory) & ~(owner | UnixFileMode.UserExecute)) != 0)
            throw new UnauthorizedAccessException("Expected a private stable rollout directory.");
        var file = new FileInfo(sourcePath);
        var mode = File.GetUnixFileMode(sourcePath);
        if ((mode & ~owner) != 0 || (mode & UnixFileMode.UserRead) == 0 ||
            (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new UnauthorizedAccessException("Expected an owner-only rollout.");
        if (file.Length != expectedSourceBytes) throw new InvalidDataException("Rollout source length changed.");
        var modified = file.LastWriteTimeUtc;
        var staging = Path.Combine(directory, ".rollout-stage-" + Guid.NewGuid().ToString("N"));
        await using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var created = false;
        try
        {
            CodexRolloutRepresentation identity;
            await using (var output = new FileStream(staging, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous, UnixCreateMode = owner
            }))
            {
                created = true;
                identity = encode
                    ? await codec.EncodeAsync(input, output, expectedSourceBytes, maximumOutputBytes, cancellationToken).ConfigureAwait(false)
                    : await codec.DecodeAsync(input, output, expectedSourceBytes, maximumOutputBytes, cancellationToken).ConfigureAwait(false);
                var digest = encode ? identity.LogicalSha256 : identity.EncodedSha256;
                var length = encode ? identity.LogicalBytes : identity.EncodedBytes;
                if (length != expectedSourceBytes || !string.Equals(expectedSourceSha256, digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Rollout source revision changed.");
                File.SetLastWriteTimeUtc(output.SafeFileHandle, modified);
                File.SetUnixFileMode(output.SafeFileHandle, mode);
                output.Flush(flushToDisk: true);
            }
            file.Refresh();
            if (file.Length != expectedSourceBytes || file.LastWriteTimeUtc != modified ||
                File.GetUnixFileMode(sourcePath) != mode || File.GetUnixFileMode(staging) != mode)
                throw new InvalidDataException("Rollout metadata changed.");
            cancellationToken.ThrowIfCancellationRequested();
            // A same-directory hard link has no overwrite or partial-copy fallback.
            if (PublishLink(staging, destination) != 0)
                throw new IOException($"Exclusive rollout publication failed (errno {Marshal.GetLastPInvokeError()}).");
            return identity;
        }
        finally
        {
            if (created) File.Delete(staging);
        }
    }
}
