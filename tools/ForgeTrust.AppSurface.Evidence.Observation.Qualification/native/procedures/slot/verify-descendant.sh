# The ordinary success path already checked the names and the three custody files.
# Check that the original numeric identities have also gone away.
ids=$(bounded jq -er '
 select(.schema=="issue779-shutdown-v1" and .control=="@SHUTDOWN_CASE@") | .accounts |
 select(type=="array" and length==5 and all(.[]; type=="number" and floor==. and .>0 and .<4294967295)) |
 @tsv' "$log/n01.stderr") || fail descendant-accounts
IFS=$'\t' read -r -a original_ids <<<"$ids"
for index in 0 1 2 3 4; do
 database=group
 if [[ $index == 0 || $index == 2 ]]; then database=passwd; fi
 status=0
 result=$(try_bounded getent "$database" "${original_ids[$index]}") || status=$?
 [[ $status == 2 && -z $result ]] || fail descendant-nss
 remaining >/dev/null
done
printf '%s\n' "$ids" >"$private/negative-account-ids.tsv"
@CUSTODY_DESCRIPTOR@
