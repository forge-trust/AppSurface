using System.Collections.Immutable;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageResourceDiscoveryTests
{
    [Fact]
    public void Resolve_UsesOnlyStandardProviderRequirementsForDiscoveryAndAddsThemToEveryHost()
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("Providers.dll", """
            using System.Collections.Generic;
            using Xunit;

            namespace ResourceFixture;

            [Trait("TestHost", "alpha")]
            [Trait("TestResource", "database")]
            public sealed class DatabaseFacts
            {
                [Fact]
                public void ReadsDatabase() { }
            }

            [Trait("TestHost", "beta")]
            [Trait("TestResource", "browser")]
            public sealed class MemberProvider
            {
                [Theory]
                [MemberData(nameof(Rows))]
                public void UsesMemberRows(string value) { }

                public static IEnumerable<object[]> Rows => new object[0][];
            }

            [Trait("TestHost", "gamma")]
            [Trait("TestResource", "color")]
            public sealed class ClassProvider
            {
                [Theory]
                [ClassData(typeof(ColorRows))]
                public void UsesClassRows(string value) { }
            }

            public sealed class ColorRows { }

            [Trait("TestHost", "alpha")]
            [Trait("TestResource", "inline-only")]
            public sealed class InlineTheory
            {
                [Theory]
                [InlineData("one")]
                public void UsesInlineRows(string value) { }
            }
            """);

        var requirements = Resolve(target, ["alpha", "beta", "gamma"]);

        AssertSet(requirements.Discovery, "browser", "color");
        AssertSet(requirements.Hosts["alpha"], "database", "inline-only", "browser", "color");
        AssertSet(requirements.Hosts["beta"], "browser", "color");
        AssertSet(requirements.Hosts["gamma"], "browser", "color");
        AssertSet(requirements.Hosts["default"], "browser", "color");
        AssertSet(requirements.All, "database", "inline-only", "browser", "color");
        Assert.Null(requirements.FallbackReason);
    }

    [Fact]
    public void Resolve_KeepsClassDeclarationsOnTheirAssignedHost()
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("ClassScope.dll", """
            using Xunit;

            namespace ResourceFixture;

            [Trait("TestHost", "alpha")]
            [Trait("TestResource", "database")]
            public sealed class DatabaseTests
            {
                [Fact]
                public void One() { }
            }

            [Trait("TestHost", "beta")]
            public sealed class OtherTests
            {
                [Fact]
                public void One() { }
            }
            """);

        var requirements = Resolve(target, ["alpha", "beta"]);

        AssertSet(requirements.Hosts["alpha"], "database");
        Assert.Empty(requirements.Hosts["beta"]);
        Assert.Empty(requirements.Hosts["default"]);
        Assert.Empty(requirements.Discovery);
    }

    [Fact]
    public void Resolve_UsesAssemblyAndModuleIdentityWhenNamesAndMethodTokensMatch()
    {
        using var fixture = new FixtureDirectory();
        var firstBase = fixture.Compile("FirstBase.dll", """
            using Xunit;
            namespace Duplicate;
            public class SameBase
            {
                [Fact]
                [Trait("TestResource", "first")]
                public void SameMethod() { }
            }
            """);
        var secondBase = fixture.Compile("SecondBase.dll", """
            using Xunit;
            namespace Duplicate;
            public class SameBase
            {
                [Fact]
                [Trait("TestResource", "second")]
                public void SameMethod() { }
            }
            """);
        var target = fixture.Compile("IdentityTarget.dll", """
            extern alias First;
            extern alias Second;
            using Xunit;
            namespace ResourceFixture;

            [Trait("TestHost", "alpha")]
            public sealed class FirstCase : First::Duplicate.SameBase { }

            [Trait("TestHost", "beta")]
            public sealed class SecondCase : Second::Duplicate.SameBase { }
            """,
            AliasedReference(firstBase, "First"),
            AliasedReference(secondBase, "Second"));

        var requirements = Resolve(target, ["alpha", "beta"]);

        AssertSet(requirements.Hosts["alpha"], "first");
        AssertSet(requirements.Hosts["beta"], "second");
        Assert.Empty(requirements.Discovery);
        AssertSet(requirements.All, "first", "second");
    }

    [Fact]
    public void Resolve_IncludesCollectionTraitsAndFallsBackForCustomTestDiscovery()
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("CustomDiscovery.dll", """
            using System.Collections.Generic;
            using Xunit;

            namespace ResourceFixture;

            [CollectionDefinition("browser-suite")]
            [Trait("TestResource", "browser")]
            public sealed class BrowserCollection { }

            [Collection("browser-suite")]
            [Trait("TestHost", "alpha")]
            public sealed class BrowserProvider
            {
                [Theory]
                [MemberData(nameof(Rows))]
                public void Row(string value) { }

                public static IEnumerable<object[]> Rows => new object[0][];
            }

            public sealed class CustomFactAttribute : FactAttribute { }

            [Trait("TestHost", "beta")]
            public sealed class CustomTest
            {
                [CustomFact]
                [Trait("TestResource", "custom")]
                public void RunsCustomDiscovery() { }
            }

            [Trait("TestHost", "gamma")]
            public sealed class OrdinaryFact
            {
                [Fact]
                [Trait("TestResource", "database")]
                public void RunsOrdinarily() { }
            }
            """);

        var requirements = Resolve(target, ["alpha", "beta", "gamma"]);

        Assert.Equal("custom discovery", requirements.FallbackReason);
        AssertSet(requirements.Discovery, "browser", "custom", "database");
        AssertSet(requirements.All, "browser", "custom", "database");
        foreach (var hostRequirements in requirements.Hosts.Values)
        {
            AssertSet(hostRequirements, "browser", "custom", "database");
        }
    }

    [Fact]
    public void Resolve_InheritsCollectionMembershipAndCombinesMethodTraits()
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("InheritedCollection.dll", """
            using Xunit;

            namespace ResourceFixture;

            [CollectionDefinition("shared")]
            [Trait("TestResource", "collection")]
            public sealed class SharedCollection { }

            [Collection("shared")]
            [Trait("TestHost", "alpha")]
            [Trait("TestResource", "base")]
            public abstract class BaseTests { }

            public sealed class DerivedTests : BaseTests
            {
                [Fact]
                [Trait("TestResource", "method")]
                public void DerivedFact() { }
            }

            [Trait("TestHost", "beta")]
            public sealed class SiblingTests
            {
                [Fact]
                public void SiblingFact() { }
            }
            """);

        var requirements = Resolve(target, ["alpha", "beta"]);

        AssertSet(requirements.Hosts["alpha"], "base", "method", "collection");
        Assert.Empty(requirements.Hosts["beta"]);
        Assert.Empty(requirements.Hosts["default"]);
        Assert.Empty(requirements.Discovery);
    }

    [Fact]
    public void Resolve_AppliesProjectAndHostItemsToTestsAndProviderDiscovery()
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("ItemsAndProvider.dll", """
            using System.Collections.Generic;
            using Xunit;

            namespace ResourceFixture;

            [Trait("TestHost", "alpha")]
            public sealed class Provider
            {
                [Theory]
                [MemberData(nameof(Rows))]
                public void Row(string value) { }

                public static IEnumerable<object[]> Rows => new object[0][];
            }

            [Trait("TestHost", "beta")]
            public sealed class Other
            {
                [Fact]
                public void Fact() { }
            }
            """);
        (string Id, string? Host)[] items =
        [
            ("project", null),
            ("alpha-item", "alpha"),
            ("beta-item", "beta")
        ];

        var requirements = Resolve(target, ["alpha", "beta"], items);

        AssertSet(requirements.Discovery, "project", "alpha-item");
        AssertSet(requirements.Hosts["alpha"], "project", "alpha-item");
        AssertSet(requirements.Hosts["beta"], "project", "alpha-item", "beta-item");
        AssertSet(requirements.Hosts["default"], "project", "alpha-item");
        AssertSet(requirements.All, "project", "alpha-item", "beta-item");

        var otherTarget = fixture.Compile("OtherTarget.dll", "namespace OtherResourceFixture; public sealed class Target { }");
        var otherRequirements = Resolve(otherTarget, ["alpha", "beta"], [("other-target", "beta")]);
        AssertSet(otherRequirements.All, "other-target");
        AssertSet(otherRequirements.Hosts["beta"], "other-target");
        AssertSet(otherRequirements.Discovery, "other-target");
        AssertSet(otherRequirements.Hosts["default"], "other-target");
    }

    [Fact]
    public void Resolve_DoesNotSpreadNamedItemsForOrdinaryStaticDiscovery()
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("NamedItems.dll", """
            using Xunit;
            namespace ResourceFixture;

            [Trait("TestHost", "alpha")]
            public sealed class AlphaFact
            {
                [Fact]
                public void Fact() { }
            }

            [Trait("TestHost", "beta")]
            public sealed class BetaFact
            {
                [Fact]
                public void Fact() { }
            }
            """);

        var requirements = Resolve(target, ["alpha", "beta"], [("alpha-only", "alpha")]);

        Assert.Empty(requirements.Discovery);
        AssertSet(requirements.Hosts["alpha"], "alpha-only");
        Assert.Empty(requirements.Hosts["beta"]);
        Assert.Empty(requirements.Hosts["default"]);
        AssertSet(requirements.All, "alpha-only");
    }

    [Fact]
    public void Resolve_MapsDefaultItemsAndUnassignedTestsToTheImplicitHost()
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("DefaultHost.dll", """
            using Xunit;
            namespace ResourceFixture;

            public sealed class UnassignedFact
            {
                [Fact]
                public void Fact() { }
            }

            [Trait("TestHost", "alpha")]
            public sealed class NamedFact
            {
                [Fact]
                public void Fact() { }
            }
            """);

        var requirements = Resolve(target, ["alpha"], [("default-item", "default")]);

        AssertSet(requirements.Hosts["default"], "default-item");
        Assert.Empty(requirements.Hosts["alpha"]);
        Assert.Empty(requirements.Discovery);
    }

    [Fact]
    public void Resolve_DeduplicatesResourceIdsWithoutCaseSensitivity()
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("CaseInsensitive.dll", """
            using Xunit;
            namespace ResourceFixture;

            [Trait("TestHost", "alpha")]
            public sealed class FactWithRepeatedClaims
            {
                [Fact]
                [Trait("TestResource", "Postgres")]
                [Trait("TestResource", "postgres")]
                public void Fact() { }
            }
            """);

        var requirements = Resolve(target, ["alpha"], [("POSTGRES", null), ("postgres", "alpha")]);

        AssertSet(requirements.Hosts["alpha"], "Postgres");
        AssertSet(requirements.Hosts["default"], "POSTGRES");
        Assert.Empty(requirements.Discovery);
        AssertSet(requirements.All, "Postgres");
    }

    [Fact]
    public void Resolve_UsesTheFullProjectUnionForNonXunitDiscovery()
    {
        using var fixture = new FixtureDirectory();
        var source = typeof(CoverageRunWorkflow).Assembly.Location;
        var target = TestPathUtils.PathUnder(fixture.Root, Path.GetFileName(source));
        File.Copy(source, target);

        var requirements = Resolve(target, ["alpha"], [("database", "alpha")]);

        AssertSet(requirements.Discovery, "database");
        Assert.Equal("unknown discovery", requirements.FallbackReason);
        AssertSet(requirements.Hosts["alpha"], "database");
        AssertSet(requirements.Hosts["default"], "database");
        AssertSet(requirements.All, "database");
    }

    [Theory]
    [InlineData("NUnit.Framework", "TestCaseSource")]
    [InlineData("Microsoft.VisualStudio.TestTools.UnitTesting", "TestMethod")]
    [InlineData("AnotherRunner", "MysteryData")]
    public void Resolve_MixedDiscoveryKeepsTheProjectUnion(string adapter, string attribute)
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("Mixed.dll", $$"""
            namespace {{adapter}}
            {
                public sealed class {{attribute}}Attribute : System.Attribute { }
            }
            public sealed class Tests
            {
                [Xunit.Fact] public void Known() { }
                [{{adapter}}.{{attribute}}, Xunit.Trait("TestResource", "custom")] public void Other() { }
            }
            """);
        var requirements = Resolve(target, ["db"], [("postgres", "db")]);
        Assert.Equal("unknown discovery", requirements.FallbackReason);
        AssertSet(requirements.Discovery, "custom", "postgres");
        AssertSet(requirements.Hosts["default"], "custom", "postgres");
    }

    [Theory]
    [InlineData("NUnit.Framework", "Test")]
    [InlineData("Microsoft.VisualStudio.TestTools.UnitTesting", "TestMethod")]
    public void Resolve_MixedDiscoveryRecognizesInheritedAdapterAttributes(string adapter, string attribute)
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("Mixed.dll", $$"""
            namespace {{adapter}}
            {
                public class {{attribute}}Attribute : System.Attribute { }
            }
            public class CheckAttribute : {{adapter}}.{{attribute}}Attribute { }
            public sealed class SlowAttribute : CheckAttribute { }
            public sealed class Tests
            {
                [Xunit.Fact] public void Known() { }
                [Slow, Xunit.Trait("TestResource", "custom")] public void Other() { }
            }
            """);
        var requirements = Resolve(target, ["db"], [("postgres", "db")]);
        Assert.Equal("unknown discovery", requirements.FallbackReason);
        AssertSet(requirements.Discovery, "custom", "postgres");
        AssertSet(requirements.Hosts["default"], "custom", "postgres");
        AssertSet(requirements.Hosts["db"], "custom", "postgres");
    }

    [Fact]
    public void Resolve_UsesConservativeUnionForUnknownDiscovery()
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("UnknownFramework.dll", """
            using System;
            namespace ResourceFixture;

            [AttributeUsage(AttributeTargets.Method)]
            public sealed class MysteryDataAttribute : Attribute { }

            public sealed class UnknownTests
            {
                [MysteryData]
                public void ProviderLikeMethod() { }
            }

            public sealed class OtherTests
            {
                public void OtherMethod() { }
            }
            """);

        var requirements = Resolve(target, ["alpha", "beta"],
        [
            ("alpha-resource", "alpha"),
            ("beta-resource", "beta")
        ]);

        Assert.Equal("unknown discovery", requirements.FallbackReason);
        AssertSet(requirements.Discovery, "alpha-resource", "beta-resource");
        AssertSet(requirements.Hosts["alpha"], "alpha-resource", "beta-resource");
        AssertSet(requirements.Hosts["beta"], "alpha-resource", "beta-resource");
        AssertSet(requirements.Hosts["default"], "alpha-resource", "beta-resource");
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("bad/id", false)]
    [InlineData("é", false)]
    [InlineData("a", true)]
    [InlineData("abc_-.9", true)]
    public void IsValidId_EnforcesTheAsciiResourceGrammar(string value, bool expected)
    {
        Assert.Equal(expected, CoverageResourceResolver.IsValidId(value));
        Assert.Equal(expected, CoverageResourceResolver.IsValidId(value.ToUpperInvariant()));
    }

    [Fact]
    public void IsValidId_AcceptsSixtyFourCharactersAndRejectsSixtyFive()
    {
        Assert.True(CoverageResourceResolver.IsValidId(new string('a', 64)));
        Assert.False(CoverageResourceResolver.IsValidId(new string('a', 65)));
    }

    [Fact]
    public void ValidateItems_RejectsInvalidHostsIdsAndUnknownAssignments()
    {
        Assert.Throws<FormatException>(() => CoverageResourceResolver.ValidateItems(["alpha", "Alpha"], []));
        Assert.Throws<FormatException>(() => CoverageResourceResolver.ValidateItems(["default"], []));
        Assert.Throws<FormatException>(() => CoverageResourceResolver.ValidateItems(["bad/host"], []));
        Assert.Throws<FormatException>(() => CoverageResourceResolver.ValidateItems([], [("", null)]));
        Assert.Throws<FormatException>(() => CoverageResourceResolver.ValidateItems([], [("resource", "missing")]));
        Assert.Throws<FormatException>(() => CoverageResourceResolver.ValidateItems(["alpha"], [("resource", "ALPHA2")]));

        CoverageResourceResolver.ValidateItems([], [(new string('x', 64), "default")]);
    }

    [Fact]
    public void Resolve_RejectsInvalidStaticTraitIdsAndRoutesUnlistedHostsToDefault()
    {
        using var fixture = new FixtureDirectory();
        var invalidResource = fixture.Compile("InvalidResource.dll", """
            using Xunit;
            namespace ResourceFixture;
            public sealed class InvalidFact
            {
                [Fact]
                [Trait("TestResource", "bad/id")]
                public void Fact() { }
            }
            """);
        var unknownHost = fixture.Compile("UnknownHost.dll", """
            using Xunit;
            namespace ResourceFixture;
            [Trait("TestHost", "missing")]
            [Trait("TestResource", "postgres")]
            public sealed class UnknownHostFact
            {
                [Fact]
                public void Fact() { }
            }
            """);

        Assert.Throws<FormatException>(() => Resolve(invalidResource));
        var requirements = Resolve(unknownHost, ["alpha"]);
        AssertSet(requirements.Hosts["default"], "postgres");
        Assert.Empty(requirements.Hosts["alpha"]);
    }

    [Fact]
    public void Verify_RechecksResolvedDependenciesInOriginalAndIsolatedOutputs()
    {
        using var source = new FixtureDirectory();
        using var copy = new FixtureDirectory();
        var dependency = source.Compile("MetadataBase.dll", """
            namespace ResourceFixture;
            public class BaseType { }
            """);
        var target = source.Compile("VerifyTarget.dll", """
            namespace ResourceFixture;
            public sealed class TestType : BaseType { }
            """, MetadataReference.CreateFromFile(dependency));
        var requirements = Resolve(target);
        File.Copy(target, TestPathUtils.PathUnder(copy.Root, "VerifyTarget.dll"));
        File.Copy(dependency, TestPathUtils.PathUnder(copy.Root, "MetadataBase.dll"));

        requirements.Verify(copy.Root, CancellationToken.None);
        requirements.Verify(null, CancellationToken.None);

        using var replacement = new FixtureDirectory();
        var changedTarget = replacement.Compile("VerifyTarget.dll", """
            namespace ResourceFixture;
            public sealed class TestType : BaseType
            {
                public void Changed() { }
            }
            """, MetadataReference.CreateFromFile(dependency));
        File.Copy(changedTarget, TestPathUtils.PathUnder(copy.Root, "VerifyTarget.dll"), overwrite: true);
        Assert.Throws<InvalidDataException>(() => requirements.Verify(copy.Root, CancellationToken.None));

        File.Copy(target, TestPathUtils.PathUnder(copy.Root, "VerifyTarget.dll"), overwrite: true);
        var changedDependency = replacement.Compile("MetadataBase.dll", """
            namespace ResourceFixture;
            public class BaseType
            {
                public void Changed() { }
            }
            """);
        File.Copy(changedDependency, TestPathUtils.PathUnder(copy.Root, "MetadataBase.dll"), overwrite: true);

        Assert.Throws<InvalidDataException>(() => requirements.Verify(copy.Root, CancellationToken.None));
        requirements.Verify(null, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Verify_ReportsTheMalformedFileInOriginalAndIsolatedOutputs(bool isolated)
    {
        using var source = new FixtureDirectory();
        using var copy = new FixtureDirectory();
        const string name = "VerifyTarget.dll";
        var target = source.Compile(name, "public sealed class TestType { }");
        var requirements = Resolve(target);
        var root = isolated ? copy.Root : source.Root;
        File.WriteAllText(TestPathUtils.PathUnder(root, name), "truncated");

        var error = Assert.Throws<InvalidDataException>(() =>
            requirements.Verify(isolated ? root : null, CancellationToken.None));

        Assert.IsType<BadImageFormatException>(error.InnerException);
        Assert.Contains(name, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(root, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_ObservesCancellationAndRejectsMalformedMetadata()
    {
        using var fixture = new FixtureDirectory();
        var malformed = TestPathUtils.PathUnder(fixture.Root, "Malformed.dll");
        File.WriteAllText(malformed, "not a managed assembly");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => Resolve(malformed, token: cancelled.Token));
        var error = Assert.Throws<InvalidDataException>(() => Resolve(malformed));
        Assert.IsType<BadImageFormatException>(error.InnerException);
        Assert.Contains("Malformed.dll", error.Message, StringComparison.Ordinal);
    }

    private static CoverageResourceResolver.CoverageResourceRequirements Resolve(
        string targetPath,
        IReadOnlyList<string>? hosts = null,
        IReadOnlyList<(string Id, string? Host)>? items = null,
        CancellationToken token = default) =>
        CoverageResourceResolver.Resolve(targetPath, hosts ?? [], items ?? [], token);

    private static void AssertSet(IReadOnlyList<string> actual, params string[] expected)
    {
        Assert.Equal(expected.Length, actual.Count);
        foreach (var value in expected)
        {
            Assert.Contains(value, actual, StringComparer.OrdinalIgnoreCase);
        }
    }

    private static MetadataReference AliasedReference(string path, string alias) =>
        MetadataReference.CreateFromFile(path,
            MetadataReferenceProperties.Assembly.WithAliases(ImmutableArray.Create(alias)));

    private static IReadOnlyList<MetadataReference> CreatePlatformReferences()
    {
        var trustedAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        var paths = (trustedAssemblies ?? typeof(object).Assembly.Location)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        paths.Add(typeof(FactAttribute).Assembly.Location);

        return paths.Select(path => MetadataReference.CreateFromFile(path)).ToArray();
    }

    [Fact]
    public void Resolve_CollectionAddsOnlyResourcesAndCannotRerouteATest()
    {
        using var fixture = new FixtureDirectory();
        var path = fixture.Compile("Collections.dll", """
            using Xunit;
            [CollectionDefinition("shared")]
            [Trait("TestHost", "named")]
            [Trait("TestResource", "database")]
            public sealed class Collection { }
            [Collection("shared")]
            public sealed class Cases { [Fact] public void UsesCollection() { } }
            """);
        var requirements = Resolve(path, ["named"]);
        AssertSet(requirements.Hosts["default"], "database");
        Assert.Empty(requirements.Hosts["named"]);
        Assert.Empty(requirements.Discovery);
    }

    [Fact]
    public void Resolve_UsesOnlyTheNearestCollectionMembership()
    {
        using var fixture = new FixtureDirectory();
        var target = fixture.Compile("DerivedCollection.dll", """
            using Xunit;
            [CollectionDefinition("old"), Trait("TestResource", "old")]
            public class Old { }
            [Trait("TestResource", "inherited")] public abstract class Shared { }
            [CollectionDefinition("new"), Trait("TestResource", "new")]
            public class Current : Shared { }
            [Collection("old")] public abstract class Base { [Fact] public void Run() { } }
            [Collection("new")] public sealed class Derived : Base { }
            """);
        AssertSet(Resolve(target, []).Hosts["default"], "inherited", "new");
    }

    [Fact]
    public void Resolve_TracksInheritedMethodsOnConstructedAndNestedBaseClasses()
    {
        using var fixture = new FixtureDirectory();
        var path = fixture.Compile("Inheritance.dll", """
            using Xunit;
            public static class Nest
            {
                [Trait("TestResource", "queue")]
                public abstract class Parent<T>
                {
                    [Fact] public void Inherited() { }
                }
            }
            [Trait("TestHost", "alpha")]
            public sealed class Derived : Nest.Parent<int> { }
            """);
        var requirements = Resolve(path, ["alpha"]);
        AssertSet(requirements.Hosts["alpha"], "queue");
        Assert.Empty(requirements.Hosts["default"]);
    }

    [Fact]
    public void Resolve_MapsInheritedFactsAndProviderDataToTheEffectiveOverrideTraits()
    {
        using var fixture = new FixtureDirectory();
        var parent = fixture.Compile("VirtualBase.dll", """
            using Xunit;
            public abstract class Parent
            {
                [Fact, Trait("TestResource", "old")]
                public virtual void Read() { }
                [Fact, Trait("TestResource", "disk")]
                public virtual void Copy() { }
                [Theory, MemberData(nameof(Rows))]
                public virtual void Query(int i) { }
                public static System.Collections.Generic.IEnumerable<object[]> Rows => [[1]];
                public virtual void Query() { }
            }
            """);
        var path = fixture.Compile("Overrides.dll", """
            using Xunit;
            public abstract class Middle : Parent
            {
                [Trait("TestHost", "db"), Trait("TestResource", "postgres")]
                public override void Read() { }
            }
            public sealed class Cases : Middle
            {
                public override void Read() { }
                public override void Copy() { }
                [Trait("TestResource", "browser")]
                public override void Query(int i) { }
                public override string ToString() => "not a test";
            }
            """, MetadataReference.CreateFromFile(parent));
        var requirements = Resolve(path, ["db"]);
        AssertSet(requirements.Hosts["db"], "browser", "postgres");
        AssertSet(requirements.Hosts["default"], "browser", "disk");
        AssertSet(requirements.Discovery, "browser");
    }

    [Fact]
    public void Resolve_AmbiguousVirtualOverloadsKeepAllPotentialClaims()
    {
        using var fixture = new FixtureDirectory();
        var path = fixture.Compile("Overloads.dll", """
            using Xunit;
            public abstract class Parent
            {
                [Theory, InlineData(1), Trait("TestResource", "disk")]
                public virtual void Read(int i) { }
                [Theory, InlineData("x"), Trait("TestResource", "cache")]
                public virtual void Read(string s) { }
            }
            public sealed class Cases : Parent
            {
                [Trait("TestHost", "db"), Trait("TestResource", "postgres")]
                public override void Read(int i) { }
            }
            """);
        var requirements = Resolve(path, ["db"]);
        AssertSet(requirements.Discovery, "cache", "disk", "postgres");
        Assert.All(requirements.Hosts.Values, ids => AssertSet(ids, "cache", "disk", "postgres"));
    }

    [Fact]
    public void Resolve_UsesTheProjectUnionForCustomDataProvidersRegardlessOfName()
    {
        using var fixture = new FixtureDirectory();
        var path = fixture.Compile("Rows.dll", """
            using System;
            using Xunit;
            using Xunit.Sdk;
            public abstract class ExternalRows : DataAttribute { }
            public sealed class ValuesAttribute : ExternalRows
            {
                public override System.Collections.Generic.IEnumerable<object[]> GetData(System.Reflection.MethodInfo method)
                    => throw new InvalidOperationException("Must never run");
            }
            public sealed class Tests
            {
                [Theory, Values, Trait("TestResource", "queue")]
                public void Row(int value) { }
            }
            """);
        var requirements = Resolve(path, ["alpha"], [("api", "alpha")]);
        Assert.Equal("custom discovery", requirements.FallbackReason);
        AssertSet(requirements.Discovery, "api", "queue");
        Assert.All(requirements.Hosts.Values, host => AssertSet(host, "api", "queue"));
    }

    [Theory]
    [InlineData("Runtime")]
    [InlineData("Derived")]
    public void Resolve_RejectsUnboundedCustomTraitDiscoveryWithNoProjectDeclaration(string trait)
    {
        using var fixture = new FixtureDirectory();
        var path = fixture.Compile("Dynamic.dll", $$"""
            using Xunit;
            using Xunit.Sdk;
            [TraitDiscoverer("RuntimeDiscoverer", "External")]
            public class RuntimeAttribute : System.Attribute, ITraitAttribute { }
            public sealed class DerivedAttribute : RuntimeAttribute { }
            public sealed class Tests
            {
                [Fact, {{trait}}] public void Case() { }
            }
            """);
        var error = Assert.Throws<InvalidDataException>(() => Resolve(path, ["alpha"], [("db", "alpha")]));
        Assert.Contains("project-wide", error.Message, StringComparison.Ordinal);
        var declared = Resolve(path, ["alpha"], [("db", null), ("browser", "alpha")]);
        AssertSet(declared.Discovery, "browser", "db");
        AssertSet(declared.Hosts["default"], "browser", "db");
    }

    [Fact]
    public void Resolve_RequiresBaseAssembliesAndRejectsMissingOrRedirectedLaunchFiles()
    {
        using var fixture = new FixtureDirectory();
        using var other = new FixtureDirectory();
        var dependency = fixture.Compile("Common.dll", "public abstract class Base { }");
        var target = fixture.Compile("Consumer.dll", "public class Cases : Base { }", MetadataReference.CreateFromFile(dependency));
        var verified = Resolve(target);
        var alternate = TestPathUtils.PathUnder(other.Root, "Common.dll");
        File.Move(dependency, alternate);
        Assert.Throws<InvalidDataException>(() => verified.Verify(null, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => Resolve(target));
        fixture.Compile("Common.dll", "public class Different { }");
        Assert.Throws<InvalidDataException>(() => Resolve(target));
        File.Delete(dependency);
        File.Copy(target, dependency);
        Assert.Throws<InvalidDataException>(() => Resolve(target));
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(dependency);
            File.CreateSymbolicLink(dependency, alternate);
            Assert.Throws<InvalidDataException>(() => verified.Verify(null, CancellationToken.None));
        }
    }

    [Fact]
    public void Resolve_StopsAtSharedFrameworkTypesOutsideTheTargetDirectory()
    {
        using var fixture = new FixtureDirectory();
        var path = fixture.Compile("AspNet.dll", """
            public class Controller : Microsoft.AspNetCore.Mvc.ControllerBase { }
            public class Cases
            {
                [Xunit.Fact, Xunit.Trait("TestResource", "pg")] public void Test() { }
            }
            """);
        AssertSet(Resolve(path).Hosts["default"], "pg");
    }

    [Fact]
    public void Resolve_AccountsForNetModulesAndRejectsChangedOrMissingModules()
    {
        using var fixture = new FixtureDirectory();
        var module = fixture.Compile("Cases.netmodule", """
            using Xunit;
            public abstract class ModuleCases
            {
                [Fact, Trait("TestResource","db")] public void Run() { }
            }
            """);
        var target = fixture.Compile("Manifest.dll", """
            [Xunit.Trait("TestHost","api")] public sealed class Derived : ModuleCases { }
            """, MetadataReference.CreateFromFile(module, MetadataReferenceProperties.Module));

        var requirements = Resolve(target, ["api"]);
        AssertSet(requirements.Hosts["api"], "db");
        Assert.Empty(requirements.Hosts["default"]);
        requirements.Verify(null, CancellationToken.None);
        File.Copy(target, module, overwrite: true);
        Assert.Throws<InvalidDataException>(() => Resolve(target, ["api"]));
        File.Delete(module);
        Assert.Throws<InvalidDataException>(() => Resolve(target, ["api"]));
    }

    [Fact]
    public void Resolve_RejectsExcessiveNestingInReferencedTypes()
    {
        using var fixture = new FixtureDirectory();
        var names = Enumerable.Range(0, 130).Select(i => $"Nested{i}").ToArray();
        var dependency = fixture.Compile("Nested.dll",
            string.Concat(names.Select(name => $"public class {name} {{ ")) + new string('}', names.Length));
        var target = fixture.Compile("Cases.dll", $"public class Cases : {string.Join(".", names)} {{ }}",
            MetadataReference.CreateFromFile(dependency));

        var error = Assert.Throws<InvalidDataException>(() => Resolve(target));
        Assert.Contains("nesting", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Resolve_InheritsNestedBaseFromReferencedAssemblyAndIgnoresUnannotatedCollections()
    {
        using var fixture = new FixtureDirectory();
        var source = fixture.Compile("Dependency.dll", """
            public static class Outer
            {
                public abstract class Parent
                {
                    [Xunit.Fact, Xunit.Trait("TestResource","browser")] public void Run() { }
                }
            }
            """);
        var path = fixture.Compile("WithNestedBase.dll", """
            [Xunit.Collection("NoDefinition")] public class Cases : Outer.Parent { }
            """, MetadataReference.CreateFromFile(source));
        AssertSet(Resolve(path).All, "browser");
    }

    [Theory]
    [InlineData("[Xunit.Collection(\"\")] public class Empty { }")]
    [InlineData("[Xunit.CollectionDefinition(\"\")] public class Empty { }")]
    public void Resolve_RejectsMalformedCollectionMetadata(string declaration)
    {
        using var fixture = new FixtureDirectory();
        var path = fixture.Compile("MalformedCollection.dll", declaration + """
            [Xunit.Collection("Named")] public class Example
            {
                [Xunit.Fact] public void Run() { }
            }
            """);
        Assert.Throws<InvalidDataException>(() => Resolve(path));
    }

    [Fact]
    public void Resolve_FollowsAForwardedBaseAndVerifiesItsImplementationAtLaunch()
    {
        using var fixture = new FixtureDirectory();
        var original = fixture.Compile("Facade.dll", "namespace Moved; public abstract class Parent { }");
        var target = fixture.Compile("Consumer.dll", "public class Cases : Moved.Parent { }",
            MetadataReference.CreateFromImage(File.ReadAllBytes(original)));
        var implementation = fixture.Compile("Implementation.dll", """
            namespace Moved;
            public abstract class Parent
            {
                [Xunit.Fact, Xunit.Trait("TestResource","database")] public void Inherited() { }
            }
            """);
        fixture.Compile("Facade.dll", """
            [assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Moved.Parent))]
            """, MetadataReference.CreateFromImage(File.ReadAllBytes(implementation)));

        var requirements = Resolve(target);
        AssertSet(requirements.Hosts["default"], "database");
        requirements.Verify(null, CancellationToken.None);
        File.Delete(implementation);
        Assert.Throws<InvalidDataException>(() => requirements.Verify(null, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => Resolve(target));
    }

    private sealed class FixtureDirectory : IDisposable
    {
        private static readonly Lazy<IReadOnlyList<MetadataReference>> PlatformReferences = new(CreatePlatformReferences);

        public FixtureDirectory()
        {
            Root = TestPathUtils.PathUnder(Path.GetTempPath(), "coverage-resource-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            File.Copy(typeof(FactAttribute).Assembly.Location, TestPathUtils.PathUnder(Root, "xunit.core.dll"));
        }

        public string Root { get; }

        public string Compile(string fileName, string source, params MetadataReference[] additionalReferences)
        {
            var outputPath = TestPathUtils.PathUnder(Root, fileName);
            var syntax = CSharpSyntaxTree.ParseText(source,
                new CSharpParseOptions(LanguageVersion.Preview),
                path: "fixture.cs");
            var references = PlatformReferences.Value.Concat(additionalReferences);
            var compilation = CSharpCompilation.Create(
                Path.GetFileNameWithoutExtension(fileName),
                [syntax],
                references,
                new CSharpCompilationOptions(
                    fileName.EndsWith(".netmodule", StringComparison.Ordinal)
                        ? OutputKind.NetModule : OutputKind.DynamicallyLinkedLibrary,
                    moduleName: fileName,
                    nullableContextOptions: NullableContextOptions.Enable));

            using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
            var result = compilation.Emit(stream);
            Assert.True(result.Success,
                string.Join(Environment.NewLine, result.Diagnostics
                    .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                    .Select(diagnostic => diagnostic.ToString())));
            return outputPath;
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
