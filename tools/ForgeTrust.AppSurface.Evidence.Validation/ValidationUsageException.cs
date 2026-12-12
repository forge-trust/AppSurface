namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Rejects caller input that can be corrected on the command line before validation work starts.</summary>
/// <param name="message">
/// An operator-facing correction. It is printed verbatim, so name the option at fault and never include file contents,
/// child-process output or environment values.
/// </param>
/// <remarks>
/// Commands report this as a usage error with exit code 2. Use <see cref="ValidationProof.Require"/> or a domain
/// exception when validation itself fails; those return 1, and only their type is printed because their messages may
/// describe untrusted input.
/// </remarks>
internal sealed class ValidationUsageException(string message) : ArgumentException(message);
