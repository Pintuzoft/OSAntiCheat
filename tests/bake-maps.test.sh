#!/usr/bin/env bash
# Behaviour tests for tools/bake-maps.sh against stand-in tools (tests/bake/). No game data
# and no network: the real baker cannot succeed without a real map, so what is tested here is
# everything around it — tool pinning, change detection, container choice, safe publication,
# failure classes and the manifest the plugin reads.
#   usage: tests/bake-maps.test.sh
set -u
export LC_ALL=C
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
script="$here/../tools/bake-maps.sh"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

pass=0; fail=0
check() { # check <description> <command...>
    local what=$1; shift
    if "$@" >/dev/null 2>&1; then pass=$((pass + 1)); else fail=$((fail + 1)); echo "FAIL: $what"; fi
}
has() { grep -q -- "$1" "$work/last.log"; }
field() { awk -F'\t' -v m="$1" -v c="$2" '$1 == m { print $c }' "$out/manifest.v2.tsv"; }
vpk() { # vpk <file> <line>...
    local f=$1; shift; mkdir -p "$(dirname "$f")"; { echo FAKEVPK; printf '%s\n' "$@"; } > "$f"
}
run() { # run <args...>   (output in $work/last.log, status in $rc)
    (cd "$work/cwd" && CS2FOW_DIR="$work/fow" bash "$script" "$root" "$out" "$@" --vrf "$work/vrf") > "$work/last.log" 2>&1
    rc=$?
}

mkdir -p "$work/cwd" "$work/fow/tools"
cp "$here/bake/fake-baker.sh" "$work/fow/tools/cs2fow_baker"
cp "$here/bake/fake-vrf.sh" "$work/vrf"
root="$work/server"; out="$work/bakes"
ws="$root/steamapps/workshop/content/730"

vpk "$root/game/csgo/maps/de_std.vpk" "de_std aaa1"
vpk "$ws/3070226055/3070226055.vpk" "de_toscan_d bbb1"
vpk "$root/game/csgo/maps/de_multi_dir.vpk" "de_multi ccc1"
echo data > "$root/game/csgo/maps/de_multi_000.vpk"
echo data > "$root/game/csgo/maps/de_multi_001.vpk"

# --- first run: standard, workshop and multipart maps ---------------------------------------
run --all
check "first run exits 0" [ "$rc" = 0 ]
check "first run bakes three" has "3 baked, 0 skipped, 0 failed"
check "standard bake published" [ -f "$out/de_std.bvh8" ]
check "workshop id recorded" [ "$(field de_toscan_d 5)" = 3070226055 ]
check "standard map has no workshop id" [ "$(field de_std 5)" = "-" ]
check "multipart segments in fingerprint" bash -c "[[ '$(field de_multi 8)' == de_multi_dir.vpk*de_multi_000.vpk*de_multi_001.vpk* ]]"
check "archive copy written" [ -f "$out/archive/de_std-0xaaa1.bvh8" ]
check "legacy history format kept" grep -qP '^\d{4}-\d\d-\d\d\tde_std\t0xaaa1$' "$out/archive/bakes-history.tsv"
check "staging left empty" [ -z "$(ls -A "$out/.staging")" ]
check "VRF litter did not reach the working dir" [ ! -e "$work/cwd/exceptions.txt" ]

# --- unchanged: nothing rebuilt -------------------------------------------------------------
run --all
check "unchanged run skips all" has "0 baked, 3 skipped, 0 failed"

# --- a multipart data segment changes: only that map ----------------------------------------
echo more-data >> "$root/game/csgo/maps/de_multi_001.vpk"
run --all
check "segment change rebakes one" has "1 baked, 2 skipped"
check "segment change rebakes de_multi" has "de_multi: baking"

