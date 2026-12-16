using System.Reflection;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Actually retained protected request and deployment, before unit or admission construction.</summary>
/// <remarks>
/// The private native factory checks root Linux ownership and binds the currently executing runtime/entry.
/// It does not prove pre-CLR environment sanitation, owner activation, accounts or consumer acceptance.
/// The caller must finish those checks and arm external termination before starting any worker.
/// Readers/start operations must be joined before disposal; this object cannot be reconstructed from JSON.
/// </remarks>
internal sealed class EvidenceProtectedLaunchInput : IDisposable
{
    private readonly List<LinuxProtectedNode> _requestNodes;
    private readonly LinuxProtectedNode _requestFile;
    private readonly string _requestHash;
    private readonly LinuxProtectedDeployment _tool;
    private readonly LinuxProtectedDeployment _runtime;
    private readonly Lifetime _lifetime;

    private EvidenceProtectedLaunchInput(string requestPath, EvidenceSupervisorRequest request, List<LinuxProtectedNode> requestNodes,
        LinuxProtectedNode requestFile, LinuxProtectedDeployment tool, LinuxProtectedDeployment runtime,
        LinuxInputDeadline deadline, string requestHash, string entryHash, string policyHash)
    {
        RequestPath = requestPath; Request = request; _requestNodes = requestNodes; _requestFile = requestFile; _requestHash = requestHash;
        _tool = tool; _runtime = runtime; _lifetime = new Lifetime(deadline);
        EntrySha256 = entryHash; PolicySha256 = policyHash;
    }

    /// <summary>Gets copied launch metadata; it remains data, not worker admission.</summary>
    internal EvidenceSupervisorRequest Request { get; }
    /// <summary>Gets the actual retained request pathname, for binding the owner's fixed command.</summary>
    internal string RequestPath { get; }
    /// <summary>Gets SHA-256 measured from the retained managed entry in the complete tool inventory.</summary>
    internal string EntrySha256 { get; }
    /// <summary>Gets SHA-256 measured from the retained protected policy file.</summary>
    internal string PolicySha256 { get; }

    /// <summary>Gets the unexpired remainder of the original retained input lifetime.</summary>
    internal TimeSpan Remaining => _lifetime.Remaining;

    /// <summary>Samples the original input remainder and its monotonic timestamp together.</summary>
    /// <remarks>This reads the unchanged input deadline and cannot create a fresh allowance.</remarks>
    internal (long StartedAt, TimeSpan Remaining) SampleRemaining() => _lifetime.SampleRemaining();

    /// <summary>Shares one monotonic deadline and sticky close/expiry state across all reads.</summary>
    /// <remarks>Holds no input, descriptor or owner. Only the private factory binds this to a deployment.</remarks>
    internal sealed class Lifetime(LinuxInputDeadline deadline)
    {
        private int _closed;
        private int _expired;

        /// <summary>Gets the unchanged original deadline for bounded native operations.</summary>
        internal LinuxInputDeadline Deadline { get; } = deadline;

        /// <summary>Rejects closed or expired inputs without giving later reads a fresh allowance.</summary>
        internal TimeSpan Remaining
        {
            get => SampleRemaining().Remaining;
        }

