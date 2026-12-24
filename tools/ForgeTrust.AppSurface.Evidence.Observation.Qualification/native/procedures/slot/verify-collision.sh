# A collision never earns a normal supervisor receipt. The retained packet reader
# checks the exact allocation failure and joined worker streams before credit.
[[ $n01 == 1 && -z $launch_pid && $observed == 0 && -s $private/worker-live.json ]] || fail slot-worker-outcome
[[ ! -s $log/n01.stdout && -s $log/n01.stderr && $(bounded stat -c %s "$log/n01.stderr") -le 14336 ]] || fail slot-streams
workspace=/run/appsurface-evidence-$G
descriptor=$workspace/worker/worker-control.json
absolute "$descriptor"
[[ -f $descriptor && $(bounded stat -c '%u:%a:%h' "$descriptor") == 0:440:1 ]] || fail slot-descriptor
[[ $(bounded stat -c %s "$descriptor") -le 65536 ]] || fail slot-descriptor-length
bounded dd if="$descriptor" of="$private/negative-descriptor.json" iflag=nofollow,nonblock,count_bytes oflag=nofollow conv=excl count=65537 status=none
bounded cmp -- "$descriptor" "$private/negative-descriptor.json"
# Check both directions in NSS after the owner exits. Unexpected files or a link
# prevent ordinary root custody. A missing or reused identity must fail the case.
uids=(); gids=()
for index in 0 1 2; do
 name=${names[$index]}
 forward=$(bounded getent group "$name")
 IFS=: read -r gn gx gid members extra <<<"$forward"
 [[ $gn == "$name" && $gid =~ ^[1-9][0-9]{0,9}$ && -z $members && -z ${extra:-} && $forward != *$'\n'* ]] || fail slot-group
 reverse=$(bounded getent group "$gid")
 [[ $forward == "$reverse" ]] || fail slot-group-identity
 gids+=("$gid")
 if ((index<2)); then
  forward=$(bounded getent passwd "$name")
  IFS=: read -r pn px uid pg rest <<<"$forward"
  [[ $pn == "$name" && $uid =~ ^[1-9][0-9]{0,9}$ && $pg == "$gid" && $forward != *$'\n'* ]] || fail slot-user
  reverse=$(bounded getent passwd "$uid")
  [[ $forward == "$reverse" ]] || fail slot-user-identity
  uids+=("$uid")
 fi
done
[[ $(bounded stat -c '%u:%g:%a' "$workspace") == "0:${gids[0]}:750" && $(bounded stat -c %g "$descriptor") == "${gids[0]}" ]] || fail slot-generation
printf '%s\t%s\t%s\t%s\t%s\n' "${uids[0]}" "${gids[0]}" "${uids[1]}" "${gids[1]}" "${gids[2]}" >"$private/negative-account-ids.tsv"
