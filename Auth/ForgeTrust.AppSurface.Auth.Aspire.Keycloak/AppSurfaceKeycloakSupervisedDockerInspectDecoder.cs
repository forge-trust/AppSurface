using System.Text.Json;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Decodes a single bounded Docker inspect result into detached, verified observations.</summary>
/// <remarks>JSON elements are used only while their document is open. The Docker wrapper owns external exception redaction.</remarks>
internal static class SupervisedDockerInspectDecoder
{
    /// <summary>Reads the nonblank image identifier from a single inspect object.</summary>
    internal static string ImageId(string json) => Decode(json, static item =>
    {
        var id = RequiredString(item, "Id");
        if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl))
            throw Failure();
        return id;
    });

    /// <summary>Verifies container identity, state and required execution settings.</summary>
    /// <remarks>State observations do not require the additional profile fields used for ownership inventory.</remarks>
    internal static SupervisedContainerState ContainerState(string json, string name, string id, string run) =>
        Decode(json, item => ReadContainer(item, name, id, run).State);

    /// <summary>Reads state and the complete execution profile from the same verified inspect object.</summary>
    internal static SupervisedContainerInventory ContainerInventory(string json, string name, string id, string run) =>
        Decode(json, item =>
        {
            var (state, execution, host) = ReadContainer(item, name, id, run);
            return new SupervisedContainerInventory(state, ReadProfile(item, host, execution));
        });

    /// <summary>Verifies the exact local volume identity, mountpoint and optional fresh-creation receipt.</summary>
    internal static SupervisedVolume Volume(string json, string name, string? expectedCreator) =>
        Decode(json, item => ReadObservedVolume(item, name, expectedCreator));

    private static T Decode<T>(string json, Func<JsonElement, T> project)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 1
            || root[0].ValueKind != JsonValueKind.Object)
            throw Failure();

        return project(root[0]);
    }

    private static (SupervisedContainerState State, SupervisedContainerExecutionSettings Execution, JsonElement Host)
        ReadContainer(JsonElement item, string name, string id, string run)
    {
        var host = RequiredObject(item, "HostConfig");
        var configuration = RequiredObject(item, "Config");
        var state = ReadContainerState(item, configuration, name, id, run);
        // State-only observations still qualify the required execution-setting fields.
        var execution = ReadExecutionSettings(item, configuration, host);
        return (state, execution, host);
    }

    /// <summary>Checks an absolute path from the Linux Docker daemon in both inventory and recovery records.</summary>
    internal static bool IsValidMountpoint(string? value) => value is ['/', ..]
        && !value.Contains('\n') && !value.Contains('\r') && !value.Contains('\0') && !value.Contains(',');

    private static SupervisedVolume ReadObservedVolume(JsonElement volume, string expectedName, string? expectedCreator)
    {
        var name = RequiredString(volume, "Name");
        var driver = RequiredString(volume, "Driver");
        var scope = RequiredString(volume, "Scope");
        var createdAt = RequiredString(volume, "CreatedAt");
        var mountpoint = RequiredString(volume, "Mountpoint");
        var options = RequiredProperty(volume, "Options");
        var labels = RequiredProperty(volume, "Labels");
        if (expectedCreator is not null && RequiredString(labels, SupervisedDocker.VolumeCreatorLabel) != expectedCreator)
            throw Failure();

        if (!string.Equals(name, expectedName, StringComparison.Ordinal)
            || !string.Equals(driver, "local", StringComparison.Ordinal)
            || !string.Equals(scope, "local", StringComparison.Ordinal)
            || string.IsNullOrEmpty(createdAt)
            || !IsValidMountpoint(mountpoint)
            || options.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object)
            || options.ValueKind == JsonValueKind.Object && options.EnumerateObject().Any()
            || labels.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
            throw Failure();

        var binding = labels.ValueKind == JsonValueKind.Object && TryGetOptionalProperty(labels, SupervisedPostgresDependency.VolumeLabel, out _)
            ? RequiredString(labels, SupervisedPostgresDependency.VolumeLabel) : null;
        return new SupervisedVolume(name, driver, scope, createdAt, mountpoint) { PostgresBinding = binding };
    }

    private static SupervisedContainerState ReadContainerState(JsonElement item, JsonElement configuration,
        string expectedName, string expectedId, string expectedRun)
    {
        var id = RequiredString(item, "Id");
        if (id != expectedId)
            throw Failure();

        var nativeName = RequiredString(item, "Name");
        var labels = RequiredObject(configuration, "Labels");
        var run = RequiredString(labels, "appsurface.run");
        var state = RequiredObject(item, "State");
        var running = RequiredBoolean(state, "Running");
        var paused = RequiredBoolean(state, "Paused");
        var restarting = RequiredBoolean(state, "Restarting");
        var hostPid = RequiredInt32(state, "Pid");
        var status = RequiredString(state, "Status");

        if (nativeName != "/" + expectedName || run != expectedRun || string.IsNullOrEmpty(status))
            throw Failure();

        return new SupervisedContainerState(id, expectedName, running, paused, restarting, hostPid, status,
            OptionalInt32(state, "ExitCode"));
    }

    private static SupervisedContainerExecutionSettings ReadExecutionSettings(
        JsonElement item, JsonElement configuration, JsonElement host)
    {
        var image = RequiredString(configuration, "Image");
        var imageId = RequiredString(item, "Image");
        if (string.IsNullOrEmpty(image) || string.IsNullOrEmpty(imageId))
            throw Failure();

        var pidMode = RequiredString(host, "PidMode");
        var networkMode = RequiredString(host, "NetworkMode");
        var init = TryGetOptionalProperty(host, "Init", out var initElement)
            ? initElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False or JsonValueKind.Null => false,
                _ => throw Failure()
            }
            : false;
        var restartPolicy = RequiredString(RequiredObject(host, "RestartPolicy"), "Name");
        var privileged = RequiredBoolean(host, "Privileged");
        var readonlyRoot = RequiredBoolean(host, "ReadonlyRootfs");
        var user = RequiredString(configuration, "User");
        return new SupervisedContainerExecutionSettings(image, imageId, pidMode, networkMode, init,
            restartPolicy, privileged, readonlyRoot, user);
    }

    private static SupervisedContainerProfileProof ReadProfile(JsonElement item, JsonElement host,
        SupervisedContainerExecutionSettings execution)
    {
        var added = RequiredProperty(host, "CapAdd");
        var capAdd = added.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.Array => added.EnumerateArray().Select(value => OptionalElementString(value) ?? throw Failure()).ToArray(),
            _ => throw Failure()
        };
        var capDrop = RequiredStringArray(host, "CapDrop");
        var securityOptions = RequiredStringArray(host, "SecurityOpt");
        var mounts = RequiredProperty(item, "Mounts").EnumerateArray().Select(mount => new SupervisedObservedMount(
            OptionalElementString(mount, "Type"), OptionalElementString(mount, "Source"),
            OptionalElementString(mount, "Name"), OptionalElementString(mount, "Destination"),
            OptionalElementBoolean(mount, "RW"))).ToArray();
        var ports = RequiredProperty(host, "PortBindings");
        SupervisedObservedPortBinding[] portBindings = ports.ValueKind switch
        {
            JsonValueKind.Null => [],
            JsonValueKind.Object => ports.EnumerateObject().Select(property => new SupervisedObservedPortBinding(property.Name,
                property.Value.ValueKind == JsonValueKind.Array
                    ? property.Value.EnumerateArray().Select(mapping => new SupervisedObservedPortMapping(
                        OptionalElementString(mapping, "HostIp"), OptionalElementString(mapping, "HostPort"))).ToArray()
                    : null)).ToArray(),
            _ => throw Failure()
        };

        return new SupervisedContainerProfileProof(execution, capAdd, capDrop, securityOptions,
            RequiredProperty(host, "PidsLimit").GetInt64(), RequiredProperty(host, "Memory").GetInt64(),
            RequiredProperty(host, "Devices").GetArrayLength(), mounts, portBindings)
        {
            BrandedLaunchDigest = AppSurfaceKeycloakImageReference.IsLocalManifest(execution.Image)
                ? ReadBrandedLaunch(RequiredObject(item, "Config")) : null
        };
    }

    private static string ReadBrandedLaunch(JsonElement configuration)
    {
        var entrypoint = RequiredStringArray(configuration, "Entrypoint");
        var environment = RequiredStringArray(configuration, "Env");
        return SupervisedKeycloakBrandedImage.LaunchDigest(entrypoint, environment) ?? throw Failure();
    }

    private static string?[] RequiredStringArray(JsonElement parent, string name) =>
        RequiredProperty(parent, name).EnumerateArray().Select(OptionalElementString).ToArray();

    private static string? OptionalElementString(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && TryGetOptionalProperty(parent, name, out var value)
            ? OptionalElementString(value)
            : null;

    private static string? OptionalElementString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? OptionalElementBoolean(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && TryGetOptionalProperty(parent, name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;

    private static JsonElement RequiredObject(JsonElement parent, string name)
    {
        var value = RequiredProperty(parent, name);
        if (value.ValueKind != JsonValueKind.Object)
            throw Failure();
        return value;
    }

    private static JsonElement RequiredProperty(JsonElement parent, string name)
    {
        if (!TryGetOptionalProperty(parent, name, out var value))
            throw Failure();
        return value;
    }

    private static bool TryGetOptionalProperty(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind != JsonValueKind.Object)
            throw Failure();

        var found = false;
        value = default;
        foreach (var property in parent.EnumerateObject())
        {
            if (!property.NameEquals(name))
                continue;
            if (found)
                throw Failure();
            found = true;
            value = property.Value;
        }
        return found;
    }

    private static string RequiredString(JsonElement parent, string name)
    {
        var value = RequiredProperty(parent, name);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text)
            throw Failure();
        return text;
    }

    private static bool RequiredBoolean(JsonElement parent, string name)
    {
        var value = RequiredProperty(parent, name);
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Failure()
        };
    }

    private static int? OptionalInt32(JsonElement parent, string name) =>
        TryGetOptionalProperty(parent, name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var result)
                ? result
                : null;

    private static int RequiredInt32(JsonElement parent, string name)
    {
        var value = RequiredProperty(parent, name);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result))
            throw Failure();
        return result;
    }

    private static JsonException Failure() => new("Invalid Docker inspect result.");
}
