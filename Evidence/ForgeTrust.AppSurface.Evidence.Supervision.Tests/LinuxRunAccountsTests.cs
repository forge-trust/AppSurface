namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Portable account command/reservation/identity data controls; no NSS, root utility or lease is exercised.</summary>
public sealed class LinuxRunAccountsTests
{
    private static readonly Guid Run = Guid.Parse("a1234567-89ab-cdef-0123-456789abcdef");

    [Fact]
    public void NamesAreDerivedBoundedAndSeparateWithoutSelectingNumericIdentities()
    {
        var names = LinuxRunAccountNames.Create(Run);
        Assert.Equal("evwa123456789abcdef0123456789ab", names.Worker);
        Assert.Equal("evsa123456789abcdef0123456789ab", names.Subject);
        Assert.Equal("evra123456789abcdef0123456789ab", names.Results);
        Assert.All(new[] { names.Worker, names.Subject, names.Results }, name =>
        {
            Assert.Equal(31, name.Length);
            Assert.True(LinuxRunAccountNames.IsGenerated(name));
        });
        Assert.Equal(names.Worker, LinuxRunAccountNames.Create(Run).Worker);
        Assert.NotEqual(names.Worker, LinuxRunAccountNames.Create(Guid.Parse("b1234567-89ab-cdef-0123-456789abcdef")).Worker);
        AssertClosed(() => LinuxRunAccountNames.Create(Guid.Empty));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("root")]
    [InlineData("--system")]
    [InlineData("evw../../canary")]
    [InlineData("evwA123456789abcdef0123456789ab")]
    [InlineData("evwa123456789abcdef0123456789ag")]
    [InlineData("evwa123456789abcdef0123456789ab\n")]
    [InlineData("evwa123456789abcdef0123456789a")]
    [InlineData("evwa123456789abcdef0123456789abc")]
    public void NamesRejectOptionsTraversalControlsUppercaseAndWrongLengths(string? name)
    {
        Assert.False(LinuxRunAccountNames.IsGenerated(name));
        if (name is not null)
            AssertClosed(() => LinuxRunAccountCommand.Create(LinuxRunAccountOperation.DeleteGroup, name));
        Assert.True(LinuxRunAccountNames.IsGenerated(LinuxRunAccountNames.Create(Run).Worker));
    }

    [Fact]
    public void CreateCommandsRetainTheExistingNoLoginNoHomePolicyAndFixedEnvironment()
    {
        var names = LinuxRunAccountNames.Create(Run);
        foreach (var name in new[] { names.Worker, names.Subject })
        {
            var command = LinuxRunAccountCommand.Create(LinuxRunAccountOperation.CreateUser, name);
            Assert.Equal("/usr/sbin/useradd", command.Executable);
            Assert.Equal(new[] { "--system", "--user-group", "--no-create-home", "--shell", "/usr/sbin/nologin", name },
                command.Arguments);
            Assert.DoesNotContain("--uid", command.Arguments);
            Assert.DoesNotContain("--gid", command.Arguments);
            Assert.DoesNotContain("--groups", command.Arguments);
        }
        var results = LinuxRunAccountCommand.Create(LinuxRunAccountOperation.CreateResultsGroup, names.Results);
        Assert.Equal("/usr/sbin/groupadd", results.Executable);
        Assert.Equal(new[] { "--system", names.Results }, results.Arguments);
        Assert.Equal(new[] { "PATH=/usr/sbin:/usr/bin:/sbin:/bin", "HOME=/nonexistent", "LANG=C.UTF-8" },
            LinuxRunAccountCommand.Environment);
    }

