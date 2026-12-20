using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class DocsProjectCommandArgumentsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("appsurface-docs-project-args-");

    [Theory]
    [InlineData("127.0.0.1", null)]
    [InlineData("localhost", "net10.0")]
    [InlineData("[::1]", " net10.0 ")]
    public void AcceptsLoopbackOriginsAndTrimsInstanceSelection(string host, string? framework)
    {
        var projectPath = TestPathUtils.PathUnder(_root.FullName, "Consumer.csproj");
        File.WriteAllText(projectPath, "<Project />");
        var command = new StrictRepositoryCommand
        {
            ProjectPath = projectPath,
            InstanceName = " architecture ",
            TargetFramework = framework
        };
        var urls = $"http://{host}:1234";
        var args = command.BuildHostArgs(urls, null, false, defaultEnvironmentName: "Production");

        var launch = Assert.IsType<AppSurfaceDocsProjectLaunch>(args.ProjectLaunch);
        Assert.Equal(projectPath, launch.ProjectPath);
        Assert.Equal("architecture", launch.InstanceName);
        Assert.Equal(framework?.Trim(), launch.Framework);
        Assert.Equal(TimeSpan.FromSeconds(180), args.StartupTimeout);
        Assert.Contains(urls, args.Args);
        Assert.DoesNotContain("--AppSurfaceDocs:Source:RepositoryRoot", args.Args);
    }

    [Theory]
    [InlineData("not-a-url")]
    [InlineData(";;;")]
    [InlineData("ftp://127.0.0.1:2121")]
    [InlineData("http://0.0.0.0:1234")]
    [InlineData("http://name@127.0.0.1:1234")]
    [InlineData("http://127.0.0.1:1234/?query=value")]
    [InlineData("http://127.0.0.1:1234/#fragment")]
    [InlineData("http://127.0.0.1:1234/path")]
    [InlineData("http://127.0.0.1:1234;https://localhost:2345")]
    public void RejectsUrlsThatAreNotPlainLoopbackOrigins(string urls)
    {
        var command = CreateProjectCommand();
        var error = Assert.Throws<CommandException>(() => command.BuildHostArgs(urls, null, false, "Production"));

        Assert.Contains("exactly one absolute loopback HTTP or HTTPS origin", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsEphemeralPortOnLocalhostForProjectPreview()
    {
        var command = CreateProjectCommand();

        var error = Assert.Throws<CommandException>(
            () => command.BuildHostArgs("http://localhost:0", null, false, "Production"));

        Assert.Contains("Use http://127.0.0.1:0", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptsEphemeralPortOnLoopbackIpForProjectPreview()
    {
        var command = CreateProjectCommand();

        var args = command.BuildHostArgs("http://127.0.0.1:0", null, false, "Production");

        Assert.Contains("http://127.0.0.1:0", args.Args);
    }

    [Fact]
    public void ForwardsOnlyTheSingleTrimmedProjectPreviewBinding()
    {
        var command = CreateProjectCommand();
        const string urls = " ; http://127.0.0.1:1234 ; ; ";

        var args = command.BuildHostArgs(urls, null, false, "Production");

        Assert.Contains("http://127.0.0.1:1234", args.Args);
        Assert.DoesNotContain(urls, args.Args);
    }

    [Fact]
    public void PreservesMultipleUrlBindingsForRepositoryPreview()
    {
        var command = new StrictRepositoryCommand { RepositoryRoot = _root.FullName };
        const string urls = "http://127.0.0.1:1234;https://localhost:2345";

        var args = command.BuildHostArgs(urls, null, false, "Production");

        Assert.Null(args.ProjectLaunch);
        Assert.Contains(urls, args.Args);
    }

    [Theory]
    [InlineData(null, false, null)]
    [InlineData(4312, false, "http://127.0.0.1:4312")]
    [InlineData(0, false, "between 1 and 65535")]
    [InlineData(65536, false, "between 1 and 65535")]
    [InlineData(4312, true, "Omit --all-hosts")]
    public void UsesTheProjectPortOnlyOnLoopback(int? port, bool allHosts, string? expected)
    {
        var command = CreateProjectCommand();
        if (expected is null)
        {
            Assert.DoesNotContain("--urls", command.BuildHostArgs(null, port, allHosts, "Production").Args);
            return;
        }

        if (expected.StartsWith("http://", StringComparison.Ordinal))
        {
            Assert.Contains(expected, command.BuildHostArgs(null, port, allHosts, "Production").Args);
            return;
        }

        var error = Assert.Throws<CommandException>(() => command.BuildHostArgs(null, port, allHosts, "Production"));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("framework-without-project", "--framework and --instance require --project")]
    [InlineData("instance-without-project", "--framework and --instance require --project")]
    [InlineData("blank-project", "--project value cannot be blank")]
    [InlineData("wrong-extension", ".csproj file")]
    [InlineData("missing-file", "does not exist")]
    [InlineData("blank-framework", "--framework value cannot be blank")]
    [InlineData("blank-instance", "--instance value cannot be blank")]
    [InlineData("blank-framework-without-project", "--framework value cannot be blank")]
    [InlineData("blank-instance-without-project", "--instance value cannot be blank")]
    public void DiagnosesInvalidProjectSelection(string scenario, string message)
    {
        var command = CreateProjectCommand();
        switch (scenario)
        {
            case "framework-without-project":
                command.ProjectPath = null;
                command.TargetFramework = "net10.0";
                break;
            case "instance-without-project":
                command.ProjectPath = null;
                command.InstanceName = "docs";
                break;
            case "blank-project":
                command.ProjectPath = "  ";
                break;
            case "wrong-extension":
                command.ProjectPath = TestPathUtils.PathUnder(_root.FullName, "Consumer.fsproj");
                break;
            case "missing-file":
                command.ProjectPath = TestPathUtils.PathUnder(_root.FullName, "Missing.csproj");
                break;
            case "blank-framework":
                command.TargetFramework = " ";
                break;
            case "blank-instance":
                command.InstanceName = " ";
                break;
            case "blank-framework-without-project":
                command.ProjectPath = null;
                command.TargetFramework = " ";
                break;
            case "blank-instance-without-project":
                command.ProjectPath = null;
                command.InstanceName = " ";
                break;
        }

        var error = Assert.Throws<CommandException>(() => command.BuildHostArgs("Production"));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("repo")]
    [InlineData("route-root")]
    [InlineData("docs-root")]
    [InlineData("public-origin")]
    public void RejectsDefaultSectionOverridesForNamedInstances(string option)
    {
        var command = CreateProjectCommand();
        command.InstanceName = "public-docs";
        switch (option)
        {
            case "repo":
                command.RepositoryRoot = _root.FullName;
                break;
            case "route-root":
                command.RouteRootPath = "/reference";
                break;
            case "docs-root":
                command.DocsRootPath = "/reference/current";
                break;
            case "public-origin":
                command.PublicOrigin = "https://docs.example.com";
                break;
        }

        var error = Assert.Throws<CommandException>(() => command.BuildHostArgs("Production"));

        Assert.Contains("cannot be combined with --instance", error.Message, StringComparison.Ordinal);
        Assert.Contains("configuration section", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SendsRepositoryRootOverrideOnlyWhenTheProjectCallerSuppliesOne()
    {
        var command = CreateProjectCommand();
        command.RepositoryRoot = _root.FullName;
        command.StartupTimeoutSeconds = 0;

        var args = command.BuildHostArgs("Production");

        Assert.Contains("--AppSurfaceDocs:Source:RepositoryRoot", args.Args);
        Assert.Contains(_root.FullName, args.Args);
        Assert.Null(args.StartupTimeout);
    }

    [Theory]
    [InlineData(4294967.294, true)]
    [InlineData(4294967.295, false)]
    [InlineData(5000000, false)]
    public void ValidatesProjectStartupBudgetAgainstTheTimerLimit(double seconds, bool accepted)
    {
        var command = CreateProjectCommand();
        command.StartupTimeoutSeconds = seconds;

        if (accepted)
        {
            Assert.Equal(TimeSpan.FromSeconds(seconds), command.BuildHostArgs("Production").StartupTimeout);
        }
        else
        {
            var failure = Assert.Throws<CommandException>(() => command.BuildHostArgs("Production"));

            Assert.Contains("must be less than or equal to 4294967.294", failure.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("//example.test/manuals")]
    [InlineData("/manuals?redirect=outside")]
    [InlineData("/manuals#fragment")]
    [InlineData("/manuals\\outside")]
    public void PreviewCannotOpenANonRouteValueFromTheReceipt(string path)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            AppSurfaceDocsPreviewUrlResolver.ResolveDocsUrl("http://127.0.0.1:5017", path));

        Assert.Equal("docsRootPath", error.ParamName);
    }

    [Fact]
    public void PreviewKeepsRootedDocsPathWhenItContainsAColon()
    {
        var docsUrl = AppSurfaceDocsPreviewUrlResolver.ResolveDocsUrl(
            "http://127.0.0.1:5017",
            "/docs:next");

        Assert.Equal("http://127.0.0.1:5017/docs:next", docsUrl.AbsoluteUri);
    }

    private StrictRepositoryCommand CreateProjectCommand()
    {
        var projectPath = TestPathUtils.PathUnder(_root.FullName, "Consumer.csproj");
        File.WriteAllText(projectPath, "<Project />");
        return new StrictRepositoryCommand { ProjectPath = projectPath };
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class StrictRepositoryCommand : AppSurfaceDocsStrictRepositoryCommand;
}
