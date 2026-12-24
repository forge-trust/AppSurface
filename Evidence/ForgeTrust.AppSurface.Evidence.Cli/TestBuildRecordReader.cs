using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>Trusted identity supplied by the protected job, independent of the record and triggering SHA.</summary>
internal sealed record TestBuildIdentity(string Repository, string Run, string Attempt, string Revision, string Image)
{
    /// <summary>Uses the same trusted inputs on every invocation. No value comes from a test result.</summary>
    internal static TestBuildIdentity Read(Func<string, string?> get)
    {
        var repository = Required(get, "GITHUB_REPOSITORY");
        var run = Required(get, "GITHUB_RUN_ID");
        var attempt = Required(get, "GITHUB_RUN_ATTEMPT");
        var revision = Required(get, "APPSURFACE_TEST_REVISION");
        var image = Required(get, "APPSURFACE_TEST_IMAGE");
        var parts = image.Split("@sha256:", StringSplitOptions.None);
        if (repository.Split('/') is not [{ Length: > 0 }, { Length: > 0 }]
            || !run.All(char.IsAsciiDigit) || !attempt.All(char.IsAsciiDigit)
            || !IsDigest(revision, 40) || parts.Length != 2 || parts[0].Length == 0
            || image.StartsWith('-') || !IsDigest(parts[1]))
            throw new InvalidDataException("Invalid protected identity.");
        return new(repository, run, attempt, revision, image);
    }

    /// <summary>Rejects missing or ambiguous protected job settings.</summary>
    internal static string Required(Func<string, string?> get, string name)
    {
        var value = get(name);
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024 || value.Any(char.IsControl))
            throw new InvalidDataException("Missing protected job setting.");
        return value;
    }

    /// <summary>Checks a lowercase hexadecimal SHA-256 value or a 40-character Git object ID.</summary>
    internal static bool IsDigest(string? value, int length = 64) =>
        value?.Length == length && value.All(char.IsAsciiHexDigitLower);
}

/// <summary>Resolved Release layout for one project in the immutable graph. All paths are relative to /src.</summary>
internal sealed record TestBuildTarget(string Project, string Framework, string Assembly, string Intermediate, string Sdk, string[] References);

/// <summary>
/// Canonical non-circular preparation record. Binds the unbound policy selection, measured graph and all
/// output files. No test result or final plan digest participates in this identity.
/// </summary>
internal sealed record TestBuildRecord(
    int Version, TestBuildIdentity Identity, string Tree, string PolicySha256, string Producer, string SelectionSha256,
    string Configuration, string Platform, bool Locked, string EnvironmentSha256,
    string SourceSha256, string FeedSha256, string PackagesSha256, string IntermediatesSha256,
    TestBuildTarget[] Graph, string RuntimeSha256, string NativeSha256, TestBuildFile[] Outputs,
    long RestoreMilliseconds, long BuildMilliseconds, long InventoryMilliseconds);

/// <summary>One reader shared by explain, run and verification. The caller must still check the preserved files.</summary>
internal static class TestBuildRecordReader
{
    /// <summary>Identifies selected declarations, independently of unselected prebuilt declarations.</summary>
    internal static bool Selected(EvidencePlan plan) => plan.SelectsPrebuiltTests();

    /// <summary>Rejects unsupported selections before any project or Docker process is launched.</summary>
    internal static EvidenceTestProject Project(EvidencePlan plan)
    {
        TestEvidenceRunSupport.ValidateSelection(plan);
        if (plan.Profile.Producers is not [var producer] || !TestEvidenceRunSupport.IsTestProducer(producer)
            || producer.Test?.Projects is not [{ Prebuilt: true } project])
            throw Failure("selection");
        return project;
    }

    /// <summary>Captures all selection inputs without depending on the later plan digest.</summary>
    internal static string Selection(EvidencePlan plan) => EvidenceDigest.CanonicalSha256(new
    {
        plan.PolicyDigest,
        plan.Profile,
        plan.RequestedProfileId,
        plan.ChangedPaths,
        plan.MatchedRuleIds,
        plan.PatchSha256,
    });

    /// <summary>Validates the canonical bytes against the independent pin and exact current selection.</summary>
    internal static TestBuildRecord Read(byte[] bytes, string expected, TestBuildIdentity identity, EvidencePlan plan)
    {
        var project = Project(plan);
        if (!TestBuildIdentity.IsDigest(expected) || EvidenceDigest.Sha256(bytes) != expected)
            throw Failure("build pin");
        var record = EvidenceCanonicalJson.Deserialize<TestBuildRecord>(bytes);
        if (!bytes.AsSpan().SequenceEqual(EvidenceCanonicalJson.Serialize(record))
            || record.Version != 1 || record.Identity != identity || record.PolicySha256 != plan.PolicyDigest
            || record.SelectionSha256 != Selection(plan) || record.Producer != plan.Profile.Producers[0].Id
            || record.Configuration != "Release" || record.Platform != "linux-arm64"
            || record.Graph is not [{ } first, ..] || first.Project != project.Path || record.Outputs is not { Length: > 0 }
            || record.RestoreMilliseconds < 0 || record.BuildMilliseconds < 0 || record.InventoryMilliseconds < 0)
            throw Failure("build identity");
        return record;
    }

    /// <summary>Replays the binding from independently validated inputs. A supplied plan must already agree.</summary>
    internal static EvidencePlan Bind(EvidencePlan plan, TestBuildRecord record, string pin)
    {
        var binding = new EvidenceTestBuildBinding(pin, EvidenceDigest.CanonicalSha256(record.Outputs));
        if (plan.TestBuild is not null)
        {
            if (plan.TestBuild != binding)
                throw Failure("plan binding");
            return plan;
        }
        return BindTestBuild(plan, binding);
    }

    /// <summary>Applies validated build identities to an unbound selection through the planner.</summary>
    internal static EvidencePlan BindTestBuild(EvidencePlan plan, EvidenceTestBuildBinding binding) =>
        EvidencePlanner.BindTestBuild(plan, binding);

    /// <summary>Replays a recorded selection without exposing planner internals to every CLI consumer.</summary>
    internal static bool MatchesRecordedSelection(EvidencePlanner planner, EvidencePlan plan) =>
        planner.MatchesRecordedSelection(plan);

    /// <summary>Rejects raw tool output and host paths at the public error boundary.</summary>
    internal static EvidenceCliException Failure(string phase) => new("ASEVD223",
        $"Protected test build rejected ({phase}).",
        "Check the protected checkout, current attempt, retained files and independent pins. Start a fresh preparation if proof was lost.");

    /// <summary>Converts bounded file, JSON, tool and host failures into a phase-only error.</summary>
    internal static bool IsInputError(Exception e) => e is InvalidDataException or IOException or UnauthorizedAccessException
        or JsonException or NotSupportedException or ArgumentException or FormatException or OverflowException
        or KeyNotFoundException || e is InvalidOperationException and not EvidenceCliException;
}
