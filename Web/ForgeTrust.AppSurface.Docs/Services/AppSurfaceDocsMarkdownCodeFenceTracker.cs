using Markdig;
using Markdig.Syntax;

namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>
/// Maps Markdown code blocks to the source lines used by the directive scanners.
/// </summary>
/// <remarks>
/// Markdig determines fence indentation relative to its containing list or quote. The map also protects indented
/// lines from being treated as directives when their indentation uses tabs.
/// </remarks>
internal sealed class AppSurfaceDocsMarkdownCodeFenceTracker
{
    private const int CodeIndent = 4;
    private readonly HashSet<int> _codeLines = [];

    internal AppSurfaceDocsMarkdownCodeFenceTracker(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        if (!markdown.Contains("```", StringComparison.Ordinal) && !markdown.Contains("~~~", StringComparison.Ordinal))
        {
            return;
        }

        var lineStarts = new List<int> { 0 };
        for (var newline = markdown.IndexOf('\n'); newline >= 0; newline = markdown.IndexOf('\n', newline + 1))
        {
            lineStarts.Add(newline + 1);
        }

        int FindLine(int position)
        {
            var index = lineStarts.BinarySearch(position);
            return index >= 0 ? index : ~index - 1;
        }

        foreach (var block in Markdown.Parse(markdown).Descendants<CodeBlock>())
        {
            var firstLine = FindLine(block.Span.Start);
            // Unclosed fences can have a source span ending at the opener. Their content lines retain source positions.
            var lastLine = block.Lines.Count == 0
                ? firstLine
                : FindLine(block.Lines.Lines[block.Lines.Count - 1].Position);
            for (var line = firstLine; line <= lastLine; line++)
            {
                _codeLines.Add(line);
            }
        }
    }

    /// <summary>Checks whether an original source line belongs to code or has code indentation.</summary>
    /// <param name="lineIndex">The zero-based index in the source split on line feeds.</param>
    /// <param name="line">The original Markdown line, including its leading whitespace.</param>
    /// <returns><see langword="true" /> when directive scanners should leave the line literal.</returns>
    internal bool IsCodeLine(int lineIndex, string line)
    {
        if (_codeLines.Contains(lineIndex))
        {
            return true;
        }

        var indentLength = 0;
        while (indentLength < line.Length && indentLength < CodeIndent && line[indentLength] == ' ')
        {
            indentLength++;
        }

        // A leading tab reaches the next four-column tab stop.
        return indentLength == CodeIndent || (indentLength < line.Length && line[indentLength] == '\t');
    }
}
