using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Planner;

/// <summary>
/// Resolves a checked-in policy by exact profile ID or normalized diff into one closed evidence plan.
/// </summary>
/// <remarks>
/// Each resolved plan owns read-only snapshots of the policy, selected declaration, and normalized paths.
/// Resolve again to capture any changes made to the input collections after planning.
/// </remarks>
public sealed class EvidencePlanner
{
    /// <summary>
    /// Resolves one deterministic plan without starting resources or producers.
    /// </summary>
    /// <param name="policy">Versioned consumer policy.</param>
    /// <param name="changedPaths">Explicit normalized changed paths.</param>
    /// <returns>A hash-bound evidence plan.</returns>
    public EvidencePlan Resolve(EvidencePolicy policy, IReadOnlyList<NormalizedDiffPath> changedPaths)
        => ResolveCore(policy, changedPaths, null);

    /// <summary>Resolves one declared policy profile without examining changed paths.</summary>
    /// <param name="policy">Consumer policy. All profiles and rules are validated before selecting the named profile.</param>
    /// <param name="profileId">Exact, case-sensitive ID of a profile in the policy.</param>
    /// <returns>A plan bound to the requested ID and the policy, using 1.4 for prebuilt tests, 1.3 for structured scoped coverage and 1.2 otherwise.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <see langword="null"/>.</exception>
    /// <exception cref="EvidencePlanningException">
    /// The policy or ID is invalid, the profile is unknown, a built-in coverage producer lacks a coverage gate or scope,
    /// or the selected profile requires a patch for coverage.
    /// </exception>
    /// <remarks>
    /// Use named selection for a predetermined run such as a scheduled full suite. Use <see cref="ResolvePatch"/>
    /// for changed-line coverage. Named selection does not apply rules, fallbacks, or profile combination.
    /// Coverage producer kinds are compared case-insensitively when validating every profile's execution and retention settings.
    /// </remarks>
    public EvidencePlan ResolveProfile(EvidencePolicy policy, string profileId)
    {
        var profiles = ValidatePolicyAndIndexProfiles(policy, namedSelection: true);
        RequireIdentifier(profileId, "requested profile id");

        if (!profiles.TryGetValue(profileId, out var profile))
        {
            throw new EvidencePlanningException("ASEVD162", "The requested evidence profile is not declared in the policy.",
                "Use the exact, case-sensitive ID of a profile in the supplied policy.");
        }

        if (profile.Producers.Any(static producer => producer.IsCoverageProducer()
            && (producer.CoverageScope is not null || producer.CoverageGate?.RequiresPatch == true)))
        {
            throw new EvidencePlanningException("ASEVD163", "The requested evidence profile requires a patch for coverage.",
                "Select an overall-only profile, or use changed-path selection with a captured unified diff.");
        }

        return BuildPlan(policy, profile, [], [], patchSha256: null, requestedProfileId: profileId);
    }

    /// <summary>Resolves a plan that also binds the exact, strictly decoded UTF-8 patch captured by the caller.</summary>
    /// <remarks>Decoded patch paths must satisfy the normalized-path policy; filename characters are never discarded to select a different path.</remarks>
    /// <param name="policy">Versioned consumer policy.</param>
    /// <param name="patch">Exact UTF-8 unified patch bytes; copied before strict decoding, parsing, and hashing. At most 20 MiB.</param>
    /// <param name="additionalPaths">Optional normalized paths considered alongside paths read from the patch.</param>
    /// <returns>A plan whose digest covers the patch identity as well as policy selection.</returns>
    /// <exception cref="EvidencePlanningException">The patch is empty, whitespace-only, or oversized (<c>ASEVD101</c>), contains malformed UTF-8 (<c>ASEVD136</c>), or cannot be used for policy selection.</exception>
    public EvidencePlan ResolvePatch(EvidencePolicy policy, ReadOnlyMemory<byte> patch,
        IReadOnlyList<NormalizedDiffPath>? additionalPaths = null) =>
        ResolveParsedPatch(policy, new EvidenceParsedPatch(new EvidencePatchSnapshot(patch.Span)), additionalPaths);

    /// <summary>Resolves the policy using a patch already parsed for the current request.</summary>
    /// <param name="policy">Versioned consumer policy.</param>
    /// <param name="patch">Parsed paths and digest from the same captured bytes.</param>
    /// <param name="additionalPaths">Explicit normalized paths to include in policy selection.</param>
    /// <returns>A plan bound to the captured patch and all selected paths.</returns>
    /// <remarks>Use after CLI admission has checked that the request supplies at least one changed path.</remarks>
    internal EvidencePlan ResolveParsedPatch(EvidencePolicy policy, EvidenceParsedPatch patch,
        IReadOnlyList<NormalizedDiffPath>? additionalPaths)
    {
        patch.RequireContent();
        return ResolveCore(policy, (additionalPaths ?? []).Concat(patch.ChangedPaths).ToArray(), patch.Sha256);
    }

    /// <summary>Checks whether replaying a plan's recorded selection reproduces its digest.</summary>
    /// <param name="plan">A plan with a policy snapshot and recorded selection inputs.</param>
    /// <returns>Whether the replay digest exactly matches the recorded plan digest.</returns>
    /// <remarks>Replay uses only the plan's snapshot and selection. Callers also verify plan integrity before admission.</remarks>
    /// <exception cref="EvidencePlanningException">The recorded policy or selection cannot be resolved.</exception>
    internal bool MatchesRecordedSelection(EvidencePlan plan)
    {
        var replayedPlan = plan.RequestedProfileId is { } profileId
            ? ResolveProfile(plan.PolicySnapshot!, profileId)
            : ResolveCore(plan.PolicySnapshot!, plan.ChangedPaths, plan.PatchSha256);
        if (plan.TestBuild is { } binding)
        {
            if (!replayedPlan.SelectsPrebuiltTests() || !binding.IsValid())
            {
                return false;
            }

            replayedPlan = BindTestBuild(replayedPlan, binding);
        }

        if (replayedPlan.SelectsPrebuiltTests() && plan.TestBuild is null)
        {
            return false;
        }

        return string.Equals(replayedPlan.PlanDigest, plan.PlanDigest, StringComparison.Ordinal);
    }

    /// <summary>Binds a freshly resolved prebuilt draft to independently verified build identities.</summary>
    /// <param name="plan">The unbound result of resolving a policy that selects prebuilt tests.</param>
    /// <param name="binding">Canonical digests of the verified record and output inventory.</param>
    /// <returns>A new plan with its canonical digest recomputed.</returns>
    /// <exception cref="ArgumentNullException">The plan or binding is null.</exception>
    /// <exception cref="ArgumentException">The draft or binding is invalid, or the plan is already bound.</exception>
    internal static EvidencePlan BindTestBuild(EvidencePlan plan, EvidenceTestBuildBinding binding)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(binding);
        if (!plan.SelectsPrebuiltTests() || plan.TestBuild is not null || !binding.IsValid()
            || !string.Equals(plan.PlanDigest, EvidenceDigest.CanonicalSha256(plan with { PlanDigest = string.Empty }), StringComparison.Ordinal))
        {
            throw new ArgumentException("A valid unbound prebuilt draft and canonical build digests are required.");
        }

        var bound = plan with { TestBuild = binding, PlanDigest = string.Empty };
        bound = bound with { PlanDigest = EvidenceDigest.CanonicalSha256(bound) };
        if (!EvidenceManifestBuilder.VerifyPlanIntegrity(bound))
        {
            throw new ArgumentException("The prebuilt draft is invalid.", nameof(plan));
        }

