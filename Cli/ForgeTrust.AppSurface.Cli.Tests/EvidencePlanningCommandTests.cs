using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class EvidencePlanningCommandTests
{
    [Theory]
    [InlineData(new byte[] { 0xFF, 0x0A }, false, "ASEVD136")]
    [InlineData(new byte[] { 0xFF, 0x0A }, true, "ASEVD136")]
    [InlineData(new byte[] { }, false, "ASEVD207")]
    [InlineData(new byte[] { 0x20, 0x0A, 0x09 }, false, "ASEVD207")]
    [InlineData(new byte[] { 0x23, 0x0A }, false, "ASEVD207")]
    [InlineData(new byte[] { }, true, "ASEVD101")]
    [InlineData(new byte[] { 0x20, 0x0A, 0x09 }, true, "ASEVD101")]
    public async Task ExplainReportsPatchAdmissionDiagnostics(byte[] bytes, bool includePath, string diagnostic)
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        var policyPath = TestPathUtils.PathUnder(directory.Path, "policy.json");
        var diffPath = TestPathUtils.PathUnder(directory.Path, "change.diff");
        var output = TestPathUtils.PathUnder(directory.Path, "output");
        var profile = new EvidenceProfile("default", EvidenceProfileScope.Targeted, [],
            [new EvidenceProducerDeclaration("inspect", "custom", "1", [], ["ok"], [], 30)], []);
        var policy = new EvidencePolicy("policy", "1", profile.Id, [profile], []);
        await File.WriteAllBytesAsync(policyPath, EvidenceCanonicalJson.Serialize(policy));
        await File.WriteAllBytesAsync(diffPath, bytes);

        var command = new EvidenceExplainCommand(new EvidenceCliWorkflow(new EvidencePlanner()))
        {
            PolicyPath = policyPath,
            DiffFile = diffPath,
            Paths = includePath ? ["src/Feature.cs"] : [],
            OutputDirectory = output,
        };

        var error = await Assert.ThrowsAsync<CommandException>(() => command.ExecuteAsync(console).AsTask());

        Assert.StartsWith($"{diagnostic}:", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData("null-paths")]
    [InlineData("empty-paths")]
    [InlineData("null-diff")]
    [InlineData("diff-path")]
    public async Task DirectNamedCommandRejectsSuppliedChangeSelectorsBeforeReadingPolicy(string input)
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        var output = TestPathUtils.PathUnder(directory.Path, "output");
        var command = new EvidenceExplainCommand(new EvidenceCliWorkflow(new EvidencePlanner()))
        {
            PolicyPath = TestPathUtils.PathUnder(directory.Path, "missing-policy.json"),
            OutputDirectory = output,
            ProfileId = "scheduled",
        };
        switch (input)
        {
            case "null-paths":
                command.Paths = null!;
                break;
            case "empty-paths":
                command.Paths = [];
                break;
            case "null-diff":
                command.DiffFile = null;
                break;
            case "diff-path":
                command.DiffFile = TestPathUtils.PathUnder(directory.Path, "missing.diff");
                break;
        }

        var error = await Assert.ThrowsAsync<CommandException>(() => command.ExecuteAsync(console).AsTask());

        Assert.Contains("ASEVD222", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectCommandTreatsExplicitNullProfileAsAnInvalidNamedRequest(bool run)
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        var policyPath = TestPathUtils.PathUnder(directory.Path, "policy.json");
        var output = TestPathUtils.PathUnder(directory.Path, "output");
        var profile = new EvidenceProfile("scheduled", EvidenceProfileScope.Targeted, [],
            [new EvidenceProducerDeclaration("inspect", "custom", "1", [], ["ok"], [], 30)],
            [new EvidenceObligation("source-check", "risk", "Check the source snapshot", ["inspect"], "ok")]);
        var policy = new EvidencePolicy("policy", "1", profile.Id, [profile], []);
        await File.WriteAllBytesAsync(policyPath, EvidenceCanonicalJson.Serialize(policy));
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner());
        EvidenceNamedPlanningCommandBase command = run
            ? new EvidenceRunCommand(workflow, CoverageEvidenceProducerTests.CreateUnusedProducer())
            {
                PolicyPath = policyPath,
                OutputDirectory = output,
                ProfileId = null,
            }
            : new EvidenceExplainCommand(workflow)
            {
                PolicyPath = policyPath,
                OutputDirectory = output,
                ProfileId = null,
            };

        var error = await Assert.ThrowsAsync<CommandException>(() => command.ExecuteAsync(console).AsTask());

        Assert.Contains("ASEVD121", error.Message, StringComparison.Ordinal);
        Assert.Contains("requested profile id", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }
}
