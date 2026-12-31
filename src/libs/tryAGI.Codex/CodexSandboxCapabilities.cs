namespace tryAGI.Codex;

/// <summary>Local discovery only. No state represents an authorized or verified execution.</summary>
public enum CodexSandboxAvailability
{
    /// <summary>The host chooses containment dynamically or the adapter has no descriptor.</summary>
    Unknown,
    /// <summary>No launch policy was bound for this operation.</summary>
    Disabled,
    /// <summary>The local platform lacks a known prerequisite.</summary>
    Unsupported,
    /// <summary>Static prerequisites exist. Every launch still requires live host admission and enforcement.</summary>
    RequiresAdmission,
}

/// <summary>Constraints of a configured native execution route. Null flags mean unknown.
/// Profiles refer to explicit command/exec names. Process policy is always host-owned.</summary>
public sealed record CodexSandboxCapabilities(
    string Method, string Adapter, CodexSandboxAvailability Availability,
    IReadOnlyList<string> Profiles, bool? Terminal, bool? Descendants,
    bool? OfflineOnly, bool? TerminalHalfClose)
{
    internal static CodexSandboxCapabilities Describe(object adapter, bool command)
    {
        var method = command ? "command/exec" : "process/spawn";
        CodexSandboxCapabilities Known(string name, bool available, bool terminal, bool descendants,
            bool? halfClose, params string[] profiles) =>
            new(method, name, available ? CodexSandboxAvailability.RequiresAdmission :
                CodexSandboxAvailability.Unsupported,
                Array.AsReadOnly(command ? profiles : Array.Empty<string>()), terminal, descendants, true, halfClose);

        if (adapter is CodexLinuxSandboxAdapter linux)
        {
            var info = Known("linux-bwrap-cgroup-v2", CodexLinuxSandboxAdapter.HasPrerequisites(),
                true, true, false, CodexLinuxSandboxAdapter.ReadOnlyProfile, CodexLinuxSandboxAdapter.WorkspaceProfile);
            return linux.IsBound(command) ? info : info with { Availability = CodexSandboxAvailability.Disabled };
        }
        if (adapter is CodexWindowsCommandAdapter or CodexWindowsTerminalAdapter)
            return Known("windows-appcontainer-job", OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) &&
                Environment.Is64BitProcess, true, true, null, CodexWindowsCommandAdapter.Profile);
        if (adapter is CodexMacOsLeafCommandAdapter or CodexMacOsLeafProcessAdapter)
            return Known("macos-seatbelt-leaf", OperatingSystem.IsMacOS() && File.Exists("/usr/bin/sandbox-exec"),
                OperatingSystem.IsMacOSVersionAtLeast(10, 15), false, false, CodexMacOsLeafCommandAdapter.ReadOnlyProfile, CodexMacOsLeafCommandAdapter.WorkspaceProfile);
        return new(method, "host", CodexSandboxAvailability.Unknown, Array.Empty<string>(), null, null, null, null);
    }
}
