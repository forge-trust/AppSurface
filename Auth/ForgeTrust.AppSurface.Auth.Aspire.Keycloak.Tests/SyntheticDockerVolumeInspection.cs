using System.Text.Json;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

/// <summary>Builds the local volume-inspect response used by the supervised test fixtures.</summary>
internal static class SyntheticDockerVolumeInspection
{
    internal static string Serialize(string name, string mountpoint, string createdAt = "created", string? postgresBinding = null) =>
        JsonSerializer.Serialize(new[]
        {
            new
            {
                Name = name,
                Driver = "local",
                Scope = "local",
                CreatedAt = createdAt,
                Mountpoint = mountpoint,
                Options = (object?)null,
                Labels = postgresBinding is null ? null : new Dictionary<string, string>
                {
                    [SupervisedPostgresDependency.VolumeLabel] = postgresBinding
                }
            }
        });
}
