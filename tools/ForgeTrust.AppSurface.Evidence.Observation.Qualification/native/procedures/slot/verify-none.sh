[[ $n01 == 0 && $observed == 0 && -s $private/worker-live.json ]] || fail N01-outcome
[[ $(bounded stat -c %s "$log/n01.stdout") -le 4096 && ! -s $log/n01.stderr ]] || fail N01-console-bound
bounded jq -e 'keys==["ClaimKind","CleanupCompleted","Eligibility","ExecutionVerdict","Mode"] and .Mode=="Observation" and .ClaimKind=="ObservationOnly" and .Eligibility=="Informational" and .ExecutionVerdict=="Passed" and .CleanupCompleted==true' "$log/n01.stdout" >/dev/null || fail N01-summary
absent_accounts
workspace=/run/appsurface-evidence-$G; slot=$workspace/output/evidence
[[ -d $slot && ! -L $slot ]] || fail final-workspace
[[ -d $workspace/raw-results && ! -L $workspace/raw-results ]] || fail final-workspace
raw_entries=$(bounded find -P "$workspace/raw-results" -mindepth 1 -printf x -quit) || fail final-workspace
[[ -z $raw_entries ]] || fail final-workspace
slot_entries=$(bounded find -P "$slot" -mindepth 1 -maxdepth 1 -printf x | wc -c) || fail final-file-set
[[ $slot_entries == 3 ]] || fail final-file-set
for name in evidence-plan.json evidence-manifest.json evidence-summary.json; do
 p=$slot/$name; absolute "$p"
 [[ -f $p && $(bounded stat -c '%u:%g:%a:%h' "$p") == 0:0:400:1 && $(bounded stat -c %s "$p") -le 20971520 ]] || fail final-file-custody
 h=$(bounded sha256sum "$p"); h=${h:0:64}
 bounded cp -- "$p" "$private/raw-$name"; bounded chmod 600 "$private/raw-$name"
 pin_file "$private/raw-$name" "$h" 20971520; pin_file "$p" "$h" 20971520
 bounded jq -e 'type=="object"' "$private/raw-$name" >/dev/null || fail final-JSON-inspection
 printf '%s  %s\n' "$h" "$name" >>"$private/final-files.sha256"
done
bounded jq -e '.Mode=="Observation" and .ClaimKind=="ObservationOnly" and .Eligibility=="Informational" and .ExecutionVerdict=="Passed" and .Metrics.CleanupCompleted==true and (.ResourceResults|length)==0 and (.ProducerResults|length)==0' "$private/raw-evidence-manifest.json" >/dev/null || fail manifest-result
# Raw bytes/hash/JSON facts are inspection ONLY. Actual C# RootCustody owns canonical verification.
