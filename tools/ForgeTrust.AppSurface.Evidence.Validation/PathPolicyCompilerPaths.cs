using System.Security.Cryptography;
using System.Text;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Path boundaries and stable names shared by SDK capture and Roslyn binding.</summary>
internal static class PathPolicyCompilerPaths
{
    /// <summary>Checks lexical containment of a resolved SDK path without following symbolic links.</summary>
    /// <param name="root">Absolute directory used for the boundary check.</param>
    /// <param name="path">Absolute path of a compiler input, output or target definition.</param>
    /// <returns>True for the root or a descendant. Siblings and paths on other volumes are outside.</returns>
    internal static bool IsContainedBy(string root, string path)
    {
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>Formats a resolved path relative to its snapshot for owner identities and diagnostics.</summary>
    internal static string RelativePath(string root, string path)
        => Path.GetRelativePath(root, Path.GetFullPath(path)).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>Returns a stable 16-digit hex suffix for SDK artifacts and unnamed compilations.</summary>
    internal static string Hash(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];
}
