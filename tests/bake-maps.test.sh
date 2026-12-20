#!/usr/bin/env bash
# Behaviour tests for tools/bake-maps.sh against stand-in tools (tests/bake/). No game data
# and no network: the real baker cannot succeed without a real map, so what is tested here is
# everything around it — tool pinning, change detection, map identity, safe publication,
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
# field <identity> <map> <column>   (3 status, 4 class, 5 container, 6 attempt sources,
#                                    8 good sources, 9 good crc, 13 bake path)
field() { awk -F'\t' -v i="$1" -v m="$2" -v c="$3" '$1 == i && $2 == m { print $c }' "$out/bake-manifest.tsv"; }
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

# A bakes folder as the previous script left it: flat files, its own manifest and archive.
mkdir -p "$out/archive"
echo legacy-bake > "$out/de_std.bvh8"
printf 'de_std\t1:2\n' > "$out/manifest.tsv"
echo legacy-archive > "$out/archive/de_std-0xold.bvh8"
printf '2026-07-30\tde_std\t0xold\n' > "$out/archive/bakes-history.tsv"

# --- first run: standard, workshop and multipart maps, into the identity layout --------------
run --all
check "first run exits 0" [ "$rc" = 0 ]
check "first run bakes three" has "3 baked, 0 skipped, 0 failed"
check "standard bake under standard/" [ -f "$out/standard/de_std.bvh8" ]
check "workshop bake under workshop/<id>/" [ -f "$out/workshop/3070226055/de_toscan_d.bvh8" ]
check "manifest records the bake path" [ "$(field workshop/3070226055 de_toscan_d 13)" = "workshop/3070226055/de_toscan_d.bvh8" ]
check "manifest records the source crc" [ "$(field workshop/3070226055 de_toscan_d 9)" = 0xbbb1 ]
check "multipart segments in fingerprint" bash -c "[[ '$(field standard de_multi 8)' == de_multi_dir.vpk*de_multi_000.vpk*de_multi_001.vpk* ]]"
check "archive keyed by identity" [ -f "$out/archive/workshop/3070226055/de_toscan_d-0xbbb1.bvh8" ]
check "legacy history format kept" grep -qP '^\d{4}-\d\d-\d\d\tde_std\t0xaaa1$' "$out/archive/bakes-history.tsv"
check "identity history written" grep -qP '^\d{4}-\d\d-\d\d\tworkshop/3070226055\tde_toscan_d\t0xbbb1\t' "$out/archive/bakes-history-v2.tsv"
check "staging left empty" [ -z "$(ls -A "$out/.staging")" ]
check "baker report kept beside the log" grep -q '"raw_triangles": 120' "$out/logs/standard/de_std.report.json"
check "VRF litter did not reach the working dir" [ ! -e "$work/cwd/exceptions.txt" ]
check "upgrade is announced" has "bakes from the previous script"

# --- what the previous script left is untouched -----------------------------------------------
check "legacy flat bake untouched" [ "$(cat "$out/de_std.bvh8")" = legacy-bake ]
check "legacy manifest untouched" [ "$(cat "$out/manifest.tsv")" = "$(printf 'de_std\t1:2')" ]
check "legacy archive untouched" [ "$(cat "$out/archive/de_std-0xold.bvh8")" = legacy-archive ]
check "legacy history lines kept" grep -q "^2026-07-30	de_std	0xold$" "$out/archive/bakes-history.tsv"

# --- unchanged: nothing rebuilt -------------------------------------------------------------
run --all
check "unchanged run skips all" has "0 baked, 3 skipped, 0 failed"

# --- a multipart data segment changes: only that map ----------------------------------------
echo more-data >> "$root/game/csgo/maps/de_multi_001.vpk"
run --all
check "segment change rebakes one" has "1 baked, 2 skipped"
check "segment change rebakes de_multi" has "standard/de_multi: baking"

