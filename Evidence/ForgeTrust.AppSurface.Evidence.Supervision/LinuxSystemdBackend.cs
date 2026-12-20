using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using ForgeTrust.AppSurface.Evidence.Contracts;
using Tmds.DBus.Protocol;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Closed classes of units owned by one Evidence run.</summary>
internal enum LinuxUnitRole { Owner, Worker, Producer, Application, AccountUtility }

/// <summary>A generated unit name, not proof that the unit exists or belongs to the caller.</summary>
internal sealed class LinuxUnitName
{
    private LinuxUnitName(string value, LinuxUnitRole role, Guid runId)
    {
        Value = value;
        Role = role;
        RunId = runId;
    }

    /// <summary>Gets the generated service name.</summary>
    internal string Value { get; }

    /// <summary>Gets the closed role used to generate the name.</summary>
    internal LinuxUnitRole Role { get; }

    /// <summary>Gets the identifier used to generate this name. A worker shares its owner's identifier.</summary>
    /// <remarks>Utility units use independent identifiers. Matching identifiers alone never establish native ownership.</remarks>
    internal Guid RunId { get; }

    /// <summary>Creates a name from a closed role and a fresh run identifier.</summary>
    internal static LinuxUnitName Create(LinuxUnitRole role, Guid runId)
    {
        var label = role switch
        {
            LinuxUnitRole.Owner => "owner",
            LinuxUnitRole.Worker => "worker",
            LinuxUnitRole.Producer => "producer",
            LinuxUnitRole.Application => "application",
            LinuxUnitRole.AccountUtility => "utility",
            _ => throw LinuxSystemdBackend.InvalidControl(),
        };
        if (runId == Guid.Empty) throw LinuxSystemdBackend.InvalidControl();
        return new($"appsurface-evidence-{label}-{runId:N}.service", role, runId);
    }
}

/// <summary>Sampled systemd data. A PID or an inactive state alone cannot prove physical exit.</summary>
internal sealed record LinuxUnitProperties(
    string Id, string LoadState, string ActiveState, string SubState, string ControlGroup,
    uint MainPid, uint ExecMainPid, int ExecMainCode, int ExecMainStatus,
    string User, string Group, string Type, string KillMode, bool RemainAfterExit,
    ulong RuntimeMaxMicroseconds, ulong TimeoutStopMicroseconds)
{
    /// <summary>Gets the current systemd job ID, when the unit supplied a typed job tuple.</summary>
    internal uint? JobId { get; init; }
    /// <summary>Gets the current systemd job path, when the unit supplied a typed job tuple.</summary>
    internal string? JobPath { get; init; }
    /// <summary>Gets the service result, when supplied by systemd.</summary>
    internal string? Result { get; init; }

    /// <summary>Projects required typed properties without inventing missing values.</summary>
    internal static LinuxUnitProperties Parse(IReadOnlyDictionary<string, VariantValue> unit,
        IReadOnlyDictionary<string, VariantValue> service)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(service);
        try
        {
            var properties = new LinuxUnitProperties(Text(unit, "Id"), Text(unit, "LoadState"), Text(unit, "ActiveState"),
                Text(unit, "SubState"), Text(service, "ControlGroup"), service["MainPID"].GetUInt32(),
                service["ExecMainPID"].GetUInt32(), service["ExecMainCode"].GetInt32(),
                service["ExecMainStatus"].GetInt32(), Text(service, "User"), Text(service, "Group"),
                Text(service, "Type"), Text(service, "KillMode"), service["RemainAfterExit"].GetBool(),
                service["RuntimeMaxUSec"].GetUInt64(), service["TimeoutStopUSec"].GetUInt64());
            if (unit.TryGetValue("Job", out var job))
            {
                if (job.Type != VariantValueType.Struct || job.Count != 2
                    || job.GetItem(0).Type != VariantValueType.UInt32
                    || job.GetItem(1).Type != VariantValueType.ObjectPath) throw LinuxSystemdBackend.InvalidControl();
                properties = properties with
                {
                    JobId = job.GetItem(0).GetUInt32(),
                    JobPath = job.GetItem(1).GetObjectPathAsString()
                };
            }
            return service.ContainsKey("Result") ? properties with { Result = Text(service, "Result") } : properties;
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw LinuxSystemdBackend.InvalidControl();
        }
    }

    private static string Text(IReadOnlyDictionary<string, VariantValue> values, string name)
    {
        var value = values[name].GetString();
        if (value.Length > 4096 || value.Any(char.IsControl)) throw LinuxSystemdBackend.InvalidControl();
        return value;
    }
}

