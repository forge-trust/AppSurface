using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Exercises the private SDK diagnostic format with short, synthetic public samples.</summary>
public sealed class TestBuildObserverTests
{
    private const string AssemblyPath = "/src/bin/Release/net10.0/Fixture.dll";
    private const string Filter = "FullyQualifiedName~Selected";

    [Theory]
    [InlineData("restore")]
    [InlineData("build")]
    [InlineData("discover")]
    [InlineData("run")]
    public void Arguments_UsePrivatePhaseLogAndSingleNode(string phase)
    {
        var arguments = TestBuildObserver.Arguments(phase);
        Assert.Contains("-m:1", arguments);
        Assert.Contains("-p:MSBuildProvideImportedProjects=true", arguments);
        Assert.Contains($"-flp:logfile=/tmp/msbuild-{phase}.log;verbosity=diagnostic;ShowEventId;ShowCommandLine;Encoding=UTF-8", arguments);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("../run")]
    [InlineData("")]
    public void Arguments_RejectUnknownPhase(string phase)
    {
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Arguments(phase));
    }

    [Theory]
    [InlineData("restore", null)]
    [InlineData("build", null)]
    [InlineData("discover", Filter)]
    [InlineData("run", Filter)]
    [InlineData("discover", null)]
    [InlineData("run", null)]
    public void Verify_AcceptsCompleteMatchingObservationAndRemovesLog(string phase, string? filter)
    {
        using var scratch = new Scratch();
        var log = scratch.Write(phase, Sample(phase, filter));
        TestBuildObserver.Verify(scratch.Root, phase, AssemblyPath, filter);
        Assert.False(File.Exists(log));
    }

    [Fact]
    public void Verify_ProcessesTheFirstTargetImmediatelyAfterImports()
    {
        using var scratch = new Scratch();
        const string target = "Target \"VSTest:";
        var sample = Sample("discover", Filter).ReplaceLineEndings("\n");
        Assert.Contains("\n\n" + target, sample, StringComparison.Ordinal);
        var adjacent = sample.Replace("\n\n" + target, "\n" + target, StringComparison.Ordinal);
        var log = scratch.Write("discover", adjacent);
        TestBuildObserver.Verify(scratch.Root, "discover", AssemblyPath, Filter);
        Assert.False(File.Exists(log));

        // A forbidden target at this boundary must still be seen even if the expected target follows it.
        var unexpected = adjacent.Replace(target, "Target \"Restore: (TargetId:2)\"\n" + target, StringComparison.Ordinal);
        log = scratch.Write("discover", unexpected);
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "discover", AssemblyPath, Filter));
        Assert.False(File.Exists(log));
    }

    [Theory]
    [InlineData("Configuration = Release", "Configuration = Debug")]
    [InlineData("TargetPath = /src/bin/Release/net10.0/Fixture.dll", "TargetPath = /tmp/Fixture.dll")]
    [InlineData("MSBuildProvideImportedProjects = true", "MSBuildProvideImportedProjects = false")]
    [InlineData("    /packages/example/1.0/build/example.targets", "    /tmp/example.targets")]
    [InlineData("        ImportingProjectPath = /src/Fixture.csproj", "        ImportingProjectPath = /tmp/evil.targets")]
    [InlineData("TargetFramework = net10.0", "Other = net10.0")]
    [InlineData("TargetPath = ", "MissingTargetPath = ")]
    [InlineData("TargetPath = /src/bin/Release/net10.0/Fixture.dll", "TargetPath = /src/Fixture.dll")]
    [InlineData("TargetPath = /src/bin/", "TargetPath = /src/custom/")]
    [InlineData("TargetPath = /src/bin/Release/", "TargetPath = /src/bin/Debug/")]
    [InlineData("TargetPath = /src/bin/Release/net10.0/", "TargetPath = /src/bin/Release/net8.0/")]
    [InlineData("TargetPath = /src/bin/Release/net10.0/Fixture.dll", "TargetPath = /src/bin/Release/net10.0/Fixture.exe")]
    [InlineData("TargetPath = /src/bin/", "TargetPath = /src/other/bin/")]
    [InlineData("VSTestNoBuild = true", "VSTestNoBuild = false")]
    [InlineData("TestFileFullPath=/src/bin/Release/net10.0/Fixture.dll", "TestFileFullPath=/tmp/Fixture.dll")]
    [InlineData("VSTestTestCaseFilter=FullyQualifiedName~Selected", "VSTestTestCaseFilter=Other")]
    [InlineData("VSTestListTests=True", "VSTestListTests=False")]
    [InlineData("Build succeeded.", "Build FAILED.")]
    [InlineData("0 Error(s)", "1 Error(s)")]
    [InlineData("Time Elapsed 00:00:01", "truncated")]
    [InlineData("Done executing task \"VSTestTask\". (TaskId:22)", "Done executing task \"VSTestTask\". (TaskId:23)")]
    [InlineData("Target \"VSTest:", "Target \"Build:")]
    [InlineData("Task \"VSTestTask\" (TaskId:22)", "Task \"Csc\" (TaskId:22)")]
    public void Verify_RejectsDriftAndIncompleteCapture(string original, string replacement)
    {
        using var scratch = new Scratch();
        var sample = Sample("discover", Filter);
        Assert.Contains(original, sample);
        var log = scratch.Write("discover", sample.Replace(original, replacement, StringComparison.Ordinal));
        var exception = Assert.Throws<InvalidDataException>(
            () => TestBuildObserver.Verify(scratch.Root, "discover", AssemblyPath, Filter));
        Assert.DoesNotContain("/tmp/", exception.Message);
        Assert.DoesNotContain(Filter, exception.Message);
        Assert.False(File.Exists(log));
    }

    [Fact]
    public void Verify_RejectsInvalidScratchPathWithoutExposingIt()
    {
        var error = Assert.Throws<InvalidDataException>(
            () => TestBuildObserver.Verify("synthetic-observer-root\0path", "discover", AssemblyPath, Filter));
        Assert.DoesNotContain("synthetic-observer-root", error.Message);
    }

    [Fact]
    public void Verify_RejectsUnexpectedFilterAndRepeatedTestTask()
    {
        using var scratch = new Scratch();
        scratch.Write("run", Sample("run", null));
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "run", AssemblyPath, Filter));
        var sample = Sample("run", null).Replace(
            "Done executing task \"VSTestTask\". (TaskId:22)",
            "Done executing task \"VSTestTask\". (TaskId:22)\nTask \"VSTestTask\" (TaskId:23)",
            StringComparison.Ordinal);
        scratch.Write("run", sample);
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "run", AssemblyPath, null));
    }

    [Fact]
    public void Verify_RequiresPositiveControlsAndRejectsEscapingCompilerReferences()
    {
        using var scratch = new Scratch();
        foreach (var (phase, original, replacement) in new[]
        {
            ("restore", "Task \"RestoreTask\" (TaskId:2)", "Task \"Other\" (TaskId:2)"),
            ("build", "Task \"Csc\" (TaskId:3)", "Task \"Other\" (TaskId:3)"),
            ("build", "          /usr/share/dotnet/packs/ref.dll", "          /tmp/ref.dll"),
            ("build", "from project \"/src/Fixture.csproj\" (entry point)", "from project \"/src/Other.csproj\" (entry point)")
        })
        {
            var sample = Sample(phase, null);
            Assert.Contains(original, sample);
            scratch.Write(phase, sample.Replace(original, replacement, StringComparison.Ordinal));
            Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, phase, AssemblyPath, null));
        }
    }

    [Fact]
    public void Verify_RejectsInvalidInputsAndMissingLog()
    {
        using var scratch = new Scratch();
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "run", AssemblyPath, null));
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "../run", AssemblyPath, null));
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "run", "/src/../other.dll", null));
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "run", AssemblyPath, "a\nb"));
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "run", AssemblyPath, ""));
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "run", AssemblyPath, new string('a', 4097)));
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "run", "/src/bin/Fixture.exe", null));
    }

    [Fact]
    public void Verify_AcceptsFailedVSTestOnlyWithMatchingFailureSummary()
    {
        using var scratch = new Scratch();
        var sample = Sample("run", Filter);
        var failed = sample.Replace("Done executing task \"VSTestTask\". (TaskId:22)",
                "Done executing task \"VSTestTask\" -- FAILED. (TaskId:22)", StringComparison.Ordinal)
            .Replace("Build succeeded.", "Build FAILED.", StringComparison.Ordinal);
        Assert.Contains("-- FAILED. (TaskId:22)", failed);
        Assert.Contains("0 Error(s)", failed);

        var log = scratch.Write("run", failed);
        TestBuildObserver.Verify(scratch.Root, "run", AssemblyPath, Filter, failedRun: true);
        Assert.False(File.Exists(log));

        foreach (var (diagnostic, failedRun) in new[]
        {
            (failed, false),
            (sample, true),
            (failed.Replace(" -- FAILED. (TaskId:22)", ". (TaskId:22)", StringComparison.Ordinal), true),
            (failed.Replace("Build FAILED.", "Build succeeded.", StringComparison.Ordinal), true),
            (failed.Replace("0 Error(s)", "1 Error(s)", StringComparison.Ordinal), true),
            (failed.Replace("Time Elapsed 00:00:01", "Time Elapsed", StringComparison.Ordinal)
                .Replace("Time Elapsed", "truncated", StringComparison.Ordinal), true),
            (failed.Replace("-- FAILED. (TaskId:22)", "-- FAILED. (TaskId:23)", StringComparison.Ordinal), true)
        })
        {
            log = scratch.Write("run", diagnostic);
            Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "run", AssemblyPath, Filter, failedRun));
            Assert.False(File.Exists(log));
        }

        log = scratch.Write("run", sample);
        TestBuildObserver.Verify(scratch.Root, "run", AssemblyPath, Filter);
        Assert.False(File.Exists(log));
    }

    [Theory]
    [InlineData("/src/Directory.Build.props", true)]
    [InlineData("/packages/example/1.0/build/example.targets", true)]
    [InlineData("/usr/share/dotnet/sdk/targets.targets", true)]
    [InlineData("/tmp/targets.targets", false)]
    [InlineData("/src/../tmp/targets.targets", false)]
    [InlineData("/packages//targets.targets", false)]
    [InlineData("/usr/share/dotnet-other/targets.targets", false)]
    public void Verify_ChecksResolvedDiagnosticInputPaths(string path, bool allowed)
    {
        using var scratch = new Scratch();
        var sample = Sample("build", null).Replace("Task \"Csc\" (TaskId:3)",
            $"Resolved file path is \"{path}\".\nTask \"Csc\" (TaskId:3)", StringComparison.Ordinal);
        var log = scratch.Write("build", sample);
        if (allowed)
        {
            TestBuildObserver.Verify(scratch.Root, "build", AssemblyPath, null);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "build", AssemblyPath, null));
        }

        Assert.False(File.Exists(log));
    }

    [Fact]
    public void Verify_RejectsMalformedResolvedPathAndRepeatedProperties()
    {
        using var scratch = new Scratch();
        var sample = Sample("build", null);
        foreach (var diagnostic in new[]
        {
            sample.Replace("Task \"Csc\" (TaskId:3)", "Resolved file path is \"/src/missing\nTask \"Csc\" (TaskId:3)", StringComparison.Ordinal),
            sample.Replace("Configuration = Release", "Configuration = Release\nConfiguration = Release", StringComparison.Ordinal)
        })
        {
            var log = scratch.Write("build", diagnostic);
            Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "build", AssemblyPath, null));
            Assert.False(File.Exists(log));
        }
    }

    [Fact]
    public void Verify_HandlesOtherProjectEvaluationsAndTaskParameters()
    {
        using var scratch = new Scratch();
        var sample = Sample("discover", Filter);
        var properties = sample[..sample.IndexOf("Initial Items:", StringComparison.Ordinal)];
        var outside = "Initial Properties:\nMSBuildProjectFullPath = /packages/example/Other.csproj\n\n";
        var other = properties.Replace("/src/Fixture.csproj", "/src/other/Other.csproj", StringComparison.Ordinal)
            .Replace(AssemblyPath, "/src/other/bin/Release/net10.0/Other.dll", StringComparison.Ordinal)
            + "Initial Items:\nMSBuildImportedProject\n    /packages/example/other.targets\n\n";
        var diagnostic = outside + other + sample.Replace("Task Parameter:TestFileFullPath=",
            "Task Parameter:Ignored=value (TaskId:22)\nTask Parameter:TestFileFullPath=", StringComparison.Ordinal)
            .Replace("Task \"VSTestTask\" (TaskId:22)\n", "Task \"VSTestTask\" (TaskId:22)\nTask Parameter:TestFileFullPath=ignored (TaskId:99)\n", StringComparison.Ordinal);
        var log = scratch.Write("discover", diagnostic);
        TestBuildObserver.Verify(scratch.Root, "discover", AssemblyPath, Filter);
        Assert.False(File.Exists(log));

        log = scratch.Write("discover", sample.Replace("Task Parameter:TestFileFullPath=",
            "Task Parameter:TestFileFullPath=duplicate (TaskId:22)\nTask Parameter:TestFileFullPath=", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "discover", AssemblyPath, Filter));
        Assert.False(File.Exists(log));
    }

    [Theory]
    [InlineData("    /packages/example/1.0/build/example.targets", "    /src/Directory.Build.props", true)]
    [InlineData("    /packages/example/1.0/build/example.targets", "    /src/../outside.targets", false)]
    [InlineData("        ImportingProjectPath = /src/Fixture.csproj", "        ImportingProjectPath = /tmp/Other.csproj", false)]
    [InlineData("          /usr/share/dotnet/packs/ref.dll", "          /packages/example/ref.dll", true)]
    [InlineData("          /usr/share/dotnet/packs/ref.dll", "          /src/../outside.dll", false)]
    [InlineData("          /usr/share/dotnet/packs/ref.dll", "          /tmp/ref.dll", false)]
    public void Verify_ChecksImportedAndCompilerInputPaths(string original, string replacement, bool allowed)
    {
        using var scratch = new Scratch();
        var sample = Sample("build", null);
        Assert.Contains(original, sample);
        var log = scratch.Write("build", sample.Replace(original, replacement, StringComparison.Ordinal));
        if (allowed)
        {
            TestBuildObserver.Verify(scratch.Root, "build", AssemblyPath, null);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "build", AssemblyPath, null));
        }

        Assert.False(File.Exists(log));
    }

    [Theory]
    [InlineData("TargetFramework = net10.0", "TargetFramework = ")]
    [InlineData("TargetPath = /src/bin/Release/net10.0/Fixture.dll", "TargetPath = /src/other/bin/Release/net10.0/Fixture.dll")]
    [InlineData("MSBuildImportedProject\n    /packages/example/1.0/build/example.targets\n        ImportingProjectPath = /src/Fixture.csproj", "MSBuildImportedProject")]
    [InlineData("Task Parameter:VSTestListTests=True (TaskId:22)", "Task Parameter:VSTestListTests=False (TaskId:22)")]
    [InlineData("Done executing task \"VSTestTask\". (TaskId:22)", "Done executing task \"VSTestTask\" -- FAILED. (TaskId:22)")]
    public void Verify_RejectsMalformedEvaluationAndTaskEvidence(string original, string replacement)
    {
        using var scratch = new Scratch();
        var sample = Sample("discover", Filter).ReplaceLineEndings("\n");
        Assert.Contains(original, sample);
        var log = scratch.Write("discover", sample.Replace(original, replacement, StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "discover", AssemblyPath, Filter));
        Assert.False(File.Exists(log));
    }

    [Fact]
    public void Verify_DeletesInvalidUtf8Log()
    {
        using var scratch = new Scratch();
        var log = TestPathUtils.PathUnder(scratch.Root, "msbuild-run.log");
        File.WriteAllBytes(log, [0xc3, 0x28]);
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "run", AssemblyPath, null));
        Assert.False(File.Exists(log));
    }

    [Fact]
    public void Verify_RejectsFailureOutsideRunAndTrailingOrRepeatedSummary()
    {
        using var scratch = new Scratch();
        var discover = Sample("discover", Filter);
        var failed = discover.Replace("Build succeeded.", "Build FAILED.", StringComparison.Ordinal);
        var log = scratch.Write("discover", failed);
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "discover", AssemblyPath, Filter, failedRun: true));
        Assert.False(File.Exists(log));

        foreach (var diagnostic in new[]
        {
            discover.Replace("Build succeeded.", "Build succeeded.\nBuild succeeded.", StringComparison.Ordinal),
            discover + "\nUnexpected output after the footer"
        })
        {
            log = scratch.Write("discover", diagnostic);
            Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "discover", AssemblyPath, Filter));
            Assert.False(File.Exists(log));
        }
    }

    [Fact]
    public void Verify_RejectsTaskEvidenceFromTheWrongPhase()
    {
        using var scratch = new Scratch();
        foreach (var (phase, diagnostic) in new[]
        {
            ("restore", Sample("build", null)),
            ("build", Sample("restore", null)),
            ("run", Sample("build", null)),
            ("build", Sample("run", null))
        })
        {
            var log = scratch.Write(phase, diagnostic);
            Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, phase, AssemblyPath, null));
            Assert.False(File.Exists(log));
        }
    }

    [Fact]
    public void Verify_HandlesCompileTargetAndNestedReferenceDetails()
    {
        using var scratch = new Scratch();
        var sample = Sample("build", null).Replace("Task \"Csc\" (TaskId:3)",
            "Target \"Compile: (TargetId:2)\" in file \"/usr/share/dotnet/sdk/Common.targets\" from project \"/src/Fixture.csproj\":\nTask \"Csc\" (TaskId:3)",
            StringComparison.Ordinal)
            .Replace("/usr/share/dotnet/packs/ref.dll",
                "/usr/share/dotnet/packs/ref.dll\n            ReferenceSourceTarget=ResolveAssemblyReference",
                StringComparison.Ordinal);
        var log = scratch.Write("build", sample);
        TestBuildObserver.Verify(scratch.Root, "build", AssemblyPath, null);
        Assert.False(File.Exists(log));

        log = scratch.Write("build", sample.Replace("Target \"CoreCompile:", "Target \"Other:", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => TestBuildObserver.Verify(scratch.Root, "build", AssemblyPath, null));
        Assert.False(File.Exists(log));
    }

    // These samples reproduce the relevant SDK 10.0.405 diagnostic lines. They contain no real test names or paths.
    internal static string Sample(string phase, string? filter)
    {
        var noBuild = phase is "discover" or "run" ? "true" : "False";
        var target = phase switch
        {
            "restore" => """
                Target "Restore: (TargetId:1)" in file "/usr/share/dotnet/sdk/NuGet.targets" from project "/src/Fixture.csproj" (entry point):
                Task "RestoreTask" (TaskId:2)
                Done executing task "RestoreTask". (TaskId:2)
                """,
            "build" => """
                Target "CoreCompile: (TargetId:1)" in file "/usr/share/dotnet/sdk/CSharp.targets" from project "/src/Fixture.csproj" (target "Compile" depends on it):
                Task "Csc" (TaskId:3)
                  Task Parameter:
                      References=
                          /usr/share/dotnet/packs/ref.dll
                Done executing task "Csc". (TaskId:3)
                Target "Build: (TargetId:4)" in file "/usr/share/dotnet/sdk/Common.targets" from project "/src/Fixture.csproj" (entry point):
                """,
            _ => $"""
                Target "VSTest: (TargetId:3)" in file "/usr/share/dotnet/sdk/Microsoft.TestPlatform.targets" from project "/src/Fixture.csproj" (entry point):
                Task "VSTestTask" (TaskId:22)
                Task Parameter:TestFileFullPath={AssemblyPath} (TaskId:22)
                {(filter is null ? "" : $"Task Parameter:VSTestTestCaseFilter={filter} (TaskId:22)")}
                {(phase == "discover" ? "Task Parameter:VSTestListTests=True (TaskId:22)" : "")}
                Done executing task "VSTestTask". (TaskId:22)
                """
        };
        return $"""
            Initial Properties:
            MSBuildProjectFullPath = /src/Fixture.csproj
            Configuration = Release
            TargetFramework = net10.0
            TargetPath = {AssemblyPath}
            MSBuildProvideImportedProjects = true
            VSTestNoBuild = {noBuild}

            Initial Items:
            MSBuildImportedProject
                /packages/example/1.0/build/example.targets
                    ImportingProjectPath = /src/Fixture.csproj

            {target}
            Build succeeded.
                0 Error(s)
            Time Elapsed 00:00:01
            """;
    }

    private sealed class Scratch : IDisposable
    {
        internal string Root { get; } = TestPathUtils.PathUnder(Path.GetTempPath(), "appsurface-observer-" + Guid.NewGuid().ToString("N"));

        internal Scratch()
        {
            Directory.CreateDirectory(Root);
        }

        internal string Write(string phase, string text)
        {
            var path = TestPathUtils.PathUnder(Root, $"msbuild-{phase}.log");
            File.WriteAllText(path, text + "\n");
            return path;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
