namespace ForgeTrust.AppSurface.Testing;

/// <summary>File names and JSON records exchanged by the receipt settlement probe and its test controllers.</summary>
/// <remarks>
/// These types describe the test fixture's wire format. Controllers should still assert execution identity,
/// nonce, process lifetime, and receipt state independently. Heartbeats are newline-delimited JSON.
/// </remarks>
public static class ReceiptSettlementProtocol
{
    /// <summary>The holder's execution identity, nonce and client PID, published before releasing the client.</summary>
    public const string ChannelFile = "holder-channel.json";
    /// <summary>The holder's final settlement record.</summary>
    public const string HolderSettledFile = "holder-settled.json";
    /// <summary>The child client's launch record.</summary>
    public const string ClientFile = "child-client.json";
    /// <summary>The child client's completion record.</summary>
    public const string ClientCompletedFile = "child-client-completed.json";
    /// <summary>The append-only heartbeat log.</summary>
    public const string HeartbeatFile = "heartbeat.jsonl";
    /// <summary>The cooperative stop request, containing the execution ID and nonce separated by a pipe.</summary>
    public const string StopFile = "stop-child.txt";
    /// <summary>The heartbeat child's completion record.</summary>
    public const string HeartbeatCompletedFile = "heartbeat-completed.json";
    /// <summary>The independent root process identity record.</summary>
    public const string RootProcessFile = "root-process.json";
    /// <summary>The contender's factory-start sentinel.</summary>
    public const string FactoryFile = "factory-started.txt";
    /// <summary>The separate-domain factory-start sentinel.</summary>
    public const string FreshFactoryFile = "fresh-factory-started.txt";

    /// <summary>Formats the exact cooperative stop marker without trimming either value.</summary>
    /// <param name="executionId">The receipt execution identity.</param>
    /// <param name="nonce">The child session nonce.</param>
    /// <returns>The execution identity and nonce separated by a single pipe.</returns>
    public static string FormatStopMarker(string executionId, string nonce) => executionId + "|" + nonce;

    /// <summary>Identifies the launched client even when it fails before reporting its own startup.</summary>
    /// <param name="ExecutionId">The receipt execution identity.</param>
    /// <param name="Nonce">The child session nonce.</param>
    /// <param name="ClientProcessId">The process ID returned to the holder by the operating system.</param>
    public sealed record ChannelRecord(string ExecutionId, string Nonce, int ClientProcessId);

    /// <summary>Reports the holder's settlement and resulting receipt state.</summary>
    /// <param name="ChildExitCode">The child client exit code.</param>
    /// <param name="SessionSettled">Whether the child session settled.</param>
    /// <param name="Unknown">Whether the session state is unknown.</param>
    /// <param name="InFlightExecutionId">The remaining in-flight execution, if any.</param>
    /// <param name="PayloadDirectoryName">The remaining payload directory, if any.</param>
    public sealed record HolderSettlement(int ChildExitCode, bool SessionSettled, bool Unknown,
        string? InFlightExecutionId, string? PayloadDirectoryName);

    /// <summary>Identifies a launched child client.</summary>
    /// <param name="ProcessId">The child client process ID.</param>
    /// <param name="ExecutionId">The receipt execution identity.</param>
    /// <param name="Nonce">The child session nonce.</param>
    public sealed record ClientLaunch(int ProcessId, string ExecutionId, string Nonce);

    /// <summary>Reports the child client's heartbeat result.</summary>
    /// <param name="ProcessId">The child client process ID.</param>
    /// <param name="ExecutionId">The receipt execution identity.</param>
    /// <param name="Nonce">The child session nonce.</param>
    /// <param name="HeartbeatExitCode">The observed heartbeat exit code.</param>
    /// <param name="ChannelFailure">The channel exception type, if one was observed.</param>
    public sealed record ClientCompletion(int ProcessId, string ExecutionId, string Nonce,
        int HeartbeatExitCode, string? ChannelFailure);

    /// <summary>One heartbeat from the independently enrolled child.</summary>
    /// <param name="ProcessId">The heartbeat process ID.</param>
    /// <param name="ExecutionId">The receipt execution identity.</param>
    /// <param name="Nonce">The child session nonce.</param>
    /// <param name="Sequence">The increasing heartbeat sequence.</param>
    /// <param name="ObservedAt">The UTC observation time.</param>
    public sealed record Heartbeat(int ProcessId, string ExecutionId, string Nonce, int Sequence, DateTimeOffset ObservedAt);

    /// <summary>Reports cooperative heartbeat completion.</summary>
    /// <param name="ProcessId">The heartbeat process ID.</param>
    /// <param name="ExecutionId">The receipt execution identity.</param>
    /// <param name="Nonce">The child session nonce.</param>
    /// <param name="FinalSequence">The final heartbeat sequence count.</param>
    /// <param name="ExitCode">The heartbeat exit code, which defaults to zero.</param>
    public sealed record HeartbeatCompletion(int ProcessId, string ExecutionId, string Nonce, int FinalSequence, int ExitCode = 0);

    /// <summary>Identifies the independent root process.</summary>
    /// <param name="ProcessId">The root process ID.</param>
    public sealed record RootProcess(int ProcessId);
}
