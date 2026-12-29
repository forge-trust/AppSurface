using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;

#if EVIDENCE_PRIVATE_N12
if (EvidenceN12.IsOutputHolderRole(args))
    return await EvidenceN12.HoldOutputAsync().ConfigureAwait(false);
#endif

using var console = new SystemConsole();
return await EvidenceProcessEntryPoint.RunAsync(args, console).ConfigureAwait(false);
