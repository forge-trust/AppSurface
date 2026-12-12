using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>
/// Reads a project's <c>dotnet-test.log</c> as bounded console text that keeps failed tests visible.
/// </summary>
/// <remarks>
/// A log of at most <see cref="MaximumCharacters"/> characters is returned unchanged. A longer log becomes its first
/// <see cref="HeadCharacters"/> characters, the failed tests found in the omitted middle, and its last
/// <see cref="TailCharacters"/> characters. With per-test logging a plain prefix is mostly passing results, so it can
/// hide the reason a run failed.
/// <para>
/// Failures are recognized from the English VSTest console logger result lines (<c>  Failed Name [12 ms]</c>, or
/// <c>  Failed Name</c> directly followed by <c>  Error Message:</c>). A failure ends at the next timed result, at the
/// next untimed result that has an error message, at an untimed passed or skipped result after the stack trace, or at
/// the run totals. The console log is used rather than managed JUnit results because it exists for every run; JUnit
/// output is opt-in. Pitfall: localized output, custom loggers, and testhost crashes may contain no recognizable result
/// line. The text then says so, and the head and tail are the only evidence.
/// </para>
/// <para>
/// The file is streamed, so memory use does not grow with log size. It is read twice when truncated, because
/// the tail position must be known to avoid repeating failures that the tail already shows. Call this only after the
/// test process has stopped writing.
/// </para>
/// </remarks>
internal static partial class CoverageRunLogReplay
{
    /// <summary>Largest log, in characters, that is replayed unchanged, and the log-text budget for a truncated replay.</summary>
    internal const int MaximumCharacters = 80_000;

    /// <summary>Characters kept from the start of a truncated log.</summary>
    internal const int HeadCharacters = 10_000;

    /// <summary>Characters kept from the end of a truncated log, where run totals and crash reasons appear.</summary>
    internal const int TailCharacters = 30_000;

    /// <summary>Combined budget for failed-test blocks with error and stack detail.</summary>
    internal const int FailureDetailCharacters = 32_000;

    /// <summary>
    /// Combined budget for names of failed tests whose detail no longer fits. It is the remainder, so all parts of a
    /// truncated replay always add up to <see cref="MaximumCharacters"/>. Raising another part lowers this one.
    /// </summary>
    internal const int FailureNameCharacters = MaximumCharacters - HeadCharacters - TailCharacters - FailureDetailCharacters;

    /// <summary>Budget for one failed-test block, so one large failure cannot hide the others.</summary>
    internal const int FailureBlockCharacters = 4_000;

    /// <summary>Longest line kept in a failed-test block. The header, label, and first message line always fit one block.</summary>
    internal const int FailureLineCharacters = 1_000;

    /// <summary>Stable marker written where a truncated log starts omitting text.</summary>
    internal const string TruncationMarker = "[log truncated; see full log on disk]";

    /// <summary>Text kept from the end of an overlong line, enough to hold any VSTest duration suffix.</summary>
    private const int LineSuffixCharacters = 64;

    private const string LineTruncationMarker = " [line truncated]";
    private const string BlockTruncationMarker = "  [failure detail truncated; see full log on disk]";

    /// <summary>
    /// Reads the console replay text for one log.
    /// </summary>
    /// <param name="logFile">Existing UTF-8 log, or a log with a byte order mark.</param>
    /// <param name="cancellationToken">Cancels file reads.</param>
    /// <returns>
    /// The unchanged log when it fits; otherwise a newline-terminated excerpt with explicit omission markers. The excerpt
    /// holds at most <see cref="MaximumCharacters"/> characters of log text, plus markers and line endings.
    /// </returns>
    /// <exception cref="IOException">The log cannot be opened or read.</exception>
    internal static async Task<string> ReadAsync(string logFile, CancellationToken cancellationToken)
    {
        var buffer = new char[MaximumCharacters + 1];
        long total = 0;
        using (var reader = OpenLog(logFile))
        {
            var prefix = await reader.ReadBlockAsync(buffer.AsMemory(), cancellationToken);
            if (prefix <= MaximumCharacters)
            {
                return new string(buffer, 0, prefix);
            }

            for (var read = prefix; read > 0; read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken))
            {
                total += read;
            }
        }

