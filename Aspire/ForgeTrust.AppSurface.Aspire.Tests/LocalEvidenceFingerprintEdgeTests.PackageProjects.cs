using ForgeTrust.AppSurface.RepositoryTooling;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

// The package proof and fingerprint compile the same scanner into separate tools.
public sealed partial class LocalEvidenceFingerprintEdgeTests
{
    [Fact]
    public void ParseIgnoredBuildDirectories_AcceptsOnlyGitIgnoredBuildDirectories()
    {
        var ignored = RepositoryPackageProjectPaths.ParseIgnoredBuildDirectories(
            " M src/obj/Project.csproj\0!! src/Bin/log.xml\0!! src/oBJ/\0?? src/BIN/\0!! src/other/\0!! src/Bin/\0");

        Assert.Equal(new[] { "src/Bin", "src/oBJ" }, ignored.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnumerateProjects_PrunesGitIgnoredAliasesAndPreservesLogicalProjectPaths(bool verifyPaths)
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require privileges on Windows.

        var root = Directory.CreateTempSubdirectory("package-project-paths-");
        try
        {
            var generated = Directory.CreateDirectory(TestPathUtils.PathUnder(root.FullName, "src", "Bin")).FullName;
            File.WriteAllText(TestPathUtils.PathUnder(generated, "Generated.csproj"), "<Project />");
            var input = TestPathUtils.PathUnder(root.FullName, "src", "Input.csproj");
            File.WriteAllText(input, "<Project />");
            Directory.CreateSymbolicLink(TestPathUtils.PathUnder(root.FullName, "workspace"), "src");
            var ignored = RepositoryPackageProjectPaths.ParseIgnoredBuildDirectories("!! src/Bin/\0");
            var entries = new HashSet<string>(StringComparer.Ordinal);
            var depths = new Dictionary<string, int>(StringComparer.Ordinal);

            var projects = (verifyPaths
                ? RepositoryPackageProjectPaths.EnumerateFingerprintProjects(root.FullName, ignored, ResolveCountedPath,
                    (path => Assert.True(entries.Add(path)), (path, depth) => depths.Add(path, depth)))
                : RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName, ignored)).ToArray();

            var aliasedInput = TestPathUtils.PathUnder(root.FullName, "workspace", "Input.csproj");
            Assert.Equal(new[] { input, aliasedInput }, projects.Select(project => project.LogicalPath).Order(StringComparer.Ordinal));
            Assert.Equal(input, Assert.Single(projects, project => project.LogicalPath == aliasedInput).ReadPath);
            if (verifyPaths)
            {
                var pruned = TestPathUtils.PathUnder(root.FullName, "workspace", "Bin");
                Assert.Contains(pruned, entries);
                Assert.DoesNotContain(pruned, depths.Keys);
                Assert.Equal(1, depths[TestPathUtils.PathUnder(root.FullName, "workspace")]);
            }

            var unpruned = RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName,
                verifyPaths ? new HashSet<string>(StringComparer.Ordinal) : null).ToArray();
            Assert.Contains(unpruned, project => project.LogicalPath == TestPathUtils.PathUnder(root.FullName, "workspace", "Bin", "Generated.csproj"));

            string ResolveCountedPath(string path, FileSystemInfo entry)
            {
                Assert.Contains(path, entries);
                return entry.LinkTarget is null ? entry.FullName
                    : RepositoryPackageProjectPaths.ResolveWorktreeLink(root.FullName, entry)
                        ?? throw new IOException("Could not verify fixture link.");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void EnumerateProjects_PreservesGitVisibleProjectsUnderLowercaseBuildDirectories()
    {
        var root = Directory.CreateTempSubdirectory("package-visible-build-paths-");
        try
        {
            var binProject = TestPathUtils.PathUnder(root.FullName, "bin", "Tracked.csproj");
            var objProject = TestPathUtils.PathUnder(root.FullName, "obj", "Visible.csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(binProject)!);
            Directory.CreateDirectory(Path.GetDirectoryName(objProject)!);
            File.WriteAllText(binProject, "<Project />");
            File.WriteAllText(objProject, "<Project />");

            var ignored = RepositoryPackageProjectPaths.ParseIgnoredBuildDirectories(
                " M bin/Tracked.csproj\0?? obj/Visible.csproj\0");
            var projects = RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName, ignored)
                .Select(project => project.LogicalPath)
                .Order(StringComparer.Ordinal);

            Assert.Empty(ignored);
            Assert.Equal(new[] { binProject, objProject }.Order(StringComparer.Ordinal), projects);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void EnumerateProjects_PrunesGitIgnoredAndManagedScratchAliasesAndRetainsOrdinaryLinks()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require privileges on Windows.

        var root = Directory.CreateTempSubdirectory("package-generated-aliases-");
        try
        {
            var binProject = TestPathUtils.PathUnder(root.FullName, "packages", "bin", "nested", "Bin.csproj");
            var objProject = TestPathUtils.PathUnder(root.FullName, "packages", "obj", "nested", "Obj.csproj");
            var scratchProject = TestPathUtils.PathUnder(root.FullName, "TestResults", "repository-evidence", "local", ".scratch", "Scratch.csproj");
            var visibleProject = TestPathUtils.PathUnder(root.FullName, "src", "Visible.csproj");
            foreach (var project in new[] { binProject, objProject, scratchProject, visibleProject })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(project)!);
                File.WriteAllText(project, "<Project />");
            }

            var binDirectoryAlias = TestPathUtils.PathUnder(root.FullName, "bin-alias");
            var scratchDirectoryAlias = TestPathUtils.PathUnder(root.FullName, "scratch-directory-alias");
            var visibleDirectoryAlias = TestPathUtils.PathUnder(root.FullName, "source-alias");
            Directory.CreateSymbolicLink(binDirectoryAlias, Path.GetDirectoryName(binProject)!);
            Directory.CreateSymbolicLink(scratchDirectoryAlias, Path.GetDirectoryName(scratchProject)!);
            Directory.CreateSymbolicLink(visibleDirectoryAlias, Path.GetDirectoryName(visibleProject)!);

            var binFileAlias = TestPathUtils.PathUnder(root.FullName, "BinAlias.csproj");
            var objFileAlias = TestPathUtils.PathUnder(root.FullName, "ObjAlias.csproj");
            var scratchFileAlias = TestPathUtils.PathUnder(root.FullName, "ScratchAlias.csproj");
            var visibleFileAlias = TestPathUtils.PathUnder(root.FullName, "VisibleAlias.csproj");
            File.CreateSymbolicLink(binFileAlias, binProject);
            File.CreateSymbolicLink(objFileAlias, objProject);
            File.CreateSymbolicLink(scratchFileAlias, scratchProject);
            File.CreateSymbolicLink(visibleFileAlias, visibleProject);

            var ignored = RepositoryPackageProjectPaths.ParseIgnoredBuildDirectories("!! packages/bin/\0!! packages/obj/\0");
            var projects = RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName, ignored).ToArray();
            var expected = new[]
            {
                new RepositoryPackageProjectPaths.Project(visibleProject, visibleProject),
                new RepositoryPackageProjectPaths.Project(visibleFileAlias, visibleProject),
                new RepositoryPackageProjectPaths.Project(TestPathUtils.PathUnder(visibleDirectoryAlias, "Visible.csproj"), visibleProject),
            }.OrderBy(project => project.LogicalPath, StringComparer.Ordinal);

            Assert.Equal(expected, projects.OrderBy(project => project.LogicalPath, StringComparer.Ordinal));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("src", "SRC", "bIn")]
    [InlineData("caf\u00e9", "cafe\u0301", "Bin")]
    public void EnumerateProjects_PrunesAlternateSpellingsOnlyForTheSameGeneratedDirectory(
        string reportedParent, string alternateParent, string alternateBin)
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require privileges on Windows.

        var root = Directory.CreateTempSubdirectory("package-link-case-");
        try
        {
            var generated = Directory.CreateDirectory(TestPathUtils.PathUnder(root.FullName, reportedParent, "Bin", "nested")).FullName;
            File.WriteAllText(TestPathUtils.PathUnder(generated, "Generated.csproj"), "<Project />");
            var alternate = TestPathUtils.PathUnder(root.FullName, alternateParent, alternateBin, "nested");
            var sameDirectory = Directory.Exists(alternate);
            if (!sameDirectory)
            {
                Directory.CreateDirectory(alternate);
                File.WriteAllText(TestPathUtils.PathUnder(alternate, "Input.csproj"), "<Project />");
            }

            var alias = TestPathUtils.PathUnder(root.FullName, "workspace");
            var secondAlias = TestPathUtils.PathUnder(root.FullName, "workspace-copy");
            Directory.CreateSymbolicLink(alias, alternate);
            Directory.CreateSymbolicLink(secondAlias, alternate);
            var ignored = RepositoryPackageProjectPaths.ParseIgnoredBuildDirectories($"!! {reportedParent}/Bin/\0");
            var projects = RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName, ignored).ToArray();

            Assert.DoesNotContain(projects, project => Path.GetFileName(project.LogicalPath) == "Generated.csproj");
            if (sameDirectory)
                Assert.Empty(projects);
            else
            {
                Assert.Contains(projects, project => project.LogicalPath == TestPathUtils.PathUnder(alias, "Input.csproj"));
                Assert.Contains(projects, project => project.LogicalPath == TestPathUtils.PathUnder(secondAlias, "Input.csproj"));
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void GeneratedDirectoryPaths_EmptyInventoryDoesNotExcludeFiles()
    {
        var generated = new RepositoryPackageProjectPaths.GeneratedDirectoryPaths([], CancellationToken.None);
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "src", "Project.csproj");

        Assert.False(generated.Contains(path));
        Assert.False(generated.ContainsDirectoryOrAncestor(path));
    }

    [Fact]
    public void GeneratedDirectoryPaths_ReusesSiblingScanAcrossRepeatedAliasLookups()
    {
        var parent = TestPathUtils.PathUnder(Path.GetTempPath(), "generated-directory-matcher");
        var reported = TestPathUtils.PathUnder(parent, "Bin");
        var alternate = TestPathUtils.PathUnder(parent, "bIn");
        var siblingScans = 0;
        var generated = new RepositoryPackageProjectPaths.GeneratedDirectoryPaths([reported], CancellationToken.None,
            directoryExists: _ => true, enumerateDirectories: FindSiblings);

        Assert.True(generated.Contains(alternate));
        Assert.True(generated.ContainsDirectoryOrAncestor(TestPathUtils.PathUnder(alternate, "child")));
        Assert.Equal(1, siblingScans);

        IEnumerable<string> FindSiblings(string directory)
        {
            Assert.Equal(parent, directory);
            siblingScans++;
            return [reported, TestPathUtils.PathUnder(parent, "sibling-\ufffe")];
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedDirectoryPaths_RequiresBothSpellingsToResolve(bool reportedExists)
    {
        var parent = TestPathUtils.PathUnder(Path.GetTempPath(), "generated-directory-matcher");
        var reported = TestPathUtils.PathUnder(parent, "Bin");
        var alternate = TestPathUtils.PathUnder(parent, "bIn");
        var existing = reportedExists ? reported : alternate;
        var generated = new RepositoryPackageProjectPaths.GeneratedDirectoryPaths([reported], CancellationToken.None,
            directoryExists: path => path == existing,
            enumerateDirectories: _ => throw new InvalidOperationException("A missing spelling should prevent sibling enumeration."));

        Assert.False(generated.Contains(alternate));
    }

    [Fact]
    public void GeneratedDirectoryPaths_RetainsDistinctSiblingsWithEquivalentSpellings()
    {
        var parent = TestPathUtils.PathUnder(Path.GetTempPath(), "generated-directory-matcher");
        var reported = TestPathUtils.PathUnder(parent, "Bin");
        var alternate = TestPathUtils.PathUnder(parent, "bIn");
        var generated = new RepositoryPackageProjectPaths.GeneratedDirectoryPaths([reported], CancellationToken.None,
            directoryExists: _ => true, enumerateDirectories: _ => [reported, alternate]);

        Assert.False(generated.Contains(alternate));
    }

    [Fact]
    public void GeneratedDirectoryPaths_RequiresExactSpellingWhenNormalizationFails()
    {
        var parent = TestPathUtils.PathUnder(Path.GetTempPath(), "generated-directory-matcher-\ufffe");
        var reported = TestPathUtils.PathUnder(parent, "Bin");
        var alternate = TestPathUtils.PathUnder(parent, "bIn");
        var generated = new RepositoryPackageProjectPaths.GeneratedDirectoryPaths([reported], CancellationToken.None,
            directoryExists: _ => throw new InvalidOperationException("Exact-only paths should bypass spelling verification."));

        Assert.True(generated.Contains(reported));
        Assert.False(generated.Contains(alternate));
    }

    [Fact]
    public void GeneratedDirectoryPaths_ObservesCancellationBetweenSiblingEntries()
    {
        var parent = TestPathUtils.PathUnder(Path.GetTempPath(), "generated-directory-matcher");
        var reported = TestPathUtils.PathUnder(parent, "Bin");
        var alternate = TestPathUtils.PathUnder(parent, "bIn");
        using var cancellation = new CancellationTokenSource();
        var generated = new RepositoryPackageProjectPaths.GeneratedDirectoryPaths([reported], cancellation.Token,
            directoryExists: _ => true, enumerateDirectories: FindSiblings);

        var failure = Assert.Throws<OperationCanceledException>(() => generated.Contains(alternate));

        Assert.Equal(cancellation.Token, failure.CancellationToken);

        IEnumerable<string> FindSiblings(string directory)
        {
            Assert.Equal(parent, directory);
            yield return reported;
            cancellation.Cancel();
            yield return TestPathUtils.PathUnder(parent, "other");
        }
    }

    [Fact]
    public void EnumerateProjects_LinuxNamesRejectedByNormalizationStillUseExactSpelling()
    {
        if (!OperatingSystem.IsLinux())
            return; // Linux filesystems accept U+FFFE in directory names.

        const string folder = "source-\ufffe";
        var root = Directory.CreateTempSubdirectory("package-link-noncharacter-");
        try
        {
            var generated = Directory.CreateDirectory(TestPathUtils.PathUnder(root.FullName, folder, "Bin")).FullName;
            File.WriteAllText(TestPathUtils.PathUnder(generated, "Generated.csproj"), "<Project />");
            var input = TestPathUtils.PathUnder(root.FullName, folder, "Input.csproj");
            File.WriteAllText(input, "<Project />");
            var ignored = RepositoryPackageProjectPaths.ParseIgnoredBuildDirectories($"!! {folder}/Bin/\0");

            var project = Assert.Single(RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName, ignored));
            Assert.Equal(input, project.LogicalPath);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void EnumerateProjects_ObservesCancellationBeforeClassifyingResolvedDirectory()
    {
        var root = Directory.CreateTempSubdirectory("package-link-cancel-");
        try
        {
            Directory.CreateDirectory(TestPathUtils.PathUnder(root.FullName, "workspace"));
            var alternate = TestPathUtils.PathUnder(root.FullName, "bIn");
            var ignored = RepositoryPackageProjectPaths.ParseIgnoredBuildDirectories("!! Bin/\0");
            using var cancellation = new CancellationTokenSource();
            var failure = Assert.Throws<OperationCanceledException>(() =>
                RepositoryPackageProjectPaths.EnumerateFingerprintProjects(root.FullName, ignored,
                    resolvePath: (_, _) =>
                    {
                        cancellation.Cancel();
                        return alternate;
                    },
                    budget: (_ => { }, (_, _) => { }
            ), cancellation.Token).ToArray());

            Assert.Equal(cancellation.Token, failure.CancellationToken);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveWorktreeLink_HandlesTerminatingAndCyclicChains(bool cycle)
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require privileges on Windows.

        var root = Directory.CreateTempSubdirectory("package-link-chain-");
        try
        {
            var target = TestPathUtils.PathUnder(root.FullName, "Project.csproj");
            var alias = TestPathUtils.PathUnder(root.FullName, "First.csproj");
            File.WriteAllText(target, "<Project />");
            var first = File.CreateSymbolicLink(alias, "second");
            File.CreateSymbolicLink(TestPathUtils.PathUnder(root.FullName, "second"), cycle ? "First.csproj" : "Project.csproj");

            Assert.Equal(cycle ? null : target, RepositoryPackageProjectPaths.ResolveWorktreeLink(root.FullName, first));
            var projects = RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName, null).ToArray();
            Assert.Contains(new RepositoryPackageProjectPaths.Project(target, target), projects);
            if (cycle)
                Assert.DoesNotContain(projects, project => project.LogicalPath == alias);
            else
                Assert.Contains(new RepositoryPackageProjectPaths.Project(alias, target), projects);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolveWorktreeLink_RejectsDanglingTargetsAndPreservesValidChains()
    {
        var root = Directory.CreateTempSubdirectory("package-link-dangling-");
        try
        {
            var project = TestPathUtils.PathUnder(root.FullName, "Project.csproj");
            File.WriteAllText(project, "<Project />");
            FileSystemInfo validAlias;
            FileSystemInfo danglingAlias;
            try
            {
                File.CreateSymbolicLink(TestPathUtils.PathUnder(root.FullName, "Second.csproj"), "Project.csproj");
                validAlias = File.CreateSymbolicLink(TestPathUtils.PathUnder(root.FullName, "Alias.csproj"), "Second.csproj");
                danglingAlias = File.CreateSymbolicLink(TestPathUtils.PathUnder(root.FullName, "Dangling.csproj"), "Missing.csproj");
            }
            catch (Exception exception) when (OperatingSystem.IsWindows()
                && exception is (IOException or UnauthorizedAccessException))
            {
                return; // The Windows test host does not permit symbolic-link creation.
            }

            Assert.Equal(project, RepositoryPackageProjectPaths.ResolveWorktreeLink(root.FullName, validAlias));
            Assert.Null(RepositoryPackageProjectPaths.ResolveWorktreeLink(root.FullName, danglingAlias));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolveWorktreeLink_AcceptsCanonicalEquivalentRepositoryRootSpellingWhenConfirmed()
    {
        var sandbox = Directory.CreateTempSubdirectory("package-unicode-root-link-");
        try
        {
            var repository = Directory.CreateDirectory(TestPathUtils.PathUnder(sandbox.FullName, "caf\u00e9")).FullName;
            var alternateRepository = TestPathUtils.PathUnder(sandbox.FullName, "cafe\u0301");
            if (!Directory.Exists(alternateRepository))
                return; // This filesystem does not resolve the canonical-equivalent spelling to the same directory.

            var project = TestPathUtils.PathUnder(repository, "Project.csproj");
            File.WriteAllText(project, "<Project />");
            FileSystemInfo alias;
            try
            {
                alias = File.CreateSymbolicLink(TestPathUtils.PathUnder(repository, "Alias.csproj"),
                    TestPathUtils.PathUnder(alternateRepository, "Project.csproj"));
            }
            catch (Exception exception) when (OperatingSystem.IsWindows()
                && exception is (IOException or UnauthorizedAccessException))
            {
                return; // The Windows test host does not permit symbolic-link creation.
            }

            Assert.Equal(project, RepositoryPackageProjectPaths.ResolveWorktreeLink(repository, alias));
        }
        finally
        {
            sandbox.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolveWorktreeLink_RejectsSiblingPathsThatShareTheWorktreePrefix()
    {
        var sandbox = Directory.CreateTempSubdirectory("package-root-boundary-link-");
        try
        {
            var repository = Directory.CreateDirectory(TestPathUtils.PathUnder(sandbox.FullName, "Checkout")).FullName;
            var sibling = Directory.CreateDirectory(TestPathUtils.PathUnder(sandbox.FullName, "Checkout-sibling")).FullName;
            var siblingProject = TestPathUtils.PathUnder(sibling, "Project.csproj");
            File.WriteAllText(siblingProject, "<Project />");
            FileSystemInfo alias;
            try
            {
                alias = File.CreateSymbolicLink(TestPathUtils.PathUnder(repository, "Alias.csproj"), siblingProject);
            }
            catch (Exception exception) when (OperatingSystem.IsWindows()
                && exception is (IOException or UnauthorizedAccessException))
            {
                return; // The Windows test host does not permit symbolic-link creation.
            }

            Assert.Null(RepositoryPackageProjectPaths.ResolveWorktreeLink(repository, alias));
        }
        finally
        {
            sandbox.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveWorktreeLink_AcceptsParentTraversalOutOfAPlainDirectory(bool absolute)
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require privileges on Windows.

        var root = Directory.CreateTempSubdirectory("package-link-parent-");
        try
        {
            var plain = Directory.CreateDirectory(TestPathUtils.PathUnder(root.FullName, "plain")).FullName;
            var target = TestPathUtils.PathUnder(root.FullName, "Project.csproj");
            File.WriteAllText(target, "<Project />");
            // The link must retain the parent segment so the scanner exercises its traversal check.
            var rawTarget = absolute ? Path.Join(plain, "..", "Project.csproj") : "./plain/../Project.csproj";
            var link = File.CreateSymbolicLink(TestPathUtils.PathUnder(root.FullName, "alias.csproj"), rawTarget);

            Assert.Equal(target, RepositoryPackageProjectPaths.ResolveWorktreeLink(root.FullName, link));
            Assert.Contains(new RepositoryPackageProjectPaths.Project(link.FullName, target),
                RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName, null));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void EnumerateProofProjects_ResolvesAnIntermediateLinkBeforeAnAbsoluteParentSegment()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Directory.CreateTempSubdirectory("package-link-absolute-parent-");
        try
        {
            var child = Directory.CreateDirectory(TestPathUtils.PathUnder(root.FullName, "source", "child")).FullName;
            var actualProject = TestPathUtils.PathUnder(root.FullName, "source", "Project.csproj");
            File.WriteAllText(actualProject, "<Project />");
            File.WriteAllText(TestPathUtils.PathUnder(root.FullName, "Project.csproj"), "<Project />");
            var hop = TestPathUtils.PathUnder(root.FullName, "hop");
            Directory.CreateSymbolicLink(hop, child);
            // Preserve the parent component so it is applied to the resolved directory.
            var link = File.CreateSymbolicLink(TestPathUtils.PathUnder(root.FullName, "alias.csproj"),
                Path.Join(hop, "..", "Project.csproj"));

            Assert.Contains(new RepositoryPackageProjectPaths.Project(link.FullName, actualProject),
                RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName, null));
            Assert.Null(RepositoryPackageProjectPaths.ResolveWorktreeLink(root.FullName, link));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void EnumerateProofProjects_DiscoversDirectoryLinkWithMultipleTrailingSeparators()
    {
        if (OperatingSystem.IsWindows())
            return; // Exercises Unix absolute-link target spelling.

        var root = Directory.CreateTempSubdirectory("package-directory-link-trailing-separators-");
        try
        {
            var targetDirectory = Directory.CreateDirectory(TestPathUtils.PathUnder(root.FullName, "source")).FullName;
            var targetProject = TestPathUtils.PathUnder(targetDirectory, "Project.csproj");
            File.WriteAllText(targetProject, "<Project />");

            var rawTarget = targetDirectory + new string(Path.DirectorySeparatorChar, 2);
            var alias = Directory.CreateSymbolicLink(TestPathUtils.PathUnder(root.FullName, "source-alias"), rawTarget);

            Assert.Equal(rawTarget, alias.LinkTarget);
            Assert.Contains(new RepositoryPackageProjectPaths.Project(
                TestPathUtils.PathUnder(alias.FullName, "Project.csproj"), targetProject),
                RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName, null));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnumerateProofProjects_SkipsDirectoryLinksBackToAnAncestor(bool absolute)
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require privileges on Windows.

        var root = Directory.CreateTempSubdirectory("package-directory-cycle-");
        try
        {
            var source = Directory.CreateDirectory(TestPathUtils.PathUnder(root.FullName, "src")).FullName;
            var project = TestPathUtils.PathUnder(source, "Project.csproj");
            File.WriteAllText(project, "<Project />");
            Directory.CreateSymbolicLink(TestPathUtils.PathUnder(source, "back-to-root"), absolute ? root.FullName : "../");

            Assert.Equal(new[] { new RepositoryPackageProjectPaths.Project(project, project) },
                RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName + Path.DirectorySeparatorChar, null));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("Missing.csproj")]
    [InlineData("Project.csproj/../Project.csproj")]
    public void EnumerateProofProjects_SkipsUnreadableProjectAliases(string target)
    {
        if (OperatingSystem.IsWindows())
            return; // Exercises native Unix link resolution.

        var root = Directory.CreateTempSubdirectory("package-unreadable-link-");
        try
        {
            var project = TestPathUtils.PathUnder(root.FullName, "Project.csproj");
            File.WriteAllText(project, "<Project />");
            File.CreateSymbolicLink(TestPathUtils.PathUnder(root.FullName, "Alias.csproj"), target);

            Assert.Equal(new[] { new RepositoryPackageProjectPaths.Project(project, project) },
                RepositoryPackageProjectPaths.EnumerateProofProjects(root.FullName, null));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("Source", "SOURCE")]
    [InlineData("caf\u00e9", "cafe\u0301")]
    public void EnumerateProofProjects_VerifiesAncestorIdentityBeforePruning(string ancestorName, string alternateName)
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require privileges on Windows.

        var root = Directory.CreateTempSubdirectory("package-directory-case-cycle-");
        try
        {
            var checkout = Directory.CreateDirectory(TestPathUtils.PathUnder(root.FullName, "Checkout")).FullName;
            var alternateCheckout = TestPathUtils.PathUnder(root.FullName, "checkout");
            Directory.CreateDirectory(TestPathUtils.PathUnder(checkout, ancestorName));
            var source = Assert.Single(Directory.EnumerateDirectories(checkout));
            var cli = Directory.CreateDirectory(TestPathUtils.PathUnder(source, "Cli")).FullName;
            var sourceProject = TestPathUtils.PathUnder(source, "Project.csproj");
            File.WriteAllText(sourceProject, "<Project />");

            var backTarget = TestPathUtils.PathUnder(Directory.Exists(alternateCheckout) ? alternateCheckout : checkout, alternateName);
            var targetIsAncestor = Directory.Exists(backTarget);
            if (!targetIsAncestor)
            {
                backTarget = Directory.CreateDirectory(TestPathUtils.PathUnder(checkout, alternateName)).FullName;
                File.WriteAllText(TestPathUtils.PathUnder(backTarget, "Project.csproj"), "<Project />");
            }

            var backAlias = TestPathUtils.PathUnder(cli, "back");
            Directory.CreateSymbolicLink(backAlias, backTarget);

            var other = Directory.CreateDirectory(TestPathUtils.PathUnder(checkout, "Other")).FullName;
            var otherProject = TestPathUtils.PathUnder(other, "OtherProject.csproj");
            File.WriteAllText(otherProject, "<Project />");
            var otherAlias = TestPathUtils.PathUnder(cli, "other");
            Directory.CreateSymbolicLink(otherAlias, other);

            var projects = RepositoryPackageProjectPaths.EnumerateProofProjects(checkout, null).ToArray();
            var otherAliasProject = TestPathUtils.PathUnder(otherAlias, "OtherProject.csproj");

            Assert.Contains(projects, project => project.LogicalPath == sourceProject);
            Assert.Contains(projects, project => project.LogicalPath == otherAliasProject && project.ReadPath == otherProject);
            var backProjects = projects.Where(project =>
                project.LogicalPath.StartsWith(backAlias + Path.DirectorySeparatorChar, StringComparison.Ordinal));
            if (targetIsAncestor)
                Assert.Empty(backProjects);
            else
                Assert.Equal(new RepositoryPackageProjectPaths.Project(
                    TestPathUtils.PathUnder(backAlias, "Project.csproj"), TestPathUtils.PathUnder(backTarget, "Project.csproj")),
                    Assert.Single(backProjects));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("levels/jump/../Project.csproj")]
    [InlineData("levels/jump/child/../Project.csproj")]
    [InlineData("levels/jump/Project.csproj")]
    [InlineData("..")]
    public void ResolveWorktreeLink_DeclinesUnverifiedParents(string target)
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require privileges on Windows.

        var root = Directory.CreateTempSubdirectory("package-link-unverified-");
        try
        {
            var levels = Directory.CreateDirectory(TestPathUtils.PathUnder(root.FullName, "levels")).FullName;
            Directory.CreateDirectory(TestPathUtils.PathUnder(root.FullName, "actual", "child"));
            Directory.CreateSymbolicLink(TestPathUtils.PathUnder(levels, "jump"), "../actual");
            var alias = File.CreateSymbolicLink(TestPathUtils.PathUnder(root.FullName, "alias.csproj"), target);

            Assert.Null(RepositoryPackageProjectPaths.ResolveWorktreeLink(root.FullName, alias));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void EnumerateProofProjects_SkipsLinkWhenAncestorVerificationCannotListItsParent()
    {
        if (OperatingSystem.IsWindows())
            return; // Exercises Unix directory permissions.

        var parent = Directory.CreateTempSubdirectory("package-ancestor-permissions-");
        try
        {
            var repository = Directory.CreateDirectory(TestPathUtils.PathUnder(parent.FullName, "Checkout")).FullName;
            var alternate = TestPathUtils.PathUnder(parent.FullName, "CHECKOUT");
            if (!Directory.Exists(alternate))
                return; // Requires case-insensitive lookup so ancestor identity needs verification.

            var controlProject = TestPathUtils.PathUnder(repository, "Control.csproj");
            File.WriteAllText(controlProject, "<Project />");
            File.CreateSymbolicLink(TestPathUtils.PathUnder(repository, "Linked.csproj"),
                TestPathUtils.PathUnder(alternate, "Control.csproj"));

            var originalMode = File.GetUnixFileMode(parent.FullName);
            File.SetUnixFileMode(parent.FullName, UnixFileMode.UserExecute);
            try
            {
                var listingError = Record.Exception(() => Directory.GetDirectories(parent.FullName));
                if (listingError is null)
                    return; // A privileged test host can bypass the directory's mode.
                Assert.IsType<UnauthorizedAccessException>(listingError);

                var project = Assert.Single(RepositoryPackageProjectPaths.EnumerateProofProjects(repository, null));
                Assert.Equal(new RepositoryPackageProjectPaths.Project(controlProject, controlProject), project);
            }
            finally
            {
                File.SetUnixFileMode(parent.FullName, originalMode);
            }
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

}
