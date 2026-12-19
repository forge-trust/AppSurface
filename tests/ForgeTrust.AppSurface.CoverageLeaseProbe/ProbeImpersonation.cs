using System.Diagnostics;
using System.Text.Json;
using ForgeTrust.AppSurface.Testing;

/// <summary>Handles explicitly configured SDK and Git impersonation by renamed test apphosts.</summary>
internal static class ProbeImpersonation
{
    /// <summary>Runs the SDK probe when the apphost name and environment select it.</summary>
    /// <returns>The exit code, or <see langword="null" /> when dispatch should continue.</returns>
    internal static async Task<int?> TryRunSdkAsync()
    {
        // A separately opted-in renamed apphost exercises SDK identity failures without replacing a real SDK.
        if (!string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase)
            || Environment.GetEnvironmentVariable("APPSURFACE_IDENTITY_SDK_PROBE_ROOT") is not { Length: > 0 } sdkProbeRoot)
            return null;

        var mode = Environment.GetEnvironmentVariable("APPSURFACE_IDENTITY_SDK_PROBE_MODE");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(sdkProbeRoot, "sdk-probe.observed"), mode);
        if (mode == "count")
            await File.AppendAllTextAsync(TestPathUtils.PathUnder(sdkProbeRoot, "sdk-probe.invocations"), "query\n");
        if (mode == "pipe-holder")
        {
            await PublishPidAsync(sdkProbeRoot, "sdk-probe.child-pid");
            await WaitForStopAsync(sdkProbeRoot, "stop-sdk-probe", TimeSpan.FromSeconds(45));
            return 0;
        }
        if (mode == "root-exits-with-pipe-child")
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            start.Environment["APPSURFACE_IDENTITY_SDK_PROBE_MODE"] = "pipe-holder";
            using var child = Process.Start(start) ?? throw new InvalidOperationException("The SDK pipe-holder probe did not start.");
            await PublishPidAsync(sdkProbeRoot, "sdk-probe.root-pid");
            await Console.Out.WriteLineAsync("10.0.402");
            return 0;
        }
        if (mode == "deadline")
        {
            var attempted = TestPathUtils.PathUnder(sdkProbeRoot, "sdk-probe.deadline-started");
            // Model a timed-out initial discovery followed by an unavailable SDK, without repeating a long wait.
            if (File.Exists(attempted)) return 17;
            await File.WriteAllTextAsync(attempted, "started");
        }
        if (mode is "cancel" or "deadline")
        {
            await PublishPidAsync(sdkProbeRoot, "sdk-probe.pid");
            await WaitForStopAsync(sdkProbeRoot, "stop-sdk-probe", TimeSpan.FromSeconds(45));
            return 0;
        }
        if (mode == "nonzero")
        {
            await Console.Error.WriteAsync("private-sdk-probe-error-marker");
            return 17;
        }
        if (mode is "excessive-stdout" or "excessive-stderr")
        {
            var writer = mode == "excessive-stdout" ? Console.Out : Console.Error;
            var block = new string('x', 64 * 1024);
            for (var index = 0; index < 66; index++)
                await writer.WriteAsync(block);
            return 0;
        }
        if (mode == "blank") return 0;
        if (mode == "long")
        {
            await Console.Out.WriteLineAsync(new string('1', 129));
            return 0;
        }
        if (mode is "change" or "fail-after-first")
        {
            var marker = TestPathUtils.PathUnder(sdkProbeRoot, "sdk-probe.first-query");
            var first = !File.Exists(marker);
            if (first) await File.WriteAllTextAsync(marker, "queried");
            if (!first && mode == "fail-after-first") return 17;
            await Console.Out.WriteLineAsync(first ? "10.0.402" : "10.0.403");
            return 0;
        }
        await Console.Out.WriteLineAsync("10.0.402");
        return 0;
    }

    /// <summary>Runs the Git probe when the apphost name and environment select it.</summary>
    /// <param name="args">The original Git arguments.</param>
    /// <returns>The exit code, or <see langword="null" /> when dispatch should continue.</returns>
    internal static async Task<int?> TryRunGitAsync(string[] args)
    {
        // A renamed copy of this test-only apphost stands in for Git, so identity tests can verify bounded
        // process output and actual cancellation/exit without depending on a shell or a real repository's size.
        if (!string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "git", StringComparison.OrdinalIgnoreCase)
            || Environment.GetEnvironmentVariable("APPSURFACE_IDENTITY_GIT_PROBE_ROOT") is not { Length: > 0 } gitProbeRoot)
            return null;

        var mode = Environment.GetEnvironmentVariable("APPSURFACE_IDENTITY_GIT_PROBE_MODE");
        if (await TryRunGitInventoryAsync(args, gitProbeRoot, mode) is { } inventoryResult) return inventoryResult;
        if (mode is "namespace-missing" or "namespace-linked")
        {
            await Console.Out.WriteLineAsync(args.Contains("--show-toplevel", StringComparer.Ordinal)
                ? gitProbeRoot : TestPathUtils.PathUnder(gitProbeRoot, ".git"));
            return 0;
        }
        if (mode == "cancel")
        {
            await PublishPidAsync(gitProbeRoot, "git-probe.pid");
            await WaitForStopAsync(gitProbeRoot, "stop-git-probe", TimeSpan.FromSeconds(30));
            return 0;
        }
        if (mode == "invalid-utf8")
        {
            await Console.OpenStandardOutput().WriteAsync(new byte[] { 0xff });
            return 0;
        }
        if (mode == "stderr-limit")
        {
            await Console.Error.WriteAsync(new string('e', 64 * 1024 + 1));
            await Console.Out.WriteLineAsync(gitProbeRoot);
            return 0;
        }
        if (mode is "stdout-limit" or "stdout-boundary")
        {
            await Console.Out.WriteAsync(new string('x', 16 * 1024 * 1024 + (mode == "stdout-limit" ? 2 : 1)));
            return 0;
        }
        await Console.Error.WriteAsync("private-git-probe-error-marker");
        return 17;
    }

    /// <summary>Publishes a complete PID record by moving its closed temporary sibling.</summary>
    private static async Task PublishPidAsync(string root, string fileName)
    {
        var pid = TestPathUtils.PathUnder(root, fileName);
        var pending = TestPathUtils.PathUnder(root, fileName + ".part");
        await File.WriteAllTextAsync(pending, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(pending, pid);
    }

    /// <summary>Waits for the fixture's cooperative stop marker within the supplied deadline.</summary>
    private static async Task WaitForStopAsync(string root, string stopFile, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        while (!File.Exists(TestPathUtils.PathUnder(root, stopFile)))
        {
            // gstack-timing-ok: independently bounded fixture shutdown; tests assert actual process exit, not elapsed time.
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
        }
    }

    /// <summary>Handles Git inventory and common-directory queries when selected.</summary>
    private static async Task<int?> TryRunGitInventoryAsync(string[] args, string gitProbeRoot, string? mode)
    {
        if (mode == "inventory-collision") Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (mode is not null && (mode.StartsWith("inventory-", StringComparison.Ordinal)
            || mode.StartsWith("common-", StringComparison.Ordinal)))
        {
            if (args.Contains("--show-toplevel", StringComparer.Ordinal))
            {
                await Console.Out.WriteLineAsync(gitProbeRoot);
                return 0;
            }
            if (args.Contains("--git-common-dir", StringComparer.Ordinal))
            {
                var counter = TestPathUtils.PathUnder(gitProbeRoot, "git-probe-common-count");
                var count = File.Exists(counter) ? int.Parse(await File.ReadAllTextAsync(counter), System.Globalization.CultureInfo.InvariantCulture) : 0;
                await File.WriteAllTextAsync(counter, (count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                var common = mode == "common-flip" && count > 0 ? "common-b"
                    : mode == "common-loss" && count > 0 ? "missing-common" : "common-a";
                await Console.Out.WriteLineAsync(TestPathUtils.PathUnder(gitProbeRoot, common));
                return 0;
            }
            if (args.Contains("--stage", StringComparer.Ordinal))
            {
                if (mode == "inventory-delete") File.Delete(TestPathUtils.PathUnder(gitProbeRoot, "input.txt"));
                return 0;
            }
            var listingCounter = TestPathUtils.PathUnder(gitProbeRoot, "git-probe-listing-count");
            var listings = File.Exists(listingCounter) ? int.Parse(await File.ReadAllTextAsync(listingCounter), System.Globalization.CultureInfo.InvariantCulture) : 0;
            await File.WriteAllTextAsync(listingCounter, (listings + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            var files = JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(TestPathUtils.PathUnder(gitProbeRoot, "git-probe-files.json")))!;
            if (mode == "inventory-change" && listings > 0)
            {
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(gitProbeRoot, "added.txt"), "added after input hashing");
                files = [.. files, "added.txt"];
            }
            await Console.Out.WriteAsync(string.Join('\0', files) + "\0");
            return 0;
        }

        return null;
    }
}
