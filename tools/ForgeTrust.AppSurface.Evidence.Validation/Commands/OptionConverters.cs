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

/// <summary>Converts a restore switch; a bare switch means true.</summary>
internal sealed class NoRestoreConverter : ScalarInputConverter<bool>
{
    /// <inheritdoc />
    public override bool Convert(string? rawValue) =>
        rawValue is null ? true : bool.TryParse(rawValue, out var value) ? value
            : throw new CommandException("--no-restore must be true or false.");
}
