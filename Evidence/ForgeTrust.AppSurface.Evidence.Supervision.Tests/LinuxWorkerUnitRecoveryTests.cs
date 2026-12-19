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
        var stopped = Stopped(Running(recipe)) with { JobId = 0, JobPath = "/" };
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
        Assert.Equal(0, original.Disposals);
        Assert.Equal(4, checks);
        Assert.Equal(1, connects);
        Assert.Equal(1, replacement.References);
        Assert.Equal(2, replacement.ReadCount);
        Assert.Equal(1, replacement.Disposals);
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
        var replacement = new UnitConnection(Running(recipe)) { RejectReference = true };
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
        Assert.Equal(1, replacement.References);
        Assert.Equal(0, replacement.ReadCount);
        Assert.Equal(1, replacement.Disposals);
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

    private sealed class UnitConnection(LinuxUnitProperties facts) : IWorkerUnitConnection
    {
        public bool IsClosed { get; set; }
        public LinuxSystemdStartFailure? FirstStartFailure { get; init; }
        public Action? BeforeRead { get; set; }
        public bool RejectReference { get; init; }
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
            if (RejectReference) throw LinuxSystemdBackend.InvalidControl();
            return Task.CompletedTask;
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
