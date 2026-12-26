using System.Globalization;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>One authenticated APKINDEX or installed-database record.</summary>
/// <remarks><see cref="Checksum"/> is the opaque APKINDEX C: value. Capture must independently verify the complete APK SHA-256.</remarks>
internal sealed record AlpinePackage(string Name, string Version, string Origin, string Architecture, string Checksum,
    long Size, string[] Dependencies, string[] Provides)
{
    /// <summary>The installed binsh record can reflect a portable control under a target-specific BusyBox index.</summary>
    internal bool IsPortableBinsh => Name == "busybox-binsh" && Origin == "busybox" && Architecture == "noarch";

    /// <summary>
    /// Compare all package fields, including the exact architecture and compressed size.
    /// Dependency and provider order can differ in the installed database. Preserve duplicate counts.
    /// </summary>
    internal bool MatchesRecord(AlpinePackage other) =>
        Name == other.Name && Version == other.Version && Origin == other.Origin && Architecture == other.Architecture
        && Checksum == other.Checksum && Size == other.Size
        && SameEntries(Dependencies, other.Dependencies) && SameEntries(Provides, other.Provides);

    // Selection has already sorted both lists. Only sort on demand for unordered inventory records.
    private static bool SameEntries(string[] left, string[] right) =>
        left.Length == right.Length && (left.SequenceEqual(right)
            || left.Order(StringComparer.Ordinal).SequenceEqual(right.Order(StringComparer.Ordinal)));
}

/// <summary>Selects a closed, deterministic set of explicitly authorized Alpine package changes.</summary>
/// <remarks>
/// The caller authenticates the index and base inventory, binds the policy and architecture, and verifies the
/// selected APK bytes against the approved or derived SHA-256. This selector never downloads or installs packages.
/// It supports APK version components, letters, named suffixes and numeric revisions, and rejects unsupported
/// forms. Install-if rules are outside the record contract. The offline installer must prohibit unlisted changes
/// and verify the complete resulting inventory. For same-version portable busybox-binsh, the caller must
/// confirm the signed control declares noarch before accepting the target-specific selection.
/// </remarks>
internal static class AlpinePackageSelection
{
    private const int MaximumRules = 32;
    private const int MaximumRecords = 65_536;
    private const int MaximumFactsPerRecord = 512;
    private const int MaximumSearchNodes = 32_768;
    private const int MaximumWork = 2_000_000;
    private const int MaximumVersionLength = 128;

    // These token ranks and comparisons follow apk-tools' version.c for the supported grammar.
    private enum PartKind { Initial, Digit, Letter, Suffix, SuffixNumber, Revision, End }
    private readonly record struct Part(PartKind Kind, string Text, ulong Number);
    private sealed record Version(string Text, string Upstream, ulong? Revision, Part[] Parts);
    private sealed record Requirement(string Name, string Operator, Version? Version, bool Conflict);
    private sealed record Capability(string Name, Version? Version);
    private sealed record Fact(AlpinePackage Package, Version Version, Requirement[] Dependencies, Capability[] Provides);
    private sealed record Option(Version Version, Fact[] Members);
    private sealed record Group(Option[] Options);

    /// <summary>Checks the supported APK version grammar, including bounded numeric components.</summary>
    internal static bool ValidVersion(string? version) => ParseVersion(version) is not null;

    /// <summary>Apply the same mode, digest and version grammar before policy approval and selection.</summary>
    internal static void ValidateRule(RuntimePackageConstraint rule) => _ = RuleFloor(rule);

    private static Version RuleFloor(RuntimePackageConstraint rule)
    {
        if (rule is null || !PackageName(rule.Name) || !PackageName(rule.Origin)
            || ParseVersion(rule.Version) is not { } floor
            || rule.Mode is not ("Exact" or "LatestRevision" or "MinimumVersion")
            || rule.Mode == "LatestRevision" && floor.Revision is null
            || rule.Mode == "Exact" && !RuntimeUpdatePolicy.Digest(rule.Sha256)
            || rule.Mode != "Exact" && rule.Sha256 is not null)
            throw Invalid("Correct the package name, origin, version, mode and exact SHA-256 in the approved policy.");
        return floor;
    }