# --- failed rebake keeps the last valid bake ------------------------------------------------
before=$(sha256sum "$out/standard/de_std.bvh8"); good_src=$(field standard de_std 8)
vpk "$root/game/csgo/maps/de_std.vpk" "de_std aaa2 fail:kv3"
run --all
check "failed rebake exits non-zero" [ "$rc" != 0 ]
check "failure classified unsupported-format" has "standard/de_std \[unsupported-format\]"
check "VRF exception shown" has "Unknown KVType"
check "published bake untouched" [ "$(sha256sum "$out/standard/de_std.bvh8")" = "$before" ]
check "status failed" [ "$(field standard de_std 3)" = failed ]
check "good sources still describe the old map" [ "$(field standard de_std 8)" = "$good_src" ]
check "attempt sources describe the new map" [ "$(field standard de_std 6)" != "$good_src" ]
check "per-bake log kept" grep -q "Unknown KVType" "$out/logs/standard/de_std.log"

# --- invalid output is never published ------------------------------------------------------
vpk "$root/game/csgo/maps/de_std.vpk" "de_std aaa3 garbage"
run --all
check "garbage output classified" has "standard/de_std \[invalid-output\]"
check "garbage not published" [ "$(sha256sum "$out/standard/de_std.bvh8")" = "$before" ]
vpk "$root/game/csgo/maps/de_std.vpk" "de_std aaa3 wrongname"
run --all
check "bake for another map name rejected" has "standard/de_std \[invalid-output\]"

# --- the map bakes again: new CRC archived beside the old ------------------------------------
vpk "$root/game/csgo/maps/de_std.vpk" "de_std aaa4"
run --all
check "recovered map bakes" has "1 baked, 2 skipped, 0 failed"
check "old archive kept" [ -f "$out/archive/standard/de_std-0xaaa1.bvh8" ]
check "new archive added" [ -f "$out/archive/standard/de_std-0xaaa4.bvh8" ]
check "status ok again" [ "$(field standard de_std 3)" = ok ]

# --- helper scene without world physics: its own section, not a failure ---------------------
vpk "$root/game/csgo/maps/skymap_x.vpk" "skymap_x ddd1 fail:nophysics"
run --all
check "no-physics run exits 0" [ "$rc" = 0 ]
check "no-physics counted apart" has "0 failed, 0 ambiguous, 1 without world physics"
check "no-physics listed" has "NO WORLD PHYSICS: standard/skymap_x"
rm "$root/game/csgo/maps/skymap_x.vpk"

# --- VRF emits nothing and says nothing: still a failure, unless listed to skip --------------
vpk "$ws/3596727280/3596727280_dir.vpk" "nuke eee1 fail:noglb"
run --all
check "silent VRF failure is a failure" has "workshop/3596727280/nuke \[no-physics-glb\]"
echo "nuke   # stub scene in a halloween item" > "$out/skip-maps.txt"
run --all
check "skip leaves the map out" has "0 baked, 3 skipped, 0 failed"
check "skipped map is still named" has "NOT BAKED (listed in skip-maps.txt): workshop/3596727280/nuke"
check "skip run exits 0" [ "$rc" = 0 ]
rm "$out/skip-maps.txt" "$ws/3596727280/3596727280_dir.vpk"

# --- tool upgrade rebuilds everything -------------------------------------------------------
sed -i '$ s/.*/# flavour B/' "$work/vrf"
run --all
check "tool change rebakes all" has "3 baked, 0 skipped"
check "changed output kept as archive variant" bash -c "ls '$out/archive/standard' | grep -q '^de_std-0xaaa4\.t[0-9a-f]\{8\}\.bvh8$'"
check "original archive not overwritten" grep -q "flavour A" "$out/archive/standard/de_std-0xaaa4.bvh8"
check "map gone from the cache is marked" [ "$(field workshop/3596727280 nuke 3)" = orphan ]
# a container that is still on disk but no longer lists its maps is not an orphan
vpk "$ws/905/905.vpk" "de_gone 9991"
run --all
echo "not a vpk any more" > "$ws/905/905.vpk"
run --all
check "container present but unreadable stays a variant" [ "$(field workshop/905 de_gone 3)" = unlisted ]
rm -r "$ws/905"
run --all
check "container removed becomes an orphan" [ "$(field workshop/905 de_gone 3)" = orphan ]

