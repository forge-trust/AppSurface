using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Testing;
using RootCustody = ForgeTrust.AppSurface.Evidence.Supervision.LinuxRunWorkspace.RootCustody;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Portable layout, descriptor I/O, and retained-handle cleanup checks.</summary>
public sealed class LinuxRunWorkspaceTests
{
    private static readonly Guid Id = Guid.Parse("4523b7bf-72a3-4fc7-a367-86857556e574");
    private static readonly LinuxRunAccountSnapshot Accounts = new(65010, 65011, 65012, 65013, 65014);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void FailedAcquisitionQuarantinesExistingWorkspaceBeforeUnwinding(bool existing, bool cancelled)
    {
        var calls = new List<string>();
        var cancellation = new OperationCanceledException();
        void Acquire() => LinuxWorkspaceLifetime.Acquire<object>(
            () => throw (cancelled ? cancellation : new IOException("private-name")),
            () => calls.Add("close"), LinuxWorkspaceLayout.Invalid,
            existing ? () => calls.Add("quarantine") : null);

        if (cancelled) Assert.Same(cancellation, Assert.Throws<OperationCanceledException>(Acquire));
        else Reject(Acquire);
        Assert.Equal(existing ? new[] { "quarantine", "close" } : new[] { "close" }, calls);
    }

    [Fact]
    public void AcquisitionReturnsTheOriginalOnlyAfterUnwindingAndPropagatesFatalFailures()
    {
        var retained = new object();
        var closes = 0;
        Assert.Same(retained, LinuxWorkspaceLifetime.Acquire(() => retained, () => closes++,
            LinuxWorkspaceLayout.Invalid, () => Assert.Fail("Unexpected quarantine")));
        Assert.Equal(1, closes);
        Assert.Throws<OutOfMemoryException>(() => LinuxWorkspaceLifetime.Acquire<object>(
            () => throw new OutOfMemoryException(), () => closes++, LinuxWorkspaceLayout.Invalid));
        Assert.Equal(2, closes);
    }

    [Fact]
    public void ExternalCloseWaitsForCustodyEvenAfterTheTransferClosedTheOriginals()
    {
        var state = new LinuxWorkspaceLifetime();
        var transfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closes = 0;
        bool Close() { closes++; return true; }

        Reject(() => state.CloseWorkspace(true, null, Close));
        Reject(() => state.CloseWorkspace(true, transfer.Task, Close));
        state.RequireOpen();
        Assert.Equal(0, closes);
        state.Close(null, Close);
        Reject(state.RequireOpen);
        Reject(() => state.CloseWorkspace(true, transfer.Task, Close));
        transfer.SetCanceled();
        state.CloseWorkspace(true, transfer.Task, Close);
        Assert.Equal(1, closes);
    }

    [Fact]
    public void FailedRootCloseQuarantinesTheParentAndCannotBeRetried()
    {
        var parent = new LinuxWorkspaceLifetime();
        var root = new LinuxWorkspaceLifetime(parent.Quarantine);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Reject(() => root.Close(pending.Task, () => throw new InvalidOperationException("premature close")));
        Reject(() => root.Close(Task.CompletedTask, () => false));
        Reject(root.RequireOpen);
        Reject(parent.RequireOpen);
        root.Close(pending.Task, () => throw new InvalidOperationException("close retried"));
        pending.SetResult();
        var closed = false;
        parent.CloseWorkspace(false, null, () => closed = true);
        Assert.True(closed);
    }

    [Fact]
    public void OnlyOriginalWorkCancellationPreservesControlForTeardown()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var state = new LinuxWorkspaceLifetime();
        var closed = 0;
        var interrupted = new OperationCanceledException(source.Token);
        void Inspect() => throw interrupted;

