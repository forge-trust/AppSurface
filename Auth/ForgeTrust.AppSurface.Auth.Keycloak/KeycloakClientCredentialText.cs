using System.Text;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Defines the opaque client credential text policy for staging and both custody profiles.</summary>
internal static class KeycloakClientCredentialText
{
    /// <summary>The maximum length of a captured credential in UTF-8 bytes.</summary>
    internal const int MaximumBytes = 4096;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Validates the capture policy before allocating strict UTF-8 bytes for custody.</summary>
    /// <param name="value">The exact credential text, with no trimming or normalization.</param>
    /// <returns>The UTF-8 bytes of the supplied credential.</returns>
    /// <exception cref="InvalidDataException">The credential fails the capture text policy.</exception>
    internal static byte[] EncodeForCapture(string value)
    {
        try
        {
            if (IsValidForCapture(value))
                return StrictUtf8.GetBytes(value);
        }
        catch (EncoderFallbackException)
        {
            throw new InvalidDataException("Capture credential is not valid UTF-8.");
        }
        throw new InvalidDataException("Capture credential is invalid.");
    }

    /// <summary>Checks the complete capture text policy without allocating encoded credential bytes.</summary>
    /// <param name="value">The exact credential text, with no trimming or normalization.</param>
    /// <returns>Whether the value satisfies the byte bounds and text requirements.</returns>
    /// <exception cref="EncoderFallbackException">The value cannot be represented as strict UTF-8.</exception>
    internal static bool IsValidForCapture(string? value) =>
        value is not null
        && StrictUtf8.GetByteCount(value) is >= 1 and <= MaximumBytes
        && IsValid(value);

    /// <summary>Decodes the exact supplied bytes, throwing on invalid UTF-8.</summary>
    internal static string Decode(ReadOnlySpan<byte> bytes) => StrictUtf8.GetString(bytes);

    /// <summary>Requires non-whitespace text without control characters.</summary>
    internal static bool IsValid(string value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
}
