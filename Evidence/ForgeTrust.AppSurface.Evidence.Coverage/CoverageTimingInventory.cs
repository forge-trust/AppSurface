using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Checks whether collector timings attest one successful run for the declared projects.</summary>
internal static class CoverageTimingInventory
{
    /// <summary>Identifies the failed timing check so callers can retain their boundary diagnostics.</summary>
    internal enum Failure
    {
        /// <summary>The run summary differs from the declared configuration, collector, merge result or report count.</summary>
        Summary,
        /// <summary>The number of timing rows differs from the declared project count.</summary>
        ProjectCount,
        /// <summary>The declared or observed project identities are invalid or do not match.</summary>
        ProjectInventory,
        /// <summary>A project did not finish successfully with a coverage artifact.</summary>
        ProjectExecution
    }

    /// <summary>Checks the run summary, exact project inventory, and successful completion of every project.</summary>
    /// <param name="timings">The parsed timing document. Each required field must appear exactly once with its declared type.</param>
    /// <param name="expectedProjects">The trusted repository-relative project paths.</param>
    /// <param name="configuration">The expected build configuration.</param>
    /// <param name="driver">The expected coverage driver.</param>
    /// <param name="normalizeProjectSeparators">Whether observed Windows path separators map to forward slashes.</param>
    /// <returns>The failed check, or null when the timing evidence is complete.</returns>
    internal static Failure? GetFailure(JsonElement timings, IReadOnlyList<string> expectedProjects,
        string configuration, string driver, bool normalizeProjectSeparators = false)
    {
        if (expectedProjects is not { Count: > 0 } || expectedProjects.Any(string.IsNullOrWhiteSpace))
            return Failure.ProjectInventory;

        var remaining = expectedProjects.ToHashSet(StringComparer.Ordinal);
        if (remaining.Count != expectedProjects.Count)
            return Failure.ProjectInventory;

        if (string.IsNullOrEmpty(configuration) || string.IsNullOrEmpty(driver)
            || !MatchesString(timings, "configuration", configuration)
            || !MatchesString(timings, "coverageDriver", driver)
            || !TryGetUniqueProperty(timings, "merge", JsonValueKind.Object, out var merge)
            || !MatchesInteger(merge, "exitCode", 0)
            || !TryGetUniqueProperty(timings, "artifacts", JsonValueKind.Object, out var artifacts)
            || !MatchesInteger(artifacts, "coverageFiles", expectedProjects.Count))
            return Failure.Summary;

        if (!TryGetUniqueProperty(timings, "projects", JsonValueKind.Array, out var projects)
            || projects.GetArrayLength() != expectedProjects.Count)
            return Failure.ProjectCount;

        foreach (var entry in projects.EnumerateArray())
        {
            if (!TryGetUniqueProperty(entry, "project", JsonValueKind.String, out var projectValue)
                || projectValue.GetString() is not { } project
                || !remaining.Remove(normalizeProjectSeparators ? project.Replace('\\', '/') : project))
                return Failure.ProjectInventory;
        }

        foreach (var entry in projects.EnumerateArray())
        {
            if (!MatchesString(entry, "executionStatus", CoverageTimingExecutionStatusNames.Completed)
                || !MatchesInteger(entry, "exitCode", 0)
                || !MatchesString(entry, "coverageArtifactStatus", "produced"))
                return Failure.ProjectExecution;
        }

        return null;
    }

    private static bool MatchesString(JsonElement element, string name, string expected) =>
        TryGetUniqueProperty(element, name, JsonValueKind.String, out var property) && property.ValueEquals(expected);

    private static bool MatchesInteger(JsonElement element, string name, int expected) =>
        TryGetUniqueProperty(element, name, JsonValueKind.Number, out var property)
        && property.TryGetInt32(out var actual) && actual == expected;

    /// <summary>Reads a required JSON field only when it occurs once with the specified type.</summary>
    /// <param name="element">The object containing the field.</param>
    /// <param name="name">The exact field name.</param>
    /// <param name="kind">The required JSON value type.</param>
    /// <param name="value">The field value when the read succeeds.</param>
    /// <returns>Whether the field was present exactly once with the required type.</returns>
    internal static bool TryGetUniqueProperty(
        JsonElement element, string name, JsonValueKind kind, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;

        var found = false;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.NameEquals(name)) continue;
            if (found || property.Value.ValueKind != kind) return false;

            found = true;
            value = property.Value;
        }

        return found;
    }
}
