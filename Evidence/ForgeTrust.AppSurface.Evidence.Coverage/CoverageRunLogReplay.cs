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
/// the run totals. The console log is used rather than managed JUnit
/// results because it exists for every run; JUnit output is opt-in. Pitfall: localized output, custom loggers, and
/// testhost crashes may contain no recognizable result line. The text then says so, and the head and tail are the only evidence.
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

    /// <summary>Combined budget for names of failed tests whose detail no longer fits.</summary>
    internal const int FailureNameCharacters = 8_000;

    /// <summary>Budget for one failed-test block, so one large failure cannot hide the others.</summary>
    internal const int FailureBlockCharacters = 4_000;

    /// <summary>Longest line kept in a failed-test block. The header, label, and first message line always fit one block.</summary>
    internal const int FailureLineCharacters = 1_000;

    /// <summary>Stable marker written where a truncated log starts omitting text.</summary>
    internal const string TruncationMarker = "[log truncated; see full log on disk]";

    /// <summary>Text kept from the end of an overlong line, enough to hold any VSTest duration suffix.</summary>
    private const int LineEndCharacters = 64;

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
                failures.Append(chunk);
                position += read;
            }
        }

        failures.Complete();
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

    [GeneratedRegex(@"^  (?:Passed|Failed|Skipped) .+ \[(?:< )?\d+ (?:ms|s|m|h|d)(?: \d+ (?:ms|s|m|h))*\]$", RegexOptions.CultureInvariant)]
    private static partial Regex TimedResultLine();

    /// <summary>
    /// Collects bounded failed-test blocks that neither the replayed head nor the replayed tail shows in full.
    /// </summary>
    /// <param name="headEnd">Offset after the replayed head. Blocks that end by here are already visible.</param>
    /// <param name="tailStart">Offset of the replayed tail. Blocks that start from here are already visible.</param>
    private sealed class FailureCollector(long headEnd, long tailStart)
    {
        private readonly StringBuilder _line = new(FailureLineCharacters);
        private readonly StringBuilder _block = new(FailureBlockCharacters);
        private long _lineStart;
        private long _position;
        private bool _lineTruncated;
        private string _lineEnd = string.Empty;
        private string? _pendingResult;
        private long _pendingResultStart;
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
                    _lineTruncated |= !overflow.TrimEnd('\r').IsEmpty;
                    var lineEnd = string.Concat(_lineEnd, overflow[^Math.Min(overflow.Length, LineEndCharacters)..]);
                    _lineEnd = lineEnd[^Math.Min(lineEnd.Length, LineEndCharacters)..];
                }

                _position += segment.Length;
                if (newline < 0)
                {
                    return;
                }

                _position++;
                ProcessLine();
                characters = characters[(newline + 1)..];
            }
        }

        /// <summary>Processes an unterminated last line and closes the open block.</summary>
        public void Complete()
        {
            ProcessLine();
            FlushPendingResult();
            EndBlock(_position);
        }

        private void ProcessLine()
        {
            var line = _line.ToString();
            // Classify with the original line ending, because a long test name pushes its duration past the kept text.
            var isTimedResult = TimedResultLine().IsMatch(string.Concat(line, _lineEnd).TrimEnd('\r'));
            line = _lineTruncated
                ? string.Concat(line.AsSpan(0, FailureLineCharacters - LineTruncationMarker.Length), LineTruncationMarker)
                : line.TrimEnd('\r');

            if (line is "  Error Message:" && _pendingResult is not null)
            {
                StartResult(_pendingResult, _pendingResultStart);
                _pendingResult = null;
            }

            FlushPendingResult();
            if (isTimedResult)
            {
                StartResult(line, _lineStart);
            }
            else if (IsFailedLine(line) || IsOtherResultLine(line))
            {
                if (_stackTraceSeen && IsOtherResultLine(line))
                {
                    EndBlock(_lineStart);
                }
                else
                {
                    // VSTest omits the duration when the adapter reports none. Only the next line tells such a result
                    // from assertion text such as "  Failed to connect".
                    _pendingResult = line;
                    _pendingResultStart = _lineStart;
                }
            }
            else if (line.StartsWith("Test Run ", StringComparison.Ordinal) || line.StartsWith("Total tests: ", StringComparison.Ordinal))
            {
                EndBlock(_lineStart);
            }
            else
            {
                _stackTraceSeen |= _header is not null && line is "  Stack Trace:";
                AppendToBlock(line);
            }

            _lineStart = _position;
            _lineTruncated = false;
            _lineEnd = string.Empty;
            _line.Clear();
        }

        private void FlushPendingResult()
        {
            if (_pendingResult is not null)
            {
                AppendToBlock(_pendingResult);
                _pendingResult = null;
            }
        }

        private void StartResult(string line, long start)
        {
            EndBlock(start);
            if (IsFailedLine(line))
            {
                StartBlock(line, start);
            }
        }

        private static bool IsFailedLine(string line) => line.StartsWith("  Failed ", StringComparison.Ordinal);

        private static bool IsOtherResultLine(string line) =>
            line.StartsWith("  Passed ", StringComparison.Ordinal) || line.StartsWith("  Skipped ", StringComparison.Ordinal);

        private void StartBlock(string header, long start)
        {
            if (start >= tailStart)
            {
                return;
            }

            _header = header;
            AppendToBlock(header);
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
