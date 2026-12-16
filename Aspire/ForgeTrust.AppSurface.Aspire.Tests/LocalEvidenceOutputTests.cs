using System.IO.Compression;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.RepositoryTooling;
using ForgeTrust.AppSurface.Testing;
using RunOutcome = ForgeTrust.AppSurface.Evidence.Validation.LocalEvidenceOutput.RunOutcome;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class LocalEvidenceOutputTests : IDisposable
{
    private readonly string _repository = Directory.CreateTempSubdirectory("local-evidence-output-tests-").FullName;

    [Theory]
    [InlineData("local", "latest.zip")]
    [InlineData("local-plan", "latest-plan.zip")]
    public async Task SuccessfulRun_PublishesOperationSpecificArchive(string operation, string archiveName)
    {
        var output = string.Empty;
        var exitCode = await LocalEvidenceOutput.RunAsync(_repository, operation, GitDirectory, (scratch, _) =>
        {
            output = scratch;
            Assert.Equal(Under(LocalRoot, ".scratch"), Directory.GetParent(scratch)?.Parent?.FullName);
            return CompleteRunAsync(scratch, operation);
        });

        Assert.Equal(0, exitCode);
        Assert.False(Directory.Exists(output));
        using var archive = OpenArchive(archiveName);
        Assert.NotNull(archive.GetEntry("plan/evidence-plan.json"));
        Assert.NotNull(archive.GetEntry("changed-paths.json"));
        Assert.NotNull(archive.GetEntry("source-state.json"));
        Assert.NotNull(archive.GetEntry("local-policy.json"));
        Assert.Equal(operation == "local", archive.GetEntry("proof/evidence-manifest.json") is not null);
        Assert.Contains("Exit code: 0", ReadEntry(archive, "run-status.txt"));
    }

    [Fact]
    public async Task ScratchCleanupFailure_PreservesTheCommittedArchiveAndReportsThePath()
    {
        await LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, async (scratch, _) =>
        {
            await WriteOutputFileAsync(scratch, "package-build.log", "previous proof");
            return await CompleteRunAsync(scratch, "local");
        });

        var workspace = string.Empty;
        using var diagnostics = new StringWriter();
        var exitCode = await WithDiagnosticWriterAsync(diagnostics, () =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, async (scratch, _) =>
            {
                workspace = Path.GetDirectoryName(scratch)!;
                var tooDeepForCleanup = Enumerable.Repeat("d", new EvidenceWorkspaceOptions().MaxDepth + 1).ToArray();
                Directory.CreateDirectory(Under(workspace, tooDeepForCleanup));
                await WriteOutputFileAsync(scratch, "package-build.log", "current proof");
                return await CompleteRunAsync(scratch, "local");
            }));

        Assert.Equal(0, exitCode);
        Assert.True(Directory.Exists(workspace));
        Assert.Contains($"Could not remove local evidence scratch at {workspace}", diagnostics.ToString(), StringComparison.Ordinal);
        Assert.Contains("inventory depth limit exceeded", diagnostics.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Under(GitDirectory, "appsurface-local-evidence", "run.pending-cleanup")));
        Assert.False(File.Exists(Under(LocalRoot, "latest-failure.zip")));
        using var archive = OpenArchive("latest.zip");
        Assert.Equal("current proof", ReadEntry(archive, "package-build.log"));
        Assert.NotNull(archive.GetEntry("proof/evidence-manifest.json"));
    }

    [Fact]
    public async Task FailedPublicationAnnouncement_DoesNotChangeTheCommittedResult()
    {
        await LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, async (scratch, _) =>
        {
            await WriteOutputFileAsync(scratch, "package-build.log", "previous proof");
            return await CompleteRunAsync(scratch, "local");
        });

        using var announcements = new FailingAnnouncementWriter();
        var original = global::System.Console.Out;
        int exitCode;
        try
        {
            global::System.Console.SetOut(announcements);
            exitCode = await LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, async (scratch, _) =>
            {
                await WriteOutputFileAsync(scratch, "package-build.log", "current proof");
                return await CompleteRunAsync(scratch, "local");
            });
        }
        finally
        {
            global::System.Console.SetOut(original);
        }

        Assert.Equal(0, exitCode);
        Assert.True(announcements.ArchiveAnnouncementAttempted);
        Assert.True(announcements.GateAnnouncementAttempted);
        using var archive = OpenArchive("latest.zip");
        Assert.Equal("current proof", ReadEntry(archive, "package-build.log"));
        Assert.NotNull(archive.GetEntry("proof/evidence-manifest.json"));
        Assert.False(File.Exists(Under(LocalRoot, "latest-failure.zip")));
        Assert.Empty(Directory.EnumerateDirectories(Under(LocalRoot, ".scratch")));
    }

    [Theory]
    [InlineData(false, "did not report an outcome")]
    [InlineData(true, "for a different operation")]
    public async Task InvalidSuccessOutcome_DoesNotReplaceThePreviousArchive(bool returnPlan, string expectedError)
    {
        await LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, (scratch, _) =>
            CompleteRunAsync(scratch, "local"));
        var success = Under(LocalRoot, "latest.zip");
        var previous = await File.ReadAllBytesAsync(success);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, async (scratch, _) =>
            {
                await WriteOutputFileAsync(scratch, "package-build.log", "rejected run");
                return returnPlan ? await CompleteRunAsync(scratch, "local-plan") : null!;
            }));

        Assert.Contains(expectedError, failure.Message, StringComparison.Ordinal);
        Assert.Equal(previous, await File.ReadAllBytesAsync(success));
        using var diagnostics = OpenArchive("latest-failure.zip");
        Assert.Equal("rejected run", ReadEntry(diagnostics, "package-build.log"));
    }

    [Theory]
    [InlineData("local", "latest.zip", "latest-cancelled.zip")]
    [InlineData("local-plan", "latest-plan.zip", "latest-plan-cancelled.zip")]
    public async Task CancellationBeforeArchiveReplacement_RetainsPriorSuccessAndCurrentDiagnostics(
        string operation, string successArchiveName, string cancelledArchiveName)
    {
        await LocalEvidenceOutput.RunAsync(_repository, operation, GitDirectory, async (scratch, _) =>
        {
            await WriteOutputFileAsync(scratch, "package-build.log", "prior success");
            return await CompleteRunAsync(scratch, operation);
        });
        var successPath = Under(LocalRoot, successArchiveName);
        var priorSuccess = await File.ReadAllBytesAsync(successPath);
        using var cancellation = new CancellationTokenSource();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, operation, GitDirectory, async (scratch, _) =>
            {
                await WriteOutputFileAsync(scratch, "package-build.log", "completed before cancellation");
                var outcome = await CompleteRunAsync(scratch, operation);
                if (operation == "local")
                    await File.WriteAllTextAsync(Under(scratch, "proof", "evidence-summary.md"), "Producer results collected.\n");
                cancellation.Cancel();
                return outcome;
            }, cancellationToken: cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(priorSuccess, await File.ReadAllBytesAsync(successPath));
        using var cancelledArchive = OpenArchive(cancelledArchiveName);
        Assert.Contains("OperationCanceledException", ReadEntry(cancelledArchive, "run-status.txt"));
        Assert.Equal("completed before cancellation", ReadEntry(cancelledArchive, "package-build.log"));
        Assert.NotNull(cancelledArchive.GetEntry("plan/evidence-plan.json"));
        Assert.Null(cancelledArchive.GetEntry("proof/evidence-manifest.json"));
        if (operation == "local")
        {
            var summary = ReadEntry(cancelledArchive, "proof/evidence-summary.md");
            Assert.Contains("Producer results collected.", summary, StringComparison.Ordinal);
            Assert.Contains("Archive publication was cancelled after manifest finalization.", summary, StringComparison.Ordinal);
            Assert.DoesNotContain("Claim:", summary, StringComparison.Ordinal);
        }
        Assert.False(File.Exists(Under(GitDirectory, "appsurface-local-evidence", "run.pending-cleanup")));
        Assert.Empty(Directory.EnumerateDirectories(Under(LocalRoot, ".scratch")));
    }

    [Theory]
    [InlineData("local", "latest.zip", "latest-failure.zip")]
    [InlineData("local-plan", "latest-plan.zip", "latest-plan-failure.zip")]
    public async Task ThrownRunFailure_PreservesPriorSuccessAndPublishesDiagnostics(
        string operation,
        string successArchiveName,
        string failureArchiveName)
    {
        var successOutput = await LocalEvidenceOutput.RunAsync(_repository, operation, GitDirectory, async (scratch, _) =>
        {
            await WriteOutputFileAsync(scratch, "package-build.log", "prior success");
            return await CompleteRunAsync(scratch, operation);
        });
        Assert.Equal(0, successOutput);
        var successPath = Under(LocalRoot, successArchiveName);
        var priorSuccess = await File.ReadAllBytesAsync(successPath);

        var failureScratch = string.Empty;
        var failure = new InvalidOperationException("expected test failure");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, operation, GitDirectory, async (scratch, _) =>
            {
                failureScratch = scratch;
                await WriteOutputFileAsync(scratch, "package-build.log", "current failure");
                throw failure;
            }));

        Assert.Same(failure, thrown);
        Assert.False(Directory.Exists(failureScratch));
        Assert.Equal(priorSuccess, await File.ReadAllBytesAsync(successPath));
        using var priorArchive = OpenArchive(successArchiveName);
        Assert.Equal("prior success", ReadEntry(priorArchive, "package-build.log"));
        using var failureArchive = OpenArchive(failureArchiveName);
        Assert.Contains("Failed: InvalidOperationException: expected test failure", ReadEntry(failureArchive, "run-status.txt"));
        Assert.Equal("current failure", ReadEntry(failureArchive, "package-build.log"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchiveCreationFailure_RetainsScratchAndRethrowsRunException(bool diagnosticWriteFails)
    {
        var failure = new InvalidOperationException("expected archive failure");
        var scratchPath = string.Empty;
        var retainedArchivePath = string.Empty;

        using var diagnostics = new DiagnosticWriter(diagnosticWriteFails);
        var thrown = await WithDiagnosticWriterAsync(diagnostics, () => Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, async (scratch, _) =>
            {
                scratchPath = scratch;
                await WriteOutputFileAsync(scratch, "proof/coverage/failure-detail.log", "preserve this detail");
                retainedArchivePath = Under(Path.GetDirectoryName(scratch)!, "latest-failure.zip.staging");
                Directory.CreateDirectory(retainedArchivePath);
                throw failure;
            })));

        Assert.Same(failure, thrown);
        Assert.True(Directory.Exists(scratchPath));
        Assert.True(Directory.Exists(retainedArchivePath));
        Assert.False(File.Exists(Under(LocalRoot, "latest-failure.zip")));
        Assert.Contains("Could not retain the failed local evidence", diagnostics.ToString(), StringComparison.Ordinal);
        Assert.Contains("Local evidence scratch retained for inspection", diagnostics.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "latest.zip")]
    [InlineData(true, "latest-failure.zip")]
    public async Task PublishedArchive_RetainsOnlyBoundedLogsReportsAndDeclaredEvidenceFiles(bool fail, string archiveName)
    {
        var retained = new[]
        {
            "plan/evidence-plan.json",
            "proof/package-checks/artifacts/package-artifact-manifest.json",
            $"proof/package-checks/artifacts/{PackageEvidenceFileNames.DurableTemplateConsumerReceipt}",
            "plan/nested/detail.json",
            "proof/artifacts/producer/result.bin",
            "changed-paths.json",
            "changed.patch",
            "local-policy.json",
            "source-state.json",
            "package-build.log",
            "evidence-summary.md",
            "proof/evidence-plan.json",
            "proof/evidence-manifest.json",
            "proof/evidence-summary.md",
            "proof/selection.json",
            "proof/package-checks/gate.log",
            "proof/package-checks/verify.log",
            "proof/package-checks/verify-packages.log",
            "proof/package-checks/artifacts/report.md",
            "proof/coverage/build.LOG",
            "proof/coverage/nested/stage.log",
            "proof/coverage/junit-tests.xml",
            "proof/coverage/coverage.cobertura.xml",
            "proof/coverage/timings.json",
            "proof/coverage/summary.txt",
            "proof/coverage/reportgenerator-summary.txt",
            "proof/coverage/slow-test-diagnostics.json",
            "proof/coverage/slow-test-diagnostics.md",
            "proof/coverage/coverage-gate.json",
            "proof/coverage/coverage-gate.md",
            "proof/coverage/coverage-patch-targets.json",
            "proof/coverage/coverage-patch-targets.md",
            "proof/coverage-scoped/scoped-web-push/evidence-run.log",
            "proof/coverage-scoped/scoped-web-push/evidence-verify.log",
        };
        var omitted = new[]
        {
            "unrelated.txt",
            "feed/candidate.nupkg",
            "proof/package-checks/artifacts/nested/report.md",
            $"proof/package-checks/artifacts/nested/{PackageEvidenceFileNames.DurableTemplateConsumerReceipt}",
            "proof/package-checks/artifacts/private-child-output.json",
            "proof/package-checks/artifacts/report.txt",
            "proof/other-producer/output.log",
            "proof/coverage/nested/unlisted.bin",
            "proof/coverage-scoped/scoped-web-push/changed.patch",
            "proof/coverage-scoped/scoped-web-push/run/nested.log",
        };

        async Task<RunOutcome> RunAsync(string scratch, LocalEvidenceOutput.ManagedRun _)
        {
            foreach (var path in retained.Concat(omitted))
                await WriteOutputFileAsync(scratch, path, path);
            var outcome = await CompleteRunAsync(scratch, "local");
            if (fail) throw new InvalidOperationException("Expected package proof failure.");
            return outcome;
        }

        var invocation = LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, RunAsync);
        if (fail) await Assert.ThrowsAsync<InvalidOperationException>(() => invocation);
        else await invocation;

        using var archive = OpenArchive(archiveName);
        var entries = EntryNames(archive);
        foreach (var path in retained)
            Assert.Contains(path, entries);
        foreach (var path in omitted)
            Assert.DoesNotContain(path, entries);
    }

    [Theory]
    [InlineData("plan", true)]
    [InlineData("plan/nested", true)]
    [InlineData("proof", true)]
    [InlineData("proof/artifacts", true)]
    [InlineData("proof/artifacts/producer/nested", true)]
    [InlineData("proof/coverage", true)]
    [InlineData("proof/coverage/nested", true)]
    [InlineData("proof/package-checks", true)]
    [InlineData("proof/package-checks/artifacts", true)]
    [InlineData("feed", false)]
    [InlineData("proof/coverage-staging", false)]
    [InlineData("proof/coverage-scoped", true)]
    [InlineData("proof/coverage-scoped/scoped-web-push", true)]
    [InlineData("proof/coverage-scoped/scoped-web-push/run", false)]
    [InlineData("proof/other-producer", false)]
    [InlineData("proof/package-checks/nuget-packages", false)]
    [InlineData("proof/package-checks/artifacts/nested", false)]
    public void ArchiveTraversal_OnlyEntersDirectoriesThatCanContributeEntries(string directory, bool expected)
    {
        Assert.Equal(expected, LocalEvidenceArchive.CanTraverseArchiveDirectory(directory));
    }

    [Theory]
    [InlineData("no-proof", true)]
    [InlineData("missing-manifest", false)]
    [InlineData("invalid-manifest", false)]
    [InlineData("oversized-manifest", false)]
    [InlineData("incomplete-manifest", false)]
    [InlineData("completed-manifest", true)]
    [InlineData("diagnostic-only", true)]
    [InlineData("unjoined-cleanup", false)]
    public async Task ThrownRunFailure_CleansScratchOnlyWhenFailureEvidenceAllowsIt(string proofState, bool cleansScratch)
    {
        var scratchPath = string.Empty;
        var runFailure = new InvalidOperationException("expected producer failure");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, SavePartialProofAndFailAsync));

        Assert.Same(runFailure, thrown);
        Assert.Equal(!cleansScratch, Directory.Exists(scratchPath));
        using var archive = OpenArchive("latest-failure.zip");
        Assert.Contains(runFailure.Message, ReadEntry(archive, "run-status.txt"), StringComparison.Ordinal);
        Assert.Equal(proofState is not ("no-proof" or "missing-manifest"),
            archive.GetEntry("proof/evidence-manifest.json") is not null);

        async Task<RunOutcome> SavePartialProofAndFailAsync(string scratch, LocalEvidenceOutput.ManagedRun managedRun)
        {
            scratchPath = scratch;
            await WriteOutputFileAsync(scratch, "package-build.log", "preserved log");
            switch (proofState)
            {
                case "missing-manifest":
                    Directory.CreateDirectory(Under(scratch, "proof"));
                    break;
                case "invalid-manifest":
                    await WriteManifestBytesAsync(scratch, "{");
                    break;
                case "oversized-manifest":
                    await WriteManifestAsync(scratch, cleanupCompleted: true, producerDiagnostic: null);
                    using (var writer = File.AppendText(Under(scratch, "proof", "evidence-manifest.json")))
                    {
                        // Keep the document valid while pushing it past the parser's byte ceiling.
                        var padding = new string(' ', 64 * 1024);
                        for (var written = 0; written < EvidenceCanonicalJson.MaximumInputBytes; written += padding.Length)
                        {
                            await writer.WriteAsync(padding);
                        }
                    }
                    break;
                case "incomplete-manifest":
                    await WriteManifestAsync(scratch, cleanupCompleted: false, producerDiagnostic: null);
                    break;
                case "completed-manifest":
                    await WriteManifestAsync(scratch, cleanupCompleted: true, producerDiagnostic: null);
                    break;
                case "diagnostic-only":
                    await WriteManifestAsync(scratch, cleanupCompleted: true, producerDiagnostic: "Older diagnostic mentioned cleanup_failed.");
                    break;
                case "unjoined-cleanup":
                    var failure = new EvidenceCommandException("cleanup_failed", "The child did not exit.");
                    var request = new EvidenceCommandRequest("test-command", [], scratch, TimeSpan.FromSeconds(1));
                    var command = managedRun.Settlement.Track((_, _) => Task.FromException<EvidenceCommandResult>(failure));
                    Assert.Same(failure, await Assert.ThrowsAsync<EvidenceCommandException>(() =>
                        command(request, CancellationToken.None)));
                    await WriteManifestAsync(scratch, cleanupCompleted: true, producerDiagnostic: "The coverage command failed.");
                    break;
            }

            throw runFailure;
        }
    }

    [Fact]
    public async Task CleanupFailedCommandException_RetainsScratchEvenWithoutProofDirectory()
    {
        var failure = new EvidenceCommandException("cleanup_failed", "owned child did not stop");
        var scratchPath = string.Empty;

        var thrown = await Assert.ThrowsAsync<EvidenceCommandException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, (scratch, _) =>
            {
                scratchPath = scratch;
                Directory.CreateDirectory(scratch);
                return Task.FromException<RunOutcome>(failure);
            }));

        Assert.Same(failure, thrown);
        Assert.True(Directory.Exists(scratchPath));
        using var archive = OpenArchive("latest-failure.zip");
        Assert.Contains("Failed: EvidenceCommandException: owned child did not stop", ReadEntry(archive, "run-status.txt"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanningWithUnconfirmedCleanup_BlocksExecutionAndPreservesExistingMarker(bool useExplicitOutput)
    {
        var marker = Under(GitDirectory, "appsurface-local-evidence", "run.pending-cleanup");
        var failure = new EvidenceCommandException("cleanup_failed", "planning child did not stop");
        var planningOutput = string.Empty;

        Assert.Same(failure, await Assert.ThrowsAsync<EvidenceCommandException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local-plan", GitDirectory, (output, _) =>
            {
                planningOutput = output;
                Directory.CreateDirectory(output);
                return Task.FromException<RunOutcome>(failure);
            }, useExplicitOutput ? Under(_repository, "raw-plan") : null)));

        Assert.True(Directory.Exists(planningOutput));
        var originalMarker = await File.ReadAllTextAsync(marker);
        Assert.Equal(planningOutput, originalMarker.TrimEnd());
        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory,
                (_, _) => throw new Xunit.Sdk.XunitException("A run with unconfirmed cleanup must not start.")));
        Assert.Contains(marker, blocked.Message, StringComparison.Ordinal);

        Assert.Equal(0, await LocalEvidenceOutput.RunAsync(_repository, "local-plan", GitDirectory,
            (scratch, _) => CompleteRunAsync(scratch, "local-plan"),
            useExplicitOutput ? Under(_repository, "later-plan") : null));
        Assert.Equal(originalMarker, await File.ReadAllTextAsync(marker));
    }

    [Fact]
    public async Task ThrownPreflightFailure_DoesNotReplaceTheLastFailureArchive()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, async (scratch, _) =>
            {
                await WriteOutputFileAsync(scratch, "package-build.log", "previous diagnostic");
                throw new InvalidOperationException("previous failure");
            }));
        var previous = await File.ReadAllBytesAsync(Under(LocalRoot, "latest-failure.zip"));
        var failure = new InvalidOperationException("preflight failed");

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, (_, _) => Task.FromException<RunOutcome>(failure))));

        Assert.Equal(previous, await File.ReadAllBytesAsync(Under(LocalRoot, "latest-failure.zip")));
        Assert.Empty(Directory.EnumerateDirectories(Under(LocalRoot, ".scratch")));
    }

    [Fact]
    public async Task MarkerWriteFailure_ClearsPartialMarkerBeforeStartingWork()
    {
        var marker = Under(GitDirectory, "appsurface-local-evidence", "run.pending-cleanup");
        await Assert.ThrowsAsync<EncoderFallbackException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory,
                (_, _) => throw new Xunit.Sdk.XunitException("An unwritten cleanup marker must prevent work from starting."),
                Under(_repository, "raw-output") + "\ud800"));

        Assert.False(Path.Exists(marker));
        Assert.Equal(0, await LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory,
            (_, _) => Task.FromResult(RunOutcome.NoChanges)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedMarkerRemoval_PreservesOriginalErrorAndBlocksRetry(bool diagnosticWriteFails)
    {
        var marker = Under(GitDirectory, "appsurface-local-evidence", "run.pending-cleanup");
        var failure = new IOException("original error");

        using var diagnostics = new DiagnosticWriter(diagnosticWriteFails);
        var observed = await WithDiagnosticWriterAsync(diagnostics, () => Assert.ThrowsAsync<IOException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, (_, _) =>
            {
                File.Delete(marker);
                Directory.CreateDirectory(marker);
                return Task.FromException<RunOutcome>(failure);
            })));
        Assert.Same(failure, observed);
        Assert.Contains("Could not clear the local evidence cleanup marker", diagnostics.ToString(), StringComparison.Ordinal);

        var retry = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, (_, _) => Task.FromResult(RunOutcome.NoChanges)));
        Assert.Contains(marker, retry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuccessfulDelegateWithAnUnconfirmedHostCannotPublish()
    {
        var marker = Under(GitDirectory, "appsurface-local-evidence", "run.pending-cleanup");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, (_, run) =>
            {
                run.BeginHostExecution();
                return Task.FromResult(RunOutcome.NoChanges);
            }));

        Assert.Contains("cleanup could not be confirmed", failure.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(marker));
        Assert.False(File.Exists(Under(LocalRoot, "latest.zip")));
    }

    [Fact]
    public async Task ConcurrentManagedRun_IsRejectedWhileWorktreeLockIsHeld()
    {
        var nestedRunRejected = false;
        var exitCode = await LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, async (scratch, _) =>
        {
            await Assert.ThrowsAsync<IOException>(() =>
                LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, (_, _) => Task.FromResult(RunOutcome.NoChanges)));
            nestedRunRejected = true;
            return await CompleteRunAsync(scratch, "local");
        });

        Assert.True(nestedRunRejected);
        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(Under(LocalRoot, "latest.zip")));
    }

    [Theory]
    [InlineData("local")]
    [InlineData("local/.scratch")]
    public async Task LinkedManagedDirectory_IsRejectedBeforeTheRunDelegateStarts(string relativeLink)
    {
        var results = Under(_repository, "TestResults");
        var evidence = Under(results, "repository-evidence");
        var target = Under(_repository, "alternate-local-output");
        Directory.CreateDirectory(target);
        var linkedRoot = Under(evidence, relativeLink);
        Directory.CreateDirectory(Path.GetDirectoryName(linkedRoot)!);
        if (!TryCreateDirectorySymbolicLink(linkedRoot, target))
            return;

        var runStarted = false;
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            LocalEvidenceOutput.RunAsync(_repository, "local", GitDirectory, (_, _) =>
            {
                runStarted = true;
                return Task.FromResult(RunOutcome.NoChanges);
            }));

        Assert.False(runStarted);
        Assert.Contains("symbolic links or reparse points", failure.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
    }

    public void Dispose() => NativeEvidenceTestDirectory.Delete(_repository);

    private string GitDirectory => Directory.CreateDirectory(Under(_repository, ".git")).FullName;

    private string LocalRoot => Under(_repository, "TestResults", "repository-evidence", "local");

    private ZipArchive OpenArchive(string name) =>
        new(File.OpenRead(Under(LocalRoot, name)), ZipArchiveMode.Read);

    private static HashSet<string> EntryNames(ZipArchive archive) =>
        archive.Entries.Select(entry => entry.FullName).ToHashSet(StringComparer.Ordinal);

    private static string ReadEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open());
        return reader.ReadToEnd();
    }

    private static async Task WriteOutputFileAsync(string output, string relativePath, string contents)
    {
        var path = Under(output, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, contents);
    }

    private static async Task<RunOutcome> CompleteRunAsync(string output, string operation)
    {
        var profile = new EvidenceProfile("no-evidence", EvidenceProfileScope.Targeted, [], [], []);
        var plan = new EvidencePlan("1.0", "test-policy", "policy-digest", "diff-digest", profile, [], [], "plan-digest");
        var planPath = Under(output, "plan", "evidence-plan.json");
        Directory.CreateDirectory(Path.GetDirectoryName(planPath)!);
        await File.WriteAllBytesAsync(planPath, EvidenceCanonicalJson.Serialize(plan));
        await WriteOutputFileAsync(output, "changed-paths.json", "[]");
        await WriteOutputFileAsync(output, "source-state.json", "{}");
        await WriteOutputFileAsync(output, "local-policy.json", "{}");
        var replay = new LocalEvidenceArchive.ReplayInputs(
            LocalEvidenceArchive.ArchiveEntry.Snapshot("[]"u8),
            LocalEvidenceArchive.ArchiveEntry.Snapshot("{}"u8),
            LocalEvidenceArchive.ArchiveEntry.Snapshot("{}"u8));
        if (operation == "local-plan")
            return RunOutcome.Planned(plan, replay);

        var manifest = EvidenceManifestBuilder.Build(plan, []);
        await WriteManifestBytesAsync(output, EvidenceCanonicalJson.Serialize(manifest));
        return RunOutcome.Executed(plan, replay, manifest);
    }

    private static async Task<T> WithDiagnosticWriterAsync<T>(TextWriter writer, Func<Task<T>> action)
    {
        var original = global::System.Console.Error;
        try
        {
            global::System.Console.SetError(writer);
            return await action();
        }
        finally
        {
            global::System.Console.SetError(original);
        }
    }

    private sealed class DiagnosticWriter(bool fail) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (fail) throw new IOException("test diagnostic write failure");
        }
    }

    private sealed class FailingAnnouncementWriter : StringWriter
    {
        internal bool ArchiveAnnouncementAttempted { get; private set; }
        internal bool GateAnnouncementAttempted { get; private set; }

        public override void WriteLine(string? value)
        {
            if (value?.StartsWith("Local evidence output:", StringComparison.Ordinal) == true)
                ArchiveAnnouncementAttempted = true;
            else if (value?.StartsWith("Local evidence gate passed:", StringComparison.Ordinal) == true)
                GateAnnouncementAttempted = true;
            else
                return;

            throw new IOException("test stdout write failure");
        }
    }

    private static async Task WriteManifestAsync(string output, bool cleanupCompleted, string? producerDiagnostic)
    {
        IReadOnlyList<EvidenceProducerResult> producerResults = producerDiagnostic is null
            ? []
            : [new EvidenceProducerResult("producer", EvidenceProducerOutcome.Failed, [], producerDiagnostic)];
        var draft = new EvidenceManifest(
            "1.0",
            "plan-digest",
            EvidenceExecutionVerdict.Incomplete,
            EvidenceClaimKind.None,
            EvidenceClaimEligibility.None,
            EvidenceEnvelopeStatus.NotRequired,
            [],
            [],
            [],
            [],
            producerResults,
            new EvidenceExecutionMetrics(CleanupCompleted: cleanupCompleted),
            string.Empty);
        var manifest = draft with { ManifestDigest = EvidenceDigest.CanonicalSha256(draft) };
        await WriteManifestBytesAsync(output, EvidenceCanonicalJson.Serialize(manifest));
    }

    private static Task WriteManifestBytesAsync(string output, string contents) =>
        WriteManifestBytesAsync(output, System.Text.Encoding.UTF8.GetBytes(contents));

    private static async Task WriteManifestBytesAsync(string output, byte[] contents)
    {
        var manifestPath = Under(output, "proof", "evidence-manifest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await File.WriteAllBytesAsync(manifestPath, contents);
    }

    private static string Under(string root, params string[] pathSegments) =>
        TestPathUtils.PathUnder(root, pathSegments.Length == 1
            ? pathSegments[0].Split('/', StringSplitOptions.RemoveEmptyEntries)
            : pathSegments);

    private static bool TryCreateDirectorySymbolicLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
