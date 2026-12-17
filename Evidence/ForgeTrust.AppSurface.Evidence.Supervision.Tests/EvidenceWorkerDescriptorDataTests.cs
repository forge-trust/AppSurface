using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Pure descriptor/ready metadata controls; no test authenticates a process, FD, socket or admission.</summary>
public sealed class EvidenceWorkerDescriptorDataTests
{
    private static readonly Guid Generation = Guid.Parse("4523b7bf-72a3-4fc7-a367-86857556e574");
    private static readonly LinuxRunAccountSnapshot Accounts = new(65010, 65011, 65012, 65013, 65014);
    private static readonly LinuxWorkspaceLayout Layout = LinuxWorkspaceLayout.Create(Generation, Accounts);
    private static readonly EvidenceLinuxArtifactIdentity OutputIdentity = new(0, 27, 83, Accounts.WorkerUid, Accounts.WorkerGid);
    private static readonly string EntryHash = new('a', 64);
    private static readonly string PolicyHash = new('b', 64);

    [Theory]
    [InlineData(1)]
    [InlineData(3600000)]
    public void WorkerPreparationParsesTheOriginalBoundedAllowance(int milliseconds)
    {
        using var preparation = JsonDocument.Parse(JsonSerializer.Serialize(
            new { ok = true, phase = "pre-admission", remaining_job_ms = milliseconds }));
        using var admission = JsonDocument.Parse("""{"ok":true,"phase":"admission-start"}""");

        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds),
            EvidenceLinuxWorkerSupervisor.ParseWorkerPreparationAllowance(preparation.RootElement));
        EvidenceLinuxWorkerSupervisor.ValidateWorkerAdmissionStart(admission.RootElement);
    }

    [Theory]
    [InlineData("""{"ok":true,"phase":"pre-admission"}""")]
    [InlineData("""{"ok":true,"phase":"pre-admission","remaining_job_ms":0}""")]
    [InlineData("""{"ok":true,"phase":"pre-admission","remaining_job_ms":3600001}""")]
    [InlineData("""{"ok":true,"phase":"pre-admission","remaining_job_ms":1.5}""")]
    [InlineData("""{"ok":true,"phase":"pre-admission","remaining_job_ms":"30"}""")]
    [InlineData("""{"ok":true,"phase":1,"remaining_job_ms":30}""")]
    [InlineData("""{"ok":false,"phase":"pre-admission","remaining_job_ms":30}""")]
    [InlineData("""{"ok":true,"phase":"admission-start","remaining_job_ms":30}""")]
    public void WorkerPreparationRejectsInvalidAllowanceAnnouncements(string frame)
    {
        using var document = JsonDocument.Parse(frame);
        var rejection = Assert.Throws<EvidenceAdmissionException>(
            () => EvidenceLinuxWorkerSupervisor.ParseWorkerPreparationAllowance(document.RootElement));
        Assert.Equal("ASEVD402", rejection.Code);
    }

    [Theory]
    [InlineData("""{"ok":false,"phase":"admission-start"}""")]
    [InlineData("""{"ok":true,"phase":3}""")]
    [InlineData("""{"ok":true,"phase":"pre-admission"}""")]
    [InlineData("""{"ok":true,"phase":"admission-start","remaining_job_ms":30}""")]
    public void WorkerAdmissionStartRejectsUnexpectedOrExtendedFrames(string frame)
    {
        using var document = JsonDocument.Parse(frame);
        var rejection = Assert.Throws<EvidenceAdmissionException>(
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerAdmissionStart(document.RootElement));
        Assert.Equal("ASEVD402", rejection.Code);
    }

    [Fact]
    public void WorkerPreparationCompletionSpendsTheOriginalAllowanceAndPreservesCancellation()
    {
        var original = TimeSpan.FromSeconds(10);
        var elapsed = TimeSpan.FromSeconds(6);
        Assert.Equal(TimeSpan.FromSeconds(4),
            EvidenceLinuxWorkerSupervisor.WorkerPreparationRemaining(original, elapsed));
        EvidenceLinuxWorkerSupervisor.ValidateWorkerPreparationCompletion(CancellationToken.None, original, elapsed);
        EvidenceLinuxWorkerSupervisor.ValidateWorkerPreparationCompletion(CancellationToken.None, null, elapsed);
        Assert.Throws<EvidenceAdmissionException>(
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerPreparationCompletion(CancellationToken.None, original, original));

        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var cancellation = Assert.Throws<OperationCanceledException>(
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerPreparationCompletion(caller.Token, original, original));
        Assert.Equal(caller.Token, cancellation.CancellationToken);
    }

    [Fact]
    public void FinalReadyAllowanceUsesTheTighterElapsedPreparationCapAndPreservesLegacyAllowance()
    {
        var original = TimeSpan.FromSeconds(10);
        var clock = new BudgetClock();

        // The broker's four-second fresh remainder already reflects the six seconds of preparation.
        var preparationBound = EvidenceLinuxWorkerSupervisor.BoundWorkerReadyAllowance(
            TimeSpan.FromSeconds(4), original, clock, handshakeStarted: 10, finalReadySampledAt: 16);
        Assert.Equal(TimeSpan.FromSeconds(4), preparationBound.Allowance);
        Assert.Equal(16, preparationBound.SampledAt);
        Assert.Equal(TimeSpan.FromSeconds(3), EvidenceLinuxWorkerSupervisor.WorkerPreparationRemaining(
            preparationBound.Allowance, TimeSpan.FromSeconds(1)));

        // An extra second of response transit spends the original cap even if the fresh value remains four seconds.
        var delayed = EvidenceLinuxWorkerSupervisor.BoundWorkerReadyAllowance(
            TimeSpan.FromSeconds(4), original, clock, handshakeStarted: 10, finalReadySampledAt: 17);
        Assert.Equal(TimeSpan.FromSeconds(3), delayed.Allowance);
        Assert.Equal(17, delayed.SampledAt);

        var tighter = EvidenceLinuxWorkerSupervisor.BoundWorkerReadyAllowance(
            TimeSpan.FromSeconds(2), original, clock, handshakeStarted: 10, finalReadySampledAt: 16);
        Assert.Equal(TimeSpan.FromSeconds(2), tighter.Allowance);
        Assert.Equal(16, tighter.SampledAt);

        var legacy = EvidenceLinuxWorkerSupervisor.BoundWorkerReadyAllowance(
            TimeSpan.FromSeconds(4), null, clock, handshakeStarted: 10, finalReadySampledAt: 17);
        Assert.Equal(TimeSpan.FromSeconds(4), legacy.Allowance);
        Assert.Equal(10, legacy.SampledAt);

        var expired = Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceLinuxWorkerSupervisor.BoundWorkerReadyAllowance(
                TimeSpan.FromSeconds(4), original, clock, handshakeStarted: 10, finalReadySampledAt: 20));
        Assert.Equal("ASEVD402", expired.Code);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(TimeSpan.TicksPerHour + 1)]
    public void FinalReadyRejectsInvalidFreshAllowancesEvenWithoutAPreparationCap(long ticks)
    {
        var fresh = TimeSpan.FromTicks(ticks);
        foreach (var original in new TimeSpan?[] { null, TimeSpan.FromSeconds(10) })
        {
            var clock = new BudgetClock();
            var failure = Assert.Throws<EvidenceAdmissionException>(() =>
                EvidenceLinuxWorkerSupervisor.BoundWorkerReadyAllowance(fresh, original, clock, 10, 11));
            Assert.Equal("ASEVD402", failure.Code);
        }
    }

    [Fact]
    public void PhasedAllowanceCannotOutliveTheBrokerAfterDelayedAnnouncementsAndResponseTransit()
    {
        var clock = new BudgetClock();
        const long deadline = 20;
        for (var announced = 10; announced <= 12; announced++)
        {
            var preparation = TimeSpan.FromSeconds(deadline - announced);
            for (var received = 16; received <= 17; received++)
            {
                var bound = EvidenceLinuxWorkerSupervisor.BoundWorkerReadyAllowance(
                    TimeSpan.FromSeconds(deadline - 16), preparation, clock, handshakeStarted: 10, received);
                Assert.True(bound.Allowance <= clock.GetElapsedTime(bound.SampledAt, deadline));
                Assert.Equal(TimeSpan.FromSeconds(deadline - announced - (received - 10)), bound.Allowance);
            }
        }
    }

    [Fact]
    public void ProtectedWorkerBudgetPreservesBothStagesAndTheCleanupAndCollectionReserves()
    {
        var descriptor = ParseDescriptor(MakeDescriptorFields());
        var clock = new BudgetClock { Seconds = 111 };
        var budget = EvidenceObservationWorkerExecution.CreateProtectedWorkBudget(descriptor, clock,
            jobStartedAt: 100, originalAllowance: TimeSpan.FromSeconds(731));
        Assert.Equal(TimeSpan.FromSeconds(720), budget.JobRemaining);

        Assert.True(budget.TryBeginNextStage(default, out var admission));
        Assert.Equal(TimeSpan.FromSeconds(30), budget.CurrentStageRemaining);
        clock.Seconds += 30;
        Assert.True(budget.CompleteCurrentStage(admission));
        Assert.True(budget.TryBeginNextStage(default, out var allocation));
        Assert.Equal(TimeSpan.FromSeconds(30), budget.CurrentStageRemaining);
        clock.Seconds += 30;
        Assert.True(budget.CompleteCurrentStage(allocation));
        Assert.False(budget.TryBeginNextStage(default, out _));

        Assert.True(budget.TryAbandonStagesAndBeginCleanup(stageClosed: true));
        Assert.Equal(TimeSpan.FromSeconds(600), budget.CleanupRemaining);
        Assert.Equal(TimeSpan.FromSeconds(30), budget.StoppingAllowance);
        clock.Seconds += 599;
        Assert.True(budget.CompleteCleanup());
        Assert.True(budget.TryBeginCollection());
        Assert.Equal(TimeSpan.FromSeconds(60), budget.CollectionRemaining);
    }

    [Fact]
    public void ProtectedWorkerBudgetChargesInputResolutionTimeAgainstTheOriginalAllowance()
    {
        var descriptor = ParseDescriptor(MakeDescriptorFields());
        var clock = new BudgetClock { Seconds = 112 };

        var rejection = Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceObservationWorkerExecution.CreateProtectedWorkBudget(descriptor, clock,
                jobStartedAt: 100, originalAllowance: TimeSpan.FromSeconds(731)));

        Assert.Equal("ASEVD421", rejection.Code);
    }

    [Fact]
    public void WorkerPreparationRemainingRejectsInvalidBoundsAndAcceptsTheLargestLiveAllowance()
    {
        var maximum = TimeSpan.FromHours(1);
        Assert.Equal(maximum, EvidenceLinuxWorkerSupervisor.WorkerPreparationRemaining(maximum, TimeSpan.Zero));

        foreach (var (allowance, elapsed) in new[]
        {
            (TimeSpan.Zero, TimeSpan.Zero),
            (maximum + TimeSpan.FromTicks(1), TimeSpan.Zero),
            (TimeSpan.FromSeconds(1), TimeSpan.FromTicks(-1)),
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)),
        })
        {
            var rejection = Assert.Throws<EvidenceAdmissionException>(
                () => EvidenceLinuxWorkerSupervisor.WorkerPreparationRemaining(allowance, elapsed));
            Assert.Equal("ASEVD402", rejection.Code);
        }
    }

    [Fact]
    public void WorkerDescriptorParserReturnsBoundedImmutableData()
    {
        var fields = MakeDescriptorFields();
        var descriptor = ParseDescriptor(fields);

        Assert.Equal("evidence-worker-linux-v1", descriptor.Schema);
        Assert.Equal("csharp/4523b7bf72a34fc7a36786857556e574", descriptor.RunId);
        Assert.Equal(123, descriptor.WorkerPid);
        Assert.Equal(456, descriptor.BrokerPid);
        Assert.Equal(Accounts.SubjectUid, descriptor.SubjectUid);
        Assert.Equal(Accounts.SubjectGid, descriptor.SubjectGid);
        Assert.Equal("/opt/runtime/dotnet", descriptor.DotnetPath);
        Assert.Equal(Layout.RawResultsRoot, descriptor.TestOutputRoot);
        Assert.Equal("/opt/tool/policy.json", descriptor.PolicyFile);
        Assert.Equal("/run/appsurface-evidence-4523b7bf72a34fc7a36786857556e574/worker/broker/control.sock", descriptor.SocketPath);
        Assert.Equal(EntryHash, descriptor.EntrySha256);
        Assert.Equal(new string('a', 40), descriptor.BaseRevision);
        Assert.Equal(new string('b', 40), descriptor.SubjectRevision);
        Assert.Equal("workflow/ref", descriptor.WorkflowIdentity);
        Assert.Equal(new[] { "src/Item.cs" }, descriptor.Paths);
        Assert.Equal("profile-1", Assert.Single(descriptor.ObservationProfileIds));
        Assert.Empty(descriptor.ObservationProducerIds);
        Assert.Equal(30, descriptor.AdmissionSeconds);
        Assert.Equal(120, descriptor.StartSeconds);
        Assert.Equal(60, descriptor.CollectionSeconds);
        Assert.Equal(600, descriptor.CleanupSeconds);
        Assert.Equal(30, descriptor.StoppingSeconds);

        var paths = Assert.IsAssignableFrom<IList<string>>(descriptor.Paths);
        Assert.Throws<NotSupportedException>(() => paths[0] = "changed");
    }

    [Fact]
    public void WorkerDescriptorParserRejectsUnknownMissingAndDuplicateFieldsWithoutEchoingInput()
    {
        var unknown = MakeDescriptorFields();
        unknown["unexpected"] = "private-canary";
        RejectDescriptor(unknown);

        var missing = MakeDescriptorFields();
        missing.Remove("policy_file");
        RejectDescriptor(missing);

        var validBytes = Make().DescriptorBytes;
        var duplicate = Encoding.UTF8.GetString(validBytes);
        duplicate = duplicate[..^1] + ",\"schema\":\"evidence-worker-linux-v1\"}";
        var duplicateError = Assert.Throws<EvidenceAdmissionException>(() => ParseDescriptor(duplicate));
        Assert.Equal("ASEVD402", duplicateError.Code);
        Assert.Null(duplicateError.InnerException);
        Assert.DoesNotContain("private-canary", duplicateError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("schema", "unsupported")]
    [InlineData("run_id", "bad-run")]
    [InlineData("unit", "not-a-service")]
    [InlineData("cgroup", "/system.slice/other.service")]
    [InlineData("provider", "other-provider")]
    [InlineData("platform", "linux-arm64")]
    [InlineData("mode", "execution")]
    [InlineData("proof_digest", "not-empty")]
    [InlineData("output_slot", "../output")]
    [InlineData("entry_sha256", "private-canary")]
    [InlineData("job_deadline_utc", "not-a-date")]
    public void WorkerDescriptorParserRejectsMalformedIdentityAndBoundedFields(string name, string value)
    {
        var fields = MakeDescriptorFields();
        fields[name] = JsonValue.Create(value);
        RejectDescriptor(fields);
    }

    [Theory]
    [InlineData("worker_uid", "0")]
    [InlineData("worker_gid", "0")]
    [InlineData("subject_uid", "65010")]
    [InlineData("subject_gid", "65011")]
    [InlineData("worker_uid", "-1")]
    [InlineData("worker_uid", "\"65010\"")]
    [InlineData("job_deadline_utc", "123")]
    [InlineData("observation_profile_ids", "{}")]
    [InlineData("base_revision", "\" \"")]
    [InlineData("paths", "[\"src/./Item.cs\"]")]
    [InlineData("paths", "[\"src//Item.cs\"]")]
    [InlineData("worker_pid", "0")]
    [InlineData("worker_pid", "1.5")]
    [InlineData("admission_seconds", "31")]
    [InlineData("start_seconds", "121")]
    [InlineData("collection_seconds", "61")]
    [InlineData("cleanup_seconds", "601")]
    [InlineData("stopping_seconds", "31")]
    [InlineData("base_revision", "\"\\u0001\"")]
    [InlineData("tool_root", "\"relative\"")]
    [InlineData("tool_root", "\"/opt/tool/../outside\"")]
    [InlineData("socket_path", "\"/run/appsurface\\\\control.sock\"")]
    [InlineData("observation_profile_ids", "[\"bad id\"]")]
    [InlineData("paths", "[\"src/../secret.cs\"]")]
    [InlineData("policy_sha256", "\"dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddg\"")]
    public void WorkerDescriptorParserRejectsInvalidScalarAndListGrammar(string name, string json)
    {
        var facts = MakeDescriptorFields();
        facts[name] = JsonNode.Parse(json);

        RejectDescriptor(facts);
    }

    [Theory]
    [InlineData("\"83\"")]
    [InlineData("-1")]
    [InlineData("18446744073709551616")]
    public void WorkerDescriptorParserRequiresAnUnsignedParentInode(string json) =>
        RejectMutatedDescriptor(facts => facts["output_parent_identity"]!.AsObject()["inode"] = JsonNode.Parse(json));

    [Fact]
    public void WorkerDescriptorParserRejectsArrayBoundsDuplicatesAndOversizedUtf8Items()
    {
        RejectMutatedDescriptor(facts => facts["observation_profile_ids"] = JsonSerializer.SerializeToNode(
            Enumerable.Range(0, 33).Select(index => $"profile-{index}").ToArray()));
        RejectMutatedDescriptor(facts => facts["observation_profile_ids"] = JsonSerializer.SerializeToNode(
            new[] { "profile-1", "profile-1" }));
        RejectMutatedDescriptor(facts => facts["paths"] = JsonSerializer.SerializeToNode(
            new[] { new string('值', 1400) }));
        RejectMutatedDescriptor(facts => facts["paths"] = JsonSerializer.SerializeToNode(
            Enumerable.Range(0, 4097).Select(index => $"p{index:x3}").ToArray()));
        var accepted = MakeDescriptorFields();
        accepted["paths"] = JsonSerializer.SerializeToNode(
            Enumerable.Range(0, 4096).Select(index => $"p{index:x3}").ToArray());
        Assert.Equal(4096, ParseDescriptor(accepted).Paths.Count);
        RejectMutatedDescriptor(facts => facts["paths"] = JsonSerializer.SerializeToNode(
            new[] { "src/Item.cs", "src/Item.cs" }));
        RejectMutatedDescriptor(facts => facts["tool_root"] = "/" + new string('值', 1400));
        RejectMutatedDescriptor(facts => facts["base_revision"] = new string('a', 257));
    }

    [Fact]
    public void WorkerDescriptorParserRejectsOverlappingRootsAndWrongOutputIdentity()
    {
        RejectMutatedDescriptor(facts =>
        {
            var subjectRoot = facts["subject_root"]!.GetValue<string>();
            facts["tool_root"] = subjectRoot;
            facts["policy_file"] = subjectRoot + "/policy.json";
        });
        RejectMutatedDescriptor(facts =>
        {
            var outputParent = facts["output_parent"]!.GetValue<string>();
            facts["tool_root"] = outputParent + "/tool";
            facts["policy_file"] = outputParent + "/tool/policy.json";
        });
        RejectMutatedDescriptor(facts => facts["subject_root"] = facts["output_parent"]!.DeepClone());
        RejectMutatedDescriptor(facts => facts["solution"] = "/work/subject/App.sln");
        RejectMutatedDescriptor(facts =>
        {
            var controlRoot = facts["descriptor_path"]!.GetValue<string>();
            controlRoot = controlRoot[..controlRoot.LastIndexOf('/')];
            facts["tool_root"] = controlRoot;
            facts["policy_file"] = controlRoot + "/policy.json";
        });
        RejectMutatedDescriptor(facts => facts["output_parent_identity"]!.AsObject()["inode"] = 0);
        RejectMutatedDescriptor(facts => facts["output_parent_identity"]!.AsObject()["gid"] = 65013);
        RejectMutatedDescriptor(facts =>
        {
            var toolRoot = facts["tool_root"]!.GetValue<string>();
            facts["descriptor_path"] = toolRoot + "/worker-control.json";
            facts["socket_path"] = toolRoot + "/broker/control.sock";
            facts["policy_file"] = toolRoot + "/policy.json";
        });
    }

    [Fact]
    public void WorkerDescriptorParserRejectsCrossFieldAndPathConflicts()
    {
        var fields = MakeDescriptorFields();
        fields["subject_root"] = fields["tool_root"]?.DeepClone();
        RejectDescriptor(fields);

        fields = MakeDescriptorFields();
        fields["policy_file"] = "/outside/policy.json";
        RejectDescriptor(fields);

        fields = MakeDescriptorFields();
        fields["diff_file"] = "/opt/tool/changes.diff";
        RejectDescriptor(fields);

        fields = MakeDescriptorFields();
        fields["diff_sha256"] = new string('c', 64);
        RejectDescriptor(fields);

        fields = MakeDescriptorFields();
        fields["diff_file"] = "/opt/tool-other/changes.diff";
        fields["diff_sha256"] = new string('c', 64);
        RejectDescriptor(fields);

        fields = MakeDescriptorFields();
        fields["socket_path"] = "/run/other/broker/control.sock";
        RejectDescriptor(fields);

        fields = MakeDescriptorFields();
        fields["output_parent_identity"]!["uid"] = 65012;
        RejectDescriptor(fields);
    }

    [Fact]
    public void WorkerDescriptorParserAcceptsPairedDiffMetadataAndCopiesItsLists()
    {
        var fields = MakeDescriptorFields();
        fields["diff_file"] = "/opt/tool/changes.diff";
        fields["diff_sha256"] = new string('c', 64);
        fields["paths"] = new JsonArray("src/Item.cs", "docs/Readme.md");
        fields["observation_profile_ids"] = new JsonArray("profile._-1");
        var descriptor = ParseDescriptor(fields);

        Assert.Equal("/opt/tool/changes.diff", descriptor.DiffFile);
        Assert.Equal(new string('c', 64), descriptor.DiffSha256);
        Assert.Equal(new[] { "src/Item.cs", "docs/Readme.md" }, descriptor.Paths);
        Assert.Equal("profile._-1", Assert.Single(descriptor.ObservationProfileIds));
    }

    [Theory]
    [InlineData("{\"ok\":true,\"descriptor\":{},\"job_remaining_seconds\":0}")]
    [InlineData("{\"ok\":true,\"descriptor\":{},\"job_remaining_seconds\":3601}")]
    [InlineData("{\"ok\":true,\"descriptor\":[],\"job_remaining_seconds\":1}")]
    [InlineData("{\"ok\":false,\"descriptor\":{},\"job_remaining_seconds\":1}")]
    [InlineData("{\"ok\":true,\"descriptor\":{},\"job_remaining_seconds\":\"1\"}")]
    [InlineData("{\"ok\":true,\"descriptor\":{},\"job_remaining_seconds\":1e999}")]
    public void WorkerReadyAllowanceRejectsInvalidOrExtendedWrappers(string frame)
    {
        using var document = JsonDocument.Parse(frame);
        var rejection = Assert.Throws<EvidenceAdmissionException>(
            () => EvidenceLinuxWorkerSupervisor.ParseWorkerRemainingAllowance(document.RootElement));
        Assert.Equal("ASEVD402", rejection.Code);
    }

    [Fact]
    public void WorkerReadyAllowanceAcceptsBothPositiveBoundaries()
    {
        foreach (var seconds in new[] { 0.001, 3600d })
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                ok = true,
                descriptor = new { schema = "data-only" },
                job_remaining_seconds = seconds,
            }));
            Assert.Equal(TimeSpan.FromSeconds(seconds),
                EvidenceLinuxWorkerSupervisor.ParseWorkerRemainingAllowance(document.RootElement));
        }
    }

    [Fact]
    public void WorkerRuntimeBindingRequiresEveryObservedIdentityAndAnUnexpiredDeadline()
    {
        var fields = MakeDescriptorFields();
        fields["job_deadline_utc"] = DateTimeOffset.UtcNow.AddMinutes(5).ToString("O");
        var descriptor = ParseDescriptor(fields);
        var now = DateTimeOffset.UtcNow;

        EvidenceLinuxWorkerSupervisor.ValidateWorkerRuntimeBinding(
            descriptor, descriptor.SocketPath, descriptor.BrokerPid, descriptor.WorkerPid,
            descriptor.WorkerUid, descriptor.WorkerGid, now);

        var rejectedBindings = new Action[]
        {
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerRuntimeBinding(descriptor, "/wrong/socket", descriptor.BrokerPid,
                descriptor.WorkerPid, descriptor.WorkerUid, descriptor.WorkerGid, now),
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerRuntimeBinding(descriptor, descriptor.SocketPath, 0,
                descriptor.WorkerPid, descriptor.WorkerUid, descriptor.WorkerGid, now),
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerRuntimeBinding(descriptor, descriptor.SocketPath, descriptor.BrokerPid + 1,
                descriptor.WorkerPid, descriptor.WorkerUid, descriptor.WorkerGid, now),
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerRuntimeBinding(descriptor, descriptor.SocketPath, descriptor.BrokerPid,
                descriptor.WorkerPid + 1, descriptor.WorkerUid, descriptor.WorkerGid, now),
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerRuntimeBinding(descriptor, descriptor.SocketPath, descriptor.BrokerPid,
                descriptor.WorkerPid, 0, descriptor.WorkerGid, now),
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerRuntimeBinding(descriptor, descriptor.SocketPath, descriptor.BrokerPid,
                descriptor.WorkerPid, descriptor.WorkerUid + 1, descriptor.WorkerGid, now),
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerRuntimeBinding(descriptor, descriptor.SocketPath, descriptor.BrokerPid,
                descriptor.WorkerPid, descriptor.WorkerUid, 0, now),
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerRuntimeBinding(descriptor, descriptor.SocketPath, descriptor.BrokerPid,
                descriptor.WorkerPid, descriptor.WorkerUid, descriptor.WorkerGid + 1, now),
            () => EvidenceLinuxWorkerSupervisor.ValidateWorkerRuntimeBinding(descriptor, descriptor.SocketPath, descriptor.BrokerPid,
                descriptor.WorkerPid, descriptor.WorkerUid, descriptor.WorkerGid, descriptor.JobDeadlineUtc),
        };

        foreach (var reject in rejectedBindings)
        {
            var rejection = Assert.Throws<EvidenceAdmissionException>(reject);
            Assert.Equal("ASEVD402", rejection.Code);
        }
    }

    [Fact]
    public void WorkerHandshakeFailureNormalizationPreservesOnlyTheSelectedAdmissionCode()
    {
        var expected = new EvidenceAdmissionException("ASEVD402", "fixed channel failure");
        Assert.Same(expected, EvidenceLinuxWorkerSupervisor.NormalizeWorkerHandshakeFailure(expected));

        var normalized = EvidenceLinuxWorkerSupervisor.NormalizeWorkerHandshakeFailure(
            new EvidenceAdmissionException("ASEVD410", "private-canary"));
        Assert.Equal("ASEVD402", normalized.Code);
        Assert.Null(normalized.InnerException);
        Assert.DoesNotContain("private-canary", normalized.Message, StringComparison.Ordinal);
        Assert.Equal("ASEVD402", EvidenceLinuxWorkerSupervisor.NormalizeWorkerHandshakeFailure(
            new IOException("private-canary")).Code);
    }

    [Fact]
    public void CompleteV1ShapeAndReadyWrapperPreserveTheSameDescriptorWithoutAuthorityFields()
    {
        var data = Make();
        using var descriptor = JsonDocument.Parse(data.DescriptorBytes);
        using var ready = JsonDocument.Parse(data.ReadyBytes);
        var value = descriptor.RootElement;
        Assert.Equal(41, value.EnumerateObject().Count());
        Assert.Equal(new[] { "ok", "descriptor", "job_remaining_seconds" },
            ready.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.True(ready.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(value.GetRawText(), ready.RootElement.GetProperty("descriptor").GetRawText());
        Assert.Equal("evidence-worker-linux-v1", value.GetProperty("schema").GetString());
        Assert.Equal("csharp/4523b7bf72a34fc7a36786857556e574", value.GetProperty("run_id").GetString());
        Assert.Equal("appsurface-evidence-worker-4523b7bf72a34fc7a36786857556e574.service", value.GetProperty("unit").GetString());
        Assert.Equal("/system.slice/" + value.GetProperty("unit").GetString(), value.GetProperty("cgroup").GetString());
        Assert.Equal("observation", value.GetProperty("mode").GetString());
        Assert.Equal("github-actions", value.GetProperty("provider").GetString());
        Assert.Equal("linux-x64", value.GetProperty("platform").GetString());
        Assert.Equal("", value.GetProperty("proof_digest").GetString());
        Assert.Equal(Layout.DescriptorPath, value.GetProperty("descriptor_path").GetString());
        Assert.Equal(Layout.ControlSocket, value.GetProperty("socket_path").GetString());
        Assert.Equal(Layout.OutputParent, value.GetProperty("output_parent").GetString());
        Assert.Equal("evidence", value.GetProperty("output_slot").GetString());
        Assert.Equal(Layout.RawResultsRoot, value.GetProperty("test_output_root").GetString());
        Assert.Equal("/opt/runtime/dotnet", value.GetProperty("dotnet_path").GetString());
        Assert.Equal(83ul, value.GetProperty("output_parent_identity").GetProperty("inode").GetUInt64());
        Assert.Equal(65010u, value.GetProperty("output_parent_identity").GetProperty("uid").GetUInt32());
        foreach (var name in new[] { "diff_file", "diff_sha256", "solution" })
            Assert.Equal(JsonValueKind.Null, value.GetProperty(name).ValueKind);
        Assert.False(value.TryGetProperty("application", out _));
        Assert.False(value.TryGetProperty("argv", out _));
        Assert.False(value.TryGetProperty("environment", out _));
    }

    [Fact]
    public void OptionalBindingsAndImmutableListsAreCopiedIntoWireData()
    {
        var input = Valid();
        var paths = new[] { "src/値.cs" };
        input["paths"] = paths;
        input["diff_file"] = "/opt/tool/changes.diff";
        input["diff_sha256"] = new string('c', 64);
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(input);
        var request = EvidenceSupervisorRequest.Parse(requestBytes);
        paths[0] = "changed";
        Array.Fill(requestBytes, (byte)0);
        var data = Make(request);
        using var document = JsonDocument.Parse(data.DescriptorBytes);
        var value = document.RootElement;
        Assert.Equal("src/値.cs", Assert.Single(value.GetProperty("paths").EnumerateArray()).GetString());
        Assert.Equal("profile-1", Assert.Single(value.GetProperty("observation_profile_ids").EnumerateArray()).GetString());
        Assert.Empty(value.GetProperty("observation_producer_ids").EnumerateArray());
        Assert.Equal("/opt/tool/changes.diff", value.GetProperty("diff_file").GetString());
        Assert.Equal(new string('c', 64), value.GetProperty("diff_sha256").GetString());
        Assert.Equal(JsonValueKind.Null, value.GetProperty("solution").ValueKind);
    }

    [Fact]
    public void EmptyObservationDescriptorRejectsProducerSelectionAndSolutionDispatch()
    {
        var input = Valid();
        input["observation_producer_ids"] = new[] { "producer-1" };
        Reject(() => Make(Parse(input)));

        input = Valid();
        input["solution"] = "/work/subject/App.sln";
        Reject(() => Make(Parse(input)));
    }

    [Fact]
    public void ReturnedByteArraysNeverExposeTheRetainedDescriptorOrWrapper()
    {
        var data = Make();
        var descriptor = data.DescriptorBytes;
        var ready = data.ReadyBytes;
        var originalDescriptor = descriptor.ToArray();
        var originalReady = ready.ToArray();
        Array.Fill(descriptor, (byte)0); Array.Fill(ready, (byte)0);
        Assert.Equal(originalDescriptor, data.DescriptorBytes);
        Assert.Equal(originalReady, data.ReadyBytes);
        Assert.NotSame(data.DescriptorBytes, data.DescriptorBytes);
        Assert.NotSame(data.ReadyBytes, data.ReadyBytes);
        Assert.Equal(originalDescriptor.Length, data.DescriptorLength);
        Assert.Equal(originalReady.Length, data.ReadyLength);
    }

    [Theory]
    [InlineData(0, 456)]
    [InlineData(-1, 456)]
    [InlineData(123, 0)]
    [InlineData(123, -1)]
    [InlineData(123, 123)]
    public void InvalidOrAliasedProcessNumbersRejectAsData(int worker, int broker) =>
        Reject(() => Make(workerPid: worker, brokerPid: broker));

    [Fact]
    public void PositivePidBoundariesAreOnlyDataAndNeverCheckTheOperatingSystem()
    {
        var data = Make(workerPid: 1, brokerPid: int.MaxValue);
        using var document = JsonDocument.Parse(data.DescriptorBytes);
        Assert.Equal(1, document.RootElement.GetProperty("worker_pid").GetInt32());
        Assert.Equal(int.MaxValue, document.RootElement.GetProperty("broker_pid").GetInt32());
    }

    [Fact]
    public void DescriptorRoundTripsNumericAndLowercaseHexDigestBoundaries()
    {
        var hash = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));
        using var document = JsonDocument.Parse(Make(entry: hash, policy: hash).DescriptorBytes);
        var descriptor = EvidenceLinuxWorkerSupervisor.ParseWorkerDescriptor(document.RootElement);
        Assert.Equal(hash, descriptor.EntrySha256);
        Assert.Equal(hash, descriptor.PolicySha256);
        Reject(() => Make(entry: "/" + hash[1..]));
    }

    [Fact]
    public void DescriptorMapsEveryDeadlineFieldToItsMatchingProperty()
    {
        var jobDeadline = new DateTimeOffset(2034, 6, 7, 8, 9, 10, TimeSpan.Zero);
        var fields = MakeDescriptorFields();
        fields["job_deadline_utc"] = "2034-06-07T08:09:10.0000000Z";
        fields["admission_seconds"] = 17;
        fields["start_seconds"] = 67;
        fields["collection_seconds"] = 53;
        fields["cleanup_seconds"] = 499;
        fields["stopping_seconds"] = 19;

        var descriptor = ParseDescriptor(fields);

        Assert.Equal(jobDeadline, descriptor.JobDeadlineUtc);
        Assert.Equal(17, descriptor.AdmissionSeconds);
        Assert.Equal(67, descriptor.StartSeconds);
        Assert.Equal(53, descriptor.CollectionSeconds);
        Assert.Equal(499, descriptor.CleanupSeconds);
        Assert.Equal(19, descriptor.StoppingSeconds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("private-canary")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaag")]
    public void BothDigestSpellingsRejectInvalidNeighborsWithoutEcho(string hash)
    {
        Reject(() => Make(entry: hash));
        Reject(() => Make(policy: hash));
    }

    [Fact]
    public void NullInputsAndEmptyGenerationRejectBeforeSerialization()
    {
        var request = Parse(Valid());
        Reject(() => EvidenceWorkerDescriptorData.Create(null!, Generation, 123, 456, Accounts, Layout,
            OutputIdentity, EntryHash, PolicyHash, TimeSpan.FromSeconds(60)));
        Reject(() => EvidenceWorkerDescriptorData.Create(request, Generation, 123, 456, null!, Layout,
            OutputIdentity, EntryHash, PolicyHash, TimeSpan.FromSeconds(60)));
        Reject(() => EvidenceWorkerDescriptorData.Create(request, Generation, 123, 456, Accounts, null!,
            OutputIdentity, EntryHash, PolicyHash, TimeSpan.FromSeconds(60)));
        Reject(() => Make(generation: Guid.Empty));
        Reject(() => EvidenceWorkerDescriptorData.Create(request, Generation, 123, 456, Accounts, Layout,
            OutputIdentity, null!, PolicyHash, TimeSpan.FromSeconds(60)));
        Reject(() => EvidenceWorkerDescriptorData.Create(request, Generation, 123, 456, Accounts, Layout,
            OutputIdentity, EntryHash, null!, TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void GenerationAndAllAccountRolesMustMatchTheSelectedLayout()
    {
        Reject(() => Make(generation: Guid.Parse("9a01aab5-ea89-4c88-a8c4-c34a64947b54")));
        foreach (var changed in new[]
        {
            Accounts with { WorkerUid = 65110 }, Accounts with { WorkerGid = 65111 },
            Accounts with { SubjectUid = 65112 }, Accounts with { SubjectGid = 65113 },
            Accounts with { ResultsGid = 65114 }, Accounts with { WorkerUid = 0 },
            Accounts with { ResultsGid = uint.MaxValue }, Accounts with { SubjectUid = Accounts.WorkerUid },
        }) Reject(() => Make(accounts: changed));
        var alternate = Accounts with { SubjectUid = 65112 };
        var valid = Make(accounts: alternate, layout: LinuxWorkspaceLayout.Create(Generation, alternate));
        using var document = JsonDocument.Parse(valid.DescriptorBytes);
        Assert.Equal(65112u, document.RootElement.GetProperty("subject_uid").GetUInt32());
    }

    [Fact]
    public void OutputIdentityRequiresNonzeroInodeAndTheExactWorkerOwnerAndGroup()
    {
        Reject(() => Make(identity: OutputIdentity with { Inode = 0 }));
        Reject(() => Make(identity: OutputIdentity with { Uid = 0 }));
        Reject(() => Make(identity: OutputIdentity with { Uid = 65012 }));
        Reject(() => Make(identity: OutputIdentity with { Gid = 0 }));
        Reject(() => Make(identity: OutputIdentity with { Gid = 65013 }));
        Assert.True(Make(identity: OutputIdentity with { Inode = ulong.MaxValue }).ReadyLength > 0); // Numeric range is not kernel authentication.
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(1234567L)]
    [InlineData(36000000000L)]
    public void FrozenPositiveRemainderIsSerializedWithoutConsultingOrResettingAClock(long ticks)
    {
        var remaining = TimeSpan.FromTicks(ticks);
        var data = Make(remaining: remaining);
        using var document = JsonDocument.Parse(data.ReadyBytes);
        Assert.Equal(remaining.TotalSeconds, document.RootElement.GetProperty("job_remaining_seconds").GetDouble());
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(36000000001L)]
    [InlineData(long.MaxValue)]
    public void ExpiredNegativeAndOversizedRemaindersReject(long ticks) =>
        Reject(() => Make(remaining: TimeSpan.FromTicks(ticks)));

    [Fact]
    public void CompleteReadyBoundaryReservesLfAndOneMoreJsonByteRejectsEvenWhenDescriptorFits()
    {
        var paths = Enumerable.Range(0, 16).Select(index => $"p{index:D2}/" + new string('a', 3500)).ToArray();
        var initial = Make(Parse(Valid(paths)));
        AddPadding(paths, EvidenceWorkerDescriptorData.MaximumReadyJsonBytes - initial.ReadyLength);
        var exact = Make(Parse(Valid(paths)));
        Assert.Equal(EvidenceWorkerDescriptorData.MaximumReadyJsonBytes, exact.ReadyLength);
        Assert.Equal(SupervisionControlLineFraming.MaximumResponseLineBytes, exact.ReadyLength + 1);
        Assert.InRange(exact.DescriptorLength + 1, 1, EvidenceWorkerDescriptorData.MaximumJsonBytes);
        AddPadding(paths, 1);
        var stillValidRequest = Parse(Valid(paths));
        Reject(() => Make(stillValidRequest));
    }

    [Fact]
    public void StandaloneDescriptorOverflowRejectsAnOtherwiseValidBoundedRequest()
    {
        var paths = Enumerable.Range(0, 16).Select(index => $"p{index:D2}/" + new string('a', 3500)).ToArray();
        var initial = Make(Parse(Valid(paths)));
        AddPadding(paths, EvidenceWorkerDescriptorData.MaximumJsonBytes - initial.DescriptorLength + 1);
        var stillValidRequest = Parse(Valid(paths));
        Reject(() => Make(stillValidRequest));
    }

    [Fact]
    public void EscapedUnicodeWireBytesAreCountedRatherThanDecodedCharacterLength()
    {
        var paths = Enumerable.Range(0, 16).Select(index => $"p{index:D2}/" + new string('値', 1000)).ToArray();
        Assert.True(Encoding.UTF8.GetByteCount(paths[0]) > paths[0].Length);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Valid(paths), new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        Assert.InRange(bytes.Length, 1, EvidenceSupervisorRequest.MaximumRequestBytes);
        var request = EvidenceSupervisorRequest.Parse(bytes);
        Assert.Equal(16, request.Paths.Count);
        Reject(() => Make(request)); // The bounded writer's escaped JSON is over 64 KiB.
        var neighbor = Make(Parse(Valid(new[] { paths[0] })));
        using var document = JsonDocument.Parse(neighbor.DescriptorBytes);
        Assert.Equal(paths[0], Assert.Single(document.RootElement.GetProperty("paths").EnumerateArray()).GetString());
    }

    [Fact]
    public void DeploymentRootsCannotOverlapFixedControlOrOutputRoots()
    {
        var input = Valid();
        input["tool_root"] = Layout.Root;
        input["entry_path"] = Layout.Root + "/Worker.dll";
        input["policy_file"] = Layout.Root + "/policy.json";
        Reject(() => Make(Parse(input)));
        input = Valid();
        input["subject_root"] = Layout.Root;
        Reject(() => Make(Parse(input)));
    }

    private static void RejectMutatedDescriptor(Action<JsonObject> mutate)
    {
        var fields = MakeDescriptorFields();
        mutate(fields);
        RejectDescriptor(fields);
    }

    private static JsonObject MakeDescriptorFields() => JsonNode.Parse(Make().DescriptorBytes)!.AsObject();

    private static EvidenceLinuxWorkerDescriptor ParseDescriptor(JsonObject fields) =>
        ParseDescriptor(fields.ToJsonString());

    private static EvidenceLinuxWorkerDescriptor ParseDescriptor(string json)
    {
        using var document = JsonDocument.Parse(json);
        return EvidenceLinuxWorkerSupervisor.ParseWorkerDescriptor(document.RootElement);
    }

    private static void RejectDescriptor(JsonObject fields)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(() => ParseDescriptor(fields));
        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private-canary", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("/run/", error.Message, StringComparison.Ordinal);
    }

    private static EvidenceWorkerDescriptorData Make(EvidenceSupervisorRequest? request = null,
        Guid? generation = null, int workerPid = 123, int brokerPid = 456,
        LinuxRunAccountSnapshot? accounts = null, LinuxWorkspaceLayout? layout = null,
        EvidenceLinuxArtifactIdentity? identity = null, string? entry = null, string? policy = null,
        TimeSpan? remaining = null) =>
        EvidenceWorkerDescriptorData.Create(request ?? Parse(Valid()), generation ?? Generation, workerPid, brokerPid,
            accounts ?? Accounts, layout ?? Layout, identity ?? OutputIdentity, entry ?? EntryHash, policy ?? PolicyHash,
            remaining ?? TimeSpan.FromSeconds(60));

    private static EvidenceSupervisorRequest Parse(Dictionary<string, object?> fields) =>
        EvidenceSupervisorRequest.Parse(JsonSerializer.SerializeToUtf8Bytes(fields));

    private static Dictionary<string, object?> Valid(string[]? paths = null)
    {
        var fields = SupervisorRequestFixture.Create();
        fields["workflow_identity"] = "workflow/ref";
        fields["paths"] = paths ?? new[] { "src/Item.cs" };
        fields["observation_producer_ids"] = Array.Empty<string>();
        fields["admission_seconds"] = 30;
        fields["start_seconds"] = 120;
        fields["collection_seconds"] = 60;
        fields["cleanup_seconds"] = 600;
        fields["stopping_seconds"] = 30;
        return fields;
    }

    private static void AddPadding(string[] paths, int count)
    {
        Assert.True(count >= 0);
        for (var index = 0; index < paths.Length && count > 0; index++)
        {
            var extra = Math.Min(4095 - paths[index].Length, count);
            paths[index] += new string('a', extra);
            count -= extra;
        }
        Assert.Equal(0, count);
    }

    private static void Reject(Action action)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(action);
        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private-canary", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("/run/", error.Message, StringComparison.Ordinal);
    }

    private sealed class BudgetClock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
}
