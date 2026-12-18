namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Checks paths used to read and stage validation evidence.</summary>
internal static class ValidationFilePaths
{
    /// <summary>Rejects missing paths and links anywhere in the path, including its ancestors.</summary>
    /// <param name="path">The existing file or directory to check.</param>
    /// <exception cref="InvalidDataException">The path is missing or contains a link.</exception>
    internal static void RequireUnlinked(string path)
    {
        try
        {
            for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Coverage collection paths cannot contain links.");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("Coverage collection input is missing.", exception);
        }
    }
}
