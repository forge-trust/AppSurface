# A cancelled startup or stalled input callback cannot produce a slot.
for directory in "$workspace/output" "$workspace/raw-results"; do
 absolute "$directory"
 [[ -d $directory ]] || fail shutdown-directory
 entry=$(bounded find -P "$directory" -mindepth 1 -maxdepth 1 -printf x -quit) || fail shutdown-inventory
 [[ -z $entry ]] || fail shutdown-publication
done
