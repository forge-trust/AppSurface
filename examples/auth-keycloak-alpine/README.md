# Preview one Alpine resolution

Use the [file-based example](Preview.cs) with .NET 10 in this checkout. The named `alpine` command uses [AppSurface Console](../../Console/ForgeTrust.AppSurface.Console/README.md). The [runtime guide](../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md#approval-and-capture-order) describes independent owner approval and original HTTPS receipts.

For a controlled run, export the [synthetic fixtures](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/alpine-consumer/README.md#controlled-run). Set `F` to the absolute physical directory of a single exported platform. Provide the r35 test digest from its `test-pins.json` as `RECEIPT_SHA256` and an unused test directory as `JOURNAL`. These colocated test pins have no authority outside the synthetic run.

```sh
dotnet run --file examples/auth-keycloak-alpine/Preview.cs -- alpine --preview \
  --seed "$F/seed.json" --trust "$F/trust.json" --update "$F/update.json" \
  --materials "$F/r35" --receipt-sha256 "$RECEIPT_SHA256" \
  --application controlled --journal "$JOURNAL" --first-use
```

Supply one file per stable material ID plus `receipt.json` under `--materials`. In production, the host provides the original receipt SHA-256 and trust policy independently. Use `--previous "$ACCEPTED_DIGEST"` for an existing journal. Explicit first use is a decision by the host creating a scope. Missing history requires recovery.

The command emits one JSON object with `schemaVersion`, `platform`, `policyDigest`, `snapshotDigest`, `outcome`, `packages` and nullable `failureCode`. Unavailable identities are null. Each proposed package reports `name`, nullable `previousVersion`, `resolvedVersion`, `mode` and `sha256`. Exit 0 means the preview passed. Exit 1 means rejection or unavailable material, with an empty package array. Exit 2 means invalid arguments. Try the upstream directory with its corresponding test pin to see `Conflict`. Neither preview creates an archive, advances acceptance or starts Docker.
