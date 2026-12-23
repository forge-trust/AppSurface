using System.Diagnostics;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CliWrap;
using CliWrap.Buffered;

namespace ForgeTrust.AppSurface.PackageIndex;

/// <summary>
/// Runs external commands through CliWrap for protected package publishing and smoke-install workflows.
/// </summary>
internal sealed class CliWrapCommandRunner : IExternalCommandRunner
{
    /// <inheritdoc />
    public async Task<ExternalCommandResult> RunAsync(ExternalCommandRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkingDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.TimeoutMilliseconds);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(request.TimeoutMilliseconds);
            var command = Cli.Wrap(request.FileName)
                .WithArguments(request.Arguments)
                .WithWorkingDirectory(request.WorkingDirectory)
                .WithValidation(CommandResultValidation.None);

            if (request.Environment is not null)
            {
                command = command.WithEnvironmentVariables(request.Environment);
            }

            if (request.CapturePolicy is null)
            {
                var bufferedResult = await command.ExecuteBufferedAsync(timeoutCts.Token);
                return new ExternalCommandResult(bufferedResult.ExitCode, bufferedResult.StandardOutput, bufferedResult.StandardError);
            }

            using var standardOutput = new BoundedCaptureStream(request.CapturePolicy.MaximumBytesPerStream);
            using var standardError = new BoundedCaptureStream(request.CapturePolicy.MaximumBytesPerStream);
            using var processExited = new CancellationTokenSource();
            Process? observedProcess = null;
            void OnProcessExited(object? sender, EventArgs args)
            {
                try { processExited.Cancel(); }
                catch (ObjectDisposedException) { } // An already-queued exit callback can race with teardown.
            }

            var capturedCommand = command
                .WithStandardOutputPipe(CreateCaptureTarget(standardOutput))
                .WithStandardErrorPipe(CreateCaptureTarget(standardError));
            try
            {
                var result = await capturedCommand.ExecuteAsync(
                    configureProcessStartInfo: null,
                    configureProcess: process =>
                    {
                        if (!request.CapturePolicy.CompleteOnProcessExit) return;
                        observedProcess = process;
                        process.EnableRaisingEvents = true;
                        process.Exited += OnProcessExited;
                        // CliWrap invokes this callback after Start; don't miss a child that already exited.
                        if (process.HasExited) OnProcessExited(process, EventArgs.Empty);
                    },
                    forcefulCancellationToken: timeoutCts.Token);
                return new ExternalCommandResult(result.ExitCode, standardOutput.GetText(), standardError.GetText(),
                    standardOutput.Truncated, standardError.Truncated);
            }
            finally
            {
                if (observedProcess is not null) observedProcess.Exited -= OnProcessExited;
            }

            PipeTarget CreateCaptureTarget(BoundedCaptureStream capture)
            {
                if (!request.CapturePolicy.CompleteOnProcessExit) return PipeTarget.ToStream(capture);
                return PipeTarget.Create(async (source, cancellation) =>
                {
                    using var observation = CancellationTokenSource.CreateLinkedTokenSource(cancellation, processExited.Token);
                    try { await source.CopyToAsync(capture, observation.Token); }
                    catch (OperationCanceledException) when (processExited.IsCancellationRequested && !cancellation.IsCancellationRequested)
                    {
                        capture.MarkIncompleteAfterProcessExit();
                    }
                });
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ExternalCommandResult(
                -1,
                string.Empty,
                $"{request.OperationName} timed out after {request.TimeoutMilliseconds} ms while {request.TimeoutDescription}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ExternalCommandResult(
                -1,
                string.Empty,
                $"{request.OperationName} failed while {request.TimeoutDescription}: {ex.Message}");
        }
    }
}

/// <summary>
/// External command runner used by publish and smoke workflows when non-zero exit codes are meaningful results.
/// </summary>
internal interface IExternalCommandRunner
{
    /// <summary>
    /// Runs a command and returns stdout, stderr, and exit code without throwing for non-zero exits.
    /// </summary>
    /// <param name="request">Command request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Captured command result.</returns>
    Task<ExternalCommandResult> RunAsync(ExternalCommandRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Command invocation for CliWrap-backed release automation.
/// </summary>
/// <param name="FileName">Executable to launch without a shell.</param>
/// <param name="Arguments">Argument tokens passed without shell expansion.</param>
/// <param name="WorkingDirectory">Existing working directory for the child process.</param>
/// <param name="OperationName">Safe operation label used in diagnostics.</param>
/// <param name="TimeoutDescription">Safe description of the bounded operation.</param>
/// <param name="TimeoutMilliseconds">Positive child-process timeout.</param>
/// <param name="Environment">Optional environment overrides; do not serialize secret values in diagnostics.</param>
/// <param name="CapturePolicy">Optional per-stream byte cap; omitted retains legacy buffered capture.</param>
internal sealed record ExternalCommandRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string OperationName,
    string TimeoutDescription,
    int TimeoutMilliseconds,
    IReadOnlyDictionary<string, string?>? Environment = null,
    ExternalCapturePolicy? CapturePolicy = null);

/// <summary>
/// Limits the number of bytes retained from each external-command stream while continuing to drain both streams.
/// Use this for provenance proof commands, whose diagnostics must remain bounded even if a child process is noisy.
/// The default of four MiB per stream is the release proof contract; ordinary existing commands retain their
/// buffered behavior unless they explicitly pass a policy.
/// CompleteOnProcessExit is reserved for launchers whose descendants intentionally outlive the direct child.
/// It cancels only output observation, preserves the child's exit code and command deadline, and marks output
/// incomplete if EOF was not observed. Do not use it for complete structured-output proofs. Native pg_ctl startup
/// uses independent postmaster ownership, listening, authentication and version checks to establish readiness.
/// </summary>
/// <param name="MaximumBytesPerStream">Positive byte cap for stdout and, independently, stderr.</param>
/// <param name="CompleteOnProcessExit">Whether to end output observation when the direct child exits, even if a descendant retains its pipes. Defaults to false.</param>
internal sealed record ExternalCapturePolicy(int MaximumBytesPerStream = 4 * 1024 * 1024, bool CompleteOnProcessExit = false)
{
    /// <summary>The standard bounded capture policy for release proof commands.</summary>
    internal static ExternalCapturePolicy ReleaseProof { get; } = new();
}

/// <summary>
/// Captured command result including non-zero exit codes.
/// </summary>
/// <param name="ExitCode">Process exit code, or -1 for a launch/timeout failure.</param>
/// <param name="StandardOutput">Captured stdout, possibly ending with a truncation marker.</param>
/// <param name="StandardError">Captured stderr, possibly ending with a truncation marker.</param>
/// <param name="StandardOutputTruncated">Whether stdout exceeded its capture limit or observation ended before EOF.</param>
/// <param name="StandardErrorTruncated">Whether stderr exceeded its capture limit or observation ended before EOF.</param>
internal sealed record ExternalCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool StandardOutputTruncated = false,
    bool StandardErrorTruncated = false);

/// <summary>
/// Retains at most the requested number of bytes from a CliWrap output pipe and discards later bytes without
/// closing the pipe. A successful command may therefore have truncated diagnostic output; callers must never treat
/// a truncated stream as complete structured evidence.
/// </summary>
internal sealed class BoundedCaptureStream : Stream
{
    private const string TruncationMarker = "\n[output truncated after configured byte limit]\n";
    private readonly MemoryStream _captured;
    private readonly int _maximumBytes;
    private bool _incompleteAfterProcessExit;

    /// <summary>Creates a bounded sink. The byte cap applies before UTF-8 decoding.</summary>
    internal BoundedCaptureStream(int maximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        _maximumBytes = maximumBytes;
        _captured = new MemoryStream(Math.Min(maximumBytes, 64 * 1024));
    }

    /// <summary>Whether bytes exceeded the capture cap or output observation ended before EOF.</summary>
    internal bool Truncated { get; private set; }

    /// <summary>Marks a pipe whose direct child exited before its inherited writers reached EOF.</summary>
    /// <remarks>Call only after the stream's copy operation has settled. Retained bytes remain bounded;
    /// this flag prevents an incomplete capture from being accepted as complete structured evidence.</remarks>
    internal void MarkIncompleteAfterProcessExit()
    {
        _incompleteAfterProcessExit = true;
        Truncated = true;
    }

    /// <summary>Returns retained UTF-8 text with an explicit truncation marker when needed.</summary>
    internal string GetText()
    {
        var text = Encoding.UTF8.GetString(_captured.GetBuffer().AsSpan(0, checked((int)_captured.Length)));
        return _incompleteAfterProcessExit ? text + "\n[output incomplete after process exit]\n"
            : Truncated ? text + TruncationMarker : text;
    }

