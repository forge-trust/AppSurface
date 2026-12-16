using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Provides the output streams of the current command to workflows and their nested helpers.</summary>
/// <remarks>
/// <para>Both streams are the process streams unless the caller supplied a console to the command. Write through this
/// type instead of <see cref="System.Console"/> so an embedding caller's console receives every message.</para>
/// <para>The selection follows the asynchronous flow, so overlapping commands keep separate streams.</para>
/// </remarks>
internal static class ValidationConsole
{
    private static readonly AsyncLocal<Streams?> Current = new();

    /// <summary>Gets the caller-supplied output, or the process output.</summary>
    internal static TextWriter Out => Current.Value?.Out ?? System.Console.Out;

    /// <summary>Gets the caller-supplied error stream, or the process error stream.</summary>
    internal static TextWriter Error => Current.Value?.Error ?? System.Console.Error;

    /// <summary>Selects a caller-supplied console, or the process streams, for the rest of the calling asynchronous method.</summary>
    /// <param name="console">The caller-supplied console; null selects the process streams, even inside another command.</param>
    /// <remarks>Call this from an <c>async</c> method, whose return restores the previous selection. Writers are synchronized because producers can run concurrently.</remarks>
    internal static void Use(IConsole? console)
    {
        if (console is null)
        {
            Current.Value = null;
            return;
        }

        Use(console.Output, console.Error);
    }

    /// <summary>Selects separate writers for the rest of the calling asynchronous method.</summary>
    /// <param name="output">The writer for normal workflow output.</param>
    /// <param name="error">The writer for workflow diagnostics.</param>
    /// <remarks>Use this overload when calling a workflow directly with caller-owned writers. Call from an async method
    /// so its return restores the previous selection. Both writers are synchronized for concurrent producers.</remarks>
    internal static void Use(TextWriter output, TextWriter error) =>
        Current.Value = new(TextWriter.Synchronized(output), TextWriter.Synchronized(error));

    private sealed record Streams(TextWriter Out, TextWriter Error);
}
