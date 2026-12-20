[[ $(identity "$marker") == "$marker_before" ]] || fail dispatch-marker-changed
stage=$control/retention-staging
for p in "$stage" "$control/native.tar" "$control/native.tar.pending" "$control/retention-selection.json"; do [[ ! -e $p && ! -L $p ]] || fail reused-output; done
on_exit() {
 local code=$? now
 trap - EXIT
 now=$(mono) || now=$hard_end
 if ((code!=0 || success!=1 || now>=work_end)); then
  printf '%s\n' 'NATIVE_RETENTION_FAILED:ORIGINAL_FIXTURE_RESULT_UNCHANGED' >&2
  ((code!=0)) || code=1
 fi
 exit "$code"
}
trap on_exit EXIT
