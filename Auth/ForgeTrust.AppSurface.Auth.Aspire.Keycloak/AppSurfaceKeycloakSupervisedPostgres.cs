using System.Collections.Immutable;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.AppSurfaceKeycloakSupervisedOptions;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Declares one session PostgreSQL server and its complete supervised workload sequence.</summary>
/// <remarks>
/// Pass this declaration to <see cref="AppSurfaceKeycloakSupervisedRun.WithPostgres"/> before starting Aspire.
/// Use framework-dependent project outputs. The adapter creates the Aspire container and completion handles.
/// Existing projects, database resources, arbitrary images and external connection strings cannot be imported.
/// </remarks>
public sealed class AppSurfaceKeycloakSupervisedPostgres
{
    /// <summary>Gets the application database initialized by PostgreSQL and supplied as PGDATABASE to its consumers.</summary>
    /// <remarks>Use 1–63 lowercase ASCII letters, digits or underscores, starting with a letter. System databases are reserved.</remarks>
    public required string DatabaseName { get; init; }

    /// <summary>Gets the explicit creation or reuse decision for a dedicated PostgreSQL 16 volume.</summary>
    public required AppSurfaceKeycloakPostgresVolume DataVolume { get; init; }

    /// <summary>Gets the same-AppHost secret for the postgres login, supplied by file to the server and both database steps.</summary>
    public required IResourceBuilder<ParameterResource> DatabasePassword { get; init; }

    /// <summary>Gets the separate secret for the application role provisioned by the migration.</summary>
    /// <remarks>Only the reader password reaches web, at <c>/proof/database/password</c>. The application chooses the login and grants.</remarks>
    public required IResourceBuilder<ParameterResource> ReaderPassword { get; init; }

    /// <summary>Gets the finite database migration. It runs after verified realm reconciliation and database health.</summary>
    /// <remarks>Migration and mapping receive DatabasePassword and ReaderPassword in <c>/proof/private/input.json</c>.</remarks>
    public required AppSurfaceKeycloakSupervisedWorkload Migration { get; init; }

    /// <summary>Gets the required finite identity seed. Only this role declares its own private inputs.</summary>
    /// <remarks>Publish a run-bound subject receipt under <c>/proof/state</c> for mapping. The seed receives no database socket.</remarks>
    public required AppSurfaceKeycloakSupervisedWorkload IdentitySeed { get; init; }

    /// <summary>Gets the finite application step that verifies the seed receipt and maps issuer and subject to a local account.</summary>
    public required AppSurfaceKeycloakSupervisedWorkload SubjectMapping { get; init; }

    /// <summary>Gets the confidential web application released after all three finite workloads exit successfully.</summary>
    public required AppSurfaceKeycloakSupervisedWorkload Web { get; init; }

