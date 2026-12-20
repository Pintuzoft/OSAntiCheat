#!/usr/bin/env bash
# Stand-in for cs2fow_baker in tests/bake-maps.test.sh. A fake VPK is a text file:
#   FAKEVPK
#   <map> <content-token> [fail:<class> | garbage | wrongname | sparse]
vpk=""; map=""; out=""; mode="bake"; vrf=""
while [ $# -gt 0 ]; do
    case $1 in
        --list-maps) mode="list" ;;
        --inspect-bvh8) mode="inspect"; shift; out=$1 ;;
        --vpk) shift; vpk=$1 ;;
        --map) shift; map=$1 ;;
        --output) shift; out=$1 ;;
        --vrf) shift; vrf=$1 ;;
        --game) shift ;;
    esac
    shift
done
if [ "$mode" = inspect ]; then
    read -r magic m crc tri < "$out" 2>/dev/null
    [ "$magic" = "BVH8" ] || { echo "cs2fow_baker: BVH8 file is truncated" >&2; exit 1; }
    echo "{\"map\":\"$m\",\"source_kind\":\"nested_map_vpk\",\"source_crc32\":\"$crc\",\"source_size\":1,\"triangles\":$tri,\"nodes\":1,\"packets\":1,\"max_depth\":1}"
    exit 0
fi
[ "$(head -1 "$vpk" 2>/dev/null)" = "FAKEVPK" ] || { echo "cs2fow_baker: invalid or unsupported VPK header" >&2; exit 1; }
if [ "$mode" = list ]; then
    tail -n +2 "$vpk" | cut -d' ' -f1
    exit 0
fi
[ -x "$vrf" ] || { echo "cs2fow_baker: VRF CLI not found; pass --vrf <path>" >&2; exit 1; }
line=$(tail -n +2 "$vpk" | grep "^$map " | head -1)
set -- $line
case ${3:-} in
    fail:kv3) echo "cs2fow_baker: VRF CLI failed with exit code 2" >&2
              echo "ValveResourceFormat.Utils.UnexpectedMagicException: Unknown KVType for variable 'datatype': 26 (0x1A)" >&2; exit 1 ;;
    fail:nophysics) echo "cs2fow_baker: VPK entry not found: maps/$map/world_physics.vmdl_c; VPK entry not found: maps/$map.vpk" >&2; exit 1 ;;
    fail:noglb) echo "cs2fow_baker: VRF did not emit a physics GLB" >&2; exit 1 ;;
    garbage) echo "not a bake" > "$out"; exit 0 ;;
    wrongname) echo "BVH8 other_map 0x$2 10" > "$out"; exit 0 ;;
esac
echo exceptions > exceptions.txt   # VRF litters its working directory
if [ "${3:-}" = sparse ]; then
    # The baker keeps almost nothing and still writes a file that validates.
    echo "$map: crc=0x$2, raw=285918, accepted=160, nodes=9, packets=32, depth=2"
    echo "BVH8 $map 0x$2 160 $("$vrf" --flavour)" > "$out"
    exit 0
fi
echo "{\"map\": \"$map\", \"raw_triangles\": 120, \"accepted_triangles\": 100, \"groups\": []}" > "${out%.bvh8}.json"
echo "$map: crc=0x$2, raw=120, accepted=100, nodes=1, packets=1, depth=1"
echo "BVH8 $map 0x$2 100 $("$vrf" --flavour)" > "$out"
