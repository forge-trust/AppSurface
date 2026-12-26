using System.Collections;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

// These synthetic records exercise selection only. They cannot establish APK signatures, payload hashes,
// repository freshness or an installed image. The capture and inspection tests cover those boundaries.
public sealed class AlpinePackageSelectionTests
{
    private static readonly string Hash = new('a', 64);

    // Protects deterministic mixed-policy selection of all six packages. Rejects dependence on input order.
    // The synthetic snapshot cannot establish availability on either public Alpine architecture.
    [Fact]
    public void SixPackageSelectionIsIndependentOfInputOrder()
    {
        var rules = SixRules();
        var candidates = Six("1.37.0-r35", "3.5.11-r0", "1.4-r0")
            .Concat(Six("1.37.0-r34", "3.5.10-r0", "1.4-r0")).ToArray();
        var baseline = Base();
        var first = Select(rules, candidates, baseline);
        var second = Select(rules.Reverse().ToArray(), candidates.Reverse().ToArray(), baseline.Reverse().ToArray());
        Assert.Equal(new[] { "busybox", "busybox-binsh", "libcrypto3", "libssl3", "ssl_client", "zlib" }, first.Select(x => x.Name));
        Assert.Equal(new[] { "1.37.0-r35", "1.37.0-r35", "3.5.11-r0", "3.5.11-r0", "1.37.0-r35", "1.4-r0" }, first.Select(x => x.Version));
        Assert.Equal(first.Select(x => (x.Name, x.Version, x.Checksum)), second.Select(x => (x.Name, x.Version, x.Checksum)));
    }

    // A retained vector must stand on its own. Even a compatible newer signed entry cannot
    // substitute for an incompatible retained version. Synthetic records test selection only.
    [Fact]
    public void ReplayChecksDependenciesWithoutChoosingAnotherRevision()
    {
        var original = Package("busybox", "1.37.0-r34");
        var newer = Package("busybox", "1.37.0-r35");
        var retained = new RuntimeProfile("runtime", "1", RuntimeUpdatePolicy.Template, ["keycloak-26.8.2"])
        {
            RequiredPackages = [new(original.Name, original.Version, Hash, original.Architecture)]
        };
        IReadOnlyList<AlpinePackage> Replay(AlpinePackage package) => AlpinePackageSelection.Select(
            [Rule(original.Name, original.Version, "LatestRevision")], [newer, package], [],
            new Dictionary<string, string>(), "x86_64", default, retained);

        Assert.Equal(original.Version, Assert.Single(Replay(original)).Version);
        ExpectConflict(() => Replay(Package(original.Name, original.Version, dependencies: ["unlisted"])));
    }

    // Protects revision rollover without changing policy. Rejects retaining a disappeared old revision.
    // The fixture does not establish that either revision was signed by an approved authority.
    [Fact]
    public void ReplacementSnapshotAdvancesAllBusyBoxMembers()
    {
        var rules = SixRules();
        var first = Select(rules, Six("1.37.0-r34", "3.5.10-r0", "1.4-r0"), Base());
        var highWater = first.ToDictionary(x => x.Name, x => x.Version, StringComparer.Ordinal);
        var second = Select(rules, Six("1.37.0-r35", "3.5.10-r0", "1.4-r0"), Base(), highWater);
        Assert.All(second.Where(x => x.Origin == "busybox"), x => Assert.Equal("1.37.0-r35", x.Version));
        Assert.Equal(6, second.Count);
    }

    // Protects complete upstream equality for LatestRevision. Rejects prefix and upstream-version changes.
    // The fixture cannot establish package compatibility after a future upstream change.
    [Theory]
    [InlineData("1.37.1-r0")]
    [InlineData("1.37.0.1-r0")]
    [InlineData("1.37.00-r35")]
    [InlineData("1.37.0_p1-r0")]
    [InlineData("1.37.0")]
    public void LatestRevisionRejectsDifferentOrMissingUpstreamRevision(string version)
    {
        var rule = Rule("busybox", "1.37.0-r34", "LatestRevision");
        ExpectConflict(() => Select([rule], [Package("busybox", version)]));
    }

    // Protects the revision floor within an otherwise matching upstream version. Rejects an older signed revision.
    // Synthetic index records cannot establish the freshness or signature of either revision.
    [Fact]
    public void LatestRevisionRejectsEarlierRevisionOfTheSameUpstream()
    {
        var rule = Rule("busybox", "1.37.0-r34", "LatestRevision");
        ExpectConflict(() => Select([rule], [Package("busybox", "1.37.0-r33")]));
    }

    // Protects numeric revision ordering. Rejects lexical ordering that puts r9 above r10.
    // The fixture does not establish upstream compatibility.
    [Fact]
    public void LatestRevisionOrdersNumericRevisions()
    {
        var selected = Select([Rule("p", "1.0-r9", "LatestRevision")],
            [Package("p", "1.0-r9"), Package("p", "1.0-r10")]);
        Assert.Equal("1.0-r10", Assert.Single(selected).Version);
    }

    // Protects numeric upstream components and the absence of an implicit major ceiling. Rejects lexical or semver bounds.
    // Synthetic versions do not prove an application supports the selected major version.
    [Theory]
    [InlineData("3.5.9-r0", "3.5.10-r0", "3.5.10-r0")]
    [InlineData("3.5.9-r0", "4.0-r0", "4.0-r0")]
    [InlineData("1.2-r9", "1.2.0-r0", "1.2.0-r0")]
    [InlineData("1.2", "1.2-r0", "1.2-r0")]
    public void MinimumVersionUsesApkOrdering(string floor, string offered, string expected)
    {
        var selected = Select([Rule("p", floor)], [Package("p", floor), Package("p", offered)]);
        Assert.Equal(expected, Assert.Single(selected).Version);
    }

