using ForgeTrust.AppSurface.Evidence.Cli;

namespace ForgeTrust.AppSurface.Cli;

/// <summary>Rejects conflicting evidence selectors before CliFx discards empty option values.</summary>
internal static class EvidenceProfileArgumentAdmission
{
    /// <summary>Returns a stable diagnostic for a mixed or explicitly empty named selection, if present.</summary>
    internal static string? Inspect(string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Length < 2
            || !string.Equals(arguments[0], "evidence", StringComparison.OrdinalIgnoreCase)
            || !(string.Equals(arguments[1], "explain", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arguments[1], "run", StringComparison.OrdinalIgnoreCase))
            || arguments.Skip(2).Any(static argument => argument is "--help" or "-h"))
        {
            return null;
        }

        var profileOptionCount = 0;
        var blankProfileSupplied = false;
        var pathSupplied = false;
        var diffFileSupplied = false;
        for (var index = 2; index < arguments.Length; index++)
        {
            var argument = arguments[index];
            if (argument == "--profile")
            {
                profileOptionCount++;
                var value = index + 1 < arguments.Length && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal)
                    ? arguments[++index]
                    : string.Empty;
                blankProfileSupplied |= string.IsNullOrWhiteSpace(value);
            }
            else if (argument.StartsWith("--profile=", StringComparison.Ordinal))
            {
                profileOptionCount++;
                blankProfileSupplied |= string.IsNullOrWhiteSpace(argument["--profile=".Length..]);
            }

            pathSupplied |= IsOption(argument, "--path");
            diffFileSupplied |= IsOption(argument, "--diff-file");
        }

        if (EvidencePlanningRequest.CheckMixedSelectors(profileOptionCount > 0, pathSupplied, diffFileSupplied) is { } conflict)
        {
            return conflict.Message;
        }

        if (profileOptionCount == 1 && blankProfileSupplied)
        {
            return "ASEVD121: Evidence requested profile ID is empty. "
                + "Fix: Pass the exact, case-sensitive profile ID declared by --policy.";
        }

        return null;
    }

    private static bool IsOption(string argument, string option) =>
        string.Equals(argument, option, StringComparison.Ordinal)
        || argument.StartsWith(option + "=", StringComparison.Ordinal);
}