    [Fact]
    public void ClosedOperationsRejectCrossRoleOrUnknownCommandsWithoutChangingPositiveCommands()
    {
        var names = LinuxRunAccountNames.Create(Run);
        AssertClosed(() => LinuxRunAccountCommand.Create(LinuxRunAccountOperation.CreateUser, names.Results));
        AssertClosed(() => LinuxRunAccountCommand.Create(LinuxRunAccountOperation.DeleteUser, names.Results));
        AssertClosed(() => LinuxRunAccountCommand.Create(LinuxRunAccountOperation.CreateResultsGroup, names.Worker));
        AssertClosed(() => LinuxRunAccountCommand.Create((LinuxRunAccountOperation)999, names.Worker));
        Assert.Equal("/usr/sbin/userdel", LinuxRunAccountCommand.Create(LinuxRunAccountOperation.DeleteUser, names.Subject).Executable);
        Assert.Equal("/usr/sbin/groupdel", LinuxRunAccountCommand.Create(LinuxRunAccountOperation.DeleteGroup, names.Results).Executable);
    }

    [Fact]
    public void CopiedIdentitiesBecomeUnavailableAtCloseRegistrationOrReservationFailure()
    {
        var data = Data();
        var reservations = new LinuxRunAccountReservations(data.Names);
        var identities = Parse(data);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Same(identities, reservations.RequireAvailable(identities, null, false));
        AssertClosed(() => reservations.RequireAvailable(null, null, false));
        AssertClosed(() => reservations.RequireAvailable(identities, closing.Task, false));
        closing.SetResult();
        AssertClosed(() => reservations.RequireAvailable(identities, closing.Task, false));
        AssertClosed(() => reservations.RequireAvailable(identities, null, true));
        reservations.MarkFailed();
        AssertClosed(() => reservations.RequireAvailable(identities, null, false));
    }

    [Fact]
    public void FirstReservationContainsUserAndImplicitGroupBeforeAnyDispatchCanOccur()
    {
        var names = LinuxRunAccountNames.Create(Run);
        var pending = new LinuxRunAccountReservations(names);
        Assert.Empty(pending.ReverseCleanup());
        var create = pending.ReserveNext();
        Assert.Equal(names.Worker, create.Arguments[^1]);
        var cleanup = pending.ReverseCleanup();
        Assert.Equal(2, cleanup.Length);
        Assert.Equal("/usr/sbin/userdel", cleanup[0].Executable);
        Assert.Equal("/usr/sbin/groupdel", cleanup[1].Executable);
        Assert.All(cleanup, command => Assert.Equal(new[] { names.Worker }, command.Arguments));
        pending.MarkFailed(); // Models an ambiguous dispatch outcome, not a native accepted create.
        Assert.True(pending.Failed);
        AssertClosed(() => pending.ReserveNext());
        Assert.Equal(2, pending.ReverseCleanup().Length);
    }

    [Fact]
    public void ReverseObligationsRetainAllFiveNamesAndCannotBeMutatedOrReplayed()
    {
        var names = LinuxRunAccountNames.Create(Run);
        var pending = new LinuxRunAccountReservations(names);
        Assert.Equal(names.Worker, pending.ReserveNext().Arguments[^1]);
        var earlier = pending.ReverseCleanup();
        Assert.Equal(names.Subject, pending.ReserveNext().Arguments[^1]);
        Assert.Equal(names.Results, pending.ReserveNext().Arguments[^1]);
        var cleanup = pending.ReverseCleanup();
        Assert.Equal(new[] { "/usr/sbin/groupdel", "/usr/sbin/userdel", "/usr/sbin/groupdel",
            "/usr/sbin/userdel", "/usr/sbin/groupdel" }, cleanup.Select(command => command.Executable));
        Assert.Equal(new[] { names.Results, names.Subject, names.Subject, names.Worker, names.Worker },
            cleanup.Select(command => command.Arguments.Single()));
        Assert.Equal(2, earlier.Length);
        var changedCopy = cleanup.SetItem(0, cleanup[^1]);
        Assert.Equal(names.Worker, changedCopy[0].Arguments.Single());
        Assert.Equal(names.Results, pending.ReverseCleanup()[0].Arguments.Single());
        AssertClosed(() => pending.ReserveNext());
        pending.MarkFailed();
        pending.MarkFailed();
        Assert.True(pending.Failed);
        Assert.Equal(5, pending.ReverseCleanup().Length);
    }