    /// <inheritdoc />
    public override bool CanRead => false;
    /// <inheritdoc />
    public override bool CanSeek => false;
    /// <inheritdoc />
    public override bool CanWrite => true;
    /// <inheritdoc />
    public override long Length => _captured.Length;
    /// <inheritdoc />
    public override long Position { get => _captured.Position; set => throw new NotSupportedException(); }
    /// <inheritdoc />
    public override void Flush() { }
    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        var room = _maximumBytes - checked((int)_captured.Length);
        var retained = Math.Min(room, buffer.Length);
        if (retained > 0)
        {
            _captured.Write(buffer[..retained]);
        }

        if (retained != buffer.Length)
        {
            Truncated = true;
        }
    }

    /// <inheritdoc />
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.AsSpan(offset, count));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing) _captured.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// Writes the machine-readable package artifact manifest consumed by protected publish jobs.
/// </summary>
internal sealed class PackageArtifactManifestWriter
{
    /// <summary>
    /// Writes a manifest that binds validated package ids to artifact file names and SHA-512 hashes.
    /// </summary>
    /// <param name="report">Package artifact validation report.</param>
    /// <param name="artifactsDirectory">Directory containing the validated package artifacts.</param>
    /// <param name="manifestPath">Destination manifest path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal async Task WriteAsync(
        PackageArtifactValidationReport report,
        string artifactsDirectory,
        string manifestPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactsDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);

        var entries = new List<PackageArtifactManifestEntry>(report.Entries.Count);
        foreach (var entry in report.Entries)
        {
            var artifactPath = string.IsNullOrWhiteSpace(entry.ArtifactPath)
                ? Path.Combine(artifactsDirectory, $"{entry.PackageId}.{report.PackageVersion}.nupkg")
                : entry.ArtifactPath;
            if (!File.Exists(artifactPath))
            {
                throw new PackageIndexException($"Validated artifact '{artifactPath}' does not exist.");
            }

            entries.Add(new PackageArtifactManifestEntry(
                entry.PackageId,
                entry.ProjectPath,
                PackagePublishDecisionFormatter.Format(entry.Decision),
                Path.GetFileName(artifactPath),
                await PackageHash.ComputeSha512Async(artifactPath, cancellationToken),
                entry.IsTool,
                entry.ToolCommandName));
        }

        var manifest = new PackageArtifactManifest(
            1,
            report.PackageVersion,
            DateTimeOffset.UtcNow,
            entries);
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await using var stream = File.Create(manifestPath);
        await JsonSerializer.SerializeAsync(stream, manifest, PackageArtifactJson.Options, cancellationToken);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(Environment.NewLine), cancellationToken);
    }
}

/// <summary>
/// Reads and validates the artifact manifest written by the package artifact verifier.
/// </summary>
internal sealed class PackageArtifactManifestReader
{
    private readonly PackageVersionPolicy _versionPolicy;

    /// <summary>
    /// Creates a manifest reader for package artifact manifests.
    /// </summary>
    /// <param name="versionPolicy">
    /// Version policy required by the consuming workflow. The default accepts stable or prerelease versions without
    /// SemVer build metadata for shared consumers such as smoke install; protected publish callers override it with
    /// <see cref="PackageVersionPolicy.PrereleaseOnly" /> or <see cref="PackageVersionPolicy.StableOnly" /> so a stable
    /// job cannot publish prerelease artifacts, and a prerelease job cannot publish stable artifacts.
    /// </param>
    internal PackageArtifactManifestReader(PackageVersionPolicy versionPolicy = PackageVersionPolicy.StableOrPrereleaseNoBuildMetadata)
    {
        _versionPolicy = versionPolicy;
    }

    /// <summary>
    /// Reads a package artifact manifest from disk.
    /// </summary>
    /// <param name="manifestPath">Manifest path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Validated artifact manifest.</returns>
    internal async Task<PackageArtifactManifest> ReadAsync(string manifestPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        if (!File.Exists(manifestPath))
        {
            throw new PackageIndexException($"Package artifact manifest '{manifestPath}' does not exist.");
        }

        await using var stream = File.OpenRead(manifestPath);
        var manifest = await JsonSerializer.DeserializeAsync<PackageArtifactManifest>(
            stream,
            PackageArtifactJson.Options,
            cancellationToken);
        if (manifest is null)
        {
            throw new PackageIndexException($"Package artifact manifest '{manifestPath}' is empty.");
        }

        Validate(manifest, manifestPath, _versionPolicy);
        return manifest;
    }

    private static void Validate(PackageArtifactManifest manifest, string manifestPath, PackageVersionPolicy versionPolicy)
    {
        if (manifest.SchemaVersion != 1)
        {
            throw new PackageIndexException($"Package artifact manifest '{manifestPath}' uses unsupported schema version '{manifest.SchemaVersion}'.");
        }

        PackageVersionValidator.Require(manifest.PackageVersion, versionPolicy);
        if (manifest.Entries.Count == 0)
        {
            throw new PackageIndexException($"Package artifact manifest '{manifestPath}' does not contain any entries.");
        }

        var packageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.PackageId))
            {
                throw new PackageIndexException($"Package artifact manifest '{manifestPath}' contains an entry without a package id.");
            }

            if (!packageIds.Add(entry.PackageId))
            {
                throw new PackageIndexException($"Package artifact manifest '{manifestPath}' contains duplicate package id '{entry.PackageId}'.");
            }

            RequireManifestValue(manifestPath, entry.PackageId, "project_path", entry.ProjectPath);
            RequireManifestValue(manifestPath, entry.PackageId, "decision", entry.Decision);
            RequireManifestValue(manifestPath, entry.PackageId, "artifact_file_name", entry.ArtifactFileName);
            RequireManifestValue(manifestPath, entry.PackageId, "sha512", entry.Sha512);
            if (entry.IsTool)
            {
                RequireManifestValue(manifestPath, entry.PackageId, "tool_command_name", entry.ToolCommandName);
                PackageIndexGenerator.ValidateToolCommandNameValue(entry.ProjectPath, entry.ToolCommandName);
            }
            else if (!string.IsNullOrWhiteSpace(entry.ToolCommandName))
            {
                throw new PackageIndexException(
                    $"Package artifact manifest '{manifestPath}' entry '{entry.PackageId}' defines 'tool_command_name' but is not marked as a tool.");
            }

            if (Path.IsPathRooted(entry.ArtifactFileName)
                || !string.Equals(Path.GetFileName(entry.ArtifactFileName), entry.ArtifactFileName, StringComparison.Ordinal))
            {
                throw new PackageIndexException(
                    $"Package artifact manifest '{manifestPath}' entry '{entry.PackageId}' must use an artifact_file_name without directory segments.");
            }
        }
    }

    private static void RequireManifestValue(
        string manifestPath,
        string packageId,
        string propertyName,
        string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PackageIndexException(
                $"Package artifact manifest '{manifestPath}' entry '{packageId}' is missing '{propertyName}'.");
        }
    }
}

/// <summary>
/// Publishes a validated package artifact set to NuGet in manifest order.
/// </summary>
internal sealed class PackagePublishWorkflow
{
    internal const int PushTimeoutMilliseconds = 180_000;
    private const string TailwindPackageId = "ForgeTrust.AppSurface.Web.Tailwind";

    private readonly PackagePublishPlanResolver _planResolver;
    private readonly PackageArtifactManifestReader _manifestReader;
    private readonly IExternalCommandRunner _commandRunner;
    private readonly PackagePublishLedgerRenderer _ledgerRenderer;
    private readonly IReleaseCredentialProvider _credentialProvider;
    private readonly ITailwindPublicationEvidenceValidator _tailwindEvidenceValidator;

    /// <summary>Creates the protected publisher with injectable command, credential, and evidence boundaries.</summary>
    /// <param name="planResolver">Checked-in package plan resolver.</param>
    /// <param name="manifestReader">Validated package artifact manifest reader.</param>
    /// <param name="commandRunner">Runner used only after evidence and credential checks.</param>
    /// <param name="ledgerRenderer">Renderer for persisted partial and complete outcomes.</param>
    /// <param name="credentialProvider">Optional credential reader; defaults to the named environment variable.</param>
    /// <param name="tailwindEvidenceValidator">Optional shared evidence validator; defaults to the production verifier.</param>
    internal PackagePublishWorkflow(
        PackagePublishPlanResolver planResolver,
        PackageArtifactManifestReader manifestReader,
        IExternalCommandRunner commandRunner,
        PackagePublishLedgerRenderer ledgerRenderer,
        IReleaseCredentialProvider? credentialProvider = null,
        ITailwindPublicationEvidenceValidator? tailwindEvidenceValidator = null)
    {
        _planResolver = planResolver;
        _manifestReader = manifestReader;
        _commandRunner = commandRunner;
        _ledgerRenderer = ledgerRenderer;
        _credentialProvider = credentialProvider ?? new EnvironmentReleaseCredentialProvider();
        _tailwindEvidenceValidator = tailwindEvidenceValidator ?? new TailwindPublicationEvidenceValidator();
    }