    /// <summary>Returns the explicitly managed packages, ordered by ordinal name, for the highest compatible version vector.</summary>
    /// <remarks>
    /// Groups are ordered by origin and share a complete version. The unchanged base remains installed and may
    /// satisfy dependencies. Every changed or newly installed package must have a rule. Base and high-water
    /// versions are floors for automatic and exact selection alike. Exact digests are checked by the caller
    /// against captured bytes. When a retained profile is supplied, validate only its exact
    /// version vector and dependencies without searching for an update. An exhausted bound, ambiguous identity or unsatisfied set fails closed.
    /// </remarks>
    internal static IReadOnlyList<AlpinePackage> Select(IReadOnlyList<RuntimePackageConstraint> rules,
        IReadOnlyList<AlpinePackage> candidates, IReadOnlyList<AlpinePackage> baseline,
        IReadOnlyDictionary<string, string> highWater, string architecture, CancellationToken token,
        RuntimeProfile? retained = null)
    {
        var work = new Work(token);
        work.Check();
        if (rules is null || candidates is null || baseline is null || highWater is null
            || rules.Count is < 1 or > MaximumRules || candidates.Count > MaximumRecords
            || baseline.Count > MaximumRecords || highWater.Count > MaximumRules)
            throw Invalid("Supply a bounded, nonempty set of package rules and inventories.");

        var target = architecture switch
        {
            "x86_64" or "linux/amd64" => "x86_64",
            "aarch64" or "linux/arm64" => "aarch64",
            _ => throw Invalid("Select the supported x86_64 or aarch64 Alpine architecture.")
        };
        var byName = new Dictionary<string, (RuntimePackageConstraint Rule, Version Floor)>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            work.Step();
            var floor = RuleFloor(rule);
            if (!byName.TryAdd(rule.Name, (rule, floor)))
                throw Conflict(target, rule.Name, rule.Mode, "Remove the duplicate package rule from the approved policy.");
        }

        var installed = new Dictionary<string, Fact>(StringComparer.Ordinal);
        foreach (var package in baseline)
        {
            work.Step();
            var fact = ReadFact(package, target, work);
            if (fact.Package.Architecture != target && fact.Package.Architecture != "noarch"
                || !installed.TryAdd(fact.Package.Name, fact))
                throw Conflict(target, null, null, "Check the pinned base inventory for duplicate or foreign packages.");
            if (byName.TryGetValue(fact.Package.Name, out var managed) && fact.Package.Origin != managed.Rule.Origin)
                throw Conflict(target, fact.Package.Name, managed.Rule.Mode, "Review the base package origin against the approved policy.");
        }

        var accepted = new Dictionary<string, Version>(StringComparer.Ordinal);
        foreach (var (name, value) in highWater)
        {
            work.Step();
            if (!byName.ContainsKey(name) || ParseVersion(value) is not { } version || !accepted.TryAdd(name, version))
                throw Conflict(target, null, null, "Restore the protected accepted versions for the approved package names.");
        }

