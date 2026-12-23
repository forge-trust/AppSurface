using System.Globalization;
using System.Text.Json;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

/// <summary>Projects Docker create options into the inspect fields used by the synthetic Docker fixtures.</summary>
internal sealed class SyntheticDockerCreateProjection
{
    private readonly string[] _options;
    private readonly string _imageId;
    private readonly Dictionary<string, object[]> _publishedPorts;

    private SyntheticDockerCreateProjection(string id, string imageId, string image, string[] options)
    {
        Id = id;
        Image = image;
        _imageId = imageId;
        _options = options;
        Name = ValueAfter("--name") ?? throw new InvalidOperationException("Synthetic Docker create is missing its name.");
        User = ValueAfter("--user") ?? throw new InvalidOperationException("Synthetic Docker create is missing its user.");
        RunLabel = ValuesAfter("--label").Single(label => label.StartsWith("appsurface.run=", StringComparison.Ordinal))
            ["appsurface.run=".Length..];
        Mounts = ReadMounts(options);
        _publishedPorts = ReadPublishedPorts(options);
    }

    internal string Id { get; }
    internal string Name { get; }
    internal string Image { get; }
    internal string User { get; }
    internal string RunLabel { get; }
    internal MountProjection[] Mounts { get; }

    /// <summary>Captures Docker options without interpreting workload arguments as profile flags.</summary>
    internal static SyntheticDockerCreateProjection FromArguments(string id, string imageId, string[] arguments)
    {
        var entrypointIndex = Array.IndexOf(arguments, "--entrypoint");
        if (entrypointIndex < 0 || entrypointIndex + 2 >= arguments.Length)
            throw new InvalidOperationException("Synthetic Docker create is missing its entrypoint or image.");
        return new SyntheticDockerCreateProjection(id, imageId, arguments[entrypointIndex + 2], arguments[..(entrypointIndex + 2)]);
    }

    /// <summary>Renders one Docker inspect snapshot using captured options and the scenario's current state.</summary>
    internal string InspectJson(string status, int exitCode, int runningPid, bool translateTheme = false)
    {
        var running = status == "running";
        var memory = ValueAfter("--memory");
        return JsonSerializer.Serialize(new[]
        {
            new
            {
                Id,
                Name = "/" + Name,
                Image = _imageId,
                Config = new { Image, Entrypoint = new[] { ValueAfter("--entrypoint") }, Env = ValuesAfter("--env").ToArray(), Labels = new Dictionary<string, string>
                    { ["appsurface.run"] = RunLabel, ["appsurface.supervised"] = "1" }, User },
                HostConfig = new
                {
                    PidMode = ValueAfter("--pid") ?? "",
                    NetworkMode = ValueAfter("--network") ?? "bridge",
                    Init = Contains("--init") ? (bool?)true : null,
                    RestartPolicy = new { Name = ValueAfter("--restart") ?? "no" },
                    Privileged = Contains("--privileged"),
                    ReadonlyRootfs = Contains("--read-only"),
                    CapAdd = ValuesAfter("--cap-add").Select(capability => "CAP_" + capability).ToArray(),
                    CapDrop = ValuesAfter("--cap-drop").ToArray(),
                    SecurityOpt = ValuesAfter("--security-opt").ToArray(),
                    PidsLimit = int.Parse(ValueAfter("--pids-limit") ?? "0", CultureInfo.InvariantCulture),
                    Memory = memory is null ? 0 : long.Parse(memory.AsSpan(0, memory.Length - 1), CultureInfo.InvariantCulture) * 1024 * 1024,
                    Devices = ValuesAfter("--device").Select(device => new { PathOnHost = device }).ToArray(),
                    PortBindings = _publishedPorts
                },
                State = new { Running = running, Paused = false, Restarting = false, Pid = running ? runningPid : 0,
                    Status = status, ExitCode = exitCode },
                Mounts = Mounts.Select(mount => new { mount.Type,
                    Source = translateTheme && mount.Destination.StartsWith("/opt/keycloak/themes/", StringComparison.Ordinal)
                        ? "/host_mnt" + mount.Source : mount.Source,
                    Name = mount.Type == "volume" ? mount.Source : null, mount.Destination, RW = mount.Writable })
            }
        });
    }

    private string? ValueAfter(string flag) => ValuesAfter(flag).SingleOrDefault();
    private bool Contains(string flag) => _options.Contains(flag, StringComparer.Ordinal);

    private static MountProjection[] ReadMounts(string[] arguments)
    {
        var mounts = new List<MountProjection>();
        for (var index = 0; index < arguments.Length; index++)
        {
            if (arguments[index] != "--mount") continue;
            var spec = arguments[++index];
            var values = spec.Split(',').Select(part => part.Split('=', 2)).Where(pair => pair.Length == 2)
                .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
            mounts.Add(new(values["type"], values["source"], values["target"], !spec.EndsWith(",readonly", StringComparison.Ordinal)));
        }
        return mounts.ToArray();
    }

    private static Dictionary<string, object[]> ReadPublishedPorts(string[] arguments)
    {
        var ports = new Dictionary<string, object[]>();
        for (var index = 0; index < arguments.Length; index++)
        {
            if (arguments[index] != "--publish") continue;
            var fields = arguments[++index].Split(':');
            ports.Add(fields[2] + "/tcp", [new { HostIp = fields[0], HostPort = fields[1] }]);
        }
        return ports;
    }

    private IEnumerable<string> ValuesAfter(string flag)
    {
        for (var index = 0; index < _options.Length; index++)
            if (_options[index] == flag) yield return _options[++index];
    }

    internal sealed record MountProjection(string Type, string Source, string Destination, bool Writable);
}
