namespace ForgeTrust.AppSurface.Testing;

using System.Reflection;
using System.Text.RegularExpressions;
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
/// <see cref="FindCollectionProblems(Assembly, IEnumerable{string})" /> is a separate check for xUnit test
/// collections whose tests are spread over more than one host. A collection keeps its tests from running at the
/// same time. Hosts are separate processes that run at once, so splitting a collection is safe only when it guards
/// state inside one process, such as static fields, the current directory or environment variables. A collection
/// that guards files or other machine-wide resources must stay in one host. The check cannot tell the two apart,
/// so each project names the collections it has judged process-local and every other split is reported.
/// </para>
/// <para>
/// Call <see cref="FindAllProblems(Assembly, string, IEnumerable{string})" /> from one test in each sharded project
/// and assert that the result is empty; it runs both checks. The repository's test-sharding guide (<c>guides/test-sharding.md</c>) explains when to add a host. Trait
/// attributes are read by type name, so this library does not depend on xUnit.
/// </para>
/// </remarks>
public static partial class TestHostContract
{
    /// <summary>The trait name that assigns a test class or method to a host.</summary>
    public const string TraitName = "TestHost";

    /// <summary>The reserved host that runs every test outside the listed hosts.</summary>
    public const string DefaultHost = "default";

    private const string TraitAttributeName = "Xunit.TraitAttribute";
    private const string FactAttributeName = "Xunit.FactAttribute";
    private const string CollectionAttributeName = "Xunit.CollectionAttribute";

    // The same grammar `appsurface coverage run` accepts; CoverageRunTestHostsTests checks that the two agree.
    // Kept equal to the runner's: the first character rules out "." and "..".
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex HostName();

