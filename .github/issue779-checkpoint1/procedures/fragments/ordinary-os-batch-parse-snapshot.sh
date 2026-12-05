ordinary_os_batch_parse_snapshot() {
 local pass=$1 read_fd=$2 field n i=0 p record mode leaf
 local -a fields=()
 [[ $pass == pre || $pass == post ]] || fail OS-batch-pass
 while :; do
  remaining >/dev/null; fields=(); field=
  if ! IFS= read -r -d '' field <&"$read_fd"; then [[ -z $field ]] || fail OS-batch-partial-row; break; fi
  fields+=("$field")
  for ((n=1;n<10;n++)); do field=; IFS= read -r -d '' field <&"$read_fd" || fail OS-batch-partial-row; fields+=("$field"); done
  ((i<${#osb_node_paths[@]})) || fail OS-batch-node-count
  p=${fields[0]}; [[ $p == "${osb_node_paths[$i]}" ]] || fail OS-batch-node-order
  for n in 1 2 3 5 6 7; do [[ ${fields[$n]} =~ ^(0|[1-9][0-9]{0,19})$ ]] || fail OS-batch-stat-number; done
  [[ ${fields[2]} != 0 && ${fields[4]} =~ ^[0-9a-f]{1,8}$ ]] || fail OS-batch-stat-mode
  for n in 8 9; do [[ -n ${fields[$n]} && ${#fields[$n]} -le 64 && ! ${fields[$n]} =~ [[:cntrl:]] ]] || fail OS-batch-stat-time; done
  mode=$((16#${fields[4]}))
  [[ ${fields[6]} == 0 ]] && (( (mode & 0022)==0 )) || fail OS-batch-owner-mode
  ordinary_os_batch_leaf_index "$p"; leaf=$osb_leaf_index
  if ((leaf>=0)); then
   (( (mode & 0170000)==0100000 )) && [[ ${fields[5]} == 1 ]] || fail OS-batch-file-type-links
   ordinary_os_batch_decimal_at_most "${fields[3]}" "$MAX_INPUT_FILE_BYTES" || fail OS-batch-file-bytes
  else (( (mode & 0170000)==0040000 )) || fail OS-batch-ancestor-type; fi
  record=${fields[1]}
  for ((n=2;n<10;n++)); do record+=$'\t'${fields[$n]}; done
  if [[ $pass == pre ]]; then osb_pre_records+=("$record")
  else [[ $record == "${osb_pre_records[$i]}" ]] || fail OS-batch-before-after; fi
  ((i+=1))
 done
 ((i==${#osb_node_paths[@]})) || fail OS-batch-node-count
}
