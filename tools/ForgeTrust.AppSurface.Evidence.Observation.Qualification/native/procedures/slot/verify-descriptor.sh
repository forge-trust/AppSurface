descriptor=$workspace/worker/worker-control.json
absolute "$descriptor"
[[ -f $descriptor && $(bounded stat -c '@DESCRIPTOR_STAT@' "$descriptor") == @DESCRIPTOR_OWNER@ ]] || fail slot-descriptor
[[ $(bounded stat -c %s "$descriptor") -le 65536 ]] || fail slot-descriptor-length
bounded dd if="$descriptor" of="$private/negative-descriptor.json" iflag=nofollow,nonblock,count_bytes oflag=nofollow conv=excl count=65537 status=none
bounded cmp -- "$descriptor" "$private/negative-descriptor.json"