    /// <summary>
    /// Publishes each artifact selected by the checked-in manifest and writes a markdown ledger.
    /// </summary>
    /// <param name="request">Publish request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Publish ledger.</returns>
    internal async Task<PackagePublishLedger> RunAsync(
        PackagePublishRequest request,
        CancellationToken cancellationToken)
    {
        ValidatePublishRequest(request);
        var plan = await _planResolver.ResolveAsync(request.RepositoryRoot, request.ManifestPath, cancellationToken);
        ThrowIfPublicationBlocked(plan);

        var artifactManifest = await _manifestReader.ReadAsync(request.ArtifactManifestPath, cancellationToken);
        var plannedEntries = PackageArtifactManifestPlanValidator.Validate(
            plan,
            artifactManifest,
            request.ArtifactsInputPath);
        var tailwindRequired = plan.Entries.Any(entry =>
            string.Equals(entry.PackageId, TailwindPackageId, StringComparison.OrdinalIgnoreCase));
        if (tailwindRequired)
        {
            if (request.TailwindEvidence is null)
            {
                throw new PackageIndexException("Tailwind publication requires original producer, five-host aggregate, and uploaded publication-start evidence.");
            }

            plannedEntries = await _tailwindEvidenceValidator.ValidateAsync(
                request.TailwindEvidence,
                artifactManifest,
                plannedEntries,
                cancellationToken);
            RequirePreparedEntries(plannedEntries, artifactManifest, request.TailwindEvidence.PublicationDirectory);
        }

        if (plan.Entries.Any(entry => string.Equals(entry.PackageId, DurableTemplateStaging.PackageId, StringComparison.OrdinalIgnoreCase)))
            DurableTemplateReleaseEvidence.Require(request.DurableTemplateEvidenceDirectory, request.DurableTemplateSourceCommit,
                artifactManifest, request.ArtifactsInputPath);

        var apiKey = _credentialProvider.Read(request.ApiKeyEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new PackageIndexException($"Environment variable '{request.ApiKeyEnvironmentVariable}' must contain the NuGet API key.");
        }
        var ledgerEntries = new List<PackagePublishLedgerEntry>(plannedEntries.Count);
        var stopPublishing = false;

        foreach (var entry in plannedEntries)
        {
            if (stopPublishing)
            {
                ledgerEntries.Add(new PackagePublishLedgerEntry(
                    entry.ManifestEntry.PackageId,
                    entry.ManifestEntry.ProjectPath,
                    entry.ManifestEntry.ArtifactFileName,
                    PackagePublishStatus.SkippedAfterFailure,
                    0,
                    "Skipped because an earlier package failed to publish."));
                await PersistLedgerAsync(
                    artifactManifest.PackageVersion,
                    request,
                    ledgerEntries,
                    cancellationToken);
                continue;
            }

            if (tailwindRequired && !IsConfinedRegularFile(request.TailwindEvidence!.PublicationDirectory, entry.ArtifactPath))
            {
                stopPublishing = true;
                ledgerEntries.Add(new PackagePublishLedgerEntry(
                    entry.ManifestEntry.PackageId,
                    entry.ManifestEntry.ProjectPath,
                    entry.ManifestEntry.ArtifactFileName,
                    PackagePublishStatus.Failed,
                    -1,
                    "Prepared package path changed before the push boundary."));
                await PersistLedgerAsync(artifactManifest.PackageVersion, request, ledgerEntries, cancellationToken);
                continue;
            }

            if (tailwindRequired && !PreparedHashMatches(entry.ArtifactPath, entry.ManifestEntry.Sha512))
            {
                stopPublishing = true;
                ledgerEntries.Add(new PackagePublishLedgerEntry(
                    entry.ManifestEntry.PackageId,
                    entry.ManifestEntry.ProjectPath,
                    entry.ManifestEntry.ArtifactFileName,
                    PackagePublishStatus.Failed,
                    -1,
                    "Prepared package archive changed before the push boundary."));
                await PersistLedgerAsync(artifactManifest.PackageVersion, request, ledgerEntries, cancellationToken);
                continue;
            }

            var result = await RunPushAsync(request, entry, apiKey, cancellationToken);

            var output = RedactSensitiveOutput(CombineOutput(result), apiKey);
            if (result.ExitCode == 0)
            {
                ledgerEntries.Add(new PackagePublishLedgerEntry(
                    entry.ManifestEntry.PackageId,
                    entry.ManifestEntry.ProjectPath,
                    entry.ManifestEntry.ArtifactFileName,
                    IsDuplicateOutput(output) ? PackagePublishStatus.DuplicateReported : PackagePublishStatus.Pushed,
                    result.ExitCode,
                    output));
                await PersistLedgerAsync(
                    artifactManifest.PackageVersion,
                    request,
                    ledgerEntries,
                    cancellationToken);
                continue;
            }

            stopPublishing = true;
            ledgerEntries.Add(new PackagePublishLedgerEntry(
                entry.ManifestEntry.PackageId,
                entry.ManifestEntry.ProjectPath,
                entry.ManifestEntry.ArtifactFileName,
                PackagePublishStatus.Failed,
                result.ExitCode,
                output));
            await PersistLedgerAsync(
                artifactManifest.PackageVersion,
                request,
                ledgerEntries,
                cancellationToken);
        }

        var ledger = new PackagePublishLedger(
            artifactManifest.PackageVersion,
            request.Source,
            ledgerEntries,
            CreateTailwindIdentity(request.TailwindEvidence));
        return ledger;
    }

    private static TailwindPublicationIdentity? CreateTailwindIdentity(TailwindPublicationRequest? evidence)
        => evidence is null
            ? null
            : new TailwindPublicationIdentity(
                evidence.ProducerArtifactId,
                evidence.ExpectedSubjectSha256,
                evidence.AggregateArtifactId,
                evidence.ExpectedAggregateSha256,
                evidence.PublicationStartArtifactId);