/// <summary>Joins a client operation even when its caller cancels the wait.</summary>
/// <remarks>
/// Aborting the transport must settle the actual operation. Cancellation does not establish
/// whether a systemd start was accepted; the owning run must retain and stop pending units.
/// </remarks>
internal static class SupervisionOperationJoin
{
    /// <summary>Checks cancellation before constructing or dispatching an operation, then joins it.</summary>
    /// <param name="operation">Creates and submits the original operation.</param>
    /// <param name="abort">Closes the transport if cancellation follows submission.</param>
    /// <param name="token">The original caller deadline.</param>
    internal static Task<T> RunAsync<T>(Func<Task<T>> operation, Action abort, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(operation);
        token.ThrowIfCancellationRequested();
        return RunAsync(operation(), abort, token);
    }

    /// <summary>Normalizes system-bus faults after joining the original operation.</summary>
    /// <param name="operation">Starts and joins the call, including request construction that can fail synchronously.</param>
    /// <param name="close">Closes the original connection on failure.</param>
    /// <param name="closeOnCancellation">Close an unauthenticated connection even on cancellation.</param>
    /// <param name="onFailure">Captures the first recoverable start diagnostic before closure or normalization.</param>
    /// <remarks>Established connections already abort through RunAsync on caller cancellation.
    /// An operation's own cancellation propagates without an extra abort. A process-level fault
    /// survives closure and is never reduced to a start diagnostic.</remarks>
    internal static async Task<T> CallAsync<T>(Func<Task<T>> operation, Action close,
        bool closeOnCancellation = false, Action<Exception>? onFailure = null)
    {
        try { return await operation().ConfigureAwait(false); }
        catch (Exception error)
        {
            var fatal = SupervisionCleanup.Recoverable(error) ? null : error;
            if (fatal is null) onFailure?.Invoke(error);
            if (error is OperationCanceledException && !closeOnCancellation) throw;

            var closed = TryClose(close, ref fatal);
            if (fatal is not null) ExceptionDispatchInfo.Throw(fatal);
            if (closed && error is OperationCanceledException) throw;
            throw LinuxSystemdBackend.InvalidControl();
        }
    }

    /// <summary>Aborts on caller cancellation and joins the original task before propagating the outcome.</summary>
    /// <remarks>The first process-level fault from abort or the joined operation takes precedence.</remarks>
    internal static async Task<T> RunAsync<T>(Task<T> operation, Action abort, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(abort);
        try
        {
            var result = await operation.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Exception? fatal = null;
            var aborted = TryClose(abort, ref fatal);
            try { await operation.ConfigureAwait(false); }
            catch (Exception error)
            {
                if (!SupervisionCleanup.Recoverable(error)) fatal ??= error;
            }
            if (fatal is not null) ExceptionDispatchInfo.Throw(fatal);
            if (!aborted) throw LinuxSystemdBackend.InvalidControl();
            throw new OperationCanceledException(token);
        }
    }

    private static bool TryClose(Action close, ref Exception? fatal)
    {
        try { close(); return true; }
        catch (Exception error)
        {
            if (!SupervisionCleanup.Recoverable(error)) fatal ??= error;
            return false;
        }
    }
}

/// <summary>Unit observations needed to recover a lost worker reference during cleanup.</summary>
/// <remarks>
/// This surface can neither dispatch a worker nor approve custody. The worker owner supplies
/// the authenticated starting connection and opens any replacement on the same pinned system bus.
/// </remarks>
internal interface IWorkerUnitConnection : IDisposable
{
    /// <summary>Gets whether the original unit reference has been lost.</summary>
    bool IsClosed { get; }

