using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Owns a temporary Git checkout for evidence identity and reuse tests.</summary>
/// <remarks>
/// Use a <c>using</c> declaration to clean up the original directory. Setup failures also remove it.
/// The physical root uses <see cref="TestPathUtils.ResolveDirectoryAliases"/> with its 40-level alias limit.
/// </remarks>
internal sealed class EvidenceTestRepository : IDisposable
{
    private readonly TestDirectory _directory;

    private EvidenceTestRepository(string root, TestDirectory directory)
    {
        _directory = directory;
        Root = root;
    }

    /// <summary>Physical path of the owned directory, checked against the top level reported by Git.</summary>
    internal string Root { get; }

    /// <summary>Creates an empty checkout with an isolated, process-local Git identity and hooks disabled.</summary>
    internal static async Task<EvidenceTestRepository> CreateAsync()
    {
        var created = Directory.CreateTempSubdirectory("evidence-identity-coverage-");
        var directory = new TestDirectory(created.FullName);
        try
        {
            // Resolve the owned directory independently of Git, including macOS /var -> /private/var.
            var repository = new EvidenceTestRepository(TestPathUtils.ResolveDirectoryAliases(created.FullName), directory);
            await repository.GitAsync("init", "--quiet", "--template=");
            var gitRoot = Path.GetFullPath((await repository.GitAsync("rev-parse", "--show-toplevel")).Trim());
            if (!string.Equals(repository.Root, gitRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Git did not initialize the fixture-owned directory.");
            return repository;
        }
        catch
        {
            // Never use a Git-derived path as deletion authority, even when initialization fails.
            directory.Dispose();
            throw;
        }
    }

    /// <summary>Copies a verified, self-contained fixture into a separately owned directory.</summary>
    /// <remarks>Only use with immutable templates. Keep Git initialization and inherited-environment
    /// tests on <see cref="CreateAsync"/> so they exercise the real setup commands.</remarks>
    /// <param name="copyTo">Prepared copier for the fully seeded template.</param>
    internal static EvidenceTestRepository Copy(Action<string> copyTo)
    {
        var directory = new TestDirectory(Directory.CreateTempSubdirectory("evidence-copy-").FullName);
        try
        {
            var destination = TestPathUtils.PathUnder(TestPathUtils.ResolveDirectoryAliases(directory.Path), "repo");
            copyTo(destination);
            return new EvidenceTestRepository(destination, directory);
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    /// <summary>Creates parent directories and writes or replaces a file relative to the checkout root.</summary>
    internal async Task WriteAsync(string path, string contents)
    {
        var fullPath = TestPathUtils.PathUnder(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllTextAsync(fullPath, contents);
    }

    /// <summary>Stages all changes and creates a local commit, allowing an empty initial tree.</summary>
    internal async Task CommitAsync()
    {
        await GitAsync("add", "--all");
        await GitAsync("commit", "--quiet", "--allow-empty", "-m", "identity coverage");
    }

    private Task<string> GitAsync(params string[] arguments)
        => EvidenceGitTestRunner.RunIdentityFixtureAsync(Root, arguments);

    /// <summary>Removes only the directory allocated during creation.</summary>
    public void Dispose() => _directory.Dispose();
}

/// <summary>Initializes one empty Git repository for an xUnit class and gives each case a private copy.</summary>
/// <remarks>Only the initial Git files are shared as a template. Every copy owns its worktree, index,
/// objects and repository namespace. Use a real clone or worktree command to test those relationships.</remarks>
public class EvidenceRepositoryTemplate : IAsyncLifetime
{
    private EvidenceTestRepository _repository = null!;
    private Action<string> _copyTo = null!;

    /// <summary>Initializes Git and verifies the physical root before any case can copy it.</summary>
    public async Task InitializeAsync()
    {
        _repository = await EvidenceTestRepository.CreateAsync();
        try
        {
            await SeedAsync(_repository);
            _copyTo = TestGitCommandRunner.PrepareFixtureCopy(_repository.Root);
        }
        catch
        {
            _repository.Dispose();
            throw;
        }
    }

    /// <summary>Populates the baseline once, before it becomes read-only. The default leaves HEAD unborn.</summary>
    internal virtual Task SeedAsync(EvidenceTestRepository repository) => Task.CompletedTask;

    /// <summary>Returns an isolated checkout. Dispose it after all child processes have exited.</summary>
    internal EvidenceTestRepository Copy() => EvidenceTestRepository.Copy(_copyTo);

    /// <summary>Copies the template into an unused path owned and cleaned up by a larger fixture.</summary>
    internal void CopyTo(string destination) => _copyTo(destination);

    /// <summary>Removes the template after the class has finished using it.</summary>
    public Task DisposeAsync()
    {
        _repository?.Dispose();
        return Task.CompletedTask;
    }
}
