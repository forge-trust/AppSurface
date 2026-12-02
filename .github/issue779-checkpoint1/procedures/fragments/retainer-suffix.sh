add_file "$control/fixture-stdout.log" fixture-stdout.log
add_file "$control/fixture-stderr.log" fixture-stderr.log
for name in "${inner[@]}"; do
 if [[ -n $selected ]]; then add_file "$selected/$name" "$name"; else missing=$((missing+1)); fi
done
for ((i=0;i<present;i++)); do
 from=${sources[$i]}; to=$stage/${targets[$i]}; size=$(bounded /usr/bin/stat -c %s -- "$from")
 [[ $(identity "$from") == "${identities[$i]}" && ! -e $to && ! -L $to ]] || fail source-before-copy
 bounded /usr/bin/dd if="$from" of="$to" iflag=nofollow,nonblock,count_bytes oflag=nofollow conv=fsync,excl count="$((size+1))" status=none
 bounded /usr/bin/chmod 0600 -- "$to"
 file_fact "$to" "$FILE_CAP"
 [[ $(bounded /usr/bin/stat -c %s -- "$to") == "$size" && $(identity "$from") == "${identities[$i]}" ]] || fail copy-shape-or-source-change
 hash=$(bounded /usr/bin/sha256sum -- "$to"); [[ ${hash:0:64} == "${hashes[$i]}" ]] || fail copy-hash
done
bounded /usr/bin/jq -ncS --arg status "$status" --argjson count "$present" --argjson bytes "$total" --argjson missing "$missing" '
 {schema:"issue779-native-retention-selection-v1",selection_status:$status,data_file_count:$count,data_bytes:$bytes,missing_fixed_file_count:$missing}
 ' >"$control/retention-selection.json"
file_fact "$control/retention-selection.json" 4096
selection_size=$(bounded /usr/bin/stat -c %s -- "$control/retention-selection.json")
bounded /usr/bin/dd if="$control/retention-selection.json" of="$stage/retention-selection.json" iflag=nofollow,nonblock,count_bytes oflag=nofollow conv=fsync,excl count="$((selection_size+1))" status=none
file_fact "$stage/retention-selection.json" 4096
bounded /usr/bin/cmp -- "$control/retention-selection.json" "$stage/retention-selection.json"
# List contains only fixed literals, never supplied archive members or recursive roots.
printf '%s\n' retention-selection.json "${targets[@]}" >"$control/retention-members.unsorted"
bounded /usr/bin/sort -- "$control/retention-members.unsorted" >"$control/retention-members.txt"
# Canonical USTAR: file-only entries, exact fixed order, zero owner/group/time, mode600.
# The size ceiling covers payload32MiB plus fixed headers/padding; no partial success.
(ulimit -f 32832; cd -- "$stage"; bounded /usr/bin/tar --format=ustar --sort=name --owner=0 --group=0 --numeric-owner --mtime=@0 --mode=0600 --no-recursion --verbatim-files-from --files-from="$control/retention-members.txt" --create --file="$control/native.tar.pending") >"$control/retention-tar.stdout" 2>"$control/retention-tar.stderr"
file_fact "$control/native.tar.pending" "$ARCHIVE_CAP"
for ((i=0;i<present;i++)); do
 file_fact "${sources[$i]}" "$FILE_CAP"
 [[ $(identity "${sources[$i]}") == "${identities[$i]}" ]] || fail source-final-identity
 hash=$(bounded /usr/bin/sha256sum -- "${sources[$i]}"); [[ ${hash:0:64} == "${hashes[$i]}" ]] || fail source-final-hash
done
if [[ -n $parent_before ]]; then
 [[ $(identity "$parent") == "$parent_before" ]] || fail fixture-parent-final-change
 [[ -z $selected || $(identity "$selected") == "$child_before" ]] || fail fixture-child-final-change
else [[ ! -e $parent && ! -L $parent ]] || fail fixture-parent-appeared
fi
file_fact "$marker" 4096; hash=$(bounded /usr/bin/sha256sum -- "$marker")
[[ $(identity "$marker") == "$marker_before" && ${hash:0:64} == "$marker_hash" ]] || fail marker-final-change
[[ $(bounded /usr/bin/stat -c '%d:%i:%u:%g:%a' -- "$control") == "$control_pin" ]] || fail control-final-identity
bounded /usr/bin/sync -f -- "$control/native.tar.pending"
check; bounded /usr/bin/mv -T -- "$control/native.tar.pending" "$control/native.tar"
file_fact "$control/native.tar" "$ARCHIVE_CAP"; bounded /usr/bin/sync -f -- "$control"
check; printf 'NATIVE_RETENTION_COMPLETED:DATA_ONLY:FILES=%s:BYTES=%s\n' "$present" "$total"; check; success=1