    [Fact]
    public void ValidIdentityDataNeedsBothNamedPrivateGroupsAndASeparateResultsGroup()
    {
        var data = Data();
        var snapshot = Parse(data);
        Assert.Equal(65010u, snapshot.WorkerUid);
        Assert.Equal(65011u, snapshot.WorkerGid);
        Assert.Equal(610u, snapshot.SubjectUid);
        Assert.Equal(611u, snapshot.SubjectGid);
        Assert.Equal(612u, snapshot.ResultsGid);
        // These fixture numbers are just data; a second consistent mapping is also valid.
        Assert.Equal(710u, Parse(data with { Worker = data.Worker with { Uid = 710 } }).WorkerUid);
    }

    [Theory]
    [InlineData(0u, 65011u)]
    [InlineData(65010u, 0u)]
    [InlineData(uint.MaxValue, 65011u)]
    [InlineData(65010u, uint.MaxValue)]
    public void UserParserRejectsRootAndSentinelIdentities(uint uid, uint gid)
    {
        var name = LinuxRunAccountNames.Create(Run).Worker;
        AssertClosed(() => LinuxRunAccountUser.Parse(name, uid, gid, "/nonexistent", "/usr/sbin/nologin"));
        Assert.Equal(name, LinuxRunAccountUser.Parse(name, 65010, 65011, "/nonexistent", "/usr/sbin/nologin").Name);
    }

    [Fact]
    public void IdentityParserRejectsLoginShellBadHomeAndRegisteredGroupMembers()
    {
        var names = LinuxRunAccountNames.Create(Run);
        AssertClosed(() => LinuxRunAccountUser.Parse(names.Worker, 600, 601, "/nonexistent", "/bin/sh"));
        AssertClosed(() => LinuxRunAccountUser.Parse(names.Worker, 600, 601, "relative", "/usr/sbin/nologin"));
        AssertClosed(() => LinuxRunAccountUser.Parse(names.Worker, 600, 601, "", "/usr/sbin/nologin"));
        var oversizedHome = "/" + new string('a', 4096);
        AssertClosed(() => LinuxRunAccountUser.Parse(names.Worker, 600, 601, oversizedHome, "/usr/sbin/nologin"));
        AssertClosed(() => LinuxRunAccountUser.Parse(names.Worker, 600, 601, "/private-canary\n", "/usr/sbin/nologin"));
        AssertClosed(() => LinuxRunAccountUser.Parse("private-account-canary", 600, 601,
            "/nonexistent", "/usr/sbin/nologin"));
        AssertClosed(() => LinuxRunAccountGroup.Parse(names.Worker, 601, default));
        AssertClosed(() => LinuxRunAccountGroup.Parse(names.Results, 602, [names.Worker]));
        AssertClosed(() => LinuxRunAccountGroup.Parse("private-account-canary", 602, []));
        AssertClosed(() => LinuxRunAccountGroup.Parse(names.Results, 0, []));
        AssertClosed(() => LinuxRunAccountGroup.Parse(names.Results, uint.MaxValue, []));
        Assert.Empty(LinuxRunAccountGroup.Parse(names.Results, 602, []).Members);
    }

    [Fact]
    public void CompleteSnapshotRevalidatesConstructedRecordsInsteadOfTrustingDataConstructors()
    {
        var data = Data();
        AssertClosed(() => Parse(data with { Worker = data.Worker with { Uid = 0 } }));
        AssertClosed(() => Parse(data with { Subject = data.Subject with { Shell = "/bin/sh" } }));
        AssertClosed(() => Parse(data with { Results = data.Results with { Members = [data.Names.Worker] } }));
        Assert.Equal(612u, Parse(data).ResultsGid);
    }

