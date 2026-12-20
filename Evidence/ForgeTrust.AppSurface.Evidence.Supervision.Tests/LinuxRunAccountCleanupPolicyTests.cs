namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Exercises cleanup identity decisions with copied NSS records and no native account operations.</summary>
public sealed class LinuxRunAccountCleanupPolicyTests
{
    private static readonly Guid Run = Guid.Parse("a1234567-89ab-cdef-0123-456789abcdef");

    [Fact]
    public void CleanupTargetMustBeReservedAndUseADeletionOperation()
    {
        var data = CreateData();
        var command = LinuxRunAccountCommand.Create(LinuxRunAccountOperation.DeleteGroup, data.Names.Worker);
        Assert.Equal(data.Names.Worker, LinuxRunAccountNss.SelectCleanupName(data.Names, command));

        var other = LinuxRunAccountNames.Create(Guid.Parse("b1234567-89ab-cdef-0123-456789abcdef"));
        AssertMismatch(() => LinuxRunAccountNss.SelectCleanupName(data.Names,
            LinuxRunAccountCommand.Create(LinuxRunAccountOperation.DeleteGroup, other.Worker)));
        AssertMismatch(() => LinuxRunAccountNss.SelectCleanupName(data.Names,
            LinuxRunAccountCommand.Create(LinuxRunAccountOperation.CreateUser, data.Names.Worker)));
    }

