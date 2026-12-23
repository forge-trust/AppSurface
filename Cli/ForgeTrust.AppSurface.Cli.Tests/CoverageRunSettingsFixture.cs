using System.Xml.Linq;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Creates compact VSTest settings for coverage fixtures that supply environment variables.</summary>
/// <remarks>Keep intentionally malformed XML inline in the tests that exercise parser failures.</remarks>
internal static class CoverageRunSettingsFixture
{
    /// <summary>Writes the requested variables in caller order beneath a fixture directory.</summary>
    /// <param name="root">Fixture directory.</param>
    /// <param name="name">Relative settings filename.</param>
    /// <param name="variables">Variable names and literal, unescaped values.</param>
    /// <returns>The path of the written document.</returns>
    internal static string WriteSettings(string root, string name, params (string Name, string Value)[] variables)
    {
        var path = TestPathUtils.PathUnder(root, name);
        File.WriteAllText(path, Create(variables, ""));
        return path;
    }

    /// <summary>Creates single-variable settings for a fixture that owns its own file or inventory.</summary>
    /// <param name="key">Variable name.</param>
    /// <param name="value">Literal, unescaped value.</param>
    /// <param name="suffix">Optional raw comment or whitespace after RunConfiguration for byte-identity tests.</param>
    /// <returns>Compact XML with the supplied suffix preserved verbatim.</returns>
    internal static string Settings(string key, string value, string suffix = "") =>
        Create([(key, value)], suffix);

    private static string Create((string Name, string Value)[] variables, string suffix)
    {
        var configuration = new XElement("RunConfiguration",
            new XElement("EnvironmentVariables", variables.Select(variable => new XElement(variable.Name, variable.Value))));
        return $"<RunSettings>{configuration.ToString(SaveOptions.DisableFormatting)}{suffix}</RunSettings>";
    }
}
