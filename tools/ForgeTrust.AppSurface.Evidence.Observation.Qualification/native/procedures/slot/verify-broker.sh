# Recheck the two retained names after the original worker and observer have joined.
[[ -s $worker_live_stdout && ! -s $worker_live_stderr && $(bounded stat -c %s "$worker_live_stdout") -le 1024 ]] || fail n04-peer-log
for name in control n04; do
 peer=$workspace/worker/broker/$name.sock
 absolute "$peer"
 field=original_inode
 if [[ $name == n04 ]]; then field=replacement_inode; fi
 inode=$(bounded jq -er --arg key "$field" '.[$key]' "$worker_live_stdout") || fail n04-peer-frame
 # GNU stat %f includes the socket type and 0660 permissions.
 [[ $(bounded stat -c '%u:%g:%f:%h:%i' -- "$peer") == "0:${gids[0]}:c1b0:1:$inode" ]] || fail n04-peer-identity
done
for directory in "$workspace/output" "$workspace/raw-results"; do
 absolute "$directory"
 [[ -d $directory ]] || fail n04-directory
 entries=$(bounded find -P "$directory" -mindepth 1 -maxdepth 1 -printf x -quit) || fail n04-inventory
 [[ -z $entries ]] || fail n04-publication
done
