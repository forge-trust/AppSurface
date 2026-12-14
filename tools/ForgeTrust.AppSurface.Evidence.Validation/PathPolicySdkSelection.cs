using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Determines whether a <c>global.json</c> edit can change the compiler inputs seen by path policy.</summary>
internal static class PathPolicySdkSelection
{
    private static readonly TimeSpan DefaultQueryTimeout = TimeSpan.FromMinutes(1);
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>Returns whether two configurations select the same installed SDK and agree on every other setting.</summary>
    /// <param name="before">Committed bytes of <c>global.json</c> in the base tree.</param>
    /// <param name="after">Committed bytes of <c>global.json</c> in the head tree.</param>
    /// <param name="dotnet">The .NET host that will compile both snapshots.</param>
    /// <param name="cancellationToken">Cancels the SDK queries.</param>
    /// <param name="queryTimeout">Limit for each SDK query. Defaults to one minute.</param>
    /// <returns>
    /// <see langword="true"/> only when the files differ in <c>version</c>, <c>rollForward</c> or <c>allowPrerelease</c>
    /// and the host resolves both to one SDK version. Content that is not plain UTF-8 JSON, custom SDK <c>paths</c>, any other difference and an
    /// unresolved SDK or timed-out query all return <see langword="false"/>, so the caller keeps its full scan.
    /// </returns>
    internal static async Task<bool> IsUnchangedAsync(byte[] before, byte[] after, string dotnet,
        CancellationToken cancellationToken, TimeSpan? queryTimeout = null)
    {
        var timeout = queryTimeout ?? DefaultQueryTimeout;
        if (!OtherSettingsMatch(before, after))
            return false;

        var selected = await QueryAsync(before, dotnet, timeout, cancellationToken).ConfigureAwait(false);
        return selected is not null
            && selected == await QueryAsync(after, dotnet, timeout, cancellationToken).ConfigureAwait(false);
    }

    private static bool OtherSettingsMatch(byte[] before, byte[] after)
    {
        try
        {
            return ReadOtherSettings(before) is { } previous && JsonNode.DeepEquals(previous, ReadOtherSettings(after));
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            // JsonObject reports a duplicate property as an argument error when its members are first read.
            return false;
        }
    }

    private static JsonObject? ReadOtherSettings(byte[] configuration)
    {
        // Custom SDK paths resolve relative to the original file, which the isolated query cannot reproduce.
        if (JsonNode.Parse(configuration, documentOptions: DocumentOptions) is not JsonObject document
            || document["sdk"] is not JsonObject sdk || sdk.ContainsKey("paths"))
            return null;
        sdk.Remove("version");
        sdk.Remove("rollForward");
        sdk.Remove("allowPrerelease");
        return document;
    }

    private static async Task<string?> QueryAsync(byte[] configuration, string dotnet, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("appsurface-path-policy-sdk-");
        try
        {
            await File.WriteAllBytesAsync(PathUtils.PathUnder(directory.FullName, "global.json"), configuration,
                cancellationToken).ConfigureAwait(false);
            var result = await PackedProofProcess.RunAsync("path-policy-sdk",
                PackedProofProcess.CreateStartInfo(dotnet, ["--version"], directory.FullName),
                PathUtils.PathUnder(directory.FullName, "sdk.log"), cancellationToken, timeout).ConfigureAwait(false);
            return result.ExitCode == 0 ? result.StandardOutput.Trim() : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
