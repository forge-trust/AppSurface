using System.Globalization;
using System.Runtime.Versioning;
using YamlDotNet.RepresentationModel;

namespace ForgeTrust.AppSurface.PackageIndex.Tests;

public sealed class DurableColdDaemonWorkflowTests
{
    private static readonly string[] Hosts =
    [
        "tcp://172.17.0.1:2375",
        "tcp://172.17.0.2:2375",
        "tcp://172.17.0.3:2375",
        "tcp://172.17.0.4:2375",
        "tcp://172.17.0.5:2375"
    ];
    private static readonly string[] ContainerIds = Enumerable.Range(1, Hosts.Length)
        .Select(ordinal => "fixture-container-" + ordinal.ToString(CultureInfo.InvariantCulture))
        .ToArray();

    // The workflow step runs in Bash on Linux. The fixture also runs on macOS.
    [Fact]
    public async Task ColdDaemonSetup_PublishesAllReadyEndpointsInSampleOrder()
    {
        if (OperatingSystem.IsWindows()) return;

        var setup = await RunSetupAsync();

        AssertPublishedHosts(setup);
        Assert.Equal(Hosts, setup.Probes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ColdDaemonSetup_RetriesTheEndpointThatInitiallyReturnsNoIdentity(int ordinal)
    {
        if (OperatingSystem.IsWindows()) return;

        var index = ordinal - 1;
        var setup = await RunSetupAsync(emptyIdentityOnFirstProbeAt: Hosts[index]);

        AssertPublishedHosts(setup);
        Assert.Equal([.. Hosts[..index], Hosts[index], .. Hosts[index..]], setup.Probes);
    }

    [Fact]
    public async Task ColdDaemonSetup_DeadlinePreservesCleanupRegistrationWithoutPublishingPartialHosts()
    {
        if (OperatingSystem.IsWindows()) return;

        var setup = await RunSetupAsync(readinessDeadlineAt: Hosts[2]);

        Assert.Equal(1, setup.Command.ExitCode);
        Assert.Contains("Cold Docker daemon 3 did not report its identity", setup.Command.StandardError, StringComparison.Ordinal);
        Assert.Equal(ContainerIds[..3], setup.RegisteredContainers);
        Assert.Equal(Hosts[..2], setup.Probes);
        Assert.Equal(Hosts[..2], setup.StagedHosts);
        Assert.Empty(setup.GithubEnvironment);
        AssertTimeouts(setup, Hosts[..3]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("172.17.0.999")]
    [InlineData("192.0.2.2")]
    public async Task ColdDaemonSetup_RejectsInvalidBridgeAddressesBeforeProbing(string address)
    {
        if (OperatingSystem.IsWindows()) return;

        var setup = await RunSetupAsync(inspectReply: new(0, address, string.Empty));

        Assert.Equal(1, setup.Command.ExitCode);
        Assert.Contains("Docker bridge IPv4 address is missing or outside the expected private range",
            setup.Command.StandardError, StringComparison.Ordinal);
        AssertAbortedBeforeProbe(setup);
    }

    [Theory]
    [InlineData(23, "")]
    [InlineData(24, "template parsing error: missing bridge")]
    public async Task ColdDaemonSetup_PropagatesBridgeInspectErrorsBeforeProbing(int exitCode, string error)
    {
        if (OperatingSystem.IsWindows()) return;

        var setup = await RunSetupAsync(inspectReply: new(exitCode, string.Empty, error));

        Assert.Equal(exitCode, setup.Command.ExitCode);
        Assert.Equal(error, setup.Command.StandardError.Trim());
        AssertAbortedBeforeProbe(setup);
    }

    private static void AssertPublishedHosts(SetupResult setup)
    {
        Assert.Equal(0, setup.Command.ExitCode);
        Assert.Equal(ContainerIds, setup.RegisteredContainers);
        Assert.Equal(Hosts, setup.StagedHosts);
        Assert.Equal(["DURABLE_COLD_HOSTS=" + string.Join(',', Hosts)], setup.GithubEnvironment);
        AssertTimeouts(setup, Hosts);
    }

    private static void AssertTimeouts(SetupResult setup, IEnumerable<string> readinessHosts)
    {
        Assert.Equal(readinessHosts.Select(host => $"readiness 60 {host}"),
            setup.Timeouts.Where(timeout => timeout.StartsWith("readiness ", StringComparison.Ordinal)));
        Assert.Equal(setup.Probes.Select(host => $"probe 5 {host}"),
            setup.Timeouts.Where(timeout => timeout.StartsWith("probe ", StringComparison.Ordinal)));
    }

    private static void AssertAbortedBeforeProbe(SetupResult setup)
    {
        Assert.Equal(ContainerIds[0], Assert.Single(setup.RegisteredContainers));
        Assert.Empty(setup.Probes);
        Assert.Empty(setup.StagedHosts);
        Assert.Empty(setup.GithubEnvironment);
        Assert.Empty(setup.Timeouts);
    }

    [UnsupportedOSPlatform("windows")]
    private static async Task<SetupResult> RunSetupAsync(ExternalCommandResult? inspectReply = null,
        string? emptyIdentityOnFirstProbeAt = null, string? readinessDeadlineAt = null)
    {
        var root = TestPathUtils.PathUnder(Path.GetTempPath(), "durable-cold-daemon-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await WriteExecutableAsync(TestPathUtils.PathUnder(root, "docker"), """
                #!/usr/bin/env bash
                set -euo pipefail
                case "$1" in
                  pull) exit 0 ;;
                  create)
                    ordinal=$(wc -l < "$FIXTURE_CREATED_CONTAINERS")
                    id="fixture-container-$((ordinal + 1))"
                    printf '%s\n' "$id" >> "$FIXTURE_CREATED_CONTAINERS"
                    printf '%s\n' "$id"
                    ;;
                  start) grep -Fxq -- "$2" "$FIXTURE_CREATED_CONTAINERS" ;;
                  info)
                    [[ "$#" == 3 && "$2" == --format && "$3" == '{{.ID}}' ]]
                    [[ -z "${DOCKER_CONTEXT+x}${DOCKER_TLS_VERIFY+x}${DOCKER_CERT_PATH+x}" ]]
                    printf 'probe %s %s\n' "${FIXTURE_PROBE_SECONDS:-unbounded}" "$DOCKER_HOST" >> "$FIXTURE_TIMEOUTS"
                    identity='fixture-daemon'
                    if [[ "$DOCKER_HOST" == "${FIXTURE_EMPTY_IDENTITY_AT:-}" ]] &&
                       ! grep -Fxq -- "$DOCKER_HOST" "$FIXTURE_PROBES"; then
                      identity=''
                    fi
                    printf '%s\n' "$DOCKER_HOST" >> "$FIXTURE_PROBES"
                    printf '%s\n' "$identity"
                    ;;
                  inspect)
                    id="$4"
                    grep -Fxq -- "$id" "$FIXTURE_CREATED_CONTAINERS"
                    if [[ "$3" != *Networks* || "$3" != *bridge* ]]; then
                      # The legacy top-level NetworkSettings.IPAddress is absent on this daemon shape.
                      printf '\n'
                      exit 0
                    fi
                    if [[ -n "${FIXTURE_INSPECT_EXIT:-}" ]]; then
                      printf '%s' "$FIXTURE_INSPECT_STDOUT"
                      printf '%s' "$FIXTURE_INSPECT_STDERR" >&2
                      exit "$FIXTURE_INSPECT_EXIT"
                    fi
                    printf '172.17.0.%s\n' "${id##*-}"
                    ;;
                  *) printf 'unexpected docker command: %s\n' "$*" >&2; exit 64 ;;
                esac
                """);
            // Return the timeout status at the process boundary so the fixture can run without GNU timeout.
            await WriteExecutableAsync(TestPathUtils.PathUnder(root, "timeout"), """
                #!/usr/bin/env bash
                set -euo pipefail
                if [[ "$1" == --foreground ]]; then shift; fi
                case "$2" in
                  bash)
                    endpoint="${*: -1}"
                    printf 'readiness %s %s\n' "$1" "$endpoint" >> "$FIXTURE_TIMEOUTS"
                    if [[ "$endpoint" == "${FIXTURE_DEADLINE_AT:-}" ]]; then exit 124; fi
                    ;;
                  env) export FIXTURE_PROBE_SECONDS="$1" ;;
                esac
                shift
                exec "$@"
                """);

            var githubEnvironmentPath = TestPathUtils.PathUnder(root, "github-env");
            var createdContainersPath = TestPathUtils.PathUnder(root, "created-containers");
            var probesPath = TestPathUtils.PathUnder(root, "docker-probes");
            var timeoutsPath = TestPathUtils.PathUnder(root, "docker-timeouts");
            await File.WriteAllTextAsync(githubEnvironmentPath, string.Empty);
            await File.WriteAllTextAsync(createdContainersPath, string.Empty);
            await File.WriteAllTextAsync(probesPath, string.Empty);
            await File.WriteAllTextAsync(timeoutsPath, string.Empty);
            var environment = new Dictionary<string, string?>
            {
                ["PATH"] = root + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["FIXTURE_CREATED_CONTAINERS"] = createdContainersPath,
                ["FIXTURE_INSPECT_EXIT"] = inspectReply?.ExitCode.ToString(CultureInfo.InvariantCulture),
                ["FIXTURE_INSPECT_STDOUT"] = inspectReply?.StandardOutput,
                ["FIXTURE_INSPECT_STDERR"] = inspectReply?.StandardError,
                ["FIXTURE_PROBES"] = probesPath,
                ["FIXTURE_TIMEOUTS"] = timeoutsPath,
                ["FIXTURE_PROBE_SECONDS"] = null,
                ["FIXTURE_EMPTY_IDENTITY_AT"] = emptyIdentityOnFirstProbeAt,
                ["FIXTURE_DEADLINE_AT"] = readinessDeadlineAt,
                ["DOCKER_HOST"] = "unix:///fixture.sock",
                ["DOCKER_CONTEXT"] = "fixture-context",
                ["DOCKER_TLS_VERIFY"] = "1",
                ["DOCKER_CERT_PATH"] = "/fixture-certs",
                ["RUNNER_TEMP"] = root,
                ["GITHUB_RUN_ID"] = "123",
                ["GITHUB_RUN_ATTEMPT"] = "2",
                ["GITHUB_ENV"] = githubEnvironmentPath
            };
            var command = await new CliWrapCommandRunner().RunAsync(
                new ExternalCommandRequest("bash", ["-c", ReadSetupScript()], root,
                    "durable cold daemon workflow fixture", "checking Docker bridge address and readiness", 10_000, environment),
                CancellationToken.None);

            return new SetupResult(command,
                await File.ReadAllLinesAsync(TestPathUtils.PathUnder(root, "durable-cold-container-ids")),
                await File.ReadAllLinesAsync(TestPathUtils.PathUnder(root, "durable-cold-hosts")),
                await File.ReadAllLinesAsync(githubEnvironmentPath),
                await File.ReadAllLinesAsync(probesPath),
                await File.ReadAllLinesAsync(timeoutsPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static async Task WriteExecutableAsync(string path, string script)
    {
        await File.WriteAllTextAsync(path, script.Replace("\r\n", "\n", StringComparison.Ordinal));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string ReadSetupScript()
    {
        var workflowPath = TestPathUtils.PathUnder(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory),
            ".github", "workflows", "durable-template-evidence.yml");
        using var reader = File.OpenText(workflowPath);
        var yaml = new YamlStream();
        yaml.Load(reader);
        var jobs = Value(Assert.Single(yaml.Documents).RootNode, "jobs");
        var timing = Value(jobs, "template-timing");
        var steps = Assert.IsType<YamlSequenceNode>(Value(timing, "steps"));
        var step = Assert.Single(steps.Children.Cast<YamlMappingNode>(), item =>
            Scalar(Value(item, "name")) == "Create five private empty Docker daemons for cold samples");
        return Scalar(Value(step, "run"));
    }

    private static YamlNode Value(YamlNode node, string key)
    {
        var mapping = Assert.IsType<YamlMappingNode>(node);
        return Assert.Single(mapping.Children, pair => pair.Key is YamlScalarNode scalar && scalar.Value == key).Value;
    }

    private static string Scalar(YamlNode node) => Assert.IsType<YamlScalarNode>(node).Value ?? string.Empty;

    private sealed record SetupResult(ExternalCommandResult Command, string[] RegisteredContainers, string[] StagedHosts,
        string[] GithubEnvironment, string[] Probes, string[] Timeouts);
}
