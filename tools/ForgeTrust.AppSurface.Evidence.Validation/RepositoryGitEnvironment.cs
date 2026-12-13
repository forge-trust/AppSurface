namespace ForgeTrust.AppSurface.RepositoryTooling;

/// <summary>Keeps proof commands tied to Git discovery from the requested working directory.</summary>
internal static class RepositoryGitEnvironment
{
    /// <summary>Environment names that can redirect Git to another checkout, index, or object store.</summary>
    internal static IReadOnlyList<string> RepositoryOverrides { get; } = Array.AsReadOnly(new[]
    {
        "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY",
        "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_IMPLICIT_WORK_TREE", "GIT_PREFIX", "GIT_NAMESPACE",
        "GIT_GRAFT_FILE", "GIT_SHALLOW_FILE", "GIT_REPLACE_REF_BASE",
    });
}