# --- one map name, several identities: every one is baked, each in its own place -------------
vpk "$root/game/csgo/maps/de_nuke.vpk" "de_nuke 1111"
vpk "$ws/3253703883/3253703883.vpk" "de_nuke 2222"
vpk "$ws/3113300441/3113300441_dir.vpk" "de_island 3333" "de_island_skybox 3334 fail:nophysics"
vpk "$ws/3500198546/3500198546_dir.vpk" "de_island 4444"
run --all
check "same name in several identities is not a failure" [ "$rc" = 0 ]
check "four identity bakes" has "4 baked, 3 skipped, 0 failed, 0 ambiguous"
check "game de_nuke" grep -q "0x1111" "$out/standard/de_nuke.bvh8"
check "workshop de_nuke" grep -q "0x2222" "$out/workshop/3253703883/de_nuke.bvh8"
check "winter de_island" grep -q "0x3333" "$out/workshop/3113300441/de_island.bvh8"
check "summer de_island" grep -q "0x4444" "$out/workshop/3500198546/de_island.bvh8"
check "each identity has its own manifest row" [ "$(awk -F'\t' '$2 == "de_island"' "$out/bake-manifest.tsv" | wc -l)" = 2 ]
check "each identity has its own archive" [ -f "$out/archive/workshop/3500198546/de_island-0x4444.bvh8" ]
run --all
check "same result every run" has "0 baked, 7 skipped"
run --index
check "index lists identities" has "^workshop/3113300441	de_island	"
check "index names shared map names" has "# de_island exists as: workshop/3113300441 workshop/3500198546"
check "index names game and workshop copies" has "# de_nuke exists as: standard workshop/3253703883"

# --- a variant that fails, is skipped or was never attempted still makes the name a shared one --
vpk "$ws/3500198546/3500198546_dir.vpk" "de_island 4445 fail:kv3"
vpk "$root/game/csgo/maps/de_fresh.vpk" "de_fresh 7771"
vpk "$ws/901/901.vpk" "de_fresh 7772 fail:kv3"
vpk "$root/game/csgo/maps/de_part.vpk" "de_part 7781"
vpk "$ws/902/902.vpk" "de_part 7782"
echo "workshop/902/de_part" > "$out/skip-maps.txt"
run --all
check "variant that never baked has a row" [ "$(field workshop/901 de_fresh 3)" = failed ]
check "variant that never baked has no bake path" [ "$(field workshop/901 de_fresh 13)" = "-" ]
check "its sibling baked" [ "$(field standard de_fresh 3)" = ok ]
check "skipped variant has a row" [ "$(field workshop/902 de_part 3)" = unbaked ]
check "skipped variant says why" [ "$(field workshop/902 de_part 4)" = skip-maps.txt ]
check "failed rebake keeps the variant's row and bake" [ "$(field workshop/3500198546 de_island 13)" = "workshop/3500198546/de_island.bvh8" ]
check "name still has two identities" [ "$(awk -F'\t' '$2 == "de_island" && $3 != "orphan"' "$out/bake-manifest.tsv" | wc -l)" = 2 ]
rm "$out/skip-maps.txt" "$root/game/csgo/maps/de_fresh.vpk" "$ws/901/901.vpk" "$root/game/csgo/maps/de_part.vpk" "$ws/902/902.vpk"
vpk "$ws/3500198546/3500198546_dir.vpk" "de_island 4444"
# a run that names one variant only, into an empty bakes folder
out_single="$work/bakes-single"; keep_out=$out; out=$out_single
run workshop/3113300441/de_island
check "one variant named: it bakes" has "1 baked"
check "one variant named: the other still has a row" [ "$(field workshop/3500198546 de_island 3)" = unbaked ]
check "one variant named: the other says not attempted" [ "$(field workshop/3500198546 de_island 4)" = not-attempted ]
out=$keep_out
run --all