# --- failed rebake keeps the last valid bake ------------------------------------------------
before=$(sha256sum "$out/de_std.bvh8"); good_src=$(field de_std 8)
vpk "$root/game/csgo/maps/de_std.vpk" "de_std aaa2 fail:kv3"
run --all
check "failed rebake exits non-zero" [ "$rc" != 0 ]
check "failure classified unsupported-format" has "de_std \[unsupported-format\]"
check "VRF exception shown" has "Unknown KVType"
check "published bake untouched" [ "$(sha256sum "$out/de_std.bvh8")" = "$before" ]
check "status failed" [ "$(field de_std 2)" = failed ]
check "good sources still describe the old map" [ "$(field de_std 8)" = "$good_src" ]
check "attempt sources describe the new map" [ "$(field de_std 6)" != "$good_src" ]
check "per-map log kept" grep -q "Unknown KVType" "$out/logs/de_std.log"

# --- invalid output is never published ------------------------------------------------------
vpk "$root/game/csgo/maps/de_std.vpk" "de_std aaa3 garbage"
run --all
check "garbage output classified" has "de_std \[invalid-output\]"
check "garbage not published" [ "$(sha256sum "$out/de_std.bvh8")" = "$before" ]
vpk "$root/game/csgo/maps/de_std.vpk" "de_std aaa3 wrongname"
run --all
check "bake for another map name rejected" has "de_std \[invalid-output\]"

# --- the map bakes again: new CRC archived beside the old ------------------------------------
vpk "$root/game/csgo/maps/de_std.vpk" "de_std aaa4"
run --all
check "recovered map bakes" has "1 baked, 2 skipped, 0 failed"
check "old archive kept" [ -f "$out/archive/de_std-0xaaa1.bvh8" ]
check "new archive added" [ -f "$out/archive/de_std-0xaaa4.bvh8" ]
check "status ok again" [ "$(field de_std 2)" = ok ]

# --- helper scene without world physics: its own section, not a failure ---------------------
vpk "$root/game/csgo/maps/skymap_x.vpk" "skymap_x ddd1 fail:nophysics"
run --all
check "no-physics run exits 0" [ "$rc" = 0 ]
check "no-physics counted apart" has "0 failed, 0 ambiguous, 1 without world physics"
check "no-physics listed" has "NO WORLD PHYSICS: skymap_x"
rm "$root/game/csgo/maps/skymap_x.vpk"

# --- VRF emits nothing and says nothing: still a failure ------------------------------------
vpk "$root/game/csgo/maps/de_quiet.vpk" "de_quiet eee1 fail:noglb"
run --all
check "silent VRF failure is a failure" has "de_quiet \[no-physics-glb\]"
printf 'de_quiet\tskip\n' > "$out/map-sources.tsv"
run --all
check "skip leaves the map out" has "3 baked\|0 baked, 3 skipped, 0 failed"
check "skipped map is still named" has "NOT BAKED (skip in map-sources.tsv): de_quiet"
check "skip run exits 0" [ "$rc" = 0 ]
rm "$out/map-sources.tsv" "$root/game/csgo/maps/de_quiet.vpk"

# --- tool upgrade rebuilds everything -------------------------------------------------------
sed -i '$ s/.*/# flavour B/' "$work/vrf"
run --all
check "tool change rebakes all" has "3 baked, 0 skipped"
check "changed output kept as archive variant" bash -c "ls '$out/archive' | grep -q '^de_std-0xaaa4\.t[0-9a-f]\{8\}\.bvh8$'"
check "original archive not overwritten" grep -q "flavour A" "$out/archive/de_std-0xaaa4.bvh8"
check "orphaned map marked" [ "$(field de_quiet 2)" = orphan ]

