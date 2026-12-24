using System.Xml.Linq;

namespace ForgeTrust.AppSurface.PackageIndex.Tests;

public sealed partial class PackageArtifactValidationTests
{
    // Read the real driver while it exists. Never infer the packed set from the expected manifest.
    private static string[] ReadPackProjects(CommandRunRequest request)
    {
        var target = request.Arguments[1];
        if (!target.EndsWith(".proj", StringComparison.Ordinal))
        {
            return [target];
        }

        var driver = XElement.Load(target);
        var task = Assert.Single(driver.Elements("Target")).Element("MSBuild")!;
        Assert.Equal("@(_PackProject)", (string?)task.Attribute("Projects"));
        Assert.Equal("Pack", (string?)task.Attribute("Targets"));
        Assert.Equal("false", (string?)task.Attribute("BuildInParallel"));
        Assert.Equal("true", (string?)task.Attribute("StopOnFirstFailure"));
        return driver.Descendants("_PackProject")
            .Select(item => Uri.UnescapeDataString(item.Attribute("Include")!.Value))
            .Select(project => Path.GetRelativePath(request.WorkingDirectory, project).Replace('\\', '/'))
            .ToArray();
    }
}
