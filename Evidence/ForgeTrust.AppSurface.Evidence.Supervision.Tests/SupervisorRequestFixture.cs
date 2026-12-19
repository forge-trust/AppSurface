namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Creates valid supervisor request fields for tests that exercise the request parser.</summary>
internal static class SupervisorRequestFixture
{
    /// <summary>Creates a fresh, mutable request in its expected wire property order.</summary>
    /// <returns>A dictionary with independent list values and no optional binding fields.</returns>
    internal static Dictionary<string, object?> Create() => new(StringComparer.Ordinal)
    {
        ["schema"] = "evidence-supervisor-linux-v1",
        ["mode"] = "observation",
        ["tool_root"] = "/opt/tool",
        ["runtime_root"] = "/opt/runtime",
        ["runtime_host"] = "/opt/runtime/dotnet",
        ["entry_path"] = "/opt/tool/Worker.dll",
        ["policy_file"] = "/opt/tool/policy.json",
        ["subject_root"] = "/work/subject",
        ["base_revision"] = new string('a', 40),
        ["subject_revision"] = new string('b', 40),
        ["workflow_identity"] = "workflow-1",
        ["paths"] = new[] { "src/Calculation.cs" },
        ["observation_profile_ids"] = new[] { "profile-1" },
        ["observation_producer_ids"] = new[] { "producer-1" },
        ["job_deadline_utc"] = "2001-01-01T00:00:00Z",
        ["admission_seconds"] = 10,
        ["start_seconds"] = 30,
        ["collection_seconds"] = 15,
        ["cleanup_seconds"] = 60,
        ["stopping_seconds"] = 1,
    };
}
