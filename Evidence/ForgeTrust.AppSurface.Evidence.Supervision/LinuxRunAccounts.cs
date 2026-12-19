using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.ExceptionServices;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Closed account preparation failures, without names, NSS contents or utility output.</summary>
internal enum LinuxRunAccountFailure
{
    /// <summary>Generated command or parsed identity data was invalid.</summary>
    InvalidData,
    /// <summary>A name or numeric identity did not resolve consistently through libc NSS.</summary>
    IdentityMismatch,
    /// <summary>NSS failed or exceeded the fixed buffer/group bounds.</summary>
    NssFailed,
    /// <summary>The platform is not root Linux x64.</summary>
    UnsupportedPlatform,
    /// <summary>Creation or identity verification failed after an actual utility attempt.</summary>
    OperationFailed,
    /// <summary>Account cleanup could not establish joined operations and strict name absence.</summary>
    CleanupFailed,
}

/// <summary>Fixed account diagnostic; no supplied data or original exception is retained.</summary>
internal sealed class LinuxRunAccountException : Exception
{
    /// <summary>Creates a closed account failure.</summary>
    internal LinuxRunAccountException(LinuxRunAccountFailure failure, LinuxAccountFailure? firstFailure = null)
        : base("Protected run account preparation was rejected.")
    { Failure = failure; FirstFailure = firstFailure; }

    /// <summary>Gets the closed failure classification.</summary>
    internal LinuxRunAccountFailure Failure { get; }
    /// <summary>Gets detached first-fault data captured before rollback, never the original error or account owner.</summary>
    internal LinuxAccountFailure? FirstFailure { get; }
}

/// <summary>Negative account cancellation carrying closed data while preserving original caller-token semantics.</summary>
internal sealed class LinuxRunAccountCancelledException : OperationCanceledException
{
    /// <summary>Creates cancellation with the original token and no raw error or inner exception.</summary>
    internal LinuxRunAccountCancelledException(CancellationToken token, LinuxAccountFailure? firstFailure) : base(token)
    {
        FirstFailure = firstFailure;
    }

    /// <summary>Gets detached pre-rollback data; cancellation supplies no account ownership.</summary>
    internal LinuxAccountFailure? FirstFailure { get; }
}

/// <summary>Generated private account names; these are command data, never identity ownership or admission.</summary>
internal sealed class LinuxRunAccountNames
{
    private LinuxRunAccountNames(string suffix)
    {
        Worker = "evw" + suffix;
        Subject = "evs" + suffix;
        Results = "evr" + suffix;
    }

    /// <summary>Gets the worker user and private primary group name.</summary>
    internal string Worker { get; }
    /// <summary>Gets the subject user and private primary group name.</summary>
    internal string Subject { get; }
    /// <summary>Gets the results supplementary group name.</summary>
    internal string Results { get; }

    /// <summary>Derives three at-most-31-character names from the actual owner generation.</summary>
    /// <remarks>
    /// The 28 hexadecimal suffix characters preserve 112 bits and fit the Linux account name limit.
    /// The utility owner must first establish all three user/group names absent; a collision rejects,
    /// never adopts a previous identity. Generating a name does not create or reserve an OS account.
    /// </remarks>
    internal static LinuxRunAccountNames Create(Guid runId)
    {
        if (runId == Guid.Empty) throw Invalid();
        return new(runId.ToString("N", CultureInfo.InvariantCulture)[..28]);
    }

    /// <summary>Checks only the closed generated grammar, with no shell or option metacharacters.</summary>
    internal static bool IsGenerated(string? name) => name is { Length: 31 }
        && (name.StartsWith("evw", StringComparison.Ordinal) || name.StartsWith("evs", StringComparison.Ordinal)
            || name.StartsWith("evr", StringComparison.Ordinal))
        && name.AsSpan(3).IndexOfAnyExcept("0123456789abcdef") < 0;

    /// <summary>Creates a fixed grammar/data rejection without copying the rejected input.</summary>
    internal static LinuxRunAccountException Invalid() => new(LinuxRunAccountFailure.InvalidData);
}

