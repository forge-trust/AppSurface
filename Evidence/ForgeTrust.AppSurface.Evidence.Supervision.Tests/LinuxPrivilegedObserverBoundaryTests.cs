using System.Runtime.InteropServices;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Root-only readers reject unprivileged callers before protected filesystem or bus acquisition.</summary>
public sealed class LinuxPrivilegedObserverBoundaryTests
{
    [UnprivilegedObserverFact]
    public void ProtectedDeploymentOwnerAndCgroupEntryPointsRejectBeforeNativeWork()
    {
        var root = TestPathUtils.PathUnder(Path.GetTempPath(), "appsurface-observer-boundary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var deploymentFailure = Assert.Throws<EvidenceAdmissionException>(() =>
                LinuxProtectedDeployment.Open(root, CancellationToken.None));
            Assert.Equal("ASEVD402", deploymentFailure.Code);
            Assert.Null(deploymentFailure.InnerException);

            var ownerFailure = Assert.Throws<EvidenceAdmissionException>(() =>
                LinuxOwnerGuard.Consume(Guid.NewGuid(), CancellationToken.None));
            Assert.Equal("ASEVD402", ownerFailure.Code);
            Assert.Null(ownerFailure.InnerException);

            var unit = LinuxUnitName.Create(LinuxUnitRole.Worker, Guid.NewGuid());
            var processFailure = Assert.Throws<EvidenceAdmissionException>(() =>
                LinuxProcessIdentity.CaptureWorker((uint)Environment.ProcessId, 65010, 65011, unit, default));
            Assert.Equal("ASEVD402", processFailure.Code);
            Assert.Null(processFailure.InnerException);

            var cgroupFailure = Assert.Throws<EvidenceAdmissionException>(() =>
                LinuxCgroupProbe.Read(unit, CancellationToken.None));
            Assert.Equal("ASEVD410", cgroupFailure.Code);
            Assert.Null(cgroupFailure.InnerException);
        }
        finally
        {
            Directory.Delete(root);
        }
    }

    [UnprivilegedObserverFact]
    public async Task SystemdBackendRejectsBeforeBusAcquisition()
    {
        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            LinuxSystemdBackend.ConnectAsync(CancellationToken.None));

        Assert.Equal("ASEVD402", error.Code);
        Assert.StartsWith("ASEVD402: The C# supervisor requires root on supported Linux x64.", error.Message,
            StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    private sealed class UnprivilegedObserverFactAttribute : FactAttribute
    {
        public UnprivilegedObserverFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "Requires a POSIX temporary path for Linux observer input validation.";
            else if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64
                && GetEffectiveUid() == 0)
                Skip = "Avoid root Linux x64 native observer acquisition.";
        }

        [DllImport("libc", EntryPoint = "geteuid")]
        private static extern uint GetEffectiveUid();
    }
}