        var available = byName.Keys.ToDictionary(name => name,
            _ => new Dictionary<string, Fact>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var package in candidates)
        {
            work.Step();
            if (package is null)
                throw Conflict(target, null, null, "Check the authenticated index for an invalid package record.");
            if (!byName.TryGetValue(package.Name ?? string.Empty, out var managed))
                continue;
            if (string.IsNullOrEmpty(package.Architecture))
                throw Conflict(target, managed.Rule.Name, managed.Rule.Mode, "Check the authenticated package architecture.");
            if (package.Architecture != target && package.Architecture != "noarch")
                continue;

            var fact = ReadFact(package, target, work);
            if (fact.Package.Origin != managed.Rule.Origin)
                throw Conflict(target, managed.Rule.Name, managed.Rule.Mode, "Review the signed origin against the approved policy.");
            if (installed.TryGetValue(fact.Package.Name, out var baseFact) && baseFact.Package.Version == fact.Package.Version
                && !MatchesInstalledRecord(baseFact.Package, fact.Package, target))
                throw Conflict(target, managed.Rule.Name, managed.Rule.Mode, "Resolve the conflicting base and index identities with the package owner.");
            if (!available[fact.Package.Name].TryAdd(fact.Package.Version, fact)
                && !available[fact.Package.Name][fact.Package.Version].Package.MatchesRecord(fact.Package))
                throw Conflict(target, managed.Rule.Name, managed.Rule.Mode, "Resolve the conflicting signed package identities with the repository owner.");
        }

        bool Eligible(Fact fact, (RuntimePackageConstraint Rule, Version Floor) managed)
        {
            var version = fact.Version;
            if (retained is not null && !retained.RequiredPackages.Any(p => p.Name == fact.Package.Name
                && p.Version == version.Text && p.Architecture == fact.Package.Architecture))
                return false;
            if (installed.TryGetValue(fact.Package.Name, out var baseFact) && Compare(version, baseFact.Version) < 0
                || accepted.TryGetValue(fact.Package.Name, out var prior) && Compare(version, prior) < 0)
                return false;
            return managed.Rule.Mode switch
            {
                "Exact" => version.Text == managed.Floor.Text,
                "LatestRevision" => version.Revision is not null && version.Upstream == managed.Floor.Upstream
                    && Compare(version, managed.Floor) >= 0,
                "MinimumVersion" => Compare(version, managed.Floor) >= 0,
                _ => false
            };
        }

        var groups = new List<Group>();
        var fixedVersions = installed.Values.Where(f => !byName.ContainsKey(f.Package.Name))
            .GroupBy(f => f.Package.Origin, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(f => f.Package.Version).Distinct(StringComparer.Ordinal).Take(2).ToArray(), StringComparer.Ordinal);
        foreach (var origin in byName.Values.GroupBy(x => x.Rule.Origin, StringComparer.Ordinal).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            work.Step();
            var members = origin.OrderBy(x => x.Rule.Name, StringComparer.Ordinal).ToArray();
            fixedVersions.TryGetValue(origin.Key, out var unchanged);
            var options = new List<Option>();
            foreach (var first in available[members[0].Rule.Name].Values)
            {
                work.Step();
                if (unchanged is { Length: > 0 } && (unchanged.Length != 1 || unchanged[0] != first.Package.Version))
                    continue;
                var matching = new Fact[members.Length];
                for (var i = 0; i < members.Length; i++)
                {
                    work.Step();
                    if (!available[members[i].Rule.Name].TryGetValue(first.Package.Version, out var fact) || !Eligible(fact, members[i]))
                        break;
                    matching[i] = fact;
                }
                if (matching.All(x => x is not null))
                    options.Add(new(first.Version, matching));
            }
            if (options.Count == 0)
                throw Conflict(target, members[0].Rule.Name, members[0].Rule.Mode,
                    "Provide a shared origin version satisfying every rule and the base and accepted floors.");
            options.Sort((a, b) =>
            {
                var comparison = Compare(b.Version, a.Version);
                return comparison != 0 ? comparison : string.CompareOrdinal(a.Version.Text, b.Version.Text);
            });
            groups.Add(new([.. options]));
        }

        var fixedFacts = installed.Values.Where(f => !byName.ContainsKey(f.Package.Name)).ToArray();
        if (retained is null)
            return HighestCompatible(groups, fixedFacts, target, work);

