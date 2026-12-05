# C# supervision for the empty Observation worker

The [Observation qualification executable](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/README.md) runs the first worker slice of [#779](https://github.com/forge-trust/AppSurface/issues/779). A root supervisor on Linux starts an unprivileged worker under systemd. The worker authenticates the supervisor over the protected control socket, resolves the bound empty Observation profile, and writes evidence in the generation’s allocated slot. The supervisor joins the worker and its output streams before taking custody and verifying the evidence files.

The native procedure uses this tracked document as the changed path for its empty Observation request. The procedure binds the actual subject tree and checks that the declared path exists in the staged source before launch. A successful run reports informational Observation evidence.
