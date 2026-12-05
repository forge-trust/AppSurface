using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;

using var console = new SystemConsole();
return await EvidenceProcessEntryPoint.RunAsync(args, console).ConfigureAwait(false);
