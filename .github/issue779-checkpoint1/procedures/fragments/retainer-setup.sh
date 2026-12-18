set -euo pipefail
export PATH=/usr/bin:/usr/sbin LC_ALL=C LANG=C
umask 077
readonly FILE_CAP=8388608 TOTAL_CAP=33554432 ARCHIVE_CAP=33619968
declare -A v=()
success=0
fail() { printf 'NATIVE_RETENTION_REJECTED:%s\n' "$1" >&2; exit 1; }
while (($#)); do
 case "$1" in
 --execute) [[ -z ${v[execute]+x} ]] || fail duplicate-option; v[execute]=1; shift ;;
 --generation|--deadline-monotonic-ms|--reviewed-script-sha256)
  (($#>=2)) || fail option-value; k=${1#--}; [[ -z ${v[$k]+x} ]] || fail duplicate-option; v[$k]=$2; shift 2 ;;
 *) fail unknown-option ;;
 esac
done
for k in execute generation deadline-monotonic-ms reviewed-script-sha256; do [[ -n ${v[$k]-} ]] || fail missing-option; done
[[ $EUID == 0 && $OSTYPE == linux* && ${v[generation]} =~ ^[0-9a-f]{32}$ && ${v[reviewed-script-sha256]} =~ ^[0-9a-f]{64}$ ]] || fail root-platform-input
mono() {
 local stamp rest whole fraction
 IFS=' ' read -r stamp rest </proc/uptime || return 1
 [[ $stamp =~ ^[0-9]+\.[0-9]+$ ]] || return 1
 whole=${stamp%%.*}; fraction=${stamp#*.}000; fraction=${fraction:0:3}
 printf '%s' "$((10#$whole*1000+10#$fraction))"
}
[[ ${v[deadline-monotonic-ms]} =~ ^[1-9][0-9]{0,14}$ ]] || fail deadline-shape
start=$(mono) || fail clock
readonly hard_end=${v[deadline-monotonic-ms]} work_end=$((${v[deadline-monotonic-ms]}-1000))
((hard_end-start>1000 && hard_end-start<=30000)) || fail original-retention-deadline
remaining() { local now left; now=$(mono) || return 1; ((now<work_end)) || return 1; left=$((work_end-now)); printf '%d.%03d' "$((left/1000))" "$((left%1000))"; }
check() { remaining >/dev/null || fail original-deadline; }
bounded() { local seconds; seconds=$(remaining) || fail original-deadline; /usr/bin/timeout --signal=KILL "$seconds" "$@" 2>/dev/null || fail bounded-operation; check; }
for cmd in timeout stat sha256sum find sort cmp jq dd mkdir chmod chown tar mv sync wc head bash; do [[ -x /usr/bin/$cmd ]] || fail missing-trusted-tool; done
absolute() {
 local path=$1 part current=; local -a parts
 [[ $path == /* && $path != / && $path != */ && $path != *'//'* && ${#path} -le 4096 && ! $path =~ [[:cntrl:]] && $path != *\\* ]] || fail absolute-path
 IFS=/ read -r -a parts <<<"${path#/}"
 for part in "${parts[@]}"; do
  [[ -n $part && $part != . && $part != .. && ${#part} -le 255 ]] || fail path-component
  current+=/$part; [[ ! -L $current ]] || fail path-link
 done
}
protected_parent() {
 local path=$1 fact uid gid mode
 absolute "$path"
 while :; do
  [[ -d $path && ! -L $path ]] || fail parent-kind
  fact=$(bounded /usr/bin/stat -c '%u:%g:%a' -- "$path"); IFS=: read -r uid gid mode <<<"$fact"
  [[ $uid == 0 && $gid == 0 && $mode =~ ^[0-7]{3,4}$ ]] && (((8#$mode & 0022)==0)) || fail parent-metadata
  [[ $path == / ]] && break; path=${path%/*}; [[ -n $path ]] || path=/
 done
}
identity() { bounded /usr/bin/stat -c '%d:%i:%s:%f:%h:%u:%g:%y:%z' -- "$1"; }
file_fact() {
 local path=$1 cap=$2
 protected_parent "${path%/*}"; absolute "$path"
 [[ -f $path && ! -L $path && $(bounded /usr/bin/stat -c '%u:%g:%a:%h' -- "$path") == 0:0:600:1 ]] || fail file-custody
 local size
 size=$(bounded /usr/bin/stat -c %s -- "$path") || fail file-bound
 [[ $size =~ ^[0-9]+$ ]] && ((size<=cap)) || fail file-bound
}
# Self source may be root0500 after external privileged-interpretation bootstrap.
protected_parent "${BASH_SOURCE[0]%/*}"; absolute "${BASH_SOURCE[0]}"
[[ -f ${BASH_SOURCE[0]} && ! -L ${BASH_SOURCE[0]} && $(bounded /usr/bin/stat -c '%u:%g:%a:%h' -- "${BASH_SOURCE[0]}") == 0:0:500:1 ]] || fail installed-script-custody
self_bytes=$(bounded /usr/bin/stat -c %s -- "${BASH_SOURCE[0]}") || fail installed-script-custody
[[ $self_bytes =~ ^[0-9]{1,6}$ ]] && ((10#$self_bytes<=131072)) || fail installed-script-custody
self_before=$(identity "${BASH_SOURCE[0]}"); self_hash=$(bounded /usr/bin/sha256sum -- "${BASH_SOURCE[0]}")
[[ ${self_hash:0:64} == "${v[reviewed-script-sha256]}" && $(identity "${BASH_SOURCE[0]}") == "$self_before" ]] || fail installed-script-pin
control=/var/lib/appsurface-evidence-input-${v[generation]}/control
protected_parent "$control"; [[ $(bounded /usr/bin/stat -c '%u:%g:%a' -- "$control") == 0:0:700 ]] || fail control-root
control_pin=$(bounded /usr/bin/stat -c '%d:%i:%u:%g:%a' -- "$control")
marker=$control/fixture-dispatch-marker.json
file_fact "$marker" 4096; marker_before=$(identity "$marker"); marker_hash=$(bounded /usr/bin/sha256sum -- "$marker"); marker_hash=${marker_hash:0:64}
