using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Testing;
using YamlDotNet.RepresentationModel;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class DocsExportWorkflowContractTests
{
    private const string RepositoryHostProject =
        "Web/ForgeTrust.AppSurface.Docs.RepositoryHost/ForgeTrust.AppSurface.Docs.RepositoryHost.csproj";

    private const string PagesPublishCondition =
        "${{ github.ref == 'refs/heads/main' && (github.event_name == 'push' || github.event_name == 'workflow_dispatch') }}";

    [Fact]
    public void BuildWorkflow_Should_Run_AppSurface_Docs_Export_On_PullRequests_And_Guard_Pages_Deploy()
    {
        var workflow = LoadBuildWorkflow();
        var root = (YamlMappingNode)workflow.Documents[0].RootNode;
        var on = GetMapping(root, "on");
        var pullRequest = GetMapping(on, "pull_request");
        var pullRequestBranches = GetSequence(pullRequest, "branches")
            .Select(GetScalar)
            .ToArray();

        Assert.Contains("main", pullRequestBranches);
        Assert.Contains("workflow_dispatch", ScalarKeys(on));

        var jobs = GetMapping(root, "jobs");
        var exportJob = GetMapping(jobs, "export-appsurface-docs");

        Assert.DoesNotContain(exportJob.Children.Keys.OfType<YamlScalarNode>(), key => key.Value == "if");

        var steps = GetSequence(exportJob, "steps")
            .Cast<YamlMappingNode>()
            .ToArray();
        var checkout = FindStep(steps, "Checkout code");
        Assert.Equal("actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1", GetScalar(checkout, "uses"));
        Assert.Equal("0", GetScalar(GetMapping(checkout, "with"), "fetch-depth"));

        var verifyStep = FindStep(steps, "Verify AppSurface Docs harvest health");
        var verifyEnv = GetMapping(verifyStep, "env");
        Assert.Equal(
            "Web/ForgeTrust.RazorWire/assets/contracts/razorwire-public-contracts.js",
            GetScalar(verifyEnv, "AppSurfaceDocs__Harvest__JavaScript__IncludeGlobs__0"));
        var verifyRun = GetScalar(verifyStep, "run");
        Assert.Contains("--no-build", verifyRun, StringComparison.Ordinal);
        Assert.Contains("docs verify-health", verifyRun, StringComparison.Ordinal);
        Assert.Contains("--repo .", verifyRun, StringComparison.Ordinal);
        Assert.Contains("--require-complete-event-doclets", verifyRun, StringComparison.Ordinal);
        Assert.Contains("--environment Production", verifyRun, StringComparison.Ordinal);
        Assert.Contains("--startup-timeout-seconds 30", verifyRun, StringComparison.Ordinal);

        var exportStep = FindStep(steps, "Export AppSurface Docs static site with CDN validation");
        var exportEnv = GetMapping(exportStep, "env");
        Assert.Contains("AppSurfaceDocs__Contributor__DefaultBranch", ScalarKeys(exportEnv));
        Assert.Contains("AppSurfaceDocs__Contributor__SourceRef", ScalarKeys(exportEnv));
        Assert.Equal("${{ github.workspace }}", GetScalar(exportEnv, "AppSurfaceDocs__Source__RepositoryRoot"));
        Assert.Contains("AppSurfaceDocs__Contributor__SourceUrlTemplate", ScalarKeys(exportEnv));
        Assert.Contains("AppSurfaceDocs__Contributor__SymbolSourceUrlTemplate", ScalarKeys(exportEnv));
        Assert.Contains("AppSurfaceDocs__Contributor__EditUrlTemplate", ScalarKeys(exportEnv));
        Assert.Contains("AppSurfaceDocs__Contributor__LastUpdatedMode", ScalarKeys(exportEnv));
        Assert.Equal("branding", GetScalar(exportEnv, "AppSurfaceDocs__Identity__BrandingAssets__DirectoryPath"));
        Assert.Equal("true", GetScalar(exportEnv, "AppSurfaceDocs__Identity__BrandingAssets__AllowSvgAssets"));
        Assert.DoesNotContain("AppSurfaceDocs__Identity__BrandingAssets__RequestPath", ScalarKeys(exportEnv));
        Assert.Equal(
            "/branding/appsurface-site-icon.svg",
            GetScalar(exportEnv, "AppSurfaceDocs__Identity__Logo__Path"));
        Assert.Equal(
            "/branding/appsurface-site-icon.svg",
            GetScalar(exportEnv, "AppSurfaceDocs__Identity__Favicon__SvgPath"));
        Assert.Equal(
            GetScalar(exportEnv, "AppSurfaceDocs__Harvest__JavaScript__IncludeGlobs__0"),
            GetScalar(verifyEnv, "AppSurfaceDocs__Harvest__JavaScript__IncludeGlobs__0"));

        var exportRun = GetScalar(exportStep, "run");
        Assert.Equal("bash scripts/export-appsurface-docs.sh \"$RUNNER_TEMP/appsurface-docs-pages\"", exportRun.Trim());
        var nodeSetup = FindStep(steps, "Setup Node.js for LikeC4 diagrams");
        Assert.Equal("24", GetScalar(GetMapping(nodeSetup, "with"), "node-version"));
        Assert.True(Array.IndexOf(steps, nodeSetup) < Array.IndexOf(steps, exportStep));

        var hydrateStep = FindStep(steps, "Hydrate release-pinned docs archives");
        Assert.Equal(PagesPublishCondition, GetScalar(hydrateStep, "if"));

        var uploadStep = FindStep(steps, "Upload Pages artifact");
        Assert.Equal(PagesPublishCondition, GetScalar(uploadStep, "if"));
        Assert.Equal("actions/upload-pages-artifact@fc324d3547104276b827a68afc52ff2a11cc49c9", GetScalar(uploadStep, "uses"));
        var uploadOptions = GetMapping(uploadStep, "with");
        Assert.Equal("${{ runner.temp }}/appsurface-docs-pages", GetScalar(uploadOptions, "path"));
        Assert.Equal("true", GetScalar(uploadOptions, "include-hidden-files"));
        Assert.Equal("7", GetScalar(uploadOptions, "retention-days"));
    }

    [Fact]
    public void PagesDeploymentChecksDirectResultsEvenWhenPrOnlyAncestorsSkipOnMain()
    {
        var jobs = GetMapping((YamlMappingNode)LoadBuildWorkflow().Documents[0].RootNode, "jobs");
        var deploy = GetMapping(jobs, "deploy-appsurface-docs");
        var required = GetSequence(deploy, "needs").Select(GetScalar)
            .Select(job => $"needs.{job}.result == 'success'");

        Assert.Equal(
            "${{ !cancelled() && github.ref == 'refs/heads/main' && " +
            "(github.event_name == 'push' || github.event_name == 'workflow_dispatch') && " +
            string.Join(" && ", required) + " }}",
            GetScalar(deploy, "if"));
    }

    [Fact]
    public void ReleaseWorkflowUsesTheSameLikeC4HostForTheCurrentAndExactDocsTrees()
    {
        var workflow = LoadWorkflow("release-publish.yml");
        var root = (YamlMappingNode)workflow.Documents[0].RootNode;
        var job = GetMapping(GetMapping(root, "jobs"), "publish-docs-archive");
        var steps = GetSequence(job, "steps").Cast<YamlMappingNode>().ToArray();

        var nodeSetup = FindStep(steps, "Setup Node.js for LikeC4 diagrams");
        var export = FindStep(steps, "Export current docs root and exact docs tree");
        Assert.Equal("24", GetScalar(GetMapping(nodeSetup, "with"), "node-version"));
        Assert.True(Array.IndexOf(steps, nodeSetup) < Array.IndexOf(steps, export));
        var exportEnv = GetMapping(export, "env");
        Assert.Equal("${{ github.workspace }}", GetScalar(exportEnv, "AppSurfaceDocs__Source__RepositoryRoot"));
        Assert.Equal("${{ needs.validate-release.outputs.base_ref }}", GetScalar(exportEnv, "AppSurfaceDocs__Contributor__DefaultBranch"));
        Assert.Equal("${{ needs.validate-release.outputs.tag_commit }}", GetScalar(exportEnv, "AppSurfaceDocs__Contributor__SourceRef"));
        Assert.Equal("${{ needs.validate-release.outputs.version }}", GetScalar(exportEnv, "VERSION"));
        Assert.Equal("${{ runner.temp }}/appsurface-existing-pages", GetScalar(exportEnv, "EXISTING_PAGES_ROOT"));

        var exportRun = GetScalar(export, "run");
        const string exportCommand = "bash scripts/export-appsurface-docs.sh \"${EXISTING_PAGES_ROOT}\"";
        const string copyCommand = "cp -R \"${EXISTING_PAGES_ROOT}/.\" \"${exact_tree}/\"";
        Assert.Contains(exportCommand, exportRun, StringComparison.Ordinal);
        Assert.Contains("exact_tree=\"${RUNNER_TEMP}/appsurface-docs-exact/releases/${VERSION}\"", exportRun, StringComparison.Ordinal);
        Assert.Contains(copyCommand, exportRun, StringComparison.Ordinal);
        Assert.True(exportRun.IndexOf(exportCommand, StringComparison.Ordinal) < exportRun.IndexOf(copyCommand, StringComparison.Ordinal));
    }

    [Fact]
    public void RepositoryDocsExportScript_Should_Use_The_Strict_Cdn_Contract()
    {
        var repoRoot = PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        var script = File.ReadAllText(TestPathUtils.PathUnder(repoRoot, "scripts", "export-appsurface-docs.sh"));

        Assert.Contains("set -euo pipefail", script, StringComparison.Ordinal);
        Assert.Contains("output=\"$1\"", script, StringComparison.Ordinal);
        Assert.Contains("mktemp -d", script, StringComparison.Ordinal);
        Assert.Contains("trap 'rm -rf -- \"$stage_directory\"' EXIT", script, StringComparison.Ordinal);
        Assert.Contains("seeds_file=\"$stage_directory/seeds.txt\"", script, StringComparison.Ordinal);
        Assert.Contains("printf '%s\\n' '/' '/docs' > \"$seeds_file\"", script, StringComparison.Ordinal);
        Assert.Contains(
            "dotnet run --project Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj -c Release --no-build --no-restore --",
            script,
            StringComparison.Ordinal);
        Assert.Contains("docs export", script, StringComparison.Ordinal);
        Assert.Contains($"--project {RepositoryHostProject}", script, StringComparison.Ordinal);
        Assert.Contains("--mode cdn", script, StringComparison.Ordinal);
        Assert.Contains("--seeds \"$seeds_file\"", script, StringComparison.Ordinal);
        Assert.Contains("--output \"$output\"", script, StringComparison.Ordinal);
        Assert.Contains("--public-origin https://forge-trust.com", script, StringComparison.Ordinal);
        Assert.Contains("--startup-timeout-seconds 180", script, StringComparison.Ordinal);
        Assert.Contains("--strict", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("build.yml", "deploy-appsurface-docs", "export-appsurface-docs")]
    [InlineData("release-publish.yml", "deploy-docs-pages", "publish-docs-archive")]
    public void Pages_Workflows_Should_Share_A_Deployment_Lock_Without_Cancelling_Active_Runs(
        string fileName,
        string deployJobName,
        string exportJobName)
    {
        var workflow = LoadWorkflow(fileName);
        var root = (YamlMappingNode)workflow.Documents[0].RootNode;
        var jobs = GetMapping(root, "jobs");
        var deployJob = GetMapping(jobs, deployJobName);

        var needs = GetChild(deployJob, "needs");
        var dependencies = needs is YamlSequenceNode sequence
            ? sequence.Select(GetScalar)
            : [GetScalar(needs)];
        Assert.Contains(exportJobName, dependencies);

        var concurrency = GetMapping(deployJob, "concurrency");
        Assert.Equal("github-pages", GetScalar(concurrency, "group"));
        Assert.Equal("false", GetScalar(concurrency, "cancel-in-progress"));
        Assert.Equal("max", GetScalar(concurrency, "queue"));

        var permissions = GetMapping(deployJob, "permissions");
        Assert.Equal("write", GetScalar(permissions, "pages"));
        Assert.Equal("write", GetScalar(permissions, "id-token"));
        var environment = GetMapping(deployJob, "environment");
        Assert.Equal("github-pages", GetScalar(environment, "name"));
        Assert.Equal("${{ steps.deployment.outputs.page_url }}", GetScalar(environment, "url"));

        var exportSteps = GetSequence(GetMapping(jobs, exportJobName), "steps").Cast<YamlMappingNode>();
        var uploadStep = FindStep(exportSteps, "Upload Pages artifact");
        Assert.Equal("7", GetScalar(GetMapping(uploadStep, "with"), "retention-days"));
    }

    [Fact]
    public void Release_Public_Docs_Verification_Should_Remain_Inside_The_Deployment_Lock()
    {
        var root = (YamlMappingNode)LoadWorkflow("release-publish.yml").Documents[0].RootNode;
        var jobs = GetMapping(root, "jobs");
        var deploy = GetMapping(jobs, "deploy-docs-pages");
        var steps = GetSequence(deploy, "steps").Cast<YamlMappingNode>().ToArray();
        var deployment = FindStep(steps, "Deploy verified docs Pages payload");
        var verify = FindStep(steps, "Verify deployed public docs");
        Assert.True(Array.IndexOf(steps, verify) > Array.IndexOf(steps, deployment));
        Assert.Equal("github-pages", GetScalar(GetMapping(deploy, "concurrency"), "group"));
        Assert.Equal("15", GetScalar(deploy, "timeout-minutes"));
        Assert.Equal("${{ steps.deployment.outputs.page_url }}", GetScalar(GetMapping(verify, "env"), "PAGE_URL"));
        Assert.DoesNotContain("GH_TOKEN", ScalarKeys(GetMapping(verify, "env")));
        Assert.DoesNotContain("contents", ScalarKeys(GetMapping(deploy, "permissions")));

        var publicRun = GetScalar(verify, "run");
        Assert.Contains("set -euo pipefail", publicRun, StringComparison.Ordinal);
        Assert.Contains("curl -fsSL \"${root}/versions.json\"", publicRun, StringComparison.Ordinal);
        Assert.Contains("curl -fsSL \"${root}/docs\"", publicRun, StringComparison.Ordinal);
        Assert.Contains("curl -fsSL \"${root}/${EXACT_TREE_PATH}/.appsurface-docs-release-manifest.json\"", publicRun, StringComparison.Ordinal);
        Assert.Contains("curl -fsSL \"${root}/${EXACT_TREE_PATH}/index.html\"", publicRun, StringComparison.Ordinal);
        Assert.Contains(".recommendedVersion == $version", publicRun, StringComparison.Ordinal);
        Assert.Contains(".releaseManifestSha256 == $digest", publicRun, StringComparison.Ordinal);
        Assert.Contains("if [[ \"${actual_manifest_sha256}\" != \"${EXPECTED_MANIFEST_SHA256}\" ]]", publicRun, StringComparison.Ordinal);
        Assert.DoesNotContain("gh release", publicRun, StringComparison.Ordinal);

        var privateJob = GetMapping(jobs, "verify-public-docs");
        Assert.Contains("deploy-docs-pages", GetSequence(privateJob, "needs").Select(GetScalar));
        var privateRun = GetScalar(FindStep(GetSequence(privateJob, "steps").Cast<YamlMappingNode>(),
            "Verify uploaded release assets"), "run");
        Assert.DoesNotContain("curl ", privateRun, StringComparison.Ordinal);
        Assert.Contains("gh release download", privateRun, StringComparison.Ordinal);
        Assert.Contains("if [[ \"${actual_archive_sha256}\" != \"${EXPECTED_ARCHIVE_SHA256}\" ]]", privateRun, StringComparison.Ordinal);
        Assert.Equal("write", GetScalar(GetMapping(privateJob, "permissions"), "contents"));

        var publishDependencies = GetSequence(GetMapping(jobs, "publish-github-release"), "needs").Select(GetScalar);
        Assert.Contains("deploy-docs-pages", publishDependencies);
        Assert.Contains("verify-public-docs", publishDependencies);
    }

    [Fact]
    public void BuildWorkflow_Should_Publish_Docs_Outline_Layout_Evidence()
    {
        var workflow = LoadBuildWorkflow();
        var root = (YamlMappingNode)workflow.Documents[0].RootNode;
        var jobs = GetMapping(root, "jobs");
        var buildJob = GetMapping(jobs, "coverage-collection");
        var buildSteps = GetSequence(buildJob, "steps")
            .Cast<YamlMappingNode>()
            .ToArray();
        var coverageStep = FindStep(buildSteps, "Collect solution coverage");
        var coverageEnv = GetMapping(coverageStep, "env");
        Assert.Equal(
            "${{ runner.temp }}/docs-outline-layout-evidence",
            GetScalar(coverageEnv, "APP_SURFACE_TEST_ARTIFACTS_DIR"));

        var docsOutlineEvidenceUploadStep = FindStep(buildSteps, "Upload docs outline layout evidence");
        Assert.Equal(
            "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
            GetScalar(docsOutlineEvidenceUploadStep, "uses"));
        Assert.Equal("${{ always() && !cancelled() }}", GetScalar(docsOutlineEvidenceUploadStep, "if"));
        var docsOutlineEvidenceUploadWith = GetMapping(docsOutlineEvidenceUploadStep, "with");
        Assert.Equal("docs-outline-layout-evidence", GetScalar(docsOutlineEvidenceUploadWith, "name"));
        Assert.Equal("${{ runner.temp }}/docs-outline-layout-evidence", GetScalar(docsOutlineEvidenceUploadWith, "path"));
        Assert.Equal("warn", GetScalar(docsOutlineEvidenceUploadWith, "if-no-files-found"));

        // Scoped routes run the browser tests in the build job. Solution and scoped coverage never run together, so only
        // one of the two uploads can create the artifact in a run.
        var scopedSteps = GetSequence(GetMapping(jobs, "build"), "steps").Cast<YamlMappingNode>().ToArray();
        Assert.Equal(GetScalar(coverageEnv, "APP_SURFACE_TEST_ARTIFACTS_DIR"),
            GetScalar(GetMapping(FindStep(scopedSteps, "Run solution coverage and gate"), "env"), "APP_SURFACE_TEST_ARTIFACTS_DIR"));
        var scopedUpload = FindStep(scopedSteps, "Upload docs outline layout evidence from scoped coverage");
        Assert.Equal("${{ always() && !cancelled() && needs.coverage-evidence-plan.outputs.requires_scoped_coverage == 'true' }}",
            GetScalar(scopedUpload, "if"));
        var scopedUploadWith = GetMapping(scopedUpload, "with");
        Assert.Equal(GetScalar(docsOutlineEvidenceUploadWith, "name"), GetScalar(scopedUploadWith, "name"));
        Assert.Equal(GetScalar(docsOutlineEvidenceUploadWith, "path"), GetScalar(scopedUploadWith, "path"));
    }

    private static YamlStream LoadBuildWorkflow()
    {
        return LoadWorkflow("build.yml");
    }

    private static YamlStream LoadWorkflow(string fileName)
    {
        var repoRoot = PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        using var reader = File.OpenText(PathUtils.PathUnder(repoRoot, ".github", "workflows", fileName));
        var workflow = new YamlStream();
        workflow.Load(reader);
        return workflow;
    }

    private static YamlMappingNode FindStep(IEnumerable<YamlMappingNode> steps, string name)
    {
        return steps.Single(step => string.Equals(GetScalar(step, "name"), name, StringComparison.Ordinal));
    }

    private static IEnumerable<string> ScalarKeys(YamlMappingNode mapping)
    {
        return mapping.Children.Keys
            .OfType<YamlScalarNode>()
            .Select(key => key.Value)
            .Where(value => value is not null)!;
    }

    private static YamlMappingNode GetMapping(YamlMappingNode mapping, string key)
    {
        return (YamlMappingNode)GetChild(mapping, key);
    }

    private static YamlSequenceNode GetSequence(YamlMappingNode mapping, string key)
    {
        return (YamlSequenceNode)GetChild(mapping, key);
    }

    private static string GetScalar(YamlMappingNode mapping, string key)
    {
        return GetScalar(GetChild(mapping, key));
    }

    private static string GetScalar(YamlNode node)
    {
        return ((YamlScalarNode)node).Value ?? string.Empty;
    }

    private static YamlNode GetChild(YamlMappingNode mapping, string key)
    {
        var match = mapping.Children.SingleOrDefault(
            child => child.Key is YamlScalarNode scalar && string.Equals(scalar.Value, key, StringComparison.Ordinal));

        if (match.Key is null)
        {
            throw new KeyNotFoundException($"YAML mapping did not contain key '{key}'.");
        }

        return match.Value;
    }
}
