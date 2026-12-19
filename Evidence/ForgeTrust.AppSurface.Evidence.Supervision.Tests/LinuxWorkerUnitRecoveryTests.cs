using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed partial class LinuxWorkerUnitTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostConnectionRetainsOneVerifiedReplacementThroughFinalRead(bool closedBeforeRead)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        using var deadline = new CancellationTokenSource();
        var token = deadline.Token;
        var stopped = StoppedWithNoPendingJob(recipe);
        var original = new UnitConnection(stopped)
        {
            IsClosed = closedBeforeRead,
            FirstStartFailure = new(EvidenceNativeObservationErrorKind.Timeout, LinuxSystemdStartError.NoReply),
        };
        original.BeforeRead = () =>
        {
            original.IsClosed = true;
            throw new IOException("transport closed during read");
        };
        var replacement = new UnitConnection(stopped);
        var connects = 0;
        var checks = 0;
        using (var reader = new LinuxWorkerProcess.RetainedUnitReader(original, recipe, ct =>
        {
            Assert.Equal(token, ct);
            checks++;
        }, ct =>
        {
            Assert.Equal(token, ct);
            connects++;
            return Task.FromResult<IWorkerUnitConnection>(replacement);
        }))
        {
            replacement.BeforeRead = () => Assert.Same(recipe, replacement.Referenced);
            Assert.Same(stopped, await reader.ReadAsync(token));
            Assert.Same(stopped, await reader.ReadAsync(token));
            Assert.False(replacement.IsClosed);
            Assert.Equal(token, replacement.ReferenceToken);
            Assert.Equal(token, replacement.ReadToken);
            Assert.Equal(recipe.Unit, replacement.Unit);
        }
        Assert.Equal(closedBeforeRead ? 0 : 1, original.ReadCount);
        Assert.Equal(4, checks);
        Assert.Equal(1, connects);
        AssertReplacementLifetime(original, replacement, expectedReads: 2);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LiveConnectionRequiresBothJobFieldsWithoutReconnect(bool hasId, bool hasPath)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var facts = Running(recipe) with { JobId = hasId ? 0u : null, JobPath = hasPath ? "/" : null };
        var original = new UnitConnection(facts);
        using (var reader = new LinuxWorkerProcess.RetainedUnitReader(original, recipe, _ => { },
            _ => throw new InvalidOperationException("live connection was replaced")))
        {
            if (hasId && hasPath) Assert.Same(facts, await reader.ReadAsync(default));
            else await Assert.ThrowsAsync<EvidenceAdmissionException>(() => reader.ReadAsync(default));
        }
        Assert.Equal(1, original.ReadCount);
        Assert.Equal(0, original.Disposals);
    }

    [Fact]
    public async Task FailedReplacementVerificationRejectsLaterReadsAndReleasesConnection()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var original = new UnitConnection(Running(recipe)) { IsClosed = true };
        var replacement = new UnitConnection(Running(recipe))
        {
            OnReferenceAsync = _ => throw LinuxSystemdBackend.InvalidControl()
        };
        var connects = 0;
        using (var reader = new LinuxWorkerProcess.RetainedUnitReader(original, recipe, _ => { }, _ =>
        {
            connects++;
            return Task.FromResult<IWorkerUnitConnection>(replacement);
        }))
        {
            await Assert.ThrowsAsync<EvidenceAdmissionException>(() => reader.ReadAsync(default));
            await Assert.ThrowsAsync<EvidenceAdmissionException>(() => reader.ReadAsync(default));
        }
        Assert.Equal(1, connects);
        AssertReplacementLifetime(original, replacement, expectedReads: 0);
    }

    [Fact]
    public async Task FailedReconnectAfterAnAmbiguousStartCannotBeRetriedByTheFinalSample()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var original = new UnitConnection(Running(recipe))
        {
            FirstStartFailure = new(EvidenceNativeObservationErrorKind.Timeout, LinuxSystemdStartError.NoReply)
        };
        original.BeforeRead = () =>
        {
            original.IsClosed = true;
            throw new IOException("lost original connection");
        };
        var failure = new IOException("failed to open replacement");
        var connects = 0;
        using var reader = new LinuxWorkerProcess.RetainedUnitReader(original, recipe, _ => { }, _ =>
        {
            connects++;
            return Task.FromException<IWorkerUnitConnection>(failure);
        });

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => reader.ReadAsync(default)));
        var replay = await Assert.ThrowsAsync<EvidenceAdmissionException>(() => reader.ReadAsync(default));
        Assert.Equal("ASEVD410", replay.Code);
        Assert.Null(replay.InnerException);
        Assert.Equal(1, original.ReadCount);
        Assert.Equal(1, connects);
    }

    [Fact]
    public async Task LostReplacementDuringPollingCannotStartAnotherRecoveryForTheFinalSample()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var stopped = StoppedWithNoPendingJob(recipe);
        var original = new UnitConnection(stopped) { IsClosed = true };
        var replacement = new UnitConnection(stopped);
        var connects = 0;
        using (var reader = new LinuxWorkerProcess.RetainedUnitReader(original, recipe, _ => { }, _ =>
        {
            connects++;
            return Task.FromResult<IWorkerUnitConnection>(replacement);
        }))
        {
            Assert.Same(stopped, await reader.ReadAsync(default));
            var lost = new IOException("replacement closed");
            replacement.BeforeRead = () =>
            {
                replacement.IsClosed = true;
                throw lost;
            };
            Assert.Same(lost, await Assert.ThrowsAsync<IOException>(() => reader.ReadAsync(default)));

            // Final sampling still runs after a failed poll and must use the retained connection.
            var stillClosed = new IOException("replacement remains closed");
            replacement.BeforeRead = () => throw stillClosed;
            Assert.Same(stillClosed, await Assert.ThrowsAsync<IOException>(() => reader.ReadAsync(default)));
        }

        Assert.Equal(1, connects);
        AssertReplacementLifetime(original, replacement, expectedReads: 3);
    }

    [Fact]
    public async Task CancellationDuringWorkerReferenceRetainsTheConnectionUntilTheAttemptJoins()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        using var deadline = new CancellationTokenSource();
        var recipe = Create(output, error);
        var original = new UnitConnection(Running(recipe)) { IsClosed = true };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reference = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new UnitConnection(Running(recipe))
        {
            OnReferenceAsync = _ =>
            {
                entered.SetResult();
                return reference.Task;
            }
        };
        using (var reader = new LinuxWorkerProcess.RetainedUnitReader(original, recipe,
            token => token.ThrowIfCancellationRequested(), _ => Task.FromResult<IWorkerUnitConnection>(replacement)))
        {
            var read = reader.ReadAsync(deadline.Token);
            try
            {
                await entered.Task.WaitAsync(TestGuard);
                deadline.Cancel();
                Assert.Equal(deadline.Token, replacement.ReferenceToken);
                Assert.False(read.IsCompleted);
                Assert.Equal(0, replacement.Disposals);
            }
            finally
            {
                deadline.Cancel();
                reference.TrySetCanceled(deadline.Token);
                var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TestGuard));
                Assert.Equal(deadline.Token, cancelled.CancellationToken);
            }

            await Assert.ThrowsAsync<EvidenceAdmissionException>(() => reader.ReadAsync(default));
        }

        AssertReplacementLifetime(original, replacement, expectedReads: 0);
    }

    [Fact]
    public async Task CleanupExpiryWhileReferencingTheReplacementPreventsEvenTheFirstRead()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var (owner, _, stopEnd) = LinuxOwnerDeadlineFixture.Create();
        var now = stopEnd - 1;
        var checkedAt = new List<ulong>();
        var stopped = StoppedWithNoPendingJob(recipe);
        var original = new UnitConnection(stopped) { IsClosed = true };
        var replacement = new UnitConnection(stopped)
        {
            OnReferenceAsync = _ =>
            {
                // The reference succeeds at the instant the original stop reserve expires.
                now = stopEnd;
                return Task.CompletedTask;
            }
        };

        using (var reader = new LinuxWorkerProcess.RetainedUnitReader(original, recipe, _ =>
        {
            checkedAt.Add(now);
            owner.RequireDeadline(now, TimeSpan.FromSeconds(1), allowStopping: true);
        },
            _ => Task.FromResult<IWorkerUnitConnection>(replacement)))
        {
            var expired = await Assert.ThrowsAsync<EvidenceAdmissionException>(() => reader.ReadAsync(default));
            Assert.Equal("ASEVD402", expired.Code);
            Assert.Equal(stopEnd, now);

            // Expiry is checked against the original deadline again, independently of identity failure.
            now++;
            var final = await Assert.ThrowsAsync<EvidenceAdmissionException>(() => reader.ReadAsync(default));
            Assert.Equal("ASEVD402", final.Code);
            Assert.Equal([stopEnd - 1, stopEnd, stopEnd + 1], checkedAt);
        }
        AssertReplacementLifetime(original, replacement, expectedReads: 0);
    }

    [Fact]
    public async Task SamePidWithANewStartTimeBlocksTheFinalReadOnAnAlreadyVerifiedConnection()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var owner = new LinuxProcessSample(new LinuxProcessStat(123, 456, 'S'), default, default,
            "/system.slice/" + recipe.Owner.Value);
        var observed = owner;
        var guard = new LinuxOwnerActivationFailureGuard();
        var stopped = StoppedWithNoPendingJob(recipe);
        var original = new UnitConnection(stopped) { IsClosed = true };
        var replacement = new UnitConnection(stopped);
        using (var reader = new LinuxWorkerProcess.RetainedUnitReader(original, recipe, RequireCleanup,
            _ => Task.FromResult<IWorkerUnitConnection>(replacement)))
        {
            Assert.Same(stopped, await reader.ReadAsync(default));
            observed = owner with { Stat = owner.Stat with { StartTimeTicks = owner.Stat.StartTimeTicks + 1 } };
            var changed = await Assert.ThrowsAsync<EvidenceAdmissionException>(() => reader.ReadAsync(default));
            Assert.Equal("ASEVD402", changed.Code);
            Assert.True(guard.CleanupRejected);

            observed = owner;
            await Assert.ThrowsAsync<EvidenceAdmissionException>(() => reader.ReadAsync(default));
            Assert.Throws<EvidenceAdmissionException>(guard.RequireOpenForWork);
        }
        AssertReplacementLifetime(original, replacement, expectedReads: 1);

        void RequireCleanup(CancellationToken token)
        {
            guard.RequireOpenForCleanup();
            guard.RunRecheck(token, duringCleanup: true, () => LinuxProcessData.RequireSameIdentity(owner, observed));
        }
    }

    [Fact]
    public async Task CancellationDuringLostReadDoesNotStartRecovery()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        using var deadline = new CancellationTokenSource();
        var recipe = Create(output, error);
        var original = new UnitConnection(Running(recipe));
        original.BeforeRead = () =>
        {
            original.IsClosed = true;
            deadline.Cancel();
            deadline.Token.ThrowIfCancellationRequested();
        };
        using var reader = new LinuxWorkerProcess.RetainedUnitReader(original, recipe,
            ct => ct.ThrowIfCancellationRequested(),
            _ => throw new InvalidOperationException("expired cleanup cannot reconnect"));

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(deadline.Token));

        Assert.Equal(deadline.Token, failure.CancellationToken);
        Assert.Equal(1, original.ReadCount);
    }

    [Fact]
    public async Task DefiniteStartRejectionForbidsReferencingAnExistingUnit()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var original = new UnitConnection(Running(recipe))
        {
            IsClosed = true,
            FirstStartFailure = new(EvidenceNativeObservationErrorKind.Unknown, LinuxSystemdStartError.UnitExists),
        };
        using var reader = new LinuxWorkerProcess.RetainedUnitReader(original, recipe, _ => { },
            _ => throw new InvalidOperationException("must not reference an unrelated unit"));
        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => reader.ReadAsync(default));
        Assert.Equal(0, original.ReadCount);
    }

    private static void AssertReplacementLifetime(UnitConnection original, UnitConnection replacement, int expectedReads)
    {
        Assert.Equal(0, original.Disposals);
        Assert.Equal(1, replacement.References);
        Assert.Equal(expectedReads, replacement.ReadCount);
        Assert.Equal(1, replacement.Disposals);
    }

    private sealed class UnitConnection(LinuxUnitProperties facts) : IWorkerUnitConnection
    {
        public bool IsClosed { get; set; }
        public LinuxSystemdStartFailure? FirstStartFailure { get; init; }
        public Action? BeforeRead { get; set; }
        public Func<CancellationToken, Task>? OnReferenceAsync { get; init; }
        public LinuxWorkerUnit? Referenced { get; private set; }
        public LinuxUnitName? Unit { get; private set; }
        public CancellationToken ReferenceToken { get; private set; }
        public CancellationToken ReadToken { get; private set; }
        public int Disposals { get; private set; }
        public int References { get; private set; }
        public int ReadCount { get; private set; }

        public Task ReferenceWorkerAsync(LinuxWorkerUnit recipe, CancellationToken token)
        {
            References++;
            Referenced = recipe;
            ReferenceToken = token;
            return OnReferenceAsync?.Invoke(token) ?? Task.CompletedTask;
        }

        public Task<LinuxUnitProperties> ReadUnitAsync(LinuxUnitName unit, CancellationToken token)
        {
            ReadCount++;
            Unit = unit;
            ReadToken = token;
            BeforeRead?.Invoke();
            return Task.FromResult(facts);
        }

        public void Dispose()
        {
            Disposals++;
            IsClosed = true;
        }
    }
}
