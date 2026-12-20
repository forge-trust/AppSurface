using System.Runtime.InteropServices;
using System.Text;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Actual Linux x64 libc NSS inspection, bounded in copied bytes and group count.</summary>
/// <remarks>
/// This reader authenticates no lease and performs no account mutation. Calls require an actual creation
/// or retained cleanup owner; before/after checks consume its original remainder. NSS is synchronous and may use configured
/// providers: cancellation joins the actual call instead of detaching it. An independently terminating root
/// owner must contain a stalled NSS provider. There is no per-call fresh job allowance or fake cancellation.
/// Protected pre-CLR NSS configuration and trusted provider/library selection remain bootstrap prerequisites;
/// a successful numeric lookup alone cannot establish that custody or reserve a reusable identity.
/// </remarks>
internal static partial class LinuxRunAccountNss
{
    /// <summary>Queries copied NSS-shaped records only; it carries no owner, admission or mutation authority.</summary>
    internal sealed record NssLookups(Func<string, uint?, LinuxRunAccountUser?> User,
        Func<string, uint?, LinuxRunAccountGroup?> Group);

    private const int MaximumBufferBytes = 65_536;
    private const int MaximumSupplementaryGroups = 64;
    private const int RangeErrorCode = 34;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Returns whether libc reported ERANGE; all other errors remain closed NSS failures.</summary>
    /// <remarks>This classifies detached errno data only; it does not inspect NSS records or establish identity.</remarks>
    internal static bool MustRetryLookup(int errorCode)
    {
        if (errorCode == RangeErrorCode) return true;
        if (errorCode != 0) throw NssFailed();
        return false;
    }

    /// <summary>Reads five generated accounts, their reverse numeric mappings and both group lists.</summary>
    /// <returns>Copied consistent data only; no created account owner or admission.</returns>
    internal static async Task<LinuxRunAccountSnapshot> ReadAsync(LinuxOwnerActivation owner, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(owner);
        owner.RequireActive(token);
        RequirePlatform();
        var names = LinuxRunAccountNames.Create(owner.RunId);
        // Await the original task directly, including when a synchronous NSS provider ignores cancellation.
        var data = await Task.Run(() => Read(owner, names, token), CancellationToken.None).ConfigureAwait(false);
        owner.RequireActive(token);
        return data;
    }

    /// <summary>Checks all generated names absent before future reservation/dispatch; unknown NSS fails.</summary>
    /// <remarks>Absence is an observation, not an exclusive reservation against other privileged writers.</remarks>
    internal static Task RequireNamesAbsentAsync(LinuxOwnerActivation owner, CancellationToken token) =>
        ObserveAbsenceAsync(owner, token, cleanup: false);

    /// <summary>Checks all reserved names absent after strict cleanup, even when new work was cancelled.</summary>
    /// <remarks>
    /// Uses the actual consumed owner and its original cleanup remainder. Unknown/error NSS is a failure;
    /// no successful deletion exit or expired creation gate can stand in for this observation. All pending
    /// utilities and consumer identities must already have settled before absence can permit release.
    /// </remarks>
    internal static Task RequireNamesAbsentAfterCleanupAsync(LinuxOwnerActivation owner, CancellationToken token) =>
        ObserveAbsenceAsync(owner, token, cleanup: true);