    /// <summary>Builds the role-specific grants without reading credentials or adding any Aspire resources.</summary>
    internal (AppSurfaceKeycloakSupervisedWorkload Migration, AppSurfaceKeycloakSupervisedWorkload Mapping,
        AppSurfaceKeycloakSupervisedWorkload Web) BindConsumers(
        AppSurfaceKeycloakCredentialSnapshot credentials, string keycloakVolume, string ownerId)
    {
        if (!ValidDatabaseName(DatabaseName) || DataVolume is null
            || !SupervisedPostgresDependency.DistinctVolumes(keycloakVolume, DataVolume.Name, ownerId)
            || Migration?.PrivateInputs is not { Count: 0 } || SubjectMapping?.PrivateInputs is not { Count: 0 }
            || Web?.PrivateInputs is not { Count: 0 } || IdentitySeed?.PrivateInputs is null)
            throw InvalidRegistration("Invalid PostgreSQL declaration.",
                "Choose a dedicated volume and application database and supply all four workloads with custom private inputs only on the identity seed.");

        if (DatabasePassword?.Resource is not { Secret: true } database || ReaderPassword?.Resource is not { Secret: true } reader
            || database == reader || Overlaps(credentials.AdminUsername) || Overlaps(credentials.AdminPassword)
            || Overlaps(credentials.ClientSecret) || credentials.IdentityProviderSecrets.Values.Any(Overlaps)
            || IdentitySeed.PrivateInputs.Values.Any(Overlaps))
            throw InvalidRegistration("Invalid PostgreSQL credential bindings.",
                "Use separate same-AppHost secret parameters for database and reader, distinct from all identity credentials.");

        var inputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty
            .Add(nameof(DatabasePassword), DatabasePassword).Add(nameof(ReaderPassword), ReaderPassword);
        return (Consumer(Migration) with { PrivateInputs = inputs },
            Consumer(SubjectMapping) with { PrivateInputs = inputs }, Consumer(Web));

        bool Overlaps(IResourceBuilder<ParameterResource>? binding) =>
            binding?.Resource == database || binding?.Resource == reader;

        AppSurfaceKeycloakSupervisedWorkload Consumer(AppSurfaceKeycloakSupervisedWorkload workload)
        {
            if (workload.Environment is null || workload.Environment.ContainsKey("PGDATABASE"))
                throw InvalidRegistration("Invalid PostgreSQL consumer environment.", "Leave PGDATABASE to the adapter.");
            return workload with { Environment = workload.Environment.Add("PGDATABASE", DatabaseName) };
        }
    }

    /// <summary>Accepts a single application database identifier without quoting or connection-string syntax.</summary>
    internal static bool ValidDatabaseName(string? name) => name is { Length: >= 1 and <= 63 }
        && name is not ("postgres" or "template0" or "template1")
        && char.IsAsciiLetterLower(name[0]) && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_');
}

/// <summary>Identifies a dedicated local PostgreSQL volume and authorizes exactly one startup mode.</summary>
/// <remarks>Keep the original creator id across restarts. This profile cannot adopt an existing Aspire data directory.</remarks>
public sealed class AppSurfaceKeycloakPostgresVolume
{
    private AppSurfaceKeycloakPostgresVolume(string name, string? creatorOwnerId)
    {
        if (!SupervisedDocker.IsSupportedVolumeName(name))
            throw InvalidRegistration("Invalid PostgreSQL volume.", "Supply a valid Docker volume name of 2–128 characters.");
        Name = name;
        CreatorOwnerId = creatorOwnerId;
    }

    /// <summary>Gets the exact Docker volume name, distinct from the Keycloak volume.</summary>
    public string Name { get; }

    /// <summary>Gets the original owner id for reuse, or null for fresh creation.</summary>
    public string? CreatorOwnerId { get; }

    /// <summary>Authorizes creation only if the named physical volume is absent.</summary>
    /// <param name="name">A new, dedicated local volume name.</param>
    /// <returns>A first-use declaration. Save the creating run's OwnerId before RunAsync, including for failed starts.</returns>
    /// <exception cref="AppSurfaceKeycloakException">The Docker volume name is invalid.</exception>
    public static AppSurfaceKeycloakPostgresVolume Create(string name) => new(name, null);

    /// <summary>Requires an existing detached volume created for this Keycloak volume and application database.</summary>
    /// <param name="name">The original physical volume name.</param>
    /// <param name="creatorOwnerId">The original creating run's <see cref="AppSurfaceKeycloakSupervisedRun.OwnerId"/>.</param>
    /// <returns>A restart declaration that refuses missing, unrelated or unlabelled volumes.</returns>
    /// <exception cref="AppSurfaceKeycloakException">The name or creator id is invalid.</exception>
    public static AppSurfaceKeycloakPostgresVolume Reuse(string name, string creatorOwnerId) =>
        KeycloakWorkerProtocol.IsOwnerId(creatorOwnerId) ? new(name, creatorOwnerId)
            : throw InvalidRegistration("Invalid PostgreSQL volume creator.", "Supply the original creating run's OwnerId.");
}