    [Fact]
    public void DetachedCleanupPolicyRejectsNonDeletionOperationBeforeLookup()
    {
        var data = CreateData();
        var lookups = new LinuxRunAccountNss.NssLookups((_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException());

        AssertMismatch(() => LinuxRunAccountNss.IsCleanupNameAbsent(data.Names,
            (LinuxRunAccountOperation)999, data.Names.Worker, data.Snapshot, lookups,
            _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void NameAbsenceChecksAllForwardLookupsAndStopsAtFirstPresentRecord()
    {
        var data = CreateData();
        var calls = new List<string>();
        var checks = 0;
        var lookups = new LinuxRunAccountNss.NssLookups((name, _) => { calls.Add($"user:{name}"); return null; },
            (name, _) => { calls.Add($"group:{name}"); return null; });
        LinuxRunAccountNss.RequireNamesAbsent(data.Names, lookups, () => checks++);
        Assert.Equal(9, checks);
        Assert.Equal(new[] { $"user:{data.Names.Worker}", $"group:{data.Names.Worker}",
            $"user:{data.Names.Subject}", $"group:{data.Names.Subject}", $"user:{data.Names.Results}",
            $"group:{data.Names.Results}" }, calls);

        calls.Clear();
        checks = 0;
        lookups = new((name, _) => { calls.Add($"user:{name}"); return data.Worker; },
            (_, _) => throw new InvalidOperationException("Unexpected group lookup"));
        AssertMismatch(() => LinuxRunAccountNss.RequireNamesAbsent(data.Names, lookups, () => checks++));
        Assert.Equal(1, checks);
        Assert.Equal(new[] { $"user:{data.Names.Worker}" }, calls);

        calls.Clear();
        checks = 0;
        lookups = new((name, _) => { calls.Add($"user:{name}"); return null; },
            (name, _) => { calls.Add($"group:{name}"); return data.WorkerGroup; });
        AssertMismatch(() => LinuxRunAccountNss.RequireNamesAbsent(data.Names, lookups, () => checks++));
        Assert.Equal(2, checks);
        Assert.Equal(new[] { $"user:{data.Names.Worker}", $"group:{data.Names.Worker}" }, calls);
    }

    [Fact]
    public void CreationReadChecksCopiedRecordsInOrderAndRejectsMissingMismatchedOrCancelledReads()
    {
        var data = CreateData();
        var calls = new List<string>();
        var checks = 0;
        var result = LinuxRunAccountNss.ReadCopiedRecords(data.Names, CreationLookups(data, calls),
            user => LinuxRunAccountNss.RequirePrimaryGroupResult(1, 1, user.Gid, user.Gid), () => checks++);
        Assert.Equal(data.Snapshot, result);
        Assert.Equal(13, checks);
        Assert.Equal(new[] { $"user:{data.Names.Worker}:name", $"user:{data.Names.Subject}:name",
            $"group:{data.Names.Worker}:name", $"group:{data.Names.Subject}:name", $"group:{data.Names.Results}:name",
            $"user:{data.Names.Worker}:{data.Worker.Uid}", $"user:{data.Names.Subject}:{data.Subject.Uid}",
            $"group:{data.Names.Worker}:{data.WorkerGroup.Gid}", $"group:{data.Names.Subject}:{data.SubjectGroup.Gid}",
            $"group:{data.Names.Results}:{data.ResultsGroup.Gid}" }, calls);

        foreach (var missingUser in new[] { data.Names.Worker, data.Names.Subject })
        {
            calls = [];
            AssertMismatch(() => LinuxRunAccountNss.ReadCopiedRecords(data.Names,
                CreationLookups(data, calls, missingUser: missingUser), _ => { }, () => { }));
            Assert.Equal($"user:{missingUser}:name", calls[^1]);
        }

        foreach (var missingGroup in new[] { data.Names.Worker, data.Names.Subject, data.Names.Results })
        {
            calls = [];
            AssertMismatch(() => LinuxRunAccountNss.ReadCopiedRecords(data.Names,
                CreationLookups(data, calls, missingGroup: missingGroup), _ => { }, () => { }));
            Assert.Equal($"group:{missingGroup}:name", calls[^1]);
        }

        calls = [];
        AssertMismatch(() => LinuxRunAccountNss.ReadCopiedRecords(data.Names,
            CreationLookups(data, calls, reverseUser: data.Worker with { Uid = data.Worker.Uid + 1 }),
            _ => { }, () => { }));
        Assert.Equal($"user:{data.Names.Worker}:{data.Worker.Uid}", calls[^1]);

        calls = [];
        AssertMismatch(() => LinuxRunAccountNss.ReadCopiedRecords(data.Names,
            CreationLookups(data, calls, reverseGroup: data.WorkerGroup with { Members = [data.Names.Subject] }),
            _ => { }, () => { }));
        Assert.Equal($"group:{data.Names.Worker}:{data.WorkerGroup.Gid}", calls[^1]);

        calls = [];
        checks = 0;
        Assert.Throws<OperationCanceledException>(() => LinuxRunAccountNss.ReadCopiedRecords(data.Names,
            CreationLookups(data, calls), _ => { }, () =>
            {
                if (++checks == 2) throw new OperationCanceledException();
            }));
        Assert.Equal(new[] { $"user:{data.Names.Worker}:name" }, calls);
    }

    [Fact]
    public void AbsentUserAndGroupSkipReverseAndPrimaryLookups()
    {
        var data = CreateData();
        var userCalls = new List<string>();
        Assert.True(CheckUser(data, data.Names.Worker, data.Snapshot, forward: null, reverse: null, calls: userCalls));
        Assert.Equal(new[] { $"user:{data.Names.Worker}:name" }, userCalls);

        var groupCalls = new List<string>();
        Assert.True(CheckGroup(data, data.Names.Results, data.Snapshot, forward: null, reverse: null, calls: groupCalls));
        Assert.Equal(new[] { $"group:{data.Names.Results}:name" }, groupCalls);
    }

    [Fact]
    public void PresentUsersMatchWorkerAndSubjectIdsBeforeReverseAndPrimaryChecks()
    {
        var data = CreateData();
        foreach (var user in new[] { data.Worker, data.Subject })
        {
            var calls = new List<string>();
            Assert.False(CheckUser(data, user.Name, data.Snapshot, user, user with { }, calls));
            Assert.Equal(new[] { $"user:{user.Name}:name", $"user:{user.Name}:{user.Uid}", $"primary:{user.Name}" },
                calls);

            calls.Clear();
            AssertMismatch(() => CheckUser(data, user.Name, data.Snapshot,
                user with { Uid = user.Uid + 1 }, user with { Uid = user.Uid + 1 }, calls));
            Assert.Equal(new[] { $"user:{user.Name}:name" }, calls);

            calls.Clear();
            AssertMismatch(() => CheckUser(data, user.Name, data.Snapshot,
                user with { Gid = user.Gid + 1 }, user with { Gid = user.Gid + 1 }, calls));
            Assert.Equal(new[] { $"user:{user.Name}:name" }, calls);

            calls.Clear();
            var otherName = user.Name == data.Names.Worker ? data.Names.Subject : data.Names.Worker;
            AssertMismatch(() => CheckUser(data, user.Name, data.Snapshot, user,
                user with { Name = otherName }, calls));
            Assert.Equal(new[] { $"user:{user.Name}:name", $"user:{user.Name}:{user.Uid}" }, calls);
        }
    }

    [Fact]
    public void RollbackWithoutSnapshotSkipsReverseIdentityButStillChecksPrimaryOnlyMembership()
    {
        var data = CreateData();
        var calls = new List<string>();
        var user = data.Worker with { Uid = 810, Gid = 811 };

        Assert.False(CheckUser(data, data.Names.Worker, expected: null, forward: user, reverse: null, calls: calls));
        Assert.Equal(new[] { $"user:{data.Names.Worker}:name", $"primary:{data.Names.Worker}" }, calls);

        calls.Clear();
        AssertMismatch(() => CheckUser(data, data.Names.Worker, data.Snapshot, data.Worker,
            data.Worker with { }, calls, primaryOnly: found =>
                LinuxRunAccountNss.RequirePrimaryGroupResult(1, 1, found.Gid + 1, found.Gid)));
        Assert.Equal(new[] { $"user:{data.Names.Worker}:name", $"user:{data.Names.Worker}:{data.Worker.Uid}",
            $"primary:{data.Names.Worker}" }, calls);
    }

    [Fact]
    public void PresentWorkerSubjectAndResultsGroupsMatchTheirOwnGidsAndReverseNames()
    {
        var data = CreateData();
        foreach (var group in new[] { data.WorkerGroup, data.SubjectGroup, data.ResultsGroup })
        {
            var calls = new List<string>();
            Assert.False(CheckGroup(data, group.Name, data.Snapshot, group, group with { }, calls));
            Assert.Equal(new[] { $"group:{group.Name}:name", $"group:{group.Name}:{group.Gid}" }, calls);

            calls.Clear();
            AssertMismatch(() => CheckGroup(data, group.Name, data.Snapshot,
                group with { Gid = group.Gid + 1 }, group, calls));
            // The existing cleanup policy observes the reverse GID record before comparing the forward GID.
            Assert.Equal(new[] { $"group:{group.Name}:name", $"group:{group.Name}:{group.Gid}" }, calls);

            calls.Clear();
            AssertMismatch(() => CheckGroup(data, group.Name, data.Snapshot, group,
                group with { Gid = group.Gid + 1 }, calls));
            Assert.Equal(new[] { $"group:{group.Name}:name", $"group:{group.Name}:{group.Gid}" }, calls);

            calls.Clear();
            var otherName = group.Name == data.Names.Worker ? data.Names.Subject : data.Names.Worker;
            AssertMismatch(() => CheckGroup(data, group.Name, data.Snapshot, group,
                group with { Name = otherName }, calls));
            Assert.Equal(new[] { $"group:{group.Name}:name", $"group:{group.Name}:{group.Gid}" }, calls);
        }
    }

    [Fact]
    public void RollbackWithoutSnapshotSkipsGroupReverseIdentityLookup()
    {
        var data = CreateData();
        var calls = new List<string>();
        var group = data.WorkerGroup with { Gid = 812 };

        Assert.False(CheckGroup(data, data.Names.Worker, expected: null, forward: group, reverse: null, calls: calls));
        Assert.Equal(new[] { $"group:{data.Names.Worker}:name" }, calls);
    }

    private static bool CheckUser(IdentityData data, string name, LinuxRunAccountSnapshot? expected,
        LinuxRunAccountUser? forward, LinuxRunAccountUser? reverse, List<string> calls,
        Action<LinuxRunAccountUser>? primaryOnly = null) =>
        LinuxRunAccountNss.IsCleanupNameAbsent(data.Names, LinuxRunAccountOperation.DeleteUser, name, expected,
            new LinuxRunAccountNss.NssLookups((lookupName, uid) =>
            {
                calls.Add($"user:{lookupName}:{uid?.ToString() ?? "name"}");
                return uid is null ? forward : reverse;
            }, (_, _) => throw new InvalidOperationException("Unexpected group lookup")), user =>
            {
                calls.Add($"primary:{user.Name}");
                if (primaryOnly is null)
                    LinuxRunAccountNss.RequirePrimaryGroupResult(1, 1, user.Gid, user.Gid);
                else primaryOnly(user);
            });

    private static bool CheckGroup(IdentityData data, string name, LinuxRunAccountSnapshot? expected,
        LinuxRunAccountGroup? forward, LinuxRunAccountGroup? reverse, List<string> calls) =>
        LinuxRunAccountNss.IsCleanupNameAbsent(data.Names, LinuxRunAccountOperation.DeleteGroup, name, expected,
            new LinuxRunAccountNss.NssLookups((_, _) => throw new InvalidOperationException("Unexpected user lookup"),
            (lookupName, gid) =>
            {
                calls.Add($"group:{lookupName}:{gid?.ToString() ?? "name"}");
                return gid is null ? forward : reverse;
            }), _ => throw new InvalidOperationException("Unexpected primary-group lookup"));

    private static LinuxRunAccountNss.NssLookups CreationLookups(IdentityData data, List<string> calls,
        string? missingUser = null, string? missingGroup = null, LinuxRunAccountUser? reverseUser = null,
        LinuxRunAccountGroup? reverseGroup = null) => new((name, uid) =>
        {
            calls.Add($"user:{name}:{uid?.ToString() ?? "name"}");
            if (uid.HasValue) return reverseUser ?? (name == data.Names.Worker ? data.Worker : data.Subject);
            if (name == missingUser) return null;
            return name == data.Names.Worker ? data.Worker : data.Subject;
        }, (name, gid) =>
        {
            calls.Add($"group:{name}:{gid?.ToString() ?? "name"}");
            if (gid.HasValue) return reverseGroup ?? (name == data.Names.Worker ? data.WorkerGroup
                : name == data.Names.Subject ? data.SubjectGroup : data.ResultsGroup);
            if (name == missingGroup) return null;
            return name == data.Names.Worker ? data.WorkerGroup
                : name == data.Names.Subject ? data.SubjectGroup : data.ResultsGroup;
        });

    private static LinuxRunAccountException AssertMismatch(Action action)
    {
        var error = Assert.Throws<LinuxRunAccountException>(action);
        Assert.Equal(LinuxRunAccountFailure.IdentityMismatch, error.Failure);
        Assert.Null(error.InnerException);
        return error;
    }

    private static IdentityData CreateData()
    {
        var names = LinuxRunAccountNames.Create(Run);
        var worker = LinuxRunAccountUser.Parse(names.Worker, 65010, 65011, "/nonexistent", "/usr/sbin/nologin");
        var subject = LinuxRunAccountUser.Parse(names.Subject, 610, 611, "/nonexistent", "/usr/sbin/nologin");
        var workerGroup = LinuxRunAccountGroup.Parse(names.Worker, 65011, []);
        var subjectGroup = LinuxRunAccountGroup.Parse(names.Subject, 611, []);
        var resultsGroup = LinuxRunAccountGroup.Parse(names.Results, 612, []);
        var snapshot = LinuxRunAccountSnapshot.Parse(names, worker, subject, workerGroup, subjectGroup, resultsGroup);
        return new(names, snapshot, worker, subject, workerGroup, subjectGroup, resultsGroup);
    }

    private sealed record IdentityData(LinuxRunAccountNames Names, LinuxRunAccountSnapshot Snapshot,
        LinuxRunAccountUser Worker, LinuxRunAccountUser Subject, LinuxRunAccountGroup WorkerGroup,
        LinuxRunAccountGroup SubjectGroup, LinuxRunAccountGroup ResultsGroup);
}
