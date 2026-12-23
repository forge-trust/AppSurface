using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>Determines whether to create, read or revoke a publication under the controller lease.</summary>
internal enum ProtectedTestOperation
{
    /// <summary>Claim a fresh build workspace after validating the job configuration.</summary>
    Prepare,
    /// <summary>Inspect a prepared build without changing the current publication.</summary>
    Read,
    /// <summary>Revoke the current publication immediately on acquiring the existing lease.</summary>
    Run,
}

/// <summary>
/// Exclusive, job-local authority for the protected test workspace. Only source, feed, packages and
/// per-phase scratch are mounted in children. Pins and completed results stay outside those mounts.
/// </summary>
internal sealed class ProtectedTestJob : IDisposable
{
    private readonly FileStream _lease;
    internal string Checkout { get; }
    internal string State { get; }
    internal string Feed { get; }
    internal string Source => PathUtils.PathUnder(State, "source");
    internal string Packages => PathUtils.PathUnder(State, "packages");
    internal TestBuildIdentity Identity { get; }
    internal IChildProcessRunner Runner { get; }
    private string ResultPin => PathUtils.PathUnder(State, "result.pin");

    /// <summary>Exclusive launch marker outside child mounts. A leftover marker invalidates this worker.</summary>
    internal string ContainerMarker => PathUtils.PathUnder(State, "active-container");

    /// <summary>Creates or opens the trusted workspace, never a directory named by the record.</summary>
    internal ProtectedTestJob(string checkout, ProtectedTestOperation operation, Func<string, string?> get, IChildProcessRunner runner)
    {
        Runner = runner;
        Checkout = Path.GetFullPath(checkout);
        State = External("APPSURFACE_TEST_STATE");
        TestBuildInventory.RequireDisjoint(Checkout, State);
        var leasePath = PathUtils.PathUnder(State, "controller.lock");
        TestBuildInventory.CheckAncestors(leasePath);
        if (operation == ProtectedTestOperation.Prepare)
        {
            (Identity, Feed) = ReadInputs();
            TestBuildInventory.Claim(State);
            _lease = new FileStream(leasePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        }
        else
        {
            _lease = new FileStream(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            try
            {
                if (operation == ProtectedTestOperation.Run)
                    BeginRun();
                (Identity, Feed) = ReadInputs();
            }
            catch
            {
                _lease.Dispose();
                throw;
            }
        }

        (TestBuildIdentity, string) ReadInputs()
        {
            var identity = TestBuildIdentity.Read(get);
            var feed = External("APPSURFACE_TEST_FEED");
            TestBuildInventory.RequireDisjoint(Checkout, State, feed);
            return (identity, feed);
        }

        string External(string name)
        {
            var value = TestBuildIdentity.Required(get, name);
            if (!Path.IsPathFullyQualified(value))
                throw TestBuildRecordReader.Failure("workspace");
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        }
    }

    /// <summary>Invalidates the previous publication before resolving a new run, including failed attempts.</summary>
    internal void BeginRun() => File.Delete(ResultPin);

    /// <summary>Checks that a published file or directory cannot alias any build input or controller state.</summary>
    internal void CheckExternal(string path) => TestBuildInventory.RequireDisjoint(Checkout, State, Feed, path);

    /// <summary>Requires a clean protected commit, including no ignored inputs. The event SHA is irrelevant.</summary>
    internal async Task<string> CheckRevisionAsync(CancellationToken token)
    {
        var head = await GitAsync(["rev-parse", "--verify", "HEAD"], token).ConfigureAwait(false);
        if (head != Identity.Revision || (await GitAsync(
                ["status", "--porcelain=v1", "--untracked-files=all", "--ignored"], token).ConfigureAwait(false)).Length != 0)
            throw TestBuildRecordReader.Failure("protected checkout");
        var tree = await GitAsync(["rev-parse", "--verify", "HEAD^{tree}"], token).ConfigureAwait(false);
        if (!TestBuildIdentity.IsDigest(tree, 40))
            throw TestBuildRecordReader.Failure("protected tree");
        return tree;
    }

    private async Task<string> GitAsync(string[] args, CancellationToken token)
    {
        var result = await Runner.RunAsync(new ChildProcessRequest("git", args, Checkout), token).ConfigureAwait(false);
        if (!result.Started || result.ExitCode != 0 || result.OutputIncomplete)
            throw TestBuildRecordReader.Failure("checkout inspection");
        return result.StandardOutput.TrimEnd('\r', '\n');
    }

    /// <summary>Measures the entire publication, including names, and binds its location and expected build.</summary>
    private async Task<string> ResultDigestAsync(string directory, string buildPin, CancellationToken token)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        CheckExternal(root);
        await TestBuildInventory.CheckTreeAsync(root, Runner, token).ConfigureAwait(false);
        var files = await TestBuildInventory.CaptureAsync(root, token).ConfigureAwait(false);
        return EvidenceDigest.CanonicalSha256(new { Identity, root, buildPin, files });
    }

    /// <summary>Publishes the result pin last. A cancelled or partial publication cannot verify.</summary>
    internal async Task PublishAsync(string directory, string buildPin, CancellationToken token)
    {
        CheckBuildPin(buildPin);
        var digest = await ResultDigestAsync(directory, buildPin, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        WritePin(ResultPin, digest);
    }

    /// <summary>Checks custody before parsing a result. Only the exact manifest in this publication is admissible.</summary>
    internal async Task CheckResultAsync(string manifest, string buildPin, CancellationToken token)
    {
        if (Path.GetFileName(manifest) != EvidenceRunOutput.ManifestFileName)
            throw TestBuildRecordReader.Failure("result location");
        var expected = ReadPin(ResultPin);
        var actual = await ResultDigestAsync(Path.GetDirectoryName(Path.GetFullPath(manifest))!, buildPin, token)
            .ConfigureAwait(false);
        if (actual != expected)
            throw TestBuildRecordReader.Failure("result pin");
    }

    /// <summary>Pins the exact build record in trusted state, independently of the workflow-supplied pin.</summary>
    internal void PinBuild(string digest) => WritePin(PathUtils.PathUnder(State, "build.pin"), digest);

    /// <summary>Requires the supplied expected digest to belong to this preparation and attempt.</summary>
    internal void CheckBuildPin(string digest)
    {
        if (File.Exists(ContainerMarker))
            throw TestBuildRecordReader.Failure("unconfirmed container teardown");
        if (ReadPin(PathUtils.PathUnder(State, "build.pin")) != digest)
            throw TestBuildRecordReader.Failure("job pin");
    }

    private static string ReadPin(string file) => Convert.ToHexStringLower(TestBuildInventory.Read(file, 32));

    private static void WritePin(string file, string digest)
    {
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Convert.FromHexString(digest));
    }

    /// <summary>Releases this command's exclusive ownership. The job retains its snapshot through verification.</summary>
    public void Dispose() => _lease.Dispose();
}