    /// <summary>Gets the first start diagnostic, if any. A definitive rejection forbids recovery.</summary>
    LinuxSystemdStartFailure? FirstStartFailure { get; }

    /// <summary>Retains the named unit and verifies its owner and launch recipe before any recovery read.</summary>
    Task ReferenceWorkerAsync(LinuxWorkerUnit recipe, CancellationToken token);

    /// <summary>Reads current facts about the named unit under the original cleanup deadline.</summary>
    Task<LinuxUnitProperties> ReadUnitAsync(LinuxUnitName unit, CancellationToken token);
}

/// <summary>Explicit system-bus connection pinned to the root systemd manager.</summary>
/// <remarks>
/// Uses no environment-selected address, auto-reconnect, shell, or activatable manager name.
/// This backend issues no admission. Its unit facts must be bound to kernel identity by the run owner.
/// Workload creation and the single-use owner bootstrap are composed separately.
/// </remarks>
internal sealed partial class LinuxSystemdBackend : IWorkerUnitConnection
{
    private const string BusAddress = "unix:path=/run/dbus/system_bus_socket";
    private const string BusName = "org.freedesktop.DBus";
    private const string BusPath = "/org/freedesktop/DBus";
    private const string ManagerPath = "/org/freedesktop/systemd1";
    private const string ManagerInterface = "org.freedesktop.systemd1.Manager";
    private const string UnitInterface = "org.freedesktop.systemd1.Unit";
    private const string ServiceInterface = "org.freedesktop.systemd1.Service";
    private readonly DBusConnection _connection;
    private readonly string _manager;
    private int _closed;

    private LinuxSystemdBackend(DBusConnection connection, string manager)
    {
        _connection = connection;
        _manager = manager;
    }