    [Fact]
    public void SnapshotParserRejectsEveryMissingIdentityRecord()
    {
        var data = Data();

        Assert.Throws<ArgumentNullException>(() => LinuxRunAccountSnapshot.Parse(null!, data.Worker,
            data.Subject, data.WorkerGroup, data.SubjectGroup, data.Results));
        Assert.Throws<ArgumentNullException>(() => LinuxRunAccountSnapshot.Parse(data.Names, null!,
            data.Subject, data.WorkerGroup, data.SubjectGroup, data.Results));
        Assert.Throws<ArgumentNullException>(() => LinuxRunAccountSnapshot.Parse(data.Names, data.Worker,
            null!, data.WorkerGroup, data.SubjectGroup, data.Results));
        Assert.Throws<ArgumentNullException>(() => LinuxRunAccountSnapshot.Parse(data.Names, data.Worker,
            data.Subject, null!, data.SubjectGroup, data.Results));
        Assert.Throws<ArgumentNullException>(() => LinuxRunAccountSnapshot.Parse(data.Names, data.Worker,
            data.Subject, data.WorkerGroup, null!, data.Results));
        Assert.Throws<ArgumentNullException>(() => LinuxRunAccountSnapshot.Parse(data.Names, data.Worker,
            data.Subject, data.WorkerGroup, data.SubjectGroup, null!));
    }

    [Fact]
    public void SnapshotRejectsUidAndEveryGidCollisionWithAdjacentValidData()
    {
        var data = Data();
        AssertClosed(() => Parse(data with { Subject = data.Subject with { Uid = data.Worker.Uid } }));
        AssertClosed(() => Parse(data with
        {
            Subject = data.Subject with { Gid = data.Worker.Gid },
            SubjectGroup = data.SubjectGroup with { Gid = data.Worker.Gid },
        }));
        AssertClosed(() => Parse(data with { Results = data.Results with { Gid = data.Worker.Gid } }));
        AssertClosed(() => Parse(data with { Results = data.Results with { Gid = data.Subject.Gid } }));
        Assert.Equal(65011u, Parse(data).WorkerGid);
    }

    [Fact]
    public void SnapshotRejectsCrossRunNamesAndPrimaryGroupMismatch()
    {
        var data = Data();
        var other = LinuxRunAccountNames.Create(Guid.Parse("b1234567-89ab-cdef-0123-456789abcdef"));
        AssertClosed(() => Parse(data with { Worker = data.Worker with { Name = other.Worker } }));
        AssertClosed(() => Parse(data with { Subject = data.Subject with { Name = data.Names.Worker } }));
        AssertClosed(() => Parse(data with { WorkerGroup = data.WorkerGroup with { Name = data.Names.Subject } }));
        AssertClosed(() => Parse(data with { SubjectGroup = data.SubjectGroup with { Name = data.Names.Worker } }));
        AssertClosed(() => Parse(data with { Results = data.Results with { Name = other.Results } }));
        AssertClosed(() => Parse(data with { WorkerGroup = data.WorkerGroup with { Gid = 777 } }));
        AssertClosed(() => Parse(data with { SubjectGroup = data.SubjectGroup with { Gid = 777 } }));
        Assert.Equal(610u, Parse(data).SubjectUid);
    }

    [Fact]
    public void InvalidInputRetainsNoRawNameOrInnerException()
    {
        var error = Assert.Throws<LinuxRunAccountException>(() =>
            LinuxRunAccountCommand.Create(LinuxRunAccountOperation.DeleteUser, "private-account-canary"));
        Assert.Equal(LinuxRunAccountFailure.InvalidData, error.Failure);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private-account-canary", error.ToString());
    }

    [Fact]
    public void FactoryCannotAcceptMissingActualOwnerToCreateADataLease()
    {
        Assert.Throws<ArgumentNullException>(() => { _ = LinuxRunAccounts.CreateAsync(null!, default); });
        Assert.Throws<ArgumentNullException>(() => new LinuxRunAccountReservations(null!));
    }

    [Fact]
    public async Task NativeAccountObserversRejectMissingOwnerBeforeConsultingNss()
    {
        await Assert.ThrowsAsync<ArgumentNullException>("owner", () => LinuxRunAccountNss.ReadAsync(null!, default));
        await Assert.ThrowsAsync<ArgumentNullException>("owner", () => LinuxRunAccountNss.RequireNamesAbsentAsync(null!, default));
        await Assert.ThrowsAsync<ArgumentNullException>("owner", () =>
            LinuxRunAccountNss.RequireNamesAbsentAfterCleanupAsync(null!, default));
        await Assert.ThrowsAsync<ArgumentNullException>("owner", () =>
            LinuxRunAccountNss.IsCleanupNameAbsentAsync(null!, null!, null, default));
    }

