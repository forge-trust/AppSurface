using System.Globalization;
using CliFx;
using CliFx.Activation;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Converts a byte limit and names the affected options when the value is invalid.</summary>
/// <remarks>The converters in this file exist because CliFx's built-in conversion failures print a stack trace without naming the option.</remarks>
internal sealed class ByteLimitConverter : ScalarInputConverter<long>
{
    /// <inheritdoc />
    public override long Convert(string? rawValue) =>
        long.TryParse(rawValue, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value
            : throw new CommandException("--maximum-scratch-bytes and --minimum-free-bytes must be whole numbers of bytes.");
}

/// <summary>Accepts only a one-based slot from the local coordinator diagnostic.</summary>
internal sealed class RecoverySlotConverter : ScalarInputConverter<int>
{
    /// <inheritdoc />
    public override int Convert(string? rawValue) =>
        int.TryParse(rawValue, NumberStyles.None, CultureInfo.InvariantCulture, out var slot)
            && slot is >= 1 and <= LocalEvidenceProducerGate.Capacity ? slot
            : throw new CommandException($"--slot must be between 1 and {LocalEvidenceProducerGate.Capacity}.");
}

/// <summary>Requires a nonempty run identifier before opening any recovery state.</summary>
internal sealed class RecoveryOwnerConverter : ScalarInputConverter<Guid>
{
    /// <inheritdoc />
    public override Guid Convert(string? rawValue) =>
        Guid.TryParse(rawValue, out var owner) && owner != Guid.Empty ? owner
            : throw new CommandException("--owner must be the nonempty run ID from the reservation diagnostic.");
}

/// <summary>Converts a native capture contract version.</summary>
internal sealed class NativeContractVersionConverter : ScalarInputConverter<int?>
{
    /// <inheritdoc />
    public override int? Convert(string? rawValue) => rawValue switch
    {
        "2" => 2,
        "3" => 3,
        _ => throw new CommandException("--native-coverage-contract-version must be 2 or 3."),
    };
}

/// <summary>Converts a positive workflow attempt number.</summary>
internal sealed class EvidenceAttemptConverter : ScalarInputConverter<int?>
{
    /// <inheritdoc />
    public override int? Convert(string? rawValue) =>
        int.TryParse(rawValue, NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) && attempt > 0 ? attempt
            : throw new CommandException("--evidence-attempt must be a positive workflow attempt number.");
}

/// <summary>Admits Keycloak native coverage only when its explicit true value is supplied.</summary>
internal sealed class IncludeKeycloakNativeConverter : ScalarInputConverter<bool>
{
    /// <inheritdoc />
    public override bool Convert(string? rawValue) => rawValue == "true" ? true
        : throw new CommandException("--include-keycloak-native accepts only an explicit true value.");
}

/// <summary>Converts a switch; a bare switch means true.</summary>
/// <param name="option">The option name, including its leading dashes.</param>
internal abstract class SwitchConverter(string option) : ScalarInputConverter<bool>
{
    /// <inheritdoc />
    public override bool Convert(string? rawValue) =>
        rawValue is null || (bool.TryParse(rawValue, out var value) ? value
            : throw new CommandException(option + " must be true or false."));
}

/// <summary>Converts the restore switch.</summary>
internal sealed class NoRestoreConverter() : SwitchConverter("--no-restore");

/// <summary>Converts the repository-wide coverage switch.</summary>
internal sealed class FullCoverageConverter() : SwitchConverter("--full-coverage");

/// <summary>Converts the local reuse override, which requires an explicit value.</summary>
internal sealed class FreshConverter : ScalarInputConverter<bool>
{
    /// <inheritdoc />
    public override bool Convert(string? rawValue) => bool.TryParse(rawValue, out var value) ? value
        : throw new CommandException("--fresh must be true or false.");
}

/// <summary>Rejects an option that was supplied without a value or with a blank one.</summary>
/// <remarks>
/// Put this on every string option. CliFx binds a bare <c>--option</c> as null, which is indistinguishable from an
/// omitted option after binding. Without this check, an unset shell variable could silently disable a gate.
/// Validators do not run for omitted options.
/// </remarks>
internal sealed class NonblankOptionValidator : InputValidator<string?>
{
    /// <inheritdoc />
    public override IEnumerable<InputValidationError> Validate(string? value) =>
        string.IsNullOrWhiteSpace(value) ? [Error("The option requires a nonblank value.")] : [];
}