    // Protects exact identity even when a newer version exists. Rejects an automatic upgrade under Exact.
    // This test cannot verify the APK SHA-256, which belongs to capture.
    [Fact]
    public void ExactRequiresTheLiteralVersionAndLeavesChecksumOpaque()
    {
        var rule = new RuntimePackageConstraint("p", "p", "1.0-r0", Sha256: Hash);
        var selected = Select([rule], [Package("p", "1.0-r1"), Package("p", "1.0-r0", checksum: "Q1opaque")]);
        Assert.Equal("1.0-r0", Assert.Single(selected).Version);
        Assert.Equal("Q1opaque", selected[0].Checksum);
        ExpectConflict(() => Select([rule], [Package("p", "1.0-r1")]));
    }

    // Protects full-version intersection across a source group. Rejects a partial newer BusyBox revision.
    // The synthetic group cannot establish package payload alignment.
    [Fact]
    public void OriginGroupChoosesHighestVersionAvailableForEveryMember()
    {
        var candidates = Six("1.37.0-r34", "3.5.10-r0", "1.4-r0")
            .Concat(Six("1.37.0-r35", "3.5.10-r0", "1.4-r0").Where(x => x.Name == "busybox")).ToArray();
        var selected = Select(SixRules(), candidates, Base());
        Assert.All(selected.Where(x => x.Origin == "busybox"), x => Assert.Equal("1.37.0-r34", x.Version));
    }

    // Protects agreement between member rules. Rejects a source group with contradictory exact and minimum versions.
    // Synthetic records cannot validate a real source build.
    [Fact]
    public void ConflictingRulesWithinAnOriginHaveNoSolution()
    {
        var rules = new[] { Rule("p", "2-r0", origin: "src"), Rule("q", "1-r0", "Exact", "src") };
        var candidates = new[] { Package("p", "2-r0", "src"), Package("q", "1-r0", "src") };
        ExpectConflict(() => Select(rules, candidates));
    }

    // Protects base and protected acceptance floors independently. Rejects both an exact downgrade and a vanished high-water version.
    // The in-memory dictionary cannot attest the integrity of the acceptance record.
    [Theory]
    [InlineData("3-r0", "1-r0")]
    [InlineData("1-r0", "3-r0")]
    public void BaseAndHighWaterPreventDowngrades(string baseline, string accepted)
    {
        var rule = Rule("p", "2-r0", "Exact");
        ExpectConflict(() => Select([rule], [Package("p", "2-r0")], [Package("p", baseline)],
            new Dictionary<string, string> { ["p"] = accepted }));
    }

    // Protects lexicographic origin priority with backtracking. Rejects the higher second group that conflicts with the first.
    // Synthetic dependencies cannot establish an APK install result.
    [Fact]
    public void SearchChoosesHighestCompleteVectorAndBacktracks()
    {
        var rules = new[] { Rule("a", "1-r0"), Rule("b", "1-r0") };
        var candidates = new[]
        {
            Package("a", "1-r0"), Package("a", "2-r0", dependencies: ["b=1-r0"]),
            Package("b", "1-r0"), Package("b", "2-r0")
        };
        Assert.Equal(new[] { "2-r0", "1-r0" }, Select(rules, candidates).Select(x => x.Version));
        candidates[1] = Package("a", "2-r0", dependencies: ["b=3-r0"]);
        Assert.Equal(new[] { "1-r0", "2-r0" }, Select(rules, candidates).Select(x => x.Version));
    }

    // Protects reverse dependencies of unchanged base packages. Rejects a change that breaks an existing consumer.
    // Synthetic base records cannot establish actual installed inventory.
    [Fact]
    public void UnchangedBaseDependenciesConstrainTheSelection()
    {
        var baseline = new[] { Package("consumer", "1-r0", dependencies: ["p=1-r0"]) };
        var candidates = new[] { Package("p", "1-r0"), Package("p", "2-r0") };
        Assert.Equal("1-r0", Assert.Single(Select([Rule("p", "1-r0")], candidates, baseline)).Version);
        ExpectConflict(() => Select([Rule("p", "2-r0")], candidates, baseline));
    }

    // Protects the explicit-change boundary. Rejects installing an unapproved transitive package even when it is available.
    // A synthetic candidate list cannot establish a repository's trust.
    [Fact]
    public void AvailableUnlistedDependencyIsNeverInstalled()
    {
        var candidates = new[] { Package("p", "1-r0", dependencies: ["extra"]), Package("extra", "1-r0") };
        ExpectConflict(() => Select([Rule("p", "1-r0")], candidates));
        Assert.Equal("p", Assert.Single(Select([Rule("p", "1-r0")], candidates, [Package("extra", "1-r0")])).Name);
    }

    // Protects real APK path providers, provided versions, and git suffixes in base dependencies.
    // Synthetic metadata cannot prove files exist at those paths or the provider is signed.
    [Fact]
    public void BaseProvidersAndVersionedDependenciesAreUsed()
    {
        var baseline = new[]
        {
            Package("musl", "1.2.3_git20230425-r0", provides: ["so:libc.musl-x86_64.so.1=1"]),
            Package("shell", "9-r0", provides: ["/bin/sh", "cmd:sh=1.37.0-r34"])
        };
        var candidate = Package("p", "1-r0", dependencies: ["musl>=1.2.3_git20230424", "/bin/sh", "cmd:sh=1.37.0-r34", "so:libc.musl-x86_64.so.1=1"]);
        Assert.Equal("p", Assert.Single(Select([Rule("p", "1-r0")], [candidate], baseline)).Name);
        ExpectConflict(() => Select([Rule("p", "1-r0")], [candidate with { Dependencies = ["cmd:sh=9-r0"] }], baseline));
    }

