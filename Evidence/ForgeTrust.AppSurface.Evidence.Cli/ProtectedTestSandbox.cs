using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>Runs the protected pilot's phases in disposable, inspected Linux ARM64 containers.</summary>
/// <remarks>
/// The controller owns the host directories and must independently inventory them and reject aliases,
/// including hard links. Project directories already contain the controller's bin and obj mount points.
/// Each phase receives a fresh, exclusive scratch directory. The Docker daemon and pinned image are trusted.
/// </remarks>
internal sealed class ProtectedTestSandbox
{
    private readonly string _image;
    private readonly MountLayout _layout;
    private readonly IChildProcessRunner _runner;
    private readonly uint _uid;
    private readonly uint _gid;
    private bool _probed;

    /// <summary>Private host file recording the generated container name across controller interruptions.</summary>
    internal string? ContainerMarker { get; init; }

    /// <summary>True until Docker confirms removal. Never clean or reassign mounted scratch while pending.</summary>
    internal bool TeardownPending { get; private set; }

    /// <summary>The complete nonsecret environment passed to each container command.</summary>
    /// <remarks>Returns a fresh array so callers can hash the values without changing later launches.</remarks>
    internal static string[] FixedEnvironment =>
    [
        "PATH=/usr/share/dotnet:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
        "HOME=/tmp", "TMPDIR=/tmp", "NUGET_PACKAGES=/packages", "DOTNET_CLI_HOME=/tmp",
        "DOTNET_ROOT=/usr/share/dotnet", "DOTNET_NOLOGO=1", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1",
        "DOTNET_CLI_TELEMETRY_OPTOUT=1", "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true",
        "DOTNET_CLI_USE_MSBUILD_SERVER=0", "MSBUILDDISABLENODEREUSE=1", "VSLANG=1033",
        "DOTNET_CLI_UI_LANGUAGE=en"
    ];

    /// <summary>Creates a boundary for a pinned image and controller-owned absolute host directories.</summary>
    /// <param name="image">Locally installed image reference pinned by SHA-256 digest.</param>
    /// <param name="source">Protected source snapshot containing the project mount points.</param>
    /// <param name="packages">Private package directory, writable during restore only.</param>
    /// <param name="feed">Read-only package feed.</param>
    /// <param name="projectDirectories">Slash-separated repository-relative directories, with dot for the root.</param>
    /// <param name="runner">Bounded, shell-free host process runner.</param>
    public ProtectedTestSandbox(
        string image, string source, string packages, string feed,
        IReadOnlyList<string> projectDirectories, IChildProcessRunner runner)
        : this(image, source, packages, feed, projectDirectories, runner, ControllerIdentity())
    {
    }

    /// <summary>Uses an explicit numeric identity for deterministic tests of the Docker arguments.</summary>
    internal ProtectedTestSandbox(
        string image, string source, string packages, string feed,
        IReadOnlyList<string> projectDirectories, IChildProcessRunner runner, (uint Uid, uint Gid) identity)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(projectDirectories);
        if (!Regex.IsMatch(image ?? "", @"\A[a-zA-Z0-9][a-zA-Z0-9./:_-]*@sha256:[0-9a-f]{64}\z",
                RegexOptions.CultureInvariant) || identity.Uid == 0)
        {
            throw Failure("setup", "image-or-identity");
        }

        _image = image!;
        _layout = new MountLayout(
            Source: HostPath(source),
            Packages: HostPath(packages),
            Feed: HostPath(feed),
            Projects: projectDirectories.Select(RelativeDirectory).ToArray());
        _runner = runner;
        (_uid, _gid) = identity;
        if (_layout.Projects.Length == 0 || _layout.Projects.Distinct(StringComparer.OrdinalIgnoreCase).Count() != _layout.Projects.Length
            || _layout.Projects.Any(p => p.Split('/').Any(s =>
                s.Equals("bin", StringComparison.OrdinalIgnoreCase) || s.Equals("obj", StringComparison.OrdinalIgnoreCase))))
        {
            throw Failure("setup", "projects");
        }

