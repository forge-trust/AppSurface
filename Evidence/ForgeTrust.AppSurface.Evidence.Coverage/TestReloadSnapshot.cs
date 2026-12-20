using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Source = ForgeTrust.AppSurface.Evidence.Coverage.TestConfigurationReload.Source;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Freezes the reload choices for one project invocation across its selected test frameworks.</summary>
/// <remarks>
/// Supply only selected inner frameworks, or the actual framework of a single-target project. Resolve each
/// prefix independently before calling <see cref="TestConfigurationReload.Resolve"/>. Use this same snapshot
/// for lookup and launch. Re-evaluate inputs into a new snapshot when checking for drift.
/// </remarks>
internal sealed class TestReloadSnapshot
{
    /// <summary>How a single test invocation can respect every selected target.</summary>
    internal enum LaunchKind
    {
        /// <summary>Every target has an explicit choice. Leave both prefixes untouched.</summary>
        Preserve,
        /// <summary>All targets are unset. Supply the default as one inline VSTest environment setting.</summary>
        InlineDefault,
        /// <summary>Only some targets set the .NET key. Supply a lower-priority default to the test process after build.</summary>
        TestProcessDefault,
        /// <summary>A .NET fallback for an unset target would override another target's web-only choice. Refuse launch.</summary>
        ConflictingWebDefault,
        /// <summary>The selection or resolution is incomplete or inconsistent. Refuse launch.</summary>
        Unknown
    }

    /// <summary>One evaluated framework and the evidence available for its effective settings file.</summary>
    /// <param name="Framework">The selected framework name.</param>
    /// <param name="Effective">The merged decision, including inherited values. Null indicates failed inspection.</param>
    /// <param name="SettingsPath">Effective settings path, or null only when no file applies. Keep out of diagnostics.</param>
    /// <param name="DeclaredSha256">
    /// Lowercase SHA-256 of the exact inspected bytes of a stable, declared repository input. Leave null for
    /// external, undeclared or unstable files, even when their values are known and fresh execution is possible.
    /// </param>
    internal sealed record Target(
        string Framework,
        TestConfigurationReload? Effective,
        string? SettingsPath = null,
        string? DeclaredSha256 = null)
    {
        /// <summary>Digest observed by fresh preflight, used only for comparison. It does not establish input ownership.</summary>
        internal string? InspectedSha256 { get; init; }

        /// <summary>Identifies the target without exposing the settings path or file digest.</summary>
        public override string ToString() => Framework;
    }

    /// <summary>Gets the selected project identity, relative to the repository for reusable inputs.</summary>
    internal string Project { get; }

    /// <summary>Gets the decision inherited from the invoking process before per-target overrides.</summary>
    internal TestConfigurationReload Invocation { get; }

    /// <summary>Gets the copied mapping in ordinal framework order, independent of evaluation order.</summary>
    internal ImmutableArray<Target> Targets { get; }

    /// <summary>Gets the launch strategy or the reason this project must stop before launch.</summary>
    internal LaunchKind Launch { get; }

    /// <summary>Gets the versioned policy digest for receipt key material, or null to require a miss.</summary>
    /// <remarks>A digest alone does not establish receipt eligibility. Never compare two missing digests as a hit.</remarks>
    internal string? ReuseDigest { get; }

    /// <summary>Captures one evaluated selection without reading the environment or reopening settings files.</summary>
    /// <param name="project">The selected project path, using repository-relative slash spelling for reuse.</param>
    /// <param name="invocation">The invocation decision without host arguments.</param>
    /// <param name="targets">The complete framework selection, enumerated once.</param>
    internal TestReloadSnapshot(string project, TestConfigurationReload invocation, IEnumerable<Target> targets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        ArgumentNullException.ThrowIfNull(invocation);
        Project = project;
        Invocation = invocation;
        Targets = targets.OrderBy(target => target.Framework, StringComparer.Ordinal).ToImmutableArray();
        Launch = SelectLaunch();
        if (Launch is not (LaunchKind.Unknown or LaunchKind.ConflictingWebDefault)
            && invocation.Enabled.HasValue && IsIdentityPath(project)
            && Targets.All(CanReuse))
        {
            ReuseDigest = ComputeDigest();
        }
    }

    private LaunchKind SelectLaunch()
    {
        if (Targets.IsEmpty || Invocation.Origin == Source.Host) return LaunchKind.Unknown;

        var frameworks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasDefault = false;
        var hasDotNet = false;
        var hasWebOnly = false;
        foreach (var target in Targets)
        {
            if (string.IsNullOrWhiteSpace(target.Framework) || target.Framework != target.Framework.Trim()
                || target.Framework.Contains(';') || !frameworks.Add(target.Framework)
                || !EvidenceProducerIdentityBuilder.IsWellFormedUtf16(target.Framework, default))
                return LaunchKind.Unknown;

            // An override can change a value, but it cannot erase an inherited key or lower its precedence.
            switch (target.Effective?.Origin)
            {
                case Source.Default when Invocation.Origin == Source.Default:
                    hasDefault = true;
                    break;
                case Source.DotNet:
                    hasDotNet = true;
                    break;
                case Source.AspNetCore when Invocation.Origin != Source.DotNet:
                    hasWebOnly = true;
                    break;
                default:
                    return LaunchKind.Unknown;
            }
        }

        if (!hasDefault) return LaunchKind.Preserve;
        if (hasWebOnly) return LaunchKind.ConflictingWebDefault;
        return hasDotNet ? LaunchKind.TestProcessDefault : LaunchKind.InlineDefault;
    }

    private static bool CanReuse(Target target)
    {
        // SelectLaunch already refused missing decisions. Explicit malformed values still pass through to .NET.
        if (target.Effective!.Enabled is null) return false;
        if (target.SettingsPath is null) return target.DeclaredSha256 is null;
        return IsIdentityPath(target.SettingsPath)
            && target.DeclaredSha256 is { Length: 64 } digest && digest.All(char.IsAsciiHexDigitLower);
    }

    // JSON replaces unpaired surrogates, which could give distinct inputs the same identity.
    private static bool IsIdentityPath(string path) =>
        EvidenceProducerIdentityBuilder.IsValidInputRelativePath(path)
        && EvidenceProducerIdentityBuilder.IsWellFormedUtf16(path, default);

    private string ComputeDigest()
    {
        // Keep the wire shape independent of serializer defaults for non-public members and enum numbering.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            project = Project,
            invocation = Invocation.Origin.ToString(),
            enabled = Invocation.Enabled,
            targets = Targets.Select(target => new
            {
                framework = target.Framework,
                origin = target.Effective!.Origin.ToString(),
                enabled = target.Effective.Enabled,
                settings = target.SettingsPath,
                sha256 = target.DeclaredSha256
            })
        });
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