# --- a workshop item with several maps --------------------------------------------------------
vpk "$ws/777/777_dir.vpk" "de_one 5551" "de_two 5552"
run --all
check "both maps of one item baked" has "2 baked, 7 skipped"
check "first map of the item" [ -f "$out/workshop/777/de_one.bvh8" ]
check "second map of the item" [ -f "$out/workshop/777/de_two.bvh8" ]

# --- naming one bake on the command line -----------------------------------------------------
run --force workshop/3500198546/de_island
check "identity argument bakes one" has "1 baked, 0 skipped"
check "identity argument picks that identity" has "workshop/3500198546/de_island: baking"
run --force de_island
check "plain name bakes every identity of it" has "2 baked, 0 skipped"
run de_missing
check "unknown map is a failure" has "FAILED: de_missing (not in cache)"

# --- two containers of ONE identity with different maps under a name --------------------------
vpk "$ws/888/888.vpk" "de_clash 6661"
vpk "$ws/888/extra.vpk" "de_clash 6662"
run --all
check "conflict inside one identity is ambiguous" has "AMBIGUOUS: workshop/888/de_clash"
check "ambiguous exits non-zero" [ "$rc" != 0 ]
check "ambiguous status recorded" [ "$(field workshop/888 de_clash 3)" = ambiguous ]
check "nothing published for it" [ ! -e "$out/workshop/888/de_clash.bvh8" ]
vpk "$ws/888/extra.vpk" "de_clash 6661"
run --all
check "identical copies inside one identity bake" has "workshop/888/de_clash: baking from $ws/888/888.vpk \[2 identical containers\]"
rm -r "$ws/888"

# --- a bake the baker emptied: validates, but nearly everything is visible through it --------
vpk "$ws/3253703883/3253703883.vpk" "de_night ddd1 sparse" "de_day ddd2"
run --all
check "near-empty bake fails as filtered-out" has "workshop/3253703883/de_night \[filtered-out\]"
check "near-empty bake names the numbers" has "kept 160 of 285918 triangles"
check "near-empty bake exits non-zero" [ "$rc" != 0 ]
check "near-empty bake not published" [ ! -e "$out/workshop/3253703883/de_night.bvh8" ]
check "near-empty bake status failed" [ "$(field workshop/3253703883 de_night 3)" = failed ]
check "near-empty bake class recorded" [ "$(field workshop/3253703883 de_night 4)" = filtered-out ]
check "near-empty bake has no bake path" [ "$(field workshop/3253703883 de_night 13)" = - ]
check "its sibling in the same item still bakes" [ -f "$out/workshop/3253703883/de_day.bvh8" ]
check "staging empty after a filtered-out bake" [ -z "$(ls -A "$out/.staging")" ]

# One published before the rule existed (status ok, sources and tools unchanged) is not
# skipped as unchanged: it is baked again, fails, and is withdrawn — the archive keeps it.
MIN_ACCEPTED_PERCENT=0 run --all
check "without the rule the near-empty bake publishes" [ -f "$out/workshop/3253703883/de_night.bvh8" ]
check "without the rule it is recorded ok" [ "$(field workshop/3253703883 de_night 3)" = ok ]
run --all
check "an old near-empty bake is not skipped" has "workshop/3253703883/de_night: baking"
check "an old near-empty bake is withdrawn" has "was this same near-empty bake: withdrawn"
check "withdrawn bake is gone from the published tree" [ ! -e "$out/workshop/3253703883/de_night.bvh8" ]
check "withdrawn bake stays in the archive" [ -f "$out/archive/workshop/3253703883/de_night-0xddd1.bvh8" ]
check "withdrawn bake has no bake path" [ "$(field workshop/3253703883 de_night 13)" = - ]
check "withdrawn bake has no good crc" [ "$(field workshop/3253703883 de_night 9)" = - ]
check "healthy sibling was skipped, not rebaked" bash -c "! grep -q 'de_day: baking' '$work/last.log'"
rm -r "$ws/3253703883"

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

echo "bake-maps tests: $pass passed, $fail failed"
[ "$fail" = 0 ]
