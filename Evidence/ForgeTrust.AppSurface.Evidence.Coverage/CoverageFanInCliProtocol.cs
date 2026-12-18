using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Shared terminal result contract for the installed coverage fan-in commands and their callers.</summary>
internal static class CoverageFanInCliProtocol
{
    /// <summary>Maximum UTF-8 bytes in one terminal JSON response, including a committed result file.</summary>
    internal const int MaximumResultBytes = 1024 * 1024;

    /// <summary>Returns the result of a successful terminal envelope for the requested version and operation.</summary>
    /// <param name="terminal">The parsed, bounded terminal JSON envelope.</param>
    /// <param name="contractVersion">The schema version selected for the operation.</param>
    /// <param name="operation">The operation that produced the envelope.</param>
    /// <returns>The result object backed by the caller's JSON document.</returns>
    /// <remarks>Callers validate delivery, accounting, or gate evidence for their own use of the result.</remarks>
    /// <exception cref="InvalidDataException">The envelope identity, result shape, or success status differs.</exception>
    internal static JsonElement RequireSuccessfulResult(JsonElement terminal, int contractVersion, string operation)
    {
        if (terminal.GetProperty("schemaVersion").GetInt32() != contractVersion
            || terminal.GetProperty("operation").GetString() != operation
            || terminal.GetProperty("status").GetString() != "succeeded")
            throw new InvalidDataException("The coverage operation result has a different contract identity or status.");

        var result = terminal.GetProperty("result");
        if (result.ValueKind != JsonValueKind.Object
            || (contractVersion == 3 && result.GetProperty("outcome").GetString() != "succeeded"))
            throw new InvalidDataException("The coverage operation did not return a successful result.");

        return result;
    }

    /// <summary>Requires the successful accept or verify result to match the requested gate.</summary>
    /// <param name="result">The result object returned from terminal envelope validation.</param>
    /// <param name="contractVersion">The validated terminal schema version.</param>
    /// <param name="operation">The validated accept or verify operation.</param>
    /// <param name="patchRequired">Whether the request selects aggregate and patch coverage.</param>
    /// <returns>The v3 patch applicability object backed by the caller's JSON document, or null when none is required.</returns>
    /// <exception cref="InvalidDataException">The result fails verification, acceptance, or the requested patch outcome or shape.</exception>
    internal static JsonElement? RequireVerifiedGateResult(
        JsonElement result, int contractVersion, string operation, bool patchRequired)
    {
        if (!result.GetProperty("verified").GetBoolean()
            || (operation == "accept" && !result.GetProperty("accepted").GetBoolean())
            || result.GetProperty("patchOutcome").GetString() != (patchRequired ? "PatchAccepted" : "PatchNotRequested"))
            throw new InvalidDataException("The coverage result did not include a verified outcome for the requested gate.");

        if (contractVersion != 3) return null;

        result.TryGetProperty("patchApplicability", out var applicability);
        if (patchRequired)
        {
            if (applicability.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The v3 CLI accepted result omitted its typed patch applicability claim.");

            return applicability;
        }

        if (applicability.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new InvalidDataException("The v3 aggregate-only result included an unrequested patch applicability claim.");

        return null;
    }
}
