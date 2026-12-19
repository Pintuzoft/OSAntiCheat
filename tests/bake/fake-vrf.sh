#!/usr/bin/env bash
# Stand-in for Source2Viewer-CLI. FAKE_VRF_VERSION and the trailing comment line (which the
# test rewrites to change the file's hash) are the only moving parts.
in=""; filter=""; mode=""
while [ $# -gt 0 ]; do
    case $1 in
        --version) echo "Version: ${FAKE_VRF_VERSION:-21.2.7894}+test"; exit 0 ;;
        --flavour) tail -1 "$0"; exit 0 ;;
        --vpk_list) mode="list" ;;
        -i) shift; in=$1 ;;
        -f) shift; filter=$1 ;;
    esac
    shift
done
[ "$mode" = list ] || exit 0
case $filter in maps/*/world_physics.vmdl_c) ;; *) exit 0 ;; esac
map=$(basename "$(dirname "$filter")")
line=$(tail -n +2 "$in" | grep "^$map " | head -1)
[ -n "$line" ] || exit 0
set -- $line
echo "$filter CRC:$2 size:1"
# flavour A
