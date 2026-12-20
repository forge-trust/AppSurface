names=("evw${G:0:28}" "evs${G:0:28}" "evr${G:0:28}")
base=/var/lib/appsurface-evidence-fixture; request_base=/run/appsurface-evidence-fixture
for base_dir in "$base" "$request_base" /run/appsurface-evidence-owners; do
 if [[ ! -e $base_dir ]]; then permissions=700; [[ $base_dir != "$base" ]] || permissions=755; bounded install -d -o 0 -g 0 -m "$permissions" "$base_dir"; fi
 ancestor "$base_dir"
done
stage=$base/$G; private=$request_base/$G; guard=/run/appsurface-evidence-owners/$G
[[ ! -e $stage && ! -e $private && ! -e $guard && ! -e /run/appsurface-evidence-$G ]] || fail collision
log=$private/logs
# Before the main trap, roll back only empty directories created by this invocation.
layout_created=()
for layout_dir in "$stage" "$private" "$guard" "$log"; do
 if try_bounded mkdir -m 700 -- "$layout_dir"; then
  layout_created+=("$layout_dir")
  if left >/dev/null; then continue; fi
 fi
 phase=cleanup
 for ((i=${#layout_created[@]}-1; i>=0; i--)); do
  try_bounded rmdir -- "${layout_created[i]}" || :
 done
 fail fixture-layout
done
