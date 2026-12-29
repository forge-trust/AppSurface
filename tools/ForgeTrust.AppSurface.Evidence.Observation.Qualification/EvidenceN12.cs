#if EVIDENCE_PRIVATE_N12
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Observation.Qualification;

/// <summary>Starts the private N12 same-image output holder after authenticated worker collection.</summary>
/// <remarks>
/// The original worker remains responsible for admission, execution and its original deadline. This
/// fixture adds no command, input, authority or artifact access. Its child inherits the worker's output
/// handles, reports only its PID, and then remains alive until unit termination or the bounded fallback.
/// </remarks>
internal static class EvidenceN12
{
    private const string OutputHolderRole = "--evidence-private-n12-output-holder";
    private static readonly TimeSpan MaximumHold = TimeSpan.FromMinutes(4);

    /// <summary>Starts the current executable image with only the private output-holder role.</summary>
    /// <remarks>The child inherits the current process output handles and receives no shell or environment overrides.</remarks>
    /// <exception cref="InvalidOperationException">The current process is outside the private Linux worker image or the child cannot start.</exception>
    internal static void StartDescendant()
    {
        RequirePrivateWorker();
        var host = Environment.ProcessPath;
        var entry = Assembly.GetEntryAssembly()?.Location;
        if (string.IsNullOrEmpty(host) || !Path.IsPathFullyQualified(host)
            || string.IsNullOrEmpty(entry) || !Path.IsPathFullyQualified(entry))
            throw Rejected();

        var start = new ProcessStartInfo(host) { UseShellExecute = false };
        if (string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(entry);
        start.ArgumentList.Add(OutputHolderRole);
        using var child = Process.Start(start) ?? throw Rejected();
    }

    /// <summary>Recognizes the one exact private child invocation before ordinary process-role dispatch.</summary>
    /// <param name="arguments">The unmodified executable arguments.</param>
    /// <returns>True only for the single private output-holder switch.</returns>
    internal static bool IsOutputHolderRole(IReadOnlyList<string> arguments) =>
        arguments.Count == 1 && string.Equals(arguments[0], OutputHolderRole, StringComparison.Ordinal);

    /// <summary>Writes the child's single readiness frame and holds inherited output for bounded unit observation.</summary>
    /// <returns>Zero after the bounded fallback; one when the private runtime checks fail.</returns>
    /// <remarks>No worker command, control channel, filesystem input or artifact allocation runs in this role.</remarks>
    internal static async Task<int> HoldOutputAsync()
    {
        try
        {
            RequirePrivateWorker();
            using var output = Console.OpenStandardOutput();
            using var error = Console.OpenStandardError();
            var frame = LinuxDescendantFrame.Encode(checked((uint)Environment.ProcessId));
            await error.WriteAsync(frame).ConfigureAwait(false);
            await error.FlushAsync().ConfigureAwait(false);
            await Task.Delay(MaximumHold).ConfigureAwait(false);
            return 0;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException
            or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return 1;
        }
    }

    private static void RequirePrivateWorker()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64
            || !LinuxProcessIdentity.IsUnprivilegedHolder || Environment.ProcessId <= 0)
            throw Rejected();
    }

    private static InvalidOperationException Rejected() =>
        new("The private N12 output-holder fixture could not start.");
}
#endif
