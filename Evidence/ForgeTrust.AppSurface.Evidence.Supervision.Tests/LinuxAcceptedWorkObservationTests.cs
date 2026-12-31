#if EVIDENCE_PRIVATE_N16
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Exercises the private request with the real ledger and sequence, without claiming a Linux peer.</summary>
public sealed class LinuxAcceptedWorkObservationTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private readonly SupervisionWorkRegistry _ledger = new();
    private readonly LinuxAcceptedWorkObservation _work;
    private readonly SupervisionControlSequence _sequence;

    /// <summary>Uses a fresh committed READY sequence and a fixed in-process STOP callback for each case.</summary>
    public LinuxAcceptedWorkObservationTests()
    {
        _work = new(_ledger);
        _sequence = new(_ledger, async token =>
        {
            await _work.StopAsync(token);
            Assert.Equal(0, _ledger.ActiveWorkloads);
            return new(true, true, true);
        });
        _sequence.CompleteWrite(_sequence.ClaimReady(), true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothSocketOrdersRequireOverlapAndAllHandlersToDrain(bool waitFirst)
    {
        using var deadline = new CancellationTokenSource(Guard);
        var token = deadline.Token;
        using var request = _ledger.BeginControl();
        using var stopping = _ledger.BeginControl();
        using var waiting = _ledger.BeginControl();
        await CompleteOverlapAsync(waitFirst, token);
        _work.CommitResponse(EvidenceControlOperation.Stop);
        _work.CommitResponse(EvidenceControlOperation.AcceptedWork);
        _sequence.CompleteWrite(_sequence.ClaimExit(), true);

        var drain = _ledger.CloseAndJoinControlsAsync(token);
        Assert.True(stopping.Complete());
        Assert.True(waiting.Complete());
        Assert.False(drain.IsCompleted);
        Assert.Throws<EvidenceAdmissionException>(() => _work.Capture(_sequence));
        Assert.True(request.Complete());
        Assert.True(await drain);
        var observation = JsonSerializer.SerializeToElement(_work.Capture(_sequence));
        Assert.True(observation.GetProperty("request_blocked_during_control_overlap").GetBoolean());
        Assert.True(observation.GetProperty("original_body_joined").GetBoolean());
        Assert.Equal(0, observation.GetProperty("active_workloads").GetInt32());
        Assert.Equal(0, observation.GetProperty("active_controls").GetInt32());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DrainedHandlersCannotSubstituteForEitherMissingReply(bool missingStop)
    {
        using var deadline = new CancellationTokenSource(Guard);
        using (_ledger.BeginControl())
        using (_ledger.BeginControl())
        using (_ledger.BeginControl())
        {
            await CompleteOverlapAsync(waitFirst: false, deadline.Token);
            _work.CommitResponse(missingStop ? EvidenceControlOperation.AcceptedWork : EvidenceControlOperation.Stop);
            _sequence.CompleteWrite(_sequence.ClaimExit(), true);
        }
        Assert.True(await _ledger.CloseAndJoinControlsAsync(deadline.Token));
        Assert.True(_ledger.IsSettled);
        Assert.Throws<EvidenceAdmissionException>(() => _work.Capture(_sequence));
    }

    private async Task CompleteOverlapAsync(bool waitFirst, CancellationToken token)
    {
        var body = _work.Begin(token);
        Assert.Throws<EvidenceAdmissionException>(() => { _ = _work.Begin(token); });
        // When WAIT wins, make it wait specifically for STOP. When STOP wins, delay
        // the acceptance commit to model delivery before the server resumes the write.
        if (waitFirst) _work.CommitAcceptance();
        var first = waitFirst ? _work.WaitAsync(_sequence, token) : _sequence.StopAsync(token);
        Assert.False(first.IsCompleted);
        Assert.Equal(!waitFirst, _ledger.IsWorkloadAdmissionClosed);
        Assert.False(body.IsCompleted);
        Assert.Equal(1, _ledger.ActiveWorkloads);
        Assert.Throws<EvidenceAdmissionException>(() => _sequence.ClaimWait());
        var second = waitFirst ? _sequence.StopAsync(token) : _work.WaitAsync(_sequence, token);
        if (!waitFirst)
        {
            Assert.False(second.IsCompleted);
            Assert.False(body.IsCompleted);
            _work.CommitAcceptance();
        }
        await Task.WhenAll(first, second, body).WaitAsync(token);
        var reply = _sequence.ClaimWait();
        Assert.True(reply.Positive);
        _sequence.CompleteWrite(reply, true);
    }

    [Fact]
    public async Task StopWithoutAcceptanceFailsAndReleasesAnEarlyWait()
    {
        var wait = _work.WaitAsync(_sequence, default);
        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => _sequence.StopAsync(default).WaitAsync(Guard));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(Guard));
        Assert.False(_sequence.ClaimWait().Positive);
    }

    [Fact]
    public async Task AbortedAcceptanceCannotLeaveARegistrationOrProduceAnAcknowledgement()
    {
        var body = _work.Begin(default);
        _work.Abort();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => body.WaitAsync(Guard));
        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => _sequence.StopAsync(default).WaitAsync(Guard));
        Assert.Equal(0, _ledger.ActiveWorkloads);
        Assert.False(_sequence.ClaimWait().Positive);
    }

    [Fact]
    public async Task MissingWaitCancelsAndJoinsTheBodyWithoutPositiveAcknowledgement()
    {
        using var cancellation = new CancellationTokenSource();
        var body = _work.Begin(default);
        _work.CommitAcceptance();
        var stop = _sequence.StopAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => stop.WaitAsync(Guard));
        Assert.True(body.IsCanceled);
        Assert.Equal(0, _ledger.ActiveWorkloads);
        Assert.False(_sequence.ClaimWait().Positive);
        Assert.Throws<EvidenceAdmissionException>(() => _work.Capture(_sequence));
    }

    [Fact]
    public async Task MissingRequestHandlerCannotQualifyAsOverlap()
    {
        using var deadline = new CancellationTokenSource(Guard);
        using var stopping = _ledger.BeginControl();
        using var waiting = _ledger.BeginControl();
        var body = _work.Begin(deadline.Token);
        _work.CommitAcceptance();
        var stop = _sequence.StopAsync(deadline.Token);
        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => _work.WaitAsync(_sequence, deadline.Token));
        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => stop);
        Assert.True(body.IsCanceled);
        Assert.False(_sequence.ClaimWait().Positive);
    }

    [Theory]
    [InlineData(true, """{"ok":true}""")]
    [InlineData(false, """{"ok":true,"phase":"accepted"}""")]
    public void WorkerAcknowledgementsCannotSubstituteForOneAnother(bool final, string frame)
    {
        using var data = JsonDocument.Parse(frame);
        EvidenceLinuxWorkerSupervisor.ValidateAcceptedWorkReply(data.RootElement, final);
        Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceLinuxWorkerSupervisor.ValidateAcceptedWorkReply(data.RootElement, !final));
    }

    [Theory]
    [InlineData(true, """{"ok":false}""")]
    [InlineData(false, """{"phase":"accepted","ok":1}""")]
    [InlineData(false, """{"phase":"ready","ok":true}""")]
    [InlineData(false, """{"phase":"accepted","ok":true,"extra":1}""")]
    public void InvalidWorkerAcknowledgementsReject(bool final, string frame)
    {
        using var data = JsonDocument.Parse(frame);
        Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceLinuxWorkerSupervisor.ValidateAcceptedWorkReply(data.RootElement, final));
    }
}
#endif
