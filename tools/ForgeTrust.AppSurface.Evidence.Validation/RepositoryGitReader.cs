using System.Buffers;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.RepositoryTooling;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Runs bounded Git queries with the validator's environment, deadline and pipe cleanup.</summary>
/// <remarks>Use the byte reader for ordinary queries. Custom readers must keep draining stdout on
/// failure until cleanup is confirmed. Keep worktree and committed-tree policy in their callers.</remarks>
internal static class RepositoryGitReader
{
    /// <summary>The shared 16 MiB limit for ordinary Git output and buffered batch inputs.</summary>
    internal const int MaximumOutputBytes = 16 * 1024 * 1024;
    private const int MaximumErrorBytes = 64 * 1024;
    private const int GitDeadlineSeconds = 30;
    private static readonly TimeSpan GitShutdownTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Git paths and text must decode without replacement characters.</summary>
    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Checks whether a value is a full hexadecimal SHA-1 or SHA-256 object ID.</summary>
    internal static bool IsFullObjectId(string? value) => value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);

    /// <summary>Validates and normalizes a full commit or blob ID. Abbreviations and symbolic refs are rejected.</summary>
    internal static string RequireObjectId(string? value) => IsFullObjectId(value)
        ? value!.ToLowerInvariant()
        : throw new FormatException("Git object ID must contain exactly 40 or 64 hexadecimal characters.");

    /// <summary>Requires a normalized repository-relative path without unsafe segments.</summary>
    internal static string ValidatePath(string path)
    {
        if (path.Length == 0 || path[0] == '/' || path.Contains('\\') || path.Trim() != path
            || path.Any(char.IsControl) || path.Split('/').Any(s => s is "" or "." or ".."))
            throw new FormatException("Git path is not a safe normalized repository-relative path.");
        return path;
    }

    /// <summary>Decodes complete NUL-delimited UTF-8 fields. Callers validate the path portion of each record.</summary>
    internal static List<string> ParseFields(ReadOnlySpan<byte> data)
    {
        var fields = new List<string>();
        var start = 0;
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] != 0) continue;
            try { fields.Add(StrictUtf8.GetString(data[start..i])); }
            catch (DecoderFallbackException exception) { throw new FormatException("Git path is not valid UTF-8.", exception); }
            start = i + 1;
        }
        if (start != data.Length) throw new FormatException("Git NUL-delimited output is truncated.");
        return fields;
    }

    /// <summary>Reads an ordinary Git command with the standard output limit and requires a successful exit.</summary>
    internal static Task<byte[]> GitBytes(string root, CancellationToken ct, params string[] args) =>
        RunGitAsync(root, args, ct, CaptureGitOutputAsync);

    /// <summary>Default bounded stdout reader. Cancels the command on overflow and drains the pipe through cleanup.</summary>
    internal static async Task<GitOutput> CaptureGitOutputAsync(Stream stream, CancellationTokenSource command, CancellationToken captureToken) =>
        new(await ReadBoundedAsync(stream, MaximumOutputBytes, command.Cancel, captureToken));

    private static async Task WriteGitInputAsync(Process process, ReadOnlyMemory<byte> input, CancellationToken token)
    {
        if (!input.IsEmpty)
            await process.StandardInput.BaseStream.WriteAsync(input, token);
        process.StandardInput.Close();
    }

    /// <summary>Runs a Git query with a bounded reader, optionally sending stdin and accepting exit code one.</summary>
    /// <param name="root">Working directory of the Git process.</param>
    /// <param name="args">Individual Git argument tokens.</param>
    /// <param name="ct">Cancels the command, leaving cleanup time to confirm pipe closure.</param>
    /// <param name="readOutput">Reads stdout with the command and independent capture lifetimes.</param>
    /// <param name="writeBatchRequests">Optional streaming cat-file writer. Takes precedence over buffered input.</param>
    /// <param name="exitOneIsSuccess">Accept status one only for commands that define it as a result.</param>
    /// <param name="standardInput">Buffered request, empty by default. The writer closes stdin after sending it.</param>
    /// <returns>Complete captured bytes after Git exits and both pipes close.</returns>
    internal static async Task<byte[]> RunGitAsync(string root, string[] args, CancellationToken ct,
        Func<Stream, CancellationTokenSource, CancellationToken, Task<GitOutput>> readOutput,
        Func<Process, CancellationToken, Task>? writeBatchRequests = null, bool exitOneIsSuccess = false,
        ReadOnlyMemory<byte> standardInput = default)
    {
        ct.ThrowIfCancellationRequested();
        using var process = CreateGitProcess(root, args);
        if (!process.Start()) throw new InvalidOperationException("Could not start Git.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var captureCancellation = new CancellationTokenSource();
        timeout.CancelAfter(TimeSpan.FromSeconds(GitDeadlineSeconds));
        // Keep observing output until shutdown confirms closure, even after the command is canceled.
        var output = readOutput(process.StandardOutput.BaseStream, timeout, captureCancellation.Token);
        var error = ReadBoundedAsync(process.StandardError.BaseStream, MaximumErrorBytes, timeout.Cancel, captureCancellation.Token);
        var input = writeBatchRequests?.Invoke(process, timeout.Token) ?? WriteGitInputAsync(process, standardInput, timeout.Token);
        var completion = Task.WhenAll(
            CancelOnPipeFailureAsync(output, timeout),
            CancelOnPipeFailureAsync(input, timeout),
            CancelOnPipeFailureAsync(error, timeout),
            process.WaitForExitAsync(timeout.Token));
        try
        {
            await completion.WaitAsync(timeout.Token);
            var captured = await output;
            captured.ParseFailure?.Throw();
            var (bytes, stderr) = RequireCompleteOutput(captured.Bytes, await error);
            if (process.ExitCode != 0 && !(exitOneIsSuccess && process.ExitCode == 1))
            {
                var command = writeBatchRequests is null ? "command" : "cat-file";
                throw new InvalidOperationException($"Git {command} failed: " + StrictUtf8.GetString(stderr));
            }
            return bytes;
        }
        catch (Exception failure)
        {
            var commandCanceled = timeout.IsCancellationRequested;
            timeout.Cancel();
            // Shutdown confirms both reader tasks have completed before their results are consumed.
            await EvidenceProcessShutdown.ConfirmAsync(process, [output, error], GitShutdownTimeout);
            try { await completion.WaitAsync(GitShutdownTimeout); }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                // Observe the pipe tasks before surfacing the original command or parsing failure.
            }
            ct.ThrowIfCancellationRequested();
            var captured = await output;
            if (captured.ParseFailure?.SourceException is not OperationCanceledException)
                captured.ParseFailure?.Throw();
            if (input.IsFaulted) await input;
            RequireCompleteOutput(captured.Bytes, await error);
            if (failure is OperationCanceledException && commandCanceled)
            {
                var operation = writeBatchRequests is null ? "collection" : "object materialization";
                throw new TimeoutException($"Git {operation} exceeded its {GitDeadlineSeconds}-second deadline.", failure);
            }
            throw;
        }
        finally
        {
            captureCancellation.Cancel();
        }
    }

    /// <summary>Captured stdout or a deferred parser failure. Null bytes indicate that capture exceeded its limit.</summary>
    internal sealed record GitOutput(byte[]? Bytes, ExceptionDispatchInfo? ParseFailure = null);

    private static (byte[] Output, byte[] Error) RequireCompleteOutput(byte[]? output, byte[]? error)
    {
        if (output is null || error is null)
            throw new InvalidOperationException("Git output exceeded its configured size limit.");
        return (output, error);
    }

    private static async Task CancelOnPipeFailureAsync(Task pipe, CancellationTokenSource lifetime)
    {
        try
        {
            await pipe;
        }
        catch
        {
            // Interrupt the other pipes and the process wait so the runner can settle them.
            if (!lifetime.IsCancellationRequested) lifetime.Cancel();
            throw;
        }
    }

    private static Process CreateGitProcess(string root, params string[] args)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        // Machine-readable evidence must not inherit presentation or fsmonitor settings from dotfiles.
        foreach (var setting in new[]
        {
            "core.fsmonitor=false", "color.diff=false",
            "diff.mnemonicPrefix=false", "diff.noprefix=false", "diff.srcPrefix=a/", "diff.dstPrefix=b/",
        })
        {
            process.StartInfo.ArgumentList.Add("-c");
            process.StartInfo.ArgumentList.Add(setting);
        }
        if (!OperatingSystem.IsWindows() && args is ["diff" or "status", ..])
        {
            // Honor the actual executable bit on Unix; Windows does not expose Unix modes.
            process.StartInfo.ArgumentList.Add("-c");
            process.StartInfo.ArgumentList.Add("core.filemode=true");
        }
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        foreach (var name in RepositoryGitEnvironment.RepositoryOverrides)
            process.StartInfo.Environment.Remove(name);
        process.StartInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        return process;
    }

    /// <summary>Captures bounded Git output, continuing to discard excess bytes until end-of-stream.</summary>
    /// <param name="stream">The redirected Git output stream.</param>
    /// <param name="maximumBytes">Maximum accepted payload size.</param>
    /// <param name="onOverflow">Signals the first overflow while capture continues draining the pipe.</param>
    /// <param name="captureCancellationToken">Independent capture cancellation after cleanup is checked.</param>
    /// <returns>The captured bytes, or null when the limit was exceeded and the pipe has closed.</returns>
    internal static async Task<byte[]?> ReadBoundedAsync(Stream stream, int maximumBytes,
        Action onOverflow, CancellationToken captureCancellationToken)
    {
        using var bytes = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        var limitExceeded = false;
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), captureCancellationToken);
                if (read == 0) return limitExceeded ? null : bytes.ToArray();
                if (limitExceeded) continue;
                if (bytes.Length + read > maximumBytes)
                {
                    // Preserve the overflow failure while leaving the reader alive to observe closure.
                    limitExceeded = true;
                    onOverflow();
                    continue;
                }
                bytes.Write(buffer, 0, read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
