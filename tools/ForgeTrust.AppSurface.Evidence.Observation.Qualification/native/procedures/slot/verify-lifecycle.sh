# The original owner has exited. Bind its retained samples to the terminal names.
case_id='@LIFECYCLE_CASE@'
@SLOT_PRECHECKS@
IFS= read -r first_line <"$log/n01.stderr" || fail slot-lifecycle-frame
bounded jq -e --arg case "$case_id" '
 .schema=="issue779-slot-lifecycle-inspection-v1" and .control==$case and .phase=="setup" and .signal==0 and
 (.accounts|type=="array" and length==5 and all(.[]; type=="number" and floor==. and .>0 and .<4294967295))
' <<<"$first_line" >/dev/null || fail slot-lifecycle-frame
output=$workspace/output
absolute "$workspace"
require_directory() {
 local path=$1 owners=$2
 absolute "$path"
 [[ -d $path && $(bounded stat -c '%u:%g:%a' -- "$path") == "$owners" ]] || fail slot-lifecycle-directory
}
require_empty() {
 local entries
 entries=$(bounded find -P "$1" -mindepth 1 -maxdepth 1 -printf x -quit) || fail slot-inventory
 [[ -z $entries ]] || fail slot-nonempty
}
require_sample() {
 local path=$1 key=$2 owners=$3 expected actual
 require_directory "$path" "$owners"
 expected=$(bounded jq -er --arg key "$key" '.[$key] | [.device_major,.device_minor,.inode,.links,.length] | join(":")' <<<"$first_line") || fail slot-frame
 actual=$(bounded stat -c '%Hd:%Ld:%i:%h:%s' -- "$path") || fail slot-stat
 [[ $actual == "$expected" ]] || fail slot-identity
}
require_numeric_absent() {
 local status=0 value
 value=$(try_bounded getent "$1" "$2") || status=$?
 [[ $status == 2 && -z $value ]] || fail slot-lifecycle-nss
 remaining >/dev/null
}
if [[ $case_id == N07 ]]; then
 # The original name has moved. Both worker-owned directories must remain empty.
 require_sample "$workspace/output-original" parent "${uids[0]}:${gids[0]}:700"
 require_sample "$output" replacement "${uids[0]}:${gids[0]}:700"
 require_empty "$workspace/output-original"
 require_empty "$output"
else
 # Only ordinary custody can close the accounts. Require both names and original IDs to be absent.
 absent_accounts
 ids_tsv=$(bounded jq -er '.accounts|@tsv' <<<"$first_line") || fail slot-lifecycle-accounts
 IFS=$'\t' read -r worker_uid worker_gid subject_uid subject_gid results_gid <<<"$ids_tsv"
 require_numeric_absent passwd "$worker_uid"
 require_numeric_absent passwd "$subject_uid"
 require_numeric_absent group "$worker_gid"
 require_numeric_absent group "$subject_gid"
 require_numeric_absent group "$results_gid"
 printf '%s\n' "$ids_tsv" >"$private/negative-account-ids.tsv"
 require_directory "$workspace" 0:0:700
 require_directory "$workspace/worker" 0:0:700
 require_directory "$workspace/raw-results" 0:0:700
 require_empty "$workspace/raw-results"
 descriptor=$workspace/worker/worker-control.json
 absolute "$descriptor"
 [[ -f $descriptor && $(bounded stat -c '%u:%g:%a:%h' "$descriptor") == 0:0:400:1 ]] || fail slot-descriptor
 [[ $(bounded stat -c %s "$descriptor") -le 65536 ]] || fail slot-descriptor-length
 bounded dd if="$descriptor" of="$private/negative-descriptor.json" iflag=nofollow,nonblock,count_bytes oflag=nofollow conv=excl count=65537 status=none
 bounded cmp -- "$descriptor" "$private/negative-descriptor.json"
 require_sample "$output" parent 0:0:700
 if [[ $case_id == N08 ]]; then
  require_empty "$output"
 else
  other=$(bounded find -P "$output" -mindepth 1 -maxdepth 1 ! -name evidence -printf x -quit) || fail slot-inventory
  [[ -z $other ]] || fail slot-unexpected-output
  require_sample "$output/evidence" slot 0:0:700
  require_empty "$output/evidence"
 fi
fi
