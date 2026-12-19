using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Reads the closed Observation receipt and checks its binding to the workflow, report and replay result.</summary>
/// <remarks>
/// Parsing checks shape only. The collector bounds the input files, compares the result digest before opening
/// the report, then validates both the workflow binding and the ordered N01–N03 result before composition.
/// No replay metadata can grant native acceptance.
/// </remarks>
internal sealed class ObservationReplayReceipt
{
    /// <summary>The only SDK supported by the baseline replay.</summary>
    internal const string RequiredSdk = "10.0.402";
    /// <summary>The sole selector for the N01–N03 replay and its artifact directory.</summary>
    internal const string BaselineSelector = "None";
    /// <summary>Fixed receipt label shared by schema and retained-file diagnostics.</summary>
    internal const string ReceiptDescription = "Observation coverage receipt";
    /// <summary>Fixed result label shared by schema and retained-file diagnostics.</summary>
    internal const string ResultDescription = "Observation replay result";
    private static readonly string[] ReceiptFields =
    ["schemaVersion", "commit", "tree", "sdk", "repository", "runId", "runAttempt", "reportSha256",
        "selector", "sourceCaptureSha256", "replayResultSha256"];
    private static readonly string[] ResultFields =
    ["schema", "source", "source_capture_sha256", "selector", "build_receipt_sha256", "plan_sha256", "exit",
        "skipped", "cases", "native_acceptance"];
    private static readonly string[] ResultCaseFields =
    ["case", "passed", "skipped", "procedure_sha256", "evidence_sha256"];

    private readonly string _selector;
    private readonly string _commit;
    private readonly string _tree;
    private readonly string _sdk;
    private readonly string _repository;
    private readonly string _runId;
    private readonly string _runAttempt;
    private readonly string _sourceCaptureSha256;
    private readonly string? _reportSha256;

    /// <summary>Expected digest of the exact result bytes, including the final newline.</summary>
    internal string ReplayResultSha256 { get; }

    // JsonElement.GetProperty accepts the last duplicate. Reject repeats before reading any values.
    private static void RequireExactFields(JsonElement item, string[] expected, string duplicateMessage,
        string unexpectedMessage)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in item.EnumerateObject())
            if (!fields.Add(property.Name)) throw new InvalidDataException(duplicateMessage);
        if (!fields.SetEquals(expected)) throw new InvalidDataException(unexpectedMessage);
    }

    private static string ReadRequiredString(JsonElement root, string name, string description)
    {
        var value = root.GetProperty(name);
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException($"{description} contains an invalid string field.");
        return text;
    }

    /// <summary>Reads one bounded schema-v2 receipt and rejects missing, extra and repeated fields.</summary>
    internal static ObservationReplayReceipt Parse(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Observation coverage receipt must be an object.");
        RequireExactFields(root, ReceiptFields, "Observation coverage receipt contains a duplicate property.",
            "Observation coverage receipt has an unknown or missing property.");
        if (root.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number
            || !root.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 2)
            throw new InvalidDataException("Observation coverage receipt schema version is unsupported.");
        return new ObservationReplayReceipt(root);
    }

    private ObservationReplayReceipt(JsonElement root)
    {
        string ReadString(string name) => ReadRequiredString(root, name, ReceiptDescription);

        var reportHashElement = root.GetProperty("reportSha256");
        _reportSha256 = reportHashElement.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => reportHashElement.GetString(),
            _ => throw new InvalidDataException("Observation coverage receipt contains an invalid report hash."),
        };
        _selector = ReadString("selector");
        _commit = ReadString("commit");
        _tree = ReadString("tree");
        _sdk = ReadString("sdk");
        _repository = ReadString("repository");
        _runId = ReadString("runId");
        _runAttempt = ReadString("runAttempt");
        _sourceCaptureSha256 = ReadString("sourceCaptureSha256");
        ReplayResultSha256 = ReadString("replayResultSha256");
        if ((_reportSha256 is { } report && !IsLowercaseSha256(report))
            || !IsLowercaseSha256(_sourceCaptureSha256) || !IsLowercaseSha256(ReplayResultSha256))
            throw new InvalidDataException("Observation coverage receipt hashes must be lowercase SHA-256.");
    }

    /// <summary>Checks the current collection identity, workflow attempt and digest of the actual report.</summary>
    internal void ValidateBinding(SolutionCoverageIdentity identity,
        IReadOnlyDictionary<string, string?> run, string actualReportSha256)
    {
        if (_selector != BaselineSelector || _commit != identity.Commit || _tree != identity.Tree || _sdk != RequiredSdk
            || _repository != run["GITHUB_REPOSITORY"] || _runId != run["GITHUB_RUN_ID"]
            || _runAttempt != run["GITHUB_RUN_ATTEMPT"] || _reportSha256 != actualReportSha256)
            throw new InvalidDataException("Observation coverage receipt is stale or does not match this workflow attempt and report.");
    }

    /// <summary>Checks the digest-matched result for the exact source capture and three successful cases in order.</summary>
    internal void ValidateResult(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Observation replay result must be an object.");
        RequireExactFields(root, ResultFields, "Observation replay result contains a duplicate property.",
            "Observation replay result has an unknown or missing property.");
        string ReadString(string name) => ReadRequiredString(root, name, ResultDescription);

        if (ReadString("schema") != "issue779-checkpoint1-result-v1"
            || ReadString("source") != _commit
            || ReadString("source_capture_sha256") != _sourceCaptureSha256
            || ReadString("selector") != BaselineSelector
            || !IsLowercaseSha256(ReadString("build_receipt_sha256"))
            || !IsLowercaseSha256(ReadString("plan_sha256"))
            || root.GetProperty("exit").ValueKind != JsonValueKind.Number
            || !root.GetProperty("exit").TryGetInt32(out var exit) || exit != 0
            || root.GetProperty("skipped").ValueKind != JsonValueKind.Number
            || !root.GetProperty("skipped").TryGetInt32(out var skipped) || skipped != 0
            || root.GetProperty("native_acceptance").ValueKind != JsonValueKind.False)
            throw new InvalidDataException("Observation replay result is not a successful selector-bound measurement.");

        string[] expectedCases = ["N01", "N02", "N03"];
        var cases = root.GetProperty("cases");
        if (cases.ValueKind != JsonValueKind.Array || cases.GetArrayLength() != expectedCases.Length)
            throw new InvalidDataException("Observation replay result has an invalid selector case set.");
        for (var index = 0; index < expectedCases.Length; index++)
        {
            var item = cases[index];
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Observation replay result contains an invalid case record.");
            RequireExactFields(item, ResultCaseFields, "Observation replay result contains a duplicate case property.",
                "Observation replay result contains an unknown or missing case field.");
            var caseName = item.GetProperty("case");
            var procedureHash = item.GetProperty("procedure_sha256");
            var evidenceHash = item.GetProperty("evidence_sha256");
            if (caseName.ValueKind != JsonValueKind.String
                || caseName.GetString() != expectedCases[index]
                || item.GetProperty("passed").ValueKind != JsonValueKind.True
                || item.GetProperty("skipped").ValueKind != JsonValueKind.False
                || procedureHash.ValueKind != JsonValueKind.String
                || !IsLowercaseSha256(procedureHash.GetString() ?? "")
                || evidenceHash.ValueKind != JsonValueKind.String
                || !IsLowercaseSha256(evidenceHash.GetString() ?? ""))
                throw new InvalidDataException("Observation replay result contains an unsuccessful or unbound case record.");
        }
    }

    private static bool IsLowercaseSha256(string value) => value.Length == 64
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