        Assert.Same(interrupted, Assert.Throws<OperationCanceledException>(
            () => state.RecheckWork(Inspect, source.Token, () => closed++)));
        Assert.Equal(1, closed);
        state.RequireOpen();
        state.RecheckControl(() => { });
        Reject(() => state.RecheckControl(Inspect));
        Reject(state.RequireOpen);
        var other = new LinuxWorkspaceLifetime();
        Reject(() => other.RecheckWork(Inspect, default, () => closed++));
        Reject(other.RequireOpen);
        Assert.Equal(1, closed);
    }

    [Fact]
    public void WorkRequiresAnAdmissionCloserAndUnavailableControlCannotDispatch()
    {
        var state = new LinuxWorkspaceLifetime();
        var inspected = false;
        void Inspect() => inspected = true;

        Assert.Throws<ArgumentNullException>("closeAdmission", () => state.RecheckWork(Inspect, default, null!));
        Assert.False(inspected);
        state.RecheckWork(Inspect, default, () => Assert.Fail("Healthy work closed admission"));
        Assert.True(inspected);

        inspected = false;
        state.Quarantine();
        Reject(() => state.RecheckControl(Inspect));
        var closed = new LinuxWorkspaceLifetime();
        closed.Close(null, () => true);
        Reject(() => closed.RecheckControl(Inspect));
        Assert.False(inspected);
    }

    [Fact]
    public void OutputPolicyFailureClosesWorkButControlMustStillPassFreshInspection()
    {
        var state = new LinuxWorkspaceLifetime();
        var layout = LinuxWorkspaceLayout.Create(Id, Accounts);
        var output = Directory(layout.OutputDirectory);
        var admissionClosed = false;
        state.InspectOutput(() => LinuxWorkspaceLayout.RequireDirectory(output, layout.OutputDirectory));
        Reject(() => state.RecheckWork(() => state.InspectOutput(() =>
            LinuxWorkspaceLayout.RequireDirectory(output with { Mode = 0x41ed }, layout.OutputDirectory)),
            default, () => admissionClosed = true));
        Assert.True(admissionClosed);
        Reject(state.RequireOpen);
        Reject(() => state.InspectOutput(() => Assert.Fail("Work reopened")));
        var retried = false;
        Reject(() => state.RecheckWork(() => retried = true, default, () => retried = true));
        Assert.False(retried);

        Assert.True(state.ControlAvailable);
        var control = Directory(layout.BrokerDirectory);
        state.RecheckControl(() => LinuxWorkspaceLayout.RequireDirectory(control, layout.BrokerDirectory));
        Reject(() => state.RecheckControl(() =>
            LinuxWorkspaceLayout.RequireDirectory(control with { Uid = 1 }, layout.BrokerDirectory)));
        Assert.False(state.ControlAvailable);
        Reject(state.RequireOpen);
    }

    [Fact]
    public void DescriptorFailureAfterOutputFaultStillQuarantinesControl()
    {
        var state = new LinuxWorkspaceLifetime();
        Reject(() => state.RecheckWork(() => state.InspectOutput(() => throw new IOException()), default, () => { }));
        Assert.True(state.ControlAvailable);
        Reject(() => state.RecheckControl(() => LinuxWorkspaceLayout.RequireDigest("changed", "sealed")));
        Assert.False(state.ControlAvailable);
    }

    [Fact]
    public void ControlAndDescriptorFailuresAreNeverOutputOnly()
    {
        var state = new LinuxWorkspaceLifetime();
        Reject(() => state.RecheckWork(() => LinuxWorkspaceLayout.RequireDigest("changed", "sealed"),
            default, () => Assert.Fail("Descriptor failure misclassified")));
        Assert.False(state.ControlAvailable);
        Reject(state.RequireOpen);
    }

    [Fact]
    public void SetupRecoveryAcceptsOnlyThePinnedDirectoryAndItsOwnInterruptedAssignment()
    {
        var layout = LinuxWorkspaceLayout.Create(Id, Accounts);
        foreach (var policy in layout.Directories)
        {
            var created = Metadata(0x41c0, 0, 0);
            var assigned = created with { Uid = policy.Uid, Gid = policy.Gid };
            var ready = Directory(policy);
            void Check(LinuxProtectedMetadata value, bool terminal = false) =>
                LinuxRunWorkspace.RequireSetupDirectoryMetadata(created, value, policy, layout, terminal);

            Check(created);
            Check(assigned);
            Check(ready);
            Reject(() => Check(assigned with { Inode = 99 }));
            Reject(() => Check(assigned with { DeviceMajor = 1 }));
            Reject(() => Check(assigned with { Mode = 0x41ff }));
            Reject(() => Check(ready with { Gid = 23 }));
            Check(created, true);
            Reject(() => LinuxRunWorkspace.RequireSetupDirectoryMetadata(ready, ready, policy, layout, true));
            Reject(() => Check(created with { LinkCount = 0 }));
            Reject(() => Check(created with { Mode = 0x81c0 }));
            Reject(() => Check(assigned, true));
            Reject(() => Check(created with { ChangeSeconds = 99 }, true));
        }
    }

    [Fact]
    public void RecoveryRejectsReconstructedOrSubstitutedDirectoryRolesEvenWithMatchingMetadata()
    {
        var layout = LinuxWorkspaceLayout.Create(Id, Accounts);
        var created = Metadata(0x41c0, 0, 0);
        var output = layout.OutputDirectory;
        foreach (var candidate in new[]
        {
            output with { }, output with { Kind = LinuxCustodyNodeKind.Slot },
            output with { Kind = LinuxCustodyNodeKind.Socket }, output with { Kind = (LinuxCustodyNodeKind)999 },
            LinuxWorkspaceLayout.Create(Id, Accounts).OutputDirectory,
        })
        {
            Reject(() => LinuxRunWorkspace.RequireSetupDirectoryMetadata(created, created, candidate, layout, false));
            Reject(() => LinuxRunWorkspace.RequireSetupDirectoryMetadata(created, created, candidate, layout, true));
        }
    }

    [Fact]
    public void SetupSocketMustBePinnedSingleLinkAndRootOnlyBeforeDeletion()
    {
        var layout = LinuxWorkspaceLayout.Create(Id, Accounts);
        var created = Metadata(0xc1ed, 0, 0) with { LinkCount = 1, Length = 0 };
        var assigned = created with { Gid = Accounts.WorkerGid };
        var ready = assigned with { Mode = 0xc1b0 };
        var recovered = created with { Mode = 0xc180 };
        void Preflight(LinuxProtectedMetadata value) =>
            LinuxRunWorkspace.RequireSetupSocketMetadata(created, value, layout, false);
        void Terminal(LinuxProtectedMetadata value) =>
            LinuxRunWorkspace.RequireSetupSocketMetadata(value, value, layout, true);

        Preflight(created);
        Preflight(assigned);
        Preflight(ready);
        Reject(() => Preflight(ready with { LinkCount = 2 }));
        Reject(() => Preflight(ready with { Length = 1 }));
        Reject(() => Preflight(ready with { Inode = 42 }));
        Reject(() => Preflight(ready with { Uid = 1 }));
        Reject(() => Preflight(ready with { Gid = 1 }));
        Reject(() => Preflight(ready with { Mode = 0x41c0 }));
        Reject(() => LinuxRunWorkspace.RequireSetupSocketMetadata(created with { Mode = 0x41c0 }, ready, layout, false));
        Reject(() => Terminal(created));
        Reject(() => Terminal(ready));
        Reject(() => LinuxRunWorkspace.RequireSetupSocketMetadata(
            recovered, recovered with { ChangeSeconds = 99 }, layout, true));
        Terminal(recovered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingDirectoryPolicyCannotSelectSocketValidation(bool terminal)
    {
        var layout = LinuxWorkspaceLayout.Create(Id, Accounts);
        var socket = Metadata(terminal ? (ushort)0xc180 : (ushort)0xc1b0, 0, terminal ? 0 : Accounts.WorkerGid)
            with
        { LinkCount = 1, Length = 0 };

        LinuxRunWorkspace.RequireSetupSocketMetadata(socket, socket, layout, terminal);
        Reject(() => LinuxRunWorkspace.RequireSetupDirectoryMetadata(socket, socket, null!, layout, terminal));
    }

    [Fact]
    public void AbortedTransferQuarantinesBothOwnersBeforeClosingAndRetainsItsFirstFailure()
    {
        var parent = new LinuxWorkspaceLifetime();
        var root = new LinuxWorkspaceLifetime(parent.Quarantine);
        var transfer = new SupervisionCustodyTransfer();
        transfer.Diagnostics.At(LinuxCustodyOperation.HashRead, LinuxCustodyNodeKind.Plan);
        transfer.Diagnostics.CaptureCurrent(SupervisionCustodyFailure.PreflightFailed, new IOException("canary"));
        var closed = false;

        var error = root.AbortTransfer(transfer, new OperationCanceledException(), () =>
        {
            closed = !root.Available && !parent.Available;
            throw new IOException("later close");
        });

        Assert.True(closed);
        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
        Assert.Equal(LinuxCustodyOperation.HashRead, transfer.Diagnostics.Reported!.Operation);
    }

    [Fact]
    public void NestedCustodyReadKeepsTheOriginalFailureThroughOuterVerification()
    {
        var parent = new LinuxWorkspaceLifetime();
        var root = new LinuxWorkspaceLifetime(parent.Quarantine);
        var transfer = new SupervisionCustodyTransfer();
        var data = new byte[] { 1, 2 };
        Assert.Same(data, root.Inspect(transfer, () => data));
        Assert.Null(transfer.Diagnostics.Reported);
        Reject(() => root.Inspect(transfer, () =>
        {
            transfer.Diagnostics.At(LinuxCustodyOperation.FileRead, LinuxCustodyNodeKind.Summary);
            return root.Inspect<byte[]>(transfer, () => throw new IOException("canary"));
        }));
        Reject(root.RequireOpen);
        Reject(parent.RequireOpen);
        Assert.Equal(EvidenceNativeObservationErrorKind.Io, transfer.Diagnostics.Reported!.ErrorKind);
        Assert.Equal(LinuxCustodyNodeKind.Summary, transfer.Diagnostics.Reported.NodeKind);
    }

    [Fact]
    public void WorkspaceMutationsRequireAnExactFullWidthZero()
    {
        LinuxWorkspaceLayout.RequireMutation(0);
        Reject(() => LinuxWorkspaceLayout.RequireMutation(-1));
        Reject(() => LinuxWorkspaceLayout.RequireMutation(1L << 32));
    }

    [Fact]
    public void FailedIntermediateCloseStillUnwindsTheParentLast()
    {
        var order = new List<int>();
        var handles = Enumerable.Range(1, 3).Select(id => new CloseProbe(() =>
        {
            order.Add(id);
            if (id == 2) throw new IOException();
        }));
        Assert.False(SupervisionCleanup.CloseInReverse(handles));
        Assert.Equal([3, 2, 1], order);
    }

    private sealed class CloseProbe(Action close) : IDisposable
    {
        public void Dispose() => close();
    }

    [Fact]
    public void ClosedLayoutSeparatesWorkerAndSubjectDirectoriesWithoutAllocatingArtifactSlot()
    {
        var layout = LinuxWorkspaceLayout.Create(Id, Accounts);
        Assert.Equal("appsurface-evidence-4523b7bf72a34fc7a36786857556e574", layout.Name);
        Assert.Equal("/run/" + layout.Name, layout.Root);
        Assert.Equal(layout.Root + "/worker/broker/control.sock", layout.ControlSocket);
        Assert.InRange(Encoding.UTF8.GetByteCount(layout.ControlSocket), 1, 100);
        Assert.Equal(layout.Root + "/worker/worker-control.json", layout.DescriptorPath);
        Assert.Equal(layout.Root + "/output", layout.OutputParent);
        Assert.Equal(layout.Root + "/raw-results", layout.RawResultsRoot);
        Assert.Equal("evidence", LinuxWorkspaceLayout.ArtifactSlot);
        Assert.Equal(new[]
        {
            new LinuxWorkspaceDirectoryPolicy(LinuxCustodyNodeKind.Generation, "", null, 0, 65011),
            new LinuxWorkspaceDirectoryPolicy(LinuxCustodyNodeKind.Control, "worker", "", 0, 65011),
            new LinuxWorkspaceDirectoryPolicy(LinuxCustodyNodeKind.Broker, "broker", "worker", 0, 65011),
            new LinuxWorkspaceDirectoryPolicy(LinuxCustodyNodeKind.Output, "output", "", 65010, 65011),
            new LinuxWorkspaceDirectoryPolicy(LinuxCustodyNodeKind.RawResults, "raw-results", "", 65012, 65014),
        }, layout.Directories);
        Assert.Equal(new ushort[] { 0x1e8, 0x1c8, 0x1c8, 0x1c0, 0x1c8 }, layout.Directories.Select(policy => policy.Permissions));
        foreach (var policy in layout.Directories)
            LinuxCustodyData.RequireOriginal(policy.Kind, Directory(policy), Accounts);
        Assert.DoesNotContain(layout.Directories, row => row.Name == LinuxWorkspaceLayout.ArtifactSlot);
        Assert.Throws<NotSupportedException>(() =>
            ((IList<LinuxWorkspaceDirectoryPolicy>)layout.Directories)[0] = layout.Directories[1]);
    }

    [Fact]
    public void NativeWorkspaceCreationRejectsMissingOwnerBeforePlatformOrFilesystemWork()
    {
        Assert.Throws<ArgumentNullException>("owner", () => LinuxRunWorkspace.Create(null!, null!, default));
    }

    [Fact]
    public void ControlRootMatchesDescriptorContractAndBrokerCannotUseGenerationOrOutputAsParent()
    {
        var layout = LinuxWorkspaceLayout.Create(Id, Accounts);
        Assert.Equal(layout.Root + "/worker", layout.ControlRoot);
        Assert.Equal(layout.ControlRoot + "/worker-control.json", layout.DescriptorPath);
        Assert.Equal(layout.ControlRoot + "/broker/control.sock", layout.ControlSocket);
        Assert.False(Overlaps(layout.ControlRoot, layout.OutputParent));
        Assert.True(Overlaps(layout.Root, layout.OutputParent)); // The previous descriptor parent was invalid.
        Assert.Null(layout.GenerationDirectory.ParentName);
        Assert.Equal("", layout.ControlDirectory.ParentName);
        Assert.Equal("worker", layout.BrokerDirectory.ParentName);
        Assert.Equal("", layout.OutputDirectory.ParentName);
        Assert.Equal("", layout.RawResultsDirectory.ParentName);
        LinuxWorkspaceLayout.RequireParent(layout.GenerationDirectory, null);
        LinuxWorkspaceLayout.RequireParent(layout.ControlDirectory, layout.GenerationDirectory);
        LinuxWorkspaceLayout.RequireParent(layout.BrokerDirectory, layout.ControlDirectory);
        LinuxWorkspaceLayout.RequireParent(layout.OutputDirectory, layout.GenerationDirectory);
        LinuxWorkspaceLayout.RequireParent(layout.RawResultsDirectory, layout.GenerationDirectory);
        Reject(() => LinuxWorkspaceLayout.RequireParent(layout.BrokerDirectory, layout.GenerationDirectory));
        Reject(() => LinuxWorkspaceLayout.RequireParent(layout.BrokerDirectory, layout.OutputDirectory));
        Reject(() => LinuxWorkspaceLayout.RequireParent(layout.ControlDirectory, layout.OutputDirectory));
        Reject(() => LinuxWorkspaceLayout.RequireParent(layout.OutputDirectory, layout.ControlDirectory));
        Reject(() => LinuxWorkspaceLayout.RequireParent(layout.RawResultsDirectory, layout.ControlDirectory));
        Reject(() => LinuxWorkspaceLayout.RequireParent(layout.GenerationDirectory, layout.ControlDirectory));
        Reject(() => LinuxWorkspaceLayout.RequireParent(layout.ControlDirectory, null));
    }

    [Fact]
    public void GenerationAndIdentityDataAreCopiedAndCannotSelectAnArbitraryPath()
    {
        var layout = LinuxWorkspaceLayout.Create(Id, Accounts);
        var other = LinuxWorkspaceLayout.Create(Guid.Parse("13df3145-cf2c-4b04-8ca1-43f677d095a6"), Accounts);
        Assert.NotEqual(layout.Root, other.Root);
        var changed = Accounts with { WorkerGid = 65111 };
        Assert.Equal(65011u, layout.WorkerGid);
        Assert.Equal(65111u, LinuxWorkspaceLayout.Create(Id, changed).WorkerGid);
        Reject(() => LinuxWorkspaceLayout.Create(Guid.Empty, Accounts));
        Reject(() => LinuxWorkspaceLayout.Create(Id, null!));
    }

    [Fact]
    public void ControlInspectionRetainsItsWholeProtectedPathWithoutDependingOnUntrustedSiblingDirectories()
    {
        var layout = LinuxWorkspaceLayout.Create(Id, Accounts);
        Assert.True(layout.RequiresControlInspection(null)); // Both retained / and /run ancestors.
        Assert.Equal(new[] { layout.GenerationDirectory, layout.ControlDirectory, layout.BrokerDirectory },
            layout.Directories.Where(layout.RequiresControlInspection));
        Assert.False(layout.RequiresControlInspection(layout.OutputDirectory));
        Assert.False(layout.RequiresControlInspection(layout.RawResultsDirectory));
        Assert.Equal(5, layout.Directories.Count); // Full work inspection still includes both siblings.
        foreach (var policy in layout.Directories.Where(layout.RequiresControlInspection))
        {
            var valid = Directory(policy);
            LinuxWorkspaceLayout.RequireDirectory(valid, policy);
            Reject(() => LinuxWorkspaceLayout.RequireDirectory(valid with { Uid = Accounts.WorkerUid }, policy));
            Reject(() => LinuxWorkspaceLayout.RequireDirectory(valid with { Mode = (ushort)(valid.Mode | 0x2) }, policy));
        }
    }

    [Fact]
    public void ControlInspectionRejectsUnknownAndReconstructedPolicyRecordsInsteadOfSkippingThem()
    {
        var layout = LinuxWorkspaceLayout.Create(Id, Accounts);
        var other = LinuxWorkspaceLayout.Create(Id, Accounts);
        foreach (var policy in layout.Directories)
        {
            Reject(() => layout.RequiresControlInspection(policy with { }));
        }
        foreach (var policy in other.Directories) Reject(() => layout.RequiresControlInspection(policy));
        Reject(() => layout.RequiresControlInspection(new(LinuxCustodyNodeKind.Control, "unknown", "", 0, Accounts.WorkerGid)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void EverySelectedIdRejectsRootAndUnmappedValue(int position)
    {
        foreach (var invalid in new[] { 0u, uint.MaxValue })
        {
            var value = position switch
            {
                0 => Accounts with { WorkerUid = invalid },
                1 => Accounts with { WorkerGid = invalid },
                2 => Accounts with { SubjectUid = invalid },
                3 => Accounts with { SubjectGid = invalid },
                _ => Accounts with { ResultsGid = invalid },
            };
            Reject(() => LinuxWorkspaceLayout.Create(Id, value));
        }
        Assert.Equal(5, LinuxWorkspaceLayout.Create(Id, Accounts).Directories.Count);
    }

    [Fact]
    public void UserAndGroupIdsCanReuseNumbersAcrossNamespaces()
    {
        var accounts = Accounts with { WorkerGid = Accounts.WorkerUid, SubjectGid = Accounts.SubjectUid };
        Assert.Equal(accounts, LinuxWorkspaceLayout.Create(Id, accounts).AccountData);
    }

    [Fact]
    public void WorkerSubjectAndResultsCannotAliasRequiredDistinctIdentities()
    {
        foreach (var invalid in new[]
        {
            Accounts with { SubjectUid = Accounts.WorkerUid },
            Accounts with { SubjectGid = Accounts.WorkerGid },
            Accounts with { ResultsGid = Accounts.WorkerGid },
            Accounts with { ResultsGid = Accounts.SubjectGid },
        }) Reject(() => LinuxWorkspaceLayout.Create(Id, invalid));
    }

    [Fact]
    public void DirectoryChildChurnDoesNotInvalidatePinnedIdentityOrAccess()
    {
        foreach (var policy in LinuxWorkspaceLayout.Create(Id, Accounts).Directories)
        {
            var before = Directory(policy);
            var after = before with
            {
                LinkCount = 9,
                Length = 8192,
                ChangeSeconds = 4,
                ChangeNanoseconds = 8,
                ModifySeconds = 9,
                ModifyNanoseconds = 10,
            };
            LinuxWorkspaceLayout.RequireDirectory(after, policy);
            Assert.True(after.SameAncestorAs(before));
            Assert.False((after with { Inode = after.Inode + 1 }).SameAncestorAs(before));
            Assert.False((after with { DeviceMinor = after.DeviceMinor + 1 }).SameAncestorAs(before));
            Assert.False((after with { Uid = after.Uid + 1 }).SameAncestorAs(before));
            Assert.False((after with { Gid = after.Gid + 1 }).SameAncestorAs(before));
            Assert.False((after with { Mode = (ushort)(after.Mode | 0x2) }).SameAncestorAs(before));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void DirectoryRequiresExactOwnerGroupTypeAndModes(int index)
    {
        var policy = LinuxWorkspaceLayout.Create(Id, Accounts).Directories[index];
        var valid = Directory(policy);
        LinuxWorkspaceLayout.RequireDirectory(valid, policy);
        foreach (var invalid in new[]
        {
            valid with { Uid = valid.Uid + 1 }, valid with { Gid = valid.Gid + 1 },
            valid with { Inode = 0 }, valid with { Mode = (ushort)(valid.Mode | 0x10) },
            valid with { Mode = (ushort)(valid.Mode | 0x2) },
            valid with { Mode = (ushort)(valid.Mode | 0x800) },
            valid with { Mode = (ushort)(0x8000 | policy.Permissions) },
            valid with { Mode = (ushort)(0xa000 | policy.Permissions) },
        }) Reject(() => LinuxWorkspaceLayout.RequireDirectory(invalid, policy));
    }

    [Fact]
    public void DirectoryAndParentChecksRejectMissingPolicies()
    {
        var layout = LinuxWorkspaceLayout.Create(Id, Accounts);
        var valid = Directory(layout.ControlDirectory);

        Reject(() => LinuxWorkspaceLayout.RequireDirectory(valid, null!));
        Reject(() => LinuxWorkspaceLayout.RequireParent(null!, null));
    }

    [Theory]
    [InlineData(0x41c9)] // 0711 searchable root ancestor.
    [InlineData(0x41ed)] // 0755 readable root ancestor.
    public void AncestorsRequireSearchRatherThanRead(int mode)
    {
        var value = Metadata(mode: (ushort)mode, uid: 0, gid: 0);
        LinuxWorkspaceLayout.RequireAncestor(value);
        Assert.True((value with { LinkCount = 20, Length = 8192 }).SameAncestorAs(value));
    }

    [Theory]
    [InlineData(0x41c0)] // No other search.
    [InlineData(0x41ff)] // Other/group write.
    [InlineData(0x41dd)] // Group write.
    [InlineData(0x45ed)] // Setgid.
    [InlineData(0xa1ed)] // Symlink.
    public void AncestorsRejectUnsafeAccessAndNonDirectoryKinds(int mode) =>
        Reject(() => LinuxWorkspaceLayout.RequireAncestor(Metadata(mode: (ushort)mode, uid: 0, gid: 0)));

    [Fact]
    public void AncestorsCannotUseWorkerOwnershipOrEmptyIdentity()
    {
        var valid = Metadata(mode: 0x41ed, uid: 0, gid: 0);
        Reject(() => LinuxWorkspaceLayout.RequireAncestor(valid with { Uid = 65010 }));
        Reject(() => LinuxWorkspaceLayout.RequireAncestor(valid with { Gid = 65011 }));
        Reject(() => LinuxWorkspaceLayout.RequireAncestor(valid with { Inode = 0 }));
    }

    [Fact]
    public void DescriptorRequiresRootSingleLinkWorkerReadAndExactCountedLength()
    {
        var valid = Metadata(mode: 0x8120, uid: 0, gid: 65011) with { LinkCount = 1, Length = 1024 };
        LinuxWorkspaceLayout.RequireDescriptor(valid, 65011, 1024);
        foreach (var invalid in new[]
        {
            valid with { Uid = 65010 }, valid with { Gid = 65013 }, valid with { Inode = 0 },
            valid with { LinkCount = 2 }, valid with { Length = 1023 }, valid with { Mode = 0x81a0 },
            valid with { Mode = 0x8124 }, valid with { Mode = 0x4120 }, valid with { Mode = 0xa120 },
        }) Reject(() => LinuxWorkspaceLayout.RequireDescriptor(invalid, 65011, 1024));
        Reject(() => LinuxWorkspaceLayout.RequireDescriptor(valid, 0, 1024));
        Reject(() => LinuxWorkspaceLayout.RequireDescriptor(valid, uint.MaxValue, 1024));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NewlyCreatedNodesRequireRootIdentityAndTheRequestedKind(bool directory)
    {
        var mode = directory ? (ushort)0x41c0 : (ushort)0x81a0;
        var value = Metadata(mode, uid: 0, gid: 0) with { LinkCount = 1, Length = 0 };
        Action<LinuxProtectedMetadata> require = directory
            ? LinuxWorkspaceLayout.RequireCreatedDirectory : LinuxWorkspaceLayout.RequireCreatedDescriptor;

        require(value);
        Reject(() => require(value with { Inode = 0 }));
        Reject(() => require(value with { Uid = 65010 }));
        Reject(() => require(value with { Gid = 65011 }));
        Reject(() => require(value with { Mode = directory ? (ushort)0x81a0 : (ushort)0x41c0 }));
    }

    [Fact]
    public void NewDescriptorMustBeEmptyAndSingleLinkedBeforeWriting()
    {
        var value = Metadata(mode: 0x81a0, uid: 0, gid: 0) with { LinkCount = 1, Length = 0 };

        Reject(() => LinuxWorkspaceLayout.RequireCreatedDescriptor(value with { LinkCount = 2 }));
        Reject(() => LinuxWorkspaceLayout.RequireCreatedDescriptor(value with { Length = 1 }));
    }

    [Theory]
    [InlineData(0x41c8)] // Group search.
    [InlineData(0x49c0)] // Setuid.
    [InlineData(0x41c1)] // Other search.
    public void NewDirectoryMustStartWithoutSharedAccessOrSpecialBits(int mode) =>
        Reject(() => LinuxWorkspaceLayout.RequireCreatedDirectory(Metadata((ushort)mode, uid: 0, gid: 0)));

    [Fact]
    public void RetainedFileReadsContinueAtAnExplicitOffsetWithoutMovingTheHandle()
    {
        using var file = OpenFileSample();
        var payload = new byte[4097];
        payload[0] = 0x31;
        payload[^2] = 0x7a;
        payload[^1] = 0xff;
        file.Write(payload);
        file.Flush();
        file.Position = 17;

        using var read = new MemoryStream();
        var end = EvidenceLinuxFileSystem.ReadCountedChunks(file.SafeFileHandle, (ulong)payload.Length, new byte[4096],
            () => { }, chunk => read.Write(chunk.Span), LinuxWorkspaceLayout.Invalid);
        EvidenceLinuxFileSystem.RequireEndOfFile(file.SafeFileHandle, end, LinuxWorkspaceLayout.Invalid);

        Assert.Equal(payload.Length, end);
        Assert.Equal(payload, read.ToArray());
        Assert.Equal(17, file.Position);
    }

    [Fact]
    public void RetainedFileChecksRejectTruncationAndGrowthRelativeToTheCountedSize()
    {
        using var file = OpenFileSample();
        file.SetLength(4097);
        var buffer = new byte[2];

        Assert.Equal(1, EvidenceLinuxFileSystem.ReadRequiredChunk(
            file.SafeFileHandle, buffer, 4096, LinuxWorkspaceLayout.Invalid));
        Reject(() => EvidenceLinuxFileSystem.ReadRequiredChunk(
            file.SafeFileHandle, buffer.AsSpan(1), 4097, LinuxWorkspaceLayout.Invalid));
        Reject(() => EvidenceLinuxFileSystem.RequireEndOfFile(file.SafeFileHandle, 4096, LinuxWorkspaceLayout.Invalid));
    }

    [Theory]
    [InlineData(4096, 4096)]
    [InlineData(4098, 4097)]
    public void CountedStreamRejectsAFileResizedBetweenChunks(int changedLength, int deliveredBytes)
    {
        using var file = OpenFileSample();
        const int expectedLength = 4097;
        file.SetLength(expectedLength);
        var rejection = LinuxProtectedDeployment.InvalidDeployment();
        var reads = 0;
        var bytes = 0;

        var error = Assert.Throws<EvidenceAdmissionException>(() =>
        {
            var end = EvidenceLinuxFileSystem.ReadCountedChunks(file.SafeFileHandle, expectedLength, new byte[4096],
                () =>
                {
                    if (++reads == 2) file.SetLength(changedLength);
                }, chunk => bytes += chunk.Length, () => rejection);
            EvidenceLinuxFileSystem.RequireEndOfFile(file.SafeFileHandle, end, () => rejection);
        });

        Assert.Same(rejection, error);
        Assert.Equal(2, reads);
        Assert.Equal(deliveredBytes, bytes);
    }

    [Fact]
    public void DescriptorTransferChecksEachChunkAndPreservesTheStreamPosition()
    {
        using var file = OpenFileSample();
        byte[] payload = new byte[4097];
        payload[0] = 0x31;
        payload[^1] = 0xff;
        file.Position = 17;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var handle = file.SafeFileHandle;
        var lengthsAtWriteCheck = new List<long>();
        var readChecks = 0;

        LinuxRunWorkspace.WriteDescriptorBytes(handle, payload, () => lengthsAtWriteCheck.Add(RandomAccess.GetLength(handle)));
        LinuxRunWorkspace.ReadDescriptorExtent(handle, (ulong)payload.Length, hash, () => readChecks++);

        Assert.Equal([0L, 4096L, 4096L, 4097L], lengthsAtWriteCheck);
        Assert.Equal(17, file.Position);
        Assert.Equal(SHA256.HashData(payload), hash.GetHashAndReset());
        Assert.Equal(4, readChecks);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 4096)]
    [InlineData(3, 4096)]
    [InlineData(4, 4097)]
    public void DescriptorWriterStopsAtTheOriginalCancellationCheck(int cancelAt, int expectedBytes)
    {
        using var file = OpenFileSample();
        using var original = new CancellationTokenSource();
        var handle = file.SafeFileHandle;
        var bytes = new byte[4097];
        var checks = 0;

        var error = Assert.Throws<OperationCanceledException>(() => LinuxRunWorkspace.WriteDescriptorBytes(handle, bytes, () =>
        {
            if (++checks == cancelAt) original.Cancel();
            original.Token.ThrowIfCancellationRequested();
        }));

        Assert.Equal(original.Token, error.CancellationToken);
        Assert.Equal(cancelAt, checks);
        Assert.Equal(expectedBytes, RandomAccess.GetLength(handle));
    }

    [Theory]
    [InlineData(4095)]
    [InlineData(4097)]
    public void DescriptorReadBackRejectsGrowthOrTruncationOfTheRetainedExtent(int changedLength)
    {
        using var file = OpenFileSample();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var handle = file.SafeFileHandle;
        LinuxRunWorkspace.WriteDescriptorBytes(handle, new byte[4096], () => { });
        RandomAccess.SetLength(handle, changedLength);

        Reject(() => LinuxRunWorkspace.ReadDescriptorExtent(handle, 4096, hash, () => { }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkspaceClosureReturnsAllRetainedHandlesAndLeavesUnownedHandlesOpen(bool hasDescriptor)
    {
        using var root = OpenFileSample();
        using var child = OpenFileSample();
        using var descriptor = OpenFileSample();
        var rootHandle = root.SafeFileHandle;
        var childHandle = child.SafeFileHandle;
        var descriptorHandle = descriptor.SafeFileHandle;

        Assert.True(LinuxRunWorkspace.CloseRetainedWorkspaceHandles([rootHandle, childHandle],
            hasDescriptor ? descriptorHandle : null));

        Assert.True(rootHandle.IsClosed);
        Assert.True(childHandle.IsClosed);
        Assert.Equal(hasDescriptor, descriptorHandle.IsClosed);
    }

    [Fact]
    public void RetainedFileHashStopsBeforeTheNextChunkWhenTheOriginalCheckCancels()
    {
        using var file = OpenFileSample();
        byte[] payload = new byte[4097];
        payload[^1] = 0xff;
        file.Write(payload);
        file.Flush();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var original = new CancellationTokenSource();
        var reads = 0;

        var error = Assert.Throws<OperationCanceledException>(() =>
            LinuxRunWorkspace.AppendCountedHash(file.SafeFileHandle, (ulong)payload.Length, hash, () =>
            {
                if (++reads == 2) original.Cancel();
                original.Token.ThrowIfCancellationRequested();
            }));

        Assert.Equal(original.Token, error.CancellationToken);
        Assert.Equal(2, reads);
        Assert.Equal(SHA256.HashData(payload.AsSpan(0, 4096)), hash.GetHashAndReset());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65536)]
    public void DescriptorBoundariesCopyBytesWithoutParsingOrAliasing(int length)
    {
        var source = Enumerable.Repeat((byte)0xff, length).ToArray();
        var copy = LinuxWorkspaceLayout.CopyDescriptor(source);
        Array.Fill(source, (byte)0);
        Assert.Equal(length, copy.Length);
        Assert.All(copy, value => Assert.Equal((byte)0xff, value));
        LinuxWorkspaceLayout.RequireDescriptor(
            Metadata(mode: 0x8120, uid: 0, gid: 65011) with { LinkCount = 1, Length = (ulong)length },
            65011, length);
    }

    [Fact]
    public void EmptyOversizedAndNullDescriptorDataRejectBeforeNativeCreation()
    {
        Reject(() => LinuxWorkspaceLayout.CopyDescriptor([]));
        Reject(() => LinuxWorkspaceLayout.CopyDescriptor(new byte[65537]));
        Reject(() => LinuxWorkspaceLayout.CopyDescriptor(null!));
        var value = Metadata(mode: 0x8120, uid: 0, gid: 65011) with { LinkCount = 1, Length = 65537 };
        Reject(() => LinuxWorkspaceLayout.RequireDescriptor(value, 65011, 65537));
        Reject(() => LinuxWorkspaceLayout.RequireDescriptor(value with { Length = 0 }, 65011, 0));
    }

    [Fact]
    public void RetainedDirectoryAllowsChildChurnOnlyWhenItIsALiveAncestor()
    {
        var original = Directory(LinuxWorkspaceLayout.Create(Id, Accounts).GenerationDirectory);
        var changed = original with { ChangeSeconds = original.ChangeSeconds + 1, Length = original.Length + 1 };
        original.RequireSameObject(original, LinuxWorkspaceLayout.Invalid);
        changed.RequireSameObject(original, LinuxWorkspaceLayout.Invalid, ancestor: true);
        Reject(() => changed.RequireSameObject(original, LinuxWorkspaceLayout.Invalid));
        Reject(() => (original with { Inode = 72 }).RequireSameObject(original, LinuxWorkspaceLayout.Invalid, ancestor: true));
        Reject(() => (original with { Mode = 0x41ff }).RequireSameObject(original, LinuxWorkspaceLayout.Invalid, ancestor: true));
    }

    [Fact]
    public void BothWorkspaceAndCustodyRequireTheFixedRunParent()
    {
        LinuxWorkspaceLayout.RequireGenerationParent("/", "run");
        Reject(() => LinuxWorkspaceLayout.RequireGenerationParent(null, "run"));
        Reject(() => LinuxWorkspaceLayout.RequireGenerationParent("/var", "run"));
        Reject(() => LinuxWorkspaceLayout.RequireGenerationParent("/", "Run"));
    }

    [Fact]
    public void CustodyReadLimitIsRestrictedToTheThreeEvidenceFiles()
    {
        Assert.Equal(4096, RootCustody.EvidenceFileLimit(LinuxCustodyNodeKind.Summary));
        Assert.Equal(EvidenceCanonicalJson.MaximumInputBytes, RootCustody.EvidenceFileLimit(LinuxCustodyNodeKind.Manifest));
        Assert.Equal(EvidenceCanonicalJson.MaximumInputBytes, RootCustody.EvidenceFileLimit(LinuxCustodyNodeKind.Plan));
        Reject(() => RootCustody.EvidenceFileLimit(LinuxCustodyNodeKind.Descriptor));
        Reject(() => RootCustody.EvidenceFileLimit((LinuxCustodyNodeKind)(-1)));
    }

    [Fact]
    public void CustodyReadsAnExactExtentAndChecksTheOriginalDeadlineBeforeEachChunk()
    {
        using var file = OpenFileSample();
        var payload = new byte[4097];
        payload[^1] = 1;
        RandomAccess.Write(file.SafeFileHandle, payload, 0);
        file.Position = 19;
        var digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        var checkpoints = new List<LinuxCustodyOperation>();
        var limit = RootCustody.EvidenceFileLimit(LinuxCustodyNodeKind.Plan);
        var bytes = RootCustody.ReadVerifiedExtent(file.SafeFileHandle, (ulong)payload.Length, limit,
            digest, () => checkpoints.Add(LinuxCustodyOperation.Cancellation), checkpoints.Add);
        Assert.Equal(payload, bytes);
        Assert.Equal(19, file.Position);
        Assert.Equal([LinuxCustodyOperation.Cancellation, LinuxCustodyOperation.FileRead,
            LinuxCustodyOperation.Cancellation, LinuxCustodyOperation.FileRead, LinuxCustodyOperation.HashEof], checkpoints);

        using var original = new CancellationTokenSource();
        var cancelled = Assert.Throws<OperationCanceledException>(() =>
            RootCustody.ReadVerifiedExtent(file.SafeFileHandle, (ulong)payload.Length, limit, digest,
                original.Token.ThrowIfCancellationRequested, _ => original.Cancel()));
        Assert.Equal(original.Token, cancelled.CancellationToken);
    }

    [Fact]
    public void CustodyRejectsChangedContentLengthsAndMissingOrReplacedHashes()
    {
        using var file = OpenFileSample();
        var payload = new byte[4096];
        var handle = file.SafeFileHandle;
        RandomAccess.Write(handle, payload, 0);
        var limit = RootCustody.EvidenceFileLimit(LinuxCustodyNodeKind.Summary);
        var digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        byte[] Read(ulong length, string? hash) =>
            RootCustody.ReadVerifiedExtent(handle, length, limit, hash, () => { }, _ => { });

        foreach (var invalid in new[] { -1, 0, EvidenceCanonicalJson.MaximumInputBytes + 1 })
            Reject(() => RootCustody.ReadVerifiedExtent(handle, 4096, invalid, digest, () => { }, _ => { }));
        Assert.Equal(payload, Read(4096, digest));
        Reject(() => Read(0, digest));
        Reject(() => Read(4097, digest));
        Reject(() => Read(ulong.MaxValue, digest));
        Reject(() => Read(4096, null));
        Reject(() => Read(4096, "canary"));
        RandomAccess.Write(handle, [1], 4095);
        Reject(() => Read(4096, digest));
        RandomAccess.SetLength(handle, 4095);
        Reject(() => Read(4096, digest));
        RandomAccess.SetLength(handle, 4097);
        Reject(() => Read(4096, digest));
        Assert.False(handle.IsClosed);
    }

    private static LinuxProtectedMetadata Directory(LinuxWorkspaceDirectoryPolicy policy) =>
        Metadata((ushort)(0x4000 | policy.Permissions), policy.Uid, policy.Gid);

    private static LinuxProtectedMetadata Metadata(ushort mode, uint uid, uint gid) =>
        new(0, 27, 83, uid, gid, mode, 2, 4096, 1, 2, 3, 4);

    private static FileStream OpenFileSample()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), $"appsurface-retained-sample-{Guid.NewGuid():N}");
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 4096,
            FileOptions.DeleteOnClose);
    }

    private static bool Overlaps(string left, string right) =>
        left == right || left.StartsWith(right + "/", StringComparison.Ordinal)
        || right.StartsWith(left + "/", StringComparison.Ordinal);

    private static void Reject(Action action)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(action);
        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/run", error.Message, StringComparison.Ordinal);
    }
}
