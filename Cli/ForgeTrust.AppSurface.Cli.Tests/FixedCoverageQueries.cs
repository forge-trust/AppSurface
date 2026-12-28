using System.Collections.Concurrent;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Runs the solution listing and project evaluation once each for a fixed, single-project checkout.</summary>
/// <param name="root">Physical root with the pinned SDK and the import-free project written by <see cref="CoverageCapabilityFixture"/>.</param>
/// <param name="solutionPath">Solution filename at the checkout root.</param>
/// <param name="projectPath">Repository-relative path of the solution's only project.</param>
/// <remarks>Use only for receipt tests that vary the store, artifacts or process lifetime. SDK selection,
/// solution edits, imports and settings tests need live queries. The owner must finish its initial
/// evaluation before a contending reader starts. Never share these answers between checkouts.</remarks>
internal sealed class FixedCoverageQueries(string root, string solutionPath = "sample.slnx",
    string projectPath = CoverageCapabilityFixture.SampleProject) : ICoverageRunProcessRunner
{
    private readonly string _pin = File.ReadAllText(TestPathUtils.PathUnder(root, "global.json"));
    private readonly ConcurrentDictionary<string, Answer> _results = new();

    private sealed record Answer(string[] Arguments, KeyValuePair<string, string?>[] Environment, CoverageRunProcessResult Result);

    /// <summary>All requests, including replays. Clear only between settled invocations.</summary>
    internal ConcurrentQueue<string> Requested { get; } = new();

    /// <summary>Operations that started a real SDK process, in launch order.</summary>
    internal ConcurrentQueue<string> Launched { get; } = new();

    /// <summary>Checks that repeated identity probes still requested both operations and launched each only once.</summary>
    /// <param name="output">Receives the number of evaluation requests and actual SDK launches for this case.</param>
    internal void AssertRepeatedEvaluation(ITestOutputHelper output)
    {
        output.WriteLine($"Coverage reload requested {Requested.Count} queries and launched {Launched.Count} SDK processes.");
        Assert.Equal(["sln", "msbuild"], Launched);
        Assert.True(Requested.Count(operation => operation == "sln") > 1);
        Assert.True(Requested.Count(operation => operation == "msbuild") > 1);
    }

    /// <inheritdoc />
    public async Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
    {
        var operation = request.Arguments[0];
        Requested.Enqueue(operation);
        if (_results.TryGetValue(operation, out var prior))
        {
            request.Lease.Complete();
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(prior.Arguments, request.Arguments);
            Assert.Equal(prior.Environment, EnvironmentOverrides());
            VerifyInputs();
            return prior.Result;
        }

        Launched.Enqueue(operation);
        var result = await new CliWrapCoverageRunProcessRunner().RunAsync(request, cancellationToken);
        Assert.Contains(operation, new[] { "sln", "msbuild" });
        Assert.True(result.ExitCode == 0 && !result.OutputTruncated, result.Output);
        Assert.NotNull(result.StandardOutput);
        VerifyInputs();
        Assert.True(_results.TryAdd(operation, new(request.Arguments.ToArray(), EnvironmentOverrides(), result)));
        return result;

        KeyValuePair<string, string?>[] EnvironmentOverrides() =>
            request.EnvironmentOverrides?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray() ?? [];

        void VerifyInputs()
        {
            Assert.Equal("dotnet", request.FileName);
            Assert.True(request.StrictUtf8);
            Assert.Null(request.OutputFile);
            Assert.Equal(root, request.WorkingDirectory);
            Assert.Equal(_pin, File.ReadAllText(TestPathUtils.PathUnder(root, "global.json")));
            Assert.Equal($"<Solution><Project Path=\"{projectPath}\" /></Solution>",
                File.ReadAllText(TestPathUtils.PathUnder(root, solutionPath)));
            Assert.Equal(CoverageCapabilityFixture.ProjectContents, File.ReadAllText(TestPathUtils.PathUnder(root, projectPath)));
        }
    }
}
