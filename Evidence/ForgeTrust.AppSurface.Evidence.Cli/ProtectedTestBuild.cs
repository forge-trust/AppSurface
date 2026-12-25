using System.Diagnostics;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;
using static ForgeTrust.AppSurface.Evidence.Cli.TestBuildRecordReader;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>
/// Controller for a single protected Release build. Every child gets its own sealed phase. The normal
/// project runner supplies the filter, listing parser, TRX reader and reconciliation rules.
/// </summary>
/// <remarks>
/// Protected checkout -> snapshot -> restore -> build -> seal -> pin record
///   -> explain / run -> publish result pin -> verify live files and receipt.
/// Children never mount the job root. Only this controller moves the TRX into private producer scratch.
/// The workflow removes the job directory after the last verification, even on cancellation.
/// </remarks>
internal sealed class ProtectedTestBuild : IChildProcessRunner
{
    private readonly ProtectedTestJob _job;
    private readonly EvidenceTestProject _project;
    private readonly string[] _directories;
    private readonly HashSet<string> _mounts;
    private readonly ProtectedTestSandbox _sandbox;
    private readonly string _directory;
    private TestBuildRecord? _record;
    private string _pin = "";
    private string _recordPath = "";
    private string _phase = "setup";
    private readonly Stopwatch _checks = new();
    // Only image queries are memoized, and only for this controller invocation. Local files and the
    // dependency graph are read again at every boundary. Verification starts with a fresh controller.
    private readonly Dictionary<string, string> _imageReads = new(StringComparer.Ordinal);
    private int _cachedCharacters;

    internal EvidencePlan Plan { get; private set; }
    internal string Source => _job.Source;
    internal long CheckMilliseconds => _checks.ElapsedMilliseconds;
    internal PrebuiltTestExecution Execution => new(Plan.TestBuild!, Record.Graph[0].Framework, this);
    private TestBuildRecord Record => _record ?? throw Failure("missing record");

    private ProtectedTestBuild(ProtectedTestJob job, EvidencePlan plan, TestBuildFile[] sourceFiles)
    {
        _job = job;
        Plan = plan;
        _project = Project(plan);
        _directory = TestBuildGraph.DirectoryOf(_project.Path);
        _directories = TestBuildGraph.Directories(sourceFiles, _project.Path);
        _mounts = TestBuildGraph.Mounts(_directories);
        _sandbox = new ProtectedTestSandbox(job.Identity.Image, job.Source, job.Packages, job.Feed, _directories, job.Runner)
        {
            ContainerMarker = job.ContainerMarker,
        };
    }

    /// <summary>Prepares a record only after the build, inventory and all independent boundary checks pass.</summary>
    internal static async Task<(string Pin, TestBuildRecord Record)> PrepareAsync(
        ProtectedTestJob job, EvidencePlan plan, string output, bool locked, CancellationToken token)
    {
        Project(plan);
        job.CheckExternal(output);
        TestBuildInventory.Claim(output);
        var tree = await job.CheckRevisionAsync(token).ConfigureAwait(false);
        var sourceFiles = await InspectAsync(job, job.Checkout, token, checkout: true).ConfigureAwait(false);
        var controller = new ProtectedTestBuild(job, plan, sourceFiles);
        try
        {
            Directory.CreateDirectory(job.Source);
            Directory.CreateDirectory(job.Packages);
            TestBuildInventory.Snapshot(job.Checkout, job.Source, sourceFiles, token);
            foreach (var mount in controller._mounts)
                Directory.CreateDirectory(PathUtils.PathUnder(job.Source, mount));
            var record = await controller.BuildAsync(tree, EvidenceDigest.CanonicalSha256(sourceFiles), locked, token)
                .ConfigureAwait(false);
            var bytes = EvidenceCanonicalJson.Serialize(record);
            if (bytes.Length > EvidenceCanonicalJson.MaximumInputBytes)
                throw Failure("record size");
            var pin = EvidenceDigest.Sha256(bytes);
            var path = PathUtils.PathUnder(output, "test-build.json");
            await File.WriteAllBytesAsync(path, bytes, token).ConfigureAwait(false);
            job.PinBuild(pin);
            return (pin, record);
        }
        catch (Exception e) when (IsInputError(e))
        {
            throw Failure(controller._phase);
        }
    }