/// <summary>Closed account utilities. The values never dispatch a process.</summary>
internal enum LinuxRunAccountOperation
{
    /// <summary>Create a worker or subject system user with its private group.</summary>
    CreateUser,
    /// <summary>Create the private results group.</summary>
    CreateResultsGroup,
    /// <summary>Delete a previously reserved user without deleting its home.</summary>
    DeleteUser,
    /// <summary>Delete a previously reserved group.</summary>
    DeleteGroup,
}

/// <summary>Immutable absolute utility and ArgumentList data, not a callable process or cleanup receipt.</summary>
internal sealed class LinuxRunAccountCommand
{
    private LinuxRunAccountCommand(LinuxRunAccountOperation operation, string executable, ImmutableArray<string> arguments)
    {
        Operation = operation;
        Executable = executable;
        Arguments = arguments;
    }

    /// <summary>Gets the closed operation; it selects no arbitrary executable or shell.</summary>
    internal LinuxRunAccountOperation Operation { get; }

    /// <summary>Gets one of the four fixed /usr/sbin executable paths.</summary>
    internal string Executable { get; }
    /// <summary>Gets arguments supplied individually, never through a shell.</summary>
    internal ImmutableArray<string> Arguments { get; }
    /// <summary>Gets the complete explicit utility environment; inherited variables must be cleared.</summary>
    internal static ImmutableArray<string> Environment { get; } =
        ["PATH=/usr/sbin:/usr/bin:/sbin:/bin", "HOME=/nonexistent", "LANG=C.UTF-8"];

    /// <summary>Creates only the existing system/no-login/no-home account policy.</summary>
    /// <remarks>
    /// No numeric UID/GID or supplementary membership can be selected. Fixture numeric identities are
    /// not production reservations: both forward and reverse NSS name checks remain required.
    /// Utilities, account-db custody and owned exit must be authenticated by the live executor.
    /// </remarks>
    internal static LinuxRunAccountCommand Create(LinuxRunAccountOperation operation, string name)
    {
        if (!LinuxRunAccountNames.IsGenerated(name)) throw LinuxRunAccountNames.Invalid();
        var user = name.StartsWith("evw", StringComparison.Ordinal) || name.StartsWith("evs", StringComparison.Ordinal);
        return operation switch
        {
            LinuxRunAccountOperation.CreateUser when user => new(operation, "/usr/sbin/useradd",
                ["--system", "--user-group", "--no-create-home", "--shell", "/usr/sbin/nologin", name]),
            LinuxRunAccountOperation.CreateResultsGroup when !user => new(operation, "/usr/sbin/groupadd", ["--system", name]),
            LinuxRunAccountOperation.DeleteUser when user => new(operation, "/usr/sbin/userdel", [name]),
            LinuxRunAccountOperation.DeleteGroup => new(operation, "/usr/sbin/groupdel", [name]),
            _ => throw LinuxRunAccountNames.Invalid(),
        };
    }
}

/// <summary>Bounded pending-name ledger data, including potentially accepted failed launches.</summary>
/// <remarks>
/// Record immediately before dispatch, after an actual all-names-absent check. There is deliberately no
/// acknowledge/success shortcut that drops reservations. Reverse cleanup remains an OS operation followed
/// by live NSS absence checks. This class cannot authorize deletion of an account and is not thread safe;
/// the account owner must serialize create/close before dispatch under its existing work ledger.
/// </remarks>
internal sealed class LinuxRunAccountReservations
{
    private readonly LinuxRunAccountNames _names;
    private readonly List<LinuxRunAccountCommand> _cleanup = [];
    private int _next;
    private bool _failed;

    /// <summary>Creates an empty data ledger for one generated name set.</summary>
    internal LinuxRunAccountReservations(LinuxRunAccountNames names)
    {
        _names = names ?? throw new ArgumentNullException(nameof(names));
    }

    /// <summary>Gets the sticky failure state; successful later data operations cannot clear it.</summary>
    internal bool Failed => _failed;

    /// <summary>Whether rollback owes a cleanup attempt, including a partially reserved account.</summary>
    internal bool HasReservations => _cleanup.Count != 0;

