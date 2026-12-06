namespace ForgeTrust.AppSurface.RepositoryTooling;

/// <summary>Defines which repository paths the package proof and local evidence fingerprint inspect.</summary>
internal static class RepositoryPackageProjectPaths
{
    /// <summary>The worktree-relative test results directory.</summary>
    internal const string TestResultsDirectory = "TestResults";

    /// <summary>The worktree-relative directory holding managed local evidence.</summary>
    internal const string LocalEvidenceDirectory = TestResultsDirectory + "/repository-evidence/local";

    /// <summary>The name of the validator-owned working directory inside managed local evidence.</summary>
    internal const string LocalEvidenceScratchName = ".scratch";

    private const string LocalEvidenceScratchPath = LocalEvidenceDirectory + "/" + LocalEvidenceScratchName;
    /// <summary>Compares repository paths using Windows case folding and ordinal comparison elsewhere.</summary>
    internal static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Whether a file name identifies a project or a project template.</summary>
    /// <param name="name">The file name to classify.</param>
    internal static bool IsProjectFile(ReadOnlySpan<char> name) =>
        name.EndsWith(".csproj", PathComparison) || name.EndsWith(".csproj.template", PathComparison);

    /// <summary>Whether to prune generated output or Git metadata during package project discovery.</summary>
    /// <param name="relativePath">The logical directory path relative to the repository root.</param>
    internal static bool ShouldSkipDirectory(string relativePath) =>
        Path.GetFileName(relativePath) is "bin" or "obj" or ".git"
        || string.Equals(relativePath.Replace(Path.DirectorySeparatorChar, '/'), LocalEvidenceScratchPath, PathComparison);
}
