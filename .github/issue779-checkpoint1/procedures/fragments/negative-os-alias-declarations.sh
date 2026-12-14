negative_os_alias_declarations_initialize() {
 local rows kind ai ordinal path target metadata extra next=0 current=-1 seen=0 count=0 expected
 [[ $os_alias_declarations_ready == 0 && ${#os_alias_resolved[@]} == 0 && ${#os_alias_link_paths[@]} == 0 ]] || fail alias-declaration-replay
 rows=$(bounded jq -r '
  .aliases|sort_by(.literal)|to_entries[] | .key as $i | .value as $a |
  (["A",$i,$a.literal,$a.resolved_path,$a.resolved_sha256,($a.links|length)]|map(tostring)|join("\u001f")),
  ($a.links|to_entries[] | ["L",$i,.key,.value.path,.value.target,
   "\(.value.uid):\(.value.gid):\(.value.mode):\(.value.device):\(.value.inode)"]|map(tostring)|join("\u001f"))
 ' "$os_audit")
 [[ ${#rows} -le 1048576 ]] || fail alias-declaration-bytes
 expected=${#os_cache_alias_paths[@]}
 ((expected<=64)) || fail alias-declaration-count
 if [[ -n $rows ]]; then
  while IFS=$'\x1f' read -r kind ai ordinal path target metadata extra; do
   [[ -z $extra && $ai =~ ^[0-9]{1,2}$ ]] || fail alias-declaration-row
   ai=$((10#$ai))
   if [[ $kind == A ]]; then
    ((current<0 || seen==count)) || fail alias-declaration-incomplete
    ((ai==next && ai<expected)) || fail alias-declaration-order
    # Header columns: tag, alias index, literal, resolved path, hash, link count.
    [[ $ordinal == "${os_cache_alias_paths[$ai]}" && $metadata =~ ^[0-9]{1,2}$ ]] || fail alias-declaration-header
    lexical "$path"; sha "$target"
    count=$((10#$metadata)); ((count>=1 && count<=16)) || fail alias-declaration-links
    [[ $(negative_os_file_hash_during_initialize "$ordinal") == "$target" ]] || fail alias-declaration-hash
    os_alias_resolved+=("$path"); os_alias_hashes+=("$target")
    os_alias_starts+=("${#os_alias_link_paths[@]}"); os_alias_counts+=("$count")
    current=$ai; next=$((next+1)); seen=0
   elif [[ $kind == L ]]; then
    ((current>=0 && ai==current && seen<count)) || fail alias-declaration-link-order
    [[ $ordinal =~ ^[0-9]{1,2}$ ]] || fail alias-declaration-link-index
    ((10#$ordinal==seen)) || fail alias-declaration-link-index
    lexical "$path"
    [[ -n $target && ${#target} -le 4096 && ! $target =~ [[:cntrl:]] && $metadata =~ ^0:0:777:[0-9]+:[1-9][0-9]*$ ]] || fail alias-declaration-link
    os_alias_link_paths+=("$path"); os_alias_link_targets+=("$target"); os_alias_link_metadata+=("$metadata")
    seen=$((seen+1))
   else fail alias-declaration-kind; fi
  done <<<"$rows"
 fi
 ((next==expected && (current<0 || seen==count) && ${#os_alias_resolved[@]}==expected && ${#os_alias_hashes[@]}==expected && ${#os_alias_starts[@]}==expected && ${#os_alias_counts[@]}==expected)) || fail alias-declaration-membership
 ((${#os_alias_link_paths[@]}==${#os_alias_link_targets[@]} && ${#os_alias_link_paths[@]}==${#os_alias_link_metadata[@]} && ${#os_alias_link_paths[@]}<=1024)) || fail alias-declaration-link-membership
 os_alias_declarations_ready=1
 readonly os_alias_declarations_ready
 readonly -a os_alias_resolved os_alias_hashes os_alias_starts os_alias_counts os_alias_link_paths os_alias_link_targets os_alias_link_metadata
}