        RequireSeparate("setup", _layout.Source, _layout.Packages, _layout.Feed);
    }

    /// <summary>Runs one phase after a successful live probe, checking the boundary before starting the command.</summary>
    /// <param name="phase">Evaluate, restore, build, discover, run or runtime, in lowercase.</param>
    /// <param name="workingDirectory">A declared repository-relative project directory or dot for the root.</param>
    /// <param name="arguments">Arguments passed separately to dotnet, or to /bin/sh for runtime.</param>
    /// <param name="scratchDirectory">Fresh, empty, controller-owned absolute directory outside the protected roots.</param>
    /// <param name="cancellationToken">Cancels the command and triggers container removal.</param>
    /// <returns>The bounded command result. Infrastructure and boundary failures throw.</returns>
    public async Task<ChildProcessResult> RunAsync(
        string phase, string workingDirectory, IReadOnlyList<string> arguments,
        string scratchDirectory, CancellationToken cancellationToken)
    {
        ValidatePhase(phase);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!_probed)
        {
            throw Failure(phase, "probe-required");
        }

        var working = RelativeDirectory(workingDirectory);
        if (working != "." && !_layout.Projects.Contains(working, StringComparer.Ordinal))
        {
            throw Failure(phase, "working-directory");
        }

        var scratch = HostPath(scratchDirectory);
        RequireSeparate(phase, _layout.Source, _layout.Packages, _layout.Feed, scratch);
        RequireEmptyDirectory(scratch, phase);
        return await RunContainerAsync(phase, working, arguments, _layout, scratch, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Proves the live daemon, image, access flags, host writes and teardown with disposable fixtures.</summary>
    /// <param name="scratchDirectory">Fresh, empty, controller-owned absolute directory outside the protected roots.</param>
    /// <param name="cancellationToken">Cancels the probe and triggers container removal.</param>
    /// <remarks>All six phases are exercised. A failed or cancelled probe invalidates prior proof.</remarks>
    public async Task ProbeAsync(string scratchDirectory, CancellationToken cancellationToken)
    {
        _probed = false;
        var scratch = HostPath(scratchDirectory);
        RequireSeparate("probe", _layout.Source, _layout.Packages, _layout.Feed, scratch);
        RequireEmptyDirectory(scratch, "probe");
        var fixture = PathUtils.PathUnder(scratch, "probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        Exception? failure = null;
        try
        {
            var source = PathUtils.PathUnder(fixture, "source");
            var packages = PathUtils.PathUnder(fixture, "packages");
            var feed = PathUtils.PathUnder(fixture, "feed");
            string[] projects = [".", "nested/project"];
            var layout = new MountLayout(Source: source, Packages: packages, Feed: feed, Projects: projects);
            var files = new List<(string Path, ProbeRole Role)>
            {
                (PathUtils.PathUnder(source, "source-proof"), ProbeRole.ReadOnly),
                (PathUtils.PathUnder(packages, "proof"), ProbeRole.Packages),
                (PathUtils.PathUnder(feed, "proof"), ProbeRole.ReadOnly)
            };
            foreach (var root in projects.Select(project => ProjectHostPath(source, project)))
            {
                files.Add((PathUtils.PathUnder(root, "bin", "proof"), ProbeRole.Bin));
                files.Add((PathUtils.PathUnder(root, "obj", "proof"), ProbeRole.Obj));
            }

            foreach (var (file, _) in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllTextAsync(file, "initial", cancellationToken).ConfigureAwait(false);
            }

            foreach (var phase in new[] { "evaluate", "restore", "build", "discover", "run", "runtime" })
            {
                var temporary = PathUtils.PathUnder(fixture, "scratch-" + phase);
                Directory.CreateDirectory(temporary);
                // The guard validates mounts before this script. Test real writes to existing files so permissions
                // cannot be inferred solely from the container's mount configuration.
                var script = """
                    set -eu
                    check() {
                      [ "$(cat "$1")" = initial ] || exit 1
                      if { printf changed >> "$1"; } 2>/dev/null; then
                        [ "$2" = rw ] || exit 1
                      else
                        [ "$2" = ro ] || exit 1
                      fi
                    }
                    check /src/source-proof ro
                    check /feed/proof ro
                    check /packages/proof "$1"
                    check /src/bin/proof "$2"
                    check /src/obj/proof "$3"
                    check /src/nested/project/bin/proof "$2"
                    check /src/nested/project/obj/proof "$3"
                    printf scratch > /tmp/proof
                    [ "$(cat /tmp/proof)" = scratch ]
                    """;
                var packageMode = phase == "restore" ? "rw" : "ro";
                var binMode = phase == "build" ? "rw" : "ro";
                var objMode = phase is "restore" or "build" ? "rw" : "ro";
                ChildProcessResult result;
                try
                {
                    result = await RunContainerAsync(phase, ".", ["/bin/sh", "-c", script, "probe",
                            packageMode, binMode, objMode], layout, temporary, cancellationToken,
                        probeCommand: true).ConfigureAwait(false);
                }
                catch (InvalidDataException)
                {
                    throw Failure("probe", phase + "-boundary");
                }
                if (result.ExitCode != 0 || result.OutputIncomplete
                    || !File.Exists(PathUtils.PathUnder(temporary, "proof"))
                    || await File.ReadAllTextAsync(PathUtils.PathUnder(temporary, "proof"), cancellationToken).ConfigureAwait(false) != "scratch")
                {
                    throw Failure("probe", "write-proof");
                }

                foreach (var (file, role) in files)
                {
                    var mode = role switch
                    {
                        ProbeRole.Packages => packageMode,
                        ProbeRole.Bin => binMode,
                        ProbeRole.Obj => objMode,
                        _ => "ro"
                    };
                    var expected = mode == "rw" ? "initialchanged" : "initial";
                    if (await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false) != expected)
                    {
                        throw Failure("probe", "host-write-proof");
                    }

                    await File.WriteAllTextAsync(file, "initial", cancellationToken).ConfigureAwait(false);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception)
        {
            failure = exception;
            if (exception is IOException or UnauthorizedAccessException)
                throw Failure("probe", "fixture");
            throw;
        }
        finally
        {
            if (!TeardownPending)
                await DeleteScratchAsync(fixture, failure).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        _probed = true;
    }

    /// <summary>Removes an owned scratch tree after confirmed teardown, allowing a brief mount-release delay.</summary>
    internal static async Task DeleteScratchAsync(string fixture, Exception? primaryFailure = null)
    {
        // Docker Desktop can briefly retain a bind after the container has been removed.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(fixture, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5)
                {
                    if (primaryFailure is null)
                        throw Failure("cleanup", "scratch-teardown");
                    primaryFailure.Data["ProtectedTestScratchCleanup"] = "failed";
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1))).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Groups the roots for one real or disposable sandbox. Scratch belongs to a single launch.</summary>
    private sealed record MountLayout(string Source, string Packages, string Feed, string[] Projects)
    {
        /// <summary>Checks the directories again at launch and grants write access only for the specified phase.</summary>
        internal IReadOnlyList<Mount> CreateMounts(string phase, string scratch)
        {
            foreach (var root in new[] { Source, Packages, Feed, scratch })
            {
                RequireDirectory(root, phase);
            }

            var mounts = new List<Mount>
            {
                new(Source, "/src", false), new(Packages, "/packages", phase == "restore"),
                new(Feed, "/feed", false), new(scratch, "/tmp", true)
            };
            foreach (var project in Projects)
            {
                var host = ProjectHostPath(Source, project);
                var target = ContainerProjectPath(project);
                foreach (var role in new[] { "bin", "obj" })
                {
                    var directory = PathUtils.PathUnder(host, role);
                    RequireDirectory(directory, phase);
                    var writable = role == "bin" ? phase == "build" : phase is "restore" or "build";
                    mounts.Add(new Mount(directory, ContainerPath(target, role), writable));
                }
            }

            return mounts;
        }
    }

    private async Task<string> InspectImageAsync(string phase, string scratch, CancellationToken cancellationToken)
    {
        var daemon = await DockerAsync(["info", "--format", "{{.OSType}}/{{.Architecture}}"], scratch, cancellationToken)
            .ConfigureAwait(false);
        if (!daemon.SucceededWithCompleteOutput || daemon.StandardOutput.Trim() is not ("linux/arm64" or "linux/aarch64"))
        {
            throw Failure(phase, "daemon");
        }

        var imageResult = await DockerAsync(["image", "inspect", "--format", "{{.Os}}/{{.Architecture}} {{.Id}}", _image],
            scratch, cancellationToken).ConfigureAwait(false);
        var imageParts = imageResult.StandardOutput.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!imageResult.SucceededWithCompleteOutput || imageParts.Length != 2 || imageParts[0] != "linux/arm64"
            || !Regex.IsMatch(imageParts[1], @"\Asha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant))
        {
            throw Failure(phase, "image");
        }

        return imageParts[1];
    }

    private async Task<ChildProcessResult> RunContainerAsync(
        string phase, string working, IReadOnlyList<string> arguments, MountLayout layout,
        string scratch, CancellationToken cancellationToken, bool probeCommand = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mounts = layout.CreateMounts(phase, scratch);
        var imageId = await InspectImageAsync(phase, scratch, cancellationToken).ConfigureAwait(false);
        var name = "appsurface-protected-" + Guid.NewGuid().ToString("N");
        var create = new List<string>
        {
            "create", "--name", name, "--pull", "never", "--platform", "linux/arm64",
            "--read-only", "--network", "none", "--ipc", "none", "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges", "--log-driver", "none",
            "--user", $"{_uid}:{_gid}", "--workdir", ContainerProjectPath(working)
        };
        foreach (var mount in mounts)
        {
            create.Add("--mount");
            create.Add($"type=bind,source={mount.Source},target={mount.Target}" + (mount.Writable ? "" : ",readonly"));
        }

        create.AddRange(["--entrypoint", "/usr/bin/env", _image, "-i"]);
        create.AddRange(FixedEnvironment);
        create.AddRange(["/bin/sh", "-c", MountGuard, "guard", _uid.ToString(), _gid.ToString()]);
        foreach (var mount in mounts)
        {
            create.Add(mount.Target);
            create.Add(mount.Writable ? "rw" : "ro");
        }

        create.Add("--");
        if (!probeCommand)
        {
            create.Add(phase == "runtime" ? "/bin/sh" : "dotnet");
        }

        create.AddRange(arguments);
        if (TeardownPending)
            throw Failure(phase, "teardown");
        if (ContainerMarker is { } marker)
        {
            using var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(System.Text.Encoding.ASCII.GetBytes(name));
        }
        TeardownPending = true;
        try
        {
            var created = await DockerAsync(create, scratch, cancellationToken).ConfigureAwait(false);
            if (!created.SucceededWithCompleteOutput)
            {
                throw Failure(phase, "create");
            }

            var inspected = await DockerAsync(["inspect", "--type", "container", name], scratch, cancellationToken)
                .ConfigureAwait(false);
            if (!inspected.SucceededWithCompleteOutput || !ValidInspection(inspected.StandardOutput, imageId, mounts))
            {
                throw Failure(phase, "mount-inspection");
            }

            var result = await DockerAsync(["start", "--attach", name], scratch, cancellationToken).ConfigureAwait(false);
            if (!result.Started || result.ExitCode == 125 || result.OutputIncomplete)
            {
                throw Failure(phase, "execution-or-mount-guard");
            }

            return result;
        }
        finally
        {
            // Killing the Docker CLI does not kill its container. Always remove by our unique name, even if
            // create was cancelled after the daemon accepted it. Confirm absence before releasing the phase.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await DockerAsync(["rm", "--force", name], scratch, cleanup.Token).ConfigureAwait(false);
                var remaining = await DockerAsync(["container", "ls", "--all", "--filter", "name=^/" + name + "$",
                    "--format", "{{.ID}}"], scratch, cleanup.Token).ConfigureAwait(false);
                if (!remaining.SucceededWithCompleteOutput || !string.IsNullOrWhiteSpace(remaining.StandardOutput))
                    throw Failure(phase, "teardown");
                TeardownPending = false;
                if (ContainerMarker is { } completed)
                    File.Delete(completed);
            }
            catch (OperationCanceledException)
            {
                throw Failure(phase, "teardown");
            }
        }
    }

    private Task<ChildProcessResult> DockerAsync(
        IReadOnlyList<string> arguments, string directory, CancellationToken cancellationToken) =>
        _runner.RunAsync(new ChildProcessRequest("docker", arguments, directory), cancellationToken);

    private bool ValidInspection(string json, string imageId, IReadOnlyList<Mount> mounts)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var entries = document.RootElement;
            if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() != 1)
            {
                return false;
            }

            var container = entries[0];
            var config = container.GetProperty("Config");
            var host = container.GetProperty("HostConfig");
            if (container.GetProperty("Image").GetString() != imageId
                || config.GetProperty("User").GetString() != $"{_uid}:{_gid}"
                || !host.GetProperty("ReadonlyRootfs").GetBoolean()
                || host.GetProperty("Privileged").GetBoolean()
                || host.GetProperty("NetworkMode").GetString() != "none"
                || host.GetProperty("IpcMode").GetString() != "none"
                || host.GetProperty("CapAdd").ValueKind != JsonValueKind.Null
                || host.GetProperty("Devices").GetArrayLength() != 0
                || !host.GetProperty("CapDrop").EnumerateArray().Any(v => v.GetString() == "ALL")
                || !host.GetProperty("SecurityOpt").EnumerateArray().Any(v => v.GetString() == "no-new-privileges"))
            {
                return false;
            }

            var actual = container.GetProperty("Mounts");
            if (actual.GetArrayLength() != mounts.Count)
            {
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in actual.EnumerateArray())
            {
                var target = entry.GetProperty("Destination").GetString();
                var expected = mounts.SingleOrDefault(m => m.Target == target);
                if (expected is null || !seen.Add(expected.Target) || entry.GetProperty("Type").GetString() != "bind"
                    || entry.GetProperty("Source").GetString() != expected.Source
                    || entry.GetProperty("RW").GetBoolean() != expected.Writable
                    || entry.GetProperty("Propagation").GetString() != "rprivate")
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void ValidatePhase(string phase)
    {
        if (phase is not ("evaluate" or "restore" or "build" or "discover" or "run" or "runtime"))
        {
            throw Failure("setup", "phase");
        }
    }

    private static string RelativeDirectory(string path)
    {
        if (path == ".")
        {
            return path;
        }

        // Docker's mount syntax is CSV, and mountinfo escapes whitespace and backslashes.
        // The guard also uses a vertical bar to separate declared targets.
        if (string.IsNullOrWhiteSpace(path) || path.Split('/').Any(s => s is "" or "." or ".."
                || s.Any(c => char.IsControl(c) || c is ',' or '"' or '\\' or '|')))
        {
            throw Failure("setup", "relative-directory");
        }

        return path;
    }

    private static string HostPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || path.IndexOfAny([',', '"', '\n', '\r', '\0']) >= 0 || Path.GetFullPath(path) != Path.TrimEndingDirectorySeparator(path))
        {
            throw Failure("setup", "host-path");
        }

        var full = Path.GetFullPath(path);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (full == Path.GetPathRoot(full) || (!string.IsNullOrEmpty(home)
            && (string.Equals(full, home, StringComparison.OrdinalIgnoreCase)
                || home.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))))
        {
            throw Failure("setup", "host-root");
        }

        return full;
    }

    private static void RequireDirectory(string path, string phase)
    {
        // Walk ancestors as well as the leaf. The controller checks file identities and hard links separately.
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
        {
            if (!directory.Exists || directory.LinkTarget is not null)
            {
                throw Failure(phase, "directory-or-alias");
            }
        }
    }

    private static void RequireEmptyDirectory(string path, string phase)
    {
        RequireDirectory(path, phase);
        if (Directory.EnumerateFileSystemEntries(path).Any())
        {
            throw Failure(phase, "scratch-not-empty");
        }
    }

    private static void RequireSeparate(string phase, params string[] paths)
    {
        for (var i = 0; i < paths.Length; i++)
        {
            for (var j = i + 1; j < paths.Length; j++)
            {
                if (TestBuildInventory.RootsOverlap(paths[i], paths[j]))
                {
                    throw Failure(phase, "overlapping-roots");
                }
            }
        }
    }

    private static string ProjectHostPath(string source, string project) =>
        project == "." ? source : PathUtils.PathUnder(source, project);

    // Docker paths always use Linux separators, including when the controller runs on macOS.
    private static string ContainerProjectPath(string project) => project == "." ? "/src" : ContainerPath("/src", project);

    /// <summary>Validates a child of a fixed Linux root and preserves Linux spelling on any controller host.</summary>
    internal static string ContainerPath(string root, string relative)
    {
        var path = PathUtils.PathUnder(root, relative);
        return path[path.IndexOf(Path.DirectorySeparatorChar)..].Replace(Path.DirectorySeparatorChar, '/');
    }

    private static InvalidDataException Failure(string phase, string reason) =>
        new($"Protected test sandbox {phase}: {reason}.");

    // Docker --user and the mount guard need the process's real numeric IDs.
    // A managed principal name cannot establish either ID.
    private static (uint Uid, uint Gid) ControllerIdentity()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            throw Failure("setup", "host-platform");
        }

        return (GetUserId(), GetGroupId());
    }

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUserId();

    [DllImport("libc", EntryPoint = "getgid")]
    private static extern uint GetGroupId();

    // The probe's expected access is independent of the actual Docker mount flags.
    private enum ProbeRole { ReadOnly, Packages, Bin, Obj }

    private sealed record Mount(string Source, string Target, bool Writable);

    // Check the effective kernel mount table in the same container that will execute the command.
    // Docker's standard proc/dev mounts are kernel interfaces. All other writable mounts must be declared.
    private const string MountGuard = """
        set -eu
        uid=$1; gid=$2; shift 2
        [ "$uid" != 0 ] && [ "$(id -u)" = "$uid" ] && [ "$(id -g)" = "$gid" ] || exit 125
        [ "$(uname -s)" = Linux ] && [ "$(uname -m)" = aarch64 ] || exit 125
        awk '/^CapEff:|^CapPrm:|^CapBnd:/ { if ($2 !~ /^0+$/) exit 1; n++ }
             /^NoNewPrivs:/ { if ($2 != 1) exit 1; p++ }
             END { if (n != 3 || p != 1) exit 1 }' /proc/self/status || exit 125
        awk 'NR > 1 && NF { exit 1 }' /proc/net/route || exit 125
        awk 'NF && $NF != "lo" { exit 1 }' /proc/net/ipv6_route || exit 125
        [ ! -S /var/run/docker.sock ] && [ ! -S /run/docker.sock ] || exit 125
        allowed=
        while [ "$1" != -- ]; do
          [ "$#" -ge 3 ] || exit 125
          target=$1; mode=$2; shift 2
          [ "$(stat -c %u "$target")" = "$uid" ] || exit 125
          TARGET="$target" MODE="$mode" awk '
            { p=$5; gsub(/\\040/, " ", p)
              if (p == ENVIRON["TARGET"]) {
                n++; split($6, a, ","); ok=0
                for (i in a) if (a[i] == ENVIRON["MODE"]) ok=1
                if (!ok) exit 1
              }
            } END { if (n != 1) exit 1 }' /proc/self/mountinfo || exit 125
          allowed="$allowed|$target|"
        done
        shift
        ALLOWED="$allowed" awk '
          BEGIN { n=split(ENVIRON["ALLOWED"], a, "[|]"); for (i=1; i<=n; i++) {
            if (a[i] != "") permitted[a[i]]=1
          } }
          { p=$5; gsub(/\\040/, " ", p)
            if (p == "/" && $6 !~ /(^|,)ro(,|$)/) exit 1
            if (p ~ /^\/(src|packages|feed|tmp)(\/|$)/ && !permitted[p]) exit 1
            if ($6 ~ /(^|,)rw(,|$)/ && !permitted[p] && p !~ /^\/(proc|dev)(\/|$)/) exit 1
          }' /proc/self/mountinfo || exit 125
        exec "$@"
        """;
}
