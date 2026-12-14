namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>
/// Tracks fenced-code state while one Markdown line scanner processes a document.
/// </summary>
/// <remarks>
/// A new tracker belongs to each scan. It recognizes backtick and tilde fences of at least three characters. A closing
/// fence must use the opening character, be at least as long as the opening fence, and have only whitespace after it.
/// </remarks>
internal struct AppSurfaceDocsMarkdownCodeFenceTracker
{
    private char _openingFenceCharacter;
    private int _openingFenceLength;
    private bool _isInsideCodeFence;

    /// <summary>
    /// Identifies code-fence delimiters and content while updating this scan's fenced-code state.
    /// </summary>
    /// <param name="line">The line after the caller's leading-whitespace handling.</param>
    /// <returns><see langword="true" /> for a delimiter line or any line inside a fenced code block.</returns>
    internal bool IsCodeLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (!TryGetFence(line, out var fenceCharacter, out var fenceLength))
        {
            return _isInsideCodeFence;
        }

        if (!_isInsideCodeFence)
        {
            _openingFenceCharacter = fenceCharacter;
            _openingFenceLength = fenceLength;
            _isInsideCodeFence = true;
            return true;
        }

        if (line[fenceLength..].Trim().Length == 0
            && fenceCharacter == _openingFenceCharacter
            && fenceLength >= _openingFenceLength)
        {
            _isInsideCodeFence = false;
        }

        return true;
    }

    private static bool TryGetFence(string value, out char character, out int length)
    {
        character = default;
        length = 0;
        if (value.Length < 3 || (value[0] != '`' && value[0] != '~'))
        {
            return false;
        }

        character = value[0];
        while (length < value.Length && value[length] == character)
        {
            length++;
        }

        return length >= 3;
    }
}
