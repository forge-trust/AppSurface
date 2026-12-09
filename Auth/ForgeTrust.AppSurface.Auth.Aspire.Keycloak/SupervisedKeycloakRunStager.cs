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
    [SupportedOSPlatform("macos")]
    internal void StageWorker(string workerSource)
    {
        Directory.CreateDirectory(runRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _runDirectoryId = QualifiedLeaseDirectory.TryCreatePrivateRunDirectory(runRoot, ownerId);
        if (_runDirectoryId is null)
        {
            _runDirectoryCollision = true;
            throw StagingFailure();
        }
        foreach (var directory in new[] { Worker, State, Public, EmptyNuGet, AnchorPrivate, ServerPrivate, WorkerPrivate })
        {
            Directory.CreateDirectory(directory.HostPath(RunDirectory),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        CopyPayload(workerSource, Worker.HostPath(RunDirectory));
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
    /// <param name="workloadDefinitions">The run's registered workloads and their validated layouts.</param>
    /// <param name="publicConfiguration">The generated fields and immutable consumer inputs already checked for name collisions.</param>
    /// <param name="historicalServerUser">Whether to stage the qualified historical server mount.</param>
    /// <param name="observePublicInputRejection">Optional test observation invoked only when public input screening rejects.</param>
    /// <param name="ct">The caller's staging cancellation token.</param>
    /// <returns>Resolved private values for checking subsequent Docker arguments and environment.</returns>
    [SupportedOSPlatform("macos")]
    internal async Task<IReadOnlyList<string>> StageInputsAsync(
        AppSurfaceKeycloakCredentialSnapshot bindings,
        IEnumerable<(AppSurfaceKeycloakSupervisedWorkload Workload, WorkloadLayout Layout)> workloadDefinitions,
        PublicConfiguration publicConfiguration, bool historicalServerUser,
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
        var workloads = new List<(AppSurfaceKeycloakSupervisedWorkload Workload, WorkloadLayout Layout, Dictionary<string, string> PrivateInputs)>();
        foreach (var (workload, layout) in workloadDefinitions)
        {
            var inputs = new Dictionary<string, string>();
            if (layout.PrivateInput is not null)
            {
                foreach (var (name, binding) in workload.PrivateInputs)
                    inputs.Add(name, await Value(binding, KeycloakWorkerInputRole.WorkloadPrivateInput));
            }
            workloads.Add((workload, layout, inputs));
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

        var desired = registration.Desired.ToReconcileDesired();
        var desiredBytes = SerializeBoundedJson(desired, KeycloakWorkerProtocol.MaximumSerializedRealmDeclarationBytes);
        var anchorBytes = client is null ? null : SerializeBoundedJson(
            new KeycloakMemoryAnchorInput(ownerId, desired.Authority, desired.ClientId, client),
            KeycloakWorkerProtocol.MaximumSerializedMemoryAnchorInputBytes);
        var workerBindingsBytes = SerializeBoundedJson(new KeycloakWorkerBindings(
            registration.TransportOrigin.OriginalString + "/", user, password,
            ClientSecret: null, CaptureRoot: null, CaptureRunId: null, BrokerSecrets: providers.ToImmutable())
        {
            ClientCredentialReferenceFile = client is null ? null : ClientReference.ContainerPath,
            ExpectedCaptureRunId = client is null ? null : ownerId
        }, KeycloakWorkerProtocol.MaximumSerializedWorkerBindingsBytes);
        var publicDocument = publicConfiguration.ToDocument();

        WriteOwnerFile(Desired, desiredBytes);
        CreateCertificate();
        if (anchorBytes is not null) WriteOwnerFile(AnchorInput, anchorBytes);
        var serverConfig = $"bootstrap-admin-username={EscapeKeycloakConfigValue(user)}\nbootstrap-admin-password={EscapeKeycloakConfigValue(password)}\n";
        WriteOwnerFile(Bootstrap, Encoding.UTF8.GetBytes(serverConfig));
        if (historicalServerUser)
            PrepareHistoricalServerMount();
        WriteOwnerFile(WorkerBindings, workerBindingsBytes);
        WriteOwnerJson(PublicConfig, publicDocument);
        foreach (var (workload, layout, inputs) in workloads)
        {
            var target = layout.Payload.HostPath(RunDirectory);
            Directory.CreateDirectory(target);
            CopyPayload(workload.PayloadDirectory, target);
            if (!File.Exists(PayloadPathUnder(target, workload.AssemblyName))) throw StagingFailure();
            var pure = PathUtils.PathUnder(target, WorkerCoreAssembly.Name);
            if (File.Exists(pure) && !File.ReadAllBytes(pure).AsSpan().SequenceEqual(
                    File.ReadAllBytes(WorkerCoreAssembly.HostPath(RunDirectory))))
                throw StagingFailure();

            if (layout.PrivateInput is { } privateInput)
            {
                Directory.CreateDirectory(privateInput.Mount.HostPath(RunDirectory),
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                WriteOwnerJson(privateInput, inputs);
            }
        }

        return secrets;
    }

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
        var transport = registration.TransportOrigin;
        var config = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authority"] = desired.Authority.AbsoluteUri,
            ["AdminAuthority"] = $"{transport.OriginalString}/realms/{desired.Realm}",
            ["ClientId"] = desired.ClientId,
            ["Realm"] = desired.Realm,
            ["ExpectedRunId"] = ownerId,
            ["KeycloakHost"] = transport.Host,
            ["KeycloakPort"] = transport.Port,
            ["CertificatePath"] = PublicCertificate.ContainerPath,
            ["ClientMode"] = options.ClientMode.ToString(),
            ["ReferencePath"] = desired.ClientMode == KeycloakClientMode.Confidential ? ClientReference.ContainerPath : null,
            ["WebBaseAddress"] = $"http://localhost:{options.WebProofPort}",
            ["ListenUrl"] = $"http://0.0.0.0:{options.WebProofPort}",
            ["SeedReceiptPath"] = SeedReceipt.ContainerPath,
            ["WorkerReceiptPath"] = WorkerReceipt.ContainerPath,
            ["CallbackPath"] = options.CallbackPath,
            ["SignedOutCallbackPath"] = options.SignedOutCallbackPath,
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
        File.SetUnixFileMode(ServerPrivate.HostPath(RunDirectory), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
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
    private void WriteOwnerFile(MountedFile file, byte[] bytes)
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

    /// <summary>Copies a bounded payload into freshly staged storage, preserving native names and refusing links and existing targets.</summary>
    internal static void CopyPayload(string source, string destination)
    {
        if (new DirectoryInfo(source).LinkTarget is not null) throw new IOException();
        var pending = new Stack<string>();
        pending.Push(source);
        var files = new List<string>();
        var entries = 0;
        while (pending.TryPop(out var directory))
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++entries > 4096) throw new IOException();
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) throw new IOException();
                if (Directory.Exists(child)) pending.Push(child);
                else files.Add(child);
            }
        }
        if (files.Count == 0) throw new IOException();
        foreach (var file in files)
        {
            if (new FileInfo(file).LinkTarget is not null) throw new IOException();
            var target = PayloadPathUnder(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyRegularFile(file, target);
        }
    }

    private static void CopyRegularFile(string source, string target)
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException();
        var descriptor = OpenNative(source, OpenReadOnly | OpenNonBlocking | OpenNoFollow | OpenCloseOnExec);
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
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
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
