using ForgeTrust.AppSurface.Evidence.Cli;

namespace ForgeTrust.AppSurface.Cli;

/// <summary>Rejects ambiguous evidence selectors before CliFx merges option occurrences.</summary>
internal static class EvidenceProfileArgumentAdmission
{
    private const string ProfileOption = "--" + EvidenceNamedPlanningCommandBase.ProfileOptionName;
    private const string JoinedProfileOptionPrefix = ProfileOption + "=";

    /// <summary>Returns a stable diagnostic for a mixed, repeated, or empty named selection, if present.</summary>
    /// <param name="arguments">Raw CLI arguments, with the command route either split or in one argument.</param>
    /// <returns>A diagnostic before input handling, or null when CliFx should continue.</returns>
    internal static string? Inspect(string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var routeLength = FindRouteLength(arguments);
        if (routeLength == 0
            || arguments.Skip(routeLength).Any(static argument => argument == "-h"
                || string.Equals(argument, "--help", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var profileOptionCount = 0;
        var blankProfileSupplied = false;
        var pathSupplied = false;
        var diffFileSupplied = false;
        for (var index = routeLength; index < arguments.Length; index++)
        {
            var argument = arguments[index];
            if (string.Equals(argument, ProfileOption, StringComparison.OrdinalIgnoreCase))
            {
                profileOptionCount++;
                var value = index + 1 < arguments.Length && !IsOptionIdentifier(arguments[index + 1])
                    ? arguments[++index]
                    : string.Empty;
                blankProfileSupplied |= string.IsNullOrWhiteSpace(value);
            }
            else if (argument.StartsWith(JoinedProfileOptionPrefix, StringComparison.OrdinalIgnoreCase))
            {
                profileOptionCount++;
                blankProfileSupplied |= string.IsNullOrWhiteSpace(argument[JoinedProfileOptionPrefix.Length..]);
            }

            pathSupplied |= IsOption(argument, "--" + EvidencePlanningCommandBase.PathOptionName);
            diffFileSupplied |= IsOption(argument, "--" + EvidencePlanningCommandBase.DiffFileOptionName);
        }

        if (EvidencePlanningRequest.CheckMixedSelectors(profileOptionCount > 0, pathSupplied, diffFileSupplied) is { } conflict)
        {
            return conflict.Message;
        }

        if (profileOptionCount > 1)
        {
            return $"ASEVD221: Evidence profile was supplied more than once. Fix: Pass {ProfileOption} exactly once.";
        }

        if (blankProfileSupplied)
        {
            return "ASEVD121: Evidence requested profile ID is empty. "
                + "Fix: Pass the exact, case-sensitive profile ID declared by --policy.";
        }

        return null;
    }

    private static int FindRouteLength(string[] arguments)
    {
        if (arguments.Length > 0 && IsNamedPlanningCommand(arguments[0]))
        {
            return 1;
        }

        return arguments.Length > 1 && IsNamedPlanningCommand(string.Concat(arguments[0], " ", arguments[1])) ? 2 : 0;
    }

    private static bool IsNamedPlanningCommand(string name) =>
        string.Equals(name, EvidenceExplainCommand.CommandName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, EvidenceRunCommand.CommandName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, EvidencePrepareTestsCommand.CommandName, StringComparison.OrdinalIgnoreCase);

    private static bool IsOption(string argument, string option) =>
        string.Equals(argument, option, StringComparison.OrdinalIgnoreCase)
        || argument.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase);

    // CliFx recognizes a long or short option when its identifier starts with a letter.
    private static bool IsOptionIdentifier(string argument) =>
        (argument.Length > 2 && argument.StartsWith("--", StringComparison.Ordinal) && char.IsLetter(argument[2]))
        || (argument.Length > 1 && argument[0] == '-' && char.IsLetter(argument[1]));
}
