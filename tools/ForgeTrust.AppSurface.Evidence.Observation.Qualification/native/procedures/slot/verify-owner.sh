# Require the joined launcher and the independently joined observer before inspecting quarantine.
[[ -z $launch_pid && -z $observer_pid && $observed == 0 && -s $private/worker-live.json ]] || fail owner-outcome
[[ ! -s $log/n01.stdout && -s $log/n01.stderr && $(bounded stat -c %s "$log/n01.stderr") -le 4097 ]] || fail owner-phase
[[ -s $worker_live_stdout && ! -s $worker_live_stderr && $(bounded stat -c %s "$worker_live_stdout") -le 4096 ]] || fail owner-observer
workspace=/run/appsurface-evidence-$G
@OWNER_QUARANTINE@
for directory in "$workspace/output" "$workspace/raw-results"; do
 absolute "$directory"
 [[ -d $directory ]] || fail owner-directory
 expected=
 if [[ $directory == "$workspace/output" && @OWNER_ACTIVATED@ == yes ]]; then
  expected=x
  slot=$directory/evidence
  absolute "$slot"
  [[ -d $slot && $(bounded stat -c '%u:%g:%a' "$slot") == "${uids[0]}:${gids[0]}:700" ]] || fail owner-slot
  child=$(bounded find -P "$slot" -mindepth 1 -printf x -quit) || fail owner-inventory
  [[ -z $child ]] || fail owner-publication
 fi
 entries=$(bounded find -P "$directory" -mindepth 1 -maxdepth 1 -printf x) || fail owner-inventory
 [[ $entries == "$expected" ]] || fail owner-publication
done
