namespace NamedProfile.Library;

public static class Decision
{
    public static string Select(bool primary)
    {
        if (primary)
        {
            return "primary";
        }

        return "alternate";
    }
}
