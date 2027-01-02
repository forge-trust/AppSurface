using System.Text.Json;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Writes GitHub event files for the repository collector, CLI and path policy tests.</summary>
internal static class RepositoryEventFixture
{
    /// <summary>Writes the PR target and tested head exactly as the event supplies them, before merge-base selection.</summary>
    internal static Task<string> WritePullRequestAsync(string root, string target, string head) =>
        WriteAsync(root, new
        {
            pull_request = new
            {
                @base = new { sha = target },
                head = new { sha = head },
            },
        }, "pull-request.json");

    /// <summary>Writes an event under the test root, preserving missing or invalid fields for rejection tests.</summary>
    /// <returns>The path to the event file. Reusing a filename replaces the previous payload.</returns>
    internal static async Task<string> WriteAsync(string root, object payload, string fileName = "event.json")
    {
        var path = TestPathUtils.PathUnder(root, fileName);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(payload));
        return path;
    }
}
