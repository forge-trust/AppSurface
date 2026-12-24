 try_bounded jq -jcS -n --arg g "$G" --arg input "$n03_helper_generation" --arg source "$source_revision" --arg base "$base_revision" \
  --arg policy "$policy_sha" --arg owner "$owner" --arg worker "$worker" --argjson launch "$n01" --argjson n02 "$n02" \
  --argjson n03 "$n03_exit" --arg n03sha "$n03_result_sha256" --arg control '@SLOT_CASE@' \
  '{schema:"issue779-slot-@SLOT_FAMILY@-v1",control:$control,generation:$g,input_generation:$input,source_revision:$source,
    base_revision:$base,policy_sha256:$policy,owner_unit:$owner,worker_unit:$worker,root_exit:$launch,n02_exit:$n02,
    n03_exit:$n03,n03_result_sha256:$n03sha,account_disposition:"@SLOT_ACCOUNT_DISPOSITION@",owned_process_groups_joined:true,
    trusted_enabled:false,native_acceptance:false}' >"$private/fixture-result.pending" || status=1
