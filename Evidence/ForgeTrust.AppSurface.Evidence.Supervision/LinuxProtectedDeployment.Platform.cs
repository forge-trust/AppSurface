using System.Runtime.InteropServices;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

internal sealed partial class LinuxProtectedDeployment
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Requires actual root Linux x64 before invoking the native handle operations.</summary>
    internal static void RequirePlatform()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 || GetEffectiveUid() != 0)
            throw InvalidDeployment();
    }

    /// <summary>Creates a fixed protected-input error without private filenames or native details.</summary>
    internal static EvidenceAdmissionException InvalidDeployment() =>
        new("ASEVD402", "The protected deployment or launch input is unavailable or changed.");

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUid();
}
