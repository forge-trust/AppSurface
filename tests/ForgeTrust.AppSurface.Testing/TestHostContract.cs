namespace ForgeTrust.AppSurface.Testing;

using System.Reflection;
using System.Xml.Linq;

/// <summary>
/// Checks that a test project's <c>TestHosts</c> property and the <c>TestHost</c> traits in its assembly agree.
/// </summary>
/// <remarks>
/// <para>
/// Test sharding runs one test host per name in <c>TestHosts</c> and a <c>default</c> host for every other test. The
/// hosts always cover the assembly exactly once when each test carries at most one listed name. This contract reports
/// the two mistakes that covering rule cannot absorb silently: a test with two host names runs in both hosts, and a
/// trait or listed name without a counterpart signals a rename that moved tests into the <c>default</c> host.
/// </para>
/// <para>
/// Call <see cref="FindProblems(Assembly, string)" /> from one test in each sharded project and assert that the result
/// is empty. The repository's test-sharding guide (<c>guides/test-sharding.md</c>) explains when to add a host. Trait
/// attributes are read by type name, so this library does not depend on xUnit.
/// </para>
/// </remarks>
public static class TestHostContract
{
    /// <summary>The trait name that assigns a test class or method to a host.</summary>
    public const string TraitName = "TestHost";

    /// <summary>The reserved host that runs every test outside the listed hosts.</summary>
    public const string DefaultHost = "default";

    private const string TraitAttributeName = "Xunit.TraitAttribute";
    private const string FactAttributeName = "Xunit.FactAttribute";

    /// <summary>
    /// Compares the hosts declared in a project file with the host traits on the tests in an assembly.
    /// </summary>
    /// <param name="testAssembly">The compiled test assembly of the project.</param>
    /// <param name="projectFilePath">The project file that declares <c>TestHosts</c>.</param>
    /// <returns>One message per problem, in a stable order; empty when the project and its traits agree.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="projectFilePath" /> is blank.</exception>
    public static IReadOnlyList<string> FindProblems(Assembly testAssembly, string projectFilePath)
    {
        ArgumentNullException.ThrowIfNull(testAssembly);

        return FindProblems(ReadDeclaredHosts(projectFilePath), ReadTestHosts(testAssembly));
    }

    /// <summary>
    /// Compares declared host names with the host names carried by each test.
    /// </summary>
    /// <param name="declaredHosts">The names listed in <c>TestHosts</c>.</param>
    /// <param name="testHosts">Each test's display name and the distinct host names from its class and method traits.</param>
    /// <returns>One message per problem, in a stable order; empty when the inputs agree.</returns>
    /// <remarks>
    /// Reported problems: the reserved name <c>default</c> in the list, a duplicate listed name, a listed name no test
    /// uses, a trait value that is not listed, and a test with more than one host name.
    /// </remarks>
    public static IReadOnlyList<string> FindProblems(
        IEnumerable<string> declaredHosts,
        IEnumerable<KeyValuePair<string, IReadOnlyCollection<string>>> testHosts)
    {
        ArgumentNullException.ThrowIfNull(declaredHosts);
        ArgumentNullException.ThrowIfNull(testHosts);

        var problems = new List<string>();
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var host in declaredHosts)
        {
            if (string.Equals(host, DefaultHost, StringComparison.Ordinal))
            {
                problems.Add($"TestHosts lists the reserved host '{DefaultHost}'.");
            }
            else if (!declared.Add(host))
            {
                problems.Add($"TestHosts lists '{host}' more than once.");
            }
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (test, hosts) in testHosts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var names = hosts.Order(StringComparer.Ordinal).ToArray();
            if (names.Length > 1)
            {
                problems.Add($"{test} carries {names.Length} host names ({string.Join(", ", names)}) and would run once per host.");
            }

            foreach (var name in names)
            {
                used.Add(name);
                if (!declared.Contains(name))
                {
                    problems.Add($"{test} uses host '{name}', which TestHosts does not list.");
                }
            }
        }

        problems.AddRange(declared
            .Where(host => !used.Contains(host))
            .Order(StringComparer.Ordinal)
            .Select(host => $"TestHosts lists '{host}', but no test carries that trait."));
        return problems;
    }

    /// <summary>
    /// Reads the host names from the first <c>TestHosts</c> property in a project file.
    /// </summary>
    /// <param name="projectFilePath">The project file to read.</param>
    /// <returns>The listed names in file order, trimmed, without empty entries; empty when the property is absent.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="projectFilePath" /> is blank.</exception>
    public static IReadOnlyList<string> ReadDeclaredHosts(string projectFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectFilePath);

        var property = XDocument.Load(projectFilePath).Descendants("TestHosts").FirstOrDefault();
        return property is null
            ? []
            : property.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// Reads the host names carried by every xUnit test method in an assembly.
    /// </summary>
    /// <param name="testAssembly">The compiled test assembly.</param>
    /// <returns>
    /// One entry per test method that has at least one <c>TestHost</c> trait on itself, its class or a base class,
    /// keyed by <c>Type.Method</c>.
    /// </returns>
    /// <remarks>
    /// A method counts as a test when one of its attributes is, or derives from, <c>Xunit.FactAttribute</c>, which
    /// includes theories. Overloads of one test method share an entry.
    /// </remarks>
    public static IReadOnlyList<KeyValuePair<string, IReadOnlyCollection<string>>> ReadTestHosts(Assembly testAssembly)
    {
        ArgumentNullException.ThrowIfNull(testAssembly);

        const BindingFlags methods = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
        return
        [
            .. testAssembly.GetTypes()
                .Where(type => type is { IsClass: true, IsAbstract: false })
                .SelectMany(type =>
                {
                    var typeHosts = HostNames(TypeChain(type).SelectMany(CustomAttributeData.GetCustomAttributes)).ToArray();
                    return type.GetMethods(methods)
                        .Where(IsTest)
                        .Select(method => (
                            Key: $"{type.FullName}.{method.Name}",
                            Hosts: typeHosts.Concat(HostNames(CustomAttributeData.GetCustomAttributes(method)))));
                })
                .GroupBy(test => test.Key, StringComparer.Ordinal)
                .Select(group => KeyValuePair.Create<string, IReadOnlyCollection<string>>(
                    group.Key,
                    [.. group.SelectMany(test => test.Hosts).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]))
                .Where(test => test.Value.Count > 0)
                .OrderBy(test => test.Key, StringComparer.Ordinal),
        ];
    }

    private static IEnumerable<Type> TypeChain(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            yield return current;
        }
    }

    private static bool IsTest(MethodInfo method) =>
        CustomAttributeData.GetCustomAttributes(method)
            .Any(attribute => TypeChain(attribute.AttributeType).Any(type => type.FullName == FactAttributeName));

    private static IEnumerable<string> HostNames(IEnumerable<CustomAttributeData> attributes) =>
        attributes
            .Where(attribute => attribute.AttributeType.FullName == TraitAttributeName
                && attribute.ConstructorArguments.Count == 2
                && attribute.ConstructorArguments[0].Value is TraitName)
            .Select(attribute => attribute.ConstructorArguments[1].Value)
            .OfType<string>();
}
