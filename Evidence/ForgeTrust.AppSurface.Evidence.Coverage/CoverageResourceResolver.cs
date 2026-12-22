using System.Collections.ObjectModel;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>
/// Resolves resource requirements from evaluated items and compiled test metadata without loading or executing the
/// target assembly.
/// </summary>
internal static class CoverageResourceResolver
{
    private const string DefaultHost = "default";
    private const string ResourceTraitName = "TestResource";
    private const string HostTraitName = "TestHost";
    private const string XunitCoreAssemblyName = "xunit.core";
    private const string XunitPublicKeyToken = "8d05b1bb7a6fdb6c";
    private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Checks whether a resource identifier is 1 to 64 ASCII letters, digits, dots, underscores or hyphens.
    /// </summary>
    /// <param name="id">The identifier to validate.</param>
    /// <returns><see langword="true"/> when every character is in the documented grammar.</returns>
    internal static bool IsValidId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64)
        {
            return false;
        }

        foreach (var character in id)
        {
            if (!(character is >= 'A' and <= 'Z'
                or >= 'a' and <= 'z'
                or >= '0' and <= '9'
                or '.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates evaluated resource items against the named hosts and the implicit <c>default</c> host.
    /// </summary>
    /// <param name="hosts">Named hosts declared by the evaluated target.</param>
    /// <param name="items">Resource items evaluated for this target. A null host applies to every host.</param>
    /// <exception cref="FormatException">An identifier or item host is invalid or refers to an undeclared host.</exception>
    internal static void ValidateItems(
        IReadOnlyList<string> hosts,
        IReadOnlyList<(string Id, string? Host)> items)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        ArgumentNullException.ThrowIfNull(items);

        var declaredHosts = new HashSet<string>(NameComparer);
        for (var index = 0; index < hosts.Count; index++)
        {
            var host = hosts[index];
            if (!IsValidId(host) || string.Equals(host, DefaultHost, StringComparison.OrdinalIgnoreCase))
            {
                throw new FormatException($"The evaluated host declaration at position {index + 1} is invalid.");
            }

            if (!declaredHosts.Add(host))
            {
                throw new FormatException($"The evaluated host declaration at position {index + 1} is repeated.");
            }
        }

        declaredHosts.Add(DefaultHost);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (!IsValidId(item.Id))
            {
                throw new FormatException($"The TestHostResource item at position {index + 1} has an invalid identifier.");
            }

            if (item.Host is not null && (!IsValidId(item.Host) || !declaredHosts.Contains(item.Host)))
            {
                throw new FormatException($"The TestHostResource item at position {index + 1} names an unknown host.");
            }
        }
    }

    /// <summary>
    /// Resolves one evaluated target's per-host requirements, provider discovery set and complete project union.
    /// </summary>
    /// <param name="targetPath">The compiled target assembly path.</param>
    /// <param name="hosts">Named hosts declared for this evaluated target. The implicit default host is added.</param>
    /// <param name="items">Evaluated resource items for this target.</param>
    /// <param name="cancellationToken">Cancels metadata reads and traversal.</param>
    /// <returns>An immutable requirement map bound to the target and every metadata file read.</returns>
    /// <exception cref="FormatException">A static resource or host declaration is invalid.</exception>
    /// <exception cref="InvalidDataException">The target is unsupported, malformed, unreadable or ambiguous.</exception>
    /// <exception cref="IOException">A required metadata file cannot be read.</exception>
    internal static CoverageResourceRequirements Resolve(
        string targetPath,
        IReadOnlyList<string> hosts,
        IReadOnlyList<(string Id, string? Host)> items,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(hosts);
        ArgumentNullException.ThrowIfNull(items);
        ValidateItems(hosts, items);
        cancellationToken.ThrowIfCancellationRequested();

        var fullTargetPath = Path.GetFullPath(targetPath);
        var targetRoot = Path.GetDirectoryName(fullTargetPath)
            ?? throw new InvalidDataException("The target assembly does not have a containing directory.");
        using var context = new MetadataContext(targetRoot, cancellationToken);
        var targetManifest = context.ReadAssembly(fullTargetPath, expectedSimpleName: null, relativePath: Path.GetFileName(fullTargetPath));

        var allHosts = new[] { DefaultHost }.Concat(hosts).ToArray();
        var hostSets = allHosts.ToDictionary(host => host, _ => new HashSet<string>(NameComparer), NameComparer);
        var providerRequirements = new HashSet<string>(NameComparer);
        var reader = new XunitMetadataReader(context, cancellationToken);

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Host is null)
            {
                foreach (var host in allHosts)
                {
                    hostSets[host].Add(item.Id);
                }
            }
            else
            {
                hostSets[item.Host].Add(item.Id);
            }
        }

        foreach (var test in reader.ReadTests(targetManifest))
        {
            var requirements = ReadResourceIds(test.Traits, test.TypeName, test.MethodToken);
            var assignments = ReadHostAssignments(test.Traits, hosts);
            if (test.IsProvider)
            {
                providerRequirements.UnionWith(requirements);
                providerRequirements.UnionWith(GetApplicableItems(items, assignments));
            }

            foreach (var assignedHost in assignments)
            {
                hostSets[assignedHost].UnionWith(requirements);
            }
        }

        var fallback = reader.CompleteDiscovery(items);
        var all = hostSets.Values.SelectMany(values => values).ToHashSet(NameComparer);
        if (fallback != DiscoveryFallback.None)
        {
            providerRequirements.Clear();
            providerRequirements.UnionWith(all);
        }

        var requirementsByHost = new Dictionary<string, IReadOnlyList<string>>(NameComparer);
        foreach (var host in allHosts)
        {
            hostSets[host].UnionWith(providerRequirements);
            requirementsByHost.Add(host, Freeze(hostSets[host]));
        }

        var snapshots = context.Snapshots;
        return new CoverageResourceRequirements(
            new ReadOnlyDictionary<string, IReadOnlyList<string>>(requirementsByHost),
            Freeze(providerRequirements),
            Freeze(all),
            fallback switch
            {
                DiscoveryFallback.Custom => "custom discovery",
                DiscoveryFallback.Unknown => "unknown discovery",
                _ => null
            },
            targetRoot,
            snapshots);
    }

    private static IReadOnlyList<string> Freeze(IEnumerable<string> values) =>
        Array.AsReadOnly(values.OrderBy(value => value, NameComparer).ToArray());

    private static HashSet<string> ReadResourceIds(IEnumerable<TraitValue> traits, string typeName, int methodToken)
    {
        var resources = new HashSet<string>(NameComparer);
        foreach (var trait in traits)
        {
            if (string.Equals(trait.Name, ResourceTraitName, StringComparison.OrdinalIgnoreCase))
            {
                if (!IsValidId(trait.Value))
                    throw new FormatException($"Invalid TestResource declaration on {typeName}, method token {methodToken:X8}.");
                resources.Add(trait.Value);
            }
        }

        return resources;
    }

    private static IReadOnlyList<string> ReadHostAssignments(IEnumerable<TraitValue> traits, IReadOnlyList<string> hosts)
    {
        var assignments = new HashSet<string>(NameComparer);
        var declared = hosts.ToHashSet(NameComparer);
        foreach (var trait in traits.Where(t => NameComparer.Equals(t.Name, HostTraitName)))
        {
            // TestHost filters route unlisted names to default. Only MSBuild item targets
            // must name a declared host. Multiple host traits are checked by the partition probe.
            if (declared.TryGetValue(trait.Value, out var host)) assignments.Add(host);
        }

        if (assignments.Count == 0)
        {
            assignments.Add(DefaultHost);
        }

        return assignments.OrderBy(host => host, NameComparer).ToArray();
    }

    private static HashSet<string> GetApplicableItems(
        IReadOnlyList<(string Id, string? Host)> items,
        IReadOnlyList<string> assignments)
    {
        var assigned = assignments.ToHashSet(NameComparer);
        return items
            .Where(item => item.Host is null || assigned.Contains(item.Host))
            .Select(item => item.Id)
            .ToHashSet(NameComparer);
    }

    private enum DiscoveryFallback
    {
        None,
        Custom,
        Unknown
    }

    private sealed record TraitValue(string Name, string Value);

    private sealed record MethodClassification(bool IsTest, bool IsProvider, bool PotentialTest);

    private sealed record TypeIdentity(string AssemblyName, string ModuleName, Guid ModuleVersionId, int TypeToken);

    private sealed record TypeNode(MetadataImage Image, TypeDefinitionHandle Handle, string FullName, TypeIdentity Identity);

    private sealed record TypeReferenceInfo(string FullName, string AssemblyName, string PublicKeyToken, int AssemblyMajorVersion);


    /// <summary>One metadata input bound to its output-relative file, module identity and SHA-256 digest.</summary>
    internal sealed record MetadataFileSnapshot(
        string RelativePath,
        string AssemblyName,
        string ModuleName,
        Guid ModuleVersionId,
        string Digest,
        bool IsAssembly);

    /// <summary>Immutable requirements plus the exact metadata files that established them.</summary>
    internal sealed record CoverageResourceRequirements
    {
        private readonly string _sourceRoot;
        private readonly IReadOnlyList<MetadataFileSnapshot> _snapshots;

        internal CoverageResourceRequirements(
            IReadOnlyDictionary<string, IReadOnlyList<string>> hosts,
            IReadOnlyList<string> discovery,
            IReadOnlyList<string> all,
            string? fallbackReason,
            string sourceRoot,
            IReadOnlyList<MetadataFileSnapshot> snapshots)
        {
            Hosts = hosts;
            Discovery = discovery;
            All = all;
            FallbackReason = fallbackReason;
            _sourceRoot = sourceRoot;
            _snapshots = snapshots;
        }

        /// <summary>Gets the effective static requirements for each named host and the implicit default host.</summary>
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Hosts { get; }

        /// <summary>
        /// Gets the requirements of identifiable standard <c>MemberData</c> and <c>ClassData</c> tests. When discovery
        /// is custom or unknown, this is the complete project union.
        /// </summary>
        public IReadOnlyList<string> Discovery { get; }

        /// <summary>Gets every resource requirement declared by this evaluated target, once per identifier.</summary>
        public IReadOnlyList<string> All { get; }

        /// <summary>Gets the conservative discovery reason, or <see langword="null"/> for statically classified tests.</summary>
        public string? FallbackReason { get; }

        /// <summary>
        /// Rechecks the target and every metadata dependency against the resolved identity and content digest.
        /// </summary>
        /// <param name="copyDirectory">
        /// The root of an isolated output copy, or <see langword="null"/> to verify the original output directory.
        /// Relative file locations are preserved when verifying a copy.
        /// </param>
        /// <param name="cancellationToken">Cancels file reads and hashing.</param>
        /// <exception cref="InvalidDataException">A required file is missing, redirected or changed.</exception>
        /// <exception cref="IOException">A required file cannot be read.</exception>
        public void Verify(string? copyDirectory, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = Path.GetFullPath(copyDirectory ?? _sourceRoot);
            foreach (var expected in _snapshots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = FindFile(root, expected.RelativePath)
                    ?? throw new InvalidDataException("A required coverage metadata file is missing from the launch output.");
                using var image = MetadataImage.Read(path, expected.AssemblyName, expected.RelativePath, cancellationToken);
                if (image.Snapshot != expected)
                    throw new InvalidDataException("A required coverage metadata file changed after requirements were resolved.");
            }
        }
    }

    /// <summary>
    /// Reads xUnit discovery metadata for one resolution. Discovery state only grows, while the context
    /// owns type binding and the lifetime of every image used by the reader.
    /// </summary>
    private sealed class XunitMetadataReader
    {
        private readonly MetadataContext _context;
        private readonly CancellationToken _cancellationToken;
        private readonly HashSet<MetadataImage> _scannedCollections = [];
        private readonly Dictionary<string, List<TypeNode>> _collectionDefinitions = new(StringComparer.Ordinal);
        private bool _sawXunitTest;
        private bool _sawPotentialTest;
        private bool _customTraitDiscovery;
        private DiscoveryFallback _fallback;

        public XunitMetadataReader(MetadataContext context, CancellationToken cancellationToken)
        {
            _context = context;
            _cancellationToken = cancellationToken;
        }

        /// <summary>One effective test method with the identity used for resource diagnostics.</summary>
        public readonly record struct DiscoveredTest(
            string TypeName, int MethodToken, IReadOnlyList<TraitValue> Traits, bool IsProvider);

        /// <summary>
        /// Enumerates test methods in metadata order, applying assembly, class, collection and method traits.
        /// Consume all methods before calling <see cref="CompleteDiscovery"/> to include every fallback.
        /// </summary>
        public IEnumerable<DiscoveredTest> ReadTests(MetadataImage targetManifest)
        {
            var assemblyTraits = ReadTraits(targetManifest, targetManifest.Reader.GetAssemblyDefinition().GetCustomAttributes());
            var targetTypes = _context.GetTargetTypes(targetManifest).ToArray();
            // Each declaring module owns its method handles. Walk them separately for each concrete
            // class so inherited cases never collide on method token or display name.
            foreach (var concreteType in targetTypes)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var definition = concreteType.Image.Reader.GetTypeDefinition(concreteType.Handle);
                if ((definition.Attributes & (TypeAttributes.Abstract | TypeAttributes.Interface)) != 0
                    || concreteType.FullName == "<Module>")
                {
                    continue;
                }

                var classChain = _context.GetClassChain(concreteType);
                var classTraits = new List<TraitValue>(assemblyTraits);
                var collectionNames = new List<string>();
                foreach (var classType in classChain)
                {
                    var classDefinition = classType.Image.Reader.GetTypeDefinition(classType.Handle);
                    classTraits.AddRange(ReadTraits(classType.Image, classDefinition.GetCustomAttributes()));
                    if (collectionNames.Count == 0)
                        collectionNames.AddRange(ReadCollectionNames(classType.Image, classDefinition.GetCustomAttributes()));
                }

                var overridden = new HashSet<(MetadataImage, MethodDefinitionHandle)>();
                foreach (var methodType in classChain)
                {
                    var declaringDefinition = methodType.Image.Reader.GetTypeDefinition(methodType.Handle);
                    foreach (var methodHandle in declaringDefinition.GetMethods())
                    {
                        _cancellationToken.ThrowIfCancellationRequested();
                        if (overridden.Contains((methodType.Image, methodHandle))) continue;
                        var method = methodType.Image.Reader.GetMethodDefinition(methodHandle);
                        var (methodClassification, methodTraits) = ReadEffectiveMethod(classChain, methodType, method, overridden);

                        _sawPotentialTest |= methodClassification.PotentialTest;
                        if (!methodClassification.IsTest && !methodClassification.PotentialTest)
                        {
                            continue;
                        }

                        _sawXunitTest |= methodClassification.IsTest;
                        var traits = new List<TraitValue>(classTraits);
                        traits.AddRange(methodTraits);
                        var collectionTraitValues = ReadCollectionTraits(collectionNames);
                        // xUnit v2 exposes the member's host through the adapter, never a trait
                        // attached to its collection definition. Only resource declarations flow here.
                        traits.AddRange(collectionTraitValues.Where(t => NameComparer.Equals(t.Name, ResourceTraitName)));

                        yield return new DiscoveredTest(concreteType.FullName, MetadataTokens.GetToken(methodHandle),
                            traits, methodClassification.IsProvider);
                    }
                }
            }
        }

        /// <summary>
        /// Reads the effective test classification and method traits, including inherited declarations.
        /// Traits on non-test overrides are still inspected for custom discoverers.
        /// </summary>
        private (MethodClassification Classification, IReadOnlyList<TraitValue> Traits) ReadEffectiveMethod(
            IReadOnlyList<TypeNode> classChain,
            TypeNode methodType,
            MethodDefinition method,
            HashSet<(MetadataImage, MethodDefinitionHandle)> overridden)
        {
            var methodAttributes = method.GetCustomAttributes();
            var methodClassification = ClassifyMethod(methodType.Image, methodAttributes);
            List<TraitValue>? overrideTraits = null;
            if (IsOverride(method))
            {
                // xUnit v2 inherits the test and provider independently of its traits. The
                // closest method declaring traits supplies the method-level set as a whole.
                var ancestors = FindOverriddenMethods(classChain, methodType, method, out var ambiguous);
                overrideTraits = ReadTraits(methodType.Image, methodAttributes).ToList();
                foreach (var (image, handle) in ancestors)
                {
                    if (!ambiguous) overridden.Add((image, handle));
                    var attributes = image.Reader.GetMethodDefinition(handle).GetCustomAttributes();
                    var inherited = ClassifyMethod(image, attributes);
                    methodClassification = new MethodClassification(
                        methodClassification.IsTest || inherited.IsTest,
                        methodClassification.IsProvider || inherited.IsProvider,
                        methodClassification.PotentialTest || inherited.PotentialTest);
                    if (overrideTraits.Count == 0 || ambiguous)
                        overrideTraits.AddRange(ReadTraits(image, attributes));
                }

                if (ambiguous && methodClassification.IsTest) RecordDiscovery(DiscoveryFallback.Unknown);
            }

            if (overrideTraits is not null) return (methodClassification, overrideTraits);
            if (!methodClassification.IsTest && !methodClassification.PotentialTest)
                return (methodClassification, Array.Empty<TraitValue>());
            return (methodClassification, ReadTraits(methodType.Image, methodAttributes));
        }

        /// <summary>
        /// Validates project-wide declarations for custom traits and returns the strongest fallback.
        /// </summary>
        public DiscoveryFallback CompleteDiscovery(IReadOnlyList<(string Id, string? Host)> items)
        {
            if (_customTraitDiscovery && !items.Any(item => item.Host is null))
            {
                throw new InvalidDataException(
                    "A custom trait discoverer can produce resource requirements that are not declared project-wide.");
            }

            if (!_sawXunitTest && (_sawPotentialTest || items.Count > 0))
                RecordDiscovery(DiscoveryFallback.Unknown);
            return _fallback;
        }

        private void RecordDiscovery(DiscoveryFallback fallback, bool customTraitDiscovery = false)
        {
            // A custom trait requires a project-wide declaration even if discovery is already unknown.
            _customTraitDiscovery |= customTraitDiscovery;
            if (fallback > _fallback) _fallback = fallback;
        }

        /// <summary>Reads standard traits and records any custom discoverer without executing it.</summary>
        private IReadOnlyList<TraitValue> ReadTraits(
            MetadataImage image,
            CustomAttributeHandleCollection attributes)
        {
            var traits = new List<TraitValue>();
            foreach (var handle in attributes)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var attribute = image.Reader.GetCustomAttribute(handle);
                var identity = _context.GetAttributeType(image, attribute);
                if (IsXunitAttribute(identity, "Xunit.TraitAttribute")
                    || IsXunitAttribute(identity, "Xunit.AssemblyTraitAttribute"))
                {
                    var blob = AttributeArguments(image, attribute);
                    var name = blob.ReadSerializedString();
                    var value = blob.ReadSerializedString();
                    if (name is not null) traits.Add(new TraitValue(name, value ?? string.Empty));
                    continue;
                }

                if (IsCustomTraitDiscoverer(identity))
                {
                    RecordDiscovery(DiscoveryFallback.Custom, customTraitDiscovery: true);
                }
            }

            return traits;
        }

        /// <summary>Reads the collection memberships declared at this class level.</summary>
        private IReadOnlyList<string> ReadCollectionNames(MetadataImage image, CustomAttributeHandleCollection attributes)
        {
            var names = new List<string>();
            foreach (var handle in attributes)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var attribute = image.Reader.GetCustomAttribute(handle);
                if (!IsXunitAttribute(_context.GetAttributeType(image, attribute), "Xunit.CollectionAttribute"))
                {
                    continue;
                }

                var name = AttributeArguments(image, attribute).ReadSerializedString();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name);
                }
                else
                {
                    throw new InvalidDataException("A collection membership attribute has unsupported metadata.");
                }
            }

            return names;
        }

        /// <summary>Reads traits from the nearest collection memberships, indexing loaded images on demand.</summary>
        private IReadOnlyList<TraitValue> ReadCollectionTraits(
            IReadOnlyList<string> collectionNames)
        {
            var traits = new List<TraitValue>();
            if (collectionNames.Count == 0)
            {
                return traits;
            }

            EnsureCollectionDefinitions();
            foreach (var collectionName in collectionNames.Distinct(StringComparer.Ordinal))
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (!_collectionDefinitions.TryGetValue(collectionName, out var definitions))
                {
                    continue;
                }

                foreach (var definition in definitions)
                {
                    foreach (var type in _context.GetClassChain(definition))
                    {
                        var metadata = type.Image.Reader.GetTypeDefinition(type.Handle);
                        traits.AddRange(ReadTraits(type.Image, metadata.GetCustomAttributes()));
                    }
                }
            }

            return traits;
        }

        private MethodClassification ClassifyMethod(
            MetadataImage image,
            CustomAttributeHandleCollection attributes)
        {
            var isTest = false;
            var isProvider = false;
            var potentialTest = false;
            foreach (var handle in attributes)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var attribute = image.Reader.GetCustomAttribute(handle);
                var type = _context.GetAttributeType(image, attribute);
                var name = type.FullName;
                if (IsXunitAttribute(type, "Xunit.FactAttribute") || IsXunitAttribute(type, "Xunit.TheoryAttribute"))
                {
                    isTest = true;
                    continue;
                }

                if (IsXunitAttribute(type, "Xunit.MemberDataAttribute") || IsXunitAttribute(type, "Xunit.ClassDataAttribute"))
                {
                    isProvider = true;
                    continue;
                }

                if (IsXunitAttribute(type, "Xunit.InlineDataAttribute") || IsXunitAttribute(type, "Xunit.TraitAttribute"))
                {
                    continue;
                }

                if (name.EndsWith("FactAttribute", StringComparison.Ordinal)
                    || name.EndsWith("TheoryAttribute", StringComparison.Ordinal)
                    || name.EndsWith("DataAttribute", StringComparison.Ordinal))
                {
                    potentialTest = true;
                }

                // An assembly can mix xUnit facts with another adapter's tests, including
                // attributes that wrap an adapter attribute outside its original namespace.
                var discovery = ClassifyAttribute(type, out var derivedTest, out var derivedData);
                isTest |= derivedTest;
                potentialTest |= discovery == DiscoveryFallback.Unknown;
                RecordDiscovery(discovery);

                if (IsCustomTraitDiscoverer(type))
                {
                    RecordDiscovery(DiscoveryFallback.Custom, customTraitDiscovery: true);
                }

                if (derivedData)
                {
                    isProvider = true;
                }
            }

            if (potentialTest && !isTest && !isProvider) RecordDiscovery(DiscoveryFallback.Unknown);
            return new MethodClassification(isTest, isProvider, potentialTest);
        }

        private static bool IsOtherAdapter(string name) =>
            name.StartsWith("NUnit.Framework.", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.VisualStudio.TestTools.UnitTesting.", StringComparison.Ordinal);

        private DiscoveryFallback ClassifyAttribute(
            TypeReferenceInfo attributeType,
            out bool isTest,
            out bool isData)
        {
            isTest = false;
            isData = false;
            if (IsOtherAdapter(attributeType.FullName)) return DiscoveryFallback.Unknown;
            var node = _context.ResolveTypeReference(attributeType, requireResolved: false);
            if (node is null)
            {
                return DiscoveryFallback.None;
            }

            var seen = new HashSet<TypeIdentity>();
            while (seen.Add(node.Identity))
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var baseHandle = node.Image.Reader.GetTypeDefinition(node.Handle).BaseType;
                if (baseHandle.IsNil)
                {
                    return DiscoveryFallback.None;
                }

                var baseInfo = _context.GetTypeInfo(node.Image, baseHandle);
                if (IsOtherAdapter(baseInfo.FullName)) return DiscoveryFallback.Unknown;
                if (IsXunitAttribute(baseInfo, "Xunit.FactAttribute")
                    || IsXunitAttribute(baseInfo, "Xunit.TheoryAttribute"))
                {
                    isTest = true;
                    return DiscoveryFallback.Custom;
                }

                if (IsXunitAttribute(baseInfo, "Xunit.Sdk.DataAttribute"))
                {
                    isData = true;
                    return DiscoveryFallback.Custom;
                }

                var next = _context.ResolveType(node.Image, baseHandle, requireResolved: true);
                if (next is null)
                {
                    return DiscoveryFallback.None;
                }

                node = next;
            }

            throw new InvalidDataException("A custom test attribute has a cyclic base-type chain.");
        }

        private bool IsCustomTraitDiscoverer(TypeReferenceInfo attributeType)
        {
            var node = _context.ResolveTypeReference(attributeType, requireResolved: false);
            if (node is null)
            {
                return false;
            }

            foreach (var type in _context.GetClassChain(node))
            {
                var attributes = type.Image.Reader.GetTypeDefinition(type.Handle).GetCustomAttributes();
                foreach (var handle in attributes)
                {
                    var attribute = type.Image.Reader.GetCustomAttribute(handle);
                    if (IsXunitAttribute(_context.GetAttributeType(type.Image, attribute), "Xunit.Sdk.TraitDiscovererAttribute"))
                        return true;
                }
            }

            return false;
        }

        private void EnsureCollectionDefinitions()
        {
            foreach (var type in _context.LoadedImages.Where(_scannedCollections.Add).SelectMany(_context.GetTypes))
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var definition = type.Image.Reader.GetTypeDefinition(type.Handle);
                foreach (var handle in definition.GetCustomAttributes())
                {
                    var attribute = type.Image.Reader.GetCustomAttribute(handle);
                    if (!IsXunitAttribute(_context.GetAttributeType(type.Image, attribute), "Xunit.CollectionDefinitionAttribute"))
                    {
                        continue;
                    }

                    var collectionName = AttributeArguments(type.Image, attribute).ReadSerializedString();
                    if (!string.IsNullOrWhiteSpace(collectionName))
                    {
                        if (!_collectionDefinitions.TryGetValue(collectionName, out var definitions))
                        {
                            definitions = [];
                            _collectionDefinitions.Add(collectionName, definitions);
                        }

                        definitions.Add(type);
                    }
                    else
                    {
                        throw new InvalidDataException("A collection definition has unsupported metadata.");
                    }
                }
            }
        }

        private static BlobReader AttributeArguments(MetadataImage image, CustomAttribute attribute)
        {
            var blob = image.Reader.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1) throw new InvalidDataException("Invalid custom attribute metadata.");
            return blob;
        }

        private static bool IsXunitAttribute(TypeReferenceInfo type, string fullName) =>
            string.Equals(type.FullName, fullName, StringComparison.Ordinal)
            && string.Equals(type.AssemblyName, XunitCoreAssemblyName, StringComparison.OrdinalIgnoreCase)
            && type.AssemblyMajorVersion == 2
            && string.Equals(type.PublicKeyToken, XunitPublicKeyToken, StringComparison.OrdinalIgnoreCase);

        private static bool IsOverride(MethodDefinition method) =>
            (method.Attributes & (MethodAttributes.Virtual | MethodAttributes.NewSlot)) == MethodAttributes.Virtual;

        /// <summary>
        /// Finds declarations compatible with a reused virtual slot. A virtual overload with the same name,
        /// generic arity and parameter count can require type substitution across modules. In that case
        /// keep every candidate and use the project union instead of guessing a slot by metadata token.
        /// </summary>
        private static List<(MetadataImage Image, MethodDefinitionHandle Handle)> FindOverriddenMethods(
            IReadOnlyList<TypeNode> chain, TypeNode declaringType, MethodDefinition method, out bool ambiguous)
        {
            var candidates = new List<(MetadataImage, MethodDefinitionHandle)>();
            var name = declaringType.Image.Reader.GetString(method.Name);
            var shape = Shape(declaringType.Image.Reader, method);
            ambiguous = false;
            var seenDeclaration = false;
            foreach (var ancestor in chain.SkipWhile(node => node != declaringType).Skip(1))
            {
                var reader = ancestor.Image.Reader;
                var count = candidates.Count;
                var introducesSlot = false;
                foreach (var handle in reader.GetTypeDefinition(ancestor.Handle).GetMethods())
                {
                    var candidate = reader.GetMethodDefinition(handle);
                    if ((candidate.Attributes & MethodAttributes.Virtual) == 0
                        || !reader.StringComparer.Equals(candidate.Name, name)
                        || Shape(reader, candidate) != shape) continue;
                    candidates.Add((ancestor.Image, handle));
                    introducesSlot |= !IsOverride(candidate);
                }

                ambiguous |= candidates.Count > count + 1 || (seenDeclaration && candidates.Count > count);
                seenDeclaration |= introducesSlot;
            }

            return candidates;

            static (int Arity, int Parameters) Shape(MetadataReader reader, MethodDefinition definition)
            {
                var signature = reader.GetBlobReader(definition.Signature);
                var header = signature.ReadSignatureHeader();
                var arity = header.IsGeneric ? signature.ReadCompressedInteger() : 0;
                return (arity, signature.ReadCompressedInteger());
            }
        }
    }

    private sealed class MetadataContext : IDisposable
    {
        private readonly string _root;
        private readonly CancellationToken _cancellationToken;
        private readonly Dictionary<string, MetadataImage> _images = new(PathComparer);
        private readonly Dictionary<(MetadataImage Image, TypeDefinitionHandle Type), TypeNode> _types = [];
        private readonly Dictionary<string, Dictionary<string, TypeNode>> _typesByAssembly = new(NameComparer);
        private readonly Dictionary<string, MetadataImage> _assemblies = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<MetadataFileSnapshot> _snapshots = [];

        public MetadataContext(string root, CancellationToken cancellationToken)
        {
            _root = Path.GetFullPath(root);
            _cancellationToken = cancellationToken;
        }

        public IReadOnlyList<MetadataFileSnapshot> Snapshots => _snapshots.AsReadOnly();

        /// <summary>Enumerates images already bound to this context in binding order.</summary>
        public IEnumerable<MetadataImage> LoadedImages => _images.Values;

        public MetadataImage ReadAssembly(string path, string? expectedSimpleName, string relativePath)
        {
            var image = ReadImage(path, expectedSimpleName, relativePath, requireAssembly: true);
            ReadModuleFiles(image);
            return image;
        }

        /// <summary>Enumerates types in the manifest and its bound modules.</summary>
        public IEnumerable<TypeNode> GetTargetTypes(MetadataImage manifest) =>
            _images.Values.Where(image => image.AssemblyName == manifest.AssemblyName).SelectMany(GetTypes);

        /// <summary>Resolves the class chain from the concrete type toward its base types.</summary>
        public IReadOnlyList<TypeNode> GetClassChain(TypeNode concreteType)
        {
            var chain = new List<TypeNode>();
            var seen = new HashSet<TypeIdentity>();
            var current = concreteType;
            while (true)
            {
                if (!seen.Add(current.Identity)) throw new InvalidDataException("Cyclic test class inheritance.");
                chain.Add(current);
                var definition = current.Image.Reader.GetTypeDefinition(current.Handle);
                if (definition.BaseType.IsNil)
                {
                    break;
                }

                var baseType = ResolveType(current.Image, definition.BaseType, requireResolved: true);
                if (baseType is null)
                {
                    break;
                }

                current = baseType;
            }

            return chain;
        }

        /// <summary>Resolves a base type, treating signed framework types as terminal.</summary>
        public TypeNode? ResolveType(MetadataImage image, EntityHandle handle, bool requireResolved)
        {
            var typeInfo = GetTypeInfo(image, handle);
            if (string.Equals(typeInfo.FullName, "System.Object", StringComparison.Ordinal)
                || IsFrameworkAssembly(typeInfo))
            {
                return null;
            }

            return ResolveTypeReference(typeInfo, requireResolved);
        }

        /// <summary>Resolves a type and binds any forwarding assemblies lazily.</summary>
        public TypeNode? ResolveTypeReference(TypeReferenceInfo typeInfo, bool requireResolved, int forwardDepth = 0)
        {
            if (IsFrameworkAssembly(typeInfo))
            {
                return null;
            }

            var assembly = LoadAssemblyReference(typeInfo, requireResolved);
            if (assembly is null)
            {
                return null;
            }

            // Attribute types occur on thousands of methods. Index each assembly only once.
            if (!_typesByAssembly.TryGetValue(assembly.AssemblyName, out var types))
            {
                // Every netmodule has its own synthetic <Module> entry. It cannot be a base type.
                types = GetTargetTypes(assembly).Where(t => t.FullName != "<Module>")
                    .ToDictionary(t => t.FullName, StringComparer.Ordinal);
                _typesByAssembly.Add(assembly.AssemblyName, types);
            }

            if (types.TryGetValue(typeInfo.FullName, out var type)) return type;
            // A library can move a public type and retain its old assembly as a facade.
            // Bind both files (including every intermediate facade) to the launch snapshot.
            var name = typeInfo.FullName.Split('+', 2)[0];
            foreach (var handle in assembly.Reader.ExportedTypes)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var exported = assembly.Reader.GetExportedType(handle);
                if (!exported.IsForwarder || exported.Implementation.Kind != HandleKind.AssemblyReference
                    || JoinTypeName(assembly.Reader.GetString(exported.Namespace),
                        assembly.Reader.GetString(exported.Name)) != name) continue;
                if (forwardDepth >= 32) throw new InvalidDataException("The type forwarding chain is cyclic or too deep.");
                var destination = assembly.Reader.GetAssemblyReference((AssemblyReferenceHandle)exported.Implementation);
                var forwarded = new TypeReferenceInfo(typeInfo.FullName, assembly.Reader.GetString(destination.Name),
                    GetPublicKeyToken(assembly.Reader.GetBlobBytes(destination.PublicKeyOrToken), destination.Flags),
                    destination.Version.Major);
                return ResolveTypeReference(forwarded, requireResolved, forwardDepth + 1);
            }

            if (requireResolved)
            {
                throw new InvalidDataException("A required base type is missing from its referenced assembly.");
            }

            return null;
        }

        private MetadataImage? LoadAssemblyReference(TypeReferenceInfo typeInfo, bool required)
        {
            if (_assemblies.TryGetValue(typeInfo.AssemblyName, out var cached))
            {
                return cached;
            }

            var fileName = typeInfo.AssemblyName + ".dll";
            var path = FindFile(_root, fileName);
            if (path is null)
            {
                if (!required)
                {
                    return null;
                }

                throw new InvalidDataException("A required referenced assembly is missing from the target output.");
            }

            return ReadAssembly(path, typeInfo.AssemblyName, Path.GetRelativePath(_root, path));
        }

        // A cyclic declaring type or resolution scope must fail before it exhausts the CLI stack.
        private static void CheckNesting(int depth)
        {
            if (depth >= 128) throw new InvalidDataException("Metadata type nesting is cyclic or too deep.");
        }

        /// <summary>Reads a type identity, allowing at most 128 levels of recursive name resolution.</summary>
        public TypeReferenceInfo GetTypeInfo(MetadataImage image, EntityHandle handle, int depth = 0)
        {
            CheckNesting(depth);
            if (handle.Kind == HandleKind.TypeSpecification)
            {
                // A constructed base type begins GENERICINST, CLASS / VALUETYPE, then the
                // definition token. Type arguments cannot change its static attributes.
                var signature = image.Reader.GetBlobReader(image.Reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
                if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance
                    || signature.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle)
                    throw new InvalidDataException("Unsupported test base-type specification.");
                handle = signature.ReadTypeHandle();
            }

            if (handle.Kind == HandleKind.TypeDefinition)
            {
                var node = GetTypeNode(image, (TypeDefinitionHandle)handle);
                return new TypeReferenceInfo(node.FullName, image.AssemblyName, image.PublicKeyToken, image.AssemblyMajorVersion);
            }

            if (handle.Kind != HandleKind.TypeReference)
            {
                throw new InvalidDataException("A metadata type reference uses an unsupported handle.");
            }

            var reference = image.Reader.GetTypeReference((TypeReferenceHandle)handle);
            var name = image.Reader.GetString(reference.Name);
            var ns = image.Reader.GetString(reference.Namespace);
            string fullName;
            string assemblyName;
            string publicKeyToken;
            int majorVersion;
            switch (reference.ResolutionScope.Kind)
            {
                case HandleKind.AssemblyReference:
                    var assemblyReference = image.Reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
                    assemblyName = image.Reader.GetString(assemblyReference.Name);
                    publicKeyToken = GetPublicKeyToken(image.Reader.GetBlobBytes(assemblyReference.PublicKeyOrToken), assemblyReference.Flags);
                    majorVersion = assemblyReference.Version.Major;
                    fullName = JoinTypeName(ns, name);
                    break;
                case HandleKind.TypeReference:
                    var parent = GetTypeInfo(image, reference.ResolutionScope, depth + 1);
                    assemblyName = parent.AssemblyName;
                    publicKeyToken = parent.PublicKeyToken;
                    majorVersion = parent.AssemblyMajorVersion;
                    fullName = parent.FullName + "+" + name;
                    break;
                case HandleKind.ModuleDefinition:
                    assemblyName = image.AssemblyName;
                    publicKeyToken = image.PublicKeyToken;
                    majorVersion = image.AssemblyMajorVersion;
                    fullName = JoinTypeName(ns, name);
                    break;
                case HandleKind.ModuleReference:
                    var moduleName = image.Reader.GetString(image.Reader.GetModuleReference((ModuleReferenceHandle)reference.ResolutionScope).Name);
                    var module = _images.Values.FirstOrDefault(candidate => candidate.ModuleName == moduleName
                        && candidate.AssemblyName == image.AssemblyName);
                    if (module is null)
                    {
                        throw new InvalidDataException("A required metadata module is missing from the target output.");
                    }

                    assemblyName = module.AssemblyName;
                    publicKeyToken = module.PublicKeyToken;
                    majorVersion = module.AssemblyMajorVersion;
                    fullName = JoinTypeName(ns, name);
                    break;
                default:
                    throw new InvalidDataException("A type reference has an unsupported resolution scope.");
            }

            return new TypeReferenceInfo(fullName, assemblyName, publicKeyToken, majorVersion);
        }

        /// <summary>Reads the identity of an attribute's constructor type.</summary>
        public TypeReferenceInfo GetAttributeType(MetadataImage image, CustomAttribute attribute)
        {
            var constructor = attribute.Constructor;
            EntityHandle typeHandle = constructor.Kind switch
            {
                HandleKind.MemberReference => image.Reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
                HandleKind.MethodDefinition => image.Reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
                _ => throw new InvalidDataException("An attribute constructor uses an unsupported metadata handle.")
            };
            return GetTypeInfo(image, typeHandle);
        }

        // Public framework types are terminal for xUnit inheritance. Shared framework
        // assemblies need not be copied beside a framework-dependent test binary. Match
        // their signing identities as well as names, never arbitrary user assembly prefixes.
        private static bool IsFrameworkAssembly(TypeReferenceInfo type) =>
            type.PublicKeyToken is "7cec85d7bea7798e" or "b77a5c561934e089" or "cc7b13ffcd2ddd51"
                or "b03f5f7f11d50a3a" or "adb9793829ddae60" or "31bf3856ad364e35"
            && (type.AssemblyName is "mscorlib" or "netstandard" or "System" or "WindowsBase"
                or "PresentationFramework" or "PresentationCore" or "ReachFramework" or "UIAutomationTypes"
                || type.AssemblyName.StartsWith("System.", StringComparison.Ordinal)
                || type.AssemblyName.StartsWith("Microsoft.", StringComparison.Ordinal));

        private static string JoinTypeName(string ns, string name) => string.IsNullOrEmpty(ns) ? name : ns + "." + name;

        internal static string GetPublicKeyToken(byte[] keyOrToken, AssemblyFlags flags)
        {
            if (keyOrToken.Length == 0)
            {
                return string.Empty;
            }

            var token = flags.HasFlag(AssemblyFlags.PublicKey)
                ? SHA1.HashData(keyOrToken)[^8..].Reverse().ToArray()
                : keyOrToken;
            return Convert.ToHexString(token).ToLowerInvariant();
        }

        private void ReadModuleFiles(MetadataImage manifest)
        {
            foreach (var fileHandle in manifest.Reader.AssemblyFiles)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var file = manifest.Reader.GetAssemblyFile(fileHandle);
                if (!file.ContainsMetadata)
                {
                    continue;
                }

                var relativePath = manifest.Reader.GetString(file.Name);
                var path = FindFile(_root, relativePath)
                    ?? throw new InvalidDataException("A required target module is missing from the target output.");
                ReadImage(path, manifest.AssemblyName, relativePath, requireAssembly: false);
            }
        }

        private MetadataImage ReadImage(string path, string? expectedAssemblyName, string relativePath, bool requireAssembly)
        {
            MetadataImage image;
            try
            {
                image = MetadataImage.Read(path, expectedAssemblyName, relativePath, _cancellationToken);
            }
            catch (BadImageFormatException exception)
            {
                throw new InvalidDataException("A required coverage metadata file has an unsupported or malformed format.", exception);
            }

            if (requireAssembly != image.IsAssembly)
            {
                image.Dispose();
                throw new InvalidDataException("Unexpected assembly or module metadata.");
            }

            _images.Add(path, image);
            _snapshots.Add(image.Snapshot);
            if (image.IsAssembly)
            {
                _assemblies[image.AssemblyName] = image;
            }

            return image;
        }

        /// <summary>Enumerates the type definitions in one bound image.</summary>
        public IEnumerable<TypeNode> GetTypes(MetadataImage image)
        {
            foreach (var handle in image.Reader.TypeDefinitions)
            {
                yield return GetTypeNode(image, handle);
            }
        }

        private TypeNode GetTypeNode(MetadataImage image, TypeDefinitionHandle handle, int depth = 0)
        {
            CheckNesting(depth);
            if (_types.TryGetValue((image, handle), out var cached))
            {
                return cached;
            }

            var definition = image.Reader.GetTypeDefinition(handle);
            var name = image.Reader.GetString(definition.Name);
            var declaring = definition.GetDeclaringType();
            var fullName = declaring.IsNil
                ? JoinTypeName(image.Reader.GetString(definition.Namespace), name)
                : GetTypeNode(image, declaring, depth + 1).FullName + "+" + name;
            var identity = new TypeIdentity(
                image.AssemblyName,
                image.ModuleName,
                image.ModuleVersionId,
                MetadataTokens.GetToken(handle));
            var node = new TypeNode(image, handle, fullName, identity);
            _types.Add((image, handle), node);
            return node;
        }

        public void Dispose()
        {
            foreach (var image in _images.Values)
            {
                image.Dispose();
            }
        }
    }

    private sealed class MetadataImage : IDisposable
    {
        private readonly PEReader _peReader;

        private MetadataImage(string relativePath, string digest, string? expectedAssemblyName, PEReader peReader)
        {
            _peReader = peReader;
            if (!_peReader.HasMetadata)
            {
                throw new BadImageFormatException("The file has no managed metadata.");
            }

            Reader = _peReader.GetMetadataReader();
            IsAssembly = Reader.IsAssembly;
            ModuleName = Reader.GetString(Reader.GetModuleDefinition().Name);
            ModuleVersionId = Reader.GetGuid(Reader.GetModuleDefinition().Mvid);
            if (IsAssembly)
            {
                var definition = Reader.GetAssemblyDefinition();
                AssemblyName = Reader.GetString(definition.Name);
                AssemblyMajorVersion = definition.Version.Major;
                PublicKeyToken = MetadataContext.GetPublicKeyToken(Reader.GetBlobBytes(definition.PublicKey), definition.Flags);
            }
            else
            {
                AssemblyName = expectedAssemblyName ?? string.Empty;
                AssemblyMajorVersion = 0;
                PublicKeyToken = string.Empty;
            }

            if (expectedAssemblyName is not null
                && !string.Equals(AssemblyName, expectedAssemblyName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("A metadata file has a different compiled assembly identity.");
            }

            Snapshot = new MetadataFileSnapshot(relativePath, AssemblyName, ModuleName, ModuleVersionId, digest, IsAssembly);
        }

        public MetadataReader Reader { get; }
        public string AssemblyName { get; }
        public string ModuleName { get; }
        public Guid ModuleVersionId { get; }
        public string PublicKeyToken { get; }
        public int AssemblyMajorVersion { get; }
        public bool IsAssembly { get; }
        public MetadataFileSnapshot Snapshot { get; }

        public static MetadataImage Read(string path, string? expectedAssemblyName, string relativePath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoLinkRedirect(path);
            using var stream = File.OpenRead(path);
            var digest = Convert.ToHexString(SHA256.HashData(stream));
            stream.Position = 0;
            var reader = new PEReader(stream, PEStreamOptions.PrefetchMetadata);
            try
            {
                return new MetadataImage(relativePath, digest, expectedAssemblyName, reader);
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }

        public void Dispose() => _peReader.Dispose();
    }

    // Only siblings of the selected target can be resolved. Do not search subdirectories
    // (including culture-specific satellite assemblies) or fall back to another load context.
    private static string? FindFile(string root, string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName != Path.GetFileName(fileName) || fileName.IndexOfAny(['*', '?']) >= 0)
            throw new InvalidDataException("A metadata dependency names an invalid file.");
        return new DirectoryInfo(root).EnumerateFiles(fileName).FirstOrDefault(file => PathComparer.Equals(file.Name, fileName))?.FullName;
    }

    private static void EnsureNoLinkRedirect(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null || file.Directory?.LinkTarget is not null)
            throw new InvalidDataException("A required coverage metadata path is redirected through a symbolic link.");
    }
}