    // Protects versioned conflicts and unversioned provides. Rejects a matching forbidden provider.
    // Synthetic providers cannot establish APK installation behavior.
    [Fact]
    public void ConflictsOnlyExcludeMatchingVersions()
    {
        var baseline = new[] { Package("shell", "9-r0", provides: ["/bin/sh", "cmd:sh=1-r0"]) };
        var rule = Rule("p", "1-r0");
        Assert.Single(Select([rule], [Package("p", "1-r0", dependencies: ["!cmd:sh>=2-r0", "/bin/sh"])], baseline));
        ExpectConflict(() => Select([rule], [Package("p", "1-r0", dependencies: ["!cmd:sh=1-r0"])], baseline));
        ExpectConflict(() => Select([rule], [Package("p", "1-r0", dependencies: ["/bin/sh=1"])], baseline));
    }

    // Protects APK fuzzy token matching. Rejects a string-prefix match of 1.60 for 1.6.
    // Synthetic versions do not establish the complete apk-tools grammar.
    [Theory]
    [InlineData("1.6.9_p1", true)]
    [InlineData("1.6.0_pre1", true)]
    [InlineData("1.60", false)]
    public void FuzzyDependencyMatchesWholeVersionTokens(string version, bool matches)
    {
        var baseline = new[] { Package("lib", version) };
        var candidate = Package("p", "1-r0", dependencies: ["lib~1.6"]);
        if (matches)
            Assert.Single(Select([Rule("p", "1-r0")], [candidate], baseline));
        else
            ExpectConflict(() => Select([Rule("p", "1-r0")], [candidate], baseline));
    }

    // Protects APK suffix ordering, including the observed git suffix. Rejects treating prereleases as final.
    // The fixture covers the supported tokens only, without executing apk version.
    [Theory]
    [InlineData("1.0_alpha1", "1.0_beta1")]
    [InlineData("1.0_pre1", "1.0_rc1")]
    [InlineData("1.0_rc1", "1.0-r0")]
    [InlineData("1.0-r9", "1.0_git20230424-r0")]
    [InlineData("1.0_git20230424-r0", "1.0_git20230425-r0")]
    public void MinimumVersionOrdersSupportedSuffixes(string lower, string higher)
    {
        Assert.Equal(higher, Assert.Single(Select([Rule("p", lower)], [Package("p", lower), Package("p", higher)])).Version);
    }

    // Protects architecture binding and noarch support. Rejects a candidate from the other platform.
    // Synthetic architecture labels do not establish native platform qualification.
    [Fact]
    public void TargetArchitectureAndNoarchAreTheOnlyEligibleCandidates()
    {
        var rule = Rule("p", "1-r0");
        var candidates = new[] { Package("p", "3-r0", arch: "aarch64"), Package("p", "2-r0", arch: "noarch") };
        Assert.Equal("2-r0", Assert.Single(Select([rule], candidates)).Version);
        ExpectConflict(() => Select([rule], [candidates[0]]));
        Assert.Equal("3-r0", Assert.Single(Select([rule], candidates, architecture: "linux/arm64")).Version);
    }

    // Protects identity uniqueness. Rejects the same name and version with different bytes, origin, or architecture.
    // Opaque checksums in this fixture cannot establish a valid APK signature.
    [Theory]
    [InlineData("checksum")]
    [InlineData("origin")]
    [InlineData("architecture")]
    [InlineData("dependencies")]
    public void ConflictingSignedIdentitiesAreRejected(string change)
    {
        var original = Package("p", "1-r0");
        var other = change switch
        {
            "checksum" => original with { Checksum = "different" },
            "origin" => original with { Origin = "other" },
            "architecture" => original with { Architecture = "noarch" },
            _ => original with { Dependencies = ["missing"] }
        };
        ExpectConflict(() => Select([Rule("p", "1-r0")], [original, other]));
    }

    // Protects identity deduplication and origin fallback. Rejects conflicts between the base and index for the same version.
    // Synthetic records cannot confirm the checksum denotes actual bytes.
    [Fact]
    public void IdenticalRecordsDeduplicateButConflictingBaseIdentityFails()
    {
        var original = Package("p", "1-r0", origin: "");
        Assert.Equal("p", Assert.Single(Select([Rule("p", "1-r0")], [original, original])).Origin);
        ExpectConflict(() => Select([Rule("p", "1-r0")], [original], [original with { Checksum = "different" }]));
    }

    /// <summary>Only the installed binsh architecture may differ. Signed identities remain unambiguous.</summary>
    [Theory]
    [InlineData("x86_64", "aarch64")]
    [InlineData("aarch64", "x86_64")]
    public void PortableBinshIsOnlyAnInstalledToTargetException(string target, string foreign)
    {
        var rule = Rule("busybox-binsh", "1-r0", origin: "busybox");
        var indexed = Package("busybox-binsh", "1-r0", "busybox", target);
        var installed = indexed with { Architecture = "noarch" };
        var selected = Select([rule], [indexed], [installed], architecture: target);
        Assert.Equal(target, Assert.Single(selected).Architecture);

        ExpectConflict(() => Select([rule], [installed], [indexed], architecture: target));
        ExpectConflict(() => Select([rule], [installed, indexed], architecture: target));
        ExpectConflict(() => Select([rule], [indexed, installed], architecture: target));
        ExpectConflict(() => Select([rule], [indexed with { Architecture = foreign }], [installed], architecture: target));
        var other = Package("busybox", "1-r0", arch: target);
        ExpectConflict(() => Select([Rule("busybox", "1-r0")], [other], [other with { Architecture = "noarch" }], architecture: target));
    }

