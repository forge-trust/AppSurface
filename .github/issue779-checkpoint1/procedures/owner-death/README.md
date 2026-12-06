# Shared protected source staging

The `None` baseline uses `prepare_verified_inputs` from `adapter.py` to create
root-owned, sealed copies of the verified source, tool, and runtime images. The
slot bridge owns the current-source and build-receipt checks before calling this
staging function. It rechecks the exact captured inputs, copies complete actual
inventories, writes truthful maps and node records, and retains partial
per-generation state on failure. It returns paths and data only; it does not
create worker or account authority.

`workspace.py` supplies the existing path, deadline, copy, and sealed-tree
validation operations. `checkpoint-owner-death-common.sh` and the shared
owner-death record parser remain captured inputs of this original staging
implementation. The baseline does not dispatch an owner-death procedure. The
N13/N14 wrapper files and their port manifest were removed from this local
prototype; the full N01–N16 work remains in the separate #965/#850 draft.
