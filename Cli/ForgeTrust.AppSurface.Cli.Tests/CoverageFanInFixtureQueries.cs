using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Runs each buffered text query once for a single, immutable v3 fan-in checkout.</summary>
/// <remarks>
/// Use only for serial fixture setup or the common Git inputs to a fault injection. Create a new
/// instance after any checkout, toolchain or environment change. Keep injected faults outside this
/// runner and run public acceptance and verification against live Git and SDK processes.
/// </remarks>
internal sealed class CoverageFanInFixtureQueries : ICoverageRunProcessRunner
{
    private static readonly string[] GitPrefix = CoverageFanInDiffContext.GitArgumentPrefix();
    private readonly CliWrapCoverageRunProcessRunner _process = new();
    private readonly Dictionary<string, (CoverageRunProcessResult Result, long Bytes)> _answers = new(StringComparer.Ordinal);

    private readonly HashSet<string> _requested = new(StringComparer.Ordinal);

    /// <summary>Number of real processes started, including any unsuccessful queries.</summary>
    internal int Launches { get; private set; }

    /// <summary>Captures real producer files and composes them for a v3 rejection test.</summary>
    /// <param name="primary">Fresh primary capture outside the immutable source tree.</param>
    /// <param name="composition">Fresh output directory for the composed inputs.</param>
    /// <param name="native">Optional synthetic native capture for the same policy and checkout.</param>
    /// <remarks>Share this runner only across serial setups on the same immutable history.
    /// Each publication must request the full identity again. Public acceptance uses a fresh runner.</remarks>
    internal async Task PrepareRejectionAsync(CoverageFanInEngineRequest primary, string composition,
        CoverageFanInEngineRequest? native = null)
    {
        Assert.Equal(3, primary.Expected.ContractVersion);
        var writers = CoverageTextWriters.Create(TextWriter.Null, TextWriter.Null);
        await PublishAsync("capture", primary);
        if (native is not null)
        {
            Assert.Equal(primary.RepositoryRoot, native.RepositoryRoot);
            Assert.Equal(primary.Expected.Digest, native.Expected.Digest);
            await PublishAsync("capture", native);
        }
        await PublishAsync("compose", new(primary.Expected, primary.RepositoryRoot, composition,
            PrimaryCaptureDirectory: primary.OutputDirectory,
            SupplementaryCaptureDirectories: native is null ? [] : [native.OutputDirectory!]));

        async Task PublishAsync(string operation, CoverageFanInEngineRequest request)
        {
            _requested.Clear();
            var result = await CoverageFanInEngine.ExecuteAsync(operation, request with { IdentityRunner = this },
                writers, CancellationToken.None);
            Assert.True(result.Outcome == "Succeeded", JsonSerializer.Serialize(result));
            Assert.True(result.Committed);
            Assert.Equal("TrustedProducer", result.Observation);
            // Git version, configuration, metadata, HEAD, status, index and SDK version.
            Assert.Equal(7, _requested.Count);
            Assert.Equal(7, Launches);
        }
    }

    /// <inheritdoc />
    public async Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
    {
        // Exclude binary blobs, mutable output and supervised execution. Never retain a caller's
        // lease, deadline or budget delegate. JSON preserves argument boundaries and stdin bytes.
        Assert.False(request.CaptureBinaryStandardOutput);
        Assert.Null(request.OutputFile);
        Assert.Null(request.OutputObserver);
        Assert.Null(request.ResourceGrant);
        if (request.FileName == "git")
        {
            Assert.Equal(GitPrefix, request.Arguments.Take(GitPrefix.Length));
            var query = request.Arguments.Skip(GitPrefix.Length).ToArray();
            Assert.True(query is ["--version"] or ["config", "--includes", "--name-only", "--get-regexp", _]
                or ["rev-parse" or "status" or "ls-files" or "merge-base" or "diff" or "check-attr", ..]
                or ["cat-file", "-t", _] or ["cat-file", "--batch-check=%(objectname) %(objecttype) %(objectsize)"]);
        }
        else
            Assert.True(request is { FileName: "dotnet", Arguments: ["--version"] });

        var key = JsonSerializer.Serialize(new
        {
            request.FileName,
            request.WorkingDirectory,
            request.Arguments,
            Environment = request.EnvironmentOverrides?.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            request.StandardInputBytes,
            request.StandardOutputLimitBytes,
            request.StrictUtf8
        });
        _requested.Add(key);
        if (_answers.TryGetValue(key, out var answer))
        {
            request.Lease.Complete();
            cancellationToken.ThrowIfCancellationRequested();
            request.BudgetCharge(answer.Bytes);
            return answer.Result;
        }

        long bytes = 0;
        Launches++;
        var result = await _process.RunAsync(request with
        {
            BudgetCharge = count =>
            {
                request.BudgetCharge(count);
                Interlocked.Add(ref bytes, count);
            }
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (result is { ExitCode: 0, OutputTruncated: false, StandardError.Length: 0 })
            _answers.Add(key, (result, bytes));
        return result;
    }
}
