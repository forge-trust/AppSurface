namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>
/// Reads the output of <c>dotnet test --list-tests</c>: the one format both <c>appsurface coverage run</c> test hosts and
/// Evidence test discovery depend on.
/// </summary>
/// <remarks>
/// <para>
/// The format: standard output split on LF with one trailing CR stripped; a line equal to <see cref="Marker"/>; then one
/// test name per line, indented by exactly four spaces and starting with a non-space character. A filter that matches no
/// test prints no marker.
/// </para>
/// <para>
/// This type only reads; each caller applies its own policy to the result. Evidence discovery
/// (<c>DotnetCliTestRunSource</c>) refuses any unrecognized line except the zero-match notice, because its inventory
/// must be exact. The test-host partition check (<see cref="CoverageRunTestHosts.ParseListing" />) skips them, because a
/// test it fails to read is still caught when the host listings are compared with the project's.
/// </para>
/// <para>
/// <see cref="Marker" /> is the SDK's English text, so the listing command must run with <c>DOTNET_CLI_UI_LANGUAGE=en</c>;
/// otherwise a non-English machine prints no marker and both callers fail. The Evidence child-process runner
/// (<c>BoundedChildProcessRunner</c>) and the test-host listing environment in <c>coverage run</c> set it today; a new
/// caller must set it too.
/// </para>
/// <para>
/// When the SDK changes how it lists tests, fix the format here so both callers keep reading the same names.
/// </para>
/// </remarks>
internal static class DotnetTestListing
{
    /// <summary>The line that precedes the test names in <c>dotnet test --list-tests</c> output.</summary>
    public const string Marker = "The following Tests are available:";

    /// <summary>Reads listing output.</summary>
    /// <param name="output">The command's standard output.</param>
    /// <returns>
    /// How many marker lines appeared, the test names after the first marker in order and with repeats, and the
    /// non-empty lines after the first marker that are neither a marker nor a name.
    /// </returns>
    public static Reading Read(string output)
    {
        var names = new List<string>();
        var unrecognized = new List<string>();
        var markers = 0;
        foreach (var line in output.Split('\n').Select(static raw => raw.EndsWith('\r') ? raw[..^1] : raw))
        {
            if (string.Equals(line, Marker, StringComparison.Ordinal))
            {
                markers++;
            }
            else if (markers == 0 || line.Length == 0)
            {
                continue;
            }
            else if (line.Length > 4 && line.StartsWith("    ", StringComparison.Ordinal) && line[4] != ' ')
            {
                names.Add(line[4..]);
            }
            else
            {
                unrecognized.Add(line);
            }
        }

        return new Reading(markers, names, unrecognized);
    }

    /// <summary>What <see cref="Read" /> found in one listing.</summary>
    /// <param name="Markers">How many lines equal <see cref="Marker" />; a well-formed listing has exactly one.</param>
    /// <param name="Names">The test names after the first marker, in order and with repeats.</param>
    /// <param name="Unrecognized">The non-empty lines after the first marker that are not test names.</param>
    internal sealed record Reading(int Markers, IReadOnlyList<string> Names, IReadOnlyList<string> Unrecognized);
}