    private static void RequirePreparedEntries(
        IReadOnlyList<PlannedPackageArtifact> entries,
        PackageArtifactManifest manifest,
        string publicationDirectory)
    {
        if (entries.Count != manifest.Entries.Count)
        {
            throw new PackageIndexException("Prepared Tailwind publication inventory does not match the package manifest count.");
        }

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (entry.ManifestEntry != manifest.Entries[index]
                || !IsConfinedRegularFile(publicationDirectory, entry.ArtifactPath))
            {
                throw new PackageIndexException($"Prepared Tailwind publication entry {index + 1} is not the expected confined regular package archive.");
            }

            if (!string.Equals(PackageHash.ComputeSha512(entry.ArtifactPath), entry.ManifestEntry.Sha512, StringComparison.Ordinal))
            {
                throw new PackageIndexException($"Prepared Tailwind publication entry '{entry.ManifestEntry.ArtifactFileName}' does not match the producer SHA-512.");
            }
        }
    }

    private static bool IsConfinedRegularFile(string directory, string filePath)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var file = Path.GetFullPath(filePath);
            if (!string.Equals(Path.GetDirectoryName(file), root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || !Directory.Exists(root)
                || !File.Exists(file))
            {
                return false;
            }

            var rootAttributes = File.GetAttributes(root);
            var fileAttributes = File.GetAttributes(file);
            return (rootAttributes & FileAttributes.ReparsePoint) == 0
                && (fileAttributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A package path disappearing or becoming unreadable at the push boundary is a failed validation,
            // not an unrecorded publisher crash. The caller persists this as a failed ledger entry.
            return false;
        }
    }

    private static bool PreparedHashMatches(string path, string expectedSha512)
    {
        try
        {
            return string.Equals(PackageHash.ComputeSha512(path), expectedSha512, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void ThrowIfPublicationBlocked(PackagePublishPlan plan)
    {
        var blockedEntries = plan.Entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.ReadinessBlocker))
            .Select(entry => $"{entry.PackageId} ({entry.ReadinessBlocker})")
            .ToArray();
        if (blockedEntries.Length > 0)
        {
            throw new PackageIndexException(
                $"Package publication is blocked by unresolved readiness evidence: {string.Join(", ", blockedEntries)}. " +
                "Clear each blocked package's readiness_blocker in packages/package-index.yml, or transfer the blocker " +
                "to its replacement package entry, before publishing.");
        }
    }

    private async Task<ExternalCommandResult> RunPushAsync(
        PackagePublishRequest request,
        PlannedPackageArtifact entry,
        string apiKey,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _commandRunner.RunAsync(
                new ExternalCommandRequest(
                    "dotnet",
                    [
                        "nuget",
                        "push",
                        entry.ArtifactPath,
                        "--source",
                        request.Source,
                        "--api-key",
                        apiKey,
                        "--skip-duplicate"
                    ],
                    request.RepositoryRoot,
                    "dotnet nuget push",
                    $"publishing '{entry.ManifestEntry.PackageId}'",
                    PushTimeoutMilliseconds,
                    ReleaseEnvironment.Default),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ExternalCommandResult(-1, string.Empty, ex.Message);
        }
    }

    private async Task PersistLedgerAsync(
        string packageVersion,
        PackagePublishRequest request,
        IReadOnlyList<PackagePublishLedgerEntry> ledgerEntries,
        CancellationToken cancellationToken)
    {
        var ledger = new PackagePublishLedger(
            packageVersion,
            request.Source,
            ledgerEntries,
            CreateTailwindIdentity(request.TailwindEvidence));
        Directory.CreateDirectory(Path.GetDirectoryName(request.PublishLogPath)!);
        await File.WriteAllTextAsync(request.PublishLogPath, _ledgerRenderer.RenderMarkdown(ledger), cancellationToken);
    }

    private static void ValidatePublishRequest(PackagePublishRequest request)
    {
        if (!Directory.Exists(request.RepositoryRoot))
        {
            throw new PackageIndexException($"Repository root '{request.RepositoryRoot}' does not exist.");
        }

        if (!File.Exists(request.ManifestPath))
        {
            throw new PackageIndexException($"Manifest '{Path.GetRelativePath(request.RepositoryRoot, request.ManifestPath)}' does not exist.");
        }

        if (!Directory.Exists(request.ArtifactsInputPath))
        {
            throw new PackageIndexException($"Package artifact input directory '{request.ArtifactsInputPath}' does not exist.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(request.ArtifactManifestPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.PublishLogPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Source);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ApiKeyEnvironmentVariable);
    }

    private static string CombineOutput(ExternalCommandResult result)
    {
        return string.Join(
            Environment.NewLine,
            new[] { result.StandardOutput.TrimEnd(), result.StandardError.TrimEnd() }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private static string RedactSensitiveOutput(string output, string apiKey)
    {
        if (string.IsNullOrEmpty(output))
        {
            return output;
        }

        var redacted = output.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
        return Regex.Replace(
            redacted,
            @"(?i)(api[-_ ]?key\s*[:=]\s*)[^\s]+",
            "$1[redacted]");
    }

    private static bool IsDuplicateOutput(string output)
    {
        return output.Contains("already exists", StringComparison.OrdinalIgnoreCase)
            || output.Contains("conflict", StringComparison.OrdinalIgnoreCase)
            || output.Contains("409", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Restores every publish and support_publish package and verifies published .NET tools from a clean NuGet
/// configuration after publish completes. Explicit support references cover packages unreachable from public roots.
/// </summary>
internal sealed class PackageSmokeInstallWorkflow
{
    internal const int RestoreTimeoutMilliseconds = 180_000;
    internal const int ToolInstallTimeoutMilliseconds = 180_000;
    internal const int ToolRunTimeoutMilliseconds = 180_000;
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(120)
    ];

    private readonly PackageArtifactManifestReader _manifestReader;
    private readonly PackagePublishPlanResolver _planResolver;
    private readonly IExternalCommandRunner _commandRunner;
    private readonly PackageSmokeInstallReportRenderer _reportRenderer;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly DurablePreflightArtifactProof _preflightArtifactProof;

    internal PackageSmokeInstallWorkflow(
        PackageArtifactManifestReader manifestReader,
        PackagePublishPlanResolver planResolver,
        IExternalCommandRunner commandRunner,
        PackageSmokeInstallReportRenderer reportRenderer,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        DurablePreflightArtifactProof? preflightArtifactProof = null)
    {
        _manifestReader = manifestReader;
        _planResolver = planResolver;
        _commandRunner = commandRunner;
        _reportRenderer = reportRenderer;
        _delayAsync = delayAsync;
        _preflightArtifactProof = preflightArtifactProof ?? new DurablePreflightArtifactProof(commandRunner);
    }

    /// <summary>
    /// Restores library entries in one aggregate smoke project, verifies tools in isolated workspaces, and replays
    /// a promoted Durable template against all installed package archives.
    /// </summary>
    /// <param name="request">
    /// Smoke install request containing the repository root, package index manifest path, artifact manifest path,
    /// smoke work directory, report output path, and package source URL.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Smoke install report. Non-tool package entries share the aggregate restore result; tool entries report
    /// independent install and command-help results.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Use this workflow for post-publish verification against a clean NuGet configuration. Non-tool packages share one
    /// generated <c>Smoke.csproj</c> restore to reduce total smoke time; tools are installed and run individually to keep
    /// command-shim verification isolated per package.
    /// </para>
    /// <para>
    /// Restore, tool install, and tool help commands each use 180,000 ms timeouts. Aggregate restores and tool installs
    /// retry after 15s, 30s, 60s, and 120s delays. The <c>package-restore</c> directory and each per-tool directory under
    /// <paramref name="request" />.<c>WorkDirectory</c> are deleted and recreated on each run.
    /// </para>
    /// <para>
    /// Pitfall: a failed aggregate package restore marks every non-tool package entry failed, but tool smoke still runs
    /// and is reported independently. Failed library or tool smoke withholds promoted template replay and published
    /// runtime-preflight proof. The report records completed library/tool results before either proof, and adds a template
    /// success only after replay and owned cleanup pass. Request validation and manifest or package-plan mismatches throw
    /// before a report is written; command failures without a required proof remain in the returned report unless the
    /// supplied <paramref name="cancellationToken" /> cancels the workflow.
    /// </para>
    /// </remarks>
    internal async Task<PackageSmokeInstallReport> RunAsync(
        PackageSmokeInstallRequest request,
        CancellationToken cancellationToken)
    {
        ValidateSmokeRequest(request);
        var manifest = await _manifestReader.ReadAsync(request.ArtifactManifestPath, cancellationToken);
        var plan = await _planResolver.ResolveAsync(
            request.RepositoryRoot,
            request.ManifestPath,
            cancellationToken);
        var artifactDirectory = Path.GetDirectoryName(Path.GetFullPath(request.ArtifactManifestPath))
            ?? throw new PackageIndexException("Package artifact manifest path must include a directory.");
        var entries = PackageArtifactManifestPlanValidator
            .Validate(plan, manifest, artifactDirectory)
            .Where(entry => string.Equals(entry.ManifestEntry.Decision, "publish", StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.ManifestEntry.Decision, "support_publish", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Directory.CreateDirectory(request.WorkDirectory);
        var nugetConfigPath = Path.Combine(request.WorkDirectory, "NuGet.config");
        var sharedPackagesPath = Path.Combine(request.WorkDirectory, "packages");
        var dotnetHomePath = Path.Combine(request.WorkDirectory, "dotnet-home");
        Directory.CreateDirectory(sharedPackagesPath);
        Directory.CreateDirectory(dotnetHomePath);
        await File.WriteAllTextAsync(nugetConfigPath, RenderNuGetConfig(request.Source), cancellationToken);

        var reportEntries = new List<PackageSmokeInstallReportEntry>(entries.Length);
        var packageEntries = entries.Where(entry => !entry.ManifestEntry.IsTool
            && !string.Equals(entry.ManifestEntry.PackageId, DurableTemplateStaging.PackageId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (packageEntries.Length > 0)
        {
            var packageManifestEntries = packageEntries.Select(entry => entry.ManifestEntry).ToArray();
            var packageWorkDirectory = Path.Join(request.WorkDirectory, "package-restore");
            if (Directory.Exists(packageWorkDirectory))
            {
                Directory.Delete(packageWorkDirectory, recursive: true);
            }

            Directory.CreateDirectory(packageWorkDirectory);
            await WriteSmokeProjectAsync(
                packageWorkDirectory,
                packageManifestEntries,
                manifest.PackageVersion,
                cancellationToken);
            var packageRestoreResult = await RunRestoreWithRetryAsync(
                packageManifestEntries,
                packageWorkDirectory,
                nugetConfigPath,
                dotnetHomePath,
                sharedPackagesPath,
                cancellationToken);

            foreach (var entry in packageEntries)
            {
                reportEntries.Add(new PackageSmokeInstallReportEntry(
                    entry.ManifestEntry.PackageId,
                    entry.ManifestEntry.ProjectPath,
                    IsTool: false,
                    packageRestoreResult.ExitCode == 0 ? PackageSmokeInstallStatus.Restored : PackageSmokeInstallStatus.Failed,
                    packageRestoreResult.ExitCode,
                    CombineOutput(packageRestoreResult)));
            }
        }

        foreach (var entry in entries.Where(entry => entry.ManifestEntry.IsTool))
        {
            var toolWorkDirectory = Path.Join(request.WorkDirectory, SanitizeFileName(entry.ManifestEntry.PackageId));
            if (Directory.Exists(toolWorkDirectory))
            {
                Directory.Delete(toolWorkDirectory, recursive: true);
            }

            Directory.CreateDirectory(toolWorkDirectory);
            var result = await RunToolSmokeAsync(
                request,
                manifest.PackageVersion,
                entry.ManifestEntry,
                toolWorkDirectory,
                nugetConfigPath,
                dotnetHomePath,
                sharedPackagesPath,
                cancellationToken);

            reportEntries.Add(new PackageSmokeInstallReportEntry(
                entry.ManifestEntry.PackageId,
                entry.ManifestEntry.ProjectPath,
                entry.ManifestEntry.IsTool,
                result.ExitCode == 0 ? PackageSmokeInstallStatus.Restored : PackageSmokeInstallStatus.Failed,
                result.ExitCode,
                CombineOutput(result)));
        }

        var hasTemplate = entries.Any(entry => string.Equals(entry.ManifestEntry.PackageId,
            DurableTemplateStaging.PackageId, StringComparison.OrdinalIgnoreCase));
        var report = new PackageSmokeInstallReport(manifest.PackageVersion, request.Source, reportEntries);
        Directory.CreateDirectory(Path.GetDirectoryName(request.ReportPath)!);
        await File.WriteAllTextAsync(request.ReportPath, _reportRenderer.RenderMarkdown(report), cancellationToken);

        if (hasTemplate || request.PreflightProof is not null)
        {
            if (reportEntries.Any(entry => entry.Status != PackageSmokeInstallStatus.Restored))
            {
                throw new PackageIndexException(hasTemplate
                    ? "Public-feed smoke failed; the promoted template replay cannot run."
                    : "Public-feed smoke failed; the published runtime-preflight proof cannot run.");
            }

            if (request.PreflightProof is not null && (string.IsNullOrWhiteSpace(request.CandidatePreflightReceiptPath)
                || string.IsNullOrWhiteSpace(request.PublishedPreflightReceiptPath)))
            {
                throw new PackageIndexException("Public-feed runtime-preflight proof requires candidate and published receipt paths.");
            }

            // Both proofs consume every manifest archive; tool install keeps its archive outside the library cache.
            foreach (var entry in entries.Where(entry => entry.ManifestEntry.IsTool))
            {
                var toolPath = Path.Join(request.WorkDirectory, SanitizeFileName(entry.ManifestEntry.PackageId), "tools");
                StageInstalledToolArchive(toolPath, entry.ManifestEntry, manifest.PackageVersion, sharedPackagesPath);
            }
        }

        if (hasTemplate)
        {
            await DurableTemplatePublicReplay.RunAsync(request, manifest, sharedPackagesPath, _commandRunner, cancellationToken);
            var templateEntry = entries.Single(entry => string.Equals(entry.ManifestEntry.PackageId, DurableTemplateStaging.PackageId, StringComparison.OrdinalIgnoreCase));
            reportEntries.Add(new(DurableTemplateStaging.PackageId, templateEntry.ManifestEntry.ProjectPath, false,
                PackageSmokeInstallStatus.Restored, 0, "Promoted native template and generated Work proof passed after owned cleanup."));
            await File.WriteAllTextAsync(request.ReportPath, _reportRenderer.RenderMarkdown(report), cancellationToken);
        }

        if (request.PreflightProof is not null)
        {
            await _preflightArtifactProof.RunPublishedAsync(
                request.PreflightProof,
                request.CandidatePreflightReceiptPath!,
                sharedPackagesPath,
                request.PublishedPreflightReceiptPath!,
                cancellationToken);
        }

        return report;
    }

    private async Task<ExternalCommandResult> RunRestoreWithRetryAsync(
        IReadOnlyList<PackageArtifactManifestEntry> entries,
        string packageWorkDirectory,
        string nugetConfigPath,
        string dotnetHomePath,
        string sharedPackagesPath,
        CancellationToken cancellationToken)
    {
        return await RunWithRetryAsync(
            () => _commandRunner.RunAsync(
                new ExternalCommandRequest(
                    "dotnet",
                    [
                        "restore",
                        Path.Combine(packageWorkDirectory, "Smoke.csproj"),
                        "--configfile",
                        nugetConfigPath,
                        "--packages",
                        sharedPackagesPath
                    ],
                    packageWorkDirectory,
                    "dotnet restore",
                    FormatPackageRestoreDescription(entries),
                    RestoreTimeoutMilliseconds,
                    CreateSmokeEnvironment(dotnetHomePath, sharedPackagesPath)),
                cancellationToken),
            cancellationToken);
    }

    private async Task<ExternalCommandResult> RunToolSmokeAsync(
        PackageSmokeInstallRequest request,
        string packageVersion,
        PackageArtifactManifestEntry entry,
        string toolWorkDirectory,
        string nugetConfigPath,
        string dotnetHomePath,
        string sharedPackagesPath,
        CancellationToken cancellationToken)
    {
        var toolPath = Path.Join(toolWorkDirectory, "tools");
        Directory.CreateDirectory(toolPath);
        var installResult = await RunWithRetryAsync(
            () => _commandRunner.RunAsync(
                new ExternalCommandRequest(
                    "dotnet",
                    [
                        "tool",
                        "install",
                        entry.PackageId,
                        "--version",
                        packageVersion,
                        "--tool-path",
                        toolPath,
                        "--configfile",
                        nugetConfigPath,
                        "--add-source",
                        request.Source
                    ],
                    toolWorkDirectory,
                    "dotnet tool install",
                    $"installing tool '{entry.PackageId}'",
                    ToolInstallTimeoutMilliseconds,
                    CreateSmokeEnvironment(dotnetHomePath, sharedPackagesPath)),
                cancellationToken),
            cancellationToken);

        if (installResult.ExitCode != 0)
        {
            return installResult;
        }

        var helpResult = await _commandRunner.RunAsync(
            new ExternalCommandRequest(
                ResolveToolShimPath(toolPath, entry.ToolCommandName),
                ["--help"],
                toolWorkDirectory,
                "dotnet tool run",
                $"running '{entry.ToolCommandName} --help'",
                ToolRunTimeoutMilliseconds,
                CreateSmokeEnvironment(dotnetHomePath, sharedPackagesPath)),
            cancellationToken);
        var combinedHelpResult = CombineCommandResults(installResult, helpResult);
        if (combinedHelpResult.ExitCode != 0)
        {
            return combinedHelpResult;
        }

        if (!string.IsNullOrWhiteSpace(helpResult.StandardError))
        {
            return CombineCommandResults(
                installResult,
                helpResult with
                {
                    ExitCode = 1,
                    StandardError = CombineText(
                        helpResult.StandardError,
                        $"Tool command '{entry.ToolCommandName} --help' completed but also wrote to stderr.")
                });
        }

        var commandOutput = CombineOutput(helpResult);
        if (!ContainsToolCommandUsage(commandOutput, entry.ToolCommandName))
        {
            return CombineCommandResults(
                installResult,
                helpResult with
                {
                    ExitCode = 1,
                    StandardError = CombineText(
                        helpResult.StandardError,
                        $"Tool command '{entry.ToolCommandName} --help' completed but did not include the command name in help output.")
                });
        }

        var versionResult = await _commandRunner.RunAsync(
            new ExternalCommandRequest(
                ResolveToolShimPath(toolPath, entry.ToolCommandName),
                ["--version"],
                toolWorkDirectory,
                "dotnet tool run",
                $"running '{entry.ToolCommandName} --version'",
                ToolRunTimeoutMilliseconds,
                CreateSmokeEnvironment(dotnetHomePath, sharedPackagesPath)),
            cancellationToken);
        var combinedVersionResult = CombineCommandResults(combinedHelpResult, versionResult);
        if (combinedVersionResult.ExitCode != 0)
        {
            return combinedVersionResult;
        }

        var actualVersion = versionResult.StandardOutput.Trim();
        if (!string.Equals(actualVersion, packageVersion, StringComparison.Ordinal))
        {
            return CombineCommandResults(
                combinedHelpResult,
                versionResult with
                {
                    ExitCode = 1,
                    StandardError = CombineText(
                        versionResult.StandardError,
                        $"Tool command '{entry.ToolCommandName} --version' reported '{actualVersion}' but expected installed tool version '{packageVersion}'.")
                });
        }

        if (!string.IsNullOrWhiteSpace(versionResult.StandardError))
        {
            return CombineCommandResults(
                combinedHelpResult,
                versionResult with
                {
                    ExitCode = 1,
                    StandardError = CombineText(
                        versionResult.StandardError,
                        $"Tool command '{entry.ToolCommandName} --version' reported the expected installed tool version but also wrote to stderr.")
                });
        }

        return combinedVersionResult;
    }

    private async Task<ExternalCommandResult> RunWithRetryAsync(
        Func<Task<ExternalCommandResult>> runAsync,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt <= RetryDelays.Length; attempt++)
        {
            var result = await runAsync();
            if (result.ExitCode == 0 || attempt == RetryDelays.Length)
            {
                return result;
            }

            await _delayAsync(RetryDelays[attempt], cancellationToken);
        }

        throw new UnreachableException();
    }

    private static void ValidateSmokeRequest(PackageSmokeInstallRequest request)
    {
        if (!Directory.Exists(request.RepositoryRoot))
        {
            throw new PackageIndexException($"Repository root '{request.RepositoryRoot}' does not exist.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(request.ArtifactManifestPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ManifestPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ReportPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Source);
    }

    private static async Task WriteSmokeProjectAsync(
        string packageWorkDirectory,
        IReadOnlyList<PackageArtifactManifestEntry> entries,
        string packageVersion,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfZero(entries.Count);

        var project = new XDocument(
            new XElement("Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup",
                    new XElement("OutputType", "Exe"),
                    new XElement("TargetFramework", "net10.0"),
                    new XElement("ImplicitUsings", "enable"),
                    new XElement("Nullable", "enable")),
                new XElement("ItemGroup",
                    entries.Select(entry =>
                        new XElement("PackageReference",
                            new XAttribute("Include", entry.PackageId),
                            new XAttribute("Version", packageVersion))))));
        await File.WriteAllTextAsync(Path.Combine(packageWorkDirectory, "Smoke.csproj"), project.ToString(), cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(packageWorkDirectory, "Program.cs"), "Console.WriteLine(\"smoke\");" + Environment.NewLine, cancellationToken);
    }

    private static string FormatPackageRestoreDescription(IReadOnlyList<PackageArtifactManifestEntry> entries)
    {
        return entries.Count == 1
            ? $"restoring '{entries[0].PackageId}'"
            : $"restoring {entries.Count} published packages in one smoke project";
    }

    private static string RenderNuGetConfig(string source)
    {
        var escapedSource = SecurityElement.Escape(source) ?? source;
        return $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="nuget-org" value="{{escapedSource}}" />
              </packageSources>
            </configuration>
            """;
    }

    private static IReadOnlyDictionary<string, string?> CreateSmokeEnvironment(string dotnetHomePath, string sharedPackagesPath)
    {
        return new Dictionary<string, string?>
        {
            ["DOTNET_CLI_HOME"] = dotnetHomePath,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["NUGET_PACKAGES"] = sharedPackagesPath
        };
    }

    private static string SanitizeFileName(string value)
    {
        var invalidCharacters = Path.GetInvalidFileNameChars().ToHashSet();
        return new string(value.Select(character => invalidCharacters.Contains(character) ? '_' : character).ToArray());
    }

    /// <summary>
    /// Copies the freshly installed tool's raw NuGet archive from its isolated SDK store to the public proof cache.
    /// </summary>
    /// <remarks>
    /// <c>dotnet tool install --tool-path</c> stores its package below <c>tools/.store/id/version/id/version</c>,
    /// independently of <c>NUGET_PACKAGES</c>. Call only after installation, help and exact-version checks pass.
    /// Preserve the public archive bytes, including its signature, and replace any stale cache copy; the published
    /// carrier must still compare every payload entry against the approved candidate before running the shared proof.
    /// A missing or linked archive closes the gate, even when another cache already contains this package identity.
    /// </remarks>
    private static void StageInstalledToolArchive(
        string toolPath,
        PackageArtifactManifestEntry entry,
        string packageVersion,
        string sharedPackagesPath)
    {
        var id = entry.PackageId.ToLowerInvariant();
        var version = packageVersion.ToLowerInvariant();
        var archiveName = $"{id}.{version}.nupkg";
        var sourceDirectory = RequireRegularToolArchiveDirectory(toolPath, [".store", id, version, id, version],
            create: false, entry.PackageId);
        var source = new FileInfo(Path.Combine(sourceDirectory, archiveName));
        if (!source.Exists || (source.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new PackageIndexException($"Public-feed installed tool '{entry.PackageId}' is missing its regular NuGet archive.");
        }

        var destinationDirectory = RequireRegularToolArchiveDirectory(sharedPackagesPath, [id, version],
            create: true, entry.PackageId);
        var destination = Path.Combine(destinationDirectory, archiveName);
        if (new FileInfo(destination).LinkTarget is not null)
        {
            throw new PackageIndexException($"Public-feed tool '{entry.PackageId}' archive staging rejects linked cache paths.");
        }

        File.Copy(source.FullName, destination, overwrite: true);
    }

    /// <summary>Checks each owned store or cache directory before reading, creating or copying below it.</summary>
    private static string RequireRegularToolArchiveDirectory(
        string root,
        IReadOnlyList<string> components,
        bool create,
        string packageId)
    {
        var current = root;
        foreach (var component in components.Prepend(string.Empty))
        {
            current = Path.Join(current, component);
            var directory = new DirectoryInfo(current);
            if (directory.LinkTarget is not null
                || directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new PackageIndexException($"Public-feed tool '{packageId}' archive staging rejects linked directories.");
            }

            if (!directory.Exists)
            {
                if (!create)
                    throw new PackageIndexException($"Public-feed installed tool '{packageId}' is missing its NuGet store directory.");
                Directory.CreateDirectory(current);
            }
        }

        return current;
    }

    /// <summary>
    /// Resolves the installed tool shim path after proving the shim name cannot escape the tool directory.
    /// </summary>
    /// <param name="toolPath">Directory passed to <c>dotnet tool install --tool-path</c>.</param>
    /// <param name="commandName">Validated command token from <c>tool_command_name</c>.</param>
    /// <returns>Full path to the command shim that should be executed.</returns>
    /// <exception cref="ArgumentException">
    /// Thrown when the command token cannot safely be treated as one file name under <paramref name="toolPath" />.
    /// </exception>
    internal static string ResolveToolShimPath(string toolPath, string commandName)
    {
        try
        {
            PackageIndexGenerator.ValidateToolCommandNameValue(nameof(commandName), commandName);
        }
        catch (PackageIndexException ex)
        {
            throw new ArgumentException(ex.Message, nameof(commandName), ex);
        }

        var shimName = OperatingSystem.IsWindows() ? $"{commandName}.exe" : commandName;
        if (Path.IsPathRooted(shimName)
            || !string.Equals(Path.GetFileName(shimName), shimName, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Tool shim name '{shimName}' must be a file name, not a path.", nameof(commandName));
        }

        return Path.Join(toolPath, shimName);
    }

    private static bool ContainsToolCommandUsage(string output, string commandName)
    {
        var commandPattern = $@"{Regex.Escape(commandName)}(?:\.exe)?";

        return Regex.IsMatch(
            output,
            $@"(?im)(^|\s|`){commandPattern}($|\s|\[|`)",
            RegexOptions.CultureInvariant);
    }

    private static ExternalCommandResult CombineCommandResults(
        ExternalCommandResult first,
        ExternalCommandResult second)
    {
        return new ExternalCommandResult(
            second.ExitCode,
            CombineText(first.StandardOutput, second.StandardOutput),
            CombineText(first.StandardError, second.StandardError));
    }

    private static string CombineText(string first, string second)
    {
        return string.Join(
            Environment.NewLine,
            new[] { first.TrimEnd(), second.TrimEnd() }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private static string CombineOutput(ExternalCommandResult result)
    {
        return string.Join(
            Environment.NewLine,
            new[] { result.StandardOutput.TrimEnd(), result.StandardError.TrimEnd() }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }
}

/// <summary>
/// Renders protected publish outcomes for workflow artifacts.
/// </summary>
internal sealed class PackagePublishLedgerRenderer
{
    internal string RenderMarkdown(PackagePublishLedger ledger)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"# NuGet {ResolveClassification(ledger.PackageVersion)} publish ledger");
        builder.AppendLine();
        builder.AppendLine($"Version: `{ledger.PackageVersion}`");
        builder.AppendLine($"Source: `{ledger.Source}`");
        if (ledger.TailwindIdentity is not null)
        {
            builder.AppendLine($"Producer artifact ID: `{ledger.TailwindIdentity.ProducerArtifactId}`");
            builder.AppendLine($"Producer subject SHA-256: `{ledger.TailwindIdentity.SubjectSha256}`");
            builder.AppendLine($"Aggregate artifact ID: `{ledger.TailwindIdentity.AggregateArtifactId}`");
            builder.AppendLine($"Aggregate SHA-256: `{ledger.TailwindIdentity.AggregateSha256}`");
            builder.AppendLine($"Publication-start artifact ID: `{ledger.TailwindIdentity.PublicationStartArtifactId}`");
        }
        builder.AppendLine();
        builder.AppendLine("| Package | Project | Artifact | Status | Exit code |");
        builder.AppendLine("| --- | --- | --- | --- | --- |");
        foreach (var entry in ledger.Entries)
        {
            builder.AppendLine($"| `{entry.PackageId}` | `{entry.ProjectPath}` | `{entry.ArtifactFileName}` | `{FormatStatus(entry.Status)}` | `{entry.ExitCode}` |");
        }

        builder.AppendLine();
        builder.AppendLine("## Details");
        foreach (var entry in ledger.Entries.Where(entry => !string.IsNullOrWhiteSpace(entry.Output)))
        {
            builder.AppendLine();
            builder.AppendLine($"### {entry.PackageId}");
            builder.AppendLine();
            builder.AppendLine("```text");
            builder.AppendLine(entry.Output.TrimEnd());
            builder.AppendLine("```");
        }

        return builder.ToString().TrimEnd() + Environment.NewLine;
    }

    private static string FormatStatus(PackagePublishStatus status)
    {
        return status switch
        {
            PackagePublishStatus.Pushed => "pushed",
            PackagePublishStatus.DuplicateReported => "duplicate-reported",
            PackagePublishStatus.Failed => "failed",
            PackagePublishStatus.SkippedAfterFailure => "skipped-after-failure",
            _ => status.ToString()
        };
    }

    private static string ResolveClassification(string packageVersion)
    {
        return packageVersion.Contains('-', StringComparison.Ordinal) ? "prerelease" : "stable";
    }
}

/// <summary>
/// Renders package smoke install outcomes for workflow artifacts.
/// </summary>
internal sealed class PackageSmokeInstallReportRenderer
{
    internal string RenderMarkdown(PackageSmokeInstallReport report)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Package smoke install report");
        builder.AppendLine();
        builder.AppendLine($"Version: `{report.PackageVersion}`");
        builder.AppendLine($"Source: `{report.Source}`");
        builder.AppendLine();
        builder.AppendLine("| Package | Project | Kind | Status | Exit code |");
        builder.AppendLine("| --- | --- | --- | --- | --- |");
        foreach (var entry in report.Entries)
        {
            builder.AppendLine($"| `{entry.PackageId}` | `{entry.ProjectPath}` | `{(entry.IsTool ? "tool" : "package")}` | `{FormatStatus(entry.Status)}` | `{entry.ExitCode}` |");
        }

        builder.AppendLine();
        builder.AppendLine("## Details");
        foreach (var entry in report.Entries.Where(entry => !string.IsNullOrWhiteSpace(entry.Output)))
        {
            builder.AppendLine();
            builder.AppendLine($"### {entry.PackageId}");
            builder.AppendLine();
            builder.AppendLine("```text");
            builder.AppendLine(entry.Output.TrimEnd());
            builder.AppendLine("```");
        }

        return builder.ToString().TrimEnd() + Environment.NewLine;
    }

    private static string FormatStatus(PackageSmokeInstallStatus status)
    {
        return status switch
        {
            PackageSmokeInstallStatus.Restored => "restored",
            PackageSmokeInstallStatus.Failed => "failed",
            _ => status.ToString()
        };
    }
}

/// <summary>
/// Request for a protected NuGet package publish workflow.
/// </summary>
/// <param name="RepositoryRoot">Repository root used for plan resolution.</param>
/// <param name="ManifestPath">Checked-in package manifest path.</param>
/// <param name="ArtifactsInputPath">Directory containing validated <c>.nupkg</c> files.</param>
/// <param name="ArtifactManifestPath">Machine-readable artifact manifest path.</param>
/// <param name="PublishLogPath">Markdown publish ledger path.</param>
/// <param name="Source">NuGet source URL.</param>
/// <param name="ApiKeyEnvironmentVariable">Environment variable that supplies the NuGet API key.</param>
/// <param name="DurableTemplateEvidenceDirectory">Trusted exact-ID OS receipt download required for template publication.</param>
/// <param name="DurableTemplateSourceCommit">Expected full source revision supplied independently by the protected workflow.</param>
/// <param name="TailwindEvidence">Original candidate and native evidence required when the resolved plan contains Tailwind; omitted for non-Tailwind plans.</param>
internal sealed record PackagePublishRequest(
    string RepositoryRoot,
    string ManifestPath,
    string ArtifactsInputPath,
    string ArtifactManifestPath,
    string PublishLogPath,
    string Source,
    string ApiKeyEnvironmentVariable,
    TailwindPublicationRequest? TailwindEvidence = null,
    string? DurableTemplateEvidenceDirectory = null, string? DurableTemplateSourceCommit = null);

/// <summary>
/// Trusted workflow identity and paths needed to validate a Tailwind publication. Values are supplied from protected
/// job outputs and the exact ID-based downloads, never inferred from evidence JSON. The uploaded start receipt is
/// separately identified because a locally written receipt cannot authorize a push.
/// </summary>
/// <param name="RepositoryRoot">Exact checked-out source root.</param>
/// <param name="ArtifactsInputPath">Exact producer bundle download directory.</param>
/// <param name="ArtifactManifestPath">Manifest inside the producer bundle.</param>
/// <param name="ProducerSubjectPath">Subject inside the producer bundle.</param>
/// <param name="ProducerArtifactId">Immutable producer upload ID from the protected workflow.</param>
/// <param name="ExpectedSubjectSha256">SHA-256 of serialized producer subject from the protected output.</param>
/// <param name="RepositoryId">Numeric repository identity.</param>
/// <param name="ProducerRunId">Original workflow run ID that packed the candidate.</param>
/// <param name="SourceCommit">Full source commit expected in the checkout and verifier stamp.</param>
/// <param name="AggregateInputPath">Exact aggregate artifact download directory.</param>
/// <param name="AggregateArtifactId">Immutable aggregate upload ID.</param>
/// <param name="ExpectedAggregateSha256">SHA-256 of the serialized aggregate JSON.</param>
/// <param name="PublicationDirectory">Prepared, disjoint package archive directory.</param>
/// <param name="PublicationStartReceiptPath">Start receipt from its completed immutable upload.</param>
/// <param name="PublicationStartArtifactId">ID returned by that successful upload or exact recovery.</param>
/// <param name="ReportDirectory">Fresh diagnostics directory disjoint from inputs.</param>
/// <param name="DocsNativeEvidence">Downloaded, immutable Docs native proof when the candidate carries host-only assets.</param>
internal sealed record TailwindPublicationRequest(
    string RepositoryRoot,
    string ArtifactsInputPath,
    string ArtifactManifestPath,
    string ProducerSubjectPath,
    string ProducerArtifactId,
    string ExpectedSubjectSha256,
    string RepositoryId,
    string ProducerRunId,
    string SourceCommit,
    string AggregateInputPath,
    string AggregateArtifactId,
    string ExpectedAggregateSha256,
    string PublicationDirectory,
    string PublicationStartReceiptPath,
    string PublicationStartArtifactId,
    string ReportDirectory,
    DocsNativeEvidenceInput? DocsNativeEvidence = null);

/// <summary>Reads a NuGet credential only after publication evidence has passed validation.</summary>
internal interface IReleaseCredentialProvider
{
    /// <summary>Returns the named credential or null when it is unavailable.</summary>
    string? Read(string environmentVariable);
}

/// <summary>Production credential reader for protected NuGet jobs.</summary>
internal sealed class EnvironmentReleaseCredentialProvider : IReleaseCredentialProvider
{
    /// <inheritdoc />
    public string? Read(string environmentVariable) => Environment.GetEnvironmentVariable(environmentVariable);
}

/// <summary>Validates original Tailwind evidence and returns the confined prepared files to push.</summary>
internal interface ITailwindPublicationEvidenceValidator
{
    /// <summary>
    /// Validates the producer, complete native evidence, uploaded start receipt, and prepared file inventory before
    /// credential acquisition. Every returned path must be a regular file inside the publication directory.
    /// </summary>
    Task<IReadOnlyList<PlannedPackageArtifact>> ValidateAsync(
        TailwindPublicationRequest request,
        PackageArtifactManifest manifest,
        IReadOnlyList<PlannedPackageArtifact> originalEntries,
        CancellationToken cancellationToken);
}

/// <summary>Default Tailwind publisher validator, delegated to the shared evidence workflow.</summary>
internal sealed class TailwindPublicationEvidenceValidator : ITailwindPublicationEvidenceValidator
{
    /// <inheritdoc />
    public Task<IReadOnlyList<PlannedPackageArtifact>> ValidateAsync(
        TailwindPublicationRequest request,
        PackageArtifactManifest manifest,
        IReadOnlyList<PlannedPackageArtifact> originalEntries,
        CancellationToken cancellationToken)
        => TailwindEvidenceWorkflow.ValidatePublicationAsync(request, manifest, originalEntries, cancellationToken);
}

/// <summary>
/// Request for the post-publish smoke install and tool verification workflow.
/// </summary>
/// <param name="RepositoryRoot">Repository root used for path display and validation.</param>
/// <param name="ManifestPath">Checked-in package manifest path used to revalidate the artifact manifest.</param>
/// <param name="ArtifactManifestPath">Machine-readable artifact manifest path.</param>
/// <param name="WorkDirectory">Isolated smoke install work directory.</param>
/// <param name="ReportPath">Markdown smoke install report path.</param>
/// <param name="Source">NuGet source URL.</param>
/// <param name="PreflightProof">Exact-bundle proof request required for the production public-feed carrier.</param>
/// <param name="CandidatePreflightReceiptPath">Validated candidate receipt retained with the producer artifact.</param>
/// <param name="PublishedPreflightReceiptPath">Destination for the public-feed shared proof and transport receipt.</param>
internal sealed record PackageSmokeInstallRequest(
    string RepositoryRoot,
    string ManifestPath,
    string ArtifactManifestPath,
    string WorkDirectory,
    string ReportPath,
    string Source,
    DurablePreflightArtifactProofRequest? PreflightProof = null,
    string? CandidatePreflightReceiptPath = null,
    string? PublishedPreflightReceiptPath = null);

/// <summary>
/// Machine-readable artifact manifest that binds validated package artifacts to immutable hashes.
/// </summary>
/// <param name="SchemaVersion">Manifest schema version.</param>
/// <param name="PackageVersion">Exact stable or prerelease package version.</param>
/// <param name="GeneratedAtUtc">UTC timestamp when the manifest was generated.</param>
/// <param name="Entries">Manifest entries in package publish order.</param>
internal sealed record PackageArtifactManifest(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("package_version")] string PackageVersion,
    [property: JsonPropertyName("generated_at_utc")] DateTimeOffset GeneratedAtUtc,
    [property: JsonPropertyName("entries")] IReadOnlyList<PackageArtifactManifestEntry> Entries);

/// <summary>
/// One package artifact selected from the checked-in package manifest.
/// </summary>
/// <param name="PackageId">NuGet package id.</param>
/// <param name="ProjectPath">Repository-relative project path.</param>
/// <param name="Decision">Publish decision string from the package plan.</param>
/// <param name="ArtifactFileName">Package artifact file name without directory segments.</param>
/// <param name="Sha512">Lowercase hexadecimal SHA-512 hash of the package artifact.</param>
/// <param name="IsTool">Whether the artifact is a .NET tool package.</param>
/// <param name="ToolCommandName">
/// Validated command shim token carried from the package index for tool smoke verification. The value must be empty
/// when <paramref name="IsTool"/> is <see langword="false"/>. When <paramref name="IsTool"/> is
/// <see langword="true"/>, it is required and must be the same single file-name-safe command token declared in the
/// package index <c>tool_command_name</c> field.
/// </param>
internal sealed record PackageArtifactManifestEntry(
    [property: JsonPropertyName("package_id")] string PackageId,
    [property: JsonPropertyName("project_path")] string ProjectPath,
    [property: JsonPropertyName("decision")] string Decision,
    [property: JsonPropertyName("artifact_file_name")] string ArtifactFileName,
    [property: JsonPropertyName("sha512")] string Sha512,
    [property: JsonPropertyName("is_tool")] bool IsTool,
    [property: JsonPropertyName("tool_command_name")] string ToolCommandName = "");

/// <summary>
/// Publish result for a coordinated package version.
/// </summary>
/// <param name="PackageVersion">Exact stable or prerelease package version.</param>
/// <param name="Source">NuGet source URL.</param>
/// <param name="Entries">Per-package publish outcomes.</param>
/// <param name="TailwindIdentity">Original protected candidate identity for Tailwind publication, including partial outcomes.</param>
internal sealed record PackagePublishLedger(
    string PackageVersion,
    string Source,
    IReadOnlyList<PackagePublishLedgerEntry> Entries,
    TailwindPublicationIdentity? TailwindIdentity = null);

/// <summary>
/// Original immutable producer, aggregate, and uploaded start-receipt identifiers carried by a Tailwind publish
/// ledger. The IDs explain which candidate a partial or retried publication attempted; a duplicate response alone
/// does not prove the remote package has matching bytes.
/// </summary>
internal sealed record TailwindPublicationIdentity(
    string ProducerArtifactId,
    string SubjectSha256,
    string AggregateArtifactId,
    string AggregateSha256,
    string PublicationStartArtifactId);

/// <summary>
/// Publish outcome for one package artifact.
/// </summary>
/// <param name="PackageId">NuGet package id.</param>
/// <param name="ProjectPath">Repository-relative project path.</param>
/// <param name="ArtifactFileName">Package artifact file name.</param>
/// <param name="Status">Publish status.</param>
/// <param name="ExitCode">Exit code from <c>dotnet nuget push</c>, or zero for skipped packages.</param>
/// <param name="Output">Captured publish output with secrets excluded.</param>
internal sealed record PackagePublishLedgerEntry(
    string PackageId,
    string ProjectPath,
    string ArtifactFileName,
    PackagePublishStatus Status,
    int ExitCode,
    string Output);

/// <summary>
/// Publish status values written to the protected publish ledger.
/// </summary>
internal enum PackagePublishStatus
{
    Pushed,
    DuplicateReported,
    Failed,
    SkippedAfterFailure
}

/// <summary>
/// Smoke install result for packages restored and tools verified after package publishing.
/// </summary>
/// <param name="PackageVersion">Exact stable or prerelease package version.</param>
/// <param name="Source">NuGet source URL.</param>
/// <param name="Entries">Per-package smoke install outcomes.</param>
internal sealed record PackageSmokeInstallReport(
    string PackageVersion,
    string Source,
    IReadOnlyList<PackageSmokeInstallReportEntry> Entries);

/// <summary>
/// Smoke install outcome for one public package or tool.
/// </summary>
/// <param name="PackageId">NuGet package id.</param>
/// <param name="ProjectPath">Repository-relative project path.</param>
/// <param name="IsTool">Whether the package was installed as a .NET tool.</param>
/// <param name="Status">Smoke install status.</param>
/// <param name="ExitCode">Exit code from the final restore or tool command attempt.</param>
/// <param name="Output">Captured restore, install, or command output.</param>
internal sealed record PackageSmokeInstallReportEntry(
    string PackageId,
    string ProjectPath,
    bool IsTool,
    PackageSmokeInstallStatus Status,
    int ExitCode,
    string Output);

/// <summary>
/// Smoke install status values written to the smoke report.
/// </summary>
internal enum PackageSmokeInstallStatus
{
    Restored,
    Failed
}

/// <summary>
/// Computes package artifact hashes for manifest generation and publish verification.
/// </summary>
internal static class PackageHash
{
    internal static async Task<string> ComputeSha512Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA512.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static string ComputeSha512(string path)
    {
        using var stream = File.OpenRead(path);
        var hash = SHA512.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

/// <summary>
/// JSON serializer options shared by artifact manifest readers and writers.
/// </summary>
internal static class PackageArtifactJson
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true
    };
}

/// <summary>
/// Environment variables that make release automation quieter and deterministic.
/// </summary>
internal static class ReleaseEnvironment
{
    internal static readonly IReadOnlyDictionary<string, string?> Default = new Dictionary<string, string?>
    {
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1",
        ["DOTNET_NOLOGO"] = "1",
        ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
    };
}

/// <summary>
/// Formats package publish decisions for machine-readable release artifacts.
/// </summary>
internal static class PackagePublishDecisionFormatter
{
    internal static string Format(PackagePublishDecision decision)
    {
        return decision switch
        {
            PackagePublishDecision.Publish => "publish",
            PackagePublishDecision.SupportPublish => "support_publish",
            PackagePublishDecision.DoNotPublish => "do_not_publish",
            _ => decision.ToString()
        };
    }
}

/// <summary>
/// Verifies that an artifact manifest still matches the checked-in package plan and validated artifacts.
/// </summary>
internal static class PackageArtifactManifestPlanValidator
{
    internal static IReadOnlyList<PlannedPackageArtifact> Validate(
        PackagePublishPlan plan,
        PackageArtifactManifest manifest,
        string artifactsInputPath)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactsInputPath);

        if (plan.Entries.Count != manifest.Entries.Count)
        {
            throw new PackageIndexException(
                $"Package artifact manifest contains {manifest.Entries.Count} entries, but the package plan contains {plan.Entries.Count} entries.");
        }

        var plannedEntries = new List<PlannedPackageArtifact>(plan.Entries.Count);
        for (var index = 0; index < plan.Entries.Count; index++)
        {
            var planEntry = plan.Entries[index];
            var manifestEntry = manifest.Entries[index];
            var expectedDecision = PackagePublishDecisionFormatter.Format(planEntry.Decision);
            if (!string.Equals(planEntry.PackageId, manifestEntry.PackageId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(planEntry.ProjectPath, manifestEntry.ProjectPath, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(expectedDecision, manifestEntry.Decision, StringComparison.OrdinalIgnoreCase)
                || planEntry.IsTool != manifestEntry.IsTool
                || !string.Equals(planEntry.ToolCommandName, manifestEntry.ToolCommandName, StringComparison.Ordinal))
            {
                throw new PackageIndexException(
                    $"Package artifact manifest entry {index + 1} does not match package plan entry '{planEntry.PackageId}'.");
            }

            var artifactPath = Path.Combine(artifactsInputPath, manifestEntry.ArtifactFileName);
            if (!File.Exists(artifactPath))
            {
                throw new PackageIndexException($"Package artifact '{manifestEntry.ArtifactFileName}' for '{manifestEntry.PackageId}' does not exist.");
            }

            var actualHash = PackageHash.ComputeSha512(artifactPath);
            if (!string.Equals(actualHash, manifestEntry.Sha512, StringComparison.OrdinalIgnoreCase))
            {
                throw new PackageIndexException($"Package artifact '{manifestEntry.ArtifactFileName}' for '{manifestEntry.PackageId}' does not match the manifest SHA-512 hash.");
            }

            plannedEntries.Add(new PlannedPackageArtifact(manifestEntry, artifactPath));
        }

        return plannedEntries;
    }
}

/// <summary>
/// Package artifact that has been matched to both the checked-in plan and artifact manifest.
/// </summary>
/// <param name="ManifestEntry">Manifest entry for the artifact.</param>
/// <param name="ArtifactPath">Resolved artifact path on disk.</param>
internal sealed record PlannedPackageArtifact(
    PackageArtifactManifestEntry ManifestEntry,
    string ArtifactPath);
