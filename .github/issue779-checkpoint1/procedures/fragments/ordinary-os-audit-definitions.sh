# Immutable declaration rows only. Physical walks, hashes, and metadata samples
# below are performed afresh at every initial/final audit boundary.
os_declaration_alias_ready=0
os_declaration_alias_index=-1
declare -a os_declaration_alias_paths=() os_declaration_alias_rows=()
initialize_alias_declarations() {
 local LC_ALL=C expected rows row literal previous=
 [[ $os_declaration_alias_ready == 0 && ${#os_declaration_alias_paths[@]} == 0 && ${#os_declaration_alias_rows[@]} == 0 ]] || fail alias-declaration-replay
 expected=$(bounded jq -er '.aliases|length' "$os_audit")
 [[ $expected =~ ^(0|[1-9][0-9]?)$ ]] && ((expected<=64)) || fail alias-declaration-count
 rows=$(bounded jq -c '.aliases|sort_by(.literal)|.[]' "$os_audit")
 ((${#rows}<=1048576)) || fail alias-declaration-bytes
 if [[ -n $rows ]]; then
  while IFS= read -r row; do
   remaining >/dev/null
   literal=$(bounded jq -er '.literal' <<<"$row"); lexical "$literal"
   [[ -z $previous || $previous < "$literal" ]] || fail alias-declaration-order
   previous=$literal; os_declaration_alias_paths+=("$literal"); os_declaration_alias_rows+=("$row")
   ((${#os_declaration_alias_paths[@]}<=64)) || fail alias-declaration-count
  done <<<"$rows"
 fi
 ((${#os_declaration_alias_paths[@]}==expected && ${#os_declaration_alias_rows[@]}==expected)) || fail alias-declaration-membership
 os_declaration_alias_ready=1
 readonly os_declaration_alias_ready
 readonly -a os_declaration_alias_paths os_declaration_alias_rows
}
lookup_alias_declaration() {
 local p=$1 i
 [[ $os_declaration_alias_ready == 1 ]] || fail alias-declaration-uninitialized
 remaining >/dev/null
 os_declaration_alias_index=-1
 for ((i=0;i<${#os_declaration_alias_paths[@]};i++)); do
  if [[ $p == "${os_declaration_alias_paths[$i]}" ]]; then os_declaration_alias_index=$i; break; fi
 done
}
verify_os_path() {
 local p=$1 h=$2 row resolved first before after
 lookup_alias_declaration "$p"
 if ((os_declaration_alias_index>=0)); then
  row=${os_declaration_alias_rows[$os_declaration_alias_index]}
  [[ $(bounded jq -r .resolved_sha256 <<<"$row") == "$h" ]] || fail alias-hash-binding
  first=$(alias_walk "$row"); before=$(bounded stat -c '%d:%i:%s:%f:%h:%u:%g' -- "$first")
  pin_file "$first" "$h" "$MAX_INPUT_FILE_BYTES"
  resolved=$(alias_walk "$row"); after=$(bounded stat -c '%d:%i:%s:%f:%h:%u:%g' -- "$resolved")
  [[ $first == "$resolved" && $before == "$after" ]] || fail alias-before-after
 else ancestor "${p%/*}"; pin_file "$p" "$h" "$MAX_INPUT_FILE_BYTES"; fi
}

# Sorted, immutable declarations only; no physical stat, hash, or alias result
# is cached. The complete OS schema above the calls remains mandatory.
os_cache_ready=0
declare -a os_cache_file_paths=() os_cache_file_hashes=() os_cache_alias_paths=()
negative_os_file_hash() {
 local LC_ALL=C p=$1 low=0 high=$((${#os_cache_file_paths[@]}-1)) mid
 [[ $os_cache_ready == 1 ]] || return 1
 while ((low<=high)); do
  mid=$(((low+high)/2))
  if [[ $p == "${os_cache_file_paths[$mid]}" ]]; then printf '%s' "${os_cache_file_hashes[$mid]}"; return 0
  elif [[ $p < "${os_cache_file_paths[$mid]}" ]]; then high=$((mid-1))
  else low=$((mid+1)); fi
 done
 return 1
}
initialize_ordinary_os_declarations() {
 local LC_ALL=C rows p h previous= expected i row
 [[ $os_cache_ready == 0 && ${#os_cache_file_paths[@]} == 0 && ${#os_cache_file_hashes[@]} == 0 && ${#os_cache_alias_paths[@]} == 0 ]] || fail OS-cache-replay
 [[ $os_declaration_alias_ready == 1 ]] || fail alias-declaration-uninitialized
 remaining >/dev/null
 expected=$(bounded jq -er '.files|length' "$os_audit")
 [[ $expected =~ ^[1-9][0-9]{0,3}$ ]] && ((expected<=4096)) || fail OS-cache-count
 rows=$(bounded jq -r '.files|sort_by(.path)|.[]|[.path,.sha256]|@tsv' "$os_audit")
 [[ -n $rows && ${#rows} -le 1048576 ]] || fail OS-cache-file-bytes
 while IFS=$'\t' read -r p h; do
  remaining >/dev/null; lexical "$p"; sha "$h"
  [[ -z $previous || $previous < "$p" ]] || fail OS-cache-file-order
  previous=$p; os_cache_file_paths+=("$p"); os_cache_file_hashes+=("$h")
 done <<<"$rows"
 ((${#os_cache_file_paths[@]}==expected && ${#os_cache_file_hashes[@]}==expected)) || fail OS-cache-file-membership
 for ((i=0;i<${#os_declaration_alias_paths[@]};i++)); do
  remaining >/dev/null; p=${os_declaration_alias_paths[$i]}; row=${os_declaration_alias_rows[$i]}
  h=$(bounded jq -er '.resolved_sha256' <<<"$row"); sha "$h"
  local low=0 high=$((${#os_cache_file_paths[@]}-1)) mid found=0
  while ((low<=high)); do
   mid=$(((low+high)/2))
   if [[ $p == "${os_cache_file_paths[$mid]}" ]]; then
    [[ $h == "${os_cache_file_hashes[$mid]}" ]] || fail OS-cache-alias-file-hash
    found=1; break
   elif [[ $p < "${os_cache_file_paths[$mid]}" ]]; then high=$((mid-1))
   else low=$((mid+1)); fi
  done
  ((found==1)) || fail OS-cache-alias-file-membership
  os_cache_alias_paths+=("$p")
 done
 ((${#os_cache_alias_paths[@]}==${#os_declaration_alias_paths[@]})) || fail OS-cache-alias-membership
 os_cache_ready=1
 readonly os_cache_ready
 readonly -a os_cache_file_paths os_cache_file_hashes os_cache_alias_paths
}

# BEGIN ordinary-os-batch candidate definitions
# Source definitions only. Requires the unchanged fixture clock, cache, custody,
# bounded-command, lexical, and alias helpers. No standalone/root entry point.
# All arrays are indexed by integer; path text is never an evaluated subscript.
@ORDINARY_OS_BATCH_LOOKUPS@
# Detached physical-stat data parser. The full-pass owner supplies exact ordered
# node/leaf sets, retained input FD, and pre records through Bash dynamic scope.
# Tests can exercise this parser without constructing a root/native owner.
@ORDINARY_OS_BATCH_PARSE_SNAPSHOT@
