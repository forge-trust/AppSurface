join_owned() {
 local name=$1 pid=${!1} status current
 [[ -n $pid ]] || return 0
 while kill -0 "$pid" 2>/dev/null; do
  left >/dev/null || return 124
  [[ ${owned_start[$pid]+present} ]] || return 125
  if ! current=$(owned_identity "$pid"); then
   # The original leader may exit between the live probe and its proc read.
   # Recheck absence; a live unreadable or substituted process still rejects.
   left >/dev/null || return 124
   ! kill -0 "$pid" 2>/dev/null || return 125
   break
  fi
  [[ $current == "${owned_start[$pid]}" ]] || return 125
  try_bounded sleep .05 || return 124
 done
 status=0; wait "$pid" || status=$?
 pg_alive "$pid" && return 125
 # A fully settled registration is retired independently of its preserved exit status.
 unset 'owned_start[$pid]'; printf -v "$name" '%s' ''
 return "$status"
}