    /// <summary>Connects only on root Linux x64 and authenticates systemd's unique bus owner as PID 1/UID 0.</summary>
    internal static async Task<LinuxSystemdBackend> ConnectAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 || GetEffectiveUid() != 0)
            throw new EvidenceAdmissionException("ASEVD402", "The C# supervisor requires root on supported Linux x64.");
        var connection = new DBusConnection(new DBusConnectionOptions(BusAddress) { AutoConnect = false });
        return await SupervisionOperationJoin.CallAsync(AuthenticateAsync, connection.Dispose,
            closeOnCancellation: true).ConfigureAwait(false);

        async Task<LinuxSystemdBackend> AuthenticateAsync()
        {
            await SupervisionOperationJoin.RunAsync(Connect(connection), connection.Dispose, token).ConfigureAwait(false);
            var owner = await SupervisionOperationJoin.RunAsync(connection.CallMethodAsync(
                BusRequest(connection, "GetNameOwner", "org.freedesktop.systemd1"),
                static (message, _) => { RequireReply(message, BusName, "s"); return message.GetBodyReader().ReadString(); }),
                connection.Dispose, token).ConfigureAwait(false);
            ValidateManagerName(owner);
            foreach (var query in new[] { "GetConnectionUnixProcessID", "GetConnectionUnixUser" })
            {
                var value = await SupervisionOperationJoin.RunAsync(connection.CallMethodAsync(
                    BusRequest(connection, query, owner),
                    static (message, _) => { RequireReply(message, BusName, "u"); return message.GetBodyReader().ReadUInt32(); }),
                    connection.Dispose, token).ConfigureAwait(false);
                if (value != (query == "GetConnectionUnixProcessID" ? 1u : 0u)) throw InvalidControl();
            }
            return new(connection, owner);
        }
    }

    /// <summary>Reads the exact generated unit without using a shell or reusing a collected cgroup path.</summary>
    public async Task<LinuxUnitProperties> ReadUnitAsync(LinuxUnitName unit, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(unit);
        var path = await CallAsync(() => ManagerRequest("GetUnit", "s", unit.Value), "o",
            static message => message.GetBodyReader().ReadObjectPath().ToString(), token).ConfigureAwait(false);
        var result = await ReadPropertiesAsync(path, token).ConfigureAwait(false);
        if (result.Id != unit.Value) throw InvalidControl();
        return result;
    }

    /// <summary>Requests stop for one retained generated unit. A returned job path is not an exit receipt.</summary>
    internal async Task StopUnitAsync(LinuxUnitName unit, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(unit);
        _ = await CallAsync(() => ManagerRequest("StopUnit", "ss", unit.Value, "replace"), "o",
            static message => message.GetBodyReader().ReadObjectPath().ToString(), token).ConfigureAwait(false);
    }

    /// <summary>Closes this connection irrevocably; a fresh independent stop connection can be authenticated separately.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) _connection.Dispose();
    }

    /// <summary>Gets whether this connection has been irreversibly closed.</summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Retains and verifies an existing worker on this authenticated connection until it closes.</summary>
    public async Task ReferenceWorkerAsync(LinuxWorkerUnit recipe, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        _ = await CallAsync(() => ManagerRequest("RefUnit", "s", recipe.Unit.Value), "",
            static _ => true, token).ConfigureAwait(false);
        var path = await CallAsync(() => ManagerRequest("GetUnit", "s", recipe.Unit.Value), "o",
            static message => message.GetBodyReader().ReadObjectPath().ToString(), token).ConfigureAwait(false);
        ValidateManagerObjectPath(path, ManagerPath + "/unit/");
        var unit = await ReadInterfaceAsync(path, UnitInterface, token).ConfigureAwait(false);
        var service = await ReadInterfaceAsync(path, ServiceInterface, token).ConfigureAwait(false);
        RequireRecoveryIdentity(recipe, unit, service);
    }

    /// <summary>Checks that a newly retained worker still names the original owner and launch command.</summary>
    internal static void RequireRecoveryIdentity(LinuxWorkerUnit recipe, IReadOnlyDictionary<string, VariantValue> unit,
        IReadOnlyDictionary<string, VariantValue> service)
    {
        try
        {
            var dependencies = unit["BindsTo"];
            var commands = service["ExecStart"];
            if (unit["Id"].GetString() != recipe.Unit.Value
                || dependencies.Type != VariantValueType.Array || dependencies.ItemType != VariantValueType.String
                || dependencies.Count != 1 || dependencies.GetItem(0).GetString() != recipe.Owner.Value
                || commands.Type != VariantValueType.Array || commands.ItemType != VariantValueType.Struct || commands.Count != 1)
                throw InvalidControl();
            var command = commands.GetItem(0);
            if (command.Type != VariantValueType.Struct || command.Count != 10
                || command.GetItem(0).GetString() != recipe.Arguments[0] || command.GetItem(2).GetBool())
                throw InvalidControl();
            var arguments = command.GetItem(1);
            if (arguments.Type != VariantValueType.Array || arguments.ItemType != VariantValueType.String
                || arguments.Count != recipe.Arguments.Count) throw InvalidControl();
            for (var i = 0; i < arguments.Count; i++)
                if (arguments.GetItem(i).GetString() != recipe.Arguments[i]) throw InvalidControl();
            for (var i = 3; i < 7; i++) _ = command.GetItem(i).GetUInt64();
            _ = command.GetItem(7).GetUInt32();
            _ = command.GetItem(8).GetInt32();
            _ = command.GetItem(9).GetInt32();
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw InvalidControl();
        }
    }

    private async Task<LinuxUnitProperties> ReadPropertiesAsync(string path, CancellationToken token)
    {
        ValidateManagerObjectPath(path, ManagerPath + "/unit/");
        var unit = await ReadInterfaceAsync(path, UnitInterface, token).ConfigureAwait(false);
        var service = await ReadInterfaceAsync(path, ServiceInterface, token).ConfigureAwait(false);
        return LinuxUnitProperties.Parse(unit, service);
    }

    private Task<IReadOnlyDictionary<string, VariantValue>> ReadInterfaceAsync(string path, string @interface, CancellationToken token)
    {
        return CallAsync<IReadOnlyDictionary<string, VariantValue>>(Request, "a{sv}", static message =>
        {
            var reader = message.GetBodyReader();
            var end = reader.ReadDictionaryStart();
            var properties = new Dictionary<string, VariantValue>(StringComparer.Ordinal);
            while (reader.HasNext(end))
            {
                var name = reader.ReadString();
                ValidatePropertyName(name, properties.Count);
                if (!properties.TryAdd(name, reader.ReadVariantValue())) throw InvalidControl();
            }
            return new ReadOnlyDictionary<string, VariantValue>(properties);
        }, token);

        MessageBuffer Request()
        {
            using var writer = _connection.GetMessageWriter();
            writer.WriteMethodCallHeader(_manager, path, "org.freedesktop.DBus.Properties", "GetAll", "s");
            writer.WriteString(@interface);
            return writer.CreateMessage();
        }
    }

    private async Task<T> CallAsync<T>(Func<MessageBuffer> request, string signature, Func<Message, T> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _closed) != 0) throw InvalidControl();
        return await SupervisionOperationJoin.CallAsync(() =>
        {
            return SupervisionOperationJoin.RunAsync(() =>
            {
                var requestMessage = request();
                return _connection.CallMethodAsync(requestMessage, (message, _) =>
                {
                    RequireReply(message, _manager, signature);
                    return read(message);
                });
            }, Dispose, token);
        }, Dispose).ConfigureAwait(false);
    }

    private MessageBuffer ManagerRequest(string member, string signature, string? first = null,
        string? second = null, uint? processId = null)
    {
        using var writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(_manager, ManagerPath, ManagerInterface, member, signature);
        if (first is not null) writer.WriteString(first);
        if (second is not null) writer.WriteString(second);
        if (processId is { } pid) writer.WriteUInt32(pid);
        return writer.CreateMessage();
    }

    private static MessageBuffer BusRequest(DBusConnection connection, string member, string argument)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(BusName, BusPath, BusName, member, "s");
        writer.WriteString(argument);
        return writer.CreateMessage();
    }

    private static async Task<bool> Connect(DBusConnection connection)
    {
        await connection.ConnectAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>Checks a unique bus name as data; the caller must also authenticate its UID and PID.</summary>
    internal static void ValidateManagerName(string name)
    {
        if (name.Length is < 4 or > 255 || name[0] != ':') throw InvalidControl();
        var parts = name[1..].Split('.');
        if (parts.Length < 2 || parts.Any(static part => part.Length == 0 || part.Any(static c => c is < '0' or > '9')))
            throw InvalidControl();
    }

    /// <summary>Checks a systemd object path beneath the caller's fixed unit or job prefix.</summary>
    /// <remarks>The actual caller authenticates the sender and wire signature before passing its decoded object path.</remarks>
    internal static void ValidateManagerObjectPath(string path, string expectedPrefix)
    {
        if (!path.StartsWith(expectedPrefix, StringComparison.Ordinal)
            || path.Length > 4096 || path.Any(char.IsControl)) throw InvalidControl();
    }

    /// <summary>Checks a property name and the count of already retained properties before decoding its variant.</summary>
    internal static void ValidatePropertyName(string name, int retainedCount)
    {
        if (retainedCount >= 512 || name.Length is < 1 or > 128 || name.Any(char.IsControl)) throw InvalidControl();
    }

    private static void RequireReply(Message message, string sender, string signature)
    {
        RequireReplyField(message.SenderAsString, sender);
        RequireReplyField(message.SignatureAsString ?? string.Empty, signature);
    }

    /// <summary>Checks an exact reply header field without decoding the reply body.</summary>
    /// <remarks>The caller checks the sender before accessing the signature.</remarks>
    internal static void RequireReplyField(string? value, string expected)
    {
        if (value != expected) throw InvalidControl();
    }

    /// <summary>Creates a fixed backend failure without raw wire values or dependency exceptions.</summary>
    internal static EvidenceAdmissionException InvalidControl() =>
        new("ASEVD410", "The protected systemd operation or its response is invalid.");

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUid();
}