    /// <summary>Checks a protected record and live input/output closure without restoring, building or testing.</summary>
    internal static async Task<ProtectedTestBuild> OpenAsync(
        ProtectedTestJob job, EvidencePlan plan, string recordPath, string pin, CancellationToken token)
    {
        Project(plan);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(plan.Profile.Producers[0].TimeoutSeconds));
        try
        {
            return await ValidateAsync(job, plan, recordPath, pin, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw Failure("verification timeout");
        }
    }

    private static async Task<ProtectedTestBuild> ValidateAsync(
        ProtectedTestJob job, EvidencePlan plan, string recordPath, string pin, CancellationToken token)
    {
        job.CheckExternal(recordPath);
        job.CheckBuildPin(pin);
        var record = Read(TestBuildInventory.Read(recordPath), pin, job.Identity, plan);
        var bound = Bind(plan, record, pin);
        var sourceFiles = await InspectAsync(job, job.Checkout, token, checkout: true).ConfigureAwait(false);
        var controller = new ProtectedTestBuild(job, bound, sourceFiles)
        {
            _record = record,
            _pin = pin,
            _recordPath = recordPath,
        };
        try
        {
            await controller.ProbeAsync(token).ConfigureAwait(false);
            await controller.CheckAsync(token).ConfigureAwait(false);
            await controller.RequireGraphAsync(record.Graph, token).ConfigureAwait(false);
            return controller;
        }
        catch (Exception e) when (IsInputError(e))
        {
            throw Failure(controller._phase);
        }
    }

