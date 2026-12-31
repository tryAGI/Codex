namespace tryAGI.Codex;

public sealed partial class CodexEncryptedAccountSessionDirectory
{
    /// <summary>Opaque capture of one interrupted refresh for the selected workspace.
    /// A capture grants no authority to initiate login or change the selection.</summary>
    public sealed class SelectedRotation
    {
        internal SelectedRotation(CodexEncryptedAccountSessionDirectory owner, string revision, string epoch,
            string session, string user, string account, CodexPendingRotation pending)
        {
            Owner = owner;
            Revision = revision;
            Epoch = epoch;
            Session = session;
            User = user;
            Account = account;
            Pending = pending;
        }

        internal CodexEncryptedAccountSessionDirectory Owner { get; }
        internal string Revision { get; }
        internal string Epoch { get; }
        internal string Session { get; }
        internal string User { get; }
        internal string Account { get; }
        internal CodexPendingRotation Pending { get; }
        /// <inheritdoc/>
        public override string ToString() => "Selected OAuth recovery [redacted]";
    }

    /// <summary>Observe the pending refresh of the selected account without contacting
    /// the provider. No leases are held while awaiting an explicit fresh login.</summary>
    public async Task<SelectedRotation?> CaptureSelectedRotationAsync(CancellationToken cancellationToken = default)
    {
        await using var directory = await AcquireDirectoryAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await ReadDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        var entry = snapshot.Sessions.SingleOrDefault(s => s.SessionId == snapshot.ActiveSessionId);
        if (entry?.UserId is not { } user || entry.SelectedWorkspaceAccountId is not { } account) return null;
        _ = ReachableCredentialIds(snapshot);
        var id = ResolveCredentialId(entry.SessionId, account);
        await using var credential = await RequireLifecycleStore().AcquireCoreAsync(id, cancellationToken).ConfigureAwait(false);
        var (record, state) = await credential.ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
        ValidateCredentialOwner(entry, account, state);
        if (record is null || state?.RefreshAttemptId is not { } attempt) return null;
        return new(this, snapshot.Revision, snapshot.SelectionEpoch, entry.SessionId, user, account,
            new(id, state.Revision, attempt, record.Version));
    }

    /// <summary>Install a fresh, explicitly authorized sign-in for the exact captured
    /// session. Returns the new selection epoch on success, null for stale ownership
    /// or denied admission. Recreate credential providers after a successful recovery.
    /// On interrupted publication reread selection and pending state before proceeding.
    /// Never retry the remote refresh.</summary>
    public async Task<string?> RecoverSelectedRotationAsync(SelectedRotation captured, CodexOAuthTokens freshLogin,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(captured);
        ArgumentNullException.ThrowIfNull(freshLogin);
        if (!ReferenceEquals(this, captured.Owner) || freshLogin.ChatGptUserId != captured.User ||
            freshLogin.AccountId != captured.Account || freshLogin.IsFedRampAccount)
            throw new UnauthorizedAccessException("Recovery owner mismatch.");
        await using var directory = await AcquireDirectoryAsync(cancellationToken).ConfigureAwait(false);
        var current = await ReadDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        if (current.Revision != captured.Revision || current.SelectionEpoch != captured.Epoch ||
            current.ActiveSessionId != captured.Session) return null;
        var entry = current.Sessions.Single(s => s.SessionId == captured.Session);
        if (entry.UserId != captured.User || entry.SelectedWorkspaceAccountId != captured.Account ||
            ResolveCredentialId(captured.Session, captured.Account) != captured.Pending.SessionId) return null;
        _ = ReachableCredentialIds(current);
        await using var credential = await RequireLifecycleStore().AcquireCoreAsync(captured.Pending.SessionId,
            cancellationToken).ConfigureAwait(false);
        var revision = NewRevision();
        var next = current with { Revision = NewRevision(), SelectionEpoch = NewRevision() };
        var fence = new CodexAccountSessionCredentialFence(revision + ":ready", captured.Session,
            captured.Account, captured.User, freshLogin.ExpiresAt, false, freshLogin.IsFedRampAccount);
        if (!Usable(fence)) return null;
        await using var grant = await acquirePolicy(fence, cancellationToken).ConfigureAwait(false);
        if (grant is null || !Usable(fence)) return null;
        // Invalidate every previous provider before publishing new credentials.
        // A crash between writes leaves the original pending marker intact.
        async Task<bool> FenceAsync(CancellationToken ct) =>
            await PersistAsync(directory, current, next, ct).ConfigureAwait(false) && Usable(fence);
        var installed = await credential.RecoverAsync(captured.Pending, freshLogin, revision,
            clock.GetUtcNow(), FenceAsync, cancellationToken).ConfigureAwait(false);
        return installed ? next.SelectionEpoch : null;
    }
}
