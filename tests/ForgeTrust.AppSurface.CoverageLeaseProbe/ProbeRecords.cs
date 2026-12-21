using System.Text.Json;
using ForgeTrust.AppSurface.Testing;

/// <summary>Publishes the probe's JSON records and heartbeat log.</summary>
internal static class ProbeRecords
{
    /// <summary>Publishes a complete JSON record by moving a temporary sibling into place.</summary>
    /// <param name="path">The destination record path.</param>
    /// <param name="value">The value to serialize with default JSON options.</param>
    /// <typeparam name="T">The wire record type.</typeparam>
    internal static void WriteJson<T>(string path, T value)
    {
        var temporary = TestPathUtils.PathUnder(Path.GetDirectoryName(path)!,
            Path.GetFileName(path) + ".tmp-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Appends one JSON record and a newline to the log.</summary>
    /// <param name="path">The log path.</param>
    /// <param name="value">The value to serialize with default JSON options.</param>
    /// <typeparam name="T">The wire record type.</typeparam>
    internal static void AppendJsonLine<T>(string path, T value)
        => File.AppendAllText(path, JsonSerializer.Serialize(value) + Environment.NewLine);
}
