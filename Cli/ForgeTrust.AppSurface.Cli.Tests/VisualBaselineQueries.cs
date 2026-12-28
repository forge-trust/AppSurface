using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Runs each buffered text query once for a single, immutable visual baseline checkout.</summary>
/// <remarks>
/// Use only for serial fixture setup or the common Git inputs to a fault injection. Create a new
/// instance after any checkout, toolchain or environment change. Keep injected faults outside this
/// runner and run public acceptance and verification against live Git and SDK processes.
/// </remarks>
internal sealed class VisualBaselineQueries : ICoverageRunProcessRunner
{
    private static readonly string[] GitPrefix = CoverageFanInDiffContext.GitArgumentPrefix();
    private readonly CliWrapCoverageRunProcessRunner _process = new();
    private readonly Dictionary<string, (CoverageRunProcessResult Result, long Bytes)> _answers = new(StringComparer.Ordinal);

    /// <summary>Number of real processes started, including any unsuccessful queries.</summary>
    internal int Launches { get; private set; }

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