        return bound;
    }

    private static EvidencePlan ResolveCore(EvidencePolicy policy, IReadOnlyList<NormalizedDiffPath> changedPaths,
        string? patchSha256)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(changedPaths);

        var profiles = ValidatePolicyAndIndexProfiles(policy, namedSelection: false);
        if (changedPaths.Count == 0)
        {
            throw new EvidencePlanningException(
                "ASEVD101",
                "Evidence planning requires at least one normalized changed path.",
                "Supply explicit --path input or a unified diff containing changed files.");
        }

        var selected = new List<(EvidenceProfile Profile, string RuleId)>();

        foreach (var changedPath in changedPaths)
        {
            ValidatePath(changedPath.Path);
            selected.Add(ResolvePath(policy, profiles, changedPath.Path));
            if (!string.IsNullOrWhiteSpace(changedPath.PreviousPath))
            {
                ValidatePath(changedPath.PreviousPath);
                selected.Add(ResolvePath(policy, profiles, changedPath.PreviousPath));
            }
        }

        var distinctProfiles = selected
            .Select(static result => result.Profile)
            .DistinctBy(static profile => profile.Id, StringComparer.Ordinal)
            .ToArray();
        var conservativeFallback = distinctProfiles.Length != 1 && !policy.CombineProfiles;
        var profile = distinctProfiles.Length == 1
            ? distinctProfiles[0]
            : policy.CombineProfiles
                ? CombineProfiles(distinctProfiles)
                : profiles[policy.ConservativeProfileId];
        var normalizedPaths = changedPaths
            .Select(NormalizePath)
            .OrderBy(static path => path.Path, StringComparer.Ordinal)
            .ThenBy(static path => path.PreviousPath, StringComparer.Ordinal)
            .ToArray();
        var matchedRuleIds = selected.Select(static result => result.RuleId);
        if (conservativeFallback)
        {
            matchedRuleIds = matchedRuleIds.Append($"conservative:{policy.ConservativeProfileId}");
        }

        return BuildPlan(policy, profile, normalizedPaths, matchedRuleIds, patchSha256);
    }

    /// <summary>Builds the canonical plan by snapshotting the validated policy and resolved selection before hashing.</summary>
    private static EvidencePlan BuildPlan(EvidencePolicy policy, EvidenceProfile profile,
        IReadOnlyList<NormalizedDiffPath> normalizedPaths, IEnumerable<string> matchedRuleIds,
        string? patchSha256, string? requestedProfileId = null)
    {
        var policySnapshot = policy.SnapshotCollections();
        var profileSnapshot = requestedProfileId is { } profileId
            ? policySnapshot.Profiles.Single(candidate => string.Equals(candidate.Id, profileId, StringComparison.Ordinal))
            : profile.SnapshotCollections();
        var changedPathsSnapshot = Array.AsReadOnly(normalizedPaths.ToArray());
        var matchedRuleIdsSnapshot = Array.AsReadOnly(matchedRuleIds
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray());
        var contractVersion = EvidenceContractVersions.RequiredSelectionVersion(policySnapshot, profileSnapshot, requestedProfileId)
            ?? (EvidenceContractVersions.RequiresVersion11(policySnapshot, profileSnapshot)
                ? EvidenceContractVersions.V11
                : EvidencePlan.CurrentContractVersion);

        var draft = new EvidencePlan(
            ContractVersion: contractVersion,
            PolicyId: policySnapshot.Id,
            PolicyDigest: EvidenceDigest.CanonicalSha256(policySnapshot),
            DiffDigest: EvidenceDigest.CanonicalSha256(changedPathsSnapshot),
            Profile: profileSnapshot,
            ChangedPaths: changedPathsSnapshot,
            MatchedRuleIds: matchedRuleIdsSnapshot,
            PlanDigest: string.Empty,
            PolicySnapshot: policySnapshot)
        { PatchSha256 = patchSha256, RequestedProfileId = requestedProfileId };

        return draft with { PlanDigest = EvidenceDigest.CanonicalSha256(draft) };
    }

    private static EvidenceProfile CombineProfiles(IReadOnlyList<EvidenceProfile> profiles)
    {
        var ordered = profiles.OrderBy(static profile => profile.Id, StringComparer.Ordinal).ToArray();
        if (ordered.Select(static profile => profile.Scope).Distinct().Count() != 1)
        {
            throw new EvidencePlanningException("ASEVD134", "Selected profiles have different scopes and cannot be combined.", "Select profiles with one shared scope or disable profile combination.");
        }

        var resources = MergeDeclarations(ordered.SelectMany(static profile => profile.Resources), static value => value.Id, "resource");
        var producers = MergeDeclarations(ordered.SelectMany(static profile => profile.Producers), static value => value.Id, "producer");
        var obligations = MergeDeclarations(ordered.SelectMany(static profile => profile.Obligations), static value => value.Id, "obligation");
        var identity = EvidenceDigest.CanonicalSha256(ordered)[..16];
        var combined = new EvidenceProfile($"combined-{identity}", ordered[0].Scope, resources, producers, obligations);
        ValidateProfile(combined, namedSelection: false);
        return combined;
    }

    private static IReadOnlyList<T> MergeDeclarations<T>(IEnumerable<T> declarations, Func<T, string> getId, string kind)
    {
        var merged = new SortedDictionary<string, T>(StringComparer.Ordinal);
        foreach (var declaration in declarations)
        {
            var id = getId(declaration);
            if (merged.TryGetValue(id, out var existing)
                && !EvidenceCanonicalJson.Serialize(existing).AsSpan().SequenceEqual(EvidenceCanonicalJson.Serialize(declaration)))
            {
                throw new EvidencePlanningException("ASEVD133", $"Selected profiles declare conflicting {kind} '{id}'.", "Make declarations with the same id identical or use separate profile selections.");
            }

            merged[id] = declaration;
        }

        return merged.Values.ToArray();
    }

    /// <summary>
    /// Validates a policy for changed-path selection.
    /// </summary>
    /// <param name="policy">Policy to validate.</param>
    /// <remarks>Use <see cref="ResolveProfile"/> to validate and select a profile for a named run.</remarks>
    public static void ValidatePolicy(EvidencePolicy policy) => ValidatePolicyAndIndexProfiles(policy, namedSelection: false);

    /// <summary>Validates the complete policy and returns the exact-ID profile map used to check its references.</summary>
    /// <param name="policy">Policy to validate.</param>
    /// <param name="namedSelection">Whether to validate coverage kinds using the named-selection rules.</param>
    /// <returns>The case-sensitive profile lookup used by the resolver after validation succeeds.</returns>
    private static IReadOnlyDictionary<string, EvidenceProfile> ValidatePolicyAndIndexProfiles(EvidencePolicy policy, bool namedSelection)
    {
        ArgumentNullException.ThrowIfNull(policy);
        RequireIdentifier(policy.Id, "policy id");
        RequireIdentifier(policy.Version, "policy version");
        RequireIdentifier(policy.ConservativeProfileId, "conservative profile id");
        if (policy.Profiles.Count == 0)
        {
            throw new EvidencePlanningException("ASEVD102", "Evidence policy declares no profiles.", "Declare at least one closed profile.");
        }

        var duplicateProfile = policy.Profiles.GroupBy(static profile => profile.Id, StringComparer.Ordinal).FirstOrDefault(static group => group.Count() > 1);
        if (duplicateProfile is not null)
        {
            throw new EvidencePlanningException("ASEVD103", $"Evidence policy declares profile '{duplicateProfile.Key}' more than once.", "Use stable unique profile ids.");
        }

        var profiles = policy.Profiles.ToDictionary(static profile => profile.Id, StringComparer.Ordinal);
        if (!profiles.TryGetValue(policy.ConservativeProfileId, out var conservativeProfile))
        {
            throw new EvidencePlanningException("ASEVD104", $"Conservative profile '{policy.ConservativeProfileId}' is not declared.", "Declare the conservative profile in the policy.");
        }

        if (conservativeProfile.IsEmpty())
        {
            throw new EvidencePlanningException("ASEVD105", "The conservative profile cannot be empty.", "Use a profile with explicit evidence requirements for unmatched paths.");
        }

        foreach (var profile in policy.Profiles)
        {
            RequireIdentifier(profile.Id, "profile id");
            ValidateProfile(profile, namedSelection);
        }

        foreach (var rule in policy.Rules)
        {
            RequireIdentifier(rule.Id, "rule id");
            RequireIdentifier(rule.Pattern, "rule pattern");
            if (!profiles.ContainsKey(rule.ProfileId))
            {
                throw new EvidencePlanningException("ASEVD106", $"Rule '{rule.Id}' references unknown profile '{rule.ProfileId}'.", "Declare the profile or correct the rule.");
            }
        }

        return profiles;
    }

    private static void ValidateProfile(EvidenceProfile profile, bool namedSelection)
    {
        if (!Enum.IsDefined(profile.Scope))
        {
            throw new EvidencePlanningException("ASEVD165", $"Profile '{profile.Id}' has an unsupported evidence scope.",
                "Use Targeted or Release.");
        }

        if (EvidenceProfileLimits.ExceedsLimits(profile))
        {
            throw new EvidencePlanningException("ASEVD122", $"Profile '{profile.Id}' exceeds v1 EvidenceHost declaration limits.", "Split the profile into bounded evidence obligations.");
        }

        var duplicateProducer = profile.Producers
            .GroupBy(static producer => producer.Id, StringComparer.Ordinal)
            .FirstOrDefault(static group => group.Count() > 1);
        if (duplicateProducer is not null)
        {
            throw new EvidencePlanningException("ASEVD107", $"Profile '{profile.Id}' declares producer '{duplicateProducer.Key}' more than once.", "Use one declaration for each producer id.");
        }

        var producers = profile.Producers.ToDictionary(static producer => producer.Id, StringComparer.Ordinal);
        var duplicateResource = profile.Resources
            .GroupBy(static resource => resource.Id, StringComparer.Ordinal)
            .FirstOrDefault(static group => group.Count() > 1);
        if (duplicateResource is not null)
        {
            throw new EvidencePlanningException("ASEVD108", $"Profile '{profile.Id}' declares resource '{duplicateResource.Key}' more than once.", "Use one declaration for each resource id.");
        }

        var resources = profile.Resources.ToDictionary(static resource => resource.Id, StringComparer.Ordinal);
        foreach (var resource in profile.Resources)
        {
            RequireIdentifier(resource.Id, "resource id");
            if (!string.Equals(resource.Readiness, "aspire_health", StringComparison.Ordinal)
                && !string.Equals(resource.Readiness, "completion", StringComparison.Ordinal))
            {
                throw new EvidencePlanningException("ASEVD123", $"Resource '{resource.Id}' has unsupported readiness '{resource.Readiness}'.", "Use aspire_health or completion in the v1 policy.");
            }

            if (resource.DeadlineSeconds <= 0)
            {
                throw new EvidencePlanningException("ASEVD109", $"Resource '{resource.Id}' has a non-positive readiness deadline.", "Set deadlineSeconds to a positive value.");
            }

            foreach (var dependencyId in resource.Requires)
            {
                if (!resources.ContainsKey(dependencyId))
                {
                    throw new EvidencePlanningException("ASEVD124", $"Resource '{resource.Id}' requires undeclared resource '{dependencyId}'.", "Declare every required resource in the same profile.");
                }
            }
        }

        ValidateProducerDeclarations(profile, resources, namedSelection);

        var duplicateObligation = profile.Obligations
            .GroupBy(static obligation => obligation.Id, StringComparer.Ordinal)
            .FirstOrDefault(static group => group.Count() > 1);
        if (duplicateObligation is not null)
        {
            throw new EvidencePlanningException("ASEVD112", $"Profile '{profile.Id}' declares obligation '{duplicateObligation.Key}' more than once.", "Use one declaration for each obligation id.");
        }

        foreach (var obligation in profile.Obligations)
        {
            RequireIdentifier(obligation.Id, "obligation id");
            RequireIdentifier(obligation.RequiredAssertionId, "required assertion id");
            if (obligation.RequiredProducerIds.Count == 0)
            {
                throw new EvidencePlanningException("ASEVD113", $"Obligation '{obligation.Id}' has no required producers.", "Declare at least one producer that can close the obligation.");
            }

            foreach (var producerId in obligation.RequiredProducerIds)
            {
                if (!producers.TryGetValue(producerId, out var producer))
                {
                    throw new EvidencePlanningException("ASEVD114", $"Obligation '{obligation.Id}' requires unknown producer '{producerId}'.", "Declare the producer in the same profile.");
                }

                if (!producer.AssertionIds.Contains(obligation.RequiredAssertionId, StringComparer.Ordinal))
                {
                    throw new EvidencePlanningException("ASEVD115", $"Producer '{producerId}' cannot close assertion '{obligation.RequiredAssertionId}'.", "Declare the assertion on the producer or select the correct producer.");
                }
            }
        }

        if (profile.IsEmpty() && profile.Scope != EvidenceProfileScope.Targeted)
        {
            throw new EvidencePlanningException("ASEVD116", $"Release profile '{profile.Id}' cannot be empty.", "Use a targeted no-evidence profile only for explicit low-risk rules.");
        }

        if (namedSelection)
        {
            ValidateNamedCoverageDeclarations(profile);
        }
    }

    /// <summary>Validates producer declarations against the profile's validated resources.</summary>
    private static void ValidateProducerDeclarations(EvidenceProfile profile,
        IReadOnlyDictionary<string, EvidenceResourceDeclaration> resources, bool namedSelection)
    {
        foreach (var producer in profile.Producers)
        {
            RequireIdentifier(producer.Id, "producer id");
            RequireIdentifier(producer.Kind, "producer kind");
            ValidateBuiltInCoverageOptions(producer, namedSelection);
            if (producer.TimeoutSeconds <= 0)
            {
                throw new EvidencePlanningException("ASEVD110", $"Producer '{producer.Id}' has a non-positive timeout.", "Set timeoutSeconds to a positive value.");
            }

            if (producer.Inputs is { } inputs)
            {
                if (inputs.Include is null || inputs.Include.Count == 0 || inputs.Exclude is null)
                {
                    throw new EvidencePlanningException("ASEVD137", $"Producer '{producer.Id}' has an invalid inputs declaration.", "Provide at least one include pattern and a non-null exclude list.");
                }

                foreach (var pattern in inputs.Include.Concat(inputs.Exclude))
                {
                    ValidateInputPattern(producer.Id, pattern);
                }
            }

            if (producer.ArtifactSlots.Count > 128
                || producer.ArtifactSlots.GroupBy(static slot => slot.LogicalName, StringComparer.Ordinal).Any(static group => group.Count() > 1))
            {
                throw new EvidencePlanningException("ASEVD125", $"Producer '{producer.Id}' has duplicate or too many artifact slots.", "Declare at most 128 uniquely named artifact slots.");
            }

            foreach (var slot in producer.ArtifactSlots)
            {
                RequireIdentifier(slot.LogicalName, "artifact logical name");
                if (!slot.HasValidLimits || string.IsNullOrWhiteSpace(slot.MediaType))
                {
                    throw new EvidencePlanningException("ASEVD126", $"Producer '{producer.Id}' has an invalid artifact slot '{slot.LogicalName}'.",
                        $"Use a media type, a non-negative aggregate maximum byte count, and omit maximumFiles or set it from 1 through {EvidenceArtifactSlot.MaximumAllowedFiles}.");
                }

                try
                {
                    var normalizedRoot = EvidenceArtifactValidation.NormalizeRelativePath(slot.RelativeRoot);
                    if (slot.MaximumFiles is not null)
                    {
                        EvidenceArtifactValidation.ValidatePathForSlot(slot, slot.RelativeRoot);
                        if (!string.Equals(normalizedRoot, slot.RelativeRoot, StringComparison.Ordinal))
                            throw new ArgumentException("Multi-file roots must already be canonical.");
                    }
                }
                catch (ArgumentException)
                {
                    throw new EvidencePlanningException("ASEVD126", $"Producer '{producer.Id}' artifact root '{slot.RelativeRoot}' is invalid.", "Use a normalized relative artifact root.");
                }
            }

            if (producer.CoverageGate is { } coverageGate)
            {
                ValidateCoverageGate(producer.Id, coverageGate);
            }

            ValidateTestProducer(producer);
            ValidateScopedCoverageProducer(profile, producer);

            foreach (var resourceId in producer.RequiredResources)
            {
                if (!resources.ContainsKey(resourceId))
                {
                    throw new EvidencePlanningException("ASEVD111", $"Producer '{producer.Id}' requires undeclared resource '{resourceId}'.", "Declare the resource in the same profile.");
                }
            }
        }
    }

    /// <summary>Validates execution and retention options for built-in coverage producers.</summary>
    /// <remarks>Named planning follows runtime dispatch. Changed-path planning and replay preserve exact kind matching.</remarks>
    private static void ValidateBuiltInCoverageOptions(EvidenceProducerDeclaration producer, bool namedSelection)
    {
        // Unlike legacy scalar settings, explicit isolation must never be ignored by another producer.
        if (producer.CoverageExecution?.ExclusiveTestProjects is not null
            && (producer.CoverageScope is null || producer.Kind != EvidenceScopedCoverageContract.Kind))
        {
            throw new EvidencePlanningException(
                "ASEVD168",
                $"Producer '{producer.Id}' declares structured parallelism without scoped coverage.",
                "Use integer parallelism, or declare coverageScope on a producer of kind 'coverage'.");
        }

        var isCoverageProducer = namedSelection
            ? producer.IsCoverageProducer()
            : string.Equals(producer.Kind, "coverage", StringComparison.Ordinal);
        if (!isCoverageProducer)
        {
            return;
        }

        ValidateCoverageExecution(producer.Id, producer.CoverageExecution);
        if (producer.CoverageArtifactRetention is not ("managed" or "full"))
        {
            throw new EvidencePlanningException("ASEVD132", $"Coverage producer '{producer.Id}' has invalid coverageArtifactRetention.", "Use managed (the default) or full without changing coverage gate requirements.");
        }
    }

    /// <summary>Requires every built-in coverage producer in a named policy profile to declare a gate or scope.</summary>
    /// <remarks>Run after shared profile validation so invalid declarations retain their original diagnostics.</remarks>
    private static void ValidateNamedCoverageDeclarations(EvidenceProfile profile)
    {
        var coverageWithoutGateOrScope = profile.Producers.FirstOrDefault(static producer =>
            producer.IsCoverageProducer() && producer.CoverageGate is null && producer.CoverageScope is null);
        if (coverageWithoutGateOrScope is not null)
        {
            throw new EvidencePlanningException(
                "ASEVD164",
                $"Coverage producer '{coverageWithoutGateOrScope.Id}' must declare coverageGate or coverageScope for named planning.",
                "Declare an overall coverageGate or a scoped coverageScope for every built-in coverage producer.");
        }
    }

    private static void ValidateInputPattern(string producerId, string? pattern)
    {
        if (!EvidenceProducerInputPattern.IsValid(pattern))
        {
            throw new EvidencePlanningException("ASEVD137", $"Producer '{producerId}' has invalid input pattern '{pattern}'.", "Use repository-relative forward-slash paths with * within a segment and ** as a complete segment.");
        }
    }

    private static (EvidenceProfile Profile, string RuleId) ResolvePath(
        EvidencePolicy policy,
        IReadOnlyDictionary<string, EvidenceProfile> profiles,
        string path)
    {
        var candidates = policy.Rules
            .Where(rule => PathPattern.TryMatch(rule.Pattern, path, out _))
            .Select(rule => new RuleCandidate(rule, PathPattern.GetSpecificity(rule.Pattern)))
            .OrderByDescending(static candidate => candidate.Specificity)
            .ThenByDescending(static candidate => candidate.Rule.Precedence)
            .ToArray();
        if (candidates.Length == 0)
        {
            return (profiles[policy.ConservativeProfileId], $"conservative:{policy.ConservativeProfileId}");
        }

        var best = candidates[0];
        var ambiguous = candidates.Skip(1).FirstOrDefault(candidate =>
            candidate.Specificity == best.Specificity
            && candidate.Rule.Precedence == best.Rule.Precedence
            && !string.Equals(candidate.Rule.ProfileId, best.Rule.ProfileId, StringComparison.Ordinal));
        if (ambiguous is not null)
        {
            throw new EvidencePlanningException(
                "ASEVD117",
                $"Path '{path}' matches equally specific rules '{best.Rule.Id}' and '{ambiguous.Rule.Id}'.",
                "Declare different precedence values or use a single explicit combined profile.");
        }

        return (profiles[best.Rule.ProfileId], best.Rule.Id);
    }

    private static NormalizedDiffPath NormalizePath(NormalizedDiffPath path) => path with
    {
        Path = NormalizePathValue(path.Path),
        PreviousPath = string.IsNullOrWhiteSpace(path.PreviousPath) ? null : NormalizePathValue(path.PreviousPath),
        Kind = string.IsNullOrWhiteSpace(path.Kind) ? "modified" : path.Kind.Trim().ToLowerInvariant(),
    };

    private static void ValidatePath(string path)
    {
        if (!string.Equals(path, NormalizePathValue(path), StringComparison.Ordinal))
        {
            throw new EvidencePlanningException("ASEVD118", $"Path '{path}' is not normalized.", "Use a repository-relative forward-slash path without '.' or '..' segments.");
        }
    }

    /// <summary>Produces the canonical value used to reject nonnormalized paths before policy selection.</summary>
    private static string NormalizePathValue(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new EvidencePlanningException("ASEVD119", "Evidence path is empty.", "Supply a repository-relative changed path.");
        }

        var normalized = path.Trim().Replace('\\', '/');
        if (Path.IsPathRooted(normalized)
            || normalized.Contains("//", StringComparison.Ordinal)
            || normalized.Split('/').Any(static segment => segment is "." or ".."))
        {
            throw new EvidencePlanningException("ASEVD120", $"Path '{path}' escapes the repository-relative evidence boundary.", "Use a normalized relative path.");
        }

        return normalized;
    }

    private static void RequireIdentifier(string? value, string description)
    {
        if (!EvidencePolicy.IsValidIdentifier(value))
        {
            throw new EvidencePlanningException("ASEVD121", $"Evidence {description} is empty or exceeds 128 characters.", "Supply a stable identifier up to 128 characters.");
        }
    }

    /// <summary>
    /// Applies the preview <c>test</c> producer rules (ASEVD137 through ASEVD149, ASEVD166 and ASEVD167). Other kinds are only checked for a stray <c>test</c> block.
    /// </summary>
    /// <remarks>
    /// Check order, first failure wins: block on another kind (143), producer id (149), block and project count (137, 138),
    /// per project path, duplicate, filter, filter beside group, group and minimum (139, 140, 141, 166, 167, 142),
    /// coverage fields (144), assertion id (145),
    /// receipt slot shape, including its root, and size (146, 147), timeout (148).
    /// </remarks>
    private static void ValidateTestProducer(EvidenceProducerDeclaration producer)
    {
        var isTest = string.Equals(producer.Kind, EvidenceTestProducerContract.Kind, StringComparison.Ordinal);
        if (!isTest)
        {
            if (producer.Test is not null)
            {
                throw new EvidencePlanningException(
                    "ASEVD143",
                    $"Producer '{producer.Id}' has kind '{producer.Kind}' and declares a test block; only kind '{EvidenceTestProducerContract.Kind}' may.",
                    $"Remove the test block or set kind to '{EvidenceTestProducerContract.Kind}'.");
            }

            return;
        }

        if (!IsSafePathSegment(producer.Id))
        {
            throw new EvidencePlanningException(
                "ASEVD149",
                $"Test producer id '{producer.Id}' is not one safe path segment.",
                "Use only A-Z, a-z, 0-9, '.', '_' and '-', and not '.' or '..'; the id names the artifact directory.");
        }

        var projects = producer.Test?.Projects;
        if (projects is null || projects.Count == 0)
        {
            throw new EvidencePlanningException(
                "ASEVD137",
                $"Test producer '{producer.Id}' declares no test.projects.",
                "Declare 1 to 32 test projects, for example \"test\": { \"projects\": [ { \"path\": \"tests/My.Tests/My.Tests.csproj\" } ] }.");
        }

        if (projects.Count > EvidenceTestProducerContract.MaximumProjects)
        {
            throw new EvidencePlanningException(
                "ASEVD138",
                $"Test producer '{producer.Id}' declares {projects.Count} test.projects; the maximum is {EvidenceTestProducerContract.MaximumProjects}.",
                "Split the projects across more than one test producer.");
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects)
        {
            var path = project?.Path;
            if (project is null || path is null || !IsTestProjectPath(path))
            {
                throw new EvidencePlanningException(
                    "ASEVD139",
                    $"Test producer '{producer.Id}' has invalid test.projects path '{path}'.",
                    $"Use a repository-relative forward-slash path of at most {EvidenceTestProducerContract.MaximumProjectPathLength} characters ending in .csproj, .fsproj or .vbproj, with no '.' or '..' segment and no segment starting with '-'.");
            }

            if (!seenPaths.Add(path))
            {
                throw new EvidencePlanningException(
                    "ASEVD140",
                    $"Test producer '{producer.Id}' declares test.projects path '{path}' more than once.",
                    "Declare each project once; combine filters with '|' in one entry.");
            }

            if (project.Filter is { } filter && !IsTestFilter(filter))
            {
                throw new EvidencePlanningException(
                    "ASEVD141",
                    $"Test producer '{producer.Id}' has an invalid filter for '{path}' ({filter.Length} characters).",
                    $"Use a nonempty VSTest filter of at most {EvidenceTestProducerContract.MaximumFilterLength} characters with no control character or line break, or omit filter.");
            }

            if (project.Group is not null && project.Filter is not null)
            {
                throw new EvidencePlanningException(
                    "ASEVD166",
                    $"Test producer '{producer.Id}' declares both a filter and group '{project.Group}' for '{path}'.",
                    $"Keep one. A group is the filter {EvidenceTestProducerContract.GroupTraitName}=<id>; to combine it with other terms, write the whole selection as a filter.");
            }

            if (project.Group is { } group && !EvidenceTestProducerContract.IsValidGroup(group))
            {
                throw new EvidencePlanningException(
                    "ASEVD167",
                    $"Test producer '{producer.Id}' has an invalid group for '{path}' ({group.Length} characters).",
                    $"Use 1 to {EvidenceTestProducerContract.MaximumGroupLength} characters from A-Z, a-z, 0-9, '.', '_' and '-', matching the {EvidenceTestProducerContract.GroupTraitName} trait value in the test code.");
            }

            if (project.MinimumTests is { } minimumTests && minimumTests < 1)
            {
                throw new EvidencePlanningException(
                    "ASEVD142",
                    $"Test producer '{producer.Id}' has minimumTests {minimumTests} for '{path}'.",
                    "Set minimumTests to 1 or greater, or omit it for the default of 1.");
            }
        }

        if (producer.CoverageGate is not null
            || producer.CoverageExecution is not null
            || !string.Equals(producer.CoverageArtifactRetention, "managed", StringComparison.Ordinal))
        {
            throw new EvidencePlanningException(
                "ASEVD144",
                $"Test producer '{producer.Id}' declares coverageGate, coverageExecution or coverageArtifactRetention.",
                "Remove the coverage fields; a test producer makes no coverage claim. Use kind 'coverage' for coverage evidence.");
        }

        if (producer.AssertionIds.Count != 1
            || !string.Equals(producer.AssertionIds[0], EvidenceTestProducerContract.AssertionId, StringComparison.Ordinal))
        {
            throw new EvidencePlanningException(
                "ASEVD145",
                $"Test producer '{producer.Id}' declares assertionIds [{string.Join(", ", producer.AssertionIds)}].",
                $"Use exactly \"assertionIds\": [\"{EvidenceTestProducerContract.AssertionId}\"].");
        }

        var minimumBytes = EvidenceTestProducerContract.GetMinimumReceiptBytes(projects);
        var slotJson = $"\"artifactSlots\": [ {{ \"logicalName\": \"{EvidenceTestProducerContract.ReceiptSlotLogicalName}\", \"relativeRoot\": \"{EvidenceTestProducerContract.ReceiptRelativeRoot}\", \"mediaType\": \"{EvidenceTestProducerContract.ReceiptMediaType}\", \"required\": true, \"maximumBytes\": {Math.Max(65536, minimumBytes)} }} ]";
        if (producer.ArtifactSlots.Count != 1
            || !string.Equals(producer.ArtifactSlots[0].LogicalName, EvidenceTestProducerContract.ReceiptSlotLogicalName, StringComparison.Ordinal)
            || !string.Equals(producer.ArtifactSlots[0].MediaType, EvidenceTestProducerContract.ReceiptMediaType, StringComparison.Ordinal)
            || !producer.ArtifactSlots[0].Required
            || !string.Equals(producer.ArtifactSlots[0].RelativeRoot, EvidenceTestProducerContract.ReceiptRelativeRoot, StringComparison.Ordinal))
        {
            throw new EvidencePlanningException(
                "ASEVD146",
                $"Test producer '{producer.Id}' must declare exactly one required '{EvidenceTestProducerContract.ReceiptSlotLogicalName}' artifact slot with media type {EvidenceTestProducerContract.ReceiptMediaType} and relativeRoot '{EvidenceTestProducerContract.ReceiptRelativeRoot}', where the receipt is written; it declares {producer.ArtifactSlots.Count} slot(s).",
                $"Use {slotJson}.");
        }

        if (producer.ArtifactSlots[0].MaximumBytes < minimumBytes)
        {
            throw new EvidencePlanningException(
                "ASEVD147",
                $"Test producer '{producer.Id}' receipt slot maximumBytes is {producer.ArtifactSlots[0].MaximumBytes}; the minimum for its {projects.Count} project(s) is {minimumBytes}.",
                $"Set maximumBytes to at least {minimumBytes}.");
        }

        if (producer.TimeoutSeconds < EvidenceTestProducerContract.MinimumTimeoutSeconds)
        {
            throw new EvidencePlanningException(
                "ASEVD148",
                $"Test producer '{producer.Id}' has timeoutSeconds {producer.TimeoutSeconds}; the minimum is {EvidenceTestProducerContract.MinimumTimeoutSeconds}.",
                $"Set timeoutSeconds to at least {EvidenceTestProducerContract.MinimumTimeoutSeconds}.");
        }
    }

    /// <summary>
    /// Applies the scoped patch coverage rules (ASEVD150 through ASEVD161 and ASEVD168).
    /// </summary>
    /// <remarks>
    /// Check order, first failure wins: block on another kind (150), the scoped assertion on a producer without a block
    /// (157), then for a scoped producer: id (151), coverage gate (152), projects (153), exclusive subset (168), sources (154), thresholds (155),
    /// assertion id (156), receipt slot shape and size (158, 159), profile scope (160), overlapping sources (161).
    /// </remarks>
    private static void ValidateScopedCoverageProducer(EvidenceProfile profile, EvidenceProducerDeclaration producer)
    {
        var scope = producer.CoverageScope;
        if (scope is not null && !string.Equals(producer.Kind, EvidenceScopedCoverageContract.Kind, StringComparison.Ordinal))
        {
            throw new EvidencePlanningException(
                "ASEVD150",
                $"Producer '{producer.Id}' has kind '{producer.Kind}' and declares a coverageScope block; only kind '{EvidenceScopedCoverageContract.Kind}' may.",
                $"Remove the coverageScope block or set kind to '{EvidenceScopedCoverageContract.Kind}'.");
        }

        if (scope is null)
        {
            if (producer.AssertionIds.Contains(EvidenceScopedCoverageContract.AssertionId, StringComparer.Ordinal))
            {
                throw new EvidencePlanningException(
                    "ASEVD157",
                    $"Producer '{producer.Id}' declares assertion '{EvidenceScopedCoverageContract.AssertionId}' without a coverageScope block.",
                    "Declare coverageScope with projects, sources and a patch threshold, or remove the scoped assertion id.");
            }

            return;
        }

        if (!IsSafePathSegment(producer.Id))
        {
            throw new EvidencePlanningException(
                "ASEVD151",
                $"Scoped coverage producer id '{producer.Id}' is not one safe path segment.",
                "Use only A-Z, a-z, 0-9, '.', '_' and '-', and not '.' or '..'; the id names the artifact and coverage directories.");
        }

        if (producer.CoverageGate is not null)
        {
            throw new EvidencePlanningException(
                "ASEVD152",
                $"Scoped coverage producer '{producer.Id}' declares both coverageScope and coverageGate.",
                "Use coverageGate for a repository-wide coverage claim and coverageScope for a scoped patch claim, in two producers.");
        }

        var projects = scope.Projects;
        if (projects is null
            || projects.Count is 0 or > EvidenceScopedCoverageContract.MaximumProjects
            || projects.Any(static project => project is null || !IsTestProjectPath(project) || !project.Contains('/'))
            || projects.Distinct(StringComparer.OrdinalIgnoreCase).Count() != projects.Count)
        {
            // A project at the repository root has no directory of its own: treating the root as its directory would put
            // every changed file in scope, so a scoped producer requires each project to live in a subdirectory.
            throw new EvidencePlanningException(
                "ASEVD153",
                $"Scoped coverage producer '{producer.Id}' has invalid coverageScope.projects.",
                $"Declare 1 to {EvidenceScopedCoverageContract.MaximumProjects} unique repository-relative forward-slash test project paths of at most {EvidenceScopedCoverageContract.MaximumPathLength} characters ending in .csproj, .fsproj or .vbproj, each in a subdirectory rather than at the repository root.");
        }

        if (producer.CoverageExecution?.ExclusiveTestProjects is { } exclusive
            && (exclusive.Count == 0 || exclusive.Count > projects.Count
                || exclusive.Any(project => !projects.Contains(project, StringComparer.Ordinal))
                || exclusive.Distinct(StringComparer.OrdinalIgnoreCase).Count() != exclusive.Count))
        {
            throw new EvidencePlanningException(
                "ASEVD168",
                $"Scoped coverage producer '{producer.Id}' has invalid coverageExecution.parallelism.exclusiveTestProjects.",
                "List one or more unique paths exactly as declared in coverageScope.projects, or use integer parallelism for no explicit isolation.");
        }

        var sources = scope.Sources;
        if (sources is null
            || sources.Count is 0 or > EvidenceScopedCoverageContract.MaximumSources
            || sources.Any(static source => source is null
                || source.Pattern is null
                || source.Pattern.Length > EvidenceScopedCoverageContract.MaximumPathLength
                || !EvidenceProducerInputPattern.IsValid(source.Pattern)
                || !IsAssemblyName(source.Assembly))
            || sources.Select(static source => source.Pattern).Distinct(StringComparer.Ordinal).Count() != sources.Count)
        {
            throw new EvidencePlanningException(
                "ASEVD154",
                $"Scoped coverage producer '{producer.Id}' has invalid coverageScope.sources.",
                $"Declare 1 to {EvidenceScopedCoverageContract.MaximumSources} entries with a unique repository-relative pattern (* inside a segment, ** as a whole segment) and an assembly name of letters, digits, '.', '_' and '-'.");
        }

        if (scope.MinPatchLinePercent is null && scope.MinPatchBranchPercent is null
            || scope.MinPatchLinePercent is { } line && !IsPercentage(line)
            || scope.MinPatchBranchPercent is { } branch && !IsPercentage(branch)
            || !IsPercentage(scope.TolerancePercent)
            || !string.Equals(scope.PatchLineMode, "measurable", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(scope.PatchLineMode, "codecov", StringComparison.OrdinalIgnoreCase))
        {
            throw new EvidencePlanningException(
                "ASEVD155",
                $"Scoped coverage producer '{producer.Id}' has invalid coverageScope thresholds.",
                "Declare minPatchLinePercent, minPatchBranchPercent or both from 0 through 100, a tolerancePercent from 0 through 100, and a measurable or codecov patchLineMode.");
        }

        if (producer.AssertionIds.Count != 1
            || !string.Equals(producer.AssertionIds[0], EvidenceScopedCoverageContract.AssertionId, StringComparison.Ordinal))
        {
            throw new EvidencePlanningException(
                "ASEVD156",
                $"Scoped coverage producer '{producer.Id}' declares assertionIds [{string.Join(", ", producer.AssertionIds)}].",
                $"Use exactly \"assertionIds\": [\"{EvidenceScopedCoverageContract.AssertionId}\"]; a scoped producer never closes a repository-wide coverage assertion.");
        }

        var minimumBytes = EvidenceScopedCoverageContract.GetMinimumReceiptBytes(scope);
        var slot = producer.ArtifactSlots.Count == 1 ? producer.ArtifactSlots[0] : null;
        if (slot is null
            || !string.Equals(slot.LogicalName, EvidenceScopedCoverageContract.ReceiptSlotLogicalName, StringComparison.Ordinal)
            || !string.Equals(slot.MediaType, EvidenceScopedCoverageContract.ReceiptMediaType, StringComparison.Ordinal)
            || !string.Equals(slot.RelativeRoot, EvidenceScopedCoverageContract.ReceiptRelativeRoot, StringComparison.Ordinal)
            || !slot.Required
            || slot.MaximumFiles is not null)
        {
            throw new EvidencePlanningException(
                "ASEVD158",
                $"Scoped coverage producer '{producer.Id}' must declare exactly one required '{EvidenceScopedCoverageContract.ReceiptSlotLogicalName}' artifact slot with media type {EvidenceScopedCoverageContract.ReceiptMediaType} and relativeRoot '{EvidenceScopedCoverageContract.ReceiptRelativeRoot}', and no maximumFiles; it declares {producer.ArtifactSlots.Count} slot(s).",
                $"Use \"artifactSlots\": [ {{ \"logicalName\": \"{EvidenceScopedCoverageContract.ReceiptSlotLogicalName}\", \"relativeRoot\": \"{EvidenceScopedCoverageContract.ReceiptRelativeRoot}\", \"mediaType\": \"{EvidenceScopedCoverageContract.ReceiptMediaType}\", \"required\": true, \"maximumBytes\": {Math.Max(262144, minimumBytes)} }} ].");
        }

        if (slot.MaximumBytes < minimumBytes)
        {
            throw new EvidencePlanningException(
                "ASEVD159",
                $"Scoped coverage producer '{producer.Id}' receipt slot maximumBytes is {slot.MaximumBytes}; the minimum for its declaration is {minimumBytes}.",
                $"Set maximumBytes to at least {minimumBytes}.");
        }

        if (profile.Scope != EvidenceProfileScope.Targeted)
        {
            throw new EvidencePlanningException(
                "ASEVD160",
                $"Scoped coverage producer '{producer.Id}' is in profile '{profile.Id}' with scope '{profile.Scope}'; a scoped claim is available only in a Targeted profile.",
                "Move the producer to a Targeted profile; a release profile needs a repository-wide coverage producer with coverageGate.");
        }

        for (var left = 0; left < sources.Count; left++)
        {
            for (var right = left + 1; right < sources.Count; right++)
            {
                if (!string.Equals(sources[left].Assembly, sources[right].Assembly, StringComparison.Ordinal)
                    && MayOverlap(sources[left].Pattern, sources[right].Pattern))
                {
                    throw new EvidencePlanningException(
                        "ASEVD161",
                        $"Scoped coverage producer '{producer.Id}' has sources '{sources[left].Pattern}' ({sources[left].Assembly}) and '{sources[right].Pattern}' ({sources[right].Assembly}) that can match the same path with different assemblies.",
                        "Give each assembly patterns under its own directory, so every in-scope path has exactly one declared assembly.");
                }
            }
        }
    }

    /// <summary>
    /// Returns whether two validated input patterns can match one path. The check is conservative: patterns can overlap
    /// unless their literal leading segments differ at some position, so it never misses an overlap but may report one
    /// for patterns that differ only after their first wildcard segment.
    /// </summary>
    private static bool MayOverlap(string left, string right)
    {
        var leftSegments = left.Split('/');
        var rightSegments = right.Split('/');
        for (var index = 0; index < Math.Min(leftSegments.Length, rightSegments.Length); index++)
        {
            var leftSegment = leftSegments[index];
            var rightSegment = rightSegments[index];
            if (leftSegment.Contains('*') || rightSegment.Contains('*'))
            {
                return true;
            }

            if (!string.Equals(leftSegment, rightSegment, StringComparison.Ordinal))
            {
                return false;
            }
        }

        // The shorter pattern is all literal and a prefix of the longer one, so it matches exactly one path. The longer
        // pattern can match that path only when every extra segment is '**', which may match zero segments.
        var longer = leftSegments.Length >= rightSegments.Length ? leftSegments : rightSegments;
        var shorterLength = Math.Min(leftSegments.Length, rightSegments.Length);
        return longer.Skip(shorterLength).All(static segment => segment == "**");
    }

    private static bool IsAssemblyName(string? value) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= EvidenceScopedCoverageContract.MaximumAssemblyNameLength
        && value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    private static bool IsSafePathSegment(string value)
    {
        if (value is "." or "..")
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTestProjectPath(string path)
    {
        if (path.Length == 0
            || path.Length > EvidenceTestProducerContract.MaximumProjectPathLength
            || path.Contains('\\')
            || Path.IsPathRooted(path)
            || path.Any(static character => char.IsControl(character))
            || !(path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0
                || segment is "." or ".."
                || segment[0] == '-'
                || !string.Equals(segment, segment.Trim(), StringComparison.Ordinal)
                || segment.Contains(':'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTestFilter(string filter) =>
        !string.IsNullOrWhiteSpace(filter)
        && filter.Length <= EvidenceTestProducerContract.MaximumFilterLength
        && !filter.Any(static character => char.IsControl(character) || character is '\u2028' or '\u2029');

    private static void ValidateCoverageGate(string producerId, EvidenceCoverageGateRequirements coverageGate)
    {
        if (!IsPercentage(coverageGate.MinLinePercent)
            || !IsPercentage(coverageGate.MinBranchPercent)
            || !IsPercentage(coverageGate.TolerancePercent)
            || (coverageGate.MinPatchLinePercent is { } patchLine && !IsPercentage(patchLine))
            || (coverageGate.MinPatchBranchPercent is { } patchBranch && !IsPercentage(patchBranch))
            || (!string.Equals(coverageGate.PatchLineMode, "measurable", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(coverageGate.PatchLineMode, "codecov", StringComparison.OrdinalIgnoreCase)))
        {
            throw new EvidencePlanningException("ASEVD127", $"Coverage producer '{producerId}' has invalid coverageGate requirements.", "Use percentages from 0 through 100 and a measurable or codecov patchLineMode.");
        }
    }

    private static bool IsPercentage(decimal value) => value is >= 0 and <= 100;

    private static void ValidateCoverageExecution(string producerId, EvidenceCoverageExecutionOptions? execution)
    {
        if (execution is null) return;
        if (!IsSimpleIdentifier(execution.Configuration))
        {
            throw new EvidencePlanningException(
                "ASEVD129",
                $"Coverage producer '{producerId}' has an invalid coverage execution configuration.",
                "Use a nonempty configuration identifier containing only letters, digits, '.', '-', or '_'.");
        }

        if (execution.Parallelism is < 1 or > 32)
        {
            throw new EvidencePlanningException(
                "ASEVD130",
                $"Coverage producer '{producerId}' has coverage execution parallelism outside the allowed range.",
                "Set parallelism to a value from 1 through 32.");
        }

        if (execution.TestResults is not (EvidenceCoverageTestResultFormat.None or EvidenceCoverageTestResultFormat.Junit))
        {
            throw new EvidencePlanningException(
                "ASEVD131",
                $"Coverage producer '{producerId}' has an unsupported coverage execution test-results format.",
                "Use none or junit.");
        }
    }

    private static bool IsSimpleIdentifier(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character is not (>= 'a' and <= 'z')
                and not (>= 'A' and <= 'Z')
                and not (>= '0' and <= '9')
                and not ('.' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private sealed record RuleCandidate(EvidencePolicyRule Rule, int Specificity);
}

/// <summary>
/// Reads explicit changed paths from a unified diff without depending on a local Git checkout.
/// </summary>
public static class EvidenceUnifiedDiffReader
{
    /// <summary>Decodes captured patch bytes with the same UTF-8 rules for planning and coverage.</summary>
    /// <param name="patch">Exact bytes from a bounded patch snapshot.</param>
    /// <returns>The decoded text, including any literal replacement characters.</returns>
    /// <exception cref="EvidencePlanningException">The snapshot contains malformed UTF-8 (<c>ASEVD136</c>).</exception>
    internal static string DecodeUtf8(ReadOnlySpan<byte> patch)
    {
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(patch);
        }
        catch (DecoderFallbackException)
        {
            throw new EvidencePlanningException(
                "ASEVD136",
                "The unified patch contains invalid UTF-8 bytes.",
                "Supply a valid UTF-8 unified patch.");
        }
    }

    /// <summary>
    /// Parses changed paths from unified diff text.
    /// </summary>
    /// <remarks>
    /// Git path decoding preserves literal filename characters, including leading and trailing whitespace.
    /// Decoded paths have not yet passed the normalized-path policy enforced by <see cref="EvidencePlanner"/>;
    /// the planner rejects nonnormalized whitespace with ASEVD118 rather than selecting a trimmed sibling.
    /// Empty or whitespace-only unquoted path fields are malformed headers and fail with ASEVD135.
    /// </remarks>
    /// <param name="diff">Unified diff text.</param>
    /// <returns>Decoded added, modified, deleted, and renamed path records for subsequent policy validation.</returns>
    public static IReadOnlyList<NormalizedDiffPath> Read(string diff)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diff);

        var paths = new List<NormalizedDiffPath>();
        string? oldPath = null;
        string? renamedFrom = null;
        var inHunk = false;
        var suppressHeaderPair = false;
        var sawGitHeader = false;
        var sawHunkHeader = false;
        foreach (var line in diff.Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                sawGitHeader = true;
                oldPath = null;
                renamedFrom = null;
                inHunk = false;
                suppressHeaderPair = false;
                continue;
            }

            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                sawHunkHeader = true;
                inHunk = true;
                continue;
            }

            if (inHunk)
            {
                continue;
            }

            if (line.StartsWith("rename from ", StringComparison.Ordinal))
            {
                renamedFrom = ReadDiffPath(line[12..], stripGitPrefix: false);
                continue;
            }

            if (line.StartsWith("rename to ", StringComparison.Ordinal))
            {
                var renamedTo = ReadDiffPath(line[10..], stripGitPrefix: false);
                if (renamedFrom is not null && renamedTo is not null)
                {
                    paths.Add(new NormalizedDiffPath(renamedTo, "renamed", renamedFrom));
                    suppressHeaderPair = true;
                }

                renamedFrom = null;
                continue;
            }

            if (!suppressHeaderPair && line.StartsWith("--- ", StringComparison.Ordinal))
            {
                oldPath = ReadDiffPath(line[4..], stripGitPrefix: true);
                continue;
            }

            if (suppressHeaderPair || !line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                continue;
            }

            var newPath = ReadDiffPath(line[4..], stripGitPrefix: true);
            if (oldPath is null && newPath is null)
            {
                continue;
            }

            var kind = oldPath is null ? "added" : newPath is null ? "deleted" : "modified";
            var selected = newPath ?? oldPath!;
            paths.Add(new NormalizedDiffPath(selected, kind, oldPath is not null && newPath is not null && !string.Equals(oldPath, newPath, StringComparison.Ordinal) ? oldPath : null));
            oldPath = null;
        }

        if (sawHunkHeader && !sawGitHeader)
        {
            throw new EvidencePlanningException(
                "ASEVD128",
                "Unified diff contains hunks but no 'diff --git' file headers.",
                "Supply a git-formatted unified diff, or pass explicit --path values.");
        }

        return paths
            .DistinctBy(static path => (path.Path, path.Kind, path.PreviousPath))
            .OrderBy(static path => path.Path, StringComparer.Ordinal)
            .ToArray();
    }

    private static string? ReadDiffPath(string value, bool stripGitPrefix)
    {
        if (!GitPatchPathHeader.TryDecode(value.TrimEnd('\r'), out var path))
            throw new EvidencePlanningException("ASEVD135", "A Git patch path header is invalid.",
                "Supply an unmodified Git unified patch with UTF-8 paths.");
        if (path == "/dev/null")
        {
            return null;
        }

        if (stripGitPrefix && (path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal)))
        {
            path = path[2..];
        }

        return path;
    }
}

/// <summary>
/// Matches exact paths and segment globs without content-sensitive policy evaluation.
/// </summary>
internal static class PathPattern
{
    public static bool TryMatch(string pattern, string path, out int specificity)
    {
        specificity = GetSpecificity(pattern);
        var patternSegments = pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var pathSegments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return MatchSegments(patternSegments, 0, pathSegments, 0);
    }

    public static int GetSpecificity(string pattern)
    {
        var segments = pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var exact = segments.All(static segment => !segment.Contains('*'));
        var literalSegments = segments.Count(static segment => segment != "**" && !segment.Contains('*'));
        return (exact ? 1000 : 0) + literalSegments;
    }

    private static bool MatchSegments(string[] pattern, int patternIndex, string[] path, int pathIndex)
    {
        if (patternIndex == pattern.Length)
        {
            return pathIndex == path.Length;
        }

        if (pattern[patternIndex] == "**")
        {
            return Enumerable.Range(pathIndex, path.Length - pathIndex + 1)
                .Any(nextPathIndex => MatchSegments(pattern, patternIndex + 1, path, nextPathIndex));
        }

        return pathIndex < path.Length
            && MatchSegment(pattern[patternIndex], path[pathIndex])
            && MatchSegments(pattern, patternIndex + 1, path, pathIndex + 1);
    }

    private static bool MatchSegment(string pattern, string value)
    {
        var patternIndex = 0;
        var valueIndex = 0;
        var wildcardIndex = -1;
        var retryIndex = 0;
        while (valueIndex < value.Length)
        {
            if (patternIndex < pattern.Length && (pattern[patternIndex] == value[valueIndex] || pattern[patternIndex] == '*'))
            {
                if (pattern[patternIndex] == '*')
                {
                    wildcardIndex = patternIndex++;
                    retryIndex = valueIndex;
                }
                else
                {
                    patternIndex++;
                    valueIndex++;
                }

                continue;
            }

            if (wildcardIndex < 0)
            {
                return false;
            }

            patternIndex = wildcardIndex + 1;
            valueIndex = ++retryIndex;
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }
}

/// <summary>
/// Represents a stable, user-facing evidence planning failure.
/// </summary>
public sealed class EvidencePlanningException : InvalidOperationException
{
    /// <summary>
    /// Initializes a planning exception with a stable code and concrete remediation.
    /// </summary>
    /// <param name="code">Stable diagnostic code.</param>
    /// <param name="problem">Concise problem description.</param>
    /// <param name="fix">Concrete next action.</param>
    public EvidencePlanningException(string code, string problem, string fix)
        : base($"{code}: {problem} Fix: {fix}")
    {
        Code = code;
        Fix = fix;
    }

    /// <summary>Gets the stable diagnostic code.</summary>
    public string Code { get; }

    /// <summary>Gets the concrete remediation.</summary>
    public string Fix { get; }
}
