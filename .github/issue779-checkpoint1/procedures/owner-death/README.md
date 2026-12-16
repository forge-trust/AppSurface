# Shared protected source staging

The fixed `None` baseline loads `prepare_verified_inputs` from
[`../staging.py`](../staging.py) after the slot bridge verifies the current
source and build receipt. The source-captured staging module copies complete
actual inventories, writes truthful maps and node records, and retains partial
per-generation state on failure. It returns paths and data only.

[Workspace validation](workspace.py) checks paths, deadlines, file digests and
sealed trees. [Staging](../staging.py) owns the file copies and attempts to close
both descriptors even if one close fails. A copy error remains the primary
failure. A close error alone also rejects staging.

The staged control directory still contains
`checkpoint-owner-death-common.sh` and `check_owner_death_record.py` at their
existing names and modes for output compatibility. Those files are dormant in
the N01–N03 baseline. The former owner-death adapter and its executor are not
part of this fixed baseline.