    /// <summary>Validates and selects the reserved generated name before cleanup NSS work is dispatched.</summary>
    internal static string SelectCleanupName(LinuxRunAccountNames names, LinuxRunAccountCommand command)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(command);
        var name = command.Arguments[^1];
        if (command.Operation is not (LinuxRunAccountOperation.DeleteUser or LinuxRunAccountOperation.DeleteGroup)
            || name != names.Worker && name != names.Subject && name != names.Results) throw Mismatch();
        return name;
    }

    /// <summary>Applies cleanup identity policy to copied NSS records in the existing lookup order.</summary>
    /// <remarks>The caller validates the command before dispatch. Tests supply detached records only.</remarks>
    internal static bool IsCleanupNameAbsent(LinuxRunAccountNames names, LinuxRunAccountOperation operation,
        string name, LinuxRunAccountSnapshot? expected, NssLookups lookups,
        Action<LinuxRunAccountUser> requirePrimaryOnly)
    {
        if (operation == LinuxRunAccountOperation.DeleteUser)
        {
            var user = lookups.User(name, null);
            if (user is null) return true;
            if (expected is not null)
            {
                var uid = name == names.Worker ? expected.WorkerUid : expected.SubjectUid;
                var gid = name == names.Worker ? expected.WorkerGid : expected.SubjectGid;
                if (user.Uid != uid || user.Gid != gid) throw Mismatch();
                RequireReverseUser(user, lookups.User(name, uid));
            }
            requirePrimaryOnly(user);
        }
        else if (operation == LinuxRunAccountOperation.DeleteGroup)
        {
            var group = lookups.Group(name, null);
            if (group is null) return true;
            if (expected is not null)
            {
                var gid = name == names.Worker ? expected.WorkerGid
                    : name == names.Subject ? expected.SubjectGid : expected.ResultsGid;
                var reverse = lookups.Group(name, gid);
                if (group.Gid != gid) throw Mismatch();
                RequireReverseGroup(name, gid, reverse);
            }
        }
        else throw Mismatch();
        return false;
    }

    /// <summary>Requires all forward generated user and group lookups to report absence in their original order.</summary>
    internal static void RequireNamesAbsent(LinuxRunAccountNames names, NssLookups lookups, Action check)
    {
        foreach (var name in new[] { names.Worker, names.Subject, names.Results })
        {
            check();
            if (lookups.User(name, null) is not null) throw Mismatch();
            check();
            if (lookups.Group(name, null) is not null) throw Mismatch();
            check();
        }
    }

    /// <summary>Validates detached forward and reverse records without creating an account owner or admission.</summary>
    internal static LinuxRunAccountSnapshot ReadCopiedRecords(LinuxRunAccountNames names, NssLookups lookups,
        Action<LinuxRunAccountUser> requirePrimaryOnly, Action check)
    {
        check();
        var worker = lookups.User(names.Worker, null) ?? throw Mismatch();
        check();
        var subject = lookups.User(names.Subject, null) ?? throw Mismatch();
        check();
        var workerGroup = lookups.Group(names.Worker, null) ?? throw Mismatch();
        check();
        var subjectGroup = lookups.Group(names.Subject, null) ?? throw Mismatch();
        check();
        var results = lookups.Group(names.Results, null) ?? throw Mismatch();
        var snapshot = LinuxRunAccountSnapshot.Parse(names, worker, subject, workerGroup, subjectGroup, results);
        foreach (var user in new[] { worker, subject })
        {
            check();
            RequireReverseUser(user, lookups.User(user.Name, user.Uid));
            check();
            requirePrimaryOnly(user);
        }
        foreach (var group in new[] { workerGroup, subjectGroup, results })
        {
            check();
            var reverse = RequireReverseGroup(group.Name, group.Gid, lookups.Group(group.Name, group.Gid));
            if (!reverse.Members.IsEmpty) throw Mismatch();
        }
        check();
        return snapshot;
    }

    /// <summary>Observes a reserved deletion target absent, or verifies its known created identity before deletion.</summary>
    /// <remarks>
    /// This is not account deletion authority: only the private account owner selects its retained obligations.
    /// A user/group removed automatically is skipped only after actual NSS absence. Unknown/error/substituted
    /// records reject. The actual NSS task is joined even if cancellation is observed while it runs.
    /// </remarks>
    internal static async Task<bool> IsCleanupNameAbsentAsync(LinuxOwnerActivation owner,
        LinuxRunAccountCommand command, LinuxRunAccountSnapshot? expected, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(command);
        Check(owner, token, cleanup: true);
        RequirePlatform();
        var names = LinuxRunAccountNames.Create(owner.RunId);
        var name = SelectCleanupName(names, command);
        var absent = await Task.Run(() =>
        {
            Check(owner, token, cleanup: true);
            if (IsCleanupNameAbsent(names, command.Operation, name, expected, new(User, Group), RequirePrimaryOnly)) return true;
            Check(owner, token, cleanup: true);
            return false;
        }, CancellationToken.None).ConfigureAwait(false);
        Check(owner, token, cleanup: true);
        return absent;
    }

    private static async Task ObserveAbsenceAsync(LinuxOwnerActivation owner, CancellationToken token, bool cleanup)
    {
        ArgumentNullException.ThrowIfNull(owner);
        Check(owner, token, cleanup);
        RequirePlatform();
        var names = LinuxRunAccountNames.Create(owner.RunId);
        await Task.Run(() =>
        {
            RequireNamesAbsent(names, new(User, Group), () => Check(owner, token, cleanup));
        }, CancellationToken.None).ConfigureAwait(false);
        Check(owner, token, cleanup);
    }

    private static LinuxRunAccountSnapshot Read(LinuxOwnerActivation owner, LinuxRunAccountNames names, CancellationToken token) =>
        ReadCopiedRecords(names, new(User, Group), RequirePrimaryOnly, () => Check(owner, token));

    /// <summary>Requires the reverse numeric user lookup to return the same complete copied user record.</summary>
    /// <remarks>The caller performs both native lookups. Comparing records cannot establish ownership or release.</remarks>
    internal static void RequireReverseUser(LinuxRunAccountUser forward, LinuxRunAccountUser? reverse)
    {
        if (reverse != forward) throw Mismatch();
    }

    /// <summary>Requires the reverse numeric group lookup to return the original selected name and group ID.</summary>
    /// <returns>The matched record, for any caller-specific membership check.</returns>
    /// <remarks>The caller retains the native lookup and owner checks around these sampled values.</remarks>
    internal static LinuxRunAccountGroup RequireReverseGroup(string name, uint gid, LinuxRunAccountGroup? reverse)
    {
        if (reverse is null || reverse.Name != name || reverse.Gid != gid) throw Mismatch();
        return reverse;
    }

    private static void Check(LinuxOwnerActivation owner, CancellationToken token, bool cleanup = false)
    {
        if (cleanup)
        {
            owner.RequireCleanup(token);
            _ = owner.CleanupRemaining;
        }
        else
        {
            owner.RequireActive(token);
            _ = owner.Remaining;
        }
    }

    private static unsafe LinuxRunAccountUser? User(string name, uint? number)
    {
        var encoded = NameBytes(name);
        return ReadWithBoundedLookupBuffer<LinuxRunAccountUser>(buffer =>
        {
            var size = buffer.Length;
            fixed (byte* namePointer = encoded)
            fixed (byte* bufferPointer = buffer)
            {
                NativePasswd entry;
                nint result;
                var code = number.HasValue
                    ? GetPwUid(number.Value, out entry, bufferPointer, (nuint)size, out result)
                    : GetPwName(namePointer, out entry, bufferPointer, (nuint)size, out result);
                if (MustRetryLookup(code)) return (true, null);
                if (result == 0) return (false, null);
                return (false, LinuxRunAccountUser.Parse(Text(entry.Name, bufferPointer, size, 32), entry.Uid, entry.Gid,
                    Text(entry.Directory, bufferPointer, size, 4096), Text(entry.Shell, bufferPointer, size, 128)));
            }
        });
    }

    private static unsafe LinuxRunAccountGroup? Group(string name, uint? number)
    {
        var encoded = NameBytes(name);
        return ReadWithBoundedLookupBuffer<LinuxRunAccountGroup>(buffer =>
        {
            var size = buffer.Length;
            fixed (byte* namePointer = encoded)
            fixed (byte* bufferPointer = buffer)
            {
                NativeGroup entry;
                nint result;
                var code = number.HasValue
                    ? GetGrGid(number.Value, out entry, bufferPointer, (nuint)size, out result)
                    : GetGrName(namePointer, out entry, bufferPointer, (nuint)size, out result);
                if (MustRetryLookup(code)) return (true, null);
                if (result == 0) return (false, null);
                // These are new private groups; even a single registered supplementary member rejects.
                if (entry.Members == 0 || !ContainsBufferField((nuint)bufferPointer, size, (nuint)entry.Members, sizeof(nint))
                    || *(nint*)entry.Members != 0) throw Mismatch();
                return (false, LinuxRunAccountGroup.Parse(Text(entry.Name, bufferPointer, size, 32), entry.Gid, []));
            }
        });
    }

    /// <summary>Retries a user or group lookup with a larger buffer up to the fixed NSS limit.</summary>
    /// <typeparam name="T">The detached account data returned by the lookup.</typeparam>
    /// <param name="attempt">A lookup that requests a retry only after the native range error.</param>
    /// <returns>The copied lookup value, or null after a successful lookup reports absence.</returns>
    /// <remarks>Exhausting the buffer limit produces an NSS failure. The caller owns native access and validation.</remarks>
    internal static T? ReadWithBoundedLookupBuffer<T>(Func<byte[], (bool Retry, T? Value)> attempt) where T : class
    {
        for (var size = 1024; size <= MaximumBufferBytes; size *= 2)
        {
            var (retry, value) = attempt(new byte[size]);
            if (!retry) return value;
        }
        throw NssFailed();
    }

    private static unsafe void RequirePrimaryOnly(LinuxRunAccountUser user)
    {
        var encoded = NameBytes(user.Name);
        var groups = new uint[MaximumSupplementaryGroups];
        var count = groups.Length;
        fixed (byte* name = encoded)
        fixed (uint* values = groups)
        {
            var result = GetGroupList(name, user.Gid, values, ref count);
            RequirePrimaryGroupResult(result, count, groups[0], user.Gid);
        }
    }

    /// <summary>Requires the native group-list result to contain exactly the selected primary group.</summary>
    /// <remarks>The returned count, result and first group are detached comparison data.</remarks>
    internal static void RequirePrimaryGroupResult(int result, int count, uint firstGroup, uint expectedGroup)
    {
        if (result < 0 || count != 1 || result != 1 || firstGroup != expectedGroup) throw Mismatch();
    }

    private static byte[] NameBytes(string name)
    {
        if (!LinuxRunAccountNames.IsGenerated(name)) throw LinuxRunAccountNames.Invalid();
        return Encoding.ASCII.GetBytes(name + "\0");
    }

    private static unsafe string Text(nint address, byte* buffer, int size, int maximum)
    {
        if (!ContainsBufferField((nuint)buffer, size, (nuint)address, 1)) throw NssFailed();
        var available = size - (int)((nuint)address - (nuint)buffer);
        var bytes = new ReadOnlySpan<byte>((void*)address, Math.Min(available, maximum + 1));
        return DecodeBoundedText(bytes);
    }

    /// <summary>Decodes one already-bounded NUL-terminated NSS field using strict UTF-8.</summary>
    /// <remarks>
    /// The caller supplies only the field's bounded span (at most its limit plus the terminator).
    /// Decoding stops at the first NUL; missing terminators and malformed bytes map to the closed NSS failure.
    /// </remarks>
    internal static string DecodeBoundedText(ReadOnlySpan<byte> bytes)
    {
        var length = bytes.IndexOf((byte)0);
        if (length < 0) throw NssFailed();
        try { return StrictUtf8.GetString(bytes[..length]); }
        catch (DecoderFallbackException) { throw NssFailed(); }
    }

    /// <summary>Checks that a complete field fits within the byte count of the pinned NSS buffer.</summary>
    /// <remarks>Only pointer-sized numbers are compared. The original lookup owns the pinned buffer and dereferences fields.</remarks>
    internal static bool ContainsBufferField(nuint buffer, int bufferBytes, nuint field, int fieldBytes) =>
        fieldBytes > 0 && fieldBytes <= bufferBytes && field >= buffer
        && field - buffer <= (nuint)(bufferBytes - fieldBytes);

    private static void RequirePlatform()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64
            || RuntimeInformation.OSArchitecture != Architecture.X64 || GetUid() != 0 || GetEffectiveUid() != 0)
            throw new LinuxRunAccountException(LinuxRunAccountFailure.UnsupportedPlatform);
    }

    private static LinuxRunAccountException NssFailed() => new(LinuxRunAccountFailure.NssFailed);
    private static LinuxRunAccountException Mismatch() => new(LinuxRunAccountFailure.IdentityMismatch);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePasswd
    {
        internal nint Name;
        internal nint Password;
        internal uint Uid;
        internal uint Gid;
        internal nint Gecos;
        internal nint Directory;
        internal nint Shell;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeGroup
    {
        internal nint Name;
        internal nint Password;
        internal uint Gid;
        internal nint Members;
    }

    [LibraryImport("libc", EntryPoint = "getuid")]
    private static partial uint GetUid();
    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUid();
    [LibraryImport("libc", EntryPoint = "getpwnam_r")]
    private static unsafe partial int GetPwName(byte* name, out NativePasswd entry, byte* buffer, nuint length, out nint result);
    [LibraryImport("libc", EntryPoint = "getpwuid_r")]
    private static unsafe partial int GetPwUid(uint uid, out NativePasswd entry, byte* buffer, nuint length, out nint result);
    [LibraryImport("libc", EntryPoint = "getgrnam_r")]
    private static unsafe partial int GetGrName(byte* name, out NativeGroup entry, byte* buffer, nuint length, out nint result);
    [LibraryImport("libc", EntryPoint = "getgrgid_r")]
    private static unsafe partial int GetGrGid(uint gid, out NativeGroup entry, byte* buffer, nuint length, out nint result);
    [LibraryImport("libc", EntryPoint = "getgrouplist")]
    private static unsafe partial int GetGroupList(byte* name, uint gid, uint* groups, ref int count);
}