    /// <summary>Requires live copied identities while the owner still holds the account lock.</summary>
    /// <remarks>The first close attempt permanently prevents use, even after successful cleanup.
    /// This check cannot replace native owner authentication before or after access.</remarks>
    internal LinuxRunAccountSnapshot RequireAvailable(LinuxRunAccountSnapshot? identities, Task? close, bool quarantined)
    {
        if (identities is null || close is not null || quarantined || Failed)
            throw new LinuxRunAccountException(LinuxRunAccountFailure.OperationFailed);
        return identities;
    }

    /// <summary>Reserves user and implicit private group before either useradd can run, then results group.</summary>
    /// <returns>The next fixed create command; reservations are retained even if dispatch fails.</returns>
    internal LinuxRunAccountCommand ReserveNext()
    {
        if (_failed || _next >= 3) throw LinuxRunAccountNames.Invalid();
        var name = _next switch { 0 => _names.Worker, 1 => _names.Subject, _ => _names.Results };
        var operation = _next < 2 ? LinuxRunAccountOperation.CreateUser : LinuxRunAccountOperation.CreateResultsGroup;
        // Register implicit group first so reverse cleanup deletes its user before the group.
        _cleanup.Add(LinuxRunAccountCommand.Create(LinuxRunAccountOperation.DeleteGroup, name));
        if (_next < 2) _cleanup.Add(LinuxRunAccountCommand.Create(LinuxRunAccountOperation.DeleteUser, name));
        _next++;
        return LinuxRunAccountCommand.Create(operation, name);
    }

    /// <summary>Latches any launch, identity, deadline or cleanup failure.</summary>
    internal void MarkFailed() => _failed = true;

    /// <summary>Returns a copied strict reverse obligation list, without claiming deletion or absence.</summary>
    internal ImmutableArray<LinuxRunAccountCommand> ReverseCleanup() => _cleanup.AsEnumerable().Reverse().ToImmutableArray();
}

/// <summary>Copied passwd identity fields only; password/GECOS values are never retained.</summary>
internal sealed record LinuxRunAccountUser(string Name, uint Uid, uint Gid, string Home, string Shell)
{
    /// <summary>Validates native or portable data without creating an owned account.</summary>
    internal static LinuxRunAccountUser Parse(string name, uint uid, uint gid, string home, string shell)
    {
        if (!LinuxRunAccountNames.IsGenerated(name) || uid is 0 or uint.MaxValue || gid is 0 or uint.MaxValue
            || home.Length is 0 or > 4096 || !home.StartsWith('/') || home.Any(char.IsControl)
            || shell != "/usr/sbin/nologin") throw LinuxRunAccountNames.Invalid();
        return new(name, uid, gid, home, shell);
    }
}

/// <summary>Copied group identity fields, never a grant or a proof of supplementary process credentials.</summary>
internal sealed record LinuxRunAccountGroup(string Name, uint Gid, ImmutableArray<string> Members)
{
    /// <summary>Requires the private groups to have no registered supplementary members.</summary>
    internal static LinuxRunAccountGroup Parse(string name, uint gid, ImmutableArray<string> members)
    {
        if (!LinuxRunAccountNames.IsGenerated(name) || gid is 0 or uint.MaxValue
            || members.IsDefault || !members.IsEmpty) throw LinuxRunAccountNames.Invalid();
        return new(name, gid, members);
    }
}

