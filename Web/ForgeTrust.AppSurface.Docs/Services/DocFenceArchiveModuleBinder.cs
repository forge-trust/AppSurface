using AngleSharp.Dom;
using ForgeTrust.AppSurface.ReleaseContracts;

namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>Binds archived fence modules to verified file digests for both mounted and static publication.</summary>
internal static class DocFenceArchiveModuleBinder
{
    /// <summary>Applies subresource integrity to the verified fence module scripts in an already-rebased document.</summary>
    /// <param name="document">The document whose module URLs have been rebased to the archive mount.</param>
    /// <param name="mount">The archive's root-relative mount path, including any application path base.</param>
    /// <param name="getVerifiedSha256">Looks up a member in the same archive's verified file inventory.</param>
    /// <returns>The distinct script hashes to include in the content security policy.</returns>
    internal static IReadOnlyCollection<string> Bind(
        IDocument document,
        string mount,
        Func<string, string?> getVerifiedSha256)
    {
        var viewerScripts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var script in document.QuerySelectorAll(DocFenceArchiveModule.Selector))
        {
            var integrity = DocFenceArchiveModule.GetIntegrity(
                script.GetAttribute("src"),
                mount,
                script.GetAttribute(DocFenceArchiveModule.ProviderAttribute),
                script.GetAttribute(DocFenceArchiveModule.AssetAttribute),
                getVerifiedSha256);
            if (integrity is not null)
            {
                script.SetAttribute("integrity", integrity);
                viewerScripts.Add(integrity);
            }
        }

        return viewerScripts;
    }
}