    private async Task ProbeAsync(CancellationToken token)
    {
        _phase = "worker isolation";
        _checks.Start();
        await ScratchAsync(async path =>
        {
            await _sandbox.ProbeAsync(path, token).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        _checks.Stop();
    }

    private async Task<TestBuildRecord> BuildAsync(string tree, string sourceHash, bool locked, CancellationToken token)
    {
        var feedHash = await DigestAsync(_job.Feed, token).ConfigureAwait(false);
        await ProbeAsync(token).ConfigureAwait(false);
        await CheckSourceAsync(sourceHash, token).ConfigureAwait(false);
        var initial = await EvaluateAsync(false, token).ConfigureAwait(false);
        var assembly = PathUtils.PathUnder("/src", initial[0].Assembly);
        var name = Path.GetFileName(_project.Path);
        var watch = Stopwatch.StartNew();
        await BuildStepAsync("restore", ["restore", name, "-p:Configuration=Release", "--source", "/feed",
            "-p:NuGetAudit=false", .. locked ? new[] { "--locked-mode" } : Array.Empty<string>()], assembly, token).ConfigureAwait(false);
        var restoreMs = watch.ElapsedMilliseconds;

        _phase = "restored inputs";
        var packages = await DigestAsync(_job.Packages, token).ConfigureAwait(false);
        await CheckSourceAsync(sourceHash, token).ConfigureAwait(false);
        if (_mounts.Where(m => Path.GetFileName(m) == "bin")
            .Any(m => Directory.EnumerateFileSystemEntries(PathUtils.PathUnder(Source, m)).Any()))
            throw Failure("unexpected prior binaries");
        await RequireGraphAsync(initial, token).ConfigureAwait(false);
        watch.Restart();
        await BuildStepAsync("build", ["build", name, "-c", "Release", "--no-restore"], assembly, token).ConfigureAwait(false);
        var buildMs = watch.ElapsedMilliseconds;

        _phase = "sealing";
        watch.Restart();
        var (outputs, intermediates) = await BuildFilesAsync(token).ConfigureAwait(false);
        var (runtime, native) = await ResolveAsync(initial[0], token).ConfigureAwait(false);
        await CheckInputsAsync(tree, sourceHash, feedHash, packages, token).ConfigureAwait(false);
        return new TestBuildRecord(
            Version: 1,
            Identity: _job.Identity,
            Tree: tree,
            PolicySha256: Plan.PolicyDigest,
            Producer: Plan.Profile.Producers[0].Id,
            SelectionSha256: Selection(Plan),
            Configuration: "Release",
            Platform: "linux-arm64",
            Locked: locked,
            EnvironmentSha256: EnvironmentHash(),
            SourceSha256: sourceHash,
            FeedSha256: feedHash,
            PackagesSha256: packages,
            IntermediatesSha256: intermediates,
            Graph: initial,
            RuntimeSha256: runtime,
            NativeSha256: native,
            Outputs: outputs,
            RestoreMilliseconds: restoreMs,
            BuildMilliseconds: buildMs,
            InventoryMilliseconds: watch.ElapsedMilliseconds);
    }

    private string EnvironmentHash() => EvidenceDigest.CanonicalSha256(new
    {
        _job.Identity.Image,
        Controller = typeof(ProtectedTestBuild).Module.ModuleVersionId,
        Environment = ProtectedTestSandbox.FixedEnvironment,
        Mounts = _mounts.Order(StringComparer.Ordinal).ToArray(),
        WorkingDirectory = _directory,
        PackageRoot = "/packages",
    });

    private async Task BuildStepAsync(string phase, string[] args, string assembly, CancellationToken token)
    {
        _phase = phase;
        await ScratchAsync(async scratch =>
        {
            var response = await _sandbox.RunAsync(phase, _directory,
                [.. args, "--disable-build-servers", "-nodeReuse:false", "-tl:off", "--nologo", .. TestBuildObserver.Arguments(phase)],
                scratch, token).ConfigureAwait(false);
            if (!response.SucceededWithCompleteOutput)
                throw Failure(phase);
            _phase = phase + " observation";
            TestBuildObserver.Verify(scratch, phase, assembly, null);
            return true;
        }).ConfigureAwait(false);
    }

    private Task<TestBuildTarget[]> EvaluateAsync(bool restored, CancellationToken token)
    {
        _phase = "evaluation";
        return TestBuildGraph.EvaluateAsync(_project.Path, _directories, restored, (directory, args) =>
            ScratchAsync(scratch => _sandbox.RunAsync("evaluate", directory, args, scratch, token)));
    }

    private async Task RequireGraphAsync(TestBuildTarget[] expected, CancellationToken token)
    {
        var actual = await EvaluateAsync(true, token).ConfigureAwait(false);
        if (EvidenceDigest.CanonicalSha256(expected) != EvidenceDigest.CanonicalSha256(actual))
            throw Failure("project graph changed");
    }

    private async Task CheckAsync(CancellationToken token)
    {
        _checks.Start();
        _phase = "build binding";
        _job.CheckBuildPin(_pin);
        Read(TestBuildInventory.Read(_recordPath), _pin, _job.Identity, Plan);
        if (Record.EnvironmentSha256 != EnvironmentHash())
            throw Failure("worker environment");
        await CheckInputsAsync(Record.Tree, Record.SourceSha256, Record.FeedSha256, Record.PackagesSha256, token)
            .ConfigureAwait(false);
        var (outputs, intermediates) = await BuildFilesAsync(token).ConfigureAwait(false);
        if (!outputs.SequenceEqual(Record.Outputs))
            throw Failure("output inventory mismatch");
        if (intermediates != Record.IntermediatesSha256)
            throw Failure("intermediate inventory mismatch");
        var (runtime, native) = await ResolveAsync(Record.Graph[0], token).ConfigureAwait(false);
        if (runtime != Record.RuntimeSha256 || native != Record.NativeSha256)
            throw Failure("runtime identity");
        _checks.Stop();
    }

    private async Task CheckInputsAsync(string tree, string sourceHash, string feed, string packages, CancellationToken token)
    {
        _phase = "input inventory";
        if (await _job.CheckRevisionAsync(token).ConfigureAwait(false) != tree
            || EvidenceDigest.CanonicalSha256(await InspectAsync(_job, _job.Checkout, token, checkout: true).ConfigureAwait(false)) != sourceHash
            || await DigestAsync(_job.Feed, token).ConfigureAwait(false) != feed
            || await DigestAsync(_job.Packages, token).ConfigureAwait(false) != packages)
            throw Failure("input inventory mismatch");
        await CheckSourceAsync(sourceHash, token).ConfigureAwait(false);
    }

    private async Task CheckSourceAsync(string expected, CancellationToken token)
    {
        var files = await InspectAsync(_job, Source, token, _mounts).ConfigureAwait(false);
        if (EvidenceDigest.CanonicalSha256(files) != expected)
            throw Failure("source inventory mismatch");
    }

    private async Task<string> DigestAsync(string directory, CancellationToken token) =>
        EvidenceDigest.CanonicalSha256(await InspectAsync(_job, directory, token).ConfigureAwait(false));

    private static async Task<TestBuildFile[]> InspectAsync(ProtectedTestJob job, string directory,
        CancellationToken token, IReadOnlySet<string>? mounts = null, bool checkout = false)
    {
        await TestBuildInventory.CheckTreeAsync(directory, job.Runner, token).ConfigureAwait(false);
        return await TestBuildInventory.CaptureAsync(directory, token, mounts, checkout).ConfigureAwait(false);
    }

    private async Task<(TestBuildFile[] Outputs, string Intermediates)> BuildFilesAsync(CancellationToken token)
    {
        _phase = "output inventory";
        var files = new List<TestBuildFile>();
        var intermediates = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var mount in _mounts.Order(StringComparer.Ordinal))
        {
            var root = PathUtils.PathUnder(Source, mount);
            var entries = await InspectAsync(_job, root, token).ConfigureAwait(false);
            if (Path.GetFileName(mount) == "obj")
            {
                intermediates.Add(mount, EvidenceDigest.CanonicalSha256(entries));
                continue;
            }
            if (files.Count + entries.Length > TestBuildInventory.MaximumEntries)
                throw Failure("output inventory size");
            files.AddRange(entries.Select(entry => entry with
            {
                Path = Path.GetRelativePath(Source, PathUtils.PathUnder(root, entry.Path)),
            }));
        }
        return (files.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray(), EvidenceDigest.CanonicalSha256(intermediates));
    }

    private async Task<(string Runtime, string Native)> ResolveAsync(TestBuildTarget target, CancellationToken token)
    {
        _phase = "runtime dependencies";
        var assembly = PathUtils.PathUnder(Source, target.Assembly);
        var directory = Path.GetDirectoryName(assembly)!;
        var container = Path.GetDirectoryName(PathUtils.PathUnder("/src", target.Assembly))!;
        var runtime = await ProtectedTestRuntime.ValidateAsync(directory, assembly, target.Framework, RunShellAsync, token)
            .ConfigureAwait(false);
        _phase = "native dependencies";
        var native = await NativeDependencyResolver.ValidateAsync(directory, container, RunShellAsync, token).ConfigureAwait(false);
        return (runtime, native);
    }

    private async Task<string> RunShellAsync(IReadOnlyList<string> arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = EvidenceDigest.CanonicalSha256(arguments);
        if (_imageReads.TryGetValue(key, out var cached))
            return cached;
        var response = await ScratchAsync(path => _sandbox.RunAsync("runtime", _directory, arguments, path, token))
            .ConfigureAwait(false);
        if (!response.SucceededWithCompleteOutput)
            throw Failure(_phase);
        if (response.StandardOutput.Length <= 48 * 1024 * 1024 - _cachedCharacters)
        {
            _cachedCharacters += response.StandardOutput.Length;
            _imageReads.Add(key, response.StandardOutput);
        }
        return response.StandardOutput;
    }

    /// <summary>
    /// The protected runner only admits evaluation and the two expected project commands. It maps the
    /// private TRX path into fresh container scratch. Never pass a host result directory to a test.
    /// The worker clears the controller environment. Both test phases apply the reload default after
    /// the observer's MSBuild switches, keeping evaluation, restore and build unchanged.
    /// </summary>
    public async Task<ChildProcessResult> RunAsync(ChildProcessRequest request, CancellationToken cancellationToken)
    {
        var args = request.Arguments.ToArray();
        if (args.Length < 2 || args[1] != Path.GetFileName(_project.Path)
            || request.WorkingDirectory != PathUtils.PathUnder(Source, _directory))
            throw Failure("test invocation");
        if (args[0] == "msbuild")
            return await ScratchAsync(path => _sandbox.RunAsync("evaluate", _directory, args, path, cancellationToken))
                .ConfigureAwait(false);

        var list = args.Contains("--list-tests", StringComparer.Ordinal);
        var phase = list ? "discover" : "run";
        var resultsIndex = Array.IndexOf(args, "--results-directory");
        if (args[0] != "test" || !args.Contains("--no-build") || !args.Contains("--no-restore") || args.Contains("--")
            || (!list && (resultsIndex < 0 || resultsIndex != args.Length - 2)))
            throw Failure("test arguments");
        var results = list ? null : args[resultsIndex + 1];
        if (!list)
            args[resultsIndex + 1] = "/tmp/results";

        await CheckAsync(cancellationToken).ConfigureAwait(false);
        await RequireGraphAsync(Record.Graph, cancellationToken).ConfigureAwait(false);
        var result = await ScratchAsync(async scratch =>
        {
            var response = await _sandbox.RunAsync(phase, _directory,
                [.. args, .. TestBuildObserver.Arguments(phase), "--", CoverageReloadPlan.InlineDefault],
                scratch, cancellationToken).ConfigureAwait(false);
            var filter = EvidenceTestProducerContract.GetEffectiveFilter(_project);
            TestBuildObserver.Verify(scratch, phase, PathUtils.PathUnder("/src", Record.Graph[0].Assembly), filter,
                failedRun: !list && response.ExitCode == 1);
            if (results is not null)
                await TransferResultsAsync(scratch, results, cancellationToken).ConfigureAwait(false);
            return response;
        }).ConfigureAwait(false);
        await CheckAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task TransferResultsAsync(string scratch, string destination, CancellationToken token)
    {
        var directory = PathUtils.PathUnder(scratch, "results");
        await TestBuildInventory.CheckTreeAsync(directory, _job.Runner, token).ConfigureAwait(false);
        var file = PathUtils.PathUnder(directory, DotnetCliTestRunSource.ResultsFileName);
        if (Directory.EnumerateFileSystemEntries(directory).Take(2).Count() != 1
            || new FileInfo(file).Length > DotnetCliTestRunSource.MaximumResultsBytes)
            throw Failure("test results");
        File.Copy(file, PathUtils.PathUnder(destination, DotnetCliTestRunSource.ResultsFileName));
    }

    private async Task<T> ScratchAsync<T>(Func<string, Task<T>> action)
    {
        var scratch = PathUtils.PathUnder(_job.State, "phase-" + Guid.NewGuid().ToString("N"));
        TestBuildInventory.Claim(scratch);
        Exception? failure = null;
        try
        {
            return await action(scratch).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            if (!_sandbox.TeardownPending)
                await ProtectedTestSandbox.DeleteScratchAsync(scratch, failure).ConfigureAwait(false);
        }
    }
}
