using ForgeTrust.AppSurface.Evidence.Coverage;

// Preserve impersonation precedence for renamed apphosts before interpreting probe commands.
if (await ProbeImpersonation.TryRunSdkAsync() is { } sdkResult) return sdkResult;
if (await ProbeImpersonation.TryRunGitAsync(args) is { } gitResult) return gitResult;

if (args.Length == 1 && args[0] == "environment-clear")
{
    const string sentinel = "APPSURFACE_EVIDENCE_CHILD_ENVIRONMENT_CLEAR_SENTINEL";
    return Environment.GetEnvironmentVariable(sentinel) is null ? 1 : 0;
}

if (args.Length > 0 && args[0].StartsWith("settlement-", StringComparison.Ordinal))
{
    return args[0] switch
    {
        "settlement-holder" when args.Length == 6 => await SettlementProbe.RunHolderAsync(args[1], args[2], args[3], args[4], args[5]),
        "settlement-contender" when args.Length == 5 => await SettlementProbe.RunContenderAsync(args[1], args[2], args[3], args[4]),
        "settlement-fresh-domain" when args.Length == 5 => await SettlementProbe.RunFreshDomainAsync(args[1], args[2], args[3], args[4]),
        "settlement-child-client" when args.Length == 2 => await SettlementProbe.RunChildClientAsync(args[1]),
        "settlement-independent-heartbeat-root" when args.Length == 2 => await SettlementProbe.RunIndependentHeartbeatRootAsync(args[1]),
        "settlement-independent-heartbeat-root-exits" when args.Length == 2 => await SettlementProbe.RunIndependentHeartbeatRootAsync(args[1], exitBeforeChild: true),
        "settlement-enrolled-heartbeat" when args.Length == 2 => await SettlementProbe.RunEnrolledHeartbeatAsync(args[1]),
        "settlement-heartbeat-child" when args.Length == 2 => await SettlementProbe.RunHeartbeatChildAsync(args[1]),
        _ => SettlementProbe.Usage(),
    };
}

if (args.Length > 0 && args[0] == "process")
{
    return await ProcessProbe.RunAsync(args[1..]);
}

if (args.Length is not (3 or 4) || args[0] is not ("hold" or "try") || args[2] is not ("shared" or "exclusive"))
{
    Console.Error.WriteLine("Usage: <hold|try> <existing-output-directory> <shared|exclusive> [private-candidate-lock-domain]");
    return 64;
}

var exclusive = args[2] == "exclusive";
var candidateDomain = args.Length == 4 ? args[3] : null;
if (args[0] == "try")
{
    try
    {
        using var lease = CoverageArtifactOperationLease.Acquire(args[1], exclusive, windowsLockRoot: candidateDomain);
        Console.WriteLine("acquired");
        return 0;
    }
    catch (CoverageExecutionException)
    {
        Console.WriteLine("busy");
        return 2;
    }
}

using (CoverageArtifactOperationLease.Acquire(args[1], exclusive, windowsLockRoot: candidateDomain))
{
    Console.WriteLine("acquired");
    Console.Out.Flush();
    _ = await Console.In.ReadLineAsync();
}

return 0;
