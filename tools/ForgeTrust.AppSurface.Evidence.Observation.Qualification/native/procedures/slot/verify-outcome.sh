[[ $n01 == 1 && -z $launch_pid && $observed == 0 && -s $private/worker-live.json ]] || fail slot-worker-outcome
[[ ! -s $log/n01.stdout && -s $log/n01.stderr && $(bounded stat -c %s "$log/n01.stderr") -le 14336 ]] || fail slot-streams
workspace=/run/appsurface-evidence-$G
