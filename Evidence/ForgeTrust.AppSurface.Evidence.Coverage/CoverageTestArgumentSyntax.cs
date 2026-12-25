using System.Diagnostics.CodeAnalysis;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Bounds forwarded test arguments and recognizes literal MSBuild property assignments.</summary>
/// <remarks>
/// The settings reader consumes only the SDK prefix. Reload planning bounds the entire vector, including
/// arguments after the VSTest separator. Callers decide which assignments are valid for their command.
/// </remarks>
internal static class CoverageTestArgumentSyntax
{
    /// <summary>Maximum number of supplied tokens, including any VSTest arguments.</summary>
    internal const int MaximumArgumentCount = 1024;
    private const int MaximumArgumentCharacters = 64 * 1024;
    private const int MaximumSingleArgumentCharacters = 16 * 1024;

    /// <summary>Counts a token against the individual and cumulative character limits.</summary>
    /// <param name="argument">The next unmodified token.</param>
    /// <param name="totalCharacters">Characters consumed so far, initially zero. Updated only on success.</param>
    /// <returns>False for an absent or over-limit token.</returns>
    internal static bool TryCountArgument([NotNullWhen(true)] string? argument, ref int totalCharacters)
    {
        if (argument is null || argument.Length > MaximumSingleArgumentCharacters
            || totalCharacters > MaximumArgumentCharacters - argument.Length)
            return false;
        totalCharacters += argument.Length;
        return true;
    }

    /// <summary>Checks the size of the complete argument vector, including test-host settings.</summary>
    /// <param name="arguments">The original test arguments, in their supplied order.</param>
    /// <returns>True when every argument and the complete vector fit the inspection limits.</returns>
    /// <remarks>This check never modifies the argument list or includes argument values in diagnostics.</remarks>
    internal static bool AreArgumentsWithinLimits(IReadOnlyList<string> arguments)
    {
        if (arguments.Count > MaximumArgumentCount) return false;
        var total = 0;
        foreach (var argument in arguments)
        {
            if (!TryCountArgument(argument, ref total)) return false;
        }
        return true;
    }

    /// <summary>Recognizes a joined MSBuild property option and extracts its literal payload.</summary>
    /// <param name="argument">One unmodified test argument.</param>
    /// <param name="payload">The text after the option separator, including any assignments.</param>
    /// <returns>True when the argument is a supported joined property option.</returns>
    /// <remarks>
    /// This identifies the option shape only. Callers must validate the payload before projecting it
    /// into another command. A separate value follows <see cref="IsSplitPropertyOption"/> instead.
    /// </remarks>
    internal static bool TryGetPropertyPayload(string argument, out string payload)
    {
        var separator = argument.IndexOfAny([':', '=']);
        if (separator > 0 && IsSplitPropertyOption(argument[..separator]))
        {
            payload = argument[(separator + 1)..];
            return true;
        }

        payload = string.Empty;
        return false;
    }

    /// <summary>Identifies an MSBuild property option whose payload is the next argument.</summary>
    /// <param name="argument">One unmodified test argument.</param>
    /// <returns>True for a supported split property option.</returns>
    /// <remarks>The caller must check that the following argument exists and contains valid assignments.</remarks>
    internal static bool IsSplitPropertyOption(string argument) => argument.Equals("--property", StringComparison.OrdinalIgnoreCase)
        || argument.Equals("--p", StringComparison.OrdinalIgnoreCase)
        || argument.Equals("/property", StringComparison.OrdinalIgnoreCase)
        || argument.Equals("-property", StringComparison.OrdinalIgnoreCase)
        || argument.Equals("/p", StringComparison.OrdinalIgnoreCase)
        || argument.Equals("-p", StringComparison.OrdinalIgnoreCase);

    /// <summary>Splits literal SDK property assignments without splitting commas or semicolons inside quoted values.</summary>
    /// <param name="payload">Property text after a split or joined option.</param>
    /// <returns>Original text for MSBuild, trimmed name and unquoted value. A null value indicates invalid syntax.</returns>
    /// <remarks>
    /// Preserve a bare name so the driver can reject owned properties even if the caller omitted the equals sign.
    /// An explicit empty value is valid and can clear a project default. Never log caller text or values.
    /// </remarks>
    internal static IEnumerable<(string Literal, string Name, string? Value)> PropertyAssignments(string payload)
    {
        var start = 0;
        var quoted = false;
        for (var i = 0; i < payload.Length; i++)
        {
            if (payload[i] == '"')
            {
                // Only whole values may be quoted. Reject embedded or escaped quotes instead of
                // guessing where an assignment ends and potentially hiding a settings override.
                var valid = quoted
                    ? payload[i - 1] != '\\' && (i + 1 == payload.Length || payload[i + 1] is ';' or ',')
                    : i > start && payload.IndexOf('=', start, i - start) == i - 1;
                if (!valid)
                {
                    yield return (string.Empty, string.Empty, null);
                    yield break;
                }
                quoted = !quoted;
            }
            else if (!quoted && payload[i] is ';' or ',')
            {
                yield return Parse(payload[start..i]);
                start = i + 1;
            }
        }
        yield return quoted ? (string.Empty, string.Empty, null) : Parse(payload[start..]);

        static (string Literal, string Name, string? Value) Parse(string literal)
        {
            var equals = literal.IndexOf('=');
            if (equals < 0) return (literal, literal.Trim(), null);
            if (equals == 0) return (literal, string.Empty, null);
            return (literal, literal[..equals].Trim(), literal[(equals + 1)..].Trim('"'));
        }
    }
}
