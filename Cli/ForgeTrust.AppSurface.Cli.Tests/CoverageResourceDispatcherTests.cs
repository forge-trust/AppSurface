using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageResourceDispatcherTests
{
    [Fact]
    public void U13_CapacityOneKeepsTheSecondDatabaseJobWaitingUntilSettlement()
    {
        using var scenario = new Scenario(4, Capacities(("database", 1)));
        var first = Job(0, 0, ["database"]);
        var second = Job(1, 0, ["database"]);

        scenario.Enqueue(first, second);
        scenario.Start(first);
        Assert.False(scenario.IsGranted(second));
        scenario.Release(first);
        scenario.Start(second);
        scenario.Release(second);

        Assert.Equal(1, scenario.Dispatcher.Peaks["database"]);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void U14_CapacityTwoAdmitsTwoAndRefillsOnTheFirstRelease()
    {
        using var scenario = new Scenario(4, Capacities(("database", 2)));
        var first = Job(0, 0, ["database"]);
        var second = Job(1, 0, ["database"]);
        var third = Job(2, 0, ["database"]);

        scenario.Enqueue(first, second, third);
        scenario.Start(first);
        scenario.Start(second);
        Assert.False(scenario.IsGranted(third));

        scenario.Release(first);
        Assert.True(scenario.IsGranted(third));
        scenario.Start(third);
        scenario.Release(second);
        scenario.Release(third);

        Assert.Equal(2, scenario.Dispatcher.Peaks["database"]);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void U15_UncappedRequirementsDoNotConsumeResourceSlots()
    {
        using var scenario = new Scenario(2, Capacities());
        var first = Job(0, 0, ["database"]);
        var second = Job(1, 0, ["database"]);
        var third = Job(2, 0, ["database"]);

        scenario.Enqueue(first, second, third);
        scenario.Start(first);
        scenario.Start(second);
        scenario.Clock.AdvanceMilliseconds(5);
        Assert.Equal(0, scenario.Timing(third)!.ResourceWaitMs);
        scenario.Release(first);
        scenario.Start(third);
        scenario.Release(second);
        scenario.Release(third);

        Assert.Empty(scenario.Dispatcher.Peaks);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void U16_EmptyCapacityMapStillEnforcesTheSharedProcessLimit()
    {
        using var scenario = new Scenario(2, Capacities());
        var jobs = Enumerable.Range(0, 3).Select(rank => Job(rank, 0, [])).ToArray();

        scenario.Enqueue(jobs);
        scenario.Start(jobs[0]);
        scenario.Start(jobs[1]);
        Assert.False(scenario.IsGranted(jobs[2]));
        scenario.Release(jobs[0]);
        scenario.Start(jobs[2]);
        scenario.Release(jobs[1]);
        scenario.Release(jobs[2]);

        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void UnsharedJobsBypassOnlyTheSharedProcessLimit()
    {
        using var scenario = new Scenario(1, Capacities(("database", 1)));
        var shared = Job(0, 0, []);
        var waitingShared = Job(1, 0, []);
        var database = Job(2, 0, ["database"], hostLimit: 1, shared: false);
        var sibling = Job(2, 1, [], hostLimit: 1, shared: false);
        var otherDatabase = Job(3, 0, ["database"], shared: false);

        scenario.Enqueue(shared, waitingShared, database, sibling, otherDatabase);
        scenario.Start(shared);
        scenario.Start(database);
        Assert.False(scenario.IsGranted(waitingShared));
        Assert.False(scenario.IsGranted(sibling));
        Assert.False(scenario.IsGranted(otherDatabase));

        scenario.Release(database);
        scenario.Start(sibling);
        scenario.Start(otherDatabase);
        Assert.False(scenario.IsGranted(waitingShared));

        scenario.Release(shared);
        scenario.Start(waitingShared);
        scenario.Release(waitingShared);
        scenario.Release(sibling);
        scenario.Release(otherDatabase);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void U17_RepeatedAndCaseVariantRequirementsReserveOneSlot()
    {
        using var scenario = new Scenario(2, Capacities(("database", 1)));
        var job = Job(0, 0, ["database", "DATABASE", "database"]);

        scenario.Enqueue(job);
        scenario.Start(job);
        Assert.Equal(1, scenario.Dispatcher.Peaks["database"]);
        scenario.Release(job);

        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void U18_CompoundAdmissionNeverKeepsAPartialReservation()
    {
        using var scenario = new Scenario(4, Capacities(("database", 1), ("browser", 1)));
        var databaseHolder = Job(0, 0, ["database"]);
        var browserHolder = Job(1, 0, ["browser"]);
        scenario.Enqueue(databaseHolder, browserHolder);
        scenario.Start(databaseHolder);
        scenario.Start(browserHolder);

        var compound = Job(2, 0, ["database", "browser"]);
        var browserOnly = Job(3, 0, ["browser"]);
        scenario.Enqueue(compound, browserOnly);
        scenario.Clock.AdvanceMilliseconds(2);
        scenario.Release(databaseHolder);

        Assert.False(scenario.IsGranted(compound));
        Assert.False(scenario.IsGranted(browserOnly));
        Assert.Equal(1, scenario.Dispatcher.Peaks["database"]);
        Assert.Equal(1, scenario.Dispatcher.Peaks["browser"]);

        scenario.Release(browserHolder);
        Assert.True(scenario.IsGranted(compound));
        Assert.False(scenario.IsGranted(browserOnly));
        scenario.Start(compound);
        scenario.Release(compound);
        scenario.Start(browserOnly);
        scenario.Release(browserOnly);

        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void U19_MultipleBlockersAccumulateWaitOnceAndReleaseNoPartialDemand()
    {
        using var scenario = new Scenario(4, Capacities(("database", 1), ("browser", 1)));
        var databaseHolder = Job(0, 0, ["database"]);
        var browserHolder = Job(1, 0, ["browser"]);
        var compound = Job(2, 0, ["database", "browser"]);
        scenario.Enqueue(databaseHolder, browserHolder);
        scenario.Start(databaseHolder);
        scenario.Start(browserHolder);
        scenario.Enqueue(compound);

        scenario.Clock.AdvanceMilliseconds(3);
        scenario.Release(databaseHolder);
        scenario.Clock.AdvanceMilliseconds(3);
        var waiting = scenario.Timing(compound)!;
        Assert.Equal(6, waiting.ResourceWaitMs);
        Assert.Equal(["browser", "database"], waiting.BlockingResources);
        Assert.False(scenario.IsGranted(compound));

        scenario.Release(browserHolder);
        scenario.Start(compound);
        scenario.Release(compound);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void U20_InputRankIsPreservedAmongEligibleJobsWhileAnEarlierRankWaits()
    {
        using var scenario = new Scenario(2, Capacities(("database", 1)));
        var holder = Job(9, 0, ["database"]);
        scenario.Enqueue(holder);
        scenario.Start(holder);

        var blockedEarlier = Job(0, 0, ["database"]);
        var eligibleFirst = Job(1, 0, []);
        var eligibleSecond = Job(2, 0, []);
        scenario.Enqueue(eligibleSecond, eligibleFirst, blockedEarlier);
        Assert.True(scenario.IsGranted(eligibleFirst));
        Assert.False(scenario.IsGranted(eligibleSecond));
        Assert.False(scenario.IsGranted(blockedEarlier));
        scenario.Start(eligibleFirst);

        scenario.Release(eligibleFirst);
        Assert.True(scenario.IsGranted(eligibleSecond));
        Assert.False(scenario.IsGranted(blockedEarlier));
        scenario.Start(eligibleSecond);

        scenario.Release(holder);
        scenario.Start(blockedEarlier);
        scenario.Release(blockedEarlier);
        scenario.Release(eligibleSecond);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void U21_PreplannedLongestFirstRankIsUsedForEligibleCommands()
    {
        using var scenario = new Scenario(1, Capacities());
        var longest = Job(0, 0, []);
        var measuredShorter = Job(1, 0, []);
        var unmeasured = Job(2, 0, []);

        scenario.Enqueue(unmeasured, measuredShorter, longest);
        Assert.True(scenario.IsGranted(longest));
        Assert.False(scenario.IsGranted(measuredShorter));
        Assert.False(scenario.IsGranted(unmeasured));
        scenario.Start(longest);

        scenario.Release(longest);
        Assert.True(scenario.IsGranted(measuredShorter));
        Assert.False(scenario.IsGranted(unmeasured));
        scenario.Start(measuredShorter);

        scenario.Release(measuredShorter);
        Assert.True(scenario.IsGranted(unmeasured));
        scenario.Start(unmeasured);
        scenario.Release(unmeasured);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void U22_PriorityRankPassesAnEarlierBlockedResourceWaiter()
    {
        using var scenario = new Scenario(3, Capacities(("database", 1)));
        var holder = Job(9, 0, ["database"]);
        scenario.Enqueue(holder);
        scenario.Start(holder);

        var priority = Job(0, 0, ["database"]);
        var ordinaryFirst = Job(1, 0, []);
        var ordinarySecond = Job(2, 0, []);
        var competing = Job(3, 0, ["database"]);
        scenario.Enqueue(competing, ordinarySecond, ordinaryFirst, priority);
        scenario.Start(ordinaryFirst);
        scenario.Start(ordinarySecond);
        Assert.False(scenario.IsGranted(priority));

        scenario.Release(holder);
        Assert.True(scenario.IsGranted(priority));
        Assert.False(scenario.IsGranted(competing));
        scenario.Start(priority);
        scenario.Release(ordinaryFirst);
        Assert.Equal([holder, ordinaryFirst, ordinarySecond, priority], scenario.StartedJobs);

        scenario.Release(priority);
        scenario.Start(competing);
        scenario.Release(competing);
        scenario.Release(ordinarySecond);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void U23_HostRankAndStableEnqueueTiesPreservePlannedSiblingOrder()
    {
        using var scenario = new Scenario(1, Capacities(("database", 1)));
        var named = Job(0, 1, [], hostLimit: 2);
        var defaultHost = Job(0, 0, [], hostLimit: 2);
        scenario.Enqueue(named, defaultHost);

        scenario.Start(defaultHost);
        Assert.False(scenario.IsGranted(named));
        scenario.Release(defaultHost);
        scenario.Start(named);
        scenario.Release(named);

        var tieA = Job(1, 0, []);
        var tieB = Job(1, 0, []);
        scenario.Enqueue(tieA, tieB);
        scenario.Start(tieA);
        Assert.False(scenario.IsGranted(tieB));
        scenario.Release(tieA);
        scenario.Start(tieB);
        scenario.Release(tieB);

        string[] shared = ["database"];
        var equalValueA = Job(2, 0, shared);
        var equalValueB = Job(2, 0, shared);
        Assert.Equal(equalValueA, equalValueB);
        Assert.NotSame(equalValueA, equalValueB);
        scenario.Enqueue(equalValueA, equalValueB);
        scenario.Start(equalValueA);
        Assert.Null(scenario.Dispatcher.Snapshot(Job(2, 0, shared)));
        scenario.Release(equalValueA);
        scenario.Start(equalValueB);
        scenario.Release(equalValueB);

        scenario.AssertMatchesOracle();
        Assert.Equal(6, scenario.StartedJobs.Count);
    }

    [Fact]
    public void U24_ReleasesRefillTheFiniteBacklogWithoutLeakedReservations()
    {
        using var scenario = new Scenario(4, Capacities(("database", 2)));
        var holderA = Job(0, 0, ["database"]);
        var holderB = Job(1, 0, ["database"]);
        var waiterA = Job(2, 0, ["database"]);
        var independentA = Job(3, 0, []);
        var waiterB = Job(4, 0, ["database"]);
        var independentB = Job(5, 0, []);

        scenario.Enqueue(holderA, holderB, waiterA, independentA, waiterB, independentB);
        scenario.Start(holderA);
        scenario.Start(holderB);
        scenario.Start(independentA);
        scenario.Start(independentB);
        Assert.False(scenario.IsGranted(waiterA));
        Assert.False(scenario.IsGranted(waiterB));

        scenario.Release(holderA);
        scenario.Start(waiterA);
        scenario.Release(holderB);
        scenario.Start(waiterB);
        scenario.Release(independentA);
        scenario.Release(independentB);
        scenario.Release(waiterA);
        scenario.Release(waiterB);

        Assert.Equal(2, scenario.Dispatcher.Peaks["database"]);
        scenario.AssertMatchesOracle();
        Assert.Empty(scenario.Oracle.ActiveJobs);
    }

    [Fact]
    public void I02_SiblingTraceLetsIndependentHostRunAndLeavesOnlyAHostWaitAfterDatabaseRelease()
    {
        using var scenario = new Scenario(4, Capacities(("database", 2), ("browser", 1)));
        var externalDatabase = Job(0, 0, ["database"]);
        scenario.Enqueue(externalDatabase);
        scenario.Start(externalDatabase);

        var independent = Job(1, 0, [], hostLimit: 2);
        var databaseHost = Job(1, 1, ["database"], hostLimit: 2);
        var compoundHost = Job(1, 2, ["database", "browser"], hostLimit: 2);
        scenario.Enqueue(independent, databaseHost, compoundHost);
        scenario.Start(independent);
        scenario.Start(databaseHost);
        Assert.False(scenario.IsGranted(compoundHost));

        scenario.Clock.AdvanceMilliseconds(4);
        scenario.Release(externalDatabase);
        Assert.False(scenario.IsGranted(compoundHost));
        Assert.Equal(4, scenario.Timing(compoundHost)!.ResourceWaitMs);
        scenario.Clock.AdvanceMilliseconds(3);
        Assert.Equal(4, scenario.Timing(compoundHost)!.ResourceWaitMs);
        Assert.Equal(["database"], scenario.Timing(compoundHost)!.BlockingResources);

        scenario.Release(independent);
        Assert.True(scenario.IsGranted(compoundHost));
        scenario.Start(compoundHost);
        scenario.Release(databaseHost);
        scenario.Release(compoundHost);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void I03_SixProjectTraceFillsWorkersAndRefillsInResourceRankOrder()
    {
        using var scenario = new Scenario(4, Capacities(("database", 2), ("browser", 1)));
        var a = Job(0, 0, ["database"]);
        var b = Job(1, 0, ["database"]);
        var c = Job(2, 0, ["database"]);
        var d = Job(3, 0, ["database", "browser"]);
        var e = Job(4, 0, []);
        var f = Job(5, 0, []);

        scenario.Enqueue(a, b, c, d, e, f);
        scenario.Start(a);
        scenario.Start(b);
        scenario.Start(e);
        scenario.Start(f);
        Assert.False(scenario.IsGranted(c));
        Assert.False(scenario.IsGranted(d));

        scenario.Release(a);
        Assert.True(scenario.IsGranted(c));
        Assert.False(scenario.IsGranted(d));
        scenario.Start(c);
        scenario.Release(b);
        Assert.True(scenario.IsGranted(d));
        scenario.Start(d);

        scenario.Release(c);
        scenario.Release(d);
        scenario.Release(e);
        scenario.Release(f);
        Assert.Equal(2, scenario.Dispatcher.Peaks["database"]);
        Assert.Equal(1, scenario.Dispatcher.Peaks["browser"]);
        scenario.AssertMatchesOracle();
        Assert.Empty(scenario.Oracle.ActiveJobs);
    }

    [Fact]
    public void I18_OverlappingResourceWaitsCountOnceAndStopDuringAHostOnlyWait()
    {
        using var scenario = new Scenario(4, Capacities(("database", 1), ("browser", 1)));
        var hostHolder = Job(0, 0, [], hostLimit: 1);
        var databaseHolder = Job(1, 0, ["database"]);
        scenario.Enqueue(hostHolder, databaseHolder);
        scenario.Start(hostHolder);
        scenario.Start(databaseHolder);

        var compound = Job(0, 1, ["database", "browser"], hostLimit: 1);
        scenario.Enqueue(compound);
        scenario.Clock.AdvanceMilliseconds(3);
        var browserHolder = Job(2, 0, ["browser"]);
        scenario.Enqueue(browserHolder);
        scenario.Start(browserHolder);

        scenario.Clock.AdvanceMilliseconds(2);
        scenario.Release(databaseHolder);
        scenario.Clock.AdvanceMilliseconds(3);
        scenario.Release(browserHolder);
        Assert.False(scenario.IsGranted(compound));
        scenario.Clock.AdvanceMilliseconds(2);
        Assert.Equal(8, scenario.Timing(compound)!.ResourceWaitMs);
        Assert.Equal(["browser", "database"], scenario.Timing(compound)!.BlockingResources);

        scenario.Release(hostHolder);
        Assert.True(scenario.IsGranted(compound));
        scenario.Start(compound);
        scenario.Release(compound);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void I11_PendingCancellationKeepsElapsedResourceWaitAndCancelsLaterEnqueues()
    {
        using var cancellation = new CancellationTokenSource();
        using var scenario = new Scenario(2, Capacities(("database", 1)), cancellation.Token);
        var running = Job(0, 0, ["database"]);
        var pending = Job(1, 0, ["database"]);
        var laterJob = Job(2, 0, []);
        scenario.Enqueue(running, pending);
        scenario.Start(running);
        scenario.Clock.AdvanceMilliseconds(5);
        cancellation.Cancel();
        scenario.Oracle.Close();
        scenario.AssertMatchesOracle();

        Assert.True(scenario.IsCanceled(pending));
        Assert.Equal(5, scenario.Timing(pending)!.ResourceWaitMs);
        Assert.Equal(["database"], scenario.Timing(pending)!.BlockingResources);
        scenario.Enqueue(laterJob);
        Assert.True(scenario.IsCanceled(laterJob));
        scenario.Release(running);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void I11_CloseBetweenGrantAndStartRevokesExactlyOnce()
    {
        using var scenario = new Scenario(1, Capacities(("database", 1)));
        var granted = Job(0, 0, ["database"]);
        var waiting = Job(1, 0, ["database"]);
        scenario.Enqueue(granted, waiting);
        var grant = scenario.Grant(granted);
        var callbacks = 0;

        scenario.Close();
        Assert.ThrowsAny<OperationCanceledException>(() => grant.Start(() => ++callbacks));
        grant.Dispose();
        grant.Dispose();

        Assert.Equal(0, callbacks);
        Assert.True(scenario.IsCanceled(waiting));
        Assert.Null(scenario.Timing(granted)!.LaunchOrdinal);
        Assert.Null(scenario.Timing(granted)!.StartMs);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void I12_RunningCancellationKeepsItsGrantUntilSettlementAndPreventsRefill()
    {
        using var cancellation = new CancellationTokenSource();
        using var scenario = new Scenario(1, Capacities(("database", 1)), cancellation.Token);
        var running = Job(0, 0, ["database"]);
        var waiting = Job(1, 0, ["database"]);
        scenario.Enqueue(running, waiting);
        scenario.Start(running);

        cancellation.Cancel();
        scenario.Oracle.Close();
        scenario.AssertMatchesOracle();
        Assert.True(scenario.IsCanceled(waiting));
        Assert.Null(scenario.Timing(running)!.FinishMs);
        scenario.Release(running);

        Assert.True(scenario.IsCanceled(waiting));
        Assert.NotNull(scenario.Timing(running)!.FinishMs);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public async Task I12_StartChecksCanceledTokenEvenWhileItsRegisteredCloseCallbackIsBlocked()
    {
        using var cancellation = new CancellationTokenSource();
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        var sync = new object();
        using var dispatcher = new CoverageResourceDispatcher(
            1, Capacities(("database", 1)), TimeProvider.System, TimeProvider.System.GetTimestamp(), cancellation.Token, sync);
        var job = Job(0, 0, ["database"]);
        using var grant = await dispatcher.Enqueue([job])[0].WaitAsync(TimeSpan.FromSeconds(5));
        using var delayedCallback = cancellation.Token.Register(() =>
        {
            callbackEntered.Set();
            releaseCallback.Wait();
        });
        var cancelTask = Task.Run(cancellation.Cancel);
        var callbackCount = 0;
        try
        {
            Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(5)));
            lock (sync)
            {
                Assert.ThrowsAny<OperationCanceledException>(() => grant.Start(() => ++callbackCount));
            }
        }
        finally
        {
            releaseCallback.Set();
            await cancelTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(0, callbackCount);
        Assert.Null(dispatcher.Snapshot(job)!.LaunchOrdinal);
    }

    [Fact]
    public void SynchronousLaunchFailureClosesAdmissionWithoutRecordingAStart()
    {
        using var scenario = new Scenario(1, Capacities(("database", 1)));
        var failing = Job(0, 0, ["database"]);
        var pending = Job(1, 0, ["database"]);
        scenario.Enqueue(failing, pending);
        var grant = scenario.Grant(failing);

        var error = Assert.Throws<InvalidOperationException>(
            () => grant.Start<bool>(() => throw new InvalidOperationException("spawn failed before process creation")));
        scenario.Oracle.Close();
        grant.Dispose();

        Assert.Equal("spawn failed before process creation", error.Message);
        Assert.True(scenario.IsCanceled(pending));
        Assert.Null(scenario.Timing(failing)!.LaunchOrdinal);
        Assert.Null(scenario.Timing(failing)!.StartMs);
        Assert.Null(scenario.Timing(failing)!.FinishMs);
        scenario.AssertMatchesOracle();
    }

    [Fact]
    public void PassiveLaunchFailureDoesNotCancelAnUnrestrictedSibling()
    {
        using var dispatcher = new CoverageResourceDispatcher(2, Capacities(), new ManualClock(), 0, CancellationToken.None);
        var first = Job(0, 0, []);
        using var observed = dispatcher.Observe(first);
        Assert.Throws<IOException>(() => observed.Start<int>(() => throw new IOException("spawn failed")));
        Assert.Null(dispatcher.Snapshot(first)!.StartMs);
        var second = Job(1, 0, []);
        using var sibling = dispatcher.Observe(second);
        Assert.True(sibling.Start(() => true));
        Assert.Equal(1, dispatcher.Snapshot(second)!.LaunchOrdinal);
    }

    [Fact]
    public async Task ObserveIsImmediateUncountedAndStillRecordsGuardedStartAndFinish()
    {
        using var dispatcher = new CoverageResourceDispatcher(
            1, Capacities(), new ManualClock(), 0, CancellationToken.None);
        var job = Job(0, 0, ["uncapped"]);
        var unseen = Job(0, 0, ["uncapped"]);
        Assert.Null(dispatcher.Snapshot(unseen));
        using var grant = dispatcher.Observe(job);

        var handle = grant.Start(() => Task.FromResult(42));

        Assert.Equal(42, await handle);
        Assert.Equal(1, dispatcher.Snapshot(job)!.LaunchOrdinal);
        Assert.Equal(0, dispatcher.Snapshot(job)!.ResourceWaitMs);
        grant.Dispose();
        grant.Dispose();
        Assert.NotNull(dispatcher.Snapshot(job)!.FinishMs);
        Assert.Empty(dispatcher.Peaks);
    }

    [Fact]
    public void ValidationRejectsMalformedBatchesWithoutPartiallyAdmittingThem()
    {
        using var dispatcher = new CoverageResourceDispatcher(
            2, Capacities(("database", 1)), TimeProvider.System, TimeProvider.System.GetTimestamp(), CancellationToken.None);
        Assert.Throws<ArgumentNullException>(() => dispatcher.Enqueue(null!));
        Assert.Empty(dispatcher.Enqueue([]));
        Assert.Throws<ArgumentException>(() => dispatcher.Enqueue([null!]));
        Assert.Throws<ArgumentOutOfRangeException>(() => dispatcher.Enqueue([Job(-1, 0, [])]));
        Assert.Throws<ArgumentOutOfRangeException>(() => dispatcher.Enqueue([Job(0, -1, [])]));
        Assert.Throws<ArgumentOutOfRangeException>(() => dispatcher.Enqueue([Job(0, 0, [], hostLimit: 0)]));
        Assert.Throws<ArgumentException>(() => dispatcher.Enqueue([Job(0, 0, [""])]));

        var sameObject = Job(0, 0, []);
        Assert.Throws<ArgumentException>(() => dispatcher.Enqueue([sameObject, sameObject]));
        var valid = Job(1, 0, []);
        var returned = dispatcher.Enqueue([valid]);
        Assert.True(returned[0].IsCompletedSuccessfully);
        Assert.Throws<ArgumentException>(() => dispatcher.Enqueue([valid]));
        dispatcher.Close();
        dispatcher.Close();
        Assert.True(dispatcher.Enqueue([Job(2, 0, [])])[0].IsCanceled);
    }

    [Fact]
    public void ConstructorRejectsInvalidRunAndResourceBudgets()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoverageResourceDispatcher(
            0, Capacities(), TimeProvider.System, 0, CancellationToken.None));
        Assert.Throws<ArgumentNullException>(() => new CoverageResourceDispatcher(
            1, null!, TimeProvider.System, 0, CancellationToken.None));
        Assert.Throws<ArgumentNullException>(() => new CoverageResourceDispatcher(
            1, Capacities(), null!, 0, CancellationToken.None));
        Assert.Throws<ArgumentException>(() => new CoverageResourceDispatcher(
            1, Capacities(("", 1)), TimeProvider.System, 0, CancellationToken.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoverageResourceDispatcher(
            1, Capacities(("database", 0)), TimeProvider.System, 0, CancellationToken.None));
        Assert.Throws<ArgumentException>(() => new CoverageResourceDispatcher(
            1, new Dictionary<string, int> { ["database"] = 1, ["DATABASE"] = 2 },
            TimeProvider.System, 0, CancellationToken.None));

        using var alreadyCanceled = new CancellationTokenSource();
        alreadyCanceled.Cancel();
        using var dispatcher = new CoverageResourceDispatcher(
            1, Capacities(), TimeProvider.System, 0, alreadyCanceled.Token);
        Assert.True(dispatcher.Enqueue([Job(0, 0, [])])[0].IsCanceled);
    }

    private static CoverageResourceJob Job(
        int projectRank, int hostRank, IReadOnlyList<string> resources, int hostLimit = 8, bool shared = true) =>
        new(projectRank, hostRank, hostLimit, shared, resources);

    private static IReadOnlyDictionary<string, int> Capacities(params (string Id, int Limit)[] entries) =>
        entries.ToDictionary(entry => entry.Id, entry => entry.Limit, StringComparer.OrdinalIgnoreCase);

    private sealed class Scenario : IDisposable
    {
        private readonly Dictionary<CoverageResourceJob, Task<CoverageResourceGrant>> _tasks =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CoverageResourceJob, TaskCompletionSource> _running =
            new(ReferenceEqualityComparer.Instance);

        internal Scenario(int parallelism, IReadOnlyDictionary<string, int> capacities, CancellationToken cancellationToken = default)
        {
            Clock = new ManualClock();
            Dispatcher = new CoverageResourceDispatcher(parallelism, capacities, Clock, Clock.GetTimestamp(), cancellationToken);
            Oracle = new AdmissionOracle(parallelism, capacities, Clock);
        }

        internal ManualClock Clock { get; }
        internal CoverageResourceDispatcher Dispatcher { get; }
        internal AdmissionOracle Oracle { get; }
        internal List<CoverageResourceJob> StartedJobs { get; } = [];

        internal void Enqueue(params CoverageResourceJob[] jobs) => Enqueue((IReadOnlyList<CoverageResourceJob>)jobs);

        internal void Enqueue(IReadOnlyList<CoverageResourceJob> jobs)
        {
            Oracle.Enqueue(jobs);
            var tasks = Dispatcher.Enqueue(jobs);
            for (var index = 0; index < jobs.Count; index++)
            {
                _tasks.Add(jobs[index], tasks[index]);
            }

            AssertMatchesOracle();
        }

        internal bool IsGranted(CoverageResourceJob job) => _tasks[job].IsCompletedSuccessfully;

        internal bool IsCanceled(CoverageResourceJob job) => _tasks[job].IsCanceled;

        internal CoverageResourceGrant Grant(CoverageResourceJob job)
        {
            Assert.True(IsGranted(job));
            return _tasks[job].GetAwaiter().GetResult();
        }

        internal Task Start(CoverageResourceJob job)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var grant = Grant(job);
            var handle = grant.Start(() =>
            {
                StartedJobs.Add(job);
                return completion.Task;
            });
            Assert.Same(completion.Task, handle);
            Oracle.Start(job);
            _running.Add(job, completion);
            AssertMatchesOracle();
            return handle;
        }

        internal void Release(CoverageResourceJob job)
        {
            if (_running.Remove(job, out var completion))
            {
                completion.TrySetResult();
                completion.Task.GetAwaiter().GetResult();
            }

            Grant(job).Dispose();
            Oracle.Release(job);
            AssertMatchesOracle();
        }

        internal void Close()
        {
            Dispatcher.Close();
            Oracle.Close();
            AssertMatchesOracle();
        }

        internal CoverageResourceTiming? Timing(CoverageResourceJob job) => Dispatcher.Snapshot(job);

        internal void AssertMatchesOracle()
        {
            foreach (var pair in _tasks)
            {
                if (Oracle.IsCanceled(pair.Key))
                {
                    Assert.True(pair.Value.IsCanceled, "The reference model canceled a command the dispatcher left open.");
                }
                else if (Oracle.IsGranted(pair.Key))
                {
                    Assert.True(pair.Value.IsCompletedSuccessfully, "The reference model granted a command the dispatcher left queued.");
                }
                else
                {
                    Assert.False(pair.Value.IsCompleted, "The dispatcher admitted a command the reference model left waiting.");
                }

                var expected = Oracle.Snapshot(pair.Key);
                var actual = Dispatcher.Snapshot(pair.Key);
                if (expected is null)
                {
                    Assert.Null(actual);
                    continue;
                }

                Assert.NotNull(actual);
                Assert.Equal(expected.ResourceWaitMs, actual.ResourceWaitMs);
                Assert.Equal(expected.BlockingResources, actual.BlockingResources);
                Assert.Equal(expected.LaunchOrdinal, actual.LaunchOrdinal);
                Assert.Equal(expected.StartMs, actual.StartMs);
                Assert.Equal(expected.FinishMs, actual.FinishMs);
            }
        }

        public void Dispose()
        {
            Dispatcher.Dispose();
            foreach (var completion in _running.Values)
            {
                completion.TrySetCanceled();
            }
        }
    }

    /// <summary>Small independent model that recomputes every occupancy count from outstanding job identities.</summary>
    private sealed class AdmissionOracle
    {
        private readonly int _parallelism;
        private readonly IReadOnlyDictionary<string, int> _capacities;
        private readonly ManualClock _clock;
        private readonly List<CoverageResourceJob> _pending = [];
        private readonly HashSet<CoverageResourceJob> _active = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<CoverageResourceJob> _granted = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<CoverageResourceJob> _canceled = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<CoverageResourceJob> _started = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CoverageResourceJob, WaitState> _states = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CoverageResourceJob, long> _order = new(ReferenceEqualityComparer.Instance);
        private long _nextOrder;
        private long _launchOrdinal;
        private bool _closed;

        internal AdmissionOracle(int parallelism, IReadOnlyDictionary<string, int> capacities, ManualClock clock)
        {
            _parallelism = parallelism;
            _capacities = capacities;
            _clock = clock;
        }

        internal IReadOnlyCollection<CoverageResourceJob> ActiveJobs => _active;

        internal void Enqueue(IReadOnlyList<CoverageResourceJob> jobs)
        {
            if (_closed)
            {
                _canceled.UnionWith(jobs);
                return;
            }

            AccountWaiters();
            foreach (var job in jobs)
            {
                _order.Add(job, _nextOrder++);
                _states.Add(job, new WaitState(job, _clock.Milliseconds));
                _pending.Add(job);
            }

            DrainReadyJobs();
        }

        internal void Start(CoverageResourceJob job)
        {
            Assert.Contains(job, _active);
            Assert.True(_started.Add(job));
            var state = _states[job];
            state.LaunchOrdinal = ++_launchOrdinal;
            state.StartMs = _clock.Milliseconds;
        }

        internal void Release(CoverageResourceJob job)
        {
            AccountWaiters();
            if (_started.Remove(job))
            {
                _states[job].FinishMs = _clock.Milliseconds;
            }

            Assert.True(_active.Remove(job));
            if (!_closed)
            {
                DrainReadyJobs();
            }
        }

        internal void Close()
        {
            if (_closed)
            {
                return;
            }

            AccountWaiters();
            _closed = true;
            _canceled.UnionWith(_pending);
            _pending.Clear();
            foreach (var job in _active.ToArray())
            {
                if (!_started.Contains(job))
                {
                    _active.Remove(job);
                }
            }
        }

        internal bool IsGranted(CoverageResourceJob job) => _granted.Contains(job);

        internal bool IsCanceled(CoverageResourceJob job) => _canceled.Contains(job);

        internal CoverageResourceTiming? Snapshot(CoverageResourceJob job)
        {
            if (!_states.TryGetValue(job, out var state))
            {
                return null;
            }

            var wait = state.ResourceWaitMilliseconds;
            var blockers = new HashSet<string>(state.BlockingResources, StringComparer.Ordinal);
            if (_pending.Contains(job, ReferenceEqualityComparer.Instance))
            {
                var saturated = BlockingResources(job);
                if (saturated.Count > 0)
                {
                    wait = checked(wait + _clock.Milliseconds - state.LastAccountedMilliseconds);
                    blockers.UnionWith(saturated);
                }
            }

            return new CoverageResourceTiming(
                state.LaunchOrdinal,
                state.StartMs,
                state.FinishMs,
                wait,
                Array.AsReadOnly(blockers.Order(StringComparer.Ordinal).ToArray()));
        }

        private void DrainReadyJobs()
        {
            _pending.Sort((left, right) =>
            {
                var project = left.ProjectRank.CompareTo(right.ProjectRank);
                if (project != 0)
                {
                    return project;
                }

                var host = left.HostRank.CompareTo(right.HostRank);
                return host != 0 ? host : _order[left].CompareTo(_order[right]);
            });

            var index = 0;
            while (index < _pending.Count)
            {
                var job = _pending[index];
                if (!FitsCurrentOutstandingSet(job))
                {
                    index++;
                    continue;
                }

                _pending.RemoveAt(index);
                _active.Add(job);
                _granted.Add(job);
                _states[job].ResourceWaitMilliseconds = ResourceWaitSoFar(_states[job]);
            }
        }

        private bool FitsCurrentOutstandingSet(CoverageResourceJob job)
        {
            if (job.Shared && _active.Count(active => active.Shared) >= _parallelism)
            {
                return false;
            }

            if (_active.Count(active => active.ProjectRank == job.ProjectRank) >= job.HostLimit)
            {
                return false;
            }

            foreach (var id in job.Resources.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!_capacities.TryGetValue(id, out var limit))
                {
                    continue;
                }

                var uses = _active.Count(active => active.Resources.Contains(id, StringComparer.OrdinalIgnoreCase));
                if (uses >= limit)
                {
                    return false;
                }
            }

            return true;
        }

        private void AccountWaiters()
        {
            foreach (var job in _pending)
            {
                var state = _states[job];
                var blockedBy = BlockingResources(job);
                if (blockedBy.Count > 0)
                {
                    state.ResourceWaitMilliseconds = checked(
                        state.ResourceWaitMilliseconds + _clock.Milliseconds - state.LastAccountedMilliseconds);
                    state.BlockingResources.UnionWith(blockedBy);
                }

                state.LastAccountedMilliseconds = _clock.Milliseconds;
            }
        }

        private HashSet<string> BlockingResources(CoverageResourceJob job)
        {
            var blocked = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in job.Resources.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!_capacities.TryGetValue(id, out var limit))
                {
                    continue;
                }

                var uses = _active.Count(active => active.Resources.Contains(id, StringComparer.OrdinalIgnoreCase));
                if (uses >= limit)
                {
                    blocked.Add(_capacities.Keys.First(key => string.Equals(key, id, StringComparison.OrdinalIgnoreCase)));
                }
            }

            return blocked;
        }

        private long ResourceWaitSoFar(WaitState state) => state.ResourceWaitMilliseconds;

        private sealed class WaitState(CoverageResourceJob job, long readyMilliseconds)
        {
            internal CoverageResourceJob Job { get; } = job;
            internal long LastAccountedMilliseconds { get; set; } = readyMilliseconds;
            internal long ResourceWaitMilliseconds { get; set; }
            internal HashSet<string> BlockingResources { get; } = new(StringComparer.Ordinal);
            internal long? LaunchOrdinal { get; set; }
            internal long? StartMs { get; set; }
            internal long? FinishMs { get; set; }
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal long Milliseconds => _ticks / TimeSpan.TicksPerMillisecond;
        internal void AdvanceMilliseconds(long milliseconds) => _ticks = checked(_ticks + milliseconds * TimeSpan.TicksPerMillisecond);
    }

    [Fact]
    public void ObserveRejectsDuplicateJobsAndRevokesPassiveGrantsAfterClose()
    {
        using var dispatcher = new CoverageResourceDispatcher(
            1, Capacities(("database", 1)), TimeProvider.System, TimeProvider.System.GetTimestamp(), CancellationToken.None);
        var job = Job(0, 0, ["database"]);
        using var observed = dispatcher.Observe(job);

        Assert.Throws<ArgumentException>(() => dispatcher.Observe(job));
        dispatcher.Close();

        var closedJob = Job(1, 0, ["database"]);
        using var revoked = dispatcher.Observe(closedJob);
        var starts = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => revoked.Start(() => ++starts));

        Assert.Equal(0, starts);
        Assert.Equal(0, dispatcher.Snapshot(job)!.ResourceWaitMs);
        Assert.Null(dispatcher.Snapshot(job)!.LaunchOrdinal);
        Assert.Null(dispatcher.Snapshot(job)!.FinishMs);
        Assert.Null(dispatcher.Snapshot(closedJob));
        Assert.Equal(0, dispatcher.Peaks["database"]);
    }

    [Fact]
    public void GrantStartRejectsDisposedAndRepeatedStartTransitions()
    {
        using var dispatcher = new CoverageResourceDispatcher(
            1, Capacities(), TimeProvider.System, TimeProvider.System.GetTimestamp(), CancellationToken.None);
        var calls = 0;
        using var disposed = dispatcher.Observe(Job(0, 0, []));
        disposed.Dispose();

        Assert.Throws<InvalidOperationException>(() => disposed.Start(() => ++calls));
        Assert.Equal(0, calls);

        var startedJob = Job(1, 0, []);
        using var started = dispatcher.Observe(startedJob);
        Assert.Equal(1, started.Start(() => ++calls));
        Assert.Throws<InvalidOperationException>(() => started.Start(() => ++calls));
        started.Dispose();

        Assert.Equal(1, calls);
        Assert.Equal(1, dispatcher.Snapshot(startedJob)!.LaunchOrdinal);
        Assert.NotNull(dispatcher.Snapshot(startedJob)!.FinishMs);
    }

    [Fact]
    public async Task ObserverDisposalClosesAdmissionBeforeItsCancellationCallbackRuns()
    {
        using var cancellation = new CancellationTokenSource();
        using var dispatcher = new CoverageResourceDispatcher(
            1, Capacities(("database", 1)), TimeProvider.System, TimeProvider.System.GetTimestamp(), cancellation.Token);
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        var job = Job(0, 0, ["database"]);
        using var observed = dispatcher.Observe(job);
        using var delayedCallback = cancellation.Token.Register(() =>
        {
            callbackEntered.Set();
            releaseCallback.Wait();
        });
        var cancellationTask = Task.Run(cancellation.Cancel);
        var starts = 0;

        try
        {
            Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(5)));
            observed.Dispose();

            var canceledJob = Job(1, 0, ["database"]);
            using var revoked = dispatcher.Observe(canceledJob);
            Assert.ThrowsAny<OperationCanceledException>(() => revoked.Start(() => ++starts));
            Assert.Null(dispatcher.Snapshot(canceledJob));
            Assert.Null(dispatcher.Snapshot(job)!.LaunchOrdinal);
            Assert.Equal(0, dispatcher.Peaks["database"]);
        }
        finally
        {
            releaseCallback.Set();
            await cancellationTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(0, starts);
    }

}
