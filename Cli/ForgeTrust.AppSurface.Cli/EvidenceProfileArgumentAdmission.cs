using ForgeTrust.AppSurface.Evidence.Cli;

namespace ForgeTrust.AppSurface.Cli;

/// <summary>Rejects ambiguous evidence selectors before CliFx merges option occurrences.</summary>
internal static class EvidenceProfileArgumentAdmission
{
    /// <summary>Returns a stable diagnostic for a mixed, repeated, or empty named selection, if present.</summary>
    internal static string? Inspect(string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Length < 2
            || !string.Equals(arguments[0], "evidence", StringComparison.OrdinalIgnoreCase)
            || !(string.Equals(arguments[1], "explain", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arguments[1], "run", StringComparison.OrdinalIgnoreCase))
            || arguments.Skip(2).Any(static argument => argument == "-h"
                || string.Equals(argument, "--help", StringComparison.OrdinalIgnoreCase)))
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
            if (string.Equals(argument, "--profile", StringComparison.OrdinalIgnoreCase))
            {
                profileOptionCount++;
                var value = index + 1 < arguments.Length && !IsOptionIdentifier(arguments[index + 1])
                    ? arguments[++index]
                    : string.Empty;
                blankProfileSupplied |= string.IsNullOrWhiteSpace(value);
            }
            else if (argument.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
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

        if (profileOptionCount > 1)
        {
            return "ASEVD221: Evidence profile was supplied more than once. Fix: Pass --profile exactly once.";
        }

        if (blankProfileSupplied)
        {
            return "ASEVD121: Evidence requested profile ID is empty. "
                + "Fix: Pass the exact, case-sensitive profile ID declared by --policy.";
        }

        return null;
    }

    private static bool IsOption(string argument, string option) =>
        string.Equals(argument, option, StringComparison.OrdinalIgnoreCase)
        || argument.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase);

    // CliFx recognizes a long or short option when its identifier starts with a letter.
    private static bool IsOptionIdentifier(string argument) =>
        (argument.Length > 2 && argument.StartsWith("--", StringComparison.Ordinal) && char.IsLetter(argument[2]))
        || (argument.Length > 1 && argument[0] == '-' && char.IsLetter(argument[1]));
}
