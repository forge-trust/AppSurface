using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;

// Live qualification runs only in an independent host-owned directory on a native Linux worker.
// Approval, ingress controls, scan gates, server readiness and acceptance stay with that host.
internal static class Native
{
    internal static async Task RunAsync(string stage)
    {
        var platform = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "linux/amd64",
            Architecture.Arm64 => "linux/arm64",
            _ => throw new PlatformNotSupportedException()
        };
        if (!OperatingSystem.IsLinux() || RuntimeInformation.OSArchitecture != RuntimeInformation.ProcessArchitecture
            || Required("TARGET") != platform || stage is not ("acquire" or "build" or "rebuild"))
            throw new PlatformNotSupportedException("Require an approved native Linux target and stage.");

        var seed = KeycloakCanonicalJson.ReadRecipe(File.ReadAllBytes("seed.json"));
        var trust = KeycloakCanonicalJson.ReadPolicy(File.ReadAllBytes(Required("TRUST_FILE")));
        var update = RuntimeUpdatePolicy.Read(File.ReadAllBytes("update.json"));
        var profile = seed.Operations.OfType<KeycloakOperation.RuntimeProfileOperation>().Single().Profile;
        var arch = platform == "linux/amd64" ? "x86_64" : "aarch64";
        if (seed.SourceImage.Platform != platform || seed.KeycloakVersion != "26.8.2"
            || seed.SourceImage.Index != "sha256:7e66a96e4739239070aeaf72e4c5decf0f7f682cfc725b9f7ea2b336eaba38b3"
            || profile.RuntimeOciIdentities.Single().Digest != "sha256:600e99e39da14b6a909027a924136c423e9334cb7347a8a77d5908bdaa3011b7"
            || update.Repository != $"https://dl-cdn.alpinelinux.org/alpine/v3.24/main/{arch}/"
            || update.Packages.Any(p => p.Mode != "MinimumVersion" || p.Version != (p.Origin switch
            { "busybox" => "1.37.0-r34", "openssl" => "3.5.10-r0", "zlib" => "1.4-r0", _ => null })))
            throw new InvalidDataException("Require the reviewed target, live index, image pins and six qualification floors.");

        var journal = Required("PROTECTED_ROOT");
        var app = Required("APPLICATION");
        var acceptance = Required("PRIOR_RECEIPT") is "explicit-first-use"
            ? RuntimeAcceptance.FirstUse(journal, app, profile.Id, platform)
            : RuntimeAcceptance.Resume(journal, app, profile.Id, platform, Required("PRIOR_RECEIPT"));
        var version = Required("VERSION");
        var revision = Required("SOURCE_REVISION");
        var host = RuntimeInformation.RuntimeIdentifier;
        if (stage == "acquire")
        {
            var files = Directory.GetFiles("fixed").ToDictionary(x => Path.GetFileName(x)!, StringComparer.Ordinal);
            var inputs = KeycloakCaptureInputs.Create(update.SeedRecipeSha256, seed.MaterialReferences
                .Where(x => files.ContainsKey(x.Id)).Select(m => new KeycloakLocalInputBinding(m.Id, files[m.Id], m.Sha256, m.MaxBytes)));
            using var candidate = await KeycloakSecurity.AcquireRuntimePackagesAsync(seed, trust, inputs, update, acceptance);
            using var capture = await KeycloakSecurity.CaptureAsync(candidate, trust, "archive");
            using var preview = JsonDocument.Parse(candidate.WritePreview());
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                version,
                revision,
                host,
                platform,
                capture.ResolutionDigest,
                capture.Digest,
                preview = preview.RootElement
            }));
            return;
        }

        using var plan = await KeycloakSecurity.ReopenRuntimeAsync("archive", Required("RESOLUTION_DIGEST"), trust, acceptance);
        var context = await KeycloakSecurity.MaterializeAsync(plan, stage + "-context");
        var tag = Required("LOCAL_TAG");
        var start = new ProcessStartInfo("docker") { UseShellExecute = false, WorkingDirectory = context.DirectoryPath };
        foreach (var argument in context.CreateDockerBuildArguments(tag))
            start.ArgumentList.Add(argument);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(300));
        using var docker = Process.Start(start) ?? throw new InvalidOperationException();
        try { await docker.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) when (!docker.HasExited) { docker.Kill(entireProcessTree: true); throw; }
        if (docker.ExitCode != 0)
            throw new InvalidOperationException("Offline Docker build failed.");
        var image = await KeycloakSecurity.ResolveLocalImageAsync(plan, tag);
        var evidence = await KeycloakSecurity.InspectAsync(plan, image);
        await evidence.WriteAsync(stage + "-inspection.json");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            version,
            revision,
            host,
            platform,
            plan.ResolutionDigest,
            plan.RecipeDigest,
            plan.PolicyDigest,
            planDigest = plan.Digest,
            contextDigest = context.Digest,
            image,
            evidence.Outcome
        }));
    }

    private static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value : throw new InvalidOperationException("Missing host input " + name);
}