    /// <summary>The portable label cannot mask a changed record, even for an otherwise eligible package.</summary>
    [Theory]
    [InlineData("x86_64")]
    [InlineData("aarch64")]
    public void PortableBinshRetainsAllIdentityChecks(string target)
    {
        var rule = Rule("busybox-binsh", "1-r0", origin: "busybox");
        var indexed = Package("busybox-binsh", "1-r0", "busybox", target);
        var installed = indexed with { Architecture = "noarch" };
        Reject(installed with { Checksum = "different" });
        Reject(installed with { Size = installed.Size + 1 });
        Reject(installed with { Origin = "other" });
        Reject(installed with { Dependencies = ["busybox"] });
        Reject(installed with { Provides = ["cmd:sh=1"] });

        void Reject(AlpinePackage changed) =>
            ExpectConflict(() => Select([rule], [indexed], [changed], architecture: target));
    }

    // Protects rejection of equal APK versions with distinct identities. Rejects arbitrary tie-breaking.
    // Synthetic spellings do not establish that a public repository contains such a tie.
    [Fact]
    public void EqualNumericRevisionsWithDifferentSpellingsAreAmbiguous()
    {
        ExpectConflict(() => Select([Rule("p", "1-r0")], [Package("p", "1-r1"), Package("p", "1-r01")]));
    }

    // Protects virtual-provider uniqueness. Rejects two installed owners of the same capability.
    // The fixture covers the selector's conservative supported provider subset.
    [Fact]
    public void AmbiguousProviderOwnersAreRejected()
    {
        var baseline = new[] { Package("old", "1-r0", provides: ["cmd:tool=1"]) };
        var candidate = Package("p", "1-r0", provides: ["cmd:tool=2"]);
        ExpectConflict(() => Select([Rule("p", "1-r0")], [candidate], baseline));
    }

    // Protects closed policy validation. Rejects unknown modes, absent exact hashes and malformed automatic rules.
    // Synthetic digests cannot establish owner approval.
    [Theory]
    [InlineData("Exact", "1-r0", null)]
    [InlineData("Exact", "1-r0", "ABC")]
    [InlineData("LatestRevision", "1", null)]
    [InlineData("MinimumVersion", "1-r0", "unexpected")]
    [InlineData("Other", "1-r0", null)]
    [InlineData("MinimumVersion", "bad", null)]
    public void InvalidRulesFailBeforeSelection(string mode, string version, string? hash)
    {
        var error = Assert.Throws<KeycloakSecurityException>(() => Select([new("p", "p", version, mode, hash)], [Package("p", "1-r0")]));
        Assert.Equal(KeycloakFailureCode.Invalid, error.Code);
    }