# --- duplicate names ------------------------------------------------------------------------
vpk "$ws/111/111.vpk" "de_dup fff1"
vpk "$ws/222/222.vpk" "de_dup fff1"
run --all
check "identical duplicates bake" has "de_dup: baking from $ws/111/111.vpk \[2 identical containers\]"
vpk "$ws/222/222.vpk" "de_dup fff2"
dup_before=$(sha256sum "$out/de_dup.bvh8")
run --all
check "different duplicates are ambiguous" has "AMBIGUOUS: de_dup"
check "ambiguous exits non-zero" [ "$rc" != 0 ]
check "ambiguous status recorded" [ "$(field de_dup 2)" = ambiguous ]
check "ambiguous leaves the published file alone" [ "$(sha256sum "$out/de_dup.bvh8")" = "$dup_before" ]
run --index
check "index shows both containers" bash -c "[ \$(grep -c '^? de_dup' '$work/last.log') = 2 ]"
printf 'de_dup\t222\n' > "$out/map-sources.tsv"
run --all
check "pin selects the container" has "de_dup: baking from $ws/222/222.vpk \[pinned"
check "pinned bake is from that container" grep -q "0xfff2" "$out/de_dup.bvh8"
check "pinned status ok" [ "$(field de_dup 2)" = ok ]
check "pinned workshop id" [ "$(field de_dup 5)" = 222 ]
run --all
check "same selection every run" has "0 baked, 4 skipped"

# --- a server-wide preference: the workshop copy of every duplicated name ---------------------
vpk "$root/game/csgo/maps/de_both.vpk" "de_both ggg1"
vpk "$ws/333/333.vpk" "de_both ggg2"
vpk "$ws/444/444_dir.vpk" "de_two ggg3"
vpk "$ws/555/555_dir.vpk" "de_two ggg4"
run --all
check "game and workshop copies are ambiguous without a preference" has "AMBIGUOUS: de_both"
printf 'de_dup\t222\n*\tworkshop\n' > "$out/map-sources.tsv"
run --all
check "default preference picks the workshop copy" has "de_both: baking from $ws/333/333.vpk \[the workshop copy"
check "workshop copy baked" grep -q "0xggg2" "$out/de_both.bvh8"
check "two workshop copies stay ambiguous" has "AMBIGUOUS: de_two"
check "explicit pin still wins over the default" [ "$(field de_dup 5)" = 222 ]
printf 'de_dup\t222\n*\tworkshop\nde_both\tgame\nde_two\t555\n' > "$out/map-sources.tsv"
run --all
check "per-map kind overrides the default" has "de_both: baking from $root/game/csgo/maps/de_both.vpk \[the game copy"
check "id pin settles two workshop copies" has "de_two: baking from $ws/555/555_dir.vpk \[pinned"
check "preference run exits 0" [ "$rc" = 0 ]
rm "$root/game/csgo/maps/de_both.vpk" "$ws/333/333.vpk" "$ws/444/444_dir.vpk" "$ws/555/555_dir.vpk"
printf 'de_dup\t222\n' > "$out/map-sources.tsv"

# --- tool pinning ---------------------------------------------------------------------------
FAKE_VRF_VERSION=19.2.6339 run --all
check "old VRF refused" [ "$rc" = 3 ]
check "old VRF message" has "older than the required"
(cd "$work/cwd" && CS2FOW_DIR="$work/fow" bash "$script" "$root" "$out" --all --vrf "$work/missing") > "$work/last.log" 2>&1
check "missing VRF override refused" has "not an executable file"
echo not-the-archive > "$work/bad.zip"
(cd "$work/cwd" && CS2FOW_DIR="$work/fow" VRF_MIRROR_URL="file://$work/bad.zip" bash "$script" "$root" "$out" --all) > "$work/last.log" 2>&1
rc=$?
check "checksum mismatch aborts" [ "$rc" = 3 ]
check "checksum mismatch message" has "SHA256 mismatch"
check "nothing installed after mismatch" [ ! -e "$work/cwd/vrf-cli-21.2/Source2Viewer-CLI" ]
check "no fallback bake after mismatch" bash -c "! grep -q 'baking from' '$work/last.log'"

# --- legacy manifest is left for rollback ---------------------------------------------------
printf 'de_std\t1:2\n' > "$out/manifest.tsv"
run --all
check "legacy manifest untouched" [ "$(cat "$out/manifest.tsv")" = "$(printf 'de_std\t1:2')" ]

echo "bake-maps tests: $pass passed, $fail failed"
[ "$fail" = 0 ]