        var tailStart = total - TailCharacters;
        var head = new StringBuilder(HeadCharacters);
        var tail = new StringBuilder(TailCharacters);
        var failures = new FailureCollector(HeadCharacters, tailStart);
        var lines = new LogLineSplitter(failures.Process);
        using (var reader = OpenLog(logFile))
        {
            long position = 0;
            int read;
            while ((read = await reader.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, total - position)),
                cancellationToken)) > 0)
            {
                var chunk = buffer.AsSpan(0, read);
                head.Append(chunk[..Math.Min(read, HeadCharacters - head.Length)]);
                tail.Append(chunk[(int)Math.Clamp(tailStart - position, 0, read)..]);
                lines.Append(chunk);
                position += read;
            }
        }

        lines.Complete();
        failures.Complete(total);
        return Format(head, tail, failures, total);
    }

    private static StreamReader OpenLog(string logFile) =>
        new(File.OpenRead(logFile), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

    private static string Format(StringBuilder head, StringBuilder tail, FailureCollector failures, long total)
    {
        var text = new StringBuilder(MaximumCharacters)
            .Append(head).AppendLine()
            .AppendLine(TruncationMarker)
            .AppendLine(CultureInfo.InvariantCulture, $"[omitted {total - HeadCharacters - TailCharacters} of {total} characters between the first {HeadCharacters} and last {TailCharacters}]");
        if (failures.Count == 0)
        {
            text.AppendLine("[no failed test results recognized in the omitted text]");
        }
        else
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"[failed test results from the omitted text: {failures.Count}]")
                .Append(failures.Details);
            if (failures.NameOnlyCount > 0)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"[failed test results without detail because the replay limit was reached: {failures.NameOnlyCount}]")
                    .Append(failures.Names);
            }

            if (failures.UnlistedCount > 0)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"[additional failed test results not listed: {failures.UnlistedCount}]");
            }
        }

        return text
            .AppendLine(CultureInfo.InvariantCulture, $"[last {TailCharacters} characters of the log]")
            .Append(tail).AppendLine()
            .ToString();
    }

    [GeneratedRegex(@"^  (?<outcome>Passed|Failed|Skipped) .+?(?<duration> \[(?:< )?\d+ (?:ms|s|m|h|d)(?: \d+ (?:ms|s|m|h))*\])?$", RegexOptions.CultureInvariant)]
    private static partial Regex ResultLine();

    /// <summary>
    /// Classifies one line of VSTest console output. All knowledge of that format belongs here.
    /// </summary>
    /// <param name="text">Line text without its line terminator. A clipped line must still include its original suffix, which holds the duration.</param>
    /// <returns>The line's role. Untimed results are only candidates, because assertion text can look the same.</returns>
    private static LogLineKind Classify(string text)
    {
        var result = ResultLine().Match(text);
        if (result.Success)
        {
            var failed = result.Groups["outcome"].ValueSpan is "Failed";
            return result.Groups["duration"].Success
                ? failed ? LogLineKind.Failure : LogLineKind.OtherResult
                : failed ? LogLineKind.UntimedFailure : LogLineKind.UntimedOtherResult;
        }

        return text switch
        {
            "  Error Message:" => LogLineKind.ErrorMessageLabel,
            "  Stack Trace:" => LogLineKind.StackTraceLabel,
            _ when text.StartsWith("Test Run ", StringComparison.Ordinal) || text.StartsWith("Total tests: ", StringComparison.Ordinal) => LogLineKind.RunTotals,
            _ => LogLineKind.Text,
        };
    }

    /// <summary>Role of one line in VSTest console output.</summary>
    private enum LogLineKind
    {
        /// <summary>Any line without a recognized role.</summary>
        Text,

        /// <summary>Failed result with a duration.</summary>
        Failure,

        /// <summary>Passed or skipped result with a duration.</summary>
        OtherResult,

        /// <summary>Possible failed result without a duration.</summary>
        UntimedFailure,

        /// <summary>Possible passed or skipped result without a duration.</summary>
        UntimedOtherResult,

        /// <summary>Label before a result's error message or skip reason.</summary>
        ErrorMessageLabel,

        /// <summary>Label before a result's stack trace.</summary>
        StackTraceLabel,

        /// <summary>Run outcome or totals that follow all results.</summary>
        RunTotals,
    }

    /// <summary>One bounded log line.</summary>
    /// <param name="Text">Text to show, with a marker when the line was longer than <see cref="FailureLineCharacters"/>.</param>
    /// <param name="Kind">Role of the original line.</param>
    /// <param name="Start">Character offset of the line in the log.</param>
    private readonly record struct LogLine(string Text, LogLineKind Kind, long Start);

    /// <summary>
    /// Splits decoded log chunks into lines while keeping at most <see cref="FailureLineCharacters"/> characters of each.
    /// </summary>
    /// <param name="onLine">Receives every line in order.</param>
    private sealed class LogLineSplitter(Action<LogLine> onLine)
    {
        private readonly StringBuilder _line = new(FailureLineCharacters);
        private string _lineSuffix = string.Empty;
        private bool _truncated;
        private long _start;
        private long _position;

        /// <summary>Consumes the next decoded characters of the log.</summary>
        /// <param name="characters">Characters that directly follow the previous call's characters.</param>
        public void Append(ReadOnlySpan<char> characters)
        {
            while (!characters.IsEmpty)
            {
                var newline = characters.IndexOf('\n');
                var segment = newline < 0 ? characters : characters[..newline];
                var kept = Math.Min(segment.Length, FailureLineCharacters - _line.Length);
                _line.Append(segment[..kept]);
                var overflow = segment[kept..];
                if (!overflow.IsEmpty)
                {
                    // A CRLF carriage return that falls just past the limit is not lost text.
                    _truncated |= !overflow.TrimEnd('\r').IsEmpty;
                    var suffix = string.Concat(_lineSuffix, overflow[^Math.Min(overflow.Length, LineSuffixCharacters)..]);
                    _lineSuffix = suffix[^Math.Min(suffix.Length, LineSuffixCharacters)..];
                }

                _position += segment.Length;
                if (newline < 0)
                {
                    return;
                }

                _position++;
                Complete();
                characters = characters[(newline + 1)..];
            }
        }

        /// <summary>Emits the current line. Call once more after the last chunk for an unterminated line.</summary>
        public void Complete()
        {
            var line = _line.ToString();
            // Classify with the original suffix, because a long test name pushes its duration past the kept text.
            var kind = Classify(string.Concat(line, _lineSuffix).TrimEnd('\r'));
            var text = _truncated
                ? string.Concat(line.AsSpan(0, FailureLineCharacters - LineTruncationMarker.Length), LineTruncationMarker)
                : line.TrimEnd('\r');
            onLine(new LogLine(text, kind, _start));

            _start = _position;
            _truncated = false;
            _lineSuffix = string.Empty;
            _line.Clear();
        }
    }

    /// <summary>
    /// Collects bounded failed-test blocks that neither the replayed head nor the replayed tail shows in full.
    /// </summary>
    /// <param name="headEnd">Offset after the replayed head. Blocks that end by here are already visible.</param>
    /// <param name="tailStart">Offset of the replayed tail. Blocks that start from here are already visible.</param>
    private sealed class FailureCollector(long headEnd, long tailStart)
    {
        private readonly StringBuilder _block = new(FailureBlockCharacters);
        private LogLine? _pendingResult;
        private string? _header;
        private bool _blockTruncated;
        private bool _stackTraceSeen;

        /// <summary>Gets failed-test blocks that fit the detail budget.</summary>
        public StringBuilder Details { get; } = new();

        /// <summary>Gets result lines of failed tests that only fit the name budget.</summary>
        public StringBuilder Names { get; } = new();

        /// <summary>Gets the number of collected failures, whether or not they were retained.</summary>
        public int Count { get; private set; }

        /// <summary>Gets the number of failures retained by name only.</summary>
        public int NameOnlyCount { get; private set; }

        /// <summary>Gets the number of failures that fit neither budget.</summary>
        public int UnlistedCount { get; private set; }

        /// <summary>Processes the next log line.</summary>
        /// <param name="line">Line that directly follows the previous call's line.</param>
        public void Process(LogLine line)
        {
            SettlePendingResult(line.Kind);
            switch (line.Kind)
            {
                case LogLineKind.Failure:
                    EndBlock(line.Start);
                    StartBlock(line);
                    break;
                case LogLineKind.OtherResult or LogLineKind.RunTotals:
                case LogLineKind.UntimedOtherResult when _stackTraceSeen:
                    EndBlock(line.Start);
                    break;
                case LogLineKind.UntimedFailure or LogLineKind.UntimedOtherResult:
                    _pendingResult = line;
                    break;
                default:
                    _stackTraceSeen |= _header is not null && line.Kind == LogLineKind.StackTraceLabel;
                    AppendToBlock(line.Text);
                    break;
            }
        }

        /// <summary>Closes the open block after the last line.</summary>
        /// <param name="end">Offset after the last character of the log.</param>
        public void Complete(long end)
        {
            SettlePendingResult(LogLineKind.Text);
            EndBlock(end);
        }

        /// <summary>Uses the next line to tell an untimed result from assertion text such as "  Failed to connect".</summary>
        /// <remarks>VSTest omits the duration when the adapter reports none.</remarks>
        private void SettlePendingResult(LogLineKind next)
        {
            if (_pendingResult is not { } pending)
            {
                return;
            }

            _pendingResult = null;
            if (next != LogLineKind.ErrorMessageLabel)
            {
                AppendToBlock(pending.Text);
                return;
            }

            EndBlock(pending.Start);
            if (pending.Kind == LogLineKind.UntimedFailure)
            {
                StartBlock(pending);
            }
        }

        private void StartBlock(LogLine header)
        {
            if (header.Start >= tailStart)
            {
                return;
            }

            _header = header.Text;
            AppendToBlock(header.Text);
        }

        private void AppendToBlock(string line)
        {
            if (_header is null || _blockTruncated)
            {
                return;
            }

            if (_block.Length + line.Length + BlockTruncationMarker.Length + (2 * Environment.NewLine.Length) > FailureBlockCharacters)
            {
                _blockTruncated = true;
                line = BlockTruncationMarker;
            }

            _block.AppendLine(line);
        }

        private void EndBlock(long end)
        {
            if (_header is not null && end > headEnd)
            {
                Count++;
                var detail = _block.ToString().TrimEnd();
                if (!TryAppend(Details, detail, FailureDetailCharacters))
                {
                    if (TryAppend(Names, _header, FailureNameCharacters))
                    {
                        NameOnlyCount++;
                    }
                    else
                    {
                        UnlistedCount++;
                    }
                }
            }

            _header = null;
            _blockTruncated = false;
            _stackTraceSeen = false;
            _block.Clear();
        }

        private static bool TryAppend(StringBuilder destination, string text, int budget)
        {
            if (destination.Length + text.Length + Environment.NewLine.Length > budget)
            {
                return false;
            }

            destination.AppendLine(text);
            return true;
        }
    }
}
