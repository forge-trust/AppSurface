namespace NamedProfile.Library;

/// <summary>Supplies two executable paths for the named-profile coverage proof.</summary>
public static class Decision
{
    /// <summary>Returns the label for the selected coverage path.</summary>
    /// <param name="primary">Selects the primary path when true and the alternate path otherwise.</param>
    /// <returns>The label for the selected path.</returns>
    public static string Select(bool primary)
    {
        if (primary)
        {
            return "primary";
        }

        return "alternate";
    }
}
