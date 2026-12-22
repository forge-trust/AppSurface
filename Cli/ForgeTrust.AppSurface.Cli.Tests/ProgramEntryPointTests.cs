using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Config.GoogleSecretManager;
using ForgeTrust.AppSurface.Config.LocalSecrets;
using ForgeTrust.AppSurface.Console;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;
using ForgeTrust.RazorWire;
using ForgeTrust.RazorWire.Cli;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Cli.Tests;

[Collection(ProgramEntryPointCollection.Name)]
public sealed class ProgramEntryPointTests
{
    private static readonly TimeSpan DefaultHealthVerifyStartupTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task EntryPoint_Should_Print_Root_Help_Without_Lifecycle_Noise()
    {
        var result = await InvokeEntryPointAsync(["--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("usage", result.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"{AppSurfaceCliApp.ToolCommandName} [command]", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet ForgeTrust.AppSurface.Cli.dll", result.AllText, StringComparison.Ordinal);
        Assert.Contains("docs", result.AllText, StringComparison.Ordinal);
        Assert.Contains("docs export", result.AllText, StringComparison.Ordinal);
        Assert.Contains("coverage", result.AllText, StringComparison.Ordinal);
        Assert.Contains("coverage clean", result.AllText, StringComparison.Ordinal);
        Assert.Contains("release", result.AllText, StringComparison.Ordinal);
        Assert.Contains("release compose", result.AllText, StringComparison.Ordinal);
        Assert.Contains("secrets", result.AllText, StringComparison.Ordinal);
        Assert.Contains("durable", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Run Exited - Shutting down", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_Should_Print_ReleaseCompose_Help_Without_Lifecycle_Noise()
    {
        var result = await InvokeEntryPointAsync(["release", "compose", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("deterministic release note from isolated append-only entries", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--root", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--entries", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--template", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--output", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--apply", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_Should_Print_CoverageClean_Help_Without_Lifecycle_Noise()
    {
        var result = await InvokeEntryPointAsync(["coverage", "clean", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Preview or explicitly clean AppSurface coverage artifacts", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--output", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--all", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--root", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--apply", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_Should_Print_DurableSchemaScript_Help_Without_Online_Connection_Options()
    {
        var result = await InvokeEntryPointAsync(["durable", "schema", "script", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Generate deterministic durable migration SQL", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--from-version", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--output", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--connection-env", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_Should_Generate_DurableSchemaScript_Offline_With_ParsedFromVersion()
    {
        var result = await InvokeEntryPointAsync(["durable", "schema", "script", "--from-version", "8"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("-- Generated by ForgeTrust.AppSurface.Durable.PostgreSql.", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("pg_catalog.pg_try_advisory_lock(4707181168775217740)", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("-- Migration 0009_work_contract_discovery", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("CREATE FUNCTION appsurface_durable.discover_work_dispatch", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("SELECT pg_advisory_unlock(4707181168775217740);", result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_Should_Reject_DurableSchemaApply_Without_Explicit_Confirmation()
    {
        var result = await InvokeEntryPointAsync(["durable", "schema", "apply"]);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Schema apply is disabled by default", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_Should_Print_Secrets_Help_Without_Lifecycle_Noise()
    {
        var result = await InvokeEntryPointAsync(["secrets", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Manage AppSurface local development secrets and explicit remote transfers.", result.AllText, StringComparison.Ordinal);
        Assert.Contains("set", result.AllText, StringComparison.Ordinal);
        Assert.Contains("doctor", result.AllText, StringComparison.Ordinal);
        Assert.Contains("appsurface secrets [command] --help", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Run Exited - Shutting down", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_Should_Print_NamedCanaryPoll_Help_Without_Lifecycle_Noise()
    {
        var result = await InvokeEntryPointAsync(["canary", "poll", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Poll a protected named canary", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--marker-env", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--bearer-token-env", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--no-github-summary", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_Should_RenderOneSafeSemanticCanaryFailure_AndExitThree()
    {
        const string token = "canary-entrypoint-token-sentinel";
        using var tokenScope = new EnvironmentVariableScope("APPSURFACE_CANARY_TOKEN", token);
        var client = new StaticCanaryPollHttpClient(
            new CanaryPollHttpResponse(
                HttpStatusCode.ServiceUnavailable,
                "application/json",
                Encoding.UTF8.GetBytes("""
                    {"name":"forwarding.alpha-evidence","ready":false,"status":"stale","reasonCode":"proof-stale"}
                    """),
                false,
                null));

        var result = await InvokeEntryPointAsync(
            [
                "canary", "poll",
                "--url", "https://app.example.test",
                "--name", "forwarding.alpha-evidence",
                "--bearer-token-env", "APPSURFACE_CANARY_TOKEN",
            ],
            options => RegisterCanaryPollHttpClient(options, client));

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("ASCAN403", result.AllText, StringComparison.Ordinal);
        Assert.Contains("stale", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("CliFx", result.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose(token, result.AllText);
    }

    [Fact]
    public async Task SecretsCommand_Should_PrintPlanApplyGuidance()
    {
        var result = await InvokeProgramEntryPointAsync(["secrets"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("migrate", result.AllText, StringComparison.Ordinal);
        Assert.Contains("appsurface secrets transfer plan", result.AllText, StringComparison.Ordinal);
        Assert.Contains("appsurface secrets transfer apply", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("plan|apply", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("transfer google", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretsMigrate_Should_ExplainWhenTheSelectedStoreDoesNotRetainMacOsLegacyRecords()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "migrate", "--app", "MyApp", "--environment", "Development", "--store-file", storePath]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("local-secret-migration-unsupported", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretsMigrate_Should_RenderCompletedRowsAndCountersWithoutValues()
    {
        var command = new TestableSecretsMigrateCommand(
            new MigrationResultStore(
                AppSurfaceLocalSecretMigrationResult.Completed(
                    [
                        new AppSurfaceLocalSecretMigrationRow("stripe:ApiKey", AppSurfaceLocalSecretMigrationAction.AlreadyV2, LocalSecretResultStatus.Found, null),
                        new AppSurfaceLocalSecretMigrationRow("Stripe:ApiKey", AppSurfaceLocalSecretMigrationAction.Migrated, LocalSecretResultStatus.Found, null),
                    ],
                    "test-migration-store")))
        {
            ApplicationName = "MyApp",
            EnvironmentName = "Development",
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console);

        var output = console.ReadOutputString();
        Assert.Contains("Stripe:ApiKey: Migrated", output, StringComparison.Ordinal);
        Assert.Contains("stripe:ApiKey: AlreadyV2", output, StringComparison.Ordinal);
        Assert.Contains("Migrated: 1", output, StringComparison.Ordinal);
        Assert.Contains("AlreadyV2: 1", output, StringComparison.Ordinal);
        Assert.Contains("Failed: 0", output, StringComparison.Ordinal);
        Assert.Contains("Source: test-migration-store", output, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sentinel-secret-value", output);
    }

    [Fact]
    public async Task SecretsMigrate_Should_RenderFailedRowDiagnosticsThenReturnFailure()
    {
        var diagnostic = new AppSurfaceLocalSecretDiagnostic(
            "local-secret-store-locked",
            "Local secret store is locked.",
            "The retained Keychain item cannot be read.",
            "Unlock Keychain and retry.",
            "local-secrets-macos-migration");
        var command = new TestableSecretsMigrateCommand(
            new MigrationResultStore(
                AppSurfaceLocalSecretMigrationResult.Completed(
                    [new AppSurfaceLocalSecretMigrationRow("Stripe:ApiKey", AppSurfaceLocalSecretMigrationAction.Failed, LocalSecretResultStatus.Locked, diagnostic)],
                    "test-migration-store")));
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(async () => await command.ExecuteAsync(console));

        var output = console.ReadOutputString();
        Assert.Contains("Stripe:ApiKey: Failed", output, StringComparison.Ordinal);
        Assert.Contains("local-secret-store-locked", output, StringComparison.Ordinal);
        Assert.Contains("Failed: 1", output, StringComparison.Ordinal);
        Assert.Contains("One or more local secrets could not be migrated", exception.Message, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sentinel-secret-value", output);
    }

    [Fact]
    public async Task SecretsMigrate_Should_StopWhenMigrationCannotStart()
    {
        var diagnostic = new AppSurfaceLocalSecretDiagnostic(
            "local-secret-store-locked",
            "Local secret store is locked.",
            "The migration cannot safely begin.",
            "Unlock Keychain and retry.",
            "local-secrets-macos-migration");
        var command = new TestableSecretsMigrateCommand(
            new MigrationResultStore(
                AppSurfaceLocalSecretMigrationResult.FailedToStart(
                    LocalSecretResultStatus.Locked,
                    diagnostic,
                    "test-migration-store")));

        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(async () => await command.ExecuteAsync(console));

        Assert.Contains("local-secret-store-locked", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretsMigrate_Should_UseGenericErrorWhenStartupFailureHasNoDiagnostic()
    {
        var command = new TestableSecretsMigrateCommand(
            new MigrationResultStore(
                new AppSurfaceLocalSecretMigrationResult(
                    LocalSecretResultStatus.Locked,
                    [],
                    null,
                    "test-migration-store")));
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(async () => await command.ExecuteAsync(console));

        Assert.Equal("Local secret migration could not start.", exception.Message);
    }

    [Fact]
    public async Task SecretsTransfer_Should_PrintDeclaredWorkflowGuidance()
    {
        var result = await InvokeProgramEntryPointAsync(["secrets", "transfer"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("secrets transfer plan", result.AllText, StringComparison.Ordinal);
        Assert.Contains("secrets transfer apply --apply", result.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plan", "--out")]
    [InlineData("apply", "--plan")]
    public async Task SecretsTransferCommands_Should_DescribeRequiredArtifacts(string command, string requiredOption)
    {
        var result = await InvokeProgramEntryPointAsync(["secrets", "transfer", command, "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(requiredOption, result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plan", "--config is required.")]
    [InlineData("apply", "--config is required.")]
    public async Task SecretsTransferCommands_Should_RequireConfigurationBeforeAnyProviderWork(string command, string expectedDiagnostic)
    {
        var result = await InvokeProgramEntryPointAsync(["secrets", "transfer", command]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(expectedDiagnostic, result.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("0")]
    [InlineData("61")]
    public async Task SecretsTransferPlan_Should_RejectInvalidExpiry(string value)
    {
        var result = await InvokeProgramEntryPointAsync([
            "secrets", "transfer", "plan",
            "--config", "unused.json",
            "--job", "unused",
            "--out", "unused.plan.json",
            "--expires-minutes", value
        ]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("finite number greater than 0 and at most 60", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretsTransferCommands_Should_Plan_DryRun_AndApply_WithValueSafeJsonOutput()
    {
        using var temp = TempDirectory.Create("appsurface-transfer-");
        var storePath = Path.Join(temp.Path, "secrets.json");
        var configPath = Path.Join(temp.Path, "promotion.json");
        var planPath = Path.Join(temp.Path, "promotion.plan.json");
        await File.WriteAllTextAsync(configPath, """
            {"version":1,"endpoints":[{"name":"staging","provider":"google","environment":"staging","credential":{"mode":"applicationDefault"}}],"jobs":[{"name":"local-to-staging","source":"local","destination":"staging","rows":[{"key":"Stripe:ApiKey","destination":"projects/staging/secrets/stripe-api-key"}]}]}
            """);
        var client = new FakeGoogleSecretTransferClient();
        client.Secrets["projects/staging/secrets/stripe-api-key"] = false;
        var shared = new[] { "--app", "MyApp", "--environment", "Development", "--store-file", storePath };

        var set = await InvokeProgramEntryPointAsync(["secrets", "set", "Stripe:ApiKey", "--stdin", .. shared], standardInput: "sentinel-local-secret\n");
        var plan = await InvokeProgramEntryPointAsync(["secrets", "transfer", "plan", "--config", configPath, "--job", "local-to-staging", "--out", planPath, "--json", .. shared], options => RegisterGoogleTransferClient(options, client));
        var dryRun = await InvokeProgramEntryPointAsync(["secrets", "transfer", "apply", "--config", configPath, "--plan", planPath, "--json", .. shared], options => RegisterGoogleTransferClient(options, client));
        var apply = await InvokeProgramEntryPointAsync(["secrets", "transfer", "apply", "--config", configPath, "--plan", planPath, "--apply", "--json", .. shared], options => RegisterGoogleTransferClient(options, client));

        Assert.Equal(0, set.ExitCode);
        Assert.Equal(0, plan.ExitCode);
        Assert.Equal(0, dryRun.ExitCode);
        Assert.Equal(0, apply.ExitCode);
        Assert.Equal("projects/staging/secrets/stripe-api-key", Assert.Single(client.Writes));
        var planArtifact = await File.ReadAllTextAsync(planPath);
        var receiptArtifact = await File.ReadAllTextAsync($"{planPath}.receipt.json");
        ValueSafeAssert.DoesNotExpose("sentinel-local-secret", plan.AllText + dryRun.AllText + apply.AllText + planArtifact + receiptArtifact);
    }

    [Fact]
    public async Task SecretsTransferCommands_Should_MaterializePinnedV2SourceIntoProductionNamedLocalNamespace()
    {
        using var temp = TempDirectory.Create("appsurface-transfer-");
        var storePath = Path.Join(temp.Path, "secrets.json");
        var configPath = Path.Join(temp.Path, "transfer.json");
        var planPath = Path.Join(temp.Path, "transfer.plan.json");
        const string source = "projects/production/secrets/stripe-api-key/versions/7";
        await File.WriteAllTextAsync(configPath, """
            {"version":2,"endpoints":[{"name":"production","provider":"google","environment":"production","credential":{"mode":"applicationDefault"}}],"jobs":[{"name":"clone-production","source":"production","destination":"local","rows":[{"key":"Stripe:ApiKey","source":"projects/production/secrets/stripe-api-key/versions/7"}]}]}
            """);
        var client = new FakeGoogleSecretTransferClient();
        client.Versions[source] = Encoding.UTF8.GetBytes("sentinel-remote-secret");
        var coordinator = new LocalSecretsTransferCoordinator(Path.Join(temp.Path, "transfer-state"));
        var workflow = new SecretPromotionWorkflow(
            new DefaultSecretPromotionGoogleClientFactory(client),
            null,
            coordinator);
        var shared = new[] { "--app", $"V2Transfer{Guid.NewGuid():N}", "--environment", "Production", "--store-file", storePath };

        var plan = await InvokeProgramEntryPointAsync(
            ["secrets", "transfer", "plan", "--config", configPath, "--job", "clone-production", "--out", planPath, .. shared],
            options => RegisterSecretPromotionWorkflow(options, workflow, coordinator));
        var withoutConfirmation = await InvokeProgramEntryPointAsync(
            ["secrets", "transfer", "apply", "--config", configPath, "--plan", planPath, "--apply", .. shared],
            options => RegisterSecretPromotionWorkflow(options, workflow, coordinator));
        var applied = await InvokeProgramEntryPointAsync(
            ["secrets", "transfer", "apply", "--config", configPath, "--plan", planPath, "--apply", "--confirm", "clone-production", .. shared],
            options => RegisterSecretPromotionWorkflow(options, workflow, coordinator));
        var repeated = await InvokeProgramEntryPointAsync(
            ["secrets", "transfer", "apply", "--config", configPath, "--plan", planPath, "--apply", "--confirm", "clone-production", .. shared],
            options => RegisterSecretPromotionWorkflow(options, workflow, coordinator));

        Assert.Equal(0, plan.ExitCode);
        Assert.Equal(2, withoutConfirmation.ExitCode);
        Assert.Equal(0, applied.ExitCode);
        Assert.Equal(1, repeated.ExitCode);
        Assert.Contains("CreatedLocalSecret", applied.AllText, StringComparison.Ordinal);
        Assert.Contains("LocalSecretsPostureMode.SingleMachineSelfHosted", applied.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Retryable:", applied.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("LocalSecretsPostureMode.SingleMachineSelfHosted", repeated.AllText, StringComparison.Ordinal);
        Assert.Equal(1, client.AccessCalls);
        ValueSafeAssert.DoesNotExpose("sentinel-remote-secret", plan.AllText + withoutConfirmation.AllText + applied.AllText + File.ReadAllText(planPath) + File.ReadAllText($"{planPath}.receipt.json"));
    }

    [Fact]
    public async Task SecretsSetCommand_ShouldInvalidateLocalTransferAttestationBeforeMutation()
    {
        using var temp = TempDirectory.Create("appsurface-transfer-");
        var storePath = Path.Join(temp.Path, "secrets.json");
        var configPath = Path.Join(temp.Path, "transfer.json");
        var initialPlanPath = Path.Join(temp.Path, "initial.plan.json");
        var replacementPlanPath = Path.Join(temp.Path, "replacement.plan.json");
        const string source = "projects/staging/secrets/stripe-api-key/versions/7";
        await File.WriteAllTextAsync(configPath, """
            {"version":2,"endpoints":[{"name":"staging","provider":"google","environment":"staging","credential":{"mode":"applicationDefault"}}],"jobs":[{"name":"clone-staging","source":"staging","destination":"local","rows":[{"key":"Stripe:ApiKey","source":"projects/staging/secrets/stripe-api-key/versions/7"}]}]}
            """);
        var client = new FakeGoogleSecretTransferClient();
        client.Versions[source] = Encoding.UTF8.GetBytes("sentinel-remote-secret");
        var coordinator = new LocalSecretsTransferCoordinator(Path.Join(temp.Path, "transfer-state"));
        var workflow = new SecretPromotionWorkflow(new DefaultSecretPromotionGoogleClientFactory(client), null, coordinator);
        var shared = new[] { "--app", $"V2Mutation{Guid.NewGuid():N}", "--environment", "Development", "--store-file", storePath };

        var plan = await InvokeProgramEntryPointAsync(
            ["secrets", "transfer", "plan", "--config", configPath, "--job", "clone-staging", "--out", initialPlanPath, .. shared],
            options => RegisterSecretPromotionWorkflow(options, workflow, coordinator));
        var applied = await InvokeProgramEntryPointAsync(
            ["secrets", "transfer", "apply", "--config", configPath, "--plan", initialPlanPath, "--apply", .. shared],
            options => RegisterSecretPromotionWorkflow(options, workflow, coordinator));
        var set = await InvokeProgramEntryPointAsync(
            ["secrets", "set", "Stripe:ApiKey", "--stdin", .. shared],
            options => RegisterLocalTransferCoordinator(options, coordinator),
            "sentinel-manual-secret\n");
        var replacementPlan = await InvokeProgramEntryPointAsync(
            ["secrets", "transfer", "plan", "--config", configPath, "--job", "clone-staging", "--out", replacementPlanPath, "--replace", .. shared],
            options => RegisterSecretPromotionWorkflow(options, workflow, coordinator));

        Assert.Equal(0, plan.ExitCode);
        Assert.Equal(0, applied.ExitCode);
        Assert.Equal(0, set.ExitCode);
        Assert.Equal(1, replacementPlan.ExitCode);
        Assert.Contains("local-secret-transfer-unattested-destination", replacementPlan.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sentinel-remote-secret", plan.AllText + applied.AllText + set.AllText + replacementPlan.AllText);
        ValueSafeAssert.DoesNotExpose("sentinel-manual-secret", set.AllText + replacementPlan.AllText);
    }

    [Fact]
    public async Task SecretsTransferPlan_Should_RenderValueSafeTextDiagnostics_WhenSourceIsMissing()
    {
        using var temp = TempDirectory.Create("appsurface-transfer-");
        var storePath = Path.Join(temp.Path, "secrets.json");
        var configPath = Path.Join(temp.Path, "promotion.json");
        var planPath = Path.Join(temp.Path, "promotion.plan.json");
        await File.WriteAllTextAsync(configPath, """
            {"version":1,"endpoints":[{"name":"staging","provider":"google","environment":"staging","credential":{"mode":"applicationDefault"}}],"jobs":[{"name":"local-to-staging","source":"local","destination":"staging","rows":[{"key":"Missing:ApiKey","destination":"projects/staging/secrets/missing-api-key"}]}]}
            """);
        var client = new FakeGoogleSecretTransferClient();
        client.Secrets["projects/staging/secrets/missing-api-key"] = false;

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "transfer", "plan", "--config", configPath, "--job", "local-to-staging", "--out", planPath, "--app", "MyApp", "--environment", "Development", "--store-file", storePath],
            options => RegisterGoogleTransferClient(options, client));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Operation: plan; Job: local-to-staging; Mode: dry-run", result.AllText, StringComparison.Ordinal);
        Assert.Contains("SourceMissing: Missing:ApiKey", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Diagnostic: local-secret-promotion-source-missing", result.AllText, StringComparison.Ordinal);
        Assert.Empty(client.Writes);
    }

    [Fact]
    public async Task SecretsTransferApply_Should_ReturnFailure_WhenApplyPreflightChanges()
    {
        using var temp = TempDirectory.Create("appsurface-transfer-");
        var storePath = Path.Join(temp.Path, "secrets.json");
        var configPath = Path.Join(temp.Path, "promotion.json");
        var planPath = Path.Join(temp.Path, "promotion.plan.json");
        await File.WriteAllTextAsync(configPath, """
            {"version":1,"endpoints":[{"name":"staging","provider":"google","environment":"staging","credential":{"mode":"applicationDefault"}}],"jobs":[{"name":"local-to-staging","source":"local","destination":"staging","rows":[{"key":"Stripe:ApiKey","destination":"projects/staging/secrets/stripe-api-key"}]}]}
            """);
        var client = new FakeGoogleSecretTransferClient();
        client.Secrets["projects/staging/secrets/stripe-api-key"] = false;
        var shared = new[] { "--app", "MyApp", "--environment", "Development", "--store-file", storePath };

        var set = await InvokeProgramEntryPointAsync(["secrets", "set", "Stripe:ApiKey", "--stdin", .. shared], standardInput: "sentinel-local-secret\n");
        var plan = await InvokeProgramEntryPointAsync(
            ["secrets", "transfer", "plan", "--config", configPath, "--job", "local-to-staging", "--out", planPath, .. shared],
            options => RegisterGoogleTransferClient(options, client));
        client.Secrets.Clear();

        var apply = await InvokeProgramEntryPointAsync(
            ["secrets", "transfer", "apply", "--config", configPath, "--plan", planPath, "--apply", .. shared],
            options => RegisterGoogleTransferClient(options, client));

        Assert.Equal(0, set.ExitCode);
        Assert.Equal(0, plan.ExitCode);
        Assert.Equal(1, apply.ExitCode);
        Assert.Contains("ProbeGoogleDestination", apply.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sentinel-local-secret", apply.AllText);
        Assert.Empty(client.Writes);
    }

    [Fact]
    public async Task SecretsCommands_Should_Set_List_Get_And_Delete_Without_PrintingSecretValue()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");
        var shared = new[] { "--app", "MyApp", "--environment", "Development", "--store-file", storePath };

        var init = await InvokeProgramEntryPointAsync(["secrets", "init", .. shared]);
        var set = await InvokeProgramEntryPointAsync(["secrets", "set", "Stripe:ApiKey", "--stdin", .. shared], standardInput: "sk_test_secret\n");
        var list = await InvokeProgramEntryPointAsync(["secrets", "list", .. shared]);
        var get = await InvokeProgramEntryPointAsync(["secrets", "get", "Stripe:ApiKey", .. shared]);
        var delete = await InvokeProgramEntryPointAsync(["secrets", "delete", "Stripe:ApiKey", .. shared]);

        Assert.Equal(0, init.ExitCode);
        Assert.Equal(0, set.ExitCode);
        Assert.Equal(0, list.ExitCode);
        Assert.Equal(0, get.ExitCode);
        Assert.Equal(0, delete.ExitCode);
        Assert.Contains("Stripe:ApiKey", list.AllText, StringComparison.Ordinal);
        Assert.Contains("Found: local secret namespace", get.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sk_test_secret", init.AllText + set.AllText + list.AllText + get.AllText + delete.AllText);
    }

    [Fact]
    public async Task SecretsListCommand_Should_PrintOnlyNames_WhenNamesOnlyIsSet()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");
        var shared = new[] { "--app", "MyApp", "--environment", "Development", "--store-file", storePath };

        var set = await InvokeProgramEntryPointAsync(["secrets", "set", "Stripe:ApiKey", "--stdin", .. shared], standardInput: "sk_test_secret\n");
        var list = await InvokeProgramEntryPointAsync(["secrets", "list", "--names-only", .. shared]);

        Assert.Equal(0, set.ExitCode);
        Assert.Equal(0, list.ExitCode);
        Assert.Contains("Stripe:ApiKey", list.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Source:", list.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sk_test_secret", list.AllText);
    }

    [Fact]
    public async Task SecretsListCommand_Should_RenderDiagnostic_WhenStoreFileIsInvalidJson()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");
        await File.WriteAllTextAsync(storePath, "{");
        if (!OperatingSystem.IsWindows())
        {
            new FileInfo(storePath).UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var shared = new[] { "--app", "MyApp", "--environment", "Development", "--store-file", storePath };

        var list = await InvokeProgramEntryPointAsync(["secrets", "list", .. shared]);

        Assert.NotEqual(0, list.ExitCode);
        Assert.Contains("local-secret-store-invalid", list.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sk_test_secret", list.AllText);
    }

    [Fact]
    public async Task SecretsDoctorCommand_Should_RenderReadinessDiagnosticWithoutPrintingSecretValue()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "doctor", "--app", "MyApp", "--environment", "Development", "--store-file", storePath]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Ready: local secret namespace", result.AllText, StringComparison.Ordinal);
        Assert.Contains(OperatingSystem.IsWindows() ? "local-secret-file-posture-degraded" : "local-secret-store-ready", result.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sk_test_secret", result.AllText);
    }

    [Fact]
    public async Task SecretsDoctorCommand_Should_TreatRepairedPostureAsSuccess()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");
        File.WriteAllText(storePath, "{}");
        new FileInfo(storePath).UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "doctor", "--app", "MyApp", "--environment", "Development", "--store-file", storePath]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Ready: local secret namespace", result.AllText, StringComparison.Ordinal);
        Assert.Contains("local-secret-file-posture-repaired", result.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sk_test_secret", result.AllText);
    }

    [Fact]
    public async Task SecretsDoctorCommand_Should_RejectSecretToolPathWithStoreFile()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "doctor", "--store-file", storePath, "--secret-tool-path", "/usr/local/bin/secret-tool"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Use either --store-file or --secret-tool-path", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretsSetCommand_Should_RejectSecretToolPathWithStoreFile()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "set", "Stripe:ApiKey", "--stdin", "--store-file", storePath, "--secret-tool-path", "/usr/local/bin/secret-tool"],
            standardInput: "sk_test_secret");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Use either --store-file or --secret-tool-path", result.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sk_test_secret", result.AllText);
    }

    [Fact]
    public void SecretsCommandBase_Should_PassSecretToolPathToPlatformStoreFactory()
    {
        var command = new CapturingSecretsCommand
        {
            SecretToolPath = "/nix/store/appsurface-secret-tool/bin/secret-tool"
        };

        var context = command.BuildContextForTests();

        Assert.Equal(command.SecretToolPath, command.PlatformOptions?.LinuxSecretToolPath);
        Assert.Same(command.Store, context.Store);
    }

    [Fact]
    public void SecretsCommandBase_Should_CreateDefaultPlatformStore_WhenStoreFileIsNotConfigured()
    {
        var command = new DefaultPlatformSecretsCommand();

        var context = command.BuildContextForTests();

        Assert.IsType<PlatformAppSurfaceLocalSecretStore>(context.Store);
    }

    [Theory]
    [InlineData("local-secret-store-ready")]
    [InlineData("local-secret-file-posture-repaired")]
    [InlineData("local-secret-file-posture-degraded")]
    public async Task SecretsCommandBase_Should_TreatDoctorReadinessDiagnosticsAsSuccess(string diagnosticCode)
    {
        using var console = new FakeInMemoryConsole();
        var result = AppSurfaceLocalSecretResult.NotFound(
            LocalSecretResultStatus.Missing,
            CreateLocalSecretDiagnostic(diagnosticCode),
            "test-store");

        await CapturingSecretsCommand.WriteResultForTestsAsync(console, result, "Ready");

        var output = console.ReadOutputString();
        Assert.Contains("Ready: local secret namespace", output, StringComparison.Ordinal);
        Assert.Contains("Source: test-store", output, StringComparison.Ordinal);
        Assert.Contains(diagnosticCode, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretsCommandBase_Should_RejectOrdinaryMissingDiagnostic()
    {
        using var console = new FakeInMemoryConsole();
        var result = AppSurfaceLocalSecretResult.Missing("test-store");

        var exception = await Assert.ThrowsAsync<CommandException>(
            async () => await CapturingSecretsCommand.WriteResultForTestsAsync(console, result, "Found"));

        Assert.Contains("local-secret-missing", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretsCommandBase_Should_RejectProviderFailureWithoutDiagnostic()
    {
        using var console = new FakeInMemoryConsole();
        var result = new AppSurfaceLocalSecretResult(
            LocalSecretResultStatus.ProviderFailed,
            null,
            null,
            "test-store");

        var exception = await Assert.ThrowsAsync<CommandException>(
            async () => await CapturingSecretsCommand.WriteResultForTestsAsync(console, result, "Found"));

        Assert.Equal("Local secret command failed.", exception.Message);
    }

    [Fact]
    public async Task SecretsSetCommand_Should_RejectConflictingValueSources()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "set", "Stripe:ApiKey", "--value", "sk_test_secret", "--stdin", "--store-file", storePath],
            standardInput: "sk_other_secret");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Use either --value or --stdin", result.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sk_test_secret", result.AllText);
        ValueSafeAssert.DoesNotExpose("sk_other_secret", result.AllText);
    }

    [Fact]
    public async Task SecretsSetCommand_Should_SetValueOptionWithoutPrintingSecretValue()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");

        var set = await InvokeProgramEntryPointAsync(
            ["secrets", "set", "Stripe:ApiKey", "--value", "sk_test_secret", "--store-file", storePath]);
        var get = await InvokeProgramEntryPointAsync(
            ["secrets", "get", "Stripe:ApiKey", "--store-file", storePath]);

        Assert.Equal(0, set.ExitCode);
        Assert.Equal(0, get.ExitCode);
        Assert.Contains("Set: local secret namespace", set.AllText, StringComparison.Ordinal);
        Assert.Contains("Found: local secret namespace", get.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sk_test_secret", set.AllText + get.AllText);
    }

    [Fact]
    public async Task SecretsSetCommand_Should_RejectMissingValue()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "set", "Stripe:ApiKey", "--store-file", storePath]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Missing secret value", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretsGetCommand_Should_ReturnPasteSafeFailure_WhenSecretIsMissing()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "get", "Stripe:ApiKey", "--store-file", storePath]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Local secret was not found", result.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sk_test_secret", result.AllText);
    }

    [Fact]
    public async Task SecretsCommand_Should_ReturnIdentityDiagnostic_WhenNamespaceIsInvalid()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "init", "--app", "Bad/App", "--store-file", storePath]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("local-secret-applicationName-invalid-character", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretsCommand_Should_ReturnIdentityDiagnostic_WhenKeyIsInvalid()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");
        var storePath = Path.Join(temp.Path, "local-secrets.json");

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "get", "Stripe\nApiKey", "--store-file", storePath]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("local-secret-key-invalid", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretsDoctorCommand_Should_ReturnStoreFailure_WhenStoreFileIsDirectory()
    {
        using var temp = TempDirectory.Create("appsurface-secrets-");

        var result = await InvokeProgramEntryPointAsync(
            ["secrets", "doctor", "--store-file", temp.Path]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("local-secret-file-posture-unsupported", result.AllText, StringComparison.Ordinal);
        ValueSafeAssert.DoesNotExpose("sk_test_secret", result.AllText);
    }

    [Fact]
    public async Task EntryPoint_Should_Print_Coverage_Merge_Help_With_Required_Source()
    {
        var result = await InvokeEntryPointAsync(["coverage", "merge", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Merge existing Cobertura shards into local AppSurface coverage artifacts.", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--source", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Required directory containing coverage.cobertura.xml shard files to merge.", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--output", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Run Exited - Shutting down", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_ShouldPrintCoverageRunWatchdogHelpAndDefaults()
    {
        var result = await InvokeEntryPointAsync(["coverage", "run", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--watchdog", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Stall handling: fail (default), warn, or off.", result.AllText, StringComparison.Ordinal);
        Assert.Contains("healthy long tests", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--heartbeat-interval", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Heartbeat interval using 500ms, 30s, 10m, or 1h syntax. Defaults to 30s; 0 disables heartbeats.", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--no-progress-timeout", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Positive no-observable-progress timeout. Defaults to 10m.", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Run Exited - Shutting down", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_ShouldParseCoverageRunWatchdogOptions()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-watchdog-options-");
        var projectDirectory = Path.Join(temp.Path, "tests", "Sample.Tests");
        Directory.CreateDirectory(projectDirectory);
        var project = Path.Join(projectDirectory, "Sample.Tests.csproj");
        await File.WriteAllTextAsync(
            project,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="coverlet.collector" Version="6.0.4" />
              </ItemGroup>
            </Project>
            """);
        var output = Path.Join(temp.Path, "coverage-output");

        var result = await InvokeEntryPointAsync(
            [
                "coverage", "run",
                "--test-project", project,
                "--output", output,
                "--dry-run",
                "--watchdog", "off",
                "--heartbeat-interval", "0",
                "--no-progress-timeout", "1h",
            ]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("  Output:", result.AllText, StringComparison.Ordinal);
        Assert.Contains(output, result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("ASCOV101", result.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--watchdog", "unexpected")]
    [InlineData("--heartbeat-interval", "1M")]
    [InlineData("--no-progress-timeout", "0")]
    public async Task EntryPoint_ShouldRejectInvalidCoverageRunWatchdogOptions(string option, string value)
    {
        var result = await InvokeEntryPointAsync(["coverage", "run", option, value]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ASCOV101", result.AllText, StringComparison.Ordinal);
        Assert.Contains(option, result.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.1.0", "0.1.0")]
    [InlineData("0.1.0-rc.1", "0.1.0-rc.1")]
    [InlineData("0.1.0-rc-1", "0.1.0-rc-1")]
    [InlineData("v0.1.0", "0.1.0")]
    [InlineData("V0.1.0-rc.1", "0.1.0-rc.1")]
    [InlineData("0.1.0+abc123", "0.1.0")]
    [InlineData("v0.1.0-rc.1+abc123", "0.1.0-rc.1")]
    [InlineData(" 0.1.0-rc.1 ", "0.1.0-rc.1")]
    public void AppSurfaceCliVersion_NormalizesPackageDisplayVersion(string rawVersion, string expectedVersion)
    {
        var version = AppSurfaceCliVersion.NormalizeDisplayVersion(rawVersion);

        Assert.Equal(expectedVersion, version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0.1.0\nrc.1")]
    [InlineData("0.1.0\rrc.1")]
    [InlineData("v")]
    [InlineData("v+sha")]
    [InlineData("vNext")]
    [InlineData("0.1")]
    [InlineData("0..1")]
    [InlineData("0.1.x")]
    [InlineData("0.1.0-")]
    [InlineData("0.1.0-rc_1")]
    public void AppSurfaceCliVersion_UsesTruthfulFallbackWhenPackageMetadataIsUnavailable(string? rawVersion)
    {
        var version = AppSurfaceCliVersion.NormalizeDisplayVersion(rawVersion);

        Assert.Equal("unknown (package version metadata unavailable)", version);
    }

    [Fact]
    public void AppSurfaceCliVersion_UsesTruthfulFallbackWhenAssemblyLacksPackageMetadata()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("AppSurfaceCliVersionTests_NoMetadata"),
            AssemblyBuilderAccess.Run);

        var version = AppSurfaceCliVersion.ResolveDisplayVersion(assembly);

        Assert.Equal("unknown (package version metadata unavailable)", version);
    }

    [Fact]
    public async Task EntryPoint_Should_Print_Normalized_Package_Version_Without_Lifecycle_Noise()
    {
        var result = await InvokeEntryPointAsync(["--version"]);
        var output = result.Stdout.Trim();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(AppSurfaceCliVersion.ResolveDisplayVersion(typeof(AppSurfaceCliApp).Assembly), output);
        Assert.False(output.StartsWith('v'));
        Assert.DoesNotContain('+', output);
        Assert.DoesNotContain(Environment.NewLine, output, StringComparison.Ordinal);
        Assert.DoesNotContain("usage", result.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Run Exited - Shutting down", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_Should_Print_Docs_Help_Without_Lifecycle_Noise()
    {
        var result = await InvokeEntryPointAsync(["docs", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Preview AppSurface Docs for a repository.", result.AllText, StringComparison.Ordinal);
        Assert.Contains("docs export", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--repo", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--strict", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--project", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--framework", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--instance", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--public-origin", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--all-hosts", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--startup-timeout-seconds", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--redirects", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Run Exited - Shutting down", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsCommand_Should_Forward_AppSurfaceDocs_Host_Arguments()
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            [
                "docs",
                "--repo", repository.Path,
                "--urls", "http://127.0.0.1:5189",
                "--strict",
                "--route-root", "/reference",
                "--docs-root", "/reference/next",
                "--public-origin", "https://forge-trust.com",
                "--environment", "Development"
            ],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        Assert.Contains("--AppSurfaceDocs:Source:RepositoryRoot", runner.Args);
        Assert.Contains(repository.Path, runner.Args);
        Assert.Contains("--urls", runner.Args);
        Assert.Contains("http://127.0.0.1:5189", runner.Args);
        Assert.Contains("--AppSurfaceDocs:Harvest:FailOnFailure", runner.Args);
        Assert.Contains("true", runner.Args);
        Assert.Contains("--AppSurfaceDocs:Routing:RouteRootPath", runner.Args);
        Assert.Contains("/reference", runner.Args);
        Assert.Contains("--AppSurfaceDocs:Routing:DocsRootPath", runner.Args);
        Assert.Contains("/reference/next", runner.Args);
        Assert.Contains("--AppSurfaceDocs:Routing:PublicOrigin", runner.Args);
        Assert.Contains("https://forge-trust.com", runner.Args);
        Assert.Contains("--environment", runner.Args);
        Assert.Contains("Development", runner.Args);
        Assert.Equal(TimeSpan.FromSeconds(10), runner.StartupTimeout);
    }

    [Fact]
    public async Task DocsCommand_Should_Forward_Project_Framework_And_Instance()
    {
        using var repository = TempDirectory.Create("appsurface-docs-project-repo-");
        var projectPath = await WriteDocsProjectAsync(TestPathUtils.PathUnder(repository.Path, "src"));
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            [
                "docs",
                "--project", projectPath,
                "--framework", "net10.0",
                "--instance", "public-docs",
                "--strict"
            ],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        var projectHostArgs = Assert.IsType<AppSurfaceDocsHostArgs>(runner.ProjectHostArgs);
        Assert.Equal(
            new AppSurfaceDocsProjectLaunch(projectPath, "net10.0", "public-docs"),
            projectHostArgs.ProjectLaunch);
        Assert.DoesNotContain("--AppSurfaceDocs:Source:RepositoryRoot", projectHostArgs.Args);
        Assert.True(projectHostArgs.StrictHarvest);
    }

    [Fact]
    public async Task DocsProjectCommands_Should_Reject_Blank_Project_Selectors_At_The_EntryPoint()
    {
        foreach (var option in new[]
                 {
                     (Name: "--project", Message: "--project value cannot be blank"),
                     (Name: "--framework", Message: "--framework value cannot be blank"),
                     (Name: "--instance", Message: "--instance value cannot be blank")
                 })
        {
            var runner = new CapturingAppSurfaceDocsHostRunner();
            var result = await InvokeProgramEntryPointAsync(
                ["docs", "preview", option.Name, " "],
                options => RegisterRunner(options, runner));

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains(option.Message, result.AllText, StringComparison.Ordinal);
            Assert.Null(runner.ProjectHostArgs);
            Assert.Null(runner.Args);
        }
    }

    [Fact]
    public async Task DocsPreviewAlias_Should_Forward_AppSurfaceDocs_Host_Arguments()
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "preview", "--repo", repository.Path, "--port", "5189"],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        Assert.Contains("--AppSurfaceDocs:Source:RepositoryRoot", runner.Args);
        Assert.Contains(repository.Path, runner.Args);
        Assert.Contains("--port", runner.Args);
        Assert.Contains("5189", runner.Args);
        Assert.Equal(TimeSpan.FromSeconds(10), runner.StartupTimeout);
    }

    [Fact]
    public async Task DocsPreviewAlias_Should_Forward_AllHosts_When_Port_Is_Configured()
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "preview", "--repo", repository.Path, "--port", "5189", "--all-hosts"],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        Assert.Contains("--port", runner.Args);
        Assert.Contains("5189", runner.Args);
        Assert.Contains("--all-hosts", runner.Args);
    }

    [Fact]
    public async Task DocsPreview_Should_Forward_Project_Framework_Instance_And_Loopback_Port()
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var projectPath = await WriteDocsProjectAsync(TestPathUtils.PathUnder(repository.Path, "src"));
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            [
                "docs", "preview",
                "--project", projectPath,
                "--framework", "net10.0",
                "--instance", "public-docs",
                "--port", "5189"
            ],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        var projectHostArgs = Assert.IsType<AppSurfaceDocsHostArgs>(runner.ProjectHostArgs);
        Assert.Equal(
            new AppSurfaceDocsProjectLaunch(projectPath, "net10.0", "public-docs"),
            projectHostArgs.ProjectLaunch);
        Assert.Equal(TimeSpan.FromSeconds(180), projectHostArgs.StartupTimeout);
        Assert.Contains("--urls", runner.Args!);
        Assert.Contains("http://127.0.0.1:5189", runner.Args!);
        Assert.DoesNotContain("--port", runner.Args!);
        Assert.DoesNotContain("--all-hosts", runner.Args!);
        Assert.DoesNotContain("--AppSurfaceDocs:Source:RepositoryRoot", runner.Args!);
    }

    [Theory]
    [InlineData("exactly one absolute loopback", "http://127.0.0.1:5189;https://localhost:5190")]
    [InlineData("Use http://127.0.0.1:0", "http://localhost:0")]
    [InlineData("either --urls or --port", "http://127.0.0.1:5000", "--port", "5189")]
    public async Task DocsPreview_Project_Should_Reject_Invalid_Bindings_Before_Launch(
        string expectedMessage,
        string urls,
        params string[] extraArgs)
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-invalid-bindings-");
        var projectPath = await WriteDocsProjectAsync(repository.Path);
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "preview", "--project", projectPath, "--urls", urls, .. extraArgs],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(expectedMessage, result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.ProjectHostArgs);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsPreview_Should_Reject_Default_Section_Overrides_For_Named_Instance()
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-named-repo-");
        var projectPath = await WriteDocsProjectAsync(repository.Path);
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            [
                "docs", "preview",
                "--repo", repository.Path,
                "--project", projectPath,
                "--instance", "public-docs",
                "--route-root", "/reference"
            ],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("cannot be combined with --instance", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.ProjectHostArgs);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsPreview_Should_Apply_Overrides_When_Instance_Is_Omitted()
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-default-repo-");
        var projectPath = await WriteDocsProjectAsync(repository.Path);
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            [
                "docs", "preview",
                "--repo", repository.Path,
                "--project", projectPath,
                "--route-root", "/reference",
                "--port", "5189"
            ],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        var projectHostArgs = Assert.IsType<AppSurfaceDocsHostArgs>(runner.ProjectHostArgs);
        Assert.Null(projectHostArgs.ProjectLaunch?.InstanceName);
        Assert.Contains(repository.Path, runner.Args!);
        Assert.Contains("--AppSurfaceDocs:Routing:RouteRootPath", runner.Args!);
        Assert.Contains("/reference", runner.Args!);
    }

    [Fact]
    public async Task DocsPreview_Project_Without_Repo_Should_Preserve_Host_Source_Configuration()
    {
        using var repository = TempDirectory.Create("appsurface-docs-project-repo-");
        var projectPath = await WriteDocsProjectAsync(TestPathUtils.PathUnder(repository.Path, "src"));
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "preview", "--project", projectPath, "--port", "5189"],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        var projectHostArgs = Assert.IsType<AppSurfaceDocsHostArgs>(runner.ProjectHostArgs);
        Assert.DoesNotContain("--AppSurfaceDocs:Source:RepositoryRoot", runner.Args!);
        Assert.Equal(TimeSpan.FromSeconds(180), projectHostArgs.StartupTimeout);
        Assert.Equal(Path.GetDirectoryName(projectPath), projectHostArgs.RepositoryRoot);
    }

    [Fact]
    public async Task DocsPreview_Project_Should_Allow_Disabling_Startup_Timeout()
    {
        using var repository = TempDirectory.Create("appsurface-docs-project-repo-");
        var projectPath = await WriteDocsProjectAsync(repository.Path);
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "preview", "--project", projectPath, "--startup-timeout-seconds", "0"],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        var projectHostArgs = Assert.IsType<AppSurfaceDocsHostArgs>(runner.ProjectHostArgs);
        Assert.Null(projectHostArgs.StartupTimeout);
    }

    [Fact]
    public async Task DocsVerifyHealth_Should_Reject_Project_Selection_Options()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new CapturingAppSurfaceDocsHealthVerifyRunner();

        foreach (var option in new[]
                 {
                     new[] { "--project", "Site.csproj" },
                     new[] { "--framework", "net10.0" },
                     new[] { "--instance", "public-docs" }
                 })
        {
            var args = new[] { "docs", "verify-health", "--repo", repository.Path }
                .Concat(option)
                .ToArray();
            var result = await InvokeProgramEntryPointAsync(args, options => RegisterRunner(options, runner));

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains(option[0], result.AllText, StringComparison.Ordinal);
            Assert.Null(runner.Args);
        }
    }

    [Fact]
    public async Task DocsExport_Should_Forward_Project_Framework_And_Instance()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var projectPath = await WriteDocsProjectAsync(TestPathUtils.PathUnder(repository.Path, "src"));
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            [
                "docs", "export",
                "--project", projectPath,
                "--framework", "net10.0",
                "--instance", "public-docs",
                "--output", TestPathUtils.PathUnder(repository.Path, "export")
            ],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        var exportArgs = Assert.IsType<AppSurfaceDocsExportArgs>(runner.Args);
        Assert.Equal(
            new AppSurfaceDocsProjectLaunch(projectPath, "net10.0", "public-docs"),
            exportArgs.HostArgs.ProjectLaunch);
        Assert.DoesNotContain("--AppSurfaceDocs:Source:RepositoryRoot", exportArgs.HostArgs.Args);
    }

    [Fact]
    public async Task DocsExport_Should_Reject_Default_Section_Overrides_For_Named_Instance()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-named-repo-");
        var projectPath = await WriteDocsProjectAsync(repository.Path);
        var outputPath = TestPathUtils.PathUnder(repository.Path, "export");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            [
                "docs", "export",
                "--repo", repository.Path,
                "--project", projectPath,
                "--instance", "public-docs",
                "--public-origin", "https://docs.example.com",
                "--output", outputPath
            ],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("cannot be combined with --instance", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsExport_Should_Apply_Overrides_When_Instance_Is_Omitted()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-default-repo-");
        var projectPath = await WriteDocsProjectAsync(repository.Path);
        var outputPath = TestPathUtils.PathUnder(repository.Path, "export");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            [
                "docs", "export",
                "--repo", repository.Path,
                "--project", projectPath,
                "--public-origin", "https://docs.example.com",
                "--output", outputPath
            ],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        var exportArgs = Assert.IsType<AppSurfaceDocsExportArgs>(runner.Args);
        Assert.Null(exportArgs.HostArgs.ProjectLaunch?.InstanceName);
        Assert.Contains(repository.Path, exportArgs.HostArgs.Args);
        Assert.Contains("--AppSurfaceDocs:Routing:PublicOrigin", exportArgs.HostArgs.Args);
        Assert.Contains("https://docs.example.com", exportArgs.HostArgs.Args);
    }

    [Fact]
    public async Task DocsProjectSelection_Should_RequireProjectAndKeepPreviewOnLoopback()
    {
        var runner = new CapturingAppSurfaceDocsHostRunner();
        var frameworkResult = await InvokeProgramEntryPointAsync(
            ["docs", "--framework", "net10.0"],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, frameworkResult.ExitCode);
        Assert.Contains("--framework and --instance require --project.", frameworkResult.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);

        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var projectPath = await WriteDocsProjectAsync(repository.Path);
        var allHostsResult = await InvokeProgramEntryPointAsync(
            ["docs", "--project", projectPath, "--all-hosts", "--port", "5189"],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, allHostsResult.ExitCode);
        Assert.Contains("Project-backed Docs preview must bind to loopback.", allHostsResult.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsCommand_Should_Default_ToDevelopmentEnvironment_ForLocalPreview()
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        var environmentIndex = Array.IndexOf(runner.Args, "--environment");
        Assert.InRange(environmentIndex, 0, runner.Args.Length - 2);
        Assert.Equal("Development", runner.Args[environmentIndex + 1]);
        Assert.DoesNotContain("--urls", runner.Args);
        Assert.DoesNotContain("--port", runner.Args);
    }

    [Fact]
    public async Task DocsCommand_Should_Preserve_Explicit_Environment()
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "--repo", repository.Path, "--environment", "Production"],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        var environmentIndex = Array.IndexOf(runner.Args, "--environment");
        Assert.InRange(environmentIndex, 0, runner.Args.Length - 2);
        Assert.Equal("Production", runner.Args[environmentIndex + 1]);
    }

    [Fact]
    public async Task DocsCommand_Should_RunHost_FromRepositoryRoot()
    {
        using var callerDirectory = TempDirectory.Create("appsurface-docs-caller-");
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var previousDirectory = Directory.GetCurrentDirectory();
        var runner = new CapturingAppSurfaceDocsHostRunner();

        try
        {
            Directory.SetCurrentDirectory(callerDirectory.Path);

            var result = await InvokeProgramEntryPointAsync(
                ["docs", "--repo", repository.Path],
                options => RegisterRunner(options, runner));

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(
                NormalizeDirectoryForComparison(repository.Path),
                NormalizeDirectoryForComparison(runner.WorkingDirectoryDuringRun));
            Assert.Equal(
                NormalizeDirectoryForComparison(callerDirectory.Path),
                NormalizeDirectoryForComparison(Directory.GetCurrentDirectory()));
        }
        finally
        {
            Directory.SetCurrentDirectory(previousDirectory);
        }
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("-0", true)]
    [InlineData("5e-324", false)]
    public async Task DocsCommand_Should_Only_Disable_Startup_Timeout_For_Exact_Zero(string seconds, bool disabled)
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "--repo", repository.Path, "--startup-timeout-seconds", seconds],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        Assert.Equal(disabled ? (TimeSpan?)null : TimeSpan.Zero, runner.StartupTimeout);
    }

    [Fact]
    public async Task DocsCommand_Should_Translate_Startup_Timeout_To_CommandException()
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var runner = new CapturingAppSurfaceDocsHostRunner
        {
            Exception = new TimeoutException("Preview startup timed out.")
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Preview startup timed out.", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsCommand_Should_Reject_Blank_RepositoryRoot()
    {
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "--repo", " "],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("The --repo value must point to a repository directory.", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public async Task DocsCommand_Should_Reject_Invalid_Startup_Timeout(string timeout)
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "--repo", repository.Path, "--startup-timeout-seconds", timeout],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "The --startup-timeout-seconds value must be a finite number greater than or equal to 0.",
            result.AllText,
            StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsCommand_Should_Reject_Oversized_Startup_Timeout()
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "--repo", repository.Path, "--startup-timeout-seconds", "1E+300"],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "The --startup-timeout-seconds value must be less than or equal to",
            result.AllText,
            StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("65536")]
    public async Task DocsCommand_Should_Reject_Invalid_Port(string port)
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "--repo", repository.Path, "--port", port],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("The --port value must be between 1 and 65535.", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsCommand_Should_Reject_AllHosts_Without_Port()
    {
        using var repository = TempDirectory.Create("appsurface-docs-repo-");
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "--repo", repository.Path, "--all-hosts"],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("The --all-hosts option requires --port.", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsCommand_Should_Reject_Missing_RepositoryRoot()
    {
        var missingRepository = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        var runner = new CapturingAppSurfaceDocsHostRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "--repo", missingRepository],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(missingRepository, result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task EntryPoint_Should_Print_Docs_Export_Help_Without_Preview_Listener_Options()
    {
        var result = await InvokeEntryPointAsync(["docs", "export", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Export AppSurface Docs for a repository to static files.", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--output", result.AllText, StringComparison.Ordinal);
        Assert.Contains("dist/docs", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--mode", result.AllText, StringComparison.Ordinal);
        Assert.Contains("cdn", result.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--redirects", result.AllText, StringComparison.Ordinal);
        Assert.Contains("html", result.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("netlify", result.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--seeds", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--strict", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--project", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--framework", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--instance", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--publish-root-extras", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--port", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--urls", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--all-hosts", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Run Exited - Shutting down", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_Should_Print_Docs_Verify_Health_Help_Without_Preview_Listener_Options()
    {
        var result = await InvokeEntryPointAsync(["docs", "verify-health", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Verify AppSurface Docs harvest health for CI and release gates.", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--require-complete-event-doclets", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--verify-event-dispatches", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--repo", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--startup-timeout-seconds", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--strict", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--port", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--urls", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--all-hosts", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--project", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--framework", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--instance", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Application started", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Run Exited - Shutting down", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsVerifyHealthCommand_Should_Forward_StrictEventDoclets_And_HealthExposure()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new CapturingAppSurfaceDocsHealthVerifyRunner
        {
            Result = CreateHealthVerifyResult(ok: true)
        };

        var result = await InvokeProgramEntryPointAsync(
            [
                "docs", "verify-health",
                "--repo", repository.Path,
                "--require-complete-event-doclets",
                "--verify-event-dispatches",
                "--route-root", "/reference",
                "--docs-root", "/reference/next",
                "--environment", "Production",
                "--startup-timeout-seconds", "30"
            ],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        var args = runner.Args.GetValueOrDefault();
        Assert.Equal("http://127.0.0.1:0", args.RequestedBaseUrl);
        Assert.Equal("/reference/next/_health.json", args.HealthJsonPath);
        Assert.Equal("Production", args.HostArgs.EnvironmentName);
        Assert.Equal(TimeSpan.FromSeconds(30), args.HostArgs.StartupTimeout);
        Assert.Contains("--AppSurfaceDocs:Harvest:StartupMode", args.HostArgs.Args);
        Assert.Contains(nameof(AppSurfaceDocsHarvestStartupMode.Disabled), args.HostArgs.Args);
        Assert.Contains("--AppSurfaceDocs:Harvest:FailOnFailure", args.HostArgs.Args);
        Assert.Contains("false", args.HostArgs.Args);
        Assert.Contains("--AppSurfaceDocs:Harvest:Health:ExposeRoutes", args.HostArgs.Args);
        Assert.Contains(nameof(AppSurfaceDocsHarvestHealthExposure.Always), args.HostArgs.Args);
        Assert.Contains("--AppSurfaceDocs:Harvest:JavaScript:RequireCompleteEventDoclets", args.HostArgs.Args);
        Assert.Contains("true", args.HostArgs.Args);
        AssertForwardedValue(
            args.HostArgs.Args,
            "--AppSurfaceDocs:Harvest:JavaScript:VerifyEventDispatches",
            "true");
    }

    [Fact]
    public async Task DocsVerifyHealthCommand_Should_PrintWarningDiagnostics_WhenHealthIsOk()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new CapturingAppSurfaceDocsHealthVerifyRunner
        {
            Result = CreateHealthVerifyResult(ok: true, includeWarning: true)
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "verify-health", "--repo", repository.Path, "--verify-event-dispatches"],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("verified with 1 warning diagnostic", result.AllText, StringComparison.Ordinal);
        Assert.Contains("appsurfacedocs.javascript.event_doclet_dispatch_missing", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Cause: Verifier inputs include doclet evidence", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Fix: Add a matching literal CustomEvent dispatch", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsVerifyHealthCommand_Should_Fail_WithReadableDiagnostics_WhenHealthIsNotOk()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new CapturingAppSurfaceDocsHealthVerifyRunner
        {
            Result = CreateHealthVerifyResult(ok: false)
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "verify-health", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("AppSurface Docs harvest health verification failed", result.AllText, StringComparison.Ordinal);
        Assert.Contains("appsurfacedocs.javascript.incomplete_public_event_doclet", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Cause: The item will render", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Add @target", result.AllText, StringComparison.Ordinal);
        Assert.NotNull(runner.Args);
    }

    [Fact]
    public async Task DocsVerifyHealthCommand_Should_Fail_WithReadableMessage_WhenHealthEndpointCannotBeRead()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new CapturingAppSurfaceDocsHealthVerifyRunner
        {
            Exception = new HttpRequestException("loopback refused")
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "verify-health", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("could not read the health endpoint: loopback refused", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsVerifyHealthCommand_Should_Fail_WithReadableMessage_WhenHealthEndpointTimesOut()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new CapturingAppSurfaceDocsHealthVerifyRunner
        {
            Exception = new OperationCanceledException(
                "The request was canceled.",
                new TimeoutException("The health endpoint did not respond before the timeout elapsed."))
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "verify-health", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "could not read the health endpoint: The health endpoint did not respond before the timeout elapsed.",
            result.AllText,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsVerifyHealthCommand_Should_Reject_Unsupported_StrictOption()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new CapturingAppSurfaceDocsHealthVerifyRunner
        {
            Result = CreateHealthVerifyResult(ok: true)
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "verify-health", "--repo", repository.Path, "--strict"],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsVerifyHealthCommand_Should_Fail_WithReadableMessage_WhenHealthJsonIsInvalid()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new CapturingAppSurfaceDocsHealthVerifyRunner
        {
            Exception = new JsonException("missing verification")
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "verify-health", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("returned invalid JSON: missing verification", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsVerifyHealthCommand_Should_Fail_WithReadableMessage_WhenStartupTimesOut()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new CapturingAppSurfaceDocsHealthVerifyRunner
        {
            Exception = new TimeoutException("verification host did not start")
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "verify-health", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("verification host did not start", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsVerifyHealthCommand_Should_Fail_WhenHttpStatusDiffersFromHealthJson()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new CapturingAppSurfaceDocsHealthVerifyRunner
        {
            Result = new AppSurfaceDocsHealthVerificationResult(
                new AppSurfaceDocsHarvestHealthResponse
                {
                    Status = nameof(DocHarvestHealthStatus.Healthy),
                    Verification = new AppSurfaceDocsHarvestHealthVerification
                    {
                        Ok = true,
                        HttpStatusCode = 200
                    }
                },
                HttpStatusCode.ServiceUnavailable)
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "verify-health", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("inconsistent HTTP status", result.AllText, StringComparison.Ordinal);
        Assert.Contains("response HTTP 503", result.AllText, StringComparison.Ordinal);
        Assert.Contains("verification.httpStatusCode 200", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsVerifyHealthCommand_Should_Fail_WithReadableDiagnostics_WhenOptionalDiagnosticFieldsAreBlank()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new CapturingAppSurfaceDocsHealthVerifyRunner
        {
            Result = new AppSurfaceDocsHealthVerificationResult(
                new AppSurfaceDocsHarvestHealthResponse
                {
                    Status = nameof(DocHarvestHealthStatus.Failed),
                    Verification = new AppSurfaceDocsHarvestHealthVerification
                    {
                        Ok = false,
                        HttpStatusCode = 503
                    },
                    Diagnostics =
                    [
                        new AppSurfaceDocsHarvestDiagnosticResponse
                        {
                            Code = "appsurfacedocs.test",
                            Problem = "Harvest failed."
                        }
                    ]
                },
                HttpStatusCode.ServiceUnavailable)
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "verify-health", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("status Failed, HTTP 503", result.AllText, StringComparison.Ordinal);
        Assert.Contains("- appsurfacedocs.test: Harvest failed.", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Fix:", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppSurfaceDocsHealthHttpClient_ShouldReturnBody_WhenHttpStatusIsUnavailable()
    {
        var client = new AppSurfaceDocsHealthHttpClient(
            new HttpClient(new StaticHttpMessageHandler(HttpStatusCode.ServiceUnavailable, """{"status":"Degraded"}""")));

        var response = await client.GetAsync("http://127.0.0.1/docs/_health.json", CancellationToken.None);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("""{"status":"Degraded"}""", response.Body);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessHealthVerifyRunner_Should_Parse_HealthJson_WhenHttpStatusIsUnavailable()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var host = new TrackingHost("http://127.0.0.1:61234");
        var starter = new ImmediateHealthHostStarter(host);
        var client = new CapturingHealthHttpClient(
            new AppSurfaceDocsHealthHttpResponse(
                HttpStatusCode.ServiceUnavailable,
                """
                {
                  "status": "Degraded",
                  "generatedUtc": "2026-05-25T12:00:00Z",
                  "verification": {
                    "ok": false,
                    "httpStatusCode": 503
                  },
                  "diagnostics": [
                    {
                      "code": "appsurfacedocs.javascript.incomplete_public_event_doclet",
                      "problem": "Missing @target."
                    }
                  ]
                }
                """));
        var runner = new AppSurfaceDocsInProcessHealthVerifyRunner(
            NullLogger<AppSurfaceDocsInProcessHealthVerifyRunner>.Instance,
            client,
            starter);

        var result = await runner.VerifyAsync(CreateHealthVerifyArgs(repository.Path), CancellationToken.None);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.HttpStatusCode);
        Assert.False(result.Health.Verification.Ok);
        Assert.Equal("Degraded", result.Health.Status);
        Assert.Equal("http://127.0.0.1:61234/docs/_health.json", client.Url);
        Assert.True(host.StopCalled);
        Assert.True(host.DisposeCalled);
        Assert.Equal(
            NormalizeDirectoryForComparison(repository.Path),
            NormalizeDirectoryForComparison(starter.WorkingDirectoryDuringStart));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"status":"Healthy","verification":{"httpStatusCode":200}}""")]
    [InlineData("""{"status":"Healthy","verification":{"ok":true}}""")]
    [InlineData("""{"status":"Healthy","verification":{"ok":"true","httpStatusCode":200}}""")]
    [InlineData("""{"status":"Healthy","verification":{"ok":true,"httpStatusCode":"200"}}""")]
    public async Task AppSurfaceDocsInProcessHealthVerifyRunner_Should_Reject_Missing_HealthJson(string body)
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var host = new TrackingHost("http://127.0.0.1:61235");
        var runner = new AppSurfaceDocsInProcessHealthVerifyRunner(
            NullLogger<AppSurfaceDocsInProcessHealthVerifyRunner>.Instance,
            new CapturingHealthHttpClient(new AppSurfaceDocsHealthHttpResponse(HttpStatusCode.OK, body)),
            new ImmediateHealthHostStarter(host));

        await Assert.ThrowsAsync<JsonException>(
            () => runner.VerifyAsync(CreateHealthVerifyArgs(repository.Path), CancellationToken.None));

        Assert.True(host.StopCalled);
        Assert.True(host.DisposeCalled);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessHealthVerifyRunner_Should_Fail_WhenHostStartupTimesOut()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var client = new CapturingHealthHttpClient(
            new AppSurfaceDocsHealthHttpResponse(HttpStatusCode.OK, """{"status":"Healthy","verification":{"ok":true,"httpStatusCode":200}}"""));
        var starter = new CancelingHealthHostStarter();
        var runner = new AppSurfaceDocsInProcessHealthVerifyRunner(
            NullLogger<AppSurfaceDocsInProcessHealthVerifyRunner>.Instance,
            client,
            starter);

        var exception = await Assert.ThrowsAsync<TimeoutException>(
            () => runner.VerifyAsync(
                CreateHealthVerifyArgs(repository.Path, TimeSpan.FromMilliseconds(10)),
                CancellationToken.None));

        Assert.Contains("did not start", exception.Message, StringComparison.Ordinal);
        Assert.Null(client.Url);
        Assert.True(starter.StartupToken.IsCancellationRequested);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessHealthVerifyRunner_Should_Verify_WhenStartupTimeoutIsDisabled()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var host = new TrackingHost("http://127.0.0.1:61237");
        var starter = new ImmediateHealthHostStarter(host);
        var client = new CapturingHealthHttpClient(
            new AppSurfaceDocsHealthHttpResponse(
                HttpStatusCode.OK,
                """{"status":"Healthy","verification":{"ok":true,"httpStatusCode":200}}"""));
        var runner = new AppSurfaceDocsInProcessHealthVerifyRunner(
            NullLogger<AppSurfaceDocsInProcessHealthVerifyRunner>.Instance,
            client,
            starter);

        var result = await runner.VerifyAsync(
            CreateHealthVerifyArgs(repository.Path, startupTimeout: null),
            CancellationToken.None);

        Assert.True(result.Health.Verification.Ok);
        Assert.Equal(HttpStatusCode.OK, result.HttpStatusCode);
        Assert.False(starter.StartupToken.IsCancellationRequested);
        Assert.True(host.StopCalled);
        Assert.True(host.DisposeCalled);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessHealthVerifyRunner_Should_DefaultEnvironment_WhenHostArgsOmitEnvironment()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var host = new TrackingHost("http://127.0.0.1:61238");
        var starter = new ImmediateHealthHostStarter(host);
        var runner = new AppSurfaceDocsInProcessHealthVerifyRunner(
            NullLogger<AppSurfaceDocsInProcessHealthVerifyRunner>.Instance,
            new CapturingHealthHttpClient(
                new AppSurfaceDocsHealthHttpResponse(HttpStatusCode.OK, """{"status":"Healthy","verification":{"ok":true,"httpStatusCode":200}}""")),
            starter);

        var result = await runner.VerifyAsync(
            CreateHealthVerifyArgs(repository.Path, DefaultHealthVerifyStartupTimeout, environmentName: null),
            CancellationToken.None);

        Assert.True(result.Health.Verification.Ok);
        Assert.Equal(Environments.Production, starter.EnvironmentName);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessHealthVerifyRunner_Should_NotCancelStartupToken_WhenHostStartsBeforeTimeout()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var host = new TrackingHost("http://127.0.0.1:61241");
        var starter = new ImmediateHealthHostStarter(host);
        var runner = new AppSurfaceDocsInProcessHealthVerifyRunner(
            NullLogger<AppSurfaceDocsInProcessHealthVerifyRunner>.Instance,
            new CapturingHealthHttpClient(
                new AppSurfaceDocsHealthHttpResponse(HttpStatusCode.OK, """{"status":"Healthy","verification":{"ok":true,"httpStatusCode":200}}""")),
            starter);

        var result = await runner.VerifyAsync(
            CreateHealthVerifyArgs(repository.Path, TimeSpan.FromSeconds(30)),
            CancellationToken.None);

        Assert.True(result.Health.Verification.Ok);
        Assert.False(starter.StartupToken.IsCancellationRequested);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessHealthVerifyRunner_Should_UseTrailingSlashBaseUrl()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var host = new TrackingHost("http://127.0.0.1:61239/");
        var client = new CapturingHealthHttpClient(
            new AppSurfaceDocsHealthHttpResponse(HttpStatusCode.OK, """{"status":"Healthy","verification":{"ok":true,"httpStatusCode":200}}"""));
        var runner = new AppSurfaceDocsInProcessHealthVerifyRunner(
            NullLogger<AppSurfaceDocsInProcessHealthVerifyRunner>.Instance,
            client,
            new ImmediateHealthHostStarter(host));

        await runner.VerifyAsync(CreateHealthVerifyArgs(repository.Path), CancellationToken.None);

        Assert.Equal("http://127.0.0.1:61239/docs/_health.json", client.Url);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessHealthVerifyRunner_Should_ConvertImmediateStartupCancellationToTimeout()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var runner = new AppSurfaceDocsInProcessHealthVerifyRunner(
            NullLogger<AppSurfaceDocsInProcessHealthVerifyRunner>.Instance,
            new CapturingHealthHttpClient(
                new AppSurfaceDocsHealthHttpResponse(HttpStatusCode.OK, """{"status":"Healthy","verification":{"ok":true,"httpStatusCode":200}}""")),
            new ImmediatelyCanceledHealthHostStarter());

        var exception = await Assert.ThrowsAsync<TimeoutException>(
            () => runner.VerifyAsync(CreateHealthVerifyArgs(repository.Path), CancellationToken.None));

        Assert.IsType<OperationCanceledException>(exception.InnerException);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessHealthVerifyRunner_Should_DisposeHost_WhenStopFails()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        var host = new TrackingHost("http://127.0.0.1:61240", throwOnStop: true);
        var runner = new AppSurfaceDocsInProcessHealthVerifyRunner(
            NullLogger<AppSurfaceDocsInProcessHealthVerifyRunner>.Instance,
            new CapturingHealthHttpClient(
                new AppSurfaceDocsHealthHttpResponse(HttpStatusCode.OK, """{"status":"Healthy","verification":{"ok":true,"httpStatusCode":200}}""")),
            new ImmediateHealthHostStarter(host));

        var result = await runner.VerifyAsync(CreateHealthVerifyArgs(repository.Path), CancellationToken.None);

        Assert.True(result.Health.Verification.Ok);
        Assert.True(host.StopCalled);
        Assert.True(host.DisposeCalled);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessHealthVerifyRunner_Should_StopLateStartedHost_WhenCallerCancelsStartup()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        using var cancellation = new CancellationTokenSource();
        var host = new TrackingHost("http://127.0.0.1:61236");
        var starter = new ControllableHealthHostStarter();
        var runner = new AppSurfaceDocsInProcessHealthVerifyRunner(
            NullLogger<AppSurfaceDocsInProcessHealthVerifyRunner>.Instance,
            new CapturingHealthHttpClient(
                new AppSurfaceDocsHealthHttpResponse(HttpStatusCode.OK, """{"status":"Healthy","verification":{"ok":true,"httpStatusCode":200}}""")),
            starter);

        var verificationTask = runner.VerifyAsync(CreateHealthVerifyArgs(repository.Path), cancellation.Token);
        await starter.Started;
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => verificationTask);
        starter.Complete(host);
        await host.Disposed.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(starter.StartupToken.IsCancellationRequested);
        Assert.True(host.StopCalled);
        Assert.True(host.DisposeCalled);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessHealthVerifyRunner_Should_IgnoreLateStartupFailure_WhenCallerCancelsStartup()
    {
        using var repository = TempDirectory.Create("appsurface-docs-health-repo-");
        using var cancellation = new CancellationTokenSource();
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(loggerProvider);
        });
        var starter = new ControllableHealthHostStarter();
        var runner = new AppSurfaceDocsInProcessHealthVerifyRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsInProcessHealthVerifyRunner>(),
            new CapturingHealthHttpClient(
                new AppSurfaceDocsHealthHttpResponse(HttpStatusCode.OK, """{"status":"Healthy","verification":{"ok":true,"httpStatusCode":200}}""")),
            starter);

        var verificationTask = runner.VerifyAsync(CreateHealthVerifyArgs(repository.Path), cancellation.Token);
        await starter.Started;
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => verificationTask);
        starter.Fail(new InvalidOperationException("Late startup failure."));
        await starter.Finished.WaitAsync(TimeSpan.FromSeconds(1));
        await WaitForLogMessageAsync(
            loggerProvider,
            "Late AppSurface Docs health verification startup task failed after verification stopped.");
    }

    [Fact]
    public async Task DocsExportCommand_Should_Default_Output_Environment_Mode_And_Derived_Seeds()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        var args = runner.Args.GetValueOrDefault();
        Assert.Equal(Path.GetFullPath("dist/docs"), args.OutputPath);
        Assert.Equal(ExportMode.Cdn, args.Mode);
        Assert.NotNull(args.HybridOptions);
        Assert.Null(args.HybridOptions.LiveOrigin);
        Assert.Equal(RazorWireHybridCredentialsMode.Auto, args.HybridOptions.CredentialsMode);
        Assert.Equal(ExportRedirectStrategy.Html, args.RedirectStrategy);
        Assert.Null(args.SeedRoutesPath);
        Assert.Equal(["/", "/docs"], args.InitialSeedRoutes);
        Assert.Equal("http://127.0.0.1:0", args.RequestedBaseUrl);
        Assert.Equal("Production", args.HostArgs.EnvironmentName);
        Assert.Contains("--environment", args.HostArgs.Args);
        Assert.Contains("Production", args.HostArgs.Args);
        Assert.DoesNotContain("--urls", args.HostArgs.Args);
        Assert.DoesNotContain("--port", args.HostArgs.Args);
        Assert.DoesNotContain("--all-hosts", args.HostArgs.Args);
        Assert.Equal(TimeSpan.FromSeconds(10), args.HostArgs.StartupTimeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DocsExportCommand_Project_Should_Use_Project_Startup_Default_And_Preserve_Source_Configuration(bool strictHarvest)
    {
        using var repository = TempDirectory.Create("appsurface-docs-project-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-project-export-output-");
        var projectPath = await WriteDocsProjectAsync(repository.Path);
        var runner = new CapturingAppSurfaceDocsExportRunner();

        List<string> commandArguments =
        [
            "docs", "export",
            "--project", projectPath,
            "--framework", "net10.0",
            "--instance", "public-docs",
            "--output", output.Path
        ];
        if (strictHarvest)
        {
            commandArguments.Add("--strict");
        }

        var result = await InvokeProgramEntryPointAsync(
            commandArguments.ToArray(), options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        var args = runner.Args.GetValueOrDefault();
        Assert.Equal(
            new AppSurfaceDocsProjectLaunch(projectPath, "net10.0", "public-docs"),
            args.HostArgs.ProjectLaunch);
        Assert.Equal(TimeSpan.FromSeconds(180), args.HostArgs.StartupTimeout);
        Assert.Equal(strictHarvest, args.HostArgs.StrictHarvest);
        Assert.DoesNotContain("--AppSurfaceDocs:Harvest:FailOnFailure", args.HostArgs.Args);
        Assert.DoesNotContain("--AppSurfaceDocs:Source:RepositoryRoot", args.HostArgs.Args);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Forward_Explicit_Export_Arguments()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-output-");
        var seedFile = System.IO.Path.Join(repository.Path, "seeds.txt");
        await File.WriteAllLinesAsync(seedFile, ["/", "/reference/next"]);
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            [
                "docs", "export",
                "-r", repository.Path,
                "--output", output.Path,
                "--mode", "hybrid",
                "--redirects", "html",
                "--seeds", seedFile,
                "--strict",
                "--route-root", "/reference",
                "--docs-root", "/reference/next",
                "--public-origin", "https://forge-trust.com",
                "--live-origin", "https://api.forge-trust.com",
                "--hybrid-credentials", "omit",
                "--environment", "Development",
                "--startup-timeout-seconds", "2"
            ],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        var args = runner.Args.GetValueOrDefault();
        Assert.Equal(output.Path, args.OutputPath);
        Assert.Equal(ExportMode.Hybrid, args.Mode);
        Assert.NotNull(args.HybridOptions);
        Assert.Equal("https://api.forge-trust.com", args.HybridOptions.LiveOrigin);
        Assert.Equal(RazorWireHybridCredentialsMode.Omit, args.HybridOptions.CredentialsMode);
        Assert.Equal(ExportRedirectStrategy.Html, args.RedirectStrategy);
        Assert.Equal(seedFile, args.SeedRoutesPath);
        Assert.Null(args.InitialSeedRoutes);
        Assert.Equal("http://127.0.0.1:0", args.RequestedBaseUrl);
        Assert.Equal("Development", args.HostArgs.EnvironmentName);
        Assert.Contains("--AppSurfaceDocs:Source:RepositoryRoot", args.HostArgs.Args);
        Assert.Contains(repository.Path, args.HostArgs.Args);
        Assert.Contains("--AppSurfaceDocs:Harvest:FailOnFailure", args.HostArgs.Args);
        Assert.Contains("true", args.HostArgs.Args);
        Assert.Contains("--AppSurfaceDocs:Routing:RouteRootPath", args.HostArgs.Args);
        Assert.Contains("/reference", args.HostArgs.Args);
        Assert.Contains("--AppSurfaceDocs:Routing:DocsRootPath", args.HostArgs.Args);
        Assert.Contains("/reference/next", args.HostArgs.Args);
        Assert.Contains("--AppSurfaceDocs:Routing:PublicOrigin", args.HostArgs.Args);
        Assert.Contains("https://forge-trust.com", args.HostArgs.Args);
        Assert.Equal(TimeSpan.FromSeconds(2), args.HostArgs.StartupTimeout);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Reject_Invalid_LiveOrigin()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path, "--live-origin", "https://api.example.com/path"],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--live-origin", result.AllText, StringComparison.Ordinal);
        Assert.Contains("no path", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task EntryPoint_Should_Print_AppSurface_Export_Help_With_PublishRootExtras()
    {
        var result = await InvokeEntryPointAsync(["export", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Export an AppSurface/RazorWire application to static or hybrid files.", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--publish-root-extras", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--seeds", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--public-origin", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--browser-path", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--skip-social-cards", result.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AppSurfaceExportCommand_CanSkipCardsWithoutBrowserDiscovery(bool skip)
    {
        using var output = TempDirectory.Create("appsurface-cards-");
        using var handler = new AppSurfaceExportHttpMessageHandler(
            """<html><head><meta property="og:image" content="/card.png" data-appsurface-card-source="/card"></head></html>""");
        string[] args = ["export", "--url", "http://localhost:5000", "--output", output.Path, "--browser-path",
            TestPathUtils.PathUnder(output.Path, "missing")];
        var result = await InvokeProgramEntryPointAsync(
            skip ? [.. args, "--skip-social-cards"] : args,
            options => options.CustomRegistrations.Add(
                services => services.AddSingleton<IHttpClientFactory>(new FixedHttpClientFactory(handler))));
        if (skip)
        {
            Assert.True(result.ExitCode == 0, result.AllText);
            Assert.DoesNotContain("og:image", await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        }
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("RWEXPORT-CARD-001", result.AllText);
        }
    }

    [Fact]
    public async Task AppSurfaceExportCommand_Should_Run_Generic_Hybrid_Export()
    {
        using var output = TempDirectory.Create("appsurface-export-output-");
        using var handler = new AppSurfaceExportHttpMessageHandler();

        var result = await InvokeProgramEntryPointAsync(
            [
                "export",
                "--url", "http://localhost:5000",
                "--output", output.Path,
                "--mode", "hybrid",
                "--public-origin", "https://www.example.com",
                "--live-origin", "https://api.example.com"
            ],
            options => options.CustomRegistrations.Add(
                services => services.AddSingleton<IHttpClientFactory>(new FixedHttpClientFactory(handler))));

        Assert.Equal(0, result.ExitCode);
        var html = await File.ReadAllTextAsync(Path.Join(output.Path, "index.html"));
        Assert.Contains("href=\"https://www.example.com/profile\"", html);
        Assert.Contains("data-rw-live-origin=\"https://api.example.com\"", html);
        Assert.Contains("action=\"https://api.example.com/profile/save\"", html);
        Assert.Contains("data-rw-antiforgery=\"lazy\"", html);
    }

    [Fact]
    public async Task AppSurfaceExportCommand_Should_Copy_PublishRootExtrasManifest_Files()
    {
        using var output = TempDirectory.Create("appsurface-export-output-");
        using var deploy = TempDirectory.Create("appsurface-export-deploy-");
        using var handler = new AppSurfaceExportHttpMessageHandler();
        await File.WriteAllTextAsync(Path.Join(deploy.Path, "CNAME"), "docs.example.com");
        var manifestPath = Path.Join(deploy.Path, "export-extras.yml");
        await File.WriteAllTextAsync(
            manifestPath,
            """
            version: 1
            extras:
              - source: CNAME
                publishPath: /CNAME
            """);

        var result = await InvokeProgramEntryPointAsync(
            [
                "export",
                "--url", "http://localhost:5000",
                "--output", output.Path,
                "--publish-root-extras", manifestPath,
                "--mode", "hybrid",
                "--public-origin", "https://www.example.com",
                "--live-origin", "https://api.example.com"
            ],
            options => options.CustomRegistrations.Add(
                services => services.AddSingleton<IHttpClientFactory>(new FixedHttpClientFactory(handler))));

        Assert.True(result.ExitCode == 0, result.AllText);
        Assert.Equal("docs.example.com", await File.ReadAllTextAsync(Path.Join(output.Path, "CNAME")));
    }

    [Fact]
    public void AppSurfaceExportCommand_Should_Reject_Null_Dependencies()
    {
        using var handler = new StaticHttpMessageHandler(HttpStatusCode.OK, "<html></html>");
        var httpClientFactory = new FixedHttpClientFactory(handler);
        var logger = NullLogger<AppSurfaceExportCommand>.Instance;
        var engine = new ExportEngine(NullLogger<ExportEngine>.Instance, httpClientFactory);
        var requestFactory = new ExportSourceRequestFactory();
        var sourceResolver = new ExportSourceResolver(
            NullLoggerFactory.Instance,
            new TargetAppProcessFactory(),
            httpClientFactory);

        Assert.Throws<ArgumentNullException>(
            () => new AppSurfaceExportCommand(null!, engine, requestFactory, sourceResolver));
        Assert.Throws<ArgumentNullException>(
            () => new AppSurfaceExportCommand(logger, null!, requestFactory, sourceResolver));
        Assert.Throws<ArgumentNullException>(
            () => new AppSurfaceExportCommand(logger, engine, null!, sourceResolver));
        Assert.Throws<ArgumentNullException>(
            () => new AppSurfaceExportCommand(logger, engine, requestFactory, null!));
    }

    [Fact]
    public async Task AppSurfaceExportCommand_Should_Reject_Invalid_LiveOrigin()
    {
        var result = await InvokeProgramEntryPointAsync(
            ["export", "--url", "http://localhost:5000", "--live-origin", "https://api.example.com/path"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--live-origin", result.AllText, StringComparison.Ordinal);
        Assert.Contains("no path", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppSurfaceExportCommand_Should_Reject_Invalid_PublicOrigin()
    {
        var result = await InvokeProgramEntryPointAsync(
            ["export", "--url", "http://localhost:5000", "--public-origin", "ftp://example.com"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--public-origin", result.AllText, StringComparison.Ordinal);
        Assert.Contains("absolute http or https origin", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppSurfaceExportCommand_Should_Surface_ExportValidationFailures()
    {
        using var output = TempDirectory.Create("appsurface-export-output-");
        using var handler = new AppSurfaceExportHttpMessageHandler();

        var result = await InvokeProgramEntryPointAsync(
            [
                "export",
                "--url", "http://localhost:5000",
                "--output", output.Path,
                "--mode", "cdn"
            ],
            options => options.CustomRegistrations.Add(
                services => services.AddSingleton<IHttpClientFactory>(new FixedHttpClientFactory(handler))));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("RWEXPORT", result.AllText, StringComparison.Ordinal);
        Assert.Contains("CDN mode", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Forward_Netlify_Redirect_Strategy()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path, "--redirects", "netlify"],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        Assert.Equal(ExportRedirectStrategy.Netlify, runner.Args.GetValueOrDefault().RedirectStrategy);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Reject_Hybrid_Netlify_Redirect_Strategy()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path, "--mode", "hybrid", "--redirects", "netlify"],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--redirects netlify", result.AllText, StringComparison.Ordinal);
        Assert.Contains("--mode cdn", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Reject_Unknown_Redirect_Strategy()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path, "--redirects", "cloud"],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("cloud", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Reject_NonEmpty_Output_Directory()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-output-");
        await File.WriteAllTextAsync(Path.Join(output.Path, "README.md.html"), "<html>stale</html>");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path, "--output", output.Path],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("must be empty before export starts", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Reject_Linked_OutputRoot_Before_EmptyDirectory_Preflight()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var outside = TempDirectory.Create("appsurface-docs-output-outside-");
        await File.WriteAllTextAsync(Path.Join(outside.Path, "README.md.html"), "<html>outside</html>");
        var linkedOutput = Path.Join(Path.GetTempPath(), $"appsurface-docs-output-link-{Guid.NewGuid():N}");
        try
        {
            if (!TryCreateDirectorySymlink(linkedOutput, outside.Path))
            {
                throw Xunit.Sdk.SkipException.ForSkip("Symbolic link creation is not available in this environment.");
            }

            var runner = new CapturingAppSurfaceDocsExportRunner();

            var result = await InvokeProgramEntryPointAsync(
                ["docs", "export", "--repo", repository.Path, "--output", linkedOutput],
                options => RegisterRunner(options, runner));

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("RWEXPORT009", result.AllText, StringComparison.Ordinal);
            Assert.Contains("[output-root-reparse]", result.AllText, StringComparison.Ordinal);
            Assert.DoesNotContain("must be empty before export starts", result.AllText, StringComparison.Ordinal);
            Assert.Null(runner.Args);
        }
        finally
        {
            DeleteDirectoryLinkIfExists(linkedOutput);
        }
    }

    [Fact]
    public async Task DocsExportCommand_Should_Derive_Default_Seed_From_Custom_DocsRoot()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path, "--route-root", "/foo/bar", "--docs-root", "/foo/bar/next"],
            options => RegisterRunner(options, runner));

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(runner.Args);
        var args = runner.Args.GetValueOrDefault();
        Assert.Equal(["/", "/foo/bar/next"], args.InitialSeedRoutes);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Reject_Blank_Output()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path, "--output", " "],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("The --output value must point to an export directory.", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Reject_Output_File()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var outputFile = System.IO.Path.Join(repository.Path, "docs.html");
        await File.WriteAllTextAsync(outputFile, "not a directory");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path, "--output", outputFile],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            $"The --output value must point to an export directory, but an existing file was found: {outputFile}",
            result.AllText,
            StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Reject_Missing_Seed_File()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var missingSeedFile = System.IO.Path.Join(repository.Path, "missing-seeds.txt");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path, "--seeds", missingSeedFile],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains($"The --seeds file does not exist: {missingSeedFile}", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Reject_Seeds_Short_Alias()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var runner = new CapturingAppSurfaceDocsExportRunner();

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path, "-s", "seeds.txt"],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("-s", result.AllText, StringComparison.Ordinal);
        Assert.Null(runner.Args);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Translate_Export_Validation_Failures()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var runner = new CapturingAppSurfaceDocsExportRunner
        {
            Exception = new ExportValidationException(
                [new ExportDiagnostic("RWEXPORT004", "Managed URL could not be rewritten.", "/docs")])
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("RWEXPORT004", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Managed URL could not be rewritten.", result.AllText, StringComparison.Ordinal);
        Assert.NotNull(runner.Args);
    }

    [Fact]
    public async Task DocsExportCommand_Should_Translate_Startup_Timeout_Failures()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        var runner = new CapturingAppSurfaceDocsExportRunner
        {
            Exception = new TimeoutException("AppSurface Docs export host did not start within 10 seconds.")
        };

        var result = await InvokeProgramEntryPointAsync(
            ["docs", "export", "--repo", repository.Path],
            options => RegisterRunner(options, runner));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("AppSurface Docs export host did not start within 10 seconds.", result.AllText, StringComparison.Ordinal);
        Assert.NotNull(runner.Args);
    }

    [Fact]
    public void AppSurfaceDocsInProcessExportRunner_Should_Resolve_Single_Bound_BaseUrl()
    {
        var result = AppSurfaceDocsInProcessExportRunner.ResolveBoundBaseUrl(["http://127.0.0.1:51234"]);

        Assert.Equal("http://127.0.0.1:51234", result);
    }

    [Fact]
    public void AppSurfaceDocsInProcessExportRunner_Should_Resolve_Localhost_Bound_BaseUrl()
    {
        var result = AppSurfaceDocsInProcessExportRunner.ResolveBoundBaseUrl(["http://localhost:51234"]);

        Assert.Equal("http://localhost:51234", result);
    }

    [Fact]
    public void AppSurfaceDocsInProcessExportRunner_Should_Reject_Missing_Bound_BaseUrl()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => AppSurfaceDocsInProcessExportRunner.ResolveBoundBaseUrl(Array.Empty<string>()));

        Assert.Contains("did not publish a listening URL", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AppSurfaceDocsInProcessExportRunner_Should_Reject_Multiple_Bound_BaseUrls()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => AppSurfaceDocsInProcessExportRunner.ResolveBoundBaseUrl(["http://127.0.0.1:1", "http://127.0.0.1:2"]));

        Assert.Contains("published 2 listening URLs", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AppSurfaceDocsInProcessExportRunner_Should_Reject_Invalid_Bound_BaseUrl()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => AppSurfaceDocsInProcessExportRunner.ResolveBoundBaseUrl(["not-a-url"]));

        Assert.Contains("did not publish a valid listening URL", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AppSurfaceDocsInProcessExportRunner_Should_Reject_NonLoopback_Bound_BaseUrl()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => AppSurfaceDocsInProcessExportRunner.ResolveBoundBaseUrl(["http://0.0.0.0:51234"]));

        Assert.Contains("published non-loopback URL", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessExportRunner_Should_Export_When_Startup_Timeout_Is_Disabled()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        var exporter = new CapturingStaticExporter();
        var host = new TrackingHost("http://127.0.0.1:61234");
        var hostStarter = new ImmediateExportHostStarter(host);
        var runner = new AppSurfaceDocsInProcessExportRunner(
            NullLogger<AppSurfaceDocsInProcessExportRunner>.Instance,
            exporter,
            hostStarter);

        await runner.ExportAsync(
            CreateExportArgs(
                repository.Path,
                output.Path,
                startupTimeout: null,
                redirectStrategy: ExportRedirectStrategy.Netlify),
            CancellationToken.None);

        Assert.NotNull(exporter.Context);
        Assert.Equal("http://127.0.0.1:61234", exporter.Context.BaseUrl);
        Assert.Equal(output.Path, exporter.Context.OutputPath);
        Assert.Equal(["/"], exporter.Context.InitialSeedRoutes);
        Assert.Equal(ExportRedirectStrategy.Netlify, exporter.Context.RedirectStrategy);
        Assert.Equal("Production", hostStarter.EnvironmentName);
        Assert.False(hostStarter.StartupToken.CanBeCanceled);
        Assert.True(host.StopCalled);
        Assert.True(host.DisposeCalled);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessExportRunner_Should_RunHost_And_Export_FromRepositoryRoot()
    {
        using var callerDirectory = TempDirectory.Create("appsurface-docs-export-caller-");
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        var previousDirectory = Directory.GetCurrentDirectory();
        var exporter = new CapturingStaticExporter();
        var hostStarter = new ImmediateExportHostStarter(new TrackingHost());
        var runner = new AppSurfaceDocsInProcessExportRunner(
            NullLogger<AppSurfaceDocsInProcessExportRunner>.Instance,
            exporter,
            hostStarter);

        try
        {
            Directory.SetCurrentDirectory(callerDirectory.Path);

            await runner.ExportAsync(CreateExportArgs(repository.Path, output.Path, startupTimeout: null), CancellationToken.None);

            Assert.Equal(
                NormalizeDirectoryForComparison(repository.Path),
                NormalizeDirectoryForComparison(hostStarter.WorkingDirectoryDuringStart));
            Assert.Equal(
                NormalizeDirectoryForComparison(repository.Path),
                NormalizeDirectoryForComparison(exporter.WorkingDirectoryDuringExport));
            Assert.Equal(
                NormalizeDirectoryForComparison(callerDirectory.Path),
                NormalizeDirectoryForComparison(Directory.GetCurrentDirectory()));
        }
        finally
        {
            Directory.SetCurrentDirectory(previousDirectory);
        }
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessExportRunner_Should_Render_PublicOrigin_Canonical_From_ExportHost()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        var guidesDirectory = Path.Join(repository.Path, "guides");
        Directory.CreateDirectory(guidesDirectory);
        await File.WriteAllTextAsync(Path.Join(repository.Path, "README.md"), "# AppSurface Docs\n");
        await File.WriteAllTextAsync(Path.Join(guidesDirectory, "intro.md"), "# Intro\n\nStart here.\n");
        var exporter = new CanonicalInspectingStaticExporter(
            "/docs/guides/intro",
            """<link rel="canonical" href="https://forge-trust.com/docs/guides/intro" />""",
            "127.0.0.1");
        var runner = new AppSurfaceDocsInProcessExportRunner(
            NullLogger<AppSurfaceDocsInProcessExportRunner>.Instance,
            exporter);

        await runner.ExportAsync(
            CreateExportArgs(
                repository.Path,
                output.Path,
                TimeSpan.FromSeconds(10),
                additionalHostArgs:
                [
                    "--AppSurfaceDocs:Routing:PublicOrigin",
                    "https://forge-trust.com"
                ]),
            CancellationToken.None);

        Assert.True(exporter.Inspected);
    }

    [Fact]
    public async Task AppSurfaceDocsExportContextConfigurator_Should_Register_RouteManifest_Seeds_And_Redirects()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        var docs = new[]
        {
            new DocNode("Package", "packages/README.md", "<p>Package</p>"),
            new DocNode(
                "Intro",
                "docs/intro.md",
                "<p>Intro</p>",
                Metadata: new DocMetadata
                {
                    CanonicalSlug = "start-here/intro",
                    RedirectAliases = ["legacy/intro"]
                })
        };
        using var host = new TrackingHost(
            configureServices: services => AddDocsAggregatorServices(services, repository.Path, docs));
        var context = new ExportContext(output.Path, seedRoutesPath: null, baseUrl: "http://127.0.0.1:51234");

        await new AppSurfaceDocsExportContextConfigurator().ConfigureAsync(host, context, CancellationToken.None);

        Assert.True(context.ReleaseArchiveManifestEnabled);
        Assert.Contains("/docs/packages", context.AdditionalSeedRoutes);
        Assert.Contains("/docs/start-here/intro", context.AdditionalSeedRoutes);
        Assert.Contains(
            context.RedirectArtifacts,
            artifact => artifact.AliasRoute == "/docs/packages/README.md"
                        && artifact.CanonicalRoute == "/docs/packages");
        Assert.Contains(
            context.RedirectArtifacts,
            artifact => artifact.AliasRoute == "/docs/packages/README.md.html"
                        && artifact.CanonicalRoute == "/docs/packages");
        Assert.Contains(
            context.RedirectArtifacts,
            artifact => artifact.AliasRoute == "/docs/docs/intro.md.html"
                        && artifact.CanonicalRoute == "/docs/start-here/intro");
        Assert.Contains(
            context.RedirectArtifacts,
            artifact => artifact.AliasRoute == "/docs/legacy/intro"
                        && artifact.CanonicalRoute == "/docs/start-here/intro");
        var frozenManifest = await File.ReadAllTextAsync(Path.Join(output.Path, ".appsurface-docs-route-manifest.json"));
        Assert.Contains("\"schema\": \"appsurface-docs-route-manifest-v1\"", frozenManifest);
        Assert.Contains("\"canonicalRoutePath\": \"packages\"", frozenManifest);
        Assert.Contains("\"packages/README.md\"", frozenManifest);
        Assert.Contains("\"packages/README.md.html\"", frozenManifest);
        Assert.Contains("\"declaredAliases\": [", frozenManifest);
        Assert.Contains("\"legacy/intro\"", frozenManifest);
    }

    [Fact]
    public async Task AppSurfaceDocsExportContextConfigurator_Should_Reject_FrozenRouteManifest_TargetReparse()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        using var outside = TempDirectory.Create("appsurface-docs-export-outside-");
        var outsideManifest = Path.Join(outside.Path, ".appsurface-docs-route-manifest.json");
        await File.WriteAllTextAsync(outsideManifest, "outside");
        var manifestPath = Path.Join(output.Path, ".appsurface-docs-route-manifest.json");
        if (!TryCreateFileSymlink(manifestPath, outsideManifest))
        {
            throw Xunit.Sdk.SkipException.ForSkip("Symbolic link creation is not available in this environment.");
        }

        using var host = new TrackingHost(
            configureServices: services => AddDocsAggregatorServices(
                services,
                repository.Path,
                [new DocNode("Package", "packages/README.md", "<p>Package</p>")]));
        var context = new ExportContext(output.Path, seedRoutesPath: null, baseUrl: "http://127.0.0.1:51234");

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => new AppSurfaceDocsExportContextConfigurator().ConfigureAsync(host, context, CancellationToken.None));

        var diagnostic = Assert.Single(exception.Diagnostics);
        Assert.Equal("RWEXPORT009", diagnostic.Code);
        Assert.Contains("[artifact-target-reparse]", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("AppSurface Docs frozen route manifest", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("outside", await File.ReadAllTextAsync(outsideManifest));
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessExportRunner_Should_Translate_Startup_Cancellation_To_Startup_Timeout()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        var exporter = new CapturingStaticExporter();
        var runner = new AppSurfaceDocsInProcessExportRunner(
            NullLogger<AppSurfaceDocsInProcessExportRunner>.Instance,
            exporter,
            new CancelingExportHostStarter());

        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => runner.ExportAsync(
                CreateExportArgs(repository.Path, output.Path, TimeSpan.FromSeconds(30)),
                CancellationToken.None));

        Assert.Contains("AppSurface Docs export host did not start within 30 seconds.", ex.Message, StringComparison.Ordinal);
        Assert.IsType<OperationCanceledException>(ex.InnerException);
        Assert.Null(exporter.Context);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessExportRunner_Should_Preserve_External_Cancellation_During_Startup()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        using var cts = new CancellationTokenSource();
        var exporter = new CapturingStaticExporter();
        var hostStarter = new ControllableExportHostStarter();
        var runner = new AppSurfaceDocsInProcessExportRunner(
            NullLogger<AppSurfaceDocsInProcessExportRunner>.Instance,
            exporter,
            hostStarter);

        var exportTask = runner.ExportAsync(
            CreateExportArgs(repository.Path, output.Path, TimeSpan.FromSeconds(30)),
            cts.Token);
        await hostStarter.Started.WaitAsync(TimeSpan.FromSeconds(1));
        cts.Cancel();

        try
        {
            var completedTask = await Task.WhenAny(exportTask, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.Same(exportTask, completedTask);
            await Assert.ThrowsAsync<OperationCanceledException>(() => exportTask);

            Assert.True(hostStarter.StartupToken.IsCancellationRequested);
            Assert.Null(exporter.Context);

            var lateHost = new TrackingHost();
            hostStarter.Complete(lateHost);

            await lateHost.Disposed.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.True(lateHost.StopCalled);
        }
        finally
        {
            hostStarter.Complete(new TrackingHost());
        }
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessExportRunner_Should_Log_When_Late_Startup_Faults_After_External_Cancellation()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        using var cts = new CancellationTokenSource();
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(loggerProvider);
        });
        var hostStarter = new ControllableExportHostStarter();
        var runner = new AppSurfaceDocsInProcessExportRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsInProcessExportRunner>(),
            new CapturingStaticExporter(),
            hostStarter);

        var exportTask = runner.ExportAsync(
            CreateExportArgs(repository.Path, output.Path, TimeSpan.FromSeconds(30)),
            cts.Token);
        await hostStarter.Started.WaitAsync(TimeSpan.FromSeconds(1));
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => exportTask);

        hostStarter.Fail(new InvalidOperationException("Late startup fault."));

        await WaitForLogMessageAsync(loggerProvider, "completed after external cancellation.");
        Assert.DoesNotContain(
            loggerProvider.GetMessages(),
            message => message.Contains("completed after the startup timeout.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessExportRunner_Should_Log_When_Late_Startup_Faults_After_Timeout()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(loggerProvider);
        });
        var hostStarter = new ControllableExportHostStarter();
        var runner = new AppSurfaceDocsInProcessExportRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsInProcessExportRunner>(),
            new CapturingStaticExporter(),
            hostStarter);

        var exportTask = runner.ExportAsync(
            CreateExportArgs(repository.Path, output.Path, TimeSpan.FromMilliseconds(50)),
            CancellationToken.None);
        await hostStarter.Started.WaitAsync(TimeSpan.FromSeconds(1));

        var completedTask = await Task.WhenAny(exportTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(exportTask, completedTask);
        await Assert.ThrowsAsync<TimeoutException>(() => exportTask);

        hostStarter.Fail(new InvalidOperationException("Late startup fault."));
        await WaitForLogMessageAsync(loggerProvider, "completed after the startup timeout.");
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessExportRunner_Should_Log_And_Dispose_When_Host_Stop_Fails()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var host = new TrackingHost("http://127.0.0.1:61235", throwOnStop: true);
        var runner = new AppSurfaceDocsInProcessExportRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsInProcessExportRunner>(),
            new CapturingStaticExporter(),
            new ImmediateExportHostStarter(host));

        await runner.ExportAsync(CreateExportArgs(repository.Path, output.Path, startupTimeout: null), CancellationToken.None);

        Assert.True(host.StopCalled);
        Assert.True(host.DisposeCalled);
        Assert.Contains(
            loggerProvider.GetMessages(),
            message => message.Contains("AppSurface Docs export host failed during shutdown.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessExportRunner_Should_WriteStandalone404HtmlWithDocsSearchRecovery()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        await File.WriteAllTextAsync(Path.Join(repository.Path, "README.md"), "# AppSurface Docs\n");
        var exportEngine = new ExportEngine(
            NullLogger<ExportEngine>.Instance,
            new DefaultHttpClientFactory());
        var runner = new AppSurfaceDocsInProcessExportRunner(
            NullLogger<AppSurfaceDocsInProcessExportRunner>.Instance,
            new RazorWireExportEngineAdapter(exportEngine));

        await runner.ExportAsync(
            CreateExportArgs(repository.Path, output.Path, TimeSpan.FromSeconds(15)),
            CancellationToken.None);

        var notFoundFile = Path.Join(output.Path, "404.html");
        Assert.True(File.Exists(notFoundFile));
        var html = await File.ReadAllTextAsync(notFoundFile);
        Assert.Contains("Documentation page not found", html);
        Assert.Contains("Search documentation", html);
        Assert.Contains("href=\"/docs/search.html\"", html);
        Assert.DoesNotContain("AppSurface default 404", html);
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Open_Docs_Url_When_Host_Is_Ready()
    {
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var host = new TrackingHost("http://127.0.0.1:61236");
        var starter = new ImmediatePreviewHostStarter(host);
        var browserLauncher = new CapturingBrowserLauncher();
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            browserLauncher,
            starter);

        var runTask = runner.RunAsync(
            [
                "--AppSurfaceDocs:Routing:DocsRootPath",
                "/reference/next",
                "--environment",
                "Development"
            ],
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        await browserLauncher.Opened.WaitAsync(TimeSpan.FromSeconds(1));
        host.Lifetime.StopApplication();
        await runTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal("http://127.0.0.1:61236/reference/next", browserLauncher.Url?.AbsoluteUri);
        Assert.True(host.StopCalled);
        Assert.True(host.DisposeCalled);
        Assert.Contains(
            loggerProvider.GetMessages(),
            message => message.Contains("AppSurface Docs is ready at http://127.0.0.1:61236/reference/next", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Stop_ProjectPreview_On_Cancellation()
    {
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var cancellation = new CancellationTokenSource();
        using var handoffDirectory = TempDirectory.Create("appsurface-project-preview-");
        const string runId = "preview-run";
        const string instanceName = "architecture";
        var handoffPath = TestPathUtils.PathUnder(handoffDirectory.Path, "handoff.json");
        var handoff = AppSurfaceDocsProjectHandoffDocument.CreatePreview(
            runId,
            instanceName,
            "/architecture/guide");
        await File.WriteAllBytesAsync(handoffPath, handoff.SerializeForOrigin("http://127.0.0.1:61236"));
        var browserLauncher = new CapturingBrowserLauncher();
        var project = new FakeDocsProjectHostProcess(handoffPath, runId)
        {
            WaitForExit = token => Task.Delay(Timeout.Infinite, token)
        };
        var projectLauncher = new CapturingProjectHostLauncher(project);
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            browserLauncher,
            new ImmediatePreviewHostStarter(new TrackingHost("http://127.0.0.1:61236")),
            new CapturingHarvestSummaryReader(null),
            projectLauncher);
        var args = new AppSurfaceDocsHostArgs(
            Directory.GetCurrentDirectory(),
            ["--AppSurfaceDocs:Routing:DocsRootPath", "/reference"],
            TimeSpan.FromSeconds(10),
            "Development")
        {
            ProjectLaunch = new AppSurfaceDocsProjectLaunch("/tmp/Site.csproj", "net10.0", instanceName)
        };

        var run = runner.RunProjectAsync(args, cancellation.Token);
        // Surface a startup failure directly if the host exits before opening the browser.
        await Task.WhenAny(browserLauncher.Opened, run).Unwrap().WaitAsync(TimeSpan.FromSeconds(1));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal("http://127.0.0.1:61236/architecture/guide", browserLauncher.Url?.AbsoluteUri);
        Assert.True(project.Disposed);
        Assert.Equal("Development", projectLauncher.EnvironmentName);
        Assert.Equal(AppSurfaceDocsProjectHandoffService.PreviewMode, projectLauncher.HandoffMode);
        Assert.Equal(instanceName, projectLauncher.InstanceName);
        Assert.False(projectLauncher.StrictHarvest);
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Log_CommandOwned_Harvest_Summary()
    {
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var host = new TrackingHost("http://127.0.0.1:61245");
        var browserLauncher = new CapturingBrowserLauncher();
        var harvestSummaryReader = new CapturingHarvestSummaryReader(
            new AppSurfaceDocsHarvestSummary(
                DocHarvestHealthStatus.Healthy,
                TotalDocs: 534,
                TotalHarvesters: 3,
                SuccessfulHarvesters: 3,
                DiagnosticCount: 0));
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            browserLauncher,
            new ImmediatePreviewHostStarter(host),
            harvestSummaryReader);

        var runTask = runner.RunAsync(["--environment", "Development"], TimeSpan.FromSeconds(10), CancellationToken.None);
        await harvestSummaryReader.Read.WaitAsync(TimeSpan.FromSeconds(1));
        host.Lifetime.StopApplication();
        await runTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Contains(
            loggerProvider.GetMessages(),
            message => message.Contains("Harvested 534 docs from 3/3 active harvesters. Status: Healthy.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Log_Harvest_Diagnostics_Count()
    {
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var host = new TrackingHost("http://127.0.0.1:61246");
        var harvestSummaryReader = new CapturingHarvestSummaryReader(
            new AppSurfaceDocsHarvestSummary(
                DocHarvestHealthStatus.Degraded,
                TotalDocs: 12,
                TotalHarvesters: 3,
                SuccessfulHarvesters: 2,
                DiagnosticCount: 1));
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            new CapturingBrowserLauncher(),
            new ImmediatePreviewHostStarter(host),
            harvestSummaryReader);

        var runTask = runner.RunAsync(["--environment", "Development"], TimeSpan.FromSeconds(10), CancellationToken.None);
        await harvestSummaryReader.Read.WaitAsync(TimeSpan.FromSeconds(1));
        host.Lifetime.StopApplication();
        await runTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Contains(
            loggerProvider.GetMessages(),
            message => message.Contains("Harvested 12 docs from 2/3 active harvesters. Status: Degraded; diagnostics: 1.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Skip_Harvest_Summary_When_Unavailable()
    {
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var host = new TrackingHost("http://127.0.0.1:61247");
        var harvestSummaryReader = new CapturingHarvestSummaryReader(summary: null);
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            new CapturingBrowserLauncher(),
            new ImmediatePreviewHostStarter(host),
            harvestSummaryReader);

        var runTask = runner.RunAsync(["--environment", "Development"], TimeSpan.FromSeconds(10), CancellationToken.None);
        await harvestSummaryReader.Read.WaitAsync(TimeSpan.FromSeconds(1));
        host.Lifetime.StopApplication();
        await runTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.DoesNotContain(
            loggerProvider.GetMessages(),
            message => message.Contains("Harvested", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Log_When_Harvest_Summary_Fails()
    {
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var host = new TrackingHost("http://127.0.0.1:61248");
        var harvestSummaryReader = new ThrowingHarvestSummaryReader(new InvalidOperationException("health unavailable"));
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            new CapturingBrowserLauncher(),
            new ImmediatePreviewHostStarter(host),
            harvestSummaryReader);

        var runTask = runner.RunAsync(["--environment", "Development"], TimeSpan.FromSeconds(10), CancellationToken.None);
        await harvestSummaryReader.Read.WaitAsync(TimeSpan.FromSeconds(1));
        host.Lifetime.StopApplication();
        await runTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Contains(
            loggerProvider.GetMessages(),
            message => message.Contains("AppSurface Docs harvest summary could not be read.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Preserve_Cancellation_When_Harvest_Summary_Is_Canceled()
    {
        using var cts = new CancellationTokenSource();
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var host = new TrackingHost("http://127.0.0.1:61249");
        var harvestSummaryReader = new CancelingHarvestSummaryReader(cts);
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            new CapturingBrowserLauncher(),
            new ImmediatePreviewHostStarter(host),
            harvestSummaryReader);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => runner.RunAsync(["--environment", "Development"], TimeSpan.FromSeconds(10), cts.Token));

        Assert.True(cts.IsCancellationRequested);
        Assert.True(host.StopCalled);
        Assert.True(host.DisposeCalled);
    }

    [Fact]
    public async Task AppSurfaceDocsHarvestSummaryReader_Should_Return_Null_When_Aggregator_Is_Not_Registered()
    {
        using var host = new TrackingHost();
        var reader = new AppSurfaceDocsHarvestSummaryReader();

        var summary = await reader.ReadAsync(host, CancellationToken.None);

        Assert.Null(summary);
    }

    [Fact]
    public async Task AppSurfaceDocsHarvestSummaryReader_Should_Read_Aggregator_Health()
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-repo-");
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var aggregator = new DocAggregator(
            [new StaticDocHarvester([new DocNode("Intro", "README.md", "<p>Intro</p>")])],
            new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions
                {
                    RepositoryRoot = repository.Path
                }
            },
            new TestWebHostEnvironment(repository.Path),
            new Memo(memoryCache),
            new PassthroughDocsHtmlSanitizer(),
            NullLogger<DocAggregator>.Instance);
        using var host = new TrackingHost(configureServices: services => services.AddSingleton(aggregator));
        var reader = new AppSurfaceDocsHarvestSummaryReader();

        var summary = await reader.ReadAsync(host, CancellationToken.None);

        Assert.NotNull(summary);
        Assert.Equal(DocHarvestHealthStatus.Healthy, summary.Status);
        Assert.Equal(1, summary.TotalDocs);
        Assert.Equal(1, summary.TotalHarvesters);
        Assert.Equal(1, summary.SuccessfulHarvesters);
        Assert.Equal(0, summary.DiagnosticCount);
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Log_When_Browser_Launch_Fails()
    {
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var host = new TrackingHost("http://127.0.0.1:61237");
        var browserLauncher = new CapturingBrowserLauncher(AppSurfaceDocsBrowserLaunchResult.Failure("no browser"));
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            browserLauncher,
            new ImmediatePreviewHostStarter(host));

        var runTask = runner.RunAsync(["--environment", "Development"], TimeSpan.FromSeconds(10), CancellationToken.None);
        await browserLauncher.Opened.WaitAsync(TimeSpan.FromSeconds(1));
        host.Lifetime.StopApplication();
        await runTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Contains(
            loggerProvider.GetMessages(),
            message => message.Contains("browser could not be opened automatically: no browser", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Run_When_Startup_Timeout_Is_Disabled()
    {
        var host = new TrackingHost("http://127.0.0.1:61250");
        var starter = new ImmediatePreviewHostStarter(host);
        var browserLauncher = new CapturingBrowserLauncher();
        using var loggerFactory = LoggerFactory.Create(static builder => { });
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            browserLauncher,
            starter);

        var runTask = runner.RunAsync(["--environment", "Development"], startupTimeout: null, CancellationToken.None);
        await browserLauncher.Opened.WaitAsync(TimeSpan.FromSeconds(1));
        host.Lifetime.StopApplication();
        await runTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.False(starter.StartupToken.CanBeCanceled);
        Assert.Equal("http://127.0.0.1:61250/docs", browserLauncher.Url?.AbsoluteUri);
        Assert.True(host.StopCalled);
        Assert.True(host.DisposeCalled);
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Timeout_When_Host_Build_Does_Not_Complete()
    {
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var starter = new ControllablePreviewHostStarter();
        var browserLauncher = new CapturingBrowserLauncher();
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            browserLauncher,
            starter);

        var runTask = runner.RunAsync(["--environment", "Development"], TimeSpan.FromMilliseconds(50), CancellationToken.None);
        await starter.Started.WaitAsync(TimeSpan.FromSeconds(1));

        try
        {
            var completedTask = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.Same(runTask, completedTask);
            var ex = await Assert.ThrowsAsync<TimeoutException>(() => runTask);

            Assert.Contains("AppSurface Docs preview host did not start within 0.05 seconds.", ex.Message, StringComparison.Ordinal);
            Assert.True(starter.StartupToken.IsCancellationRequested);
            Assert.Null(browserLauncher.Url);

            var lateHost = new TrackingHost();
            starter.Complete(lateHost);

            await lateHost.Disposed.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.True(lateHost.StopCalled);
        }
        finally
        {
            starter.Complete(new TrackingHost());
        }
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Preserve_External_Cancellation_During_Startup()
    {
        using var cts = new CancellationTokenSource();
        var starter = new ControllablePreviewHostStarter();
        var browserLauncher = new CapturingBrowserLauncher();
        using var loggerFactory = LoggerFactory.Create(static builder => { });
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            browserLauncher,
            starter);

        var runTask = runner.RunAsync(["--environment", "Development"], TimeSpan.FromSeconds(30), cts.Token);
        await starter.Started.WaitAsync(TimeSpan.FromSeconds(1));
        await cts.CancelAsync();

        try
        {
            var completedTask = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.Same(runTask, completedTask);
            await Assert.ThrowsAsync<OperationCanceledException>(() => runTask);

            Assert.True(starter.StartupToken.IsCancellationRequested);
            Assert.Null(browserLauncher.Url);

            var lateHost = new TrackingHost();
            starter.Complete(lateHost);

            await lateHost.Disposed.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.True(lateHost.StopCalled);
            Assert.True(lateHost.DisposeCalled);
        }
        finally
        {
            starter.Complete(new TrackingHost());
        }
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Translate_Startup_Cancellation_To_Startup_Timeout()
    {
        using var loggerFactory = LoggerFactory.Create(static builder => { });
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            new CapturingBrowserLauncher(),
            new CancelingPreviewHostStarter());

        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => runner.RunAsync(["--environment", "Development"], TimeSpan.FromSeconds(30), CancellationToken.None));

        Assert.Contains("AppSurface Docs preview host did not start within 30 seconds.", ex.Message, StringComparison.Ordinal);
        Assert.IsType<OperationCanceledException>(ex.InnerException);
    }

    [Fact]
    public async Task SystemAppSurfaceDocsBrowserLauncher_Should_Open_Through_Command_Runner()
    {
        var commandRunner = new CapturingBrowserOpenCommandRunner();
        var launcher = new SystemAppSurfaceDocsBrowserLauncher(commandRunner);
        var url = new Uri("http://127.0.0.1:61251/docs");

        var result = await launcher.TryOpenAsync(url, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(result.FailureReason);
        Assert.Equal(url, commandRunner.Url);
    }

    [Fact]
    public async Task SystemAppSurfaceDocsBrowserLauncher_Should_Return_Failure_When_Command_Runner_Fails()
    {
        var launcher = new SystemAppSurfaceDocsBrowserLauncher(
            new CapturingBrowserOpenCommandRunner(new InvalidOperationException("opener failed")));

        var result = await launcher.TryOpenAsync(new Uri("http://127.0.0.1:61251/docs"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("opener failed", result.FailureReason);
    }

    [Fact]
    public async Task SystemAppSurfaceDocsBrowserLauncher_Should_Preserve_Cancellation_When_Command_Runner_Is_Canceled()
    {
        using var cts = new CancellationTokenSource();
        var launcher = new SystemAppSurfaceDocsBrowserLauncher(new CancelingBrowserOpenCommandRunner(cts));

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => launcher.TryOpenAsync(new Uri("http://127.0.0.1:61251/docs"), cts.Token));
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Log_When_Late_Startup_Faults_After_Timeout()
    {
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(loggerProvider);
        });
        var starter = new ControllablePreviewHostStarter();
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            new CapturingBrowserLauncher(),
            starter);

        var runTask = runner.RunAsync(["--environment", "Development"], TimeSpan.FromMilliseconds(50), CancellationToken.None);
        await starter.Started.WaitAsync(TimeSpan.FromSeconds(1));

        var completedTask = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(runTask, completedTask);
        await Assert.ThrowsAsync<TimeoutException>(() => runTask);

        starter.Fail(new InvalidOperationException("Late preview startup fault."));
        await WaitForLogMessageAsync(loggerProvider, "preview host startup task completed after the startup timeout.");
    }

    [Fact]
    public async Task AppSurfaceDocsStandaloneHostRunner_Should_Log_And_Dispose_When_Host_Stop_Fails()
    {
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider));
        var starter = new ControllablePreviewHostStarter();
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            loggerFactory.CreateLogger<AppSurfaceDocsStandaloneHostRunner>(),
            new CapturingBrowserLauncher(),
            starter);

        var runTask = runner.RunAsync(["--environment", "Development"], TimeSpan.FromMilliseconds(50), CancellationToken.None);
        await starter.Started.WaitAsync(TimeSpan.FromSeconds(1));

        var completedTask = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(runTask, completedTask);
        await Assert.ThrowsAsync<TimeoutException>(() => runTask);

        var lateHost = new TrackingHost("http://127.0.0.1:61251", throwOnStop: true);
        starter.Complete(lateHost);

        await lateHost.Disposed.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Contains(
            loggerProvider.GetMessages(),
            message => message.Contains("AppSurface Docs preview host failed during shutdown.", StringComparison.Ordinal));
    }

    [Fact]
    public void AppSurfaceDocsCliHost_Should_Suppress_Routine_Preview_Host_Logs()
    {
        var loggerProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            AppSurfaceDocsCliHost.ConfigureQuietPreviewLogging(builder);
            builder.AddProvider(loggerProvider);
        });

        loggerFactory.CreateLogger("Microsoft.Hosting.Lifetime").LogInformation("Now listening on: http://localhost:6189");
        loggerFactory.CreateLogger("ForgeTrust.AppSurface.Web.Startup").LogInformation("Endpoint fallback enabled.");
        loggerFactory.CreateLogger("ForgeTrust.AppSurface.Docs.Services.DocAggregator").LogInformation("Generated docs snapshot.");
        loggerFactory.CreateLogger("ForgeTrust.AppSurface.Docs.Services.DocAggregator").LogWarning("Docs harvest warning.");
        loggerFactory.CreateLogger("ForgeTrust.AppSurface.Cli.DocsCommand").LogInformation("Starting AppSurface Docs preview.");

        var messages = loggerProvider.GetMessages();
        Assert.DoesNotContain(messages, message => message.Contains("Now listening on", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains("Endpoint fallback enabled.", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains("Generated docs snapshot.", StringComparison.Ordinal));
        Assert.Contains(messages, message => message.Contains("Docs harvest warning.", StringComparison.Ordinal));
        Assert.Contains(messages, message => message.Contains("Starting AppSurface Docs preview.", StringComparison.Ordinal));
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Select_Loopback_Address_For_Browser()
    {
        var addresses = new ServerAddressesFeature();
        addresses.Addresses.Add("http://*:61238");
        addresses.Addresses.Add("http://127.0.0.1:61238");

        var baseUrl = AppSurfaceDocsPreviewUrlResolver.ResolveBoundBaseUrl(addresses.Addresses);

        Assert.Equal("http://127.0.0.1:61238", baseUrl);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Replace_Wildcard_Address_For_Browser()
    {
        var addresses = new ServerAddressesFeature();
        addresses.Addresses.Add("http://*:61239");

        var baseUrl = AppSurfaceDocsPreviewUrlResolver.ResolveBoundBaseUrl(addresses.Addresses);

        Assert.Equal("http://localhost:61239", baseUrl);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Replace_AnyHost_Address_For_Browser()
    {
        var addresses = new ServerAddressesFeature();
        addresses.Addresses.Add("http://0.0.0.0:61253");

        var baseUrl = AppSurfaceDocsPreviewUrlResolver.ResolveBoundBaseUrl(addresses.Addresses);

        Assert.Equal("http://localhost:61253", baseUrl);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Use_RouteRoot_When_DocsRoot_Is_Not_Configured()
    {
        var docsUrl = AppSurfaceDocsPreviewUrlResolver.ResolveDocsUrl(
            "http://127.0.0.1:61241",
            [
                "--AppSurfaceDocs:Routing:RouteRootPath",
                "/reference"
            ]);

        Assert.Equal("http://127.0.0.1:61241/reference", docsUrl.AbsoluteUri);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Use_DocsRoot_With_Equals_Syntax()
    {
        var docsUrl = AppSurfaceDocsPreviewUrlResolver.ResolveDocsUrl(
            "http://127.0.0.1:61252",
            [
                "--AppSurfaceDocs:Routing:RouteRootPath",
                "/reference",
                "--AppSurfaceDocs:Routing:DocsRootPath=/reference/current"
            ]);

        Assert.Equal("http://127.0.0.1:61252/reference/current", docsUrl.AbsoluteUri);
    }

    [Fact]
    public async Task AppSurfaceDocsPreviewUrlResolver_Should_Not_Default_When_Appsettings_Configures_Endpoint()
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-repo-");
        await File.WriteAllTextAsync(
            Path.Join(repository.Path, "appsettings.Development.json"),
            """
            {
              "urls": "http://127.0.0.1:61240"
            }
            """);

        var defaultUrl = AppSurfaceDocsPreviewUrlResolver.ResolveDefaultPreviewUrl(
            ["--environment", "Development"],
            repository.Path);

        Assert.Null(defaultUrl);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Use_Forwarded_Repository_Root()
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-repo-");
        using var fallback = TempDirectory.Create("appsurface-docs-preview-fallback-");

        var repositoryRoot = AppSurfaceDocsPreviewUrlResolver.ResolveRepositoryRoot(
            ["--AppSurfaceDocs:Source:RepositoryRoot", repository.Path],
            fallback.Path);

        Assert.Equal(repository.Path, repositoryRoot);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Fallback_When_Repository_Root_Is_Not_Forwarded()
    {
        using var fallback = TempDirectory.Create("appsurface-docs-preview-fallback-");

        var repositoryRoot = AppSurfaceDocsPreviewUrlResolver.ResolveRepositoryRoot(
            ["--environment", "Development"],
            fallback.Path);

        Assert.Equal(fallback.Path, repositoryRoot);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Default_To_Deterministic_Development_Url()
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-repo-");

        var defaultUrl = AppSurfaceDocsPreviewUrlResolver.ResolveDefaultPreviewUrl(
            ["--environment", "Development"],
            repository.Path);

        Assert.StartsWith("http://localhost:", defaultUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Not_Default_For_Production()
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-repo-");

        var defaultUrl = AppSurfaceDocsPreviewUrlResolver.ResolveDefaultPreviewUrl(
            ["--environment", "Production"],
            repository.Path);

        Assert.Null(defaultUrl);
    }

    [Theory]
    [InlineData("--port", "61242")]
    [InlineData("--port=61242", null)]
    [InlineData("--urls", "http://127.0.0.1:61242")]
    [InlineData("--urls=http://127.0.0.1:61242", null)]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Not_Default_When_Endpoint_Argument_Is_Configured(
        string firstArg,
        string? secondArg)
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-repo-");
        var args = secondArg is null
            ? new[] { "--environment", "Development", firstArg }
            : ["--environment", "Development", firstArg, secondArg];

        var defaultUrl = AppSurfaceDocsPreviewUrlResolver.ResolveDefaultPreviewUrl(args, repository.Path);

        Assert.Null(defaultUrl);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Not_Default_When_Endpoint_Environment_Is_Configured()
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-repo-");
        using var urlsScope = new EnvironmentVariableScope("ASPNETCORE_URLS", "http://127.0.0.1:61243");

        var defaultUrl = AppSurfaceDocsPreviewUrlResolver.ResolveDefaultPreviewUrl(
            ["--environment", "Development"],
            repository.Path);

        Assert.Null(defaultUrl);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Not_Default_When_CommandLine_Configures_Kestrel_Endpoint()
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-repo-");

        var defaultUrl = AppSurfaceDocsPreviewUrlResolver.ResolveDefaultPreviewUrl(
            [
                "--environment",
                "Development",
                "--Kestrel:Endpoints:Http:Url",
                "http://127.0.0.1:61244"
            ],
            repository.Path);

        Assert.Null(defaultUrl);
    }

    [Theory]
    [InlineData("--environment=Development")]
    [InlineData("--environment", "--Some:Setting", "value")]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Ignore_Incomplete_Environment_Probe_Arguments(params string[] args)
    {
        using var repository = TempDirectory.Create("appsurface-docs-preview-repo-");
        using var environmentScope = new EnvironmentVariableScope("ASPNETCORE_ENVIRONMENT", "Development");

        var defaultUrl = AppSurfaceDocsPreviewUrlResolver.ResolveDefaultPreviewUrl(args, repository.Path);

        Assert.StartsWith("http://localhost:", defaultUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Throw_When_No_Addresses_Are_Published()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => AppSurfaceDocsPreviewUrlResolver.ResolveBoundBaseUrl(Array.Empty<string>()));

        Assert.Contains("No addresses were published", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AppSurfaceDocsPreviewUrlResolver_Should_Throw_When_No_Valid_Addresses_Are_Published()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => AppSurfaceDocsPreviewUrlResolver.ResolveBoundBaseUrl(["not-a-url"]));

        Assert.Contains("did not publish a valid listening URL", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessExportRunner_Should_Not_Translate_Exporter_Cancellation_To_Startup_Timeout()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        var exporter = new CancelingStaticExporter();
        var runner = new AppSurfaceDocsInProcessExportRunner(
            NullLogger<AppSurfaceDocsInProcessExportRunner>.Instance,
            exporter);
        var hostArgs = new AppSurfaceDocsHostArgs(
            repository.Path,
            [
                "--AppSurfaceDocs:Source:RepositoryRoot",
                repository.Path,
                "--environment",
                "Production"
            ],
            TimeSpan.FromSeconds(30),
            "Production");
        var exportArgs = new AppSurfaceDocsExportArgs(
            hostArgs,
            output.Path,
            SeedRoutesPath: null,
            InitialSeedRoutes: ["/"],
            ExportMode.Cdn,
            ExportRedirectStrategy.Html,
            "http://127.0.0.1:0");

        var ex = await Assert.ThrowsAsync<OperationCanceledException>(
            () => runner.ExportAsync(exportArgs, CancellationToken.None));

        Assert.Equal("Export canceled after startup.", ex.Message);
        Assert.NotNull(exporter.Context);
    }

    [Fact]
    public async Task AppSurfaceDocsInProcessExportRunner_Should_Timeout_When_Host_Build_Does_Not_Complete()
    {
        using var repository = TempDirectory.Create("appsurface-docs-export-repo-");
        using var output = TempDirectory.Create("appsurface-docs-export-output-");
        var exporter = new CapturingStaticExporter();
        var hostStarter = new ControllableExportHostStarter();
        var runner = new AppSurfaceDocsInProcessExportRunner(
            NullLogger<AppSurfaceDocsInProcessExportRunner>.Instance,
            exporter,
            hostStarter);
        var hostArgs = new AppSurfaceDocsHostArgs(
            repository.Path,
            [
                "--AppSurfaceDocs:Source:RepositoryRoot",
                repository.Path,
                "--environment",
                "Production"
            ],
            TimeSpan.FromMilliseconds(50),
            "Production");
        var exportArgs = new AppSurfaceDocsExportArgs(
            hostArgs,
            output.Path,
            SeedRoutesPath: null,
            InitialSeedRoutes: ["/"],
            ExportMode.Cdn,
            ExportRedirectStrategy.Html,
            "http://127.0.0.1:0");

        var exportTask = runner.ExportAsync(exportArgs, CancellationToken.None);
        await hostStarter.Started.WaitAsync(TimeSpan.FromSeconds(1));

        try
        {
            var completedTask = await Task.WhenAny(exportTask, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.Same(exportTask, completedTask);
            var ex = await Assert.ThrowsAsync<TimeoutException>(() => exportTask);

            Assert.Contains("AppSurface Docs export host did not start within 0.05 seconds.", ex.Message, StringComparison.Ordinal);
            Assert.True(hostStarter.StartupToken.IsCancellationRequested);
            Assert.Null(exporter.Context);

            var lateHost = new TrackingHost();
            hostStarter.Complete(lateHost);

            await lateHost.Disposed.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.True(lateHost.StopCalled);
        }
        finally
        {
            hostStarter.Complete(new TrackingHost());
        }
    }

    [Fact]
    public void PushConfigureOptionsOverrideForTests_Should_Throw_When_ConfigureOptions_IsNull()
    {
        Assert.Throws<ArgumentNullException>(() => ProgramEntryPoint.PushConfigureOptionsOverrideForTests(null!));
    }

    [Fact]
    public async Task ProgramEntryPoint_Should_Apply_Direct_And_Test_ConfigureOptions_InOrder()
    {
        var calls = new List<string>();
        using var overrideScope = ProgramEntryPoint.PushConfigureOptionsOverrideForTests(
            _ => calls.Add("override"));

        await ProgramEntryPoint.RunAsync(
            ["--help"],
            _ => calls.Add("direct"));

        Assert.Equal(["direct", "override"], calls);
    }

    [Fact]
    public void AppSurfaceCliModule_NoOpHooks_DoNotThrow()
    {
        var module = new AppSurfaceCliModule();
        var context = new StartupContext([], module);
        var services = new ServiceCollection();
        var builder = Host.CreateDefaultBuilder();
        var dependencies = new ModuleDependencyBuilder();

        module.ConfigureServices(context, services);
        module.ConfigureHostBeforeServices(context, builder);
        module.ConfigureHostAfterServices(context, builder);
        module.RegisterDependentModules(dependencies);
    }

    [Fact]
    public async Task EntryPoint_ShouldRunTheNoEvidenceEvidenceHostJourneyAndReportCoveragePrerequisites()
    {
        using var directory = TestDirectory.Create();
        var evidenceRoot = Path.Join(directory.Path, "evidence");
        var outputDirectory = Path.Join(directory.Path, "output");
        var init = await InvokeEntryPointAsync(["evidence", "init", "--root", evidenceRoot]);
        var duplicateInit = await InvokeEntryPointAsync(["evidence", "init", "--root", evidenceRoot]);

        Assert.Equal(0, init.ExitCode);
        Assert.Contains("Evidence starter created", init.AllText, StringComparison.Ordinal);
        Assert.Equal(1, duplicateInit.ExitCode);
        Assert.Contains("ASEVD202", duplicateInit.AllText, StringComparison.Ordinal);

        var policyPath = Path.Join(evidenceRoot, "evidence.policy.json");
        var doctor = await InvokeEntryPointAsync(["evidence", "doctor", "--policy", policyPath, "--path", "docs/README.md"]);
        var explain = await InvokeEntryPointAsync(["evidence", "explain", "--policy", policyPath, "--path", "docs/README.md", "--output", outputDirectory]);
        var run = await InvokeEntryPointAsync(["evidence", "run", "--policy", policyPath, "--path", "docs/README.md", "--output", outputDirectory]);
        var verify = await InvokeEntryPointAsync(["evidence", "verify", Path.Join(outputDirectory, "evidence-manifest.json")]);
        var missingVerify = await InvokeEntryPointAsync(["evidence", "verify"]);
        var invalidExplain = await InvokeEntryPointAsync(["evidence", "explain", "--policy", policyPath, "--path", "./src/Feature.cs"]);
        var coverageOutput = TestPathUtils.PathUnder(directory.Path, "coverage-output");
        var coverage = await InvokeEntryPointAsync(["evidence", "run", "--policy", policyPath, "--path", "src/Feature.cs", "--output", coverageOutput]);
        var incompleteManifest = TestPathUtils.PathUnder(coverageOutput, "evidence-manifest.json");
        var verifyIncomplete = await InvokeEntryPointAsync(["evidence", "verify", incompleteManifest]);
        const string provenanceNotice = "Check manifest provenance and gate requirements separately.";

        Assert.Equal(0, doctor.ExitCode);
        Assert.Contains("Evidence doctor: ready_with_external_prerequisites", doctor.AllText, StringComparison.Ordinal);
        Assert.Contains("unverified trusted-envelope", doctor.AllText, StringComparison.Ordinal);
        Assert.Equal(0, explain.ExitCode);
        Assert.Contains("Evidence plan: no-evidence", explain.AllText, StringComparison.Ordinal);
        Assert.Equal(0, run.ExitCode);
        Assert.StartsWith($"Evidence result: NoEvidenceRequired{Environment.NewLine}", run.Stdout, StringComparison.Ordinal);
        Assert.Contains(provenanceNotice, run.Stdout, StringComparison.Ordinal);
        Assert.Equal(0, verify.ExitCode);
        Assert.StartsWith(
            $"Evidence manifest verified: NoEvidenceRequired (PullRequestGate){Environment.NewLine}{provenanceNotice}{Environment.NewLine}",
            verify.Stdout,
            StringComparison.Ordinal);
        Assert.Equal(1, missingVerify.ExitCode);
        Assert.Contains("ASEVD212", missingVerify.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain(provenanceNotice, missingVerify.Stdout, StringComparison.Ordinal);
        Assert.Equal(1, invalidExplain.ExitCode);
        Assert.Contains("ASEVD120", invalidExplain.AllText, StringComparison.Ordinal);
        Assert.Equal(1, coverage.ExitCode);
        Assert.Contains($"Evidence result: None{Environment.NewLine}", coverage.Stdout, StringComparison.Ordinal);
        Assert.Contains(provenanceNotice, coverage.Stdout, StringComparison.Ordinal);
        Assert.Contains(
            "requires --solution",
            await File.ReadAllTextAsync(incompleteManifest),
            StringComparison.Ordinal);
        Assert.Equal(0, verifyIncomplete.ExitCode);
        Assert.StartsWith(
            $"Evidence manifest verified: None (None){Environment.NewLine}{provenanceNotice}{Environment.NewLine}",
            verifyIncomplete.Stdout,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_ShouldExplainWhyEvidenceRunCannotInferConsumerCapabilities()
    {
        using var directory = TestDirectory.Create();
        var evidenceRoot = Path.Join(directory.Path, "evidence");
        var outputDirectory = Path.Join(directory.Path, "output");
        var init = await InvokeEntryPointAsync(["evidence", "init", "--root", evidenceRoot]);
        Assert.Equal(0, init.ExitCode);

        var starterPolicyPath = Path.Join(evidenceRoot, "evidence.policy.json");
        var starterPolicy = EvidenceCanonicalJson.Deserialize<EvidencePolicy>(await File.ReadAllBytesAsync(starterPolicyPath));
        var coverageProfile = Assert.Single(starterPolicy.Profiles, profile => profile.Id == "targeted-coverage");
        var coverageProducer = Assert.Single(coverageProfile.Producers);

        var noEvidenceProfile = Assert.Single(starterPolicy.Profiles, profile => profile.Id == "no-evidence");

        async Task<CapturedCliRun> RunWithPolicyAsync(string name, EvidenceProfile profile, bool includeDiff = false)
        {
            var policyPath = Path.Join(evidenceRoot, $"{name}.policy.json");
            var runOutput = Path.Join(outputDirectory, name);
            await File.WriteAllBytesAsync(policyPath, EvidenceCanonicalJson.Serialize(starterPolicy with { Profiles = [noEvidenceProfile, profile] }));
            var arguments = new List<string> { "evidence", "run", "--policy", policyPath, "--path", "src/Feature.cs", "--output", runOutput, "--solution", Path.Join(directory.Path, "unused.slnx") };

            if (includeDiff)
            {
                var diffPath = Path.Join(directory.Path, $"{name}.diff");
                await File.WriteAllTextAsync(diffPath, "--- a/src/Feature.cs\n+++ b/src/Feature.cs\n");
                arguments.AddRange(["--diff-file", diffPath]);
            }

            return await InvokeEntryPointAsync([.. arguments]);
        }

        var resourceProfile = coverageProfile with
        {
            Resources = [new EvidenceResourceDeclaration("postgres", "aspire_health", 30, [])],
        };
        var resourceRun = await RunWithPolicyAsync("resource", resourceProfile);

        var browserProfile = coverageProfile with
        {
            Producers = [coverageProducer with { Kind = "browser-e2e" }],
        };
        var browserRun = await RunWithPolicyAsync("browser", browserProfile);

        var noGateProfile = coverageProfile with
        {
            Producers = [coverageProducer with { CoverageGate = null }],
        };
        var noGateRun = await RunWithPolicyAsync("no-gate", noGateProfile);
        var missingDiffRun = await RunWithPolicyAsync("missing-diff", coverageProfile);

        Assert.Equal(1, resourceRun.ExitCode);
        Assert.Equal(1, browserRun.ExitCode);
        Assert.Equal(1, noGateRun.ExitCode);
        Assert.Equal(1, missingDiffRun.ExitCode);
        Assert.Contains(
            "consumer-owned resources",
            await File.ReadAllTextAsync(Path.Join(outputDirectory, "resource", "evidence-manifest.json")),
            StringComparison.Ordinal);
        Assert.Contains(
            "requires an explicit consumer EvidenceHost",
            await File.ReadAllTextAsync(Path.Join(outputDirectory, "browser", "evidence-manifest.json")),
            StringComparison.Ordinal);
        Assert.Contains(
            "explicit coverageGate requirements",
            await File.ReadAllTextAsync(Path.Join(outputDirectory, "no-gate", "evidence-manifest.json")),
            StringComparison.Ordinal);
        Assert.Contains(
            "requires --diff-file",
            await File.ReadAllTextAsync(Path.Join(outputDirectory, "missing-diff", "evidence-manifest.json")),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvidenceCommands_ShouldExposeSuccessAndRecoverySemanticsWithoutEntrypointInfrastructure()
    {
        using var directory = TempDirectory.Create("appsurface-evidence-command-");
        var policyPath = Path.Join(directory.Path, "evidence.policy.json");
        await File.WriteAllBytesAsync(policyPath, EvidenceCanonicalJson.Serialize(CreateCoverageEvidencePolicy(EvidenceProfileScope.Release)));
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner());
        using var console = new FakeInMemoryConsole();
        using var githubActions = new EnvironmentVariableScope("GITHUB_ACTIONS", null);

        await new EvidenceCommand().ExecuteAsync(console);
        var doctor = new EvidenceDoctorCommand(workflow)
        {
            PolicyPath = policyPath,
            Paths = ["src/Feature.cs"],
        };
        using var doctorConsole = new FakeInMemoryConsole();
        await doctor.ExecuteAsync(doctorConsole);

        var doctorOutput = doctorConsole.ReadOutputString();
        Assert.Contains("Evidence doctor: ready_with_external_prerequisites", doctorOutput, StringComparison.Ordinal);
        Assert.Contains("unverified trusted-envelope", doctorOutput, StringComparison.Ordinal);
        const string releaseEvidenceGuide =
            "https://github.com/forge-trust/AppSurface/blob/main/guides/evidencehost-cookbook.md#release-evidence";
        Assert.Contains(doctorOutput.Split('\n'), line =>
            line.TrimStart().StartsWith("Next:", StringComparison.Ordinal)
            && line.Contains(releaseEvidenceGuide, StringComparison.Ordinal));

        var missingDoctor = new EvidenceDoctorCommand(workflow)
        {
            PolicyPath = Path.Join(directory.Path, "missing.policy.json"),
            Paths = ["src/Feature.cs"],
        };
        var missingDoctorException = await Assert.ThrowsAsync<CommandException>(() => missingDoctor.ExecuteAsync(console).AsTask());

        var coverageProfile = CreateCoverageEvidencePolicy(EvidenceProfileScope.Targeted).Profiles[0];
        var ambiguousPolicyPath = Path.Join(directory.Path, "ambiguous.policy.json");
        await File.WriteAllBytesAsync(
            ambiguousPolicyPath,
            EvidenceCanonicalJson.Serialize(new EvidencePolicy(
                "ambiguous",
                "1",
                "coverage",
                [coverageProfile, new EvidenceProfile("no-evidence", EvidenceProfileScope.Targeted, [], [], [])],
                [
                    new EvidencePolicyRule("coverage", "src/*", "coverage"),
                    new EvidencePolicyRule("none", "src/*", "no-evidence"),
                ])));
        var ambiguousDoctor = new EvidenceDoctorCommand(workflow)
        {
            PolicyPath = ambiguousPolicyPath,
            Paths = ["src/Feature.cs"],
        };
        var ambiguousDoctorException = await Assert.ThrowsAsync<CommandException>(() => ambiguousDoctor.ExecuteAsync(console).AsTask());
        var ambiguousRun = new EvidenceRunCommand(workflow, CreateCoverageEvidenceProducer())
        {
            PolicyPath = ambiguousPolicyPath,
            Paths = ["src/Feature.cs"],
        };
        var ambiguousRunException = await Assert.ThrowsAsync<CommandException>(() => ambiguousRun.ExecuteAsync(console).AsTask());

        var explain = new EvidenceExplainCommand(workflow)
        {
            PolicyPath = Path.Join(directory.Path, "missing.policy.json"),
            Paths = ["src/Feature.cs"],
        };
        var explainException = await Assert.ThrowsAsync<CommandException>(() => explain.ExecuteAsync(console).AsTask());

        var run = new EvidenceRunCommand(workflow, CreateCoverageEvidenceProducer())
        {
            PolicyPath = Path.Join(directory.Path, "missing.policy.json"),
            Paths = ["src/Feature.cs"],
        };
        var runException = await Assert.ThrowsAsync<CommandException>(() => run.ExecuteAsync(console).AsTask());

        var verify = new EvidenceVerifyCommand(workflow)
        {
            ManifestPath = Path.Join(directory.Path, "missing-manifest.json"),
        };
        var verifyException = await Assert.ThrowsAsync<CommandException>(() => verify.ExecuteAsync(console).AsTask());

        Assert.Contains("Use 'appsurface evidence init", console.ReadOutputString(), StringComparison.Ordinal);
        Assert.Contains("ASEVD204", missingDoctorException.Message, StringComparison.Ordinal);
        Assert.Contains("ASEVD117", ambiguousDoctorException.Message, StringComparison.Ordinal);
        Assert.Contains("ASEVD117", ambiguousRunException.Message, StringComparison.Ordinal);
        Assert.Contains("ASEVD204", explainException.Message, StringComparison.Ordinal);
        Assert.Contains("ASEVD204", runException.Message, StringComparison.Ordinal);
        Assert.Contains("ASEVD208", verifyException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvidenceRunCommand_ShouldDelegateToTheExistingCoverageWorkflowAndCloseTheDeclaredObligation()
    {
        using var directory = TempDirectory.Create("appsurface-evidence-coverage-");
        var policyPath = Path.Join(directory.Path, "evidence.policy.json");
        var solutionPath = Path.Join(directory.Path, "sample.slnx");
        var projectPath = Path.Join(directory.Path, "tests", "Sample.Tests", "Sample.Tests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
        await File.WriteAllTextAsync(solutionPath, "{}");
        await File.WriteAllTextAsync(projectPath, "<Project />");
        await File.WriteAllBytesAsync(policyPath, EvidenceCanonicalJson.Serialize(CreateCoverageEvidencePolicy(EvidenceProfileScope.Targeted)));
        using var currentDirectory = PushCurrentDirectoryForEvidenceTests(directory.Path);
        using var console = new FakeInMemoryConsole();
        var outputDirectory = Path.Join(directory.Path, "evidence-output");
        var githubSummaryPath = Path.Join(directory.Path, "github-step-summary.md");
        using var githubSummary = new EnvironmentVariableScope("GITHUB_STEP_SUMMARY", githubSummaryPath);
        var command = new EvidenceRunCommand(new EvidenceCliWorkflow(new EvidencePlanner()), CreateCoverageEvidenceProducer())
        {
            PolicyPath = policyPath,
            Paths = ["src/Feature.cs"],
            OutputDirectory = outputDirectory,
            SolutionPath = solutionPath,
        };

        await command.ExecuteAsync(console);

        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(await File.ReadAllBytesAsync(Path.Join(outputDirectory, "evidence-manifest.json")));
        Assert.Equal(EvidenceClaimKind.TargetedComplete, manifest.ClaimKind);
        Assert.Equal(EvidenceExecutionVerdict.Passed, manifest.ExecutionVerdict);
        Assert.Equal(["coverage"], manifest.ClosedObligationIds);
        Assert.Contains("Coverage gate passed", Assert.Single(manifest.ProducerResults).Diagnostic, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Join(outputDirectory, "coverage", "coverage-gate.md")));
        Assert.Contains("## AppSurface Evidence", await File.ReadAllTextAsync(githubSummaryPath), StringComparison.Ordinal);

        var failedCoverage = new EvidenceRunCommand(new EvidenceCliWorkflow(new EvidencePlanner()), CreateCoverageEvidenceProducer(testFails: true))
        {
            PolicyPath = policyPath,
            Paths = ["src/Feature.cs"],
            OutputDirectory = Path.Join(directory.Path, "failed-coverage-output"),
            SolutionPath = solutionPath,
        };
        var failedCoverageException = await Assert.ThrowsAsync<CommandException>(() => failedCoverage.ExecuteAsync(console).AsTask());
        Assert.Contains("ASEVD211", failedCoverageException.Message, StringComparison.Ordinal);

        var crashedCoverage = new EvidenceRunCommand(new EvidenceCliWorkflow(new EvidencePlanner()), CreateCoverageEvidenceProducer(failProcess: true))
        {
            PolicyPath = policyPath,
            Paths = ["src/Feature.cs"],
            OutputDirectory = Path.Join(directory.Path, "crashed-coverage-output"),
            SolutionPath = solutionPath,
        };
        var crashedCoverageException = await Assert.ThrowsAsync<CommandException>(() => crashedCoverage.ExecuteAsync(console).AsTask());
        Assert.Contains("ASEVD211", crashedCoverageException.Message, StringComparison.Ordinal);

        var failedGateOutput = Path.Join(directory.Path, "failed-gate-output");
        var failedGate = new EvidenceRunCommand(new EvidenceCliWorkflow(new EvidencePlanner()), CreateCoverageEvidenceProducer(coveragePasses: false))
        {
            PolicyPath = policyPath,
            Paths = ["src/Feature.cs"],
            OutputDirectory = failedGateOutput,
            SolutionPath = solutionPath,
        };
        var failedGateException = await Assert.ThrowsAsync<CommandException>(() => failedGate.ExecuteAsync(console).AsTask());
        var failedGateManifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(
            await File.ReadAllBytesAsync(Path.Join(failedGateOutput, "evidence-manifest.json")));

        Assert.Contains("ASEVD211", failedGateException.Message, StringComparison.Ordinal);
        Assert.Equal(EvidenceExecutionVerdict.Incomplete, failedGateManifest.ExecutionVerdict);
        Assert.Equal(EvidenceClaimKind.None, failedGateManifest.ClaimKind);
        Assert.Contains("Coverage gate did not meet its declared threshold", Assert.Single(failedGateManifest.ProducerResults).Diagnostic, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Join(failedGateOutput, "coverage", "coverage-gate.md")));

        var timedOutPolicyPath = Path.Join(directory.Path, "timed-out.policy.json");
        await File.WriteAllBytesAsync(
            timedOutPolicyPath,
            EvidenceCanonicalJson.Serialize(CreateCoverageEvidencePolicy(EvidenceProfileScope.Targeted, timeoutSeconds: 1)));
        var timedOutOutput = Path.Join(directory.Path, "timed-out-output");
        var timedOutCoverage = new EvidenceRunCommand(new EvidenceCliWorkflow(new EvidencePlanner()), CreateCoverageEvidenceProducer(cancels: true))
        {
            PolicyPath = timedOutPolicyPath,
            Paths = ["src/Feature.cs"],
            OutputDirectory = timedOutOutput,
            SolutionPath = solutionPath,
        };
        var timedOutCoverageException = await Assert.ThrowsAsync<CommandException>(() => timedOutCoverage.ExecuteAsync(console).AsTask());
        var timedOutManifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(
            await File.ReadAllBytesAsync(Path.Join(timedOutOutput, "evidence-manifest.json")));

        Assert.Contains("ASEVD211", timedOutCoverageException.Message, StringComparison.Ordinal);
        Assert.Equal(EvidenceProducerOutcome.TimedOut, Assert.Single(timedOutManifest.ProducerResults).Outcome);
        Assert.Contains("exceeded its bounded execution window", Assert.Single(timedOutManifest.ProducerResults).Diagnostic, StringComparison.Ordinal);
    }

    private static EvidencePolicy CreateCoverageEvidencePolicy(EvidenceProfileScope scope, int timeoutSeconds = 60) => new(
        "evidence-command-test",
        "1",
        "coverage",
        [
            new EvidenceProfile(
                "coverage",
                scope,
                [],
                [
                    new EvidenceProducerDeclaration(
                        "coverage",
                        "coverage",
                        "1.0.0",
                        [],
                        ["coverage/assertion@1"],
                        [],
                        timeoutSeconds,
                        new EvidenceCoverageGateRequirements(95, 85, PatchLineMode: "measurable", TolerancePercent: 0)),
                ],
                [new EvidenceObligation("coverage", "behavior", "Coverage evidence is required.", ["coverage"], "coverage/assertion@1")]),
        ],
        []);

    private static CoverageRunWorkflow CreateCoverageWorkflow(bool testFails = false, bool failProcess = false, bool coveragePasses = true, bool cancels = false) => new(
        new EvidenceCoverageProcessRunner(testFails, failProcess, cancels),
        new EvidenceCoverageReportGenerator(coveragePasses),
        TimeProvider.System);

    private static CoverageEvidenceProducer CreateCoverageEvidenceProducer(
        bool testFails = false,
        bool failProcess = false,
        bool coveragePasses = true,
        bool cancels = false) => new(
        new CoverageEvidenceExecutionWorkflow(CreateCoverageWorkflow(testFails, failProcess, coveragePasses, cancels)));

    private static IDisposable PushCurrentDirectoryForEvidenceTests(string path)
    {
        var previous = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(path);
        return new DelegateDisposable(() => Directory.SetCurrentDirectory(previous));
    }

    private static async Task<string> WriteDocsProjectAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var projectPath = TestPathUtils.PathUnder(directory, "Site.csproj");
        await File.WriteAllTextAsync(projectPath, "<Project />");
        return projectPath;
    }

    private static async Task<CapturedCliRun> InvokeEntryPointAsync(
        string[] args,
        Action<ConsoleOptions>? configureOptions = null)
    {
        var console = new FakeInMemoryConsole();
        var loggerProvider = new InMemoryLoggerProvider();
        var originalExitCode = Environment.ExitCode;
        var originalStdout = System.Console.Out;
        var originalStderr = System.Console.Error;
        using var rawStdoutWriter = new StringWriter();
        using var rawStderrWriter = new StringWriter();
        using var overrideScope = ProgramEntryPoint.PushConfigureOptionsOverrideForTests(
            options =>
            {
                AddCaptureServices(options, console, loggerProvider);
                configureOptions?.Invoke(options);
            });

        try
        {
            Environment.ExitCode = 0;
            System.Console.SetOut(rawStdoutWriter);
            System.Console.SetError(rawStderrWriter);
            await ProgramEntryPoint.RunAsync(
                args,
                options =>
                {
                    AddCaptureServices(options, console, loggerProvider);
                    configureOptions?.Invoke(options);
                });

            return new CapturedCliRun(
                rawStdoutWriter.ToString(),
                rawStderrWriter.ToString(),
                console.ReadOutputString(),
                console.ReadErrorString(),
                loggerProvider.GetMessages(),
                Environment.ExitCode);
        }
        finally
        {
            System.Console.SetOut(originalStdout);
            System.Console.SetError(originalStderr);
            Environment.ExitCode = originalExitCode;
        }
    }

    private static async Task<CapturedCliRun> InvokeProgramEntryPointAsync(
        string[] args,
        Action<ConsoleOptions>? configureOptions = null,
        string? standardInput = null)
    {
        var console = new FakeInMemoryConsole();
        if (standardInput != null)
        {
            console.WriteInput(standardInput);
        }

        var loggerProvider = new InMemoryLoggerProvider();
        var originalExitCode = Environment.ExitCode;

        try
        {
            Environment.ExitCode = 0;
            await ProgramEntryPoint.RunAsync(
                args,
                options =>
                {
                    AddCaptureServices(options, console, loggerProvider);
                    configureOptions?.Invoke(options);
                });

            return new CapturedCliRun(
                string.Empty,
                string.Empty,
                console.ReadOutputString(),
                console.ReadErrorString(),
                loggerProvider.GetMessages(),
                Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = originalExitCode;
        }
    }

    private static void AddCaptureServices(
        ConsoleOptions options,
        FakeInMemoryConsole console,
        InMemoryLoggerProvider loggerProvider)
    {
        options.CustomRegistrations.Add(services =>
        {
            services.AddSingleton<IConsole>(console);
            services.AddSingleton<ILoggerProvider>(loggerProvider);
        });
    }

    private static void RegisterRunner(ConsoleOptions options, CapturingAppSurfaceDocsHostRunner runner)
    {
        options.CustomRegistrations.Add(services => services.AddSingleton<IAppSurfaceDocsHostRunner>(runner));
    }

    private static void RegisterGoogleTransferClient(ConsoleOptions options, FakeGoogleSecretTransferClient client)
    {
        options.CustomRegistrations.Add(services => services.AddSingleton<IAppSurfaceGoogleSecretTransferClient>(client));
    }

    private static void RegisterSecretPromotionWorkflow(
        ConsoleOptions options,
        SecretPromotionWorkflow workflow,
        LocalSecretsTransferCoordinator? coordinator = null)
    {
        if (coordinator is not null)
        {
            RegisterLocalTransferCoordinator(options, coordinator);
        }

        options.CustomRegistrations.Add(services => services.AddSingleton(workflow));
    }

    private static void RegisterLocalTransferCoordinator(ConsoleOptions options, LocalSecretsTransferCoordinator coordinator)
    {
        options.CustomRegistrations.Add(services => services.AddSingleton(coordinator));
    }

    private static void RegisterCanaryPollHttpClient(ConsoleOptions options, ICanaryPollHttpClient client)
    {
        options.CustomRegistrations.Add(services => services.AddSingleton(client));
    }

    private static void RegisterRunner(ConsoleOptions options, CapturingAppSurfaceDocsExportRunner runner)
    {
        options.CustomRegistrations.Add(services => services.AddSingleton<IAppSurfaceDocsExportRunner>(runner));
    }

    private static void RegisterRunner(ConsoleOptions options, CapturingAppSurfaceDocsHealthVerifyRunner runner)
    {
        options.CustomRegistrations.Add(services => services.AddSingleton<IAppSurfaceDocsHealthVerifyRunner>(runner));
    }

    private static void AssertForwardedValue(IReadOnlyList<string> args, string key, string expectedValue)
    {
        var index = Array.IndexOf(args.ToArray(), key);
        Assert.True(index >= 0, $"Expected forwarded argument '{key}' to be present.");
        Assert.True(index + 1 < args.Count, $"Expected forwarded argument '{key}' to have a value.");
        Assert.Equal(expectedValue, args[index + 1]);
    }

    private static AppSurfaceDocsHealthVerificationResult CreateHealthVerifyResult(bool ok, bool includeWarning = false)
    {
        return new AppSurfaceDocsHealthVerificationResult(
            new AppSurfaceDocsHarvestHealthResponse
            {
                Status = ok ? nameof(DocHarvestHealthStatus.Healthy) : nameof(DocHarvestHealthStatus.Degraded),
                Verification = new AppSurfaceDocsHarvestHealthVerification
                {
                    Ok = ok,
                    HttpStatusCode = ok ? 200 : 503
                },
                Diagnostics = ok
                    ? includeWarning
                        ?
                        [
                            new AppSurfaceDocsHarvestDiagnosticResponse
                            {
                                Code = DocHarvestDiagnosticCodes.JavaScriptEventDocletDispatchMissing,
                                Severity = nameof(DocHarvestDiagnosticSeverity.Warning),
                                HarvesterType = nameof(JavaScriptDocHarvester),
                                Problem = "Public JavaScript event doclet 'razorwire:missing-dispatch' has no matching literal CustomEvent dispatch.",
                                Cause = "Verifier inputs include doclet evidence at src/public-api.js:1 but no direct dispatch evidence.",
                                Fix = "Add a matching literal CustomEvent dispatch to the verified JavaScript inputs."
                            }
                        ]
                        : []
                    :
                    [
                        new AppSurfaceDocsHarvestDiagnosticResponse
                        {
                            Code = DocHarvestDiagnosticCodes.JavaScriptIncompletePublicEventDoclet,
                            Severity = nameof(DocHarvestDiagnosticSeverity.Error),
                            HarvesterType = nameof(JavaScriptDocHarvester),
                            Problem = "JavaScript Event 'razorwire:missing' is missing public contract fields.",
                            Cause = "The item will render, but readers may not know enough about the public browser contract to consume it confidently.",
                            Fix = "Add @target, @firesWhen, @property detail.* or @detail none to the public JavaScript doclet."
                        }
                    ]
            },
            ok ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);
    }

    private static AppSurfaceDocsHealthVerifyArgs CreateHealthVerifyArgs(string repositoryPath)
    {
        return CreateHealthVerifyArgs(repositoryPath, DefaultHealthVerifyStartupTimeout);
    }

    private static AppSurfaceDocsHealthVerifyArgs CreateHealthVerifyArgs(
        string repositoryPath,
        TimeSpan? startupTimeout)
    {
        return CreateHealthVerifyArgs(repositoryPath, startupTimeout, Environments.Production);
    }

    private static AppSurfaceDocsHealthVerifyArgs CreateHealthVerifyArgs(
        string repositoryPath,
        TimeSpan? startupTimeout,
        string? environmentName)
    {
        var hostArgs = new AppSurfaceDocsHostArgs(
            repositoryPath,
            ["--AppSurfaceDocs:Source:RepositoryRoot", repositoryPath],
            startupTimeout,
            environmentName);
        return new AppSurfaceDocsHealthVerifyArgs(
            hostArgs,
            "/docs/_health.json",
            "http://127.0.0.1:0");
    }

    private static AppSurfaceDocsExportArgs CreateExportArgs(
        string repositoryPath,
        string outputPath,
        TimeSpan? startupTimeout,
        ExportRedirectStrategy redirectStrategy = ExportRedirectStrategy.Html,
        params string[] additionalHostArgs)
    {
        var args = new List<string>
        {
            "--AppSurfaceDocs:Source:RepositoryRoot",
            repositoryPath,
            "--environment",
            "Production"
        };
        args.AddRange(additionalHostArgs);

        var hostArgs = new AppSurfaceDocsHostArgs(
            repositoryPath,
            args.ToArray(),
            startupTimeout,
            "Production");

        return new AppSurfaceDocsExportArgs(
            hostArgs,
            outputPath,
            SeedRoutesPath: null,
            InitialSeedRoutes: ["/"],
            ExportMode.Cdn,
            redirectStrategy,
            "http://127.0.0.1:0");
    }

    private static void AddDocsAggregatorServices(
        IServiceCollection services,
        string repositoryPath,
        IReadOnlyList<DocNode> docs)
    {
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment(repositoryPath));
        services.AddSingleton<IMemoryCache>(_ => new MemoryCache(new MemoryCacheOptions()));
        services.AddSingleton<IMemo, Memo>();
        services.AddSingleton<IAppSurfaceDocsHtmlSanitizer, PassthroughDocsHtmlSanitizer>();
        services.AddSingleton<IDocHarvester>(new StaticDocHarvester(docs));
        services.AddSingleton(new AppSurfaceDocsOptions
        {
            Source = new AppSurfaceDocsSourceOptions
            {
                RepositoryRoot = repositoryPath
            }
        });
        services.AddSingleton<ILogger<DocAggregator>>(NullLogger<DocAggregator>.Instance);
        services.AddSingleton<DocAggregator>();
    }

    private static async Task WaitForLogMessageAsync(InMemoryLoggerProvider loggerProvider, string expectedMessage)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(1);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (loggerProvider.GetMessages().Any(message => message.Contains(expectedMessage, StringComparison.Ordinal)))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }

        Assert.Contains(
            loggerProvider.GetMessages(),
            message => message.Contains(expectedMessage, StringComparison.Ordinal));
    }

    private static string NormalizeDirectoryForComparison(string? path)
    {
        Assert.NotNull(path);

        var normalized = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return OperatingSystem.IsMacOS() && normalized.StartsWith("/private/var/", StringComparison.Ordinal)
            ? normalized["/private".Length..]
            : normalized;
    }

    private sealed record CapturedCliRun(
        string RawStdout,
        string RawStderr,
        string Stdout,
        string Stderr,
        IReadOnlyList<string> LogMessages,
        int ExitCode)
    {
        public string AllText =>
            string.Join(
                Environment.NewLine,
                new[]
                {
                    RawStdout,
                    RawStderr,
                    Stdout,
                    Stderr,
                    string.Join(Environment.NewLine, LogMessages)
                });
    }

    private sealed class FakeGoogleSecretTransferClient : IAppSurfaceGoogleSecretTransferClient
    {
        public Dictionary<string, bool> Secrets { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, byte[]> Versions { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, GoogleSecretManagerTransferStatus> VersionProbeFailures { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, GoogleSecretManagerTransferStatus> AccessFailures { get; } = new(StringComparer.Ordinal);

        public List<string> Writes { get; } = [];

        public int ProbeSecretCalls { get; private set; }

        public int VersionProbeCalls { get; private set; }

        public int AccessCalls { get; private set; }

        public AppSurfaceGoogleSecretProbeResult ProbeSecret(string secretResourceName, TimeSpan timeout)
        {
            ProbeSecretCalls++;
            return Secrets.TryGetValue(secretResourceName, out var hasEnabledVersions)
                ? AppSurfaceGoogleSecretProbeResult.Ready(secretResourceName, hasEnabledVersions)
                : AppSurfaceGoogleSecretProbeResult.Failed(
                    GoogleSecretManagerTransferStatus.Missing,
                    secretResourceName,
                    CreateDiagnostic(GoogleSecretManagerTransferStatus.Missing));
        }

        public AppSurfaceGoogleSecretProbeResult ProbeSecretVersion(string versionResourceName, TimeSpan timeout)
        {
            VersionProbeCalls++;
            if (VersionProbeFailures.TryGetValue(versionResourceName, out var status))
            {
                return AppSurfaceGoogleSecretProbeResult.Failed(status, versionResourceName, CreateDiagnostic(status));
            }

            return Versions.ContainsKey(versionResourceName)
                    ? AppSurfaceGoogleSecretProbeResult.Ready(versionResourceName)
                    : AppSurfaceGoogleSecretProbeResult.Failed(
                        GoogleSecretManagerTransferStatus.Missing,
                        versionResourceName,
                        CreateDiagnostic(GoogleSecretManagerTransferStatus.Missing));
        }

        public AppSurfaceGoogleSecretAccessResult AccessSecretVersion(string versionResourceName, TimeSpan timeout)
        {
            AccessCalls++;
            if (AccessFailures.TryGetValue(versionResourceName, out var status))
            {
                return AppSurfaceGoogleSecretAccessResult.Failed(status, versionResourceName, CreateDiagnostic(status));
            }

            return AppSurfaceGoogleSecretAccessResult.Accessed(
                versionResourceName,
                new AppSurfaceGoogleSecretPayload(Versions[versionResourceName], versionResourceName));
        }

        public AppSurfaceGoogleSecretWriteResult AddSecretVersion(string secretResourceName, string value, TimeSpan timeout)
        {
            _ = value;
            Writes.Add(secretResourceName);
            return AppSurfaceGoogleSecretWriteResult.Written(
                secretResourceName,
                $"{secretResourceName}/versions/{Writes.Count.ToString(CultureInfo.InvariantCulture)}");
        }

        private static AppSurfaceGoogleSecretTransferDiagnostic CreateDiagnostic(GoogleSecretManagerTransferStatus status) =>
            new(
                status switch
                {
                    GoogleSecretManagerTransferStatus.AccessDenied => "google-secret-transfer-access-denied",
                    GoogleSecretManagerTransferStatus.NotEnabled => "google-secret-transfer-version-not-enabled",
                    _ => "fake-google-secret-transfer-diagnostic"
                },
                "Google Secret Manager fake transfer failed.",
                $"The fake transfer client returned {status}.",
                "Adjust the fake transfer test setup.",
                "google-secret-manager-transfer",
                false);
    }

    private sealed class CapturingAppSurfaceDocsHostRunner : IAppSurfaceDocsHostRunner
    {
        public string[]? Args { get; private set; }

        public AppSurfaceDocsHostArgs? ProjectHostArgs { get; private set; }

        public TimeSpan? StartupTimeout { get; private set; }

        public string? WorkingDirectoryDuringRun { get; private set; }

        public Exception? Exception { get; init; }

        public Task RunAsync(string[] args, TimeSpan? startupTimeout, CancellationToken cancellationToken)
        {
            Args = args;
            StartupTimeout = startupTimeout;
            WorkingDirectoryDuringRun = Directory.GetCurrentDirectory();
            if (Exception is not null)
            {
                throw Exception;
            }

            return Task.CompletedTask;
        }

        public Task RunProjectAsync(AppSurfaceDocsHostArgs args, CancellationToken cancellationToken)
        {
            ProjectHostArgs = args;
            return RunAsync(args.Args, args.StartupTimeout, cancellationToken);
        }
    }

    private sealed class CapturingAppSurfaceDocsExportRunner : IAppSurfaceDocsExportRunner
    {
        public AppSurfaceDocsExportArgs? Args { get; private set; }

        public Exception? Exception { get; init; }

        public Task ExportAsync(AppSurfaceDocsExportArgs args, CancellationToken cancellationToken)
        {
            Args = args;
            if (Exception is not null)
            {
                throw Exception;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class CapturingAppSurfaceDocsHealthVerifyRunner : IAppSurfaceDocsHealthVerifyRunner
    {
        public AppSurfaceDocsHealthVerifyArgs? Args { get; private set; }

        public AppSurfaceDocsHealthVerificationResult Result { get; init; } = CreateHealthVerifyResult(ok: true);

        public Exception? Exception { get; init; }

        public Task<AppSurfaceDocsHealthVerificationResult> VerifyAsync(
            AppSurfaceDocsHealthVerifyArgs args,
            CancellationToken cancellationToken)
        {
            Args = args;
            if (Exception is not null)
            {
                throw Exception;
            }

            return Task.FromResult(Result);
        }
    }

    private sealed class ImmediateHealthHostStarter(IHost host) : IAppSurfaceDocsHealthHostStarter
    {
        public string? EnvironmentName { get; private set; }

        public CancellationToken StartupToken { get; private set; }

        public string? WorkingDirectoryDuringStart { get; private set; }

        public Task<IHost> BuildAndStartAsync(
            AppSurfaceDocsHealthVerifyArgs args,
            string environmentName,
            CancellationToken cancellationToken)
        {
            EnvironmentName = environmentName;
            StartupToken = cancellationToken;
            WorkingDirectoryDuringStart = Directory.GetCurrentDirectory();
            return Task.FromResult(host);
        }
    }

    private sealed class CancelingHealthHostStarter : IAppSurfaceDocsHealthHostStarter
    {
        private readonly TaskCompletionSource<IHost> _hostCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken StartupToken { get; private set; }

        public Task<IHost> BuildAndStartAsync(
            AppSurfaceDocsHealthVerifyArgs args,
            string environmentName,
            CancellationToken cancellationToken)
        {
            StartupToken = cancellationToken;
            cancellationToken.Register(() => _hostCompletion.TrySetCanceled(cancellationToken));
            return _hostCompletion.Task;
        }
    }

    private sealed class ImmediatelyCanceledHealthHostStarter : IAppSurfaceDocsHealthHostStarter
    {
        public Task<IHost> BuildAndStartAsync(
            AppSurfaceDocsHealthVerifyArgs args,
            string environmentName,
            CancellationToken cancellationToken)
        {
            return Task.FromException<IHost>(new OperationCanceledException(cancellationToken));
        }
    }

    private sealed class ControllableHealthHostStarter : IAppSurfaceDocsHealthHostStarter
    {
        private readonly TaskCompletionSource<IHost> _hostCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<object?> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<object?> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task Finished => _finished.Task;

        public CancellationToken StartupToken { get; private set; }

        public Task<IHost> BuildAndStartAsync(
            AppSurfaceDocsHealthVerifyArgs args,
            string environmentName,
            CancellationToken cancellationToken)
        {
            StartupToken = cancellationToken;
            _started.TrySetResult(null);
            return _hostCompletion.Task;
        }

        public void Complete(IHost host)
        {
            _hostCompletion.TrySetResult(host);
            _finished.TrySetResult(null);
        }

        public void Fail(Exception exception)
        {
            _hostCompletion.TrySetException(exception);
            _finished.TrySetResult(null);
        }
    }

    private sealed class CapturingHealthHttpClient(AppSurfaceDocsHealthHttpResponse response) : IAppSurfaceDocsHealthHttpClient
    {
        public string? Url { get; private set; }

        public Task<AppSurfaceDocsHealthHttpResponse> GetAsync(string url, CancellationToken cancellationToken)
        {
            Url = url;
            return Task.FromResult(response);
        }
    }

    private sealed class StaticHttpMessageHandler(HttpStatusCode statusCode, string body) : HttpMessageHandler
    {
        private readonly HttpResponseMessage _response = new(statusCode)
        {
            Content = new StringContent(body)
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_response);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _response.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class AppSurfaceExportHttpMessageHandler : HttpMessageHandler
    {
        private const string RazorWireRuntimePath = "/_content/ForgeTrust.RazorWire/razorwire/razorwire.js";

        private readonly Queue<HttpResponseMessage> _okResponses;
        private readonly Queue<HttpResponseMessage> _assetResponses;
        private readonly Queue<HttpResponseMessage> _notFoundResponses;
        private readonly List<HttpResponseMessage> _responses;

        public AppSurfaceExportHttpMessageHandler(string? html = null)
        {
            _responses = Enumerable.Range(0, 8)
                .Select(_ => html is null
                    ? CreateOkResponse()
                    : new HttpResponseMessage { Content = new StringContent(html, Encoding.UTF8, "text/html") })
                .Concat(Enumerable.Range(0, 8).Select(_ => CreateAssetResponse()))
                .Concat(Enumerable.Range(0, 8).Select(_ => new HttpResponseMessage(HttpStatusCode.NotFound)))
                .ToList();
            _okResponses = new Queue<HttpResponseMessage>(
                _responses.Where(response => response.Content?.Headers.ContentType?.MediaType == "text/html"));
            _assetResponses = new Queue<HttpResponseMessage>(
                _responses.Where(response => response.Content?.Headers.ContentType?.MediaType == "text/javascript"));
            _notFoundResponses = new Queue<HttpResponseMessage>(_responses.Where(response => response.StatusCode == HttpStatusCode.NotFound));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "/";
            if (path == "/" || path == "/index")
            {
                return Task.FromResult(DequeueOrThrow(_okResponses, HttpStatusCode.OK, path));
            }

            if (path == RazorWireRuntimePath)
            {
                return Task.FromResult(DequeueOrThrow(_assetResponses, HttpStatusCode.OK, path));
            }

            return Task.FromResult(DequeueOrThrow(_notFoundResponses, HttpStatusCode.NotFound, path));
        }

        private static HttpResponseMessage DequeueOrThrow(
            Queue<HttpResponseMessage> responses,
            HttpStatusCode statusCode,
            string path)
        {
            if (responses.Count == 0)
            {
                throw new InvalidOperationException(
                    $"No queued {statusCode} response available for request path '{path}'. Increase test handler capacity.");
            }

            return responses.Dequeue();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var response in _responses)
                {
                    response.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        private static HttpResponseMessage CreateOkResponse()
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    <html>
                      <head>
                        <link rel="canonical" href="/profile">
                      </head>
                      <body>
                        <script src="/_content/ForgeTrust.RazorWire/razorwire/razorwire.js"></script>
                        <form data-rw-form="true" method="post" action="/profile/save">
                          <input type="hidden" name="__RequestVerificationToken" value="crawler-token">
                        </form>
                      </body>
                    </html>
                    """,
                    System.Text.Encoding.UTF8,
                    "text/html")
            };
        }

        private static HttpResponseMessage CreateAssetResponse()
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "window.RazorWire = window.RazorWire || {};",
                    System.Text.Encoding.UTF8,
                    "text/javascript")
            };
        }
    }

    private sealed class FixedHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class CancelingStaticExporter : IRazorWireStaticExporter
    {
        public ExportContext? Context { get; private set; }

        public Task ExportAsync(ExportContext context, CancellationToken cancellationToken)
        {
            Context = context;
            throw new OperationCanceledException("Export canceled after startup.");
        }
    }

    private sealed class CapturingStaticExporter : IRazorWireStaticExporter
    {
        public ExportContext? Context { get; private set; }

        public string? WorkingDirectoryDuringExport { get; private set; }

        public Task ExportAsync(ExportContext context, CancellationToken cancellationToken)
        {
            Context = context;
            WorkingDirectoryDuringExport = Directory.GetCurrentDirectory();
            return Task.CompletedTask;
        }
    }

    private sealed class DefaultHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            return new HttpClient();
        }
    }

    private sealed class CanonicalInspectingStaticExporter(
        string route,
        string expectedCanonicalLink,
        string forbiddenCanonicalOrigin) : IRazorWireStaticExporter
    {
        public bool Inspected { get; private set; }

        public async Task ExportAsync(ExportContext context, CancellationToken cancellationToken)
        {
            using var client = new HttpClient
            {
                BaseAddress = new Uri(context.BaseUrl)
            };

            var html = await client.GetStringAsync(route, cancellationToken);
            Assert.Contains(expectedCanonicalLink, html, StringComparison.Ordinal);
            Assert.DoesNotContain(
                $"rel=\"canonical\" href=\"http://{forbiddenCanonicalOrigin}",
                html,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                $"rel=\"canonical\" href=\"https://{forbiddenCanonicalOrigin}",
                html,
                StringComparison.Ordinal);
            Inspected = true;
        }
    }

    private sealed class CapturingBrowserLauncher(AppSurfaceDocsBrowserLaunchResult? result = null) : IAppSurfaceDocsBrowserLauncher
    {
        private readonly AppSurfaceDocsBrowserLaunchResult _result = result ?? AppSurfaceDocsBrowserLaunchResult.Success;
        private readonly TaskCompletionSource<object?> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Opened => _opened.Task;

        public Uri? Url { get; private set; }

        public Task<AppSurfaceDocsBrowserLaunchResult> TryOpenAsync(Uri url, CancellationToken cancellationToken)
        {
            Url = url;
            _opened.TrySetResult(null);
            return Task.FromResult(_result);
        }
    }

    private sealed class CapturingProjectHostLauncher(IAppSurfaceDocsProjectHostProcess process) : IAppSurfaceDocsProjectHostLauncher
    {
        public string? EnvironmentName { get; private set; }

        public string? HandoffMode { get; private set; }

        public string? InstanceName { get; private set; }

        public bool StrictHarvest { get; private set; }

        public Task<IAppSurfaceDocsProjectHostProcess> StartAsync(
            AppSurfaceDocsProjectHandoffRequest request,
            CancellationToken cancellationToken)
        {
            EnvironmentName = request.EnvironmentName;
            HandoffMode = request.HandoffMode;
            InstanceName = request.HostArgs.ProjectLaunch?.InstanceName;
            StrictHarvest = request.HostArgs.StrictHarvest;
            return Task.FromResult(process);
        }
    }

    private sealed class CapturingBrowserOpenCommandRunner(Exception? exception = null) : IAppSurfaceDocsBrowserOpenCommandRunner
    {
        public Uri? Url { get; private set; }

        public CancellationToken CancellationToken { get; private set; }

        public Task OpenAsync(Uri url, CancellationToken cancellationToken)
        {
            Url = url;
            CancellationToken = cancellationToken;

            return exception is null
                ? Task.CompletedTask
                : Task.FromException(exception);
        }
    }

    private sealed class CancelingBrowserOpenCommandRunner(CancellationTokenSource cancellationTokenSource) : IAppSurfaceDocsBrowserOpenCommandRunner
    {
        public Task OpenAsync(Uri url, CancellationToken cancellationToken)
        {
            cancellationTokenSource.Cancel();
            return Task.FromException(new OperationCanceledException(cancellationTokenSource.Token));
        }
    }

    private sealed class CapturingHarvestSummaryReader(AppSurfaceDocsHarvestSummary? summary) : IAppSurfaceDocsHarvestSummaryReader
    {
        private readonly TaskCompletionSource<object?> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Read => _read.Task;

        public Task<AppSurfaceDocsHarvestSummary?> ReadAsync(IHost host, CancellationToken cancellationToken)
        {
            _read.TrySetResult(null);
            return Task.FromResult(summary);
        }
    }

    private sealed class ThrowingHarvestSummaryReader(Exception exception) : IAppSurfaceDocsHarvestSummaryReader
    {
        private readonly TaskCompletionSource<object?> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Read => _read.Task;

        public Task<AppSurfaceDocsHarvestSummary?> ReadAsync(IHost host, CancellationToken cancellationToken)
        {
            _read.TrySetResult(null);
            return Task.FromException<AppSurfaceDocsHarvestSummary?>(exception);
        }
    }

    private sealed class StaticDocHarvester(IReadOnlyList<DocNode> docs) : IDocHarvester
    {
        public Task<IReadOnlyList<DocNode>> HarvestAsync(string rootPath, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(docs);
        }
    }

    private sealed class PassthroughDocsHtmlSanitizer : IAppSurfaceDocsHtmlSanitizer
    {
        public string Sanitize(string html)
        {
            return html;
        }
    }

    private sealed class TestWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "ForgeTrust.AppSurface.Cli.Tests";

        public string WebRootPath { get; set; } = contentRootPath;

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = contentRootPath;

        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRootPath);
    }

    private sealed class CancelingHarvestSummaryReader(CancellationTokenSource cancellationTokenSource) : IAppSurfaceDocsHarvestSummaryReader
    {
        public Task<AppSurfaceDocsHarvestSummary?> ReadAsync(IHost host, CancellationToken cancellationToken)
        {
            cancellationTokenSource.Cancel();
            return Task.FromException<AppSurfaceDocsHarvestSummary?>(
                new OperationCanceledException(cancellationTokenSource.Token));
        }
    }

    private sealed class ImmediatePreviewHostStarter(IHost host) : IAppSurfaceDocsPreviewHostStarter
    {
        public AppSurfaceDocsPreviewHostArgs? Args { get; private set; }

        public CancellationToken StartupToken { get; private set; }

        public Task<IHost> BuildAndStartAsync(AppSurfaceDocsPreviewHostArgs args, CancellationToken cancellationToken)
        {
            Args = args;
            StartupToken = cancellationToken;
            return Task.FromResult(host);
        }
    }

    private sealed class CancelingPreviewHostStarter : IAppSurfaceDocsPreviewHostStarter
    {
        public Task<IHost> BuildAndStartAsync(AppSurfaceDocsPreviewHostArgs args, CancellationToken cancellationToken)
        {
            return Task.FromException<IHost>(new OperationCanceledException(cancellationToken));
        }
    }

    private sealed class ControllablePreviewHostStarter : IAppSurfaceDocsPreviewHostStarter
    {
        private readonly TaskCompletionSource<IHost> _hostCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<object?> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public CancellationToken StartupToken { get; private set; }

        public Task<IHost> BuildAndStartAsync(AppSurfaceDocsPreviewHostArgs args, CancellationToken cancellationToken)
        {
            StartupToken = cancellationToken;
            _started.TrySetResult(null);
            return _hostCompletion.Task;
        }

        public void Complete(IHost host)
        {
            _hostCompletion.TrySetResult(host);
        }

        public void Fail(Exception exception)
        {
            _hostCompletion.TrySetException(exception);
        }
    }

    private sealed class ImmediateExportHostStarter(IHost host) : IAppSurfaceDocsExportHostStarter
    {
        public string? EnvironmentName { get; private set; }

        public CancellationToken StartupToken { get; private set; }

        public string? WorkingDirectoryDuringStart { get; private set; }

        public Task<IHost> BuildAndStartAsync(
            AppSurfaceDocsExportArgs args,
            string environmentName,
            CancellationToken cancellationToken)
        {
            EnvironmentName = environmentName;
            StartupToken = cancellationToken;
            WorkingDirectoryDuringStart = Directory.GetCurrentDirectory();
            return Task.FromResult(host);
        }
    }

    private sealed class CancelingExportHostStarter : IAppSurfaceDocsExportHostStarter
    {
        public Task<IHost> BuildAndStartAsync(
            AppSurfaceDocsExportArgs args,
            string environmentName,
            CancellationToken cancellationToken)
        {
            return Task.FromException<IHost>(new OperationCanceledException(cancellationToken));
        }
    }

    private sealed class ControllableExportHostStarter : IAppSurfaceDocsExportHostStarter
    {
        private readonly TaskCompletionSource<IHost> _hostCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<object?> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public CancellationToken StartupToken { get; private set; }

        public Task<IHost> BuildAndStartAsync(
            AppSurfaceDocsExportArgs args,
            string environmentName,
            CancellationToken cancellationToken)
        {
            StartupToken = cancellationToken;
            _started.TrySetResult(null);
            return _hostCompletion.Task;
        }

        public void Complete(IHost host)
        {
            _hostCompletion.TrySetResult(host);
        }

        public void Fail(Exception exception)
        {
            _hostCompletion.TrySetException(exception);
        }
    }

    private sealed class TrackingHost : IHost
    {
        private readonly bool _throwOnStop;
        private readonly ServiceProvider _services;
        private readonly TaskCompletionSource<object?> _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TrackingHost(
            string boundAddress = "http://127.0.0.1:51234",
            bool throwOnStop = false,
            Action<IServiceCollection>? configureServices = null)
        {
            _throwOnStop = throwOnStop;
            Lifetime = new FakeHostApplicationLifetime();
            var services = new ServiceCollection()
                .AddSingleton<IServer>(new FakeServer(boundAddress))
                .AddSingleton<IHostApplicationLifetime>(Lifetime);
            configureServices?.Invoke(services);
            _services = services.BuildServiceProvider();
        }

        public IServiceProvider Services => _services;

        public FakeHostApplicationLifetime Lifetime { get; }

        public bool StopCalled { get; private set; }

        public bool DisposeCalled { get; private set; }

        public Task Disposed => _disposed.Task;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopCalled = true;
            if (_throwOnStop)
            {
                throw new InvalidOperationException("Host stop failed.");
            }

            return Task.CompletedTask;
        }

        public void Dispose()
        {
            DisposeCalled = true;
            _services.Dispose();
            _disposed.TrySetResult(null);
        }
    }

    private sealed class FakeHostApplicationLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        public FakeHostApplicationLifetime()
        {
            _started.Cancel();
        }

        public CancellationToken ApplicationStarted => _started.Token;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => _stopped.Token;

        public void StopApplication()
        {
            _stopping.Cancel();
            _stopped.Cancel();
        }
    }

    private sealed class FakeServer : IServer
    {
        public FakeServer(string boundAddress)
        {
            var addresses = new ServerAddressesFeature();
            addresses.Addresses.Add(boundAddress);
            Features.Set<IServerAddressesFeature>(addresses);
        }

        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(
            Microsoft.AspNetCore.Hosting.Server.IHttpApplication<TContext> application,
            CancellationToken cancellationToken)
            where TContext : notnull
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    private sealed class InMemoryLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public ILogger CreateLogger(string categoryName) => new InMemoryLogger(_messages);

        public void Dispose()
        {
        }

        public IReadOnlyList<string> GetMessages() => _messages.ToArray();

        private sealed class InMemoryLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue(formatter(state, exception));
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    private sealed class CapturingSecretsCommand : SecretsCommandBase
    {
        public IAppSurfaceLocalSecretStore Store { get; } = new CapturedLocalSecretStore();

        public AppSurfaceLocalSecretsOptions? PlatformOptions { get; private set; }

        public SecretsCommandContext BuildContextForTests() => BuildContext();

        public static ValueTask WriteResultForTestsAsync(
            IConsole console,
            AppSurfaceLocalSecretResult result,
            string successVerb) =>
            WriteResultAsync(console, result, successVerb);

        public override ValueTask ExecuteAsync(IConsole console) => ValueTask.CompletedTask;

        protected override IAppSurfaceLocalSecretStore CreatePlatformStore(AppSurfaceLocalSecretsOptions options)
        {
            PlatformOptions = options;
            return Store;
        }
    }

    private sealed class TestableSecretsMigrateCommand(IAppSurfaceLocalSecretStore store) : SecretsMigrateCommand
    {
        protected override IAppSurfaceLocalSecretStore CreatePlatformStore(AppSurfaceLocalSecretsOptions options) => store;
    }

    private sealed class MigrationResultStore(AppSurfaceLocalSecretMigrationResult result) : IAppSurfaceLocalSecretStore, IAppSurfaceLocalSecretMigrationStore
    {
        public string Name => "test-migration-store";

        public AppSurfaceLocalSecretResult Get(AppSurfaceLocalSecretIdentity identity) =>
            throw new NotSupportedException();

        public AppSurfaceLocalSecretResult Set(AppSurfaceLocalSecretIdentity identity, string value) =>
            throw new NotSupportedException();

        public AppSurfaceLocalSecretResult Delete(AppSurfaceLocalSecretIdentity identity) =>
            throw new NotSupportedException();

        public AppSurfaceLocalSecretListResult List(string applicationName, string environment, string? keyPrefix) =>
            throw new NotSupportedException();

        public AppSurfaceLocalSecretResult Doctor(string applicationName, string environment, string? keyPrefix) =>
            throw new NotSupportedException();

        public AppSurfaceLocalSecretMigrationResult Migrate(string applicationName, string environment, string? keyPrefix) => result;
    }

    private static AppSurfaceLocalSecretDiagnostic CreateLocalSecretDiagnostic(string code) =>
        new(
            code,
            "Local secret posture was inspected.",
            "The local secret namespace is safe to use.",
            "No action is required.",
            "local-secrets-without-a-remote-vault");

    private sealed class CapturedLocalSecretStore : IAppSurfaceLocalSecretStore
    {
        public string Name => nameof(CapturedLocalSecretStore);

        public AppSurfaceLocalSecretResult Get(AppSurfaceLocalSecretIdentity identity) =>
            throw new NotSupportedException("This test store only captures platform-store construction.");

        public AppSurfaceLocalSecretResult Set(AppSurfaceLocalSecretIdentity identity, string value) =>
            throw new NotSupportedException("This test store only captures platform-store construction.");

        public AppSurfaceLocalSecretResult Delete(AppSurfaceLocalSecretIdentity identity) =>
            throw new NotSupportedException("This test store only captures platform-store construction.");

        public AppSurfaceLocalSecretListResult List(string applicationName, string environment, string? keyPrefix) =>
            throw new NotSupportedException("This test store only captures platform-store construction.");

        public AppSurfaceLocalSecretResult Doctor(string applicationName, string environment, string? keyPrefix) =>
            throw new NotSupportedException("This test store only captures platform-store construction.");
    }

    private sealed class DefaultPlatformSecretsCommand : SecretsCommandBase
    {
        public SecretsCommandContext BuildContextForTests() => BuildContext();

        public override ValueTask ExecuteAsync(IConsole console) => ValueTask.CompletedTask;
    }

    private sealed class StaticCanaryPollHttpClient(CanaryPollHttpResponse response) : ICanaryPollHttpClient
    {
        public Task<CanaryPollHttpResponse> SendAsync(CanaryPollRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(response);
    }

    private sealed class EvidenceCoverageProcessRunner(bool testFails, bool failProcess, bool cancels) : ICoverageRunProcessRunner
    {
        private const string CapabilityOutput = """
            {
              "Properties": { "TestingPlatformDotnetTestSupport": "false", "TargetFramework": "net10.0" },
              "Items": {
                "PackageReference": [
                  { "Identity": "coverlet.collector" }
                ]
              }
            }
            """;

        private const string Cobertura = "<coverage lines-covered=\"10\" lines-valid=\"10\" branches-covered=\"10\" branches-valid=\"10\" line-rate=\"1\" branch-rate=\"1\"><packages /></coverage>";

        public async Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
        {
            request.Lease.Complete();
            var operation = request.Arguments.FirstOrDefault();
            if (failProcess && string.Equals(operation, "sln", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("simulated coverage process failure");
            }

            if (cancels && string.Equals(operation, "sln", StringComparison.Ordinal))
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (string.Equals(operation, "sln", StringComparison.Ordinal))
            {
                return new CoverageRunProcessResult(0, "Project(s)\n----------\ntests/Sample.Tests/Sample.Tests.csproj\n");
            }

            if (string.Equals(operation, "msbuild", StringComparison.Ordinal))
            {
                return new CoverageRunProcessResult(0, CapabilityOutput, StandardOutput: CapabilityOutput);
            }

            if (string.Equals(operation, "test", StringComparison.Ordinal))
            {
                var resultsIndex = request.Arguments.ToList().FindIndex(argument => string.Equals(argument, "--results-directory", StringComparison.Ordinal));
                Assert.True(resultsIndex >= 0);
                var collectorDirectory = Path.Join(request.Arguments[resultsIndex + 1], "collector");
                Directory.CreateDirectory(collectorDirectory);
                await File.WriteAllTextAsync(Path.Join(collectorDirectory, "coverage.cobertura.xml"), Cobertura, cancellationToken);
                if (request.OutputFile is not null)
                {
                    await File.WriteAllTextAsync(request.OutputFile, "coverage test output", cancellationToken);
                }

                return new CoverageRunProcessResult(testFails ? 1 : 0, "coverage test output");
            }

            return new CoverageRunProcessResult(0, "build output");
        }
    }

    private sealed class EvidenceCoverageReportGenerator(bool coveragePasses) : ICoverageRunReportGenerator
    {
        private const string PassingCobertura = "<coverage lines-covered=\"10\" lines-valid=\"10\" branches-covered=\"10\" branches-valid=\"10\" line-rate=\"1\" branch-rate=\"1\"><packages /></coverage>";
        private const string FailingCobertura = "<coverage lines-covered=\"0\" lines-valid=\"10\" branches-covered=\"0\" branches-valid=\"10\" line-rate=\"0\" branch-rate=\"0\"><packages /></coverage>";

        public async Task<CoverageRunMergeResult> MergeAsync(
            IReadOnlyList<string> coverageFiles,
            string outputDirectory,
            CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(outputDirectory);
            var coberturaPath = Path.Join(outputDirectory, "Cobertura.xml");
            var summaryPath = Path.Join(outputDirectory, "Summary.txt");
            await File.WriteAllTextAsync(coberturaPath, coveragePasses ? PassingCobertura : FailingCobertura, cancellationToken);
            await File.WriteAllTextAsync(summaryPath, "coverage summary", cancellationToken);
            return new CoverageRunMergeResult(0, coberturaPath, summaryPath);
        }
    }

    private sealed class DelegateDisposable(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static bool TryCreateDirectorySymlink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static void DeleteDirectoryLinkIfExists(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path);
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static TempDirectory Create(string prefix)
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            if (!OperatingSystem.IsWindows())
            {
                new DirectoryInfo(path).UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            }

            return new TempDirectory(path);
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