/// <summary>Consistent name/number identity data; constructing it is never worker admission or account ownership.</summary>
internal sealed record LinuxRunAccountSnapshot(uint WorkerUid, uint WorkerGid, uint SubjectUid,
    uint SubjectGid, uint ResultsGid)
{
    /// <summary>Checks the numeric identities for workspace setup and custody without establishing account ownership.</summary>
    /// <remarks>UIDs must be distinct from each other, as must GIDs. A UID may equal a GID.</remarks>
    internal bool HasDistinctNonRootIdentities() =>
        WorkerUid is not (0 or uint.MaxValue) && SubjectUid is not (0 or uint.MaxValue) && WorkerUid != SubjectUid
        && WorkerGid is not (0 or uint.MaxValue) && SubjectGid is not (0 or uint.MaxValue) && ResultsGid is not (0 or uint.MaxValue)
        && WorkerGid != SubjectGid && WorkerGid != ResultsGid && SubjectGid != ResultsGid;

    /// <summary>Checks the complete five-record private identity map and distinct UID/GID namespaces.</summary>
    internal static LinuxRunAccountSnapshot Parse(LinuxRunAccountNames names, LinuxRunAccountUser worker,
        LinuxRunAccountUser subject, LinuxRunAccountGroup workerGroup, LinuxRunAccountGroup subjectGroup,
        LinuxRunAccountGroup resultsGroup)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(workerGroup);
        ArgumentNullException.ThrowIfNull(subjectGroup);
        ArgumentNullException.ThrowIfNull(resultsGroup);
        _ = LinuxRunAccountUser.Parse(worker.Name, worker.Uid, worker.Gid, worker.Home, worker.Shell);
        _ = LinuxRunAccountUser.Parse(subject.Name, subject.Uid, subject.Gid, subject.Home, subject.Shell);
        _ = LinuxRunAccountGroup.Parse(workerGroup.Name, workerGroup.Gid, workerGroup.Members);
        _ = LinuxRunAccountGroup.Parse(subjectGroup.Name, subjectGroup.Gid, subjectGroup.Members);
        _ = LinuxRunAccountGroup.Parse(resultsGroup.Name, resultsGroup.Gid, resultsGroup.Members);
        var snapshot = new LinuxRunAccountSnapshot(worker.Uid, worker.Gid, subject.Uid, subject.Gid, resultsGroup.Gid);
        if (worker.Name != names.Worker || subject.Name != names.Subject || workerGroup.Name != names.Worker
            || subjectGroup.Name != names.Subject || resultsGroup.Name != names.Results
            || worker.Gid != workerGroup.Gid || subject.Gid != subjectGroup.Gid || !snapshot.HasDistinctNonRootIdentities())
            throw new LinuxRunAccountException(LinuxRunAccountFailure.IdentityMismatch);
        return snapshot;
    }
}

/// <summary>Private owner of actual generated accounts and every creation/deletion utility attempt.</summary>
/// <remarks>
/// The private factory first observes all names absent, retains reverse obligations before dispatch,
/// joins the fixed systemd utilities, and verifies actual forward/reverse NSS mappings. Metadata cannot
/// construct this object. Failed creation rolls back only after all accepted/ambiguous utilities physically
/// settle; uncertain exit quarantines identities. Closing is one shared irreversible operation, with no
/// retry, and requires all consumer identities/pending starts to have already joined in the run owner.
/// Every deletion joins its unit/pumps; final live NSS absence is mandatory. Original failure never becomes
/// successful admission. Workspace/artifact custody must be secured before deleting IDs and permitting reuse.
/// </remarks>
internal sealed class LinuxRunAccounts
{
    private readonly object _gate = new();
    private readonly LinuxOwnerActivation _owner;
    private readonly LinuxRunAccountNames _names;
    private readonly LinuxRunAccountReservations _reservations;
    private readonly List<LinuxAccountUtility> _utilities = [];
    private readonly LinuxAccountFailureLatch _failures = new();
    private LinuxWorkerProcess? _workerCustodyPending;
    private LinuxRunWorkspace? _workspaceCustodyPending;
    private LinuxRunAccountSnapshot? _identities;
    private Task? _closeTask;
    private bool _quarantined;

    private LinuxRunAccounts(LinuxOwnerActivation owner)
    {
        _owner = owner;
        _names = LinuxRunAccountNames.Create(owner.RunId);
        _reservations = new(_names);
    }

    private LinuxRunAccountSnapshot Identities
    {
        get { RequireOwnedBy(_owner, default); return _identities!; }
    }

    /// <summary>Gets the actual created worker UID while account ownership remains active.</summary>
    internal uint WorkerUid => Identities.WorkerUid;
    /// <summary>Gets the actual created worker private GID.</summary>
    internal uint WorkerGid => Identities.WorkerGid;
    /// <summary>Gets the actual created subject UID.</summary>
    internal uint SubjectUid => Identities.SubjectUid;
    /// <summary>Gets the actual created subject private GID.</summary>
    internal uint SubjectGid => Identities.SubjectGid;
    /// <summary>Gets the actual created results GID; this adds no membership or writable paths.</summary>
    internal uint ResultsGid => Identities.ResultsGid;