    // Protects the supported APK grammar. Rejects malformed, overflowing and unsupported versions.
    // The examples do not claim full apk-tools version grammar support.
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("1..2", false)]
    [InlineData("1.2-r", false)]
    [InlineData("1.2-r18446744073709551616", false)]
    [InlineData("1.2_bad1", false)]
    [InlineData("1.2~abc", false)]
    [InlineData("1.2.3_git20230424-r0", true)]
    [InlineData("1.1.1w-r2", true)]
    [InlineData("1.0_rc1", true)]
    public void VersionGrammarIsExplicit(string? version, bool valid) => Assert.Equal(valid, AlpinePackageSelection.ValidVersion(version));

    // Protects closed dependency syntax. Rejects tags, malformed operators and unsupported provider constraints.
    // Synthetic strings cannot establish the meaning of other apk-tools constructs.
    [Theory]
    [InlineData("p@edge")]
    [InlineData("p><Q1abc")]
    [InlineData("p=>1")]
    [InlineData("!")]
    public void UnsupportedDependencySyntaxFailsClosed(string dependency)
    {
        ExpectConflict(() => Select([Rule("p", "1-r0")], [Package("p", "1-r0", dependencies: [dependency])]));
    }

    // Protects cancellation before and during enumeration. Rejects a successful partial result after cancellation.
    // The synthetic cancellation does not exercise cancellation in acquisition or installation.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancellationReturnsTypedFailure(bool cancelBefore)
    {
        using var source = new CancellationTokenSource();
        if (cancelBefore)
            source.Cancel();
        var candidates = new CancellingList(source, [Package("p", "1-r0"), Package("p", "2-r0")]);
        var error = Assert.Throws<KeycloakSecurityException>(() => AlpinePackageSelection.Select(
            [Rule("p", "1-r0")], candidates, [], new Dictionary<string, string>(), "x86_64", source.Token));
        Assert.Equal(KeycloakFailureCode.Cancelled, error.Code);
        Assert.Equal(KeycloakEffectState.None, error.Effect);
    }

    // Protects the search bound. Rejects an unbounded combinatorial search for an impossible set.
    // The synthetic workload cannot establish production snapshot performance.
    [Fact]
    public void ExhaustedSearchBoundFailsClosed()
    {
        var rules = Enumerable.Range(0, 16).Select(i => Rule($"p{i:D2}", "1-r0")).ToArray();
        var candidates = rules.SelectMany(r => new[] { Package(r.Name, "1-r0", dependencies: ["missing"]),
            Package(r.Name, "2-r0", dependencies: ["missing"]) }).ToArray();
        var error = ExpectConflict(() => Select(rules, candidates));
        Assert.Contains("bounded", error.NextAction, StringComparison.Ordinal);
    }

    /// <summary>Dense retained constraints must exhaust the work budget even below the search-node bound.</summary>
    [Fact]
    public void DependencyWorkIsBoundedIndependentlyOfSearchDepth()
    {
        // Twelve binary choices give 4096 possible vectors. Every vector checks the fixed package
        // first, then fails on the missing dependency. The tree alone fits under 32768 nodes.
        var rules = Enumerable.Range(0, 12).Select(i => Rule($"p{i:D2}", "1-r0")).ToArray();
        var candidates = rules.SelectMany(rule => new[] { Package(rule.Name, "1-r0", dependencies: ["missing"]),
            Package(rule.Name, "2-r0", dependencies: ["missing"]) }).ToArray();
        var conflicts = Enumerable.Range(0, 512).Select(i => $"!absent-{i}").ToArray();
        var retained = Package("fixed", "1-r0", dependencies: conflicts);
        var error = ExpectConflict(() => Select(rules, candidates, [retained]));
        Assert.Contains("bounded", error.NextAction, StringComparison.Ordinal);
        var unsatisfied = ExpectConflict(() => Select(rules, candidates, [retained with { Dependencies = [] }]));
        Assert.Contains("complete compatible set", unsatisfied.NextAction, StringComparison.Ordinal);
    }

    /// <summary>An installed virtual provider cannot shadow the selected package's own name.</summary>
    [Theory]
    [InlineData("p")]
    [InlineData("p=1-r0")]
    public void FixedProviderCannotClaimManagedName(string capability)
    {
        var baseline = Package("other", "1-r0", provides: [capability]);
        ExpectConflict(() => Select([Rule("p", "1-r0")], [Package("p", "1-r0")], [baseline]));
    }

    // Protects input bounds and duplicate rules. Rejects excessive inventory and conflicting policy names.
    // The fixture does not establish the index reader's byte ceilings.
    [Fact]
    public void ExcessiveRecordsAndDuplicateRulesAreRejected()
    {
        var rule = Rule("p", "1-r0");
        var package = Package("p", "1-r0");
        var error = Assert.Throws<KeycloakSecurityException>(() => Select([rule], Enumerable.Repeat(package, 65_537).ToArray()));
        Assert.Equal(KeycloakFailureCode.Invalid, error.Code);
        ExpectConflict(() => Select([rule, rule with { Version = "2-r0" }], [package]));
    }

    // Protects validation of every authenticated record field. Rejects malformed installed metadata before search.
    // These synthetic records cannot establish APK authenticity or payload integrity.
    [Theory]
    [InlineData("null")]
    [InlineData("name")]
    [InlineData("long-name")]
    [InlineData("origin")]
    [InlineData("version")]
    [InlineData("architecture")]
    [InlineData("checksum-null")]
    [InlineData("checksum-empty")]
    [InlineData("checksum-long")]
    [InlineData("checksum-space")]
    [InlineData("size")]
    [InlineData("dependencies-null")]
    [InlineData("provides-null")]
    [InlineData("dependencies-many")]
    [InlineData("provides-many")]
    [InlineData("entry-null")]
    [InlineData("entry-empty")]
    [InlineData("entry-long")]
    [InlineData("duplicate-dependency")]
    [InlineData("duplicate-provide")]
    public void MalformedInstalledRecordsFailClosed(string defect)
    {
        var package = Package("p", "1-r0");
        var malformed = defect switch
        {
            "null" => null!,
            "name" => package with { Name = "../p" },
            "long-name" => package with { Name = new string('p', 129) },
            "origin" => package with { Origin = "bad/origin" },
            "version" => package with { Version = "1_bad" },
            "architecture" => package with { Architecture = "" },
            "checksum-null" => package with { Checksum = null! },
            "checksum-empty" => package with { Checksum = "" },
            "checksum-long" => package with { Checksum = new string('a', 257) },
            "checksum-space" => package with { Checksum = "Q1 invalid" },
            "size" => package with { Size = 0 },
            "dependencies-null" => package with { Dependencies = null! },
            "provides-null" => package with { Provides = null! },
            "dependencies-many" => package with { Dependencies = Enumerable.Repeat("x", 513).ToArray() },
            "provides-many" => package with { Provides = Enumerable.Repeat("x", 513).ToArray() },
            "entry-null" => package with { Dependencies = [null!] },
            "entry-empty" => package with { Provides = [""] },
            "entry-long" => package with { Dependencies = [new string('x', 257)] },
            "duplicate-dependency" => package with { Dependencies = ["p", "p"] },
            _ => package with { Provides = ["cmd:p", "cmd:p"] }
        };
        ExpectConflict(() => Select([Rule("p", "1-r0")], [package], [malformed]));
    }

    // Protects the candidate boundary and the ordinal managed-name filter. Foreign or unlisted records
    // cannot supply a managed package, while a null record or missing managed architecture is rejected.
    // This does not validate unlisted index records for other consumers.
    [Fact]
    public void CandidateFilteringRejectsMissingRecordsAndIgnoresUnrelatedRecords()
    {
        var rule = Rule("p", "1-r0");
        var package = Package("p", "1-r0");
        ExpectConflict(() => Select([rule], [null!]));
        ExpectConflict(() => Select([rule], [package with { Architecture = "" }]));
        ExpectConflict(() => Select([rule], [package with { Origin = "bad/origin" }]));
        Assert.Equal("p", Assert.Single(Select([rule], [package with { Origin = "" }])).Origin);
        Assert.Equal("p", Assert.Single(Select([rule],
            [package with { Name = null!, Version = "bad" }, package with { Architecture = "aarch64", Version = "bad" }, package])).Name);
    }

    // Protects identity comparison after metadata normalization. Rejects changed size or provides for the same version.
    // Reordered synthetic metadata cannot establish the identity of actual APK bytes.
    [Fact]
    public void EquivalentFactsDeduplicateAcrossBaseAndIndex()
    {
        var package = Package("p", "1-r0", dependencies: ["cmd:a", "cmd:b"], provides: ["cmd:a=1", "cmd:b=1"]);
        var reordered = package with { Dependencies = ["cmd:b", "cmd:a"], Provides = ["cmd:b=1", "cmd:a=1"] };
        var rule = Rule("p", "1-r0");
        var selected = Assert.Single(Select([rule], [package, reordered], [reordered]));
        Assert.Equal(new[] { "cmd:a", "cmd:b" }, selected.Dependencies);
        ExpectConflict(() => Select([rule], [package with { Size = 101 }], [reordered]));
        ExpectConflict(() => Select([rule], [package with { Provides = ["cmd:c=1"] }], [reordered]));
    }

    /// <summary>Inventory order is immaterial. Keep duplicate counts and the exact installed architecture.</summary>
    [Fact]
    public void PackageRecordComparisonKeepsAllIdentityFields()
    {
        var shell = Package("busybox-binsh", "1.37.0-r35", "busybox", "noarch",
            ["busybox", "musl"], ["/bin/sh", "cmd:sh"]);
        var reordered = shell with { Dependencies = ["musl", "busybox"], Provides = ["cmd:sh", "/bin/sh"] };
        Assert.True(shell.MatchesRecord(reordered));
        Assert.False(shell.MatchesRecord(reordered with { Name = "busybox" }));
        Assert.False(shell.MatchesRecord(reordered with { Version = "1.37.0-r34" }));
        Assert.False(shell.MatchesRecord(reordered with { Origin = "other" }));
        Assert.False(shell.MatchesRecord(reordered with { Architecture = "aarch64" }));
        Assert.False(shell.MatchesRecord(reordered with { Checksum = "Q1-other" }));
        Assert.False(shell.MatchesRecord(reordered with { Size = shell.Size + 1 }));
        Assert.False(shell.MatchesRecord(reordered with { Dependencies = ["musl", "musl"] }));
        Assert.False(shell.MatchesRecord(reordered with { Provides = ["/bin/sh", "cmd:sh", "cmd:sh"] }));
    }

    // Protects base and protected-prior identity checks. Rejects foreign or duplicate installed names,
    // wrong origins and unknown or malformed prior entries. Synthetic priors cannot attest acceptance.
    [Theory]
    [InlineData("duplicate-base")]
    [InlineData("foreign-base")]
    [InlineData("wrong-origin-base")]
    [InlineData("unknown-prior")]
    [InlineData("invalid-prior")]
    [InlineData("null-prior")]
    [InlineData("wrong-origin-index")]
    public void InvalidBaseOrPriorIdentityFailsClosed(string defect)
    {
        var package = Package("p", "1-r0");
        AlpinePackage[] baseline = defect switch
        {
            "duplicate-base" => [package, package],
            "foreign-base" => [package with { Architecture = "aarch64" }],
            "wrong-origin-base" => [package with { Origin = "other" }],
            _ => []
        };
        var prior = defect switch
        {
            "unknown-prior" => new Dictionary<string, string> { ["other"] = "1-r0" },
            "invalid-prior" => new Dictionary<string, string> { ["p"] = "bad" },
            "null-prior" => new Dictionary<string, string> { ["p"] = null! },
            _ => new Dictionary<string, string>()
        };
        var candidate = defect == "wrong-origin-index" ? package with { Origin = "other" } : package;
        ExpectConflict(() => Select([Rule("p", "1-r0")], [candidate], baseline, prior));
    }

    // Protects unchanged members of a managed origin. Rejects upgrades that would split the source version.
    // An unrelated origin does not constrain the selected version; the fixture cannot prove payload alignment.
    [Theory]
    [InlineData("same", "1-r0")]
    [InlineData("unrelated", "2-r0")]
    [InlineData("different-versions", null)]
    [InlineData("unavailable", null)]
    public void UnchangedOriginMembersConstrainTheWholeGroup(string scenario, string? expected)
    {
        AlpinePackage[] baseline = scenario switch
        {
            "same" => new[] { Package("sibling", "1-r0", "src", "noarch") },
            "unrelated" => new[] { Package("sibling", "1-r0", "other") },
            "different-versions" => [Package("sibling", "1-r0", "src"), Package("second", "2-r0", "src")],
            _ => [Package("sibling", "3-r0", "src")]
        };
        var rules = new[] { Rule("p", "1-r0", origin: "src") };
        var candidates = new[] { Package("p", "1-r0", "src"), Package("p", "2-r0", "src") };
        if (expected is null)
            ExpectConflict(() => Select(rules, candidates, baseline));
        else
            Assert.Equal(expected, Assert.Single(Select(rules, candidates, baseline)).Version);
    }

    // Protects APK comparison operators in dependency metadata. Rejects a nonmatching version for each operator.
    // Fuzzy comparisons cover complete tokens, with inclusive bounds for <~ and >~.
    [Theory]
    [InlineData("=", false, true, false)]
    [InlineData("<", true, false, false)]
    [InlineData("<=", true, true, false)]
    [InlineData(">", false, false, true)]
    [InlineData(">=", false, true, true)]
    [InlineData("~", false, true, false)]
    [InlineData("<~", true, true, false)]
    [InlineData(">~", false, true, true)]
    public void DependencyOperatorsAcceptAndRejectVersions(string op, bool lower, bool equal, bool higher)
    {
        var rule = Rule("p", "1-r0");
        var fuzzy = op.Contains('~');
        var required = fuzzy ? "1.6" : "2-r0";
        string[] versions = fuzzy ? ["1.5", "1.6.9", "1.7"] : ["1-r0", "2-r0", "3-r0"];
        bool[] matches = [lower, equal, higher];
        var candidate = Package("p", "1-r0", dependencies: [$"lib{op}{required}"]);
        for (var i = 0; i < versions.Length; i++)
        {
            var baseline = new[] { Package("lib", versions[i]) };
            if (matches[i])
                Assert.Single(Select([rule], [candidate], baseline));
            else
                ExpectConflict(() => Select([rule], [candidate], baseline));
        }
    }

    // Protects capability identity across implicit and explicit provides. A repeated identical self-provide
    // is safe, while an unversioned or differently versioned self-provide and multiple owners are ambiguous.
    // The fixture cannot establish which provider apk-tools would install.
    [Theory]
    [InlineData("p=1-r0", true)]
    [InlineData("p=2-r0", false)]
    [InlineData("p", false)]
    [InlineData("cmd:tool=1", false)]
    [InlineData("cmd:tool=2", false)]
    public void ExplicitProvidesCannotIntroduceAmbiguousOwnersOrVersions(string provide, bool valid)
    {
        var rule = Rule("p", "1-r0");
        var candidate = Package("p", "1-r0", provides: [provide]);
        var baseline = new[] { Package("other", "1-r0", provides: ["cmd:tool=2"]) };
        if (valid)
            Assert.Single(Select([rule], [candidate], baseline));
        else
            ExpectConflict(() => Select([rule], [candidate], baseline));
    }

    // Protects the closed capability grammar. Rejects malformed paths, namespaces and operators in both positions.
    // The fixture makes no claim about constructs outside the supported APK subset.
    [Theory]
    [InlineData("/")]
    [InlineData("//bin/sh")]
    [InlineData("/bin/../sh")]
    [InlineData("/bin/./sh")]
    [InlineData("/bin//sh")]
    [InlineData("/bin/sh/")]
    [InlineData("/bin/sh:cmd")]
    [InlineData("so::lib")]
    [InlineData("so:")]
    [InlineData(":lib")]
    [InlineData("foo/bar")]
    [InlineData("bad@edge")]
    [InlineData("_invalid")]
    [InlineData("p=")]
    [InlineData("p==1")]
    [InlineData("p=bad")]
    public void MalformedCapabilitiesFailInDependenciesAndProvides(string text)
    {
        var rule = Rule("p", "1-r0");
        ExpectConflict(() => Select([rule], [Package("p", "1-r0", dependencies: [text])]));
        ExpectConflict(() => Select([rule], [Package("p", "1-r0", provides: [text])]));
    }

    // Protects the narrower provider grammar. Rejects conflicts and comparisons in a provide declaration.
    // This fixture does not define installation policy for alternative providers.
    [Theory]
    [InlineData("!foo")]
    [InlineData("foo>=1")]
    [InlineData("foo~1")]
    public void ProvidesRejectDependencyOnlySyntax(string provide) =>
        ExpectConflict(() => Select([Rule("p", "1-r0")], [Package("p", "1-r0", provides: [provide])]));

    // Protects the supported suffix, letter, revision and leading-zero comparisons. Rejects lexical version sorting.
    // These pairs cover the supported grammar only, without invoking apk-tools.
    [Theory]
    [InlineData("1.0", "1.0a")]
    [InlineData("1.0a", "1.0b")]
    [InlineData("1.0_rc1", "1.0")]
    [InlineData("1.0", "1.0-r0")]
    [InlineData("1.0-r0", "1.0_cvs1")]
    [InlineData("1.0_cvs1", "1.0_svn1")]
    [InlineData("1.0_svn1", "1.0_git1")]
    [InlineData("1.0_git1", "1.0_hg1")]
    [InlineData("1.0_hg1", "1.0_p1")]
    [InlineData("1.0_git", "1.0_git1")]
    [InlineData("1.01", "1.1")]
    public void SupportedVersionPartsOrderConsistently(string lower, string higher)
    {
        var rule = Rule("p", lower);
        Assert.Equal(higher, Assert.Single(Select([rule], [Package("p", lower), Package("p", higher)])).Version);
        Assert.Equal(higher, Assert.Single(Select([rule], [Package("p", higher), Package("p", lower)])).Version);
    }

    // Protects bounded version parsing. Rejects incomplete tokens, numeric overflow and unsupported suffixes.
    // The examples do not claim full apk-tools grammar compatibility.
    [Theory]
    [InlineData(".")]
    [InlineData("1.")]
    [InlineData("1.0ab")]
    [InlineData("1.0a1")]
    [InlineData("1.0_")]
    [InlineData("1.0_git18446744073709551616")]
    [InlineData("18446744073709551616")]
    [InlineData("1.0-r1x")]
    public void MalformedVersionPartsAreRejected(string version) => Assert.False(AlpinePackageSelection.ValidVersion(version));

    // Protects search across numerically tied spellings. The later origin determines the highest complete vector.
    // The synthetic dependencies do not establish installability of an actual package set.
    [Fact]
    public void LaterOriginBreaksAnEarlierVersionTie()
    {
        var rules = new[] { Rule("a", "1-r0"), Rule("b", "1-r0") };
        var candidates = new[]
        {
            Package("a", "2-r01", dependencies: ["b=1-r0"]), Package("a", "2-r1", dependencies: ["b=2-r0"]),
            Package("b", "1-r0"), Package("b", "2-r0")
        };
        Assert.Equal(new[] { "2-r1", "2-r0" }, Select(rules, candidates).Select(x => x.Version));
        Assert.Equal(new[] { "2-r1", "2-r0" }, Select(rules, candidates.Reverse().ToArray()).Select(x => x.Version));
    }

    // Protects invalid selector inputs with typed validation failures. These checks do not attest inventory contents.
    [Theory]
    [InlineData("null-rules")]
    [InlineData("null-candidates")]
    [InlineData("null-base")]
    [InlineData("null-prior")]
    [InlineData("empty-rules")]
    [InlineData("many-rules")]
    [InlineData("many-base")]
    [InlineData("many-priors")]
    [InlineData("architecture")]
    public void InvalidSelectionInputsAreTyped(string defect)
    {
        IReadOnlyList<RuntimePackageConstraint> rules = [Rule("p", "1-r0")];
        IReadOnlyList<AlpinePackage> candidates = [Package("p", "1-r0")];
        IReadOnlyList<AlpinePackage> baseline = [];
        IReadOnlyDictionary<string, string> prior = new Dictionary<string, string>();
        var architecture = "x86_64";
        switch (defect)
        {
            case "null-rules": rules = null!; break;
            case "null-candidates": candidates = null!; break;
            case "null-base": baseline = null!; break;
            case "null-prior": prior = null!; break;
            case "empty-rules": rules = []; break;
            case "many-rules": rules = Enumerable.Repeat(rules[0], 33).ToArray(); break;
            case "many-base": baseline = Enumerable.Repeat(candidates[0], 65_537).ToArray(); break;
            case "many-priors": prior = Enumerable.Range(0, 33).ToDictionary(i => $"p{i}", _ => "1-r0"); break;
            case "architecture": architecture = "arm"; break;
        }
        var error = Assert.Throws<KeycloakSecurityException>(() => AlpinePackageSelection.Select(
            rules, candidates, baseline, prior, architecture, CancellationToken.None));
        Assert.Equal(KeycloakFailureCode.Invalid, error.Code);
        Assert.Equal(KeycloakEffectState.None, error.Effect);
    }

    // Protects policy field validation before any candidate is considered. Rejects malformed names, origins and digests.
    // This fixture does not establish approval of a syntactically valid digest.
    [Theory]
    [InlineData("null-rule")]
    [InlineData("name")]
    [InlineData("origin")]
    [InlineData("leading-name-punctuation")]
    [InlineData("long-origin")]
    [InlineData("null-mode")]
    [InlineData("uppercase-digest")]
    [InlineData("nonhex-digest")]
    public void MalformedPolicyFieldsAreInvalid(string defect)
    {
        var rule = Rule("p", "1-r0", "Exact");
        var malformed = defect switch
        {
            "null-rule" => null!,
            "name" => rule with { Name = "../p" },
            "origin" => rule with { Origin = "bad/origin" },
            "leading-name-punctuation" => rule with { Name = "_p" },
            "long-origin" => rule with { Origin = new string('p', 129) },
            "null-mode" => rule with { Mode = null! },
            "uppercase-digest" => rule with { Sha256 = new string('A', 64) },
            _ => rule with { Sha256 = new string('g', 64) }
        };
        var error = Assert.Throws<KeycloakSecurityException>(() => Select([malformed], [Package("p", "1-r0")]));
        Assert.Equal(KeycloakFailureCode.Invalid, error.Code);
    }

    private static KeycloakSecurityException ExpectConflict(Action action)
    {
        var error = Assert.Throws<KeycloakSecurityException>(action);
        Assert.Equal(KeycloakFailureCode.Conflict, error.Code);
        Assert.Equal(KeycloakEffectState.None, error.Effect);
        return error;
    }

    private static IReadOnlyList<AlpinePackage> Select(IReadOnlyList<RuntimePackageConstraint> rules,
        IReadOnlyList<AlpinePackage> candidates, IReadOnlyList<AlpinePackage>? baseline = null,
        IReadOnlyDictionary<string, string>? highWater = null, string architecture = "x86_64") =>
        AlpinePackageSelection.Select(rules, candidates, baseline ?? [], highWater ?? new Dictionary<string, string>(), architecture, CancellationToken.None);

    private static RuntimePackageConstraint Rule(string name, string version, string mode = "MinimumVersion", string? origin = null) =>
        new(name, origin ?? name, version, mode, mode == "Exact" ? Hash : null);

    private static AlpinePackage Package(string name, string version, string? origin = null, string arch = "x86_64",
        string[]? dependencies = null, string[]? provides = null, string? checksum = null) =>
        new(name, version, origin ?? name, arch, checksum ?? $"Q1-{name}-{version}", 100, dependencies ?? [], provides ?? []);

    private static RuntimePackageConstraint[] SixRules() =>
    [
        Rule("busybox", "1.37.0-r34", "LatestRevision"), Rule("busybox-binsh", "1.37.0-r34", "LatestRevision", "busybox"),
        Rule("ssl_client", "1.37.0-r34", "LatestRevision", "busybox"), Rule("libcrypto3", "3.5.10-r0", origin: "openssl"),
        Rule("libssl3", "3.5.10-r0", origin: "openssl"), Rule("zlib", "1.4-r0", "Exact")
    ];

    private static AlpinePackage[] Six(string busybox, string openssl, string zlib) =>
    [
        Package("busybox", busybox, dependencies: ["so:libc.musl-x86_64.so.1"]),
        Package("busybox-binsh", busybox, "busybox", "noarch", [$"busybox={busybox}"], ["/bin/sh", $"cmd:sh={busybox}"]),
        Package("ssl_client", busybox, "busybox", dependencies: ["so:libssl.so.3"], provides: [$"cmd:ssl_client={busybox}"]),
        Package("libcrypto3", openssl, "openssl", dependencies: ["musl>=1.2.3_git20230424"], provides: ["so:libcrypto.so.3=3"]),
        Package("libssl3", openssl, "openssl", dependencies: [$"libcrypto3={openssl}", "so:libcrypto.so.3"], provides: ["so:libssl.so.3=3"]),
        Package("zlib", zlib, dependencies: ["so:libc.musl-x86_64.so.1"], provides: ["so:libz.so.1=1.3.2"])
    ];

    private static AlpinePackage[] Base() =>
    [
        .. Six("1.37.0-r32", "3.5.9-r0", "1.3.2-r1"),
        Package("musl", "1.2.6-r3", provides: ["so:libc.musl-x86_64.so.1=1"]),
        Package("consumer", "1-r0", dependencies: ["/bin/sh", "musl>=1.2.3_git20230424", "libcrypto3>=3.5", "so:libssl.so.3"])
    ];

    private sealed class CancellingList(CancellationTokenSource source, AlpinePackage[] items) : IReadOnlyList<AlpinePackage>
    {
        public int Count => items.Length;
        public AlpinePackage this[int index] => items[index];
        public IEnumerator<AlpinePackage> GetEnumerator()
        {
            yield return items[0];
            source.Cancel();
            yield return items[1];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