        /// <summary>Returns the same clock sample used to calculate the unchanged input deadline remainder.</summary>
        internal (long StartedAt, TimeSpan Remaining) SampleRemaining()
        {
            if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _expired) != 0)
                throw LinuxProtectedDeployment.InvalidDeployment();
            var startedAt = TimeProvider.System.GetTimestamp();
            var remaining = Deadline.Allowance - TimeProvider.System.GetElapsedTime(Deadline.StartedAt, startedAt);
            if (remaining > TimeSpan.Zero) return (startedAt, remaining);
            Interlocked.Exchange(ref _expired, 1);
            throw LinuxProtectedDeployment.InvalidDeployment();
        }

        /// <summary>Closes further use before the first caller releases the original descriptors.</summary>
        internal bool TryClose() => Interlocked.Exchange(ref _closed, 1) == 0;
    }

    /// <summary>Opens the real protected request and full deployment trees, binding the executing image.</summary>
    /// <param name="requestPath">Canonical absolute protected request, at most 64 KiB with root-only write ownership.</param>
    /// <param name="token">Existing external owner/start deadline; cancellation never returns an ownership receipt.</param>
    /// <returns>Retained native inputs only; supervisor unit/bootstrap checks remain mandatory.</returns>
    internal static EvidenceProtectedLaunchInput Open(string requestPath, CancellationToken token)
    {
        var clock = TimeProvider.System;
        var startedAt = clock.GetTimestamp();
        var startedUtc = clock.GetUtcNow();
        var nodes = new List<LinuxProtectedNode>();
        LinuxProtectedDeployment? tool = null;
        LinuxProtectedDeployment? runtime = null;
        try
        {
            LinuxProtectedDeployment.ValidateAbsolute(requestPath);
            token.ThrowIfCancellationRequested();
            LinuxProtectedDeployment.EnsureOpenFileDescriptorCapacity();
            var file = LinuxProtectedNode.OpenAbsolute(requestPath, false, false,
                EvidenceSupervisorRequest.MaximumRequestBytes, nodes, token);
            var bytes = file.ReadRequest(token);
            var requestHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            var request = EvidenceSupervisorRequest.Parse(bytes);
            var allowance = request.JobDeadlineUtc - startedUtc;
            RequireLaunchWindow(allowance, clock.GetElapsedTime(startedAt));
            RequireExecutingImage(request.RuntimeHost, request.EntryPath, Environment.ProcessPath,
                Assembly.GetEntryAssembly()?.Location);
            var deadline = new LinuxInputDeadline(startedAt, allowance);
            deadline.Check(token);
            tool = LinuxProtectedDeployment.Open(request.ToolRoot, token, deadline);
            runtime = request.RuntimeRoot == request.ToolRoot ? tool : LinuxProtectedDeployment.Open(request.RuntimeRoot, token, deadline);
            _ = runtime.RequireFile(Relative(request.RuntimeRoot, request.RuntimeHost), executable: true);
            var entryHash = tool.RequireFile(Relative(request.ToolRoot, request.EntryPath));
            var policyHash = tool.RequireFile(Relative(request.ToolRoot, request.PolicyFile));
            if (request.DiffFile is not null)
                LinuxProtectedDeployment.RequireDigest(tool.RequireFile(Relative(request.ToolRoot, request.DiffFile)), request.DiffSha256);
            var result = new EvidenceProtectedLaunchInput(requestPath, request, nodes, file, tool, runtime,
                deadline, requestHash, entryHash, policyHash);
            result.Recheck(token);
            tool = runtime = null; // Ownership transfers only after every final recheck.
            return result;
        }
        catch (OperationCanceledException) { runtime?.Dispose(); tool?.Dispose(); LinuxProtectedDeployment.Close(nodes); throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException
            or ArgumentException or EvidenceAdmissionException)
        {
            runtime?.Dispose(); tool?.Dispose(); LinuxProtectedDeployment.Close(nodes);
            throw LinuxProtectedDeployment.InvalidDeployment();
        }
    }

    /// <summary>Rechecks request/deployment names, metadata and bytes plus the original final deadline.</summary>
    internal void Recheck(CancellationToken token)
    {
        _ = Remaining;
        foreach (var node in _requestNodes) { token.ThrowIfCancellationRequested(); _ = Remaining; node.Recheck(); }
        LinuxProtectedDeployment.RequireDigest(_requestFile.Hash(token, _lifetime.Deadline), _requestHash);
        _tool.Recheck(token);
        if (!ReferenceEquals(_tool, _runtime)) _runtime.Recheck(token);
        token.ThrowIfCancellationRequested();
        _ = Remaining;
    }

    /// <summary>Reads copied, counted bytes of only the root-selected retained policy, bound to its measured SHA.</summary>
    /// <remarks>No subject policy is imported and no planner/admission capability is constructed.</remarks>
    internal byte[] ReadPolicyBytes(CancellationToken token) =>
        ReadSelectedBytes(Request.PolicyFile, PolicySha256, token);

    /// <summary>Reads only the retained protected diff when declared; null remains absence, not an empty fabricated diff.</summary>
    internal byte[]? ReadDiffBytes(CancellationToken token) => ReadDeclaredDiffBytes(Request.DiffFile,
        Request.DiffSha256, (path, digest) => ReadSelectedBytes(path, digest, token));

    /// <summary>Returns the declared diff through its retained-byte reader, preserving an absent diff as null.</summary>
    internal static byte[]? ReadDeclaredDiffBytes(string? path, string? digest, Func<string, string, byte[]> read)
    {
        if (path is null) return null;
        if (digest is null) throw LinuxProtectedDeployment.InvalidDeployment();
        return read(path, digest);
    }

    private byte[] ReadSelectedBytes(string path, string digest, CancellationToken token)
    {
        Recheck(token);
        var bytes = _tool.ReadFile(Relative(Request.ToolRoot, path), token, _lifetime.Deadline);
        RequireSelectedDigest(bytes, digest);
        Recheck(token);
        return bytes;
    }

    /// <summary>Requires copied selected bytes to match the digest authenticated from the launch request.</summary>
    internal static void RequireSelectedDigest(byte[] bytes, string digest)
    {
        LinuxProtectedDeployment.RequireDigest(EvidenceDigest.Sha256(bytes), digest);
    }

    /// <summary>Checks the original request deadline against its bounded startup allowance.</summary>
    internal static void RequireLaunchWindow(TimeSpan allowance, TimeSpan elapsed)
    {
        if (allowance <= TimeSpan.Zero || allowance > SupervisionTimeLimits.Job || elapsed >= allowance)
            throw LinuxProtectedDeployment.InvalidDeployment();
    }

    /// <summary>Checks that sampled process and entry image paths match the protected request.</summary>
    internal static void RequireExecutingImage(string runtimeHost, string entryPath,
        string? processPath, string? entryLocation)
    {
        if (processPath != runtimeHost || entryLocation != entryPath)
            throw LinuxProtectedDeployment.InvalidDeployment();
    }

    /// <summary>Closes inputs after all readers and accepted/pending unit-start operations have joined.</summary>
    public void Dispose()
    {
        if (!_lifetime.TryClose()) return;
        _runtime.Dispose();
        if (!ReferenceEquals(_tool, _runtime)) _tool.Dispose();
        LinuxProtectedDeployment.Close(_requestNodes);
    }

    /// <summary>Gets a selected relative path only when it is beneath the supplied root.</summary>
    internal static string Relative(string root, string path)
    {
        if (!path.StartsWith(root + "/", StringComparison.Ordinal)) throw LinuxProtectedDeployment.InvalidDeployment();
        return path[(root.Length + 1)..];
    }
}
