using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using RealmReadyEnvironment = ForgeTrust.AppSurface.Auth.Keycloak.KeycloakWorkerProtocol.RealmReadyEnvironment;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

internal static class AppSurfaceKeycloakRealmReadyEntryPoint
{
    private static readonly TimeSpan LegacyReadinessTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan LegacyReadinessHttpTimeout = TimeSpan.FromSeconds(100);

    private static Task<int> Main(string[] args)
        => RunAsync(args, Environment.GetEnvironmentVariable, Console.Out, Console.Error, CancellationToken.None);

    /// <summary>Runs one worker, namespace fence, or volume metadata command and returns its process exit status.</summary>
    /// <param name="args">The exact mode and mode-specific file or network arguments.</param>
    /// <param name="getEnvironmentVariable">The process environment reader for baseline and pinned TLS inputs.</param>
    /// <param name="standardOutput">The writer used for JSON volume metadata.</param>
    /// <param name="standardError">The writer used for safe failure and completion messages.</param>
    /// <param name="cancellationToken">An additional cancellation source for non-process callers.</param>
    /// <param name="checkBaseline">Optional deterministic baseline verifier for dispatcher tests.</param>
    /// <param name="reconcile">Optional deterministic reconciliation runner for dispatcher tests.</param>
    /// <param name="volumeRoot">The fixed mount in the worker process or a private Linux test directory.
    /// Command arguments and the process environment never select this path.</param>
    /// <param name="readCredentialReference">Optional safe reference reader for platform-independent boundary tests.</param>
    /// <returns>A mode-specific exit code. Zero indicates a completed operation.</returns>
    internal static async Task<int> RunAsync(
        string[] args,
        Func<string, string?> getEnvironmentVariable,
        TextWriter standardOutput,
        TextWriter standardError,
        CancellationToken cancellationToken,
        Func<HttpClient, RealmBaselineDesired, Func<string, string>, CancellationToken, Task>? checkBaseline = null,
        Func<HttpClient, RealmReconcileDesired, RealmReconcileCredentials, CancellationToken, Task<RealmReconcileResult>>? reconcile = null,
        string volumeRoot = KeycloakVolumeIncarnation.VolumeRoot,
        Func<KeycloakClientCredentialReference, string>? readCredentialReference = null)
    {
        if (AppSurfaceKeycloakVolumeCommands.TryRun(args, volumeRoot, standardOutput, standardError)
            is { } volumeExitCode)
            return volumeExitCode;

        try
        {
            (Func<CancellationToken, Task<int>> Execute, TimeSpan? Timeout)? command = args switch
            {
                _ when KeycloakReconcileCommand.ParseArguments(args) is { } reconcileCommand
                    => (token => RealmReconciliationCommand.RunAsync(reconcileCommand, getEnvironmentVariable,
                        standardError, reconcile, readCredentialReference, token), KeycloakWorkerProtocol.ReconciliationTimeout),
                ["--appsurface-keycloak-memory-anchor", var input, var ready]
                    => (token => AppSurfaceKeycloakAnchorCommand.RunAsync(input, ready, token, null, standardError), null),
                [KeycloakWorkerProtocol.RealmReady] => (RunBaselineAsync, LegacyReadinessTimeout),
                _ when KeycloakOwnerFenceCommand.ParseArguments(args) is { } fence
                    => (token => AppSurfaceKeycloakAnchorCommand.RunAsync(fence.InputPath, fence.ReadyPath, token,
                        (fence.Port, fence.OwnerId), standardError), null),
                _ => null
            };
            if (command is not { } selected) return 1;

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (selected.Timeout is { } timeout) stop.CancelAfter(timeout);
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Cancel(); });
            ConsoleCancelEventHandler interrupt = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += interrupt;
            try { return await selected.Execute(stop.Token); }
            finally { Console.CancelKeyPress -= interrupt; }
        }
        catch (OperationCanceledException)
        {
            standardError.WriteLine("AppSurface Keycloak realm-ready gate was cancelled.");
            return 124;
        }
        catch (RealmBaselineException error)
        {
            standardError.WriteLine("AppSurface Keycloak realm-ready gate failed. Code: " + error.Code + ".");
            return 1;
        }
        catch (Exception)
        {
            standardError.WriteLine($"AppSurface Keycloak realm-ready gate failed. Code: {KeycloakBaselineDiagnosticCodes.InvalidOptions}.");
            return 1;
        }

        async Task<int> RunBaselineAsync(CancellationToken token)
        {
            using var http = CreateRealmHttpClient(getEnvironmentVariable, LegacyReadinessHttpTimeout);
            var baseline = Baseline(getEnvironmentVariable);
            await (checkBaseline ?? RealmBaselineVerifier.CheckOnceAsync)(http, baseline, File.ReadAllText, token);
            standardError.WriteLine("AppSurface Keycloak realm-ready gate completed.");
            return 0;
        }
    }

    private static HttpClient CreateRealmHttpClient(Func<string, string?> getEnvironmentVariable, TimeSpan timeout) =>
        KeycloakPinnedCertificate.CreateHttpClient(
            getEnvironmentVariable(KeycloakWorkerProtocol.CertificateFileEnvironmentVariable), timeout, useCookies: false);

    /// <summary>Owns configured reconciliation, its stage diagnostics, and its result receipt.</summary>
    private static class RealmReconciliationCommand
    {
        private const string ReceiptPublicationStage = "receipt-publication";

        /// <summary>Executes the configured realm request under the dispatcher cancellation token.</summary>
        internal static async Task<int> RunAsync(
            KeycloakReconcileCommand inputs,
            Func<string, string?> getEnvironmentVariable,
            TextWriter standardError,
            Func<HttpClient, RealmReconcileDesired, RealmReconcileCredentials, CancellationToken, Task<RealmReconcileResult>>? reconcile,
            Func<KeycloakClientCredentialReference, string>? readCredentialReference,
            CancellationToken token)
        {
            var executionClock = Stopwatch.StartNew();
            var stage = "configuration";
            string? receiptPath = null;
            try
            {
                receiptPath = QualifyReceiptDestination(inputs.ResultPath);
                using var http = CreateRealmHttpClient(getEnvironmentVariable, Timeout.InfiniteTimeSpan);
                var (desired, bindings) = AppSurfaceKeycloakWorkerInputs.ReadReconciliationInputs(inputs.DesiredPath, inputs.BindingsPath);
                http.BaseAddress = new Uri(bindings.BaseAddress);
                if ((bindings.CaptureRoot is null) != (bindings.CaptureRunId is null)) throw new InvalidDataException();
                stage = "client-capture";
                var clientSecret = ResolveClientCredential(desired, bindings, readCredentialReference);
                stage = "reconciliation";
                var reconciliationClock = Stopwatch.StartNew();
                var result = await (reconcile ?? RealmReconciler.ReconcileAsync)(http, desired,
                    new RealmReconcileCredentials(bindings.AdminUsername, bindings.AdminPassword, clientSecret) { BrokerSecrets = bindings.BrokerSecrets }, token);
                stage = ReceiptPublicationStage;
                var reconciliationSeconds = reconciliationClock.Elapsed.TotalSeconds;
                var envelope = new
                {
                    result,
                    elapsedSeconds = reconciliationSeconds,
                    reconciliationSeconds,
                    assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic)
                        .Select(a => new { name = a.GetName().Name, location = a.Location }).ToArray(),
                    workerReferences = typeof(AppSurfaceKeycloakRealmReadyEntryPoint).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray(),
                    pureReferences = typeof(KeycloakSecurity).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray()
                };
                PublishReceipt(receiptPath, JsonSerializer.Serialize(envelope));
                standardError.WriteLine("AppSurface Keycloak reconciliation: " + result.Code + "/" + result.Stage + ".");
                return result.Ready ? 0 : 20;
            }
            catch (Exception error) when (error is not (OperationCanceledException or RealmBaselineException))
            {
                const string code = "WorkerBoundaryFailure";
                if (receiptPath is not null)
                {
                    var workerExecutionSeconds = executionClock.Elapsed.TotalSeconds;
                    var failureReceipt = JsonSerializer.Serialize(new
                    {
                        code,
                        stage,
                        type = error.GetType().Name,
                        elapsedSeconds = workerExecutionSeconds,
                        workerExecutionSeconds
                    });
                    try
                    {
                        PublishReceipt(receiptPath, failureReceipt);
                    }
                    catch (Exception publicationError) when (publicationError is IOException or UnauthorizedAccessException
                        or ArgumentException or NotSupportedException or System.Security.SecurityException)
                    {
                        // Report the original failure if the qualified destination has become unavailable.
                    }
                }
                var stageDetail = stage == ReceiptPublicationStage ? $" Stage: {ReceiptPublicationStage}." : string.Empty;
                standardError.WriteLine($"AppSurface Keycloak realm-ready gate failed. Code: {code}.{stageDetail}");
                return 70;
            }
        }

        /// <summary>Resolves exactly one credential for a confidential client, or none for a public client.</summary>
        private static string? ResolveClientCredential(RealmReconcileDesired desired, KeycloakWorkerBindings bindings,
            Func<KeycloakClientCredentialReference, string>? readCredentialReference = null)
        {
            return (desired.Confidential, bindings.ClientSecret, bindings.CaptureRoot, bindings.CaptureRunId,
                bindings.ClientCredentialReference, bindings.ClientCredentialReferenceFile) switch
            {
                (false, null, null, null, null, null) => null,
                (true, { } secret, null, null, null, null) => secret,
                (true, null, { } root, { } runId, null, null) => RealmClientCapture.Read(root, runId),
                (true, null, null, null, { } reference, null) => ReadVerifiedReference(reference),
                (true, null, null, null, null, { } referenceFile) => ReadVerifiedReference(LoadReference(referenceFile)),
                _ => throw new InvalidDataException()
            };

            string ReadVerifiedReference(KeycloakClientCredentialReference reference)
            {
                if (reference.MemoryIdentity is null || reference.Authority.AbsoluteUri != new Uri(desired.Authority).AbsoluteUri
                    || reference.ClientId != desired.ClientId || reference.RunId != bindings.ExpectedCaptureRunId)
                    throw new InvalidDataException();
                return (readCredentialReference ?? (static value => value.Read()))(reference);
            }

            static KeycloakClientCredentialReference LoadReference(string path) =>
                AppSurfaceKeycloakWorkerInputs.ReadProtectedJson<KeycloakClientCredentialReference>(path,
                    KeycloakWorkerProtocol.MaximumSerializedCredentialReferenceBytes, minimumBytes: 1);
        }

        /// <summary>Returns the absolute receipt path after rejecting directory destinations and probing the parent.</summary>
        /// <remarks>The probe leaves an existing receipt untouched and does not reserve the destination.</remarks>
        private static string QualifyReceiptDestination(string resultPath)
        {
            var path = Path.GetFullPath(resultPath);
            if (Path.EndsInDirectorySeparator(path) || Directory.Exists(path))
                throw new InvalidDataException();

            var directory = Path.GetDirectoryName(path) ?? throw new InvalidDataException();
            var probePath = ReceiptStagingPath(directory);
            using var probe = File.OpenHandle(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.DeleteOnClose);
            return path;
        }

        /// <summary>Publishes complete JSON by replacing the receipt directory entry.</summary>
        /// <remarks>An existing receipt remains available until replacement. The destination is never opened for writing.</remarks>
        private static void PublishReceipt(string receiptPath, string json)
        {
            var stagingPath = ReceiptStagingPath(Path.GetDirectoryName(receiptPath)!);
            var file = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (file)
                using (var writer = new StreamWriter(file))
                    writer.Write(json);
                File.Move(stagingPath, receiptPath, overwrite: true);
            }
            catch
            {
                try { File.Delete(stagingPath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Keep the publication failure if the owned staging file cannot be removed.
                }
                throw;
            }
        }

        // Only a generated leaf is joined here, without adding AppSurface.Core to the standalone worker closure.
        private static string ReceiptStagingPath(string directory) =>
            Path.Combine(directory, ".receipt-" + Guid.NewGuid().ToString("N"));
    }

    /// <summary>Reads the legacy nonsecret environment contract before contacting Keycloak.</summary>
    private static RealmBaselineDesired Baseline(Func<string, string?> getEnvironmentVariable)
    {
        string Required(string key)
        {
            var value = getEnvironmentVariable(key);
            return !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidDataException();
        }

        var authority = new Uri(Required(RealmReadyEnvironment.Authority));
        var parts = authority.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (authority.Scheme != "https" || !KeycloakWorkerProtocol.IsSupportedLoopbackHost(authority.Host) || authority.UserInfo.Length != 0
            || authority.Query.Length != 0 || authority.Fragment.Length != 0 || parts.Length != 2 || parts[0] != "realms"
            || !parts[1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) throw new InvalidDataException();
        ImmutableArray<string> Uris(string key, string path)
        {
            var uris = JsonSerializer.Deserialize<string[]>(Required(key)) ?? throw new InvalidDataException();
            if (uris.Length is < 1 or > 32 || uris.Any(value => !Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https") || !KeycloakWorkerProtocol.IsSupportedLoopbackHost(uri.Host) || uri.AbsolutePath != path
                || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)) throw new InvalidDataException();
            return uris.ToImmutableArray();
        }
        var users = Required(RealmReadyEnvironment.SeededUserNames)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (users.Length == 0 || users.Distinct(StringComparer.Ordinal).Count() != users.Length) throw new InvalidDataException();
        var theme = getEnvironmentVariable(RealmReadyEnvironment.LoginThemeName);
        return new(
            Authority: authority.AbsoluteUri,
            ClientId: Required(RealmReadyEnvironment.ClientId),
            Realm: parts[1],
            RedirectUris: Uris(RealmReadyEnvironment.RedirectUris, Required(RealmReadyEnvironment.CallbackPath)),
            PostLogoutRedirectUris: Uris(RealmReadyEnvironment.PostLogoutRedirectUris, Required(RealmReadyEnvironment.SignedOutCallbackPath)),
            SeededUserNames: users.ToImmutableArray(),
            RealmImportDirectory: Required(RealmReadyEnvironment.RealmImportDirectory),
            LoginThemeName: string.IsNullOrWhiteSpace(theme) ? null : theme);
    }

}
