using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Core;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.AppSurfaceKeycloakDiagnosticCodes;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.AppSurfaceKeycloakException;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakRunLayout;
using static ForgeTrust.AppSurface.Auth.Keycloak.DarwinArm64FileInterop;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Builds public configuration and stages the local payload, certificates, and protected inputs.</summary>
/// <remarks>Public configuration can be built before acquiring the lease. The coordinator checks volume ownership
/// before staging and credential resolution and removes inputs only after verifying stopped workloads.</remarks>
internal sealed class SupervisedKeycloakRunStager(
    string runRoot, string ownerId, AppSurfaceKeycloakRegistrationSnapshot registration)
{
    private QualifiedLeaseDirectory.FileId? _runDirectoryId;
    private bool _runDirectoryCollision;

    /// <summary>Gets the owner directory used consistently for reservation, staging, and cleanup.</summary>
    internal string RunDirectory { get; } = PathUtils.PathUnder(runRoot, ownerId);

    /// <summary>Creates private staging and copies the packaged binary closure needed for the volume observers.</summary>
    /// <remarks>Acquires the directory identity before copying so shutdown can verify partially staged inputs.</remarks>
    /// <param name="workerSource">The published worker payload directory.</param>
    /// <param name="ct">The caller's staging cancellation token.</param>
    [SupportedOSPlatform("macos")]
    internal async Task StageWorkerAsync(string workerSource, CancellationToken ct)
    {
        Directory.CreateDirectory(runRoot, QualifiedLeaseDirectory.PrivateDirectoryMode);
        _runDirectoryId = QualifiedLeaseDirectory.TryCreatePrivateRunDirectory(runRoot, ownerId);
        if (_runDirectoryId is null)
        {
            _runDirectoryCollision = true;
            throw StagingFailure();
        }
        foreach (var directory in new[] { Worker, State, Public, EmptyNuGet, AnchorPrivate, ServerPrivate, WorkerPrivate })
        {
            Directory.CreateDirectory(directory.HostPath(RunDirectory), QualifiedLeaseDirectory.PrivateDirectoryMode);
        }
        await CopyPayloadAsync(workerSource, Worker.HostPath(RunDirectory), ct);
    }

    /// <summary>Verifies the exact run directory before cleanup.</summary>
    /// <returns>False when exclusive creation definitively found a pre-existing path and wrote no inputs.</returns>
    /// <exception cref="AppSurfaceKeycloakException">Acquisition is unresolved or the acquired directory changed identity, so owned shutdown is unverified.</exception>
    internal bool HasVerifiedRunDirectoryForCleanup()
    {
        if (_runDirectoryCollision) return false;
        if (_runDirectoryId is not { } expected || QualifiedLeaseDirectory.ReadPrivateDirectoryId(RunDirectory) != expected)
            throw ForSupervisedExecution(OwnedShutdownUnverified);
        return true;
    }

    /// <summary>Resolves each typed parameter once, then stages worker, server, and workload inputs under ownership.</summary>
    /// <remarks>All bindings are resolved and validated before public inputs are screened and credential files are written.
    /// Every workload gets a payload directory, and each seed gets a private input file even when it declares no bindings.</remarks>
    /// <param name="bindings">The registered administrator, client, and provider parameter references.</param>
    /// <param name="workloadPlans">The run's normalized workload declarations and validated staging policies.</param>
    /// <param name="publicConfiguration">The generated fields and immutable consumer inputs already checked for name collisions.</param>
    /// <param name="historicalServerUser">Whether to stage the qualified historical server mount.</param>
    /// <param name="postgres">Optional dependency sharing only the migration’s screened database bindings.</param>
    /// <param name="observePublicInputRejection">Optional test observation invoked only when public input screening rejects.</param>
    /// <param name="ct">The caller's staging cancellation token.</param>
    /// <returns>Resolved private values for checking subsequent Docker arguments and environment.</returns>
    [SupportedOSPlatform("macos")]
    internal async Task<IReadOnlyList<string>> StageInputsAsync(
        AppSurfaceKeycloakCredentialSnapshot bindings,
        IEnumerable<WorkloadPlan> workloadPlans,
        PublicConfiguration publicConfiguration, bool historicalServerUser,
        Func<CancellationToken, Task>? observePublicInputRejection, SupervisedPostgresDependency? postgres, CancellationToken ct)
    {
        var prepared = await PrepareInputsAsync(bindings, workloadPlans, publicConfiguration,
            observePublicInputRejection, ct);

        ct.ThrowIfCancellationRequested();
        WriteOwnerFile(Desired, registration.DesiredJson.Span);
        CreateCertificate();
        if (prepared.AnchorBytes is { } anchorBytes) WriteOwnerFile(AnchorInput, anchorBytes);
        WriteOwnerFile(Bootstrap, prepared.BootstrapBytes);
        if (historicalServerUser)
            PrepareHistoricalServerMount();
        WriteOwnerFile(WorkerBindings, prepared.WorkerBindingsBytes);
        WriteOwnerJson(PublicConfig, prepared.PublicDocument);
        if (postgres is not null)
            postgres.Stage(prepared.Workloads.Single(item => item.Plan.Declaration.Name == postgres.Migration.Name).PrivateInputs,
                prepared.Secrets);
        foreach (var (plan, inputs) in prepared.Workloads)
        {
            ct.ThrowIfCancellationRequested();
            await StageWorkloadPayloadAsync(plan, ct);

            if (plan.PrivateInput is { } privateInput)
            {
                Directory.CreateDirectory(privateInput.Mount.HostPath(RunDirectory),
                    QualifiedLeaseDirectory.PrivateDirectoryMode);
                WriteOwnerJson(privateInput, inputs);
            }
        }

        return prepared.Secrets;
    }

    /// <summary>Stages a workload whose entry assembly exists and whose Core assembly, if supplied, matches the packaged worker.</summary>
    private async Task StageWorkloadPayloadAsync(WorkloadPlan plan, CancellationToken ct)
    {
        var declaration = plan.Declaration;
        var target = plan.Payload.HostPath(RunDirectory);
        Directory.CreateDirectory(target);
        await CopyPayloadAsync(declaration.PayloadDirectory, target, ct);
        if (!File.Exists(PayloadPathUnder(target, declaration.AssemblyName))) throw StagingFailure();

        var coreAssembly = PathUtils.PathUnder(target, WorkerCoreAssembly.Name);
        if (!File.Exists(coreAssembly)) return;

        using var staged = File.OpenRead(coreAssembly);
        using var packaged = File.OpenRead(WorkerCoreAssembly.HostPath(RunDirectory));
        if (!await HaveSameAssemblyBytesAsync(staged, packaged, ct)) throw StagingFailure();
    }

    /// <summary>Resolves and validates the run's input documents in memory before staging them.</summary>
    private async Task<PreparedInputs> PrepareInputsAsync(
        AppSurfaceKeycloakCredentialSnapshot bindings,
        IEnumerable<WorkloadPlan> workloadPlans,
        PublicConfiguration publicConfiguration,
        Func<CancellationToken, Task>? observePublicInputRejection, CancellationToken ct)
    {
        var options = registration.Options;
        var values = new Dictionary<ParameterResource, string>(ReferenceEqualityComparer.Instance);
        async Task<string> Value(IResourceBuilder<ParameterResource> parameter, KeycloakWorkerInputRole role)
        {
            if (!values.TryGetValue(parameter.Resource, out var value))
            {
                value = await parameter.Resource.GetValueAsync(ct) ?? throw StagingFailure();
                values.Add(parameter.Resource, value);
            }
            if (value.Length > KeycloakWorkerProtocol.MaximumCharacters(role)) throw StagingFailure();
            if (role == KeycloakWorkerInputRole.ClientSecret)
            {
                try
                {
                    if (!KeycloakClientCredentialText.IsValidForCapture(value)) throw StagingFailure();
                }
                catch (EncoderFallbackException) { throw StagingFailure(); }
            }
            else if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)) throw StagingFailure();
            return value;
        }
        var user = await Value(bindings.AdminUsername, KeycloakWorkerInputRole.AdministratorUsername);
        var password = await Value(bindings.AdminPassword, KeycloakWorkerInputRole.AdministratorPassword);
        var client = bindings.ClientSecret is { } clientBinding
            ? await Value(clientBinding, KeycloakWorkerInputRole.ClientSecret)
            : null;
        AppSurfaceKeycloakPortPreflight.ThrowIfOccupied(options.KeycloakPort, nameof(options.KeycloakPort));
        AppSurfaceKeycloakPortPreflight.ThrowIfOccupied(options.WebProofPort, nameof(options.WebProofPort));
        var providers = ImmutableDictionary.CreateBuilder<string, string>();
        foreach (var (alias, binding) in bindings.IdentityProviderSecrets)
            providers.Add(alias, await Value(binding, KeycloakWorkerInputRole.BrokerSecret));

        // Resolve seed-only parameters before screening public inputs for secrets.
        var workloads = new List<(WorkloadPlan Plan, Dictionary<string, string> PrivateInputs)>();
        foreach (var plan in workloadPlans)
        {
            var inputs = new Dictionary<string, string>();
            if (plan.PrivateInput is not null)
            {
                foreach (var (name, binding) in plan.Declaration.PrivateInputs)
                    inputs.Add(name, await Value(binding, KeycloakWorkerInputRole.WorkloadPrivateInput));
            }
            workloads.Add((plan, inputs));
        }
        var secrets = values.Where(binding => binding.Key.Secret).Select(binding => binding.Value).ToArray();
        try
        {
            EnsurePublicInputsSafe(publicConfiguration.ConsumerInputs, secrets);
        }
        catch (AppSurfaceKeycloakException error) when (error.Code == AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding)
        {
            if (observePublicInputRejection is not null) await observePublicInputRejection(ct);
            throw;
        }

        var anchorBytes = client is null ? null : SerializeBoundedJson(
            new KeycloakMemoryAnchorInput(ownerId, registration.Projection.Authority, registration.Projection.ClientId, client),
            KeycloakWorkerProtocol.MaximumSerializedMemoryAnchorInputBytes);
        var workerBindingsBytes = SerializeBoundedJson(KeycloakWorkerBindings.ForSupervised(
            registration.TransportOrigin.OriginalString + "/", user, password, providers.ToImmutable(),
            client is null ? null : ClientReference.ContainerPath, ownerId),
            KeycloakWorkerProtocol.MaximumSerializedWorkerBindingsBytes);
        var publicDocument = publicConfiguration.ToDocument();
        var serverConfig = $"bootstrap-admin-username={EscapeKeycloakConfigValue(user)}\nbootstrap-admin-password={EscapeKeycloakConfigValue(password)}\n";
        return new(anchorBytes, Encoding.UTF8.GetBytes(serverConfig), workerBindingsBytes,
            publicDocument, workloads, secrets);
    }

    /// <summary>Holds the validated documents and resolved workload inputs for this staging operation.</summary>
    private sealed record PreparedInputs(
        byte[]? AnchorBytes,
        byte[] BootstrapBytes,
        byte[] WorkerBindingsBytes,
        IReadOnlyDictionary<string, object?> PublicDocument,
        IReadOnlyList<(WorkloadPlan Plan, Dictionary<string, string> PrivateInputs)> Workloads,
        IReadOnlyList<string> Secrets);

    /// <summary>Escapes the supported value for both the properties file and Keycloak's expression parser.</summary>
    internal static string EscapeKeycloakConfigValue(string value)
    {
        // The properties parser decodes \\$ to \$ before Keycloak evaluates the value.
        var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("$", @"\\$", StringComparison.Ordinal);
        return escaped.StartsWith(' ') ? "\\" + escaped : escaped;
    }

    /// <summary>Prepares generated public fields and checks for case-insensitive key collisions before acquiring ownership.</summary>
    /// <param name="publicInputs">The immutable snapshot of registered consumer fields.</param>
    /// <returns>The immutable inputs needed to assemble the document after credential screening.</returns>
    /// <exception cref="AppSurfaceKeycloakException">A consumer name is duplicated or reserved.</exception>
    internal PublicConfiguration PreflightPublicConfiguration(ImmutableDictionary<string, string> publicInputs)
    {
        var options = registration.Options;
        var desired = registration.Desired;
        var projection = registration.Projection;
        var transport = registration.TransportOrigin;
        var config = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authority"] = projection.Authority,
            ["AdminAuthority"] = $"{transport.OriginalString}/realms/{desired.Realm}",
            ["ClientId"] = projection.ClientId,
            ["Realm"] = desired.Realm,
            ["ExpectedRunId"] = ownerId,
            ["KeycloakHost"] = transport.Host,
            ["KeycloakPort"] = transport.Port,
            ["CertificatePath"] = PublicCertificate.ContainerPath,
            ["ClientMode"] = desired.ClientMode.ToString(),
            ["ReferencePath"] = desired.ClientMode == KeycloakClientMode.Confidential ? ClientReference.ContainerPath : null,
            ["WebBaseAddress"] = $"http://localhost:{options.WebProofPort}",
            ["ListenUrl"] = $"http://0.0.0.0:{options.WebProofPort}",
            ["SeedReceiptPath"] = SeedReceipt.ContainerPath,
            ["WorkerReceiptPath"] = WorkerReceipt.ContainerPath,
            ["CallbackPath"] = projection.CallbackPath,
            ["SignedOutCallbackPath"] = projection.SignedOutCallbackPath,
        };
        var names = config.Keys.ToHashSet(config.Comparer);
        if (publicInputs.Keys.Any(name => !names.Add(name))) throw StagingFailure();
        return new(publicInputs, config.ToImmutableArray());
    }

    /// <summary>Holds generated fields and the single consumer snapshot used for screening and serialization.</summary>
    /// <param name="ConsumerInputs">The immutable consumer fields to screen and publish.</param>
    /// <param name="GeneratedFields">The package-owned fields in document order.</param>
    internal sealed record PublicConfiguration(
        ImmutableDictionary<string, string> ConsumerInputs, ImmutableArray<KeyValuePair<string, object?>> GeneratedFields)
    {
        /// <summary>Assembles the document from the preflighted fields after successful credential screening.</summary>
        internal IReadOnlyDictionary<string, object?> ToDocument()
        {
            var document = new Dictionary<string, object?>(GeneratedFields, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in ConsumerInputs)
                document.Add(name, value);
            return document;
        }
    }

    /// <summary>Stages a read-only, Keycloak-only input mount behind the private host run directory.</summary>
    /// <remarks>UID 1000 uses the mount directly, without acquiring access to the worker, seed, or host directories.
    /// The mounted files must be readable by that distinct UID. The host parent must remain owner-only.</remarks>
    private void PrepareHistoricalServerMount()
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        QualifiedLeaseDirectory.ValidatePrivateDirectory(RunDirectory);
        WriteOwnerFile(HistoricalCertificate, File.ReadAllBytes(PublicCertificate.HostPath(RunDirectory)));
        foreach (var file in new[] { Bootstrap, ServerKey, HistoricalCertificate })
            File.SetUnixFileMode(file.HostPath(RunDirectory), UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.SetUnixFileMode(ServerPrivate.HostPath(RunDirectory),
            QualifiedLeaseDirectory.PrivateDirectoryMode | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
    }

    private void CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(System.Net.IPAddress.Loopback);
        if (registration.Options.Authority is { IsLoopback: false } issuer) san.AddDnsName(issuer.IdnHost);
        request.CertificateExtensions.Add(san.Build());
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        WriteOwnerFile(PublicCertificate, Encoding.UTF8.GetBytes(cert.ExportCertificatePem()));
        WriteOwnerFile(ServerKey, Encoding.UTF8.GetBytes(key.ExportPkcs8PrivateKeyPem()));
    }

    private void WriteOwnerJson(MountedFile file, object value) => WriteOwnerFile(file, JsonSerializer.SerializeToUtf8Bytes(value));
    private static byte[] SerializeBoundedJson(object value, int maximumUtf8Bytes)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > maximumUtf8Bytes) throw StagingFailure();
        return bytes;
    }

    /// <summary>Creates a host file as owner read/write, flushes it, then makes it owner read-only.</summary>
    /// <remarks>The historical server mount explicitly widens selected files for its distinct container UID.</remarks>
    private void WriteOwnerFile(MountedFile file, ReadOnlySpan<byte> bytes)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        var path = file.HostPath(RunDirectory);
        using (var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        }))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
    }
    /// <summary>Rejects declared public consumer metadata containing a resolved authentication credential.</summary>
    /// <remarks>Call under ownership after administrator/client/provider resolution and before publishing public input. Consumer account semantics remain consumer-owned.</remarks>
    internal static void EnsurePublicInputsSafe(IReadOnlyDictionary<string, string> values, IEnumerable<string> authenticationSecrets)
    {
        if (SupervisedKeycloakCredentialGuard.ContainsResolvedSecret(authenticationSecrets, namedValues: values))
            throw AppSurfaceKeycloakCredentialBindings.Invalid();
    }

    /// <summary>Copies a payload of at most 4,096 entries, preserving native names and refusing links and existing targets.</summary>
    /// <remarks>Cancellation can leave a partial payload in the owned run directory. The coordinator verifies shutdown before cleaning private inputs.</remarks>
    /// <param name="source">The source payload directory.</param>
    /// <param name="destination">The owned destination directory.</param>
    /// <param name="ct">Cancellation to observe during enumeration and file copies.</param>
    internal static async Task CopyPayloadAsync(string source, string destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (new DirectoryInfo(source).LinkTarget is not null) throw new IOException();
        var pending = new Stack<string>();
        pending.Push(source);
        var files = new List<string>();
        var entries = 0;
        while (pending.TryPop(out var directory))
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (++entries > 4096) throw new IOException();
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) throw new IOException();
                if (Directory.Exists(child)) pending.Push(child);
                else files.Add(child);
            }
        }
        if (files.Count == 0) throw new IOException();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (new FileInfo(file).LinkTarget is not null) throw new IOException();
            var target = PayloadPathUnder(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await CopyRegularFileAsync(file, target, ct);
        }
    }

    private static async Task CopyRegularFileAsync(string source, string target, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException();
        var descriptor = OpenNative(source, OpenReadOnly | OpenNoFollowLeafFlags);
        if (descriptor < 0) throw new IOException();
        using var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        if (DarwinArm64FileMetadata.ReadNative(handle, out var metadata) != 0 || !metadata.IsRegularFile)
            throw new IOException();
        using var input = new FileStream(handle, FileAccess.Read);
        using var output = new FileStream(target, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        });
        await CopyFileContentsAsync(input, output, ct);
    }

    /// <summary>Streams one staged file with cancellation and flushes completed content to disk.</summary>
    /// <param name="input">The validated source stream.</param>
    /// <param name="output">The exclusively created destination file.</param>
    /// <param name="ct">Cancellation to observe during the transfer and around the synchronous disk flush.</param>
    internal static async Task CopyFileContentsAsync(Stream input, FileStream output, CancellationToken ct)
    {
        await input.CopyToAsync(output, ct);
        ct.ThrowIfCancellationRequested();
        output.Flush(flushToDisk: true);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Compares the complete staged and packaged assemblies byte for byte with fixed-size buffers.</summary>
    /// <param name="staged">A readable, seekable stream positioned at the start of the staged assembly.</param>
    /// <param name="packaged">A readable, seekable stream positioned at the start of the packaged assembly.</param>
    /// <param name="ct">The staging cancellation token.</param>
    /// <returns>Whether the streams have the same length and contents.</returns>
    internal static async Task<bool> HaveSameAssemblyBytesAsync(Stream staged, Stream packaged, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (staged.Length != packaged.Length) return false;

        const int chunkSize = 64 * 1024;
        var stagedBytes = new byte[chunkSize];
        var packagedBytes = new byte[chunkSize];
        while (true)
        {
            var stagedRead = await staged.ReadAtLeastAsync(stagedBytes, chunkSize, throwOnEndOfStream: false, cancellationToken: ct);
            var packagedRead = await packaged.ReadAtLeastAsync(packagedBytes, chunkSize, throwOnEndOfStream: false, cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            if (!stagedBytes.AsSpan(0, stagedRead).SequenceEqual(packagedBytes.AsSpan(0, packagedRead)))
                return false;
            if (stagedRead < chunkSize) return true;
        }
    }

    private static AppSurfaceKeycloakException StagingFailure() => ForSupervisedExecution(OwnershipUnavailable);

    private static string PayloadPathUnder(string directory, string relativeName)
    {
        // Payload names come from the host filesystem or the validated assembly filename. PathUnder intentionally
        // rejects Windows-looking syntax even on Unix, where paths such as "a:b.dll" are ordinary filenames.
        var root = Path.GetFullPath(directory);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(relativeName, root);
        if (path.Length <= prefix.Length || !path.StartsWith(prefix, StringComparison.Ordinal))
            throw new IOException();
        return path;
    }
}
