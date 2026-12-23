using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>Elapsed time in whole milliseconds for the prebuilt producer's observable phases.</summary>
internal sealed class TestPhaseTimings
{
    /// <summary>Gets or sets time spent listing tests, including the isolated runner checks.</summary>
    public long DiscoveryMilliseconds { get; set; }

    /// <summary>Gets or sets time spent executing and reading the results.</summary>
    public long ExecutionMilliseconds { get; set; }

    /// <summary>Gets or sets time spent reconciling the inventory and results.</summary>
    public long ReconciliationMilliseconds { get; set; }
}

/// <summary>Validates the version 2 prebuilt receipt after the caller verifies its artifact on disk.</summary>
/// <remarks>
/// Version 2 binds the ordinary project rows to a producer, protected record, inventory, Release configuration
/// and framework. Each row also contains discovery, execution and reconciliation durations in milliseconds.
/// The verifier cannot recover test identities from the receipt. Group selection hashes are checked for shape
/// and for the known empty selection where applicable.
/// </remarks>
internal static class TestBuildReceipt
{
    private const int MaximumBytes = 1024 * 1024;

    /// <summary>Checks for a canonical lowercase SHA-256 digest.</summary>
    internal static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Checks that a framework name is bounded and safe to include in a receipt.</summary>
    internal static bool IsFramework(string? value) =>
        value is { Length: > 0 and <= 128 } && value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-');

