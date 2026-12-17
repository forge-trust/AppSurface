#!/usr/bin/bash
# Root OS data collector only. Externally verify/install BEFORE Bash interpretation.
# A zero collector exit never overrides the original fixture result or proves settlement.
# Fixed dispatch marker, created by main BEFORE fixture dispatch:
# {"schema":"issue779-native-dispatch-marker-v1","generation":"32lowerhex",
#  "fixture_parent_absent":true}
# Main must observe actual parent absence; metadata here is continuity, not authority.
@RETAINER_SETUP@
bounded /usr/bin/jq -se --arg g "${v[generation]}" '
 length==1 and (.[0] |
 type=="object" and keys==["fixture_parent_absent","generation","schema"] and
 .schema=="issue779-native-dispatch-marker-v1" and .generation==$g and .fixture_parent_absent==true)
 ' "$marker" >/dev/null
@RETAINER_EXIT@
bounded /usr/bin/mkdir -m 0700 -- "$stage" "$stage/logs" "$stage/logs/n03"
parent=/run/appsurface-evidence-fixture
status=parent-absent; selected=; parent_before=; child_before=
if [[ -e $parent || -L $parent ]]; then
 protected_parent "$parent"; [[ $(bounded /usr/bin/stat -c '%u:%g:%a' -- "$parent") == 0:0:700 ]] || fail fixture-parent-custody
 parent_before=$(identity "$parent")
 bounded /usr/bin/bash -o pipefail -c '/usr/bin/find -P "$1" -mindepth 1 -maxdepth 1 -printf "%f\t%y\t%U\t%G\t%m\n" | /usr/bin/head -c 4097' -- "$parent" >"$control/fixture-children.txt"
 child_list_bytes=$(bounded /usr/bin/stat -c %s -- "$control/fixture-children.txt") || fail fixture-selection-bound
 [[ $child_list_bytes =~ ^[0-9]+$ ]] && ((child_list_bytes<=4096)) || fail fixture-selection-bound
 count=$(bounded /usr/bin/wc -l <"$control/fixture-children.txt")
 ((count<=1)) || fail nonunique-fixture-namespace
 if ((count==0)); then status=parent-empty
 else
  IFS=$'\t' read -r name kind uid gid mode extra <"$control/fixture-children.txt"
  [[ $name =~ ^[0-9a-f]{32}$ && $kind == d && $uid == 0 && $gid == 0 && $mode == 700 && -z ${extra-} ]] || fail fixture-child-custody
  selected=$parent/$name; protected_parent "$selected"; child_before=$(identity "$selected"); status=one-namespace
 fi
 [[ $(identity "$parent") == "$parent_before" ]] || fail fixture-selection-changed
fi
# No discovery below these fixed names. Missing files are retained as missing counts.