    // A Windows device name remains reserved even with a file extension.
    [GeneratedRegex(@"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsDeviceName();

    /// <summary>
    /// Runs every check a sharded test project needs: its hosts and traits agree, and only collections named as
    /// process-local are split across hosts.
    /// </summary>
    /// <param name="testAssembly">The compiled test assembly of the project.</param>
    /// <param name="projectFilePath">The project file that declares <c>TestHosts</c>.</param>
    /// <param name="processLocalCollections">
    /// Names of collections that guard only state inside one process; see
    /// <see cref="FindCollectionProblems(Assembly, IEnumerable{string})" /> before naming one.
    /// </param>
    /// <returns>
    /// One message per problem: a project that declares no host, then the results of
    /// <see cref="FindProblems(IEnumerable{string}, IEnumerable{KeyValuePair{string, IReadOnlyCollection{string}}})" />
    /// for the declared hosts and <see cref="ReadTestHosts(Assembly)" />, and <see cref="FindCollectionProblems(Assembly, IEnumerable{string})" />.
    /// </returns>
    /// <remarks>
    /// Use this from the one contract test in each sharded project, so a check added later reaches every project
    /// without editing each test. A project that declares no host is reported because a contract test there means
    /// the property was removed or renamed while the test was left behind.
    /// </remarks>
    /// <exception cref="ArgumentException">Thrown when <paramref name="projectFilePath" /> is blank.</exception>
    public static IReadOnlyList<string> FindAllProblems(
        Assembly testAssembly,
        string projectFilePath,
        IEnumerable<string> processLocalCollections)
    {
        ArgumentNullException.ThrowIfNull(testAssembly);
        ArgumentNullException.ThrowIfNull(processLocalCollections);

        var declared = ReadDeclaredHosts(projectFilePath);
        var tests = ReadTests(testAssembly).ToArray();
        return
        [
            .. declared.Count == 0 ? ["TestHosts declares no host."] : Array.Empty<string>(),
            .. FindProblems(declared, AssignedHosts(tests)),
            .. FindCollectionProblems(tests, processLocalCollections),
        ];
    }

    /// <summary>
    /// Finds xUnit test collections that are split across hosts without being named as process-local.
    /// </summary>
    /// <param name="testAssembly">The compiled test assembly.</param>
    /// <param name="processLocalCollections">
    /// Names of collections that guard only state inside one process and may therefore run in several hosts at once.
    /// </param>
    /// <returns>
    /// One message per problem, ordered by collection name: a split collection that is not named, and a named
    /// collection that is not split. Empty when the names match the splits exactly.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A class belongs to the collection named by the string argument of <c>Xunit.CollectionAttribute</c> on itself
    /// or a base class. A test without a <c>TestHost</c> trait counts as the <see cref="DefaultHost" /> host. Classes
    /// without a collection attribute are not checked.
    /// </para>
    /// <para>
    /// Name a collection only after confirming that its tests share no fixed file path, port or other machine-wide
    /// resource. A named collection that is no longer split is reported so the list cannot keep a stale claim that
    /// would hide a later, unsafe split.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<string> FindCollectionProblems(Assembly testAssembly, IEnumerable<string> processLocalCollections)
    {
        ArgumentNullException.ThrowIfNull(testAssembly);
        ArgumentNullException.ThrowIfNull(processLocalCollections);

        return FindCollectionProblems(ReadTests(testAssembly), processLocalCollections);
    }

    private static IReadOnlyList<string> FindCollectionProblems(
        IEnumerable<TestMethod> tests, IEnumerable<string> processLocalCollections)
    {
        var processLocal = processLocalCollections.ToHashSet(StringComparer.Ordinal);
        var split = tests
            .Select(test => (Collection: CollectionName(test.Type), test.Hosts))
            .Where(test => test.Collection is not null)
            .GroupBy(test => test.Collection!, StringComparer.Ordinal)
            .Select(collection => (
                collection.Key,
                Hosts: collection
                    .SelectMany(test => test.Hosts.Count == 0 ? [DefaultHost] : test.Hosts)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToArray()))
            .Where(collection => collection.Hosts.Length > 1)
            .ToDictionary(collection => collection.Key, collection => collection.Hosts, StringComparer.Ordinal);
        return
        [
            .. split.Keys.Union(processLocal, StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Where(name => split.ContainsKey(name) != processLocal.Contains(name))
                .Select(name => split.TryGetValue(name, out var hosts)
                    ? $"Collection '{name}' is split across hosts ({string.Join(", ", hosts)}) but is not named as process-local; its tests would run at the same time in separate processes."
                    : $"Collection '{name}' is named as process-local but is not split across hosts."),
        ];
    }

    /// <summary>
    /// Compares declared host names with the host names carried by each test.
    /// </summary>
    /// <param name="declaredHosts">The names listed in <c>TestHosts</c>.</param>
    /// <param name="testHosts">Each test's display name and the distinct host names from its class and method traits.</param>
    /// <returns>One message per problem, in a stable order; empty when the inputs agree.</returns>
    /// <remarks>
    /// Reports listed names outside the 1 to 64 letter, digit, dot, underscore or hyphen grammar, names that
    /// do not start with a letter or digit, trailing periods, Windows device names, the reserved name <c>default</c>,
    /// a duplicate listed name, a listed name no test uses, a trait value that is not listed,
    /// a trait value that differs from its listed name only in case,
    /// and a test with more than one host name. The reserved name and duplicates are compared without regard to case,
    /// because the test runner matches trait values that way and <c>appsurface coverage run</c> refuses the same lists.
    /// For the same reason a trait value that matches a listed name except for case still runs in that host; it is
    /// reported as a case mismatch, not as an unlisted host, so the message names the real fix.
    /// </remarks>
    public static IReadOnlyList<string> FindProblems(
        IEnumerable<string> declaredHosts,
        IEnumerable<KeyValuePair<string, IReadOnlyCollection<string>>> testHosts)
    {
        ArgumentNullException.ThrowIfNull(declaredHosts);
        ArgumentNullException.ThrowIfNull(testHosts);

        var problems = new List<string>();
        var declared = new HashSet<string>(StringComparer.Ordinal);
        var listed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in declaredHosts)
        {
            if (host.EndsWith('.') || WindowsDeviceName().IsMatch(host))
            {
                problems.Add($"TestHosts name '{host}' cannot be a Windows device name or end in a period.");
            }
            else if (!HostName().IsMatch(host))
            {
                problems.Add($"TestHosts name '{host}' must start with a letter or digit and be 1 to 64 letters, digits, '.', '_' or '-'.");
            }
            else if (string.Equals(host, DefaultHost, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"TestHosts lists the reserved host '{DefaultHost}'.");
            }
            else if (!listed.TryAdd(host, host))
            {
                problems.Add($"TestHosts lists '{host}' more than once.");
            }
            else
            {
                declared.Add(host);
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
                if (declared.Contains(name))
                {
                    used.Add(name);
                }
                else if (listed.TryGetValue(name, out var listedName))
                {
                    used.Add(listedName);
                    problems.Add($"{test} uses host '{name}', but TestHosts lists it as '{listedName}'; use the same case in both.");
                }
                else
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
    /// <returns>The listed names as <see cref="ParseDeclaredHosts(string?)" /> splits them; empty when the property is absent.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="projectFilePath" /> is blank.</exception>
    public static IReadOnlyList<string> ReadDeclaredHosts(string projectFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectFilePath);

        return ParseDeclaredHosts(XDocument.Load(projectFilePath).Descendants("TestHosts").FirstOrDefault()?.Value);
    }

    /// <summary>
    /// Splits a <c>TestHosts</c> property value into host names the way the test runner does.
    /// </summary>
    /// <param name="value">A semicolon-separated list, or <see langword="null" /> when the property is absent.</param>
    /// <returns>
    /// The names in listed order, without empty entries. All white space is removed, inside a name as well as around
    /// it, because MSBuild and <c>appsurface coverage run</c> remove it before they use the list.
    /// </returns>
    /// <remarks>Names are not validated here; pass the result to <see cref="FindProblems(IEnumerable{string}, IEnumerable{KeyValuePair{string, IReadOnlyCollection{string}}})" />.</remarks>
    public static IReadOnlyList<string> ParseDeclaredHosts(string? value) =>
    [
        .. (value ?? string.Empty)
            .Split(';')
            .Select(raw => string.Concat(raw.Where(character => !char.IsWhiteSpace(character))))
            .Where(name => name.Length > 0),
    ];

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

        return [.. AssignedHosts(ReadTests(testAssembly))];
    }

    /// <summary>One method after grouping overloads. Unassigned tests still participate in collection checks.</summary>
    private readonly record struct TestMethod(Type Type, string Key, IReadOnlyCollection<string> Hosts);

    private static IEnumerable<KeyValuePair<string, IReadOnlyCollection<string>>> AssignedHosts(IEnumerable<TestMethod> tests) =>
        tests.Where(test => test.Hosts.Count > 0).Select(test => KeyValuePair.Create(test.Key, test.Hosts));

    private static IEnumerable<TestMethod> ReadTests(Assembly testAssembly)
    {
        const BindingFlags methods = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
        return testAssembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false })
            .SelectMany(type =>
            {
                var typeHosts = HostNames(TypeChain(type).SelectMany(CustomAttributeData.GetCustomAttributes)).ToArray();
                return type.GetMethods(methods)
                    .Where(IsTest)
                    .Select(method => (
                        Type: type,
                        Key: $"{type.FullName}.{method.Name}",
                        Hosts: typeHosts.Concat(HostNames(CustomAttributeData.GetCustomAttributes(method)))));
            })
            .GroupBy(test => test.Key, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new TestMethod(
                group.First().Type,
                group.Key,
                [.. group.SelectMany(test => test.Hosts).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]));
    }

    private static string? CollectionName(Type type) =>
        TypeChain(type)
            .SelectMany(CustomAttributeData.GetCustomAttributes)
            .Where(attribute => attribute.AttributeType.FullName == CollectionAttributeName
                && attribute.ConstructorArguments.Count == 1)
            .Select(attribute => attribute.ConstructorArguments[0].Value)
            .OfType<string>()
            .FirstOrDefault();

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