    /// <summary>Requires reference-equal actual owner and successful live-created, not closed account ownership.</summary>
    internal void RequireOwnedBy(LinuxOwnerActivation owner, CancellationToken token)
    {
        if (!ReferenceEquals(_owner, owner)) throw Failed();
        lock (_gate) _reservations.RequireAvailable(_identities, _closeTask, _quarantined);
        owner.RequireActive(token);
        lock (_gate)
            if (_closeTask is not null || _quarantined) throw Failed();
    }

    /// <summary>Checks the same live account holder for control cleanup without reopening work admission.</summary>
    /// <remarks>Returns copied identity data only; worker custody remains retained and no account may be deleted.</remarks>
    internal LinuxRunAccountSnapshot RequireControlOwnedBy(LinuxOwnerActivation owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_owner, owner)) throw Failed();
        lock (_gate) _reservations.RequireAvailable(_identities, _closeTask, _quarantined);
        owner.RequireControlIdentity(token);
        lock (_gate)
        {
            var identities = _reservations.RequireAvailable(_identities, _closeTask, _quarantined);
            token.ThrowIfCancellationRequested();
            return identities;
        }
    }

    /// <summary>Retains the actual root-created workspace before its first account assignment.</summary>
    /// <remarks>
    /// Failed or partial assignment preserves this reservation even before worker construction.
    /// Closing descriptors, cancellation or lack of a worker cannot permit reusable UID/GID deletion.
    /// Without a worker, the close task must recover the pinned setup tree. Once a worker has been
    /// reserved, only complete native root custody can subsequently release the accounts.
    /// </remarks>
    internal void RetainWorkspaceForCustody(LinuxRunWorkspace workspace, LinuxOwnerActivation owner)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        workspace.RequireAccountOwner(this, owner);
        lock (_gate)
        {
            if (!ReferenceEquals(owner, _owner) || _workspaceCustodyPending is not null) throw Failed();
            _reservations.RequireAvailable(_identities, _closeTask, _quarantined);
            _workspaceCustodyPending = workspace;
        }
    }

    /// <summary>Requires the original private workspace reservation, without granting account release.</summary>
    internal void RequireWorkspaceCustody(LinuxRunWorkspace workspace)
    {
        lock (_gate)
            if (!ReferenceEquals(workspace, _workspaceCustodyPending)) throw Failed();
    }

    /// <summary>Retains the actual worker holder before its startup can dispatch or accounts can close.</summary>
    /// <remarks>
    /// This reservation is not released by process exit or worker disposal. Root filesystem custody must
    /// first remove reusable account ownership from retained paths. Only the private native root holder
    /// can then own strict account closure; a caller Boolean or completion-data receipt never releases
    /// this reservation. The closed supervisor entry remains unavailable during this checkpoint.
    /// </remarks>
    internal void RetainWorkerForCustody(LinuxWorkerProcess worker, LinuxOwnerActivation owner)
    {
        ArgumentNullException.ThrowIfNull(worker);
        worker.RequireAccountOwner(this, owner);
        lock (_gate)
        {
            if (!ReferenceEquals(owner, _owner) || _workerCustodyPending is not null) throw Failed();
            _reservations.RequireAvailable(_identities, _closeTask, _quarantined);
            _workerCustodyPending = worker;
        }
    }

    /// <summary>Authenticates the actual owner before constructing a private pending account owner.</summary>
    internal static Task<LinuxRunAccounts> CreateAsync(LinuxOwnerActivation owner, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(owner);
        owner.ClaimAccountCreation(token);
        return new LinuxRunAccounts(owner).CreateCoreAsync(token);
    }

    private async Task<LinuxRunAccounts> CreateCoreAsync(CancellationToken token)
    {
        var stage = LinuxAccountPreparationStage.NamesAbsent;
        try
        {
            await LinuxRunAccountNss.RequireNamesAbsentAsync(_owner, token).ConfigureAwait(false);
            for (var i = 0; i < 3; i++)
            {
                stage = LinuxAccountPreparationStage.ReserveUtility;
                _owner.RequireActive(token);
                var command = _reservations.ReserveNext(); // Including implicit group, before any start I/O.
                stage = LinuxAccountPreparationStage.UtilityExecute;
                await RunUtilityAsync(command, cleanup: false, token).ConfigureAwait(false);
            }
            stage = LinuxAccountPreparationStage.IdentityRead;
            _identities = await LinuxRunAccountNss.ReadAsync(_owner, token).ConfigureAwait(false);
            stage = LinuxAccountPreparationStage.OwnershipVerify;
            RequireOwnedBy(_owner, token);
            return this;
        }
        catch (Exception error)
        {
            throw await RollBackFailedPreparationAsync(_reservations, _failures, stage, error,
                CloseAsync, Quarantine, token).ConfigureAwait(false);
        }
    }

    private void Quarantine() { lock (_gate) _quarantined = true; }

    /// <summary>Latches the preparation failure, joins the original rollback and selects the terminal error.</summary>
    /// <param name="reservations">The preparation ledger retaining every previously reserved account.</param>
    /// <param name="failures">The account owner's first-failure latch.</param>
    /// <param name="stage">The preparation stage where the original failure occurred.</param>
    /// <param name="error">The original failure. Only recoverable errors are reduced to fixed diagnostic data.</param>
    /// <param name="close">The original retained close, independent of caller cancellation.</param>
    /// <param name="quarantine">Permanently blocks reuse if cleanup cannot be confirmed.</param>
    /// <param name="token">The original caller token, sampled after cleanup to preserve terminal precedence.</param>
    /// <returns>The fixed cleanup failure, caller cancellation or preparation failure.</returns>
    /// <remarks>The production caller supplies the original close operation and its independent cleanup allowance.
    /// If no generated name was reserved, there is no run-owned account to reconcile and that close is skipped.
    /// The first process-level fault is rethrown after any rollback, even if the caller cancelled.</remarks>
    internal static async Task<Exception> RollBackFailedPreparationAsync(LinuxRunAccountReservations reservations,
        LinuxAccountFailureLatch failures, LinuxAccountPreparationStage stage, Exception error,
        Func<CancellationToken, Task> close, Action quarantine, CancellationToken token)
    {
        var fatal = SupervisionCleanup.Recoverable(error) ? null : error;
        if (fatal is null) failures.Capture(stage, LinuxAccountUtilityStage.Unknown, null, error);
        reservations.MarkFailed();
        var cleanupFailed = false;
        if (reservations.HasReservations)
        {
            try { await close(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception closeError)
            {
                quarantine();
                cleanupFailed = true;
                if (!SupervisionCleanup.Recoverable(closeError)) fatal ??= closeError;
            }
        }
        if (fatal is not null) ExceptionDispatchInfo.Throw(fatal);
        if (cleanupFailed) return new LinuxRunAccountException(LinuxRunAccountFailure.CleanupFailed, failures.First);
        if (token.IsCancellationRequested) return new LinuxRunAccountCancelledException(token, failures.First);
        return new LinuxRunAccountException(LinuxRunAccountFailure.OperationFailed, failures.First);
    }

    /// <summary>Closes identity admission before one strict reverse cleanup on the original cleanup allowance.</summary>
    /// <remarks>
    /// Run callers must first close consumer admission, join every pending unit and consumer, and secure
    /// retained output custody. All callers receive the same actual task, including failure. Cancellation
    /// cannot detach a utility or renew the job; uncertain physical exit prevents deletion and reuse.
    /// </remarks>
    internal Task CloseAsync(CancellationToken token) => StartClose(token, custody: null);

    /// <summary>Starts strict account closure only under the exact privately issued root filesystem holder.</summary>
    /// <remarks>
    /// The holder retains its original task and descriptors through every deletion and final NSS check.
    /// No native callback runs under the account bookkeeping lock. This method cannot clear worker
    /// retention or adopt a different holder; callers must use that holder's shared CloseAccountsAsync.
    /// </remarks>
    internal Task CloseUnderCustodyAsync(LinuxRunWorkspace.RootCustody custody, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(custody);
        custody.RequireAccountCleanupDispatch(this, token);
        LinuxWorkerProcess worker;
        lock (_gate) worker = _workerCustodyPending ?? throw Failed();
        custody.RequireAccountRelease(this, _owner, worker, token);
        return StartClose(token, custody);
    }

    private Task StartClose(CancellationToken token, LinuxRunWorkspace.RootCustody? custody) =>
        SupervisionCleanup.StartCloseOnce(_gate, ref _closeTask, dispatch => CloseCoreAsync(dispatch, token, custody));

    private async Task CloseCoreAsync(Task dispatch, CancellationToken token, LinuxRunWorkspace.RootCustody? custody)
    {
        await dispatch.ConfigureAwait(false);
        var stage = LinuxAccountPreparationStage.CleanupCheck;
        // The close task is already reserved. Neither a new workspace nor a worker can register now.
        LinuxRunWorkspace? setup;
        lock (_gate) setup = _workerCustodyPending is null ? _workspaceCustodyPending : null;
        await CompleteCleanupAsync(CleanupAsync, () => stage, _failures, Quarantine, setup).ConfigureAwait(false);

        async Task<bool> CleanupAsync()
        {
            _owner.BeginRootTeardown();
            _owner.RequireCleanup(token);
            setup?.RecoverBeforeWorker(this, _owner, token);
            RequireCustody(custody, token);
            RequireUtilitiesSettled();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _owner.RootTeardownToken);
            var succeeded = await CloseReservedAccountsAsync(_reservations.ReverseCleanup(), command =>
            {
                stage = LinuxAccountPreparationStage.CleanupNameCheck;
                _owner.RequireCleanup(deadline.Token);
                RequireCustody(custody, deadline.Token);
                // userdel may already remove its private group. Only actual absence allows skipping,
                // and an existing known identity must still match its created forward/reverse mapping.
                return LinuxRunAccountNss.IsCleanupNameAbsentAsync(_owner, command, _identities, deadline.Token);
            }, command => RunUtilityAsync(command, cleanup: true, deadline.Token),
                () => RequireCustody(custody, deadline.Token), RequireUtilitiesSettled, _failures).ConfigureAwait(false);
            stage = LinuxAccountPreparationStage.FinalNamesAbsent;
            await LinuxRunAccountNss.RequireNamesAbsentAfterCleanupAsync(_owner, deadline.Token).ConfigureAwait(false);
            stage = LinuxAccountPreparationStage.FinalOwnershipCheck;
            RequireCustody(custody, deadline.Token);
            _owner.RequireCleanup(deadline.Token);
            return succeeded;
        }
    }

    /// <summary>Joins account cleanup and releases any pre-worker workspace before reporting the outcome.</summary>
    /// <param name="cleanup">The original reverse cleanup and final owner and NSS checks.</param>
    /// <param name="stage">The active cleanup stage if those checks throw.</param>
    /// <param name="failures">First account fault retained across cleanup and workspace release.</param>
    /// <param name="quarantine">Blocks reuse before a failed close is published.</param>
    /// <param name="setup">The retained setup workspace, or null when none exists or worker custody owns it.</param>
    /// <remarks>Rethrows the first process-level fault after workspace release and quarantine.
    /// Only recoverable faults contribute account diagnostics.</remarks>
    internal static async Task CompleteCleanupAsync(Func<Task<bool>> cleanup, Func<LinuxAccountPreparationStage> stage,
        LinuxAccountFailureLatch failures, Action quarantine, IDisposable? setup)
    {
        var succeeded = false;
        Exception? fatal = null;
        try
        {
            succeeded = await cleanup().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            RecordFailure(error, stage());
        }
        try
        {
            setup?.Dispose();
        }
        catch (Exception error)
        {
            RecordFailure(error, LinuxAccountPreparationStage.CleanupCheck);
        }
        if (succeeded) return;
        quarantine();
        if (fatal is not null) ExceptionDispatchInfo.Throw(fatal);
        throw new LinuxRunAccountException(LinuxRunAccountFailure.CleanupFailed, failures.First);

        void RecordFailure(Exception error, LinuxAccountPreparationStage location)
        {
            succeeded = false;
            if (fatal is not null) return;
            if (SupervisionCleanup.Recoverable(error))
                failures.Capture(location, LinuxAccountUtilityStage.Unknown, null, error);
            else
                fatal = error;
        }
    }

    /// <summary>Joins each owned deletion in reverse reservation order before advancing to the next name.</summary>
    /// <param name="commands">The original account owner's reverse cleanup obligations.</param>
    /// <param name="checkAbsent">Checks the original owner and custody, then observes the reserved name in NSS.</param>
    /// <param name="delete">Runs and joins the original selected utility when the name is present.</param>
    /// <param name="recheckCustody">Checks the original holder again after a successful name step.</param>
    /// <param name="requireUtilitiesSettled">Rejects further deletion when any original utility did not settle.</param>
    /// <param name="failures">The original sticky account diagnostic latch.</param>
    /// <returns>Whether all retained obligations were checked or deleted successfully.</returns>
    /// <remarks>The caller retains the initial and final owner, custody, and NSS checks. An unsettled utility stops
    /// the sequence even when its name step already reported failure.</remarks>
    internal static async Task<bool> CloseReservedAccountsAsync(ImmutableArray<LinuxRunAccountCommand> commands,
        Func<LinuxRunAccountCommand, Task<bool>> checkAbsent, Func<LinuxRunAccountCommand, Task> delete,
        Action recheckCustody, Action requireUtilitiesSettled, LinuxAccountFailureLatch failures)
    {
        var succeeded = true;
        foreach (var command in commands)
        {
            try
            {
                if (!await checkAbsent(command).ConfigureAwait(false))
                    await delete(command).ConfigureAwait(false);
                recheckCustody();
            }
            catch (Exception error) when (SupervisionCleanup.Recoverable(error))
            {
                failures.Capture(LinuxAccountPreparationStage.CleanupNameCheck, LinuxAccountUtilityStage.Unknown,
                    command.Operation, error);
                succeeded = false;
            }
            requireUtilitiesSettled();
        }
        return succeeded;
    }

    private void RequireUtilitiesSettled()
    {
        if (_utilities.Any(static utility => !utility.PhysicallySettled)) throw Failed();
    }

    private void RequireCustody(LinuxRunWorkspace.RootCustody? custody, CancellationToken token)
    {
        LinuxWorkerProcess? worker;
        LinuxRunWorkspace? workspace;
        lock (_gate) { worker = _workerCustodyPending; workspace = _workspaceCustodyPending; }
        if (worker is null)
        {
            if (custody is not null) throw Failed();
            workspace?.RequireRecoveredSetup(this, _owner, token);
            return;
        }
        if (custody is null) throw Failed();
        custody.RequireAccountRelease(this, _owner, worker, token);
    }

    /// <summary>Requires the reserved direct close of this exact setup, before any worker was retained.</summary>
    /// <remarks>The check grants no deletion authority. Every release also requires live root ownership.</remarks>
    internal void RequireUnstartedClose(LinuxRunWorkspace workspace)
    {
        lock (_gate)
            if (!ReferenceEquals(workspace, _workspaceCustodyPending) || _workerCustodyPending is not null
                || _closeTask is not { IsCompleted: false } || _quarantined) throw Failed();
    }

    private async Task RunUtilityAsync(LinuxRunAccountCommand command, bool cleanup, CancellationToken token)
    {
        LinuxAccountUtility? utility = null;
        try
        {
            utility = LinuxAccountUtility.Create(_owner, command, cleanup);
            _utilities.Add(utility); // Retain before the execution attempt can dispatch or be accepted.
            await utility.ExecuteAsync(token).ConfigureAwait(false);
        }
        catch (Exception error) when (SupervisionCleanup.Recoverable(error))
        {
            _failures.Capture(utility is null ? LinuxAccountPreparationStage.UtilityCreate
                : cleanup ? LinuxAccountPreparationStage.CleanupUtility : LinuxAccountPreparationStage.UtilityExecute,
                LinuxAccountUtilityStage.Unknown, command.Operation, error, first: utility?.FirstFailure);
            throw;
        }
    }

    private static LinuxRunAccountException Failed() => new(LinuxRunAccountFailure.OperationFailed);
}