        var exact = groups.SelectMany(group => group.Options.Single().Members).ToArray();
        if (!Compatible(fixedFacts.Concat(exact), work))
            throw Conflict(target, null, null, "Restore the exact compatible package vector and base.");
        return exact.Select(fact => fact.Package).OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
    }

    // The complete vector, including later origins, breaks ties. Never retry after a byte verification failure.
    private static IReadOnlyList<AlpinePackage> HighestCompatible(IReadOnlyList<Group> groups,
        Fact[] fixedFacts, string target, Work work)
    {
        var chosen = new Option[groups.Count];
        Option[]? best = null;
        var tied = false;
        var nodes = 0;
        Search(0);
        if (best is null)
            throw Conflict(target, null, null, "Review the approved package rules and base dependencies for a complete compatible set.");
        if (tied)
            throw Conflict(target, null, null, "Resolve the tied package versions with the repository owner.");
        return best.SelectMany(x => x.Members).Select(x => x.Package).OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();

        void Search(int depth)
        {
            work.Step();
            if (++nodes > MaximumSearchNodes)
                throw Conflict(target, null, null, "Narrow the approved package candidates and retry the bounded resolution.");
            var prefix = best is null ? 0 : ComparePrefix(depth);
            if (prefix < 0)
                return;
            if (depth == groups.Count)
            {
                if (!Compatible(fixedFacts.Concat(chosen.SelectMany(x => x.Members)), work))
                    return;
                if (best is null || prefix > 0)
                {
                    best = (Option[])chosen.Clone();
                    tied = false;
                }
                else
                    tied = true;
                return;
            }

            foreach (var option in groups[depth].Options)
            {
                work.Step();
                // A lower option can be skipped only when the preceding groups match the best vector.
                if (best is not null && ComparePrefix(depth) == 0 && Compare(option.Version, best[depth].Version) < 0)
                    break;
                chosen[depth] = option;
                Search(depth + 1);
            }
        }

        int ComparePrefix(int length)
        {
            for (var i = 0; i < length; i++)
            {
                var comparison = Compare(chosen[i].Version, best![i].Version);
                if (comparison != 0)
                    return comparison;
            }
            return 0;
        }
    }

    private static bool Compatible(IEnumerable<Fact> packages, Work work)
    {
        var all = packages.ToArray();
        var providers = new Dictionary<string, (string Owner, Version? Version)>(StringComparer.Ordinal);
        foreach (var fact in all)
        {
            work.Step();
            if (!Add(fact.Package.Name, fact.Version))
                return false;
            foreach (var provide in fact.Provides)
            {
                work.Step();
                if (!Add(provide.Name, provide.Version))
                    return false;
            }

            bool Add(string name, Version? version)
            {
                if (!providers.TryGetValue(name, out var previous))
                {
                    providers.Add(name, (fact.Package.Name, version));
                    return true;
                }
                // Multiple owners, or two different versions of one capability, cannot be resolved safely here.
                return previous.Owner == fact.Package.Name && previous.Version?.Text == version?.Text;
            }
        }

        foreach (var fact in all)
            foreach (var dependency in fact.Dependencies)
            {
                work.Step();
                var matches = providers.TryGetValue(dependency.Name, out var provider)
                    && (dependency.Version is null || provider.Version is not null
                        && Matches(provider.Version, dependency.Operator, dependency.Version));
                if (dependency.Conflict ? matches : !matches)
                    return false;
            }
        return true;
    }

    private static Fact ReadFact(AlpinePackage? package, string target, Work work)
    {
        if (package is null || !PackageName(package.Name) || !PackageName(string.IsNullOrEmpty(package.Origin) ? package.Name : package.Origin)
            || ParseVersion(package.Version) is not { } version || string.IsNullOrEmpty(package.Architecture)
            || package.Checksum is not { Length: > 0 and <= 256 } || package.Checksum.Any(c => c < '!' || c > '~')
            || package.Size <= 0 || package.Dependencies is null || package.Provides is null
            || package.Dependencies.Length > MaximumFactsPerRecord || package.Provides.Length > MaximumFactsPerRecord)
            throw Conflict(target, null, null, "Check the authenticated inventory for malformed package metadata.");

        var dependencies = Normalize(package.Dependencies);
        var provides = Normalize(package.Provides);
        var parsedDependencies = dependencies.Select(x => ParseRequirement(x, false, target)).ToArray();
        var parsedProvides = provides.Select(x => ParseRequirement(x, true, target))
            .Select(x => new Capability(x.Name, x.Version)).ToArray();
        return new(package with
        {
            Origin = string.IsNullOrEmpty(package.Origin) ? package.Name : package.Origin,
            Dependencies = dependencies,
            Provides = provides
        }, version, parsedDependencies, parsedProvides);

        string[] Normalize(string[] entries)
        {
            foreach (var entry in entries)
            {
                work.Step();
                if (entry is not { Length: > 0 and <= 256 })
                    throw Conflict(target, null, null, "Correct the malformed APK dependency or provider metadata.");
            }
            var sorted = entries.Order(StringComparer.Ordinal).ToArray();
            if (sorted.Distinct(StringComparer.Ordinal).Count() != sorted.Length)
                throw Conflict(target, null, null, "Resolve duplicate APK dependency or provider metadata.");
            return sorted;
        }
    }

    private static Requirement ParseRequirement(string text, bool provide, string target)
    {
        var conflict = text[0] == '!';
        var body = conflict ? text[1..] : text;
        var index = body.IndexOfAny(['<', '>', '=', '~']);
        var name = index < 0 ? body : body[..index];
        var op = string.Empty;
        Version? version = null;
        if (index >= 0)
        {
            var end = index;
            while (end < body.Length && body[end] is '<' or '>' or '=' or '~')
                end++;
            op = body[index..end];
            version = ParseVersion(body[end..]);
        }
        if (!CapabilityName(name) || conflict && provide
            || index >= 0 && (version is null || op is not ("=" or "<" or "<=" or ">" or ">=" or "~" or "<~" or ">~"))
            || provide && index >= 0 && op != "=")
            throw Conflict(target, null, null, "Review the unsupported APK dependency or provider syntax.");
        return new(name, op, version, conflict);
    }

    private static bool Matches(Version actual, string op, Version required)
    {
        var comparison = Compare(actual, required, op.Contains('~'));
        return op switch
        {
            "=" or "~" => comparison == 0,
            "<" => comparison < 0,
            "<=" or "<~" => comparison <= 0,
            ">" => comparison > 0,
            ">=" or ">~" => comparison >= 0,
            _ => false
        };
    }

    // APKINDEX expands portable binsh to the target. Never normalize two signed index entries.
    private static bool MatchesInstalledRecord(AlpinePackage installed, AlpinePackage indexed, string target)
    {
        if (installed.IsPortableBinsh && indexed.Architecture == target)
            installed = installed with { Architecture = target };
        return installed.MatchesRecord(indexed);
    }

    private static bool PackageName(string? name) => name is { Length: > 0 and <= 128 }
        && char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '_' or '.' or '-');

    private static bool CapabilityName(string name)
    {
        if (name.Length is < 1 or > 256 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or '_' or '.' or '-' or ':' or '/')))
            return false;
        if (name[0] == '/')
            return !name[1..].Split('/').Any(x => x is "" or "." or "..") && !name.Contains(':');
        return char.IsAsciiLetterOrDigit(name[0]) && !name.Contains('/') && name.Count(c => c == ':') <= 1
            && !name.EndsWith(':');
    }

    private static Version? ParseVersion(string? text)
    {
        if (text is not { Length: > 0 and <= MaximumVersionLength })
            return null;
        var parts = new List<Part>();
        var pos = 0;
        if (!Number(PartKind.Initial))
            return null;
        while (pos < text.Length && text[pos] == '.')
        {
            pos++;
            if (!Number(PartKind.Digit))
                return null;
        }
        if (pos < text.Length && text[pos] is >= 'a' and <= 'z')
            parts.Add(new(PartKind.Letter, text[pos++].ToString(), 0));
        while (pos < text.Length && text[pos] == '_')
        {
            var start = ++pos;
            while (pos < text.Length && text[pos] is >= 'a' and <= 'z')
                pos++;
            var suffix = text[start..pos];
            var rank = suffix switch
            {
                "alpha" => 1,
                "beta" => 2,
                "pre" => 3,
                "rc" => 4,
                "cvs" => 6,
                "svn" => 7,
                "git" => 8,
                "hg" => 9,
                "p" => 10,
                _ => 0
            };
            if (rank == 0)
                return null;
            parts.Add(new(PartKind.Suffix, suffix, (ulong)rank));
            if (pos < text.Length && char.IsAsciiDigit(text[pos]) && !Number(PartKind.SuffixNumber))
                return null;
        }
        var upstreamEnd = pos;
        ulong? revision = null;
        if (pos < text.Length)
        {
            if (!text.AsSpan(pos).StartsWith("-r", StringComparison.Ordinal))
                return null;
            pos += 2;
            if (!Number(PartKind.Revision))
                return null;
            revision = parts[^1].Number;
        }
        return pos == text.Length ? new(text, text[..upstreamEnd], revision, [.. parts]) : null;

        bool Number(PartKind kind)
        {
            var start = pos;
            while (pos < text.Length && char.IsAsciiDigit(text[pos]))
                pos++;
            if (start == pos || !ulong.TryParse(text.AsSpan(start, pos - start), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var number))
                return false;
            parts.Add(new(kind, text[start..pos], number));
            return true;
        }
    }

    private static int Compare(Version a, Version b, bool fuzzy = false)
    {
        var i = 0;
        while (i < a.Parts.Length && i < b.Parts.Length && a.Parts[i].Kind == b.Parts[i].Kind)
        {
            var left = a.Parts[i];
            var right = b.Parts[i];
            var result = left.Kind switch
            {
                PartKind.Digit when left.Text[0] == '0' || right.Text[0] == '0' => string.CompareOrdinal(left.Text, right.Text),
                PartKind.Letter => string.CompareOrdinal(left.Text, right.Text),
                _ => left.Number.CompareTo(right.Number)
            };
            if (result != 0)
                return result;
            i++;
        }
        if (i == a.Parts.Length && i == b.Parts.Length || fuzzy && i == b.Parts.Length)
            return 0;
        var ak = i < a.Parts.Length ? a.Parts[i].Kind : PartKind.End;
        var bk = i < b.Parts.Length ? b.Parts[i].Kind : PartKind.End;
        if (ak == PartKind.Suffix && a.Parts[i].Number < 5)
            return -1;
        if (bk == PartKind.Suffix && b.Parts[i].Number < 5)
            return 1;
        return bk.CompareTo(ak);
    }

    private sealed class Work(CancellationToken token)
    {
        private int remaining = MaximumWork;
        internal void Check()
        {
            if (token.IsCancellationRequested)
                throw KeycloakDiagnostics.Failure(KeycloakFailureCode.Cancelled, KeycloakSafePhase.Cancellation,
                    "alpine-package-selection", KeycloakEffectState.None, "Start a fresh resolution when cancellation is cleared.");
        }

        internal void Step()
        {
            Check();
            if (--remaining < 0)
                throw Conflict(null, null, null, "Narrow the approved package candidates and retry the bounded resolution.");
        }
    }

    private static KeycloakSecurityException Invalid(string action) => KeycloakDiagnostics.Failure(
        KeycloakFailureCode.Invalid, KeycloakSafePhase.Validation, "alpine-package-selection", KeycloakEffectState.None, action);

    private static KeycloakSecurityException Conflict(string? target, string? name, string? mode, string action) =>
        KeycloakDiagnostics.Failure(KeycloakFailureCode.Conflict, KeycloakSafePhase.Validation,
            string.Join(" ", new[] { "alpine-package-selection", target, name, mode }.Where(x => x is not null)),
            KeycloakEffectState.None, action);
}