    [Fact]
    public void BoundedNssTextDecoderAcceptsTerminatedUtf8()
    {
        byte[] field = [0xf0, 0x9d, 0x84, 0x9e, 0, 0xff];
        Assert.Equal("𝄞", LinuxRunAccountNss.DecodeBoundedText(field));
    }

    [Fact]
    public void BoundedNssTextDecoderRejectsMissingTerminatorAsClosedNssFailure()
    {
        byte[] field = [(byte)'w', (byte)'o', (byte)'r', (byte)'k', (byte)'e', (byte)'r', 0];
        AssertNssFailed(() => LinuxRunAccountNss.DecodeBoundedText(field.AsSpan(0, field.Length - 1)));
    }

    [Fact]
    public void BoundedNssTextDecoderRejectsInvalidUtf8BeforeTerminatorAsClosedNssFailure()
    {
        byte[] bytes = [0xc3, 0x28, 0];
        AssertNssFailed(() => LinuxRunAccountNss.DecodeBoundedText(bytes));
    }

    [Fact]
    public void NssLookupRetriesRangeErrorsAndContinuesOnSuccess()
    {
        Assert.True(LinuxRunAccountNss.MustRetryLookup(34));
        Assert.False(LinuxRunAccountNss.MustRetryLookup(0));
    }

    [Fact]
    public void NssLookupRejectsErrnosOtherThanSuccessOrRangeRetry() =>
        AssertNssFailed(() => LinuxRunAccountNss.MustRetryLookup(5));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NssLookupGrowsTheBufferUntilSuccessOrObservedAbsence(bool found)
    {
        var expected = found ? Data().Worker : null;
        var sizes = new List<int>();

        var result = LinuxRunAccountNss.ReadWithBoundedLookupBuffer<LinuxRunAccountUser>(buffer =>
        {
            sizes.Add(buffer.Length);
            return buffer.Length == 4096
                ? (LinuxRunAccountNss.MustRetryLookup(0), expected)
                : (LinuxRunAccountNss.MustRetryLookup(34), null);
        });

        Assert.Equal([1024, 2048, 4096], sizes);
        Assert.Same(expected, result);
    }

    [Fact]
    public void NssLookupExhaustsItsBoundWithFailureInsteadOfAbsence()
    {
        var sizes = new List<int>();
        AssertNssFailed(() => LinuxRunAccountNss.ReadWithBoundedLookupBuffer<LinuxRunAccountGroup>(buffer =>
        {
            sizes.Add(buffer.Length);
            return (LinuxRunAccountNss.MustRetryLookup(34), null);
        }));

        Assert.Equal([1024, 2048, 4096, 8192, 16_384, 32_768, 65_536], sizes);
    }

    [Fact]
    public void NssLookupStopsAtTheFirstNonRetryableError()
    {
        var sizes = new List<int>();
        AssertNssFailed(() => LinuxRunAccountNss.ReadWithBoundedLookupBuffer<LinuxRunAccountGroup>(buffer =>
        {
            sizes.Add(buffer.Length);
            return (LinuxRunAccountNss.MustRetryLookup(sizes.Count == 1 ? 34 : 5), null);
        }));

        Assert.Equal([1024, 2048], sizes);
    }

    [Theory]
    [InlineData(100, 1, true)]
    [InlineData(108, 8, true)]
    [InlineData(115, 1, true)]
    [InlineData(99, 1, false)]
    [InlineData(108, 9, false)]
    [InlineData(116, 1, false)]
    [InlineData(100, 0, false)]
    [InlineData(100, 17, false)]
    public void NssFieldMustFitCompletelyWithinItsPinnedBuffer(uint field, int width, bool contained) =>
        Assert.Equal(contained, LinuxRunAccountNss.ContainsBufferField(100, 16, field, width));

