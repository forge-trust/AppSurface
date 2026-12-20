using System.Diagnostics;
using System.Text;
using ForgeTrust.AppSurface.Testing;
using static ProbeProcess;

/// <summary>Runs process I/O and foreground-tree scenarios for test fixtures.</summary>
internal static class ProcessProbe
{
    /// <summary>Executes a process probe mode and returns its exit code.</summary>
    /// <param name="processArgs">The mode and its arguments, excluding the process command.</param>
    internal static async Task<int> RunAsync(string[] processArgs)
    {
        const int maximumOutputBytes = 16 * 1024 * 1024;
        if (processArgs.Length == 0)
        {
            Console.Error.WriteLine("A process probe mode is required.");
            return 64;
        }

        switch (processArgs[0])
        {
            case "echo-env" when processArgs.Length == 3:
                {
                    var prefix = string.Concat(
                        Environment.GetEnvironmentVariable(processArgs[1]) ?? "unset",
                        "|",
                        Environment.GetEnvironmentVariable(processArgs[2]) ?? "unset",
                        "|");
                    var output = Console.OpenStandardOutput();
                    await output.WriteAsync(Encoding.UTF8.GetBytes(prefix));
                    await Console.OpenStandardInput().CopyToAsync(output);
                    await output.FlushAsync();
                    return 0;
                }
            case "streams" when processArgs.Length == 2 && TryReadOutputCount(processArgs[1], maximumOutputBytes, out var streamBytes):
                await Task.WhenAll(
                    WritePatternAsync(Console.OpenStandardOutput(), (byte)'o', streamBytes),
                    WritePatternAsync(Console.OpenStandardError(), (byte)'e', streamBytes));
                return 0;
            case "stdout" when processArgs.Length == 2 && TryReadOutputCount(processArgs[1], maximumOutputBytes, out var standardOutputBytes):
                await WritePatternAsync(Console.OpenStandardOutput(), (byte)'x', standardOutputBytes);
                return 0;
            case "stderr" when processArgs.Length == 2 && TryReadOutputCount(processArgs[1], maximumOutputBytes, out var standardErrorBytes):
                await WritePatternAsync(Console.OpenStandardError(), (byte)'e', standardErrorBytes);
                return 0;
            case "flood" when processArgs.Length == 1:
                await WritePatternAsync(Console.OpenStandardOutput(), (byte)'f', maximumOutputBytes);
                await Task.Delay(Timeout.InfiniteTimeSpan);
                return 0;
            case "invalid-utf8" when processArgs.Length == 1:
                await Console.OpenStandardOutput().WriteAsync(new byte[] { 0xFF });
                return 0;
            case "replacement" when processArgs.Length == 1:
                await Console.OpenStandardOutput().WriteAsync(new byte[] { 0xEF, 0xBF, 0xBD });
                return 0;
            case "foreground" when processArgs is [_, var pidPath, "gated" or "immediate"]:
                // The runner owns the entire foreground tree, including inherited output handles.
                using (var child = Process.Start(StartProbe("process", "foreground-child", pidPath, processArgs[2]))
                    ?? throw new InvalidOperationException("The foreground child did not start."))
                {
                    await child.WaitForExitAsync();
                    return child.ExitCode;
                }
            case "foreground-child" when processArgs is [_, _, "gated" or "immediate"]:
                await RunForegroundChildAsync(processArgs[1], processArgs[2] == "gated");
                return 0;
            case "hold" when processArgs.Length == 2:
                await File.WriteAllTextAsync(processArgs[1], "ready");
                await Console.OpenStandardOutput().WriteAsync("ready"u8.ToArray());
                await Console.OpenStandardOutput().FlushAsync();
                await Task.Delay(Timeout.InfiniteTimeSpan);
                return 0;
            default:
                Console.Error.WriteLine("Unsupported process probe mode or arguments.");
                return 64;
        }
    }

    // process foreground <child.pid> <immediate|gated> waits for this real descendant.
    // Only the child publishes its PID, so readiness proves both processes started. Gated
    // publication lets the test inspect the closed pending file before the atomic move.
    static async Task RunForegroundChildAsync(string pidPath, bool gated)
    {
        var pending = SiblingPath(pidPath, ".pending");
        await File.WriteAllTextAsync(pending, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (gated)
        {
            await File.WriteAllTextAsync(SiblingPath(pidPath, ".written"), "written");
            var release = SiblingPath(pidPath, ".release");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!File.Exists(release))
                await Task.Delay(10, deadline.Token);
        }

        File.Move(pending, pidPath);
        // Bound the lifetime even if the test host dies before it can cancel the runner.
        await Task.Delay(TimeSpan.FromSeconds(30));
    }

    static string SiblingPath(string path, string extension)
        => TestPathUtils.PathUnder(Path.GetDirectoryName(Path.GetFullPath(path))!,
            Path.GetFileNameWithoutExtension(path) + extension);

    static bool TryReadOutputCount(string value, int maximum, out int count)
        => int.TryParse(value, out count) && count >= 0 && count <= maximum;

    static async Task WritePatternAsync(Stream stream, byte value, int byteCount)
    {
        var buffer = new byte[Math.Min(8192, Math.Max(1, byteCount))];
        Array.Fill(buffer, value);
        var remaining = byteCount;
        while (remaining > 0)
        {
            var writeCount = Math.Min(buffer.Length, remaining);
            await stream.WriteAsync(buffer.AsMemory(0, writeCount));
            remaining -= writeCount;
        }

        await stream.FlushAsync();
    }
}