    /// <summary>Checks the exact canonical bytes, plan binding, project semantics and producer claim.</summary>
    /// <param name="bytes">The independently checked receipt bytes.</param>
    /// <param name="plan">The independently replayed plan.</param>
    /// <param name="result">The producer result from the checked manifest.</param>
    /// <param name="framework">The framework independently read from the protected record.</param>
    /// <exception cref="InvalidDataException">The receipt is malformed, inconsistent or does not match its binding.</exception>
    internal static void Verify(ReadOnlyMemory<byte> bytes, EvidencePlan plan, EvidenceProducerResult result, string framework)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(result);
        try
        {
            Require(bytes.Length is > 0 and <= MaximumBytes);
            var binding = plan.TestBuild;
            Require(binding is not null && IsSha256(binding.RecordSha256) && IsSha256(binding.InventorySha256) && IsFramework(framework));
            Require(plan.Profile.Producers.Count == 1);
            var producer = plan.Profile.Producers[0];
            Require(producer.Kind == EvidenceTestProducerContract.Kind && producer.Id == result.ProducerId
                && producer.Test?.Projects.Count == 1 && producer.Test.Projects[0].Prebuilt);
            Require(result.ProducerKey is null && result.OriginManifestDigest is null && result.OriginCompletedAt is null
                && result.ElapsedMilliseconds >= 0);

            var declared = producer.Test!.Projects[0];
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            var rows = root.GetProperty("projects");
            Require(rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() == 1);
            var row = rows[0];
            var reasonText = row.GetProperty("reason").GetString();
            Require(Enum.TryParse<TestRunReason>(reasonText, ignoreCase: false, out var reason) && Enum.IsDefined(reason));
            var counts = new TestRunCounts(
                row.GetProperty("discovered").GetInt32(), row.GetProperty("executed").GetInt32(),
                row.GetProperty("passed").GetInt32(), row.GetProperty("failed").GetInt32(), row.GetProperty("skipped").GetInt32());
            var subReason = row.GetProperty("subReason").GetString();
            var selection = declared.Group is null ? null : row.GetProperty("selectionSha256").GetString();
            var minimum = declared.MinimumTests ?? 1;
            Require(minimum >= 1 && ValidCounts(counts, minimum, reason) && ValidSubReason(reason, subReason));
            if (declared.Group is not null)
            {
                Require(selection is null || IsSha256(selection));
                if (counts.Discovered > 0)
                {
                    Require(selection is not null && selection != TestEvidenceProducer.ComputeSelectionSha256([]));
                }
                else if (reason == TestRunReason.EmptyDiscovery)
                {
                    Require(selection == TestEvidenceProducer.ComputeSelectionSha256([]));
                }
                else
                {
                    Require(selection is null);
                }
            }

            var timings = new TestPhaseTimings
            {
                DiscoveryMilliseconds = row.GetProperty("discoveryMilliseconds").GetInt64(),
                ExecutionMilliseconds = row.GetProperty("executionMilliseconds").GetInt64(),
                ReconciliationMilliseconds = row.GetProperty("reconciliationMilliseconds").GetInt64(),
            };
            Require(timings.DiscoveryMilliseconds >= 0 && timings.ExecutionMilliseconds >= 0 && timings.ReconciliationMilliseconds >= 0);
            Require((decimal)timings.DiscoveryMilliseconds + timings.ExecutionMilliseconds + timings.ReconciliationMilliseconds <= result.ElapsedMilliseconds);
            Require(ValidTimings(reason, timings, counts));

            var filter = EvidenceTestProducerContract.GetEffectiveFilter(declared);
            var filterHash = filter is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(filter))).ToLowerInvariant();
            var project = new TestProjectOutcome(declared.Path, filterHash, minimum, counts, reason, subReason, "", [], null)
            {
                Group = declared.Group,
                SelectionSha256 = selection,
            };
            var projects = new[] { project };
            var outcome = TestRunReasons.Aggregate([reason]);
            Require(result.Outcome == outcome);
            Require(outcome == EvidenceProducerOutcome.Passed
                ? result.SatisfiedAssertionIds.SequenceEqual([EvidenceTestProducerContract.AssertionId], StringComparer.Ordinal)
                : result.SatisfiedAssertionIds.Count == 0);
            Require(result.Diagnostic == TestEvidenceProducer.FormatDiagnostic(projects));

            // Re-encoding rejects unknown, duplicate, missing, reordered and noncanonical fields as well as
            // mismatched identity, filter, minimum, group, configuration, framework and digests.
            var canonical = TestEvidenceProducer.SerializeReceipt(projects, producer.Id, binding, framework, [timings]);
            Require(bytes.Span.SequenceEqual(canonical));
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or OverflowException or ArgumentException or InvalidDataException)
        {
            // Parser and property errors can contain untrusted text. Never propagate them to the operator.
            throw new InvalidDataException("The prebuilt test receipt is invalid or does not match the protected plan.");
        }
    }

    private static void Require([DoesNotReturnIf(false)] bool condition)
    {
        if (!condition)
        {
            throw new InvalidDataException();
        }
    }

    private static bool ValidCounts(TestRunCounts counts, int minimum, TestRunReason reason)
    {
        if (counts.Discovered < 0 || counts.Executed < 0 || counts.Passed < 0 || counts.Failed < 0 || counts.Skipped < 0
            || (long)counts.Passed + counts.Failed != counts.Executed)
        {
            return false;
        }

        var noResults = counts.Executed == 0 && counts.Skipped == 0;
        var matched = (long)counts.Executed + counts.Skipped == counts.Discovered;
        return reason switch
        {
            TestRunReason.ProjectNotFound or TestRunReason.ToolchainUnavailable or TestRunReason.MultiTargetUnsupported
                or TestRunReason.RunSettingsUnsupported or TestRunReason.UnsupportedRunner or TestRunReason.BuildFailed
                or TestRunReason.DiscoveryFailed or TestRunReason.EmptyDiscovery or TestRunReason.NotRun => counts.Discovered == 0 && noResults,
            TestRunReason.DeadlineExceeded => noResults,
            TestRunReason.RunAborted or TestRunReason.ResultsMissingOrStale => counts.Discovered > 0 && noResults,
            TestRunReason.BelowMinimum => counts.Discovered > 0 && counts.Discovered < minimum,
            TestRunReason.AmbiguousIdentity or TestRunReason.MissingResult => counts.Discovered >= minimum,
            TestRunReason.UnexpectedResult => counts.Discovered >= minimum && (long)counts.Executed + counts.Skipped > counts.Discovered,
            TestRunReason.TestsFailed => counts.Discovered >= minimum && matched && counts.Failed > 0,
            TestRunReason.TestsSkipped => counts.Discovered >= minimum && matched && counts.Failed == 0 && counts.Skipped > 0,
            TestRunReason.Complete => counts.Discovered >= minimum && matched && counts.Failed == 0 && counts.Skipped == 0,
            _ => false,
        };
    }

    private static bool ValidSubReason(TestRunReason reason, string? subReason) => (subReason is null && reason != TestRunReason.DiscoveryFailed)
        || (reason == TestRunReason.BuildFailed && subReason is "OutputTooLarge" or "OutputDrainTimedOut" or "OutputTooLargeAndDrainTimedOut")
        || (reason == TestRunReason.DiscoveryFailed && subReason is "ExitCode" or "ListingShapeUnrecognized"
            or "OutputTooLarge" or "OutputDrainTimedOut" or "OutputTooLargeAndDrainTimedOut");

    private static bool ValidTimings(TestRunReason reason, TestPhaseTimings timings, TestRunCounts counts)
    {
        if (reason is TestRunReason.ProjectNotFound or TestRunReason.ToolchainUnavailable or TestRunReason.MultiTargetUnsupported
            or TestRunReason.RunSettingsUnsupported or TestRunReason.UnsupportedRunner or TestRunReason.BuildFailed or TestRunReason.NotRun)
        {
            return timings.DiscoveryMilliseconds == 0 && timings.ExecutionMilliseconds == 0 && timings.ReconciliationMilliseconds == 0;
        }

        if (reason is TestRunReason.DiscoveryFailed or TestRunReason.EmptyDiscovery || counts.Discovered == 0)
        {
            return timings.ExecutionMilliseconds == 0 && timings.ReconciliationMilliseconds == 0;
        }

        return reason is not (TestRunReason.RunAborted or TestRunReason.ResultsMissingOrStale or TestRunReason.DeadlineExceeded)
            || timings.ReconciliationMilliseconds == 0;
    }
}