    [Fact]
    public void PrimaryOnlyGroupResultRequiresTheSelectedGroup() =>
        LinuxRunAccountNss.RequirePrimaryGroupResult(1, 1, 65011, 65011);

    [Theory]
    [InlineData(-1, 1, 65011u)]
    [InlineData(1, 2, 65011u)]
    [InlineData(0, 1, 65011u)]
    [InlineData(1, 1, 65012u)]
    public void PrimaryOnlyGroupResultRejectsFailedAdditionalOrMismatchedGroups(int result, int count, uint group)
    {
        var error = Assert.Throws<LinuxRunAccountException>(() =>
            LinuxRunAccountNss.RequirePrimaryGroupResult(result, count, group, 65011));
        Assert.Equal(LinuxRunAccountFailure.IdentityMismatch, error.Failure);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void ReverseUserLookupRequiresTheCompleteForwardRecord()
    {
        var data = Data();
        LinuxRunAccountNss.RequireReverseUser(data.Worker, data.Worker with { });
        foreach (var mismatch in new[]
        {
            null,
            data.Worker with { Name = data.Names.Subject },
            data.Worker with { Uid = data.Subject.Uid },
            data.Worker with { Gid = data.Subject.Gid },
            data.Worker with { Home = "/different" },
            data.Worker with { Shell = "/bin/false" },
        })
        {
            var failure = Assert.Throws<LinuxRunAccountException>(() => LinuxRunAccountNss.RequireReverseUser(
                data.Worker, mismatch));
            Assert.Equal(LinuxRunAccountFailure.IdentityMismatch, failure.Failure);
        }
    }

    [Fact]
    public void ReverseGroupLookupRequiresBothTheSelectedNameAndNumber()
    {
        var data = Data();
        var group = data.Results;
        var matching = group with { };
        Assert.Same(matching, LinuxRunAccountNss.RequireReverseGroup(group.Name, group.Gid, matching));
        foreach (var mismatch in new[]
        {
            null,
            group with { Name = data.Names.Worker },
            group with { Gid = data.WorkerGroup.Gid },
        })
        {
            var failure = Assert.Throws<LinuxRunAccountException>(() => LinuxRunAccountNss.RequireReverseGroup(
                group.Name, group.Gid, mismatch));
            Assert.Equal(LinuxRunAccountFailure.IdentityMismatch, failure.Failure);
        }
    }

    private static IdentityData Data()
    {
        var names = LinuxRunAccountNames.Create(Run);
        return new(names,
            LinuxRunAccountUser.Parse(names.Worker, 65010, 65011, "/nonexistent", "/usr/sbin/nologin"),
            LinuxRunAccountUser.Parse(names.Subject, 610, 611, "/nonexistent", "/usr/sbin/nologin"),
            LinuxRunAccountGroup.Parse(names.Worker, 65011, []),
            LinuxRunAccountGroup.Parse(names.Subject, 611, []),
            LinuxRunAccountGroup.Parse(names.Results, 612, []));
    }

    private static LinuxRunAccountSnapshot Parse(IdentityData data) => LinuxRunAccountSnapshot.Parse(data.Names,
        data.Worker, data.Subject, data.WorkerGroup, data.SubjectGroup, data.Results);

    private static void AssertClosed(Action action)
    {
        var error = Assert.Throws<LinuxRunAccountException>(action);
        Assert.Null(error.InnerException);
    }

    private static void AssertNssFailed(Action action)
    {
        var error = Assert.Throws<LinuxRunAccountException>(action);
        Assert.Equal(LinuxRunAccountFailure.NssFailed, error.Failure);
        Assert.Null(error.InnerException);
    }

    private sealed record IdentityData(LinuxRunAccountNames Names, LinuxRunAccountUser Worker,
        LinuxRunAccountUser Subject, LinuxRunAccountGroup WorkerGroup, LinuxRunAccountGroup SubjectGroup,
        LinuxRunAccountGroup Results);
}
