#!/usr/bin/env bash
# Bakes CS2FOW .bvh8 visibility files from the game server's own map data — the only
# reliable source for workshop maps (some, like de_nache, are delisted from Workshop).
# Run ON the game server (linux x86-64 with AVX).
#
# usage: bake-maps.sh <server-root> <output-dir> <map>... [options]   # <map>, standard/<map>
#                                                                     # or workshop/<id>/<map>
#        bake-maps.sh <server-root> <output-dir> --all [options]     # every map in the cache
#        bake-maps.sh <server-root> <output-dir> --index             # list maps/containers, bake nothing
#   options: --force            rebake even when nothing changed
#            --vrf <path>       use this Source2Viewer-CLI instead of the pinned download
#   e.g. bake-maps.sh /home/cs2 ./bakes de_cbble_csgo de_zoo de_kismayo
#   cron: 0 6 * * * cd /home/cs2/osanticheat && ./bake-maps.sh /home/cs2/serverfiles ./bakes --all >> bake.log 2>&1
#
# TOOLS. The baker is CS2FOW's (pinned below); the Source 2 decompiler it drives is
# ValveResourceFormat's CLI, pinned SEPARATELY. CS2FOW 0.3.1 bundles VRF 19.2, which cannot
# read maps compiled with the newer KV3 encoding (datatype 0x1A) and hides the error behind
# "VRF did not emit a physics GLB". Both downloads are SHA256-verified; a download that
# fails or does not match aborts the run — the bundled VRF is never used as a fallback.
#   CS2FOW_DIR=<dir>   an unpacked CS2FOW release to use instead of ./cs2fow-baker
#   CS2FOW_MIRROR_URL / VRF_MIRROR_URL   fetch the same archives from elsewhere; the pinned
#                      SHA256 still has to match.
#   VRF_CLI=<path>     same as --vrf. An override is used as given (its version is printed);
#                      one older than the pin is refused unless ALLOW_OLD_VRF=1.
#
# MAP IDENTITY. A map name alone does not say which map it is: the game ships de_nuke and a
# workshop item ships another de_nuke; two workshop items ship the summer and the winter
# de_island under one name. Every bake is therefore kept under the identity of its source:
#   <output-dir>/standard/<map>.bvh8               a VPK outside the Steam workshop tree
#   <output-dir>/workshop/<workshop id>/<map>.bvh8 a VPK under .../workshop/content/<app>/<id>/
# One workshop item may hold several maps; each gets its own file under that id. Every VPK
# under the server root is indexed in sorted order, so the result is the same every run. Two
# containers of the SAME identity holding one map name bake only if their world physics is
# identical; otherwise that identity+map is reported "ambiguous" and nothing is published.
# <output-dir>/skip-maps.txt lists names to leave out on purpose (one per line, either <map>
# or <identity>/<map>; a stub scene that lists as a map) — they are named in every summary.
#
# INCREMENTAL. <output-dir>/bake-manifest.tsv records, per identity and map, the source files
# the published bake was built from (container plus every multipart segment:
# name|size|mtime), its source CRC32 and the fingerprint of both tools. A bake is rebuilt
# when its sources or either tool changed. The plugin reads the same file to find the bake
# for the map that is actually loaded and to decide whether it still describes the map on disk.
#
# PUBLICATION. A bake is written to <output-dir>/.staging, validated with --inspect-bvh8, and
# only then moved into place. A failed bake never touches the published file. Every new bake
# is also copied to <output-dir>/archive/<identity>/<map>-<crc>.bvh8 and appended to the era
# indexes in archive/ (bakes-history.tsv, unchanged three columns; bakes-history-v2.tsv adds
# the identity, container and tools). Nothing in archive/ is ever overwritten or deleted.
# Per-bake tool output: <output-dir>/logs/<identity>/<map>.log, and the baker's JSON report
# (per physics group: surface property, interaction tags, triangles, accepted or not) as
# <map>.report.json beside it.
#
# NEAR-EMPTY BAKES. The baker keeps only the triangles it takes for sight-blocking world
# geometry and reports "raw=<n>, accepted=<n>". On some maps it keeps almost nothing
# (de_nuke_night: 160 of 285,918) and still writes a file that validates — a bake through
# which everything is visible. A bake that keeps less than MIN_ACCEPTED_PERCENT (default 2)
# of the map's triangles fails as "filtered-out" and is not published; an already published
# copy of that same near-empty bake is withdrawn (its archive copy stays). Measured on the
# production host, 192 maps, 2026-12-20: four at 0.06-0.60 %, the next at 5.2 %, the rest
# 14-99.9 % with a median of 92 %.
#
# UPGRADING. Bakes written by the previous script (<output-dir>/<map>.bvh8, manifest.tsv,
# archive/<map>-<crc>.bvh8) are left exactly as they are and are no longer updated. The first
# run of this script bakes every map once into the new layout.
#
# archive/ is meant to be shipped to the same host as the demo archive, with CS2FOW's
# DATA_NOTICE alongside. The game server itself only needs the current bakes.
set -u
export LC_ALL=C

CS2FOW_VERSION="0.3.1"
CS2FOW_ZIP="cs2fow-${CS2FOW_VERSION}-linux-x86_64.zip"
CS2FOW_URL=${CS2FOW_MIRROR_URL:-"https://github.com/karola3vax/CS2FOW/releases/download/v${CS2FOW_VERSION}/${CS2FOW_ZIP}"}
CS2FOW_ZIP_SHA256="9b90c25dc6540969b5be70088d66866f7b3eb777dd5c330e00de72440d2f491d"
CS2FOW_BAKER_SHA256="be18fa85eb69c97b9a219a8a7a2879716566ad9ab0ffaa8520dfba6a318d5dc7"

VRF_VERSION="21.2"
VRF_ZIP="cli-linux-x64.zip"
VRF_URL=${VRF_MIRROR_URL:-"https://github.com/ValveResourceFormat/ValveResourceFormat/releases/download/${VRF_VERSION}/${VRF_ZIP}"}
VRF_ZIP_SHA256="e097d2d69854fa28d2ae7bd3698de23fc922f64a89037abedb3ed8b34527f8ba"
VRF_CLI_SHA256="2df075458202b3c557476eb8a193f9262c0605acdd064e0979a0aa8fcde38bdc"

MANIFEST_HEADER="#osac-bake-manifest v3"

die() { echo "bake-maps: $*" >&2; exit 3; }

if [ $# -lt 3 ]; then
    grep '^#' "$0" | sed -n '2,12p' >&2
    exit 2
fi

server_root=$1
output_dir=$2
shift 2
force=0; bake_all=0; index_only=0
vrf_override=${VRF_CLI:-}
maps=()
while [ $# -gt 0 ]; do
    case $1 in
        --force) force=1 ;;
        --all) bake_all=1 ;;
        --index) index_only=1 ;;
        --vrf) shift; [ $# -gt 0 ] || die "--vrf needs a path"; vrf_override=$1 ;;
        --*) die "unknown option $1" ;;
        *) maps+=("$1") ;;
    esac
    shift
done

[ -d "$server_root" ] || die "server root not found: $server_root"
server_root=$(realpath "$server_root")
mkdir -p "$output_dir" || die "cannot create $output_dir"
output_dir=$(realpath "$output_dir")

sha256_of() { sha256sum "$1" | cut -d' ' -f1; }

# Download <url> to <file> and keep it only when its SHA256 is <want>.
fetch_verified() {
    local url=$1 file=$2 want=$3 got
    curl -fL --retry 2 -o "$file.part" "$url" || { rm -f "$file.part"; die "download failed: $url"; }
    got=$(sha256_of "$file.part")
    if [ "$got" != "$want" ]; then
        rm -f "$file.part"
        die "SHA256 mismatch for $url (got $got, want $want) — nothing was installed"
    fi
    mv -f "$file.part" "$file"
}

# ---- baker (CS2FOW) ----------------------------------------------------------------------
if [ -n "${CS2FOW_DIR:-}" ]; then
    baker_dir=$CS2FOW_DIR
    baker="$baker_dir/tools/cs2fow_baker"
    [ -x "$baker" ] || die "CS2FOW_DIR has no executable tools/cs2fow_baker: $baker_dir"
else
    baker_dir=./cs2fow-baker
    baker="$baker_dir/tools/cs2fow_baker"
    if [ ! -x "$baker" ]; then
        echo "== fetching CS2FOW ${CS2FOW_VERSION} baker into $baker_dir"
        mkdir -p "$baker_dir"
        fetch_verified "$CS2FOW_URL" "$baker_dir/$CS2FOW_ZIP" "$CS2FOW_ZIP_SHA256"
        unzip -o -q "$baker_dir/$CS2FOW_ZIP" -d "$baker_dir" || die "could not unpack $CS2FOW_ZIP"
        chmod +x "$baker"
    fi
fi
baker=$(realpath "$baker")
baker_sha=$(sha256_of "$baker")
if [ "$baker_sha" != "$CS2FOW_BAKER_SHA256" ]; then
    [ -n "${CS2FOW_DIR:-}" ] || die "baker at $baker is not CS2FOW ${CS2FOW_VERSION} (sha256 $baker_sha) — remove ./cs2fow-baker to refetch, or set CS2FOW_DIR to use it on purpose"
    echo "== WARNING: CS2FOW_DIR baker is not the pinned ${CS2FOW_VERSION} build (sha256 $baker_sha)"
fi

# ---- VRF CLI -----------------------------------------------------------------------------
if [ -n "$vrf_override" ]; then
    [ -x "$vrf_override" ] || die "VRF override is not an executable file: $vrf_override"
    vrf=$(realpath "$vrf_override")
else
    vrf_dir=./vrf-cli-${VRF_VERSION}
    vrf="$vrf_dir/Source2Viewer-CLI"
    if [ ! -x "$vrf" ]; then
        echo "== fetching VRF CLI ${VRF_VERSION} into $vrf_dir"
        mkdir -p "$vrf_dir"
        fetch_verified "$VRF_URL" "$vrf_dir/$VRF_ZIP" "$VRF_ZIP_SHA256"
        unzip -o -q "$vrf_dir/$VRF_ZIP" -d "$vrf_dir" || die "could not unpack $VRF_ZIP"
        chmod +x "$vrf"
    fi
    vrf=$(realpath "$vrf")
fi
vrf_sha=$(sha256_of "$vrf")
if [ -z "$vrf_override" ] && [ "$vrf_sha" != "$VRF_CLI_SHA256" ]; then
    die "VRF CLI at $vrf is not the pinned ${VRF_VERSION} build (sha256 $vrf_sha) — remove ./vrf-cli-${VRF_VERSION} to refetch"
fi
vrf_reported=$("$vrf" --version 2>/dev/null | sed -n 's/^Version: *\([0-9][0-9.]*\).*/\1/p' | head -1)
[ -n "$vrf_reported" ] || die "VRF CLI at $vrf does not run or does not report a version"
# Compare major.minor numerically against the pin; an older override reintroduces the bug.
vrf_num() { echo "$1" | awk -F. '{ printf "%d", $1 * 1000 + $2 }'; }
if [ "$(vrf_num "$vrf_reported")" -lt "$(vrf_num "$VRF_VERSION")" ] && [ "${ALLOW_OLD_VRF:-0}" != 1 ]; then
    die "VRF CLI $vrf_reported at $vrf is older than the required ${VRF_VERSION} (set ALLOW_OLD_VRF=1 to use it anyway)"
fi
tools_fp="cs2fow=${baker_sha:0:16},vrf=${vrf_sha:0:16}"
echo "== tools: cs2fow_baker ${baker_sha:0:16}, VRF CLI $vrf_reported ${vrf_sha:0:16}$([ -n "$vrf_override" ] && echo ' (override)')"

# ---- index: which containers hold which map ----------------------------------------------
# Multipart data segments (pak01_003.vpk etc.) carry no directory, so only *_dir.vpk and
# single-file VPKs are opened. The list is sorted: same input, same answer, every run.

# "workshop/<id>" for a container under .../workshop/content/<app>/<id>/, else "standard".
identity_of() {
    local id
    id=$(echo "$1" | sed -n 's#.*/workshop/content/[0-9][0-9]*/\([0-9][0-9]*\)/.*#\1#p')
    if [ -n "$id" ]; then echo "workshop/$id"; else echo "standard"; fi
}

echo "== indexing VPKs under $server_root"
declare -A candidates   # "<identity>|<map>" -> newline-separated containers
unreadable=0
while IFS= read -r vpk_file; do
    if listing=$("$baker" --list-maps --vpk "$vpk_file" 2>/dev/null); then
        identity=$(identity_of "$vpk_file")
        while IFS= read -r found; do
            [ -n "$found" ] && candidates["$identity|$found"]+="$vpk_file"$'\n'
        done <<< "$listing"
    else
        unreadable=$((unreadable + 1))
    fi
done < <(find "$server_root" -name "*.vpk" ! -name "*_[0-9][0-9][0-9].vpk" 2>/dev/null | sort)
echo "   ${#candidates[@]} maps found in cache ($unreadable VPKs without a readable map directory)"

# The container plus every multipart segment next to it: "name|size|mtime;..." (sorted).
sources_fp() {
    local container=$1 dir base out="" f
    dir=$(dirname "$container"); base=$(basename "$container")
    local files=("$container")
    if [[ $base == *_dir.vpk ]]; then
        while IFS= read -r f; do files+=("$f"); done \
            < <(find "$dir" -maxdepth 1 -name "${base%_dir.vpk}_[0-9][0-9][0-9].vpk" 2>/dev/null | sort)
    fi
    for f in "${files[@]}"; do
        out+="$(basename "$f")|$(stat -c '%s|%Y' "$f");"
    done
    echo "${out%;}"
}

# What the container holds for this map: the CRC the VPK directory records for the map's
# world physics. A workshop container nests the map as maps/<map>.vpk, so that inner VPK is
# extracted and read the same way. Empty when it cannot be read (then nothing is assumed equal).
content_id() {
    local container=$1 map=$2 tmp id
    id=$("$vrf" -i "$container" --vpk_list -f "maps/$map/world_physics.vmdl_c" 2>/dev/null \
        | grep ' CRC:' | sed 's/.* CRC:\([^ ]*\).*/\1/' | head -1)
    if [ -z "$id" ]; then
        tmp=$(mktemp -d "$output_dir/.probe.XXXXXX") || return
        if "$vrf" -i "$container" -f "maps/$map.vpk" -o "$tmp/" >/dev/null 2>&1 && [ -f "$tmp/maps/$map.vpk" ]; then
            id=$("$vrf" -i "$tmp/maps/$map.vpk" --vpk_list -f "maps/$map/world_physics.vmdl_c" 2>/dev/null \
                | grep ' CRC:' | sed 's/.* CRC:\([^ ]*\).*/\1/' | head -1)
        fi
        rm -rf "$tmp"
    fi
    echo "$id"
}

# Sets resolved_container / resolved_note for "<identity>|<map>"; returns 1 when two containers
# of that one identity hold different maps under the name, 2 when there is none.
resolve_container() {
    local key=$1 map=${1#*|} list=() c first_id id
    while IFS= read -r c; do [ -n "$c" ] && list+=("$c"); done <<< "${candidates[$key]:-}"
    resolved_container=""; resolved_note=""
    [ ${#list[@]} -gt 0 ] || return 2
    if [ ${#list[@]} -eq 1 ]; then resolved_container=${list[0]}; return 0; fi
    first_id=$(content_id "${list[0]}" "$map")
    if [ -n "$first_id" ]; then
        for c in "${list[@]:1}"; do
            id=$(content_id "$c" "$map")
            [ "$id" = "$first_id" ] || { first_id=""; break; }
        done
    fi
    if [ -n "$first_id" ]; then
        resolved_container=${list[0]}; resolved_note="${#list[@]} identical containers"
        return 0
    fi
    resolved_note="${#list[@]} containers of one identity with different content"
    return 1
}

sorted_keys() { printf '%s\n' "${!candidates[@]}" | sort -t'|' -k2,2 -k1,1; }

if [ "$index_only" = 1 ]; then
    declare -A identities_of
    for key in "${!candidates[@]}"; do identities_of[${key#*|}]+="${key%%|*} "; done
    while IFS= read -r key; do
        map=${key#*|}; identity=${key%%|*}
        while IFS= read -r c; do
            [ -n "$c" ] && printf '%s\t%s\t%s\n' "$identity" "$map" "$c"
        done <<< "${candidates[$key]}"
    done < <(sorted_keys)
    echo
    for map in $(printf '%s\n' "${!identities_of[@]}" | sort); do
        n=$(echo "${identities_of[$map]}" | wc -w)
        [ "$n" -gt 1 ] && echo "# $map exists as: $(echo "${identities_of[$map]}" | xargs -n1 | sort | xargs)"
    done
    exit 0
fi

declare -A skip
[ -f "$output_dir/skip-maps.txt" ] && while IFS= read -r line; do
    line=${line%%#*}; line=$(echo "$line" | tr -d '[:space:]')
    [ -n "$line" ] && skip[$line]=1
done < "$output_dir/skip-maps.txt"

# Which identity+map pairs this run considers.
keys=()
not_found=()
if [ "$bake_all" = 1 ]; then
    # Skip 3D-skybox sub-maps and editor/prefab scenes by name, as before. Anything that
    # slips through and has no world physics is reported in its own section below, from the
    # baker's own "VPK entry not found" — evidence, not a name guess.
    while IFS= read -r key; do
        echo "${key#*|}" | grep -qviE 'skybox|3d_?sky|_sky$|^sky/|^ui/|^prefabs/|/prefabs/|^editor/|^lobby_|^glass_test$|^dynamic$' \
            && keys+=("$key")
    done < <(sorted_keys)
    echo "== --all: ${#keys[@]} bakes to consider"
else
    for arg in "${maps[@]:-}"; do
        [ -n "$arg" ] || continue
        matched=0
        if [[ $arg =~ ^(standard|workshop/[0-9]+)/(.+)$ ]] && [ -n "${candidates["${BASH_REMATCH[1]}|${BASH_REMATCH[2]}"]:-}" ]; then
            keys+=("${BASH_REMATCH[1]}|${BASH_REMATCH[2]}"); matched=1
        else
            while IFS= read -r key; do
                [ "${key#*|}" = "$arg" ] && { keys+=("$key"); matched=1; }
            done < <(sorted_keys)
        fi
        [ "$matched" = 1 ] || not_found+=("$arg")
    done
fi
[ ${#keys[@]} -gt 0 ] || [ ${#not_found[@]} -gt 0 ] || die "no maps given (name them, or pass --all)"

staging="$output_dir/.staging"
mkdir -p "$output_dir/archive" "$output_dir/logs" "$staging" || die "cannot create output folders"
# One run at a time: two overlapping runs would race on the manifest and the staging area.
exec 9> "$output_dir/.bake.lock"
flock -n 9 || die "another bake-maps run holds $output_dir/.bake.lock"
rm -rf "${staging:?}"/*

# ---- manifest ----------------------------------------------------------------------------
# One row per identity and map. "good_*" and bake_path describe the published bake; the other
# columns describe the last attempt. A failed attempt never rewrites the good_* columns.
manifest="$output_dir/bake-manifest.tsv"
declare -A m_status m_class m_container m_src m_tools g_src g_crc g_tools g_date g_container
if [ -f "$manifest" ]; then
    while IFS=$'\t' read -r identity map st cl co sr tl gs gc gt gd gco _; do
        case $identity in ''|\#*) continue ;; esac
        key="$identity|$map"
        m_status[$key]=$st; m_class[$key]=$cl; m_container[$key]=$co
        m_src[$key]=$sr; m_tools[$key]=$tl
        g_src[$key]=$gs; g_crc[$key]=$gc; g_tools[$key]=$gt; g_date[$key]=$gd; g_container[$key]=$gco
    done < "$manifest"
else
    echo "== no bake-manifest.tsv yet: every map is baked once into standard/ and workshop/<id>/"
    ls "$output_dir"/*.bvh8 >/dev/null 2>&1 \
        && echo "   bakes from the previous script ($output_dir/<map>.bvh8) are left in place and no longer updated"
fi

write_manifest() {
    {
        echo "$MANIFEST_HEADER"
        printf '#identity\tmap\tstatus\tclass\tcontainer\tattempt_sources\tattempt_tools\tgood_sources\tgood_crc32\tgood_tools\tgood_date\tgood_container\tbake_path\n'
        for key in "${!m_status[@]}"; do
            bake_path="-"; [ "${g_crc[$key]:--}" != "-" ] && bake_path="${key%%|*}/${key#*|}.bvh8"
            printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "${key%%|*}" "${key#*|}" \
                "${m_status[$key]}" "${m_class[$key]:--}" "${m_container[$key]:--}" \
                "${m_src[$key]:--}" "${m_tools[$key]:--}" "${g_src[$key]:--}" "${g_crc[$key]:--}" \
                "${g_tools[$key]:--}" "${g_date[$key]:--}" "${g_container[$key]:--}" "$bake_path"
        done | sort
    } > "$manifest.tmp" && mv -f "$manifest.tmp" "$manifest"
}

MIN_ACCEPTED_PERCENT=${MIN_ACCEPTED_PERCENT:-2}

# The share of the map's triangles the baker kept, from its "raw=<n>, accepted=<n>" line in a
# per-bake log: prints "<raw> <accepted>" and succeeds only when that share is below the
# minimum. A log without the line says nothing and passes.
kept_too_little() {
    local log=$1 line raw accepted
    [ -f "$log" ] || return 1
    line=$(grep -oE 'raw=[0-9]+, accepted=[0-9]+' "$log" | tail -1) || return 1
    raw=${line#raw=}; raw=${raw%%,*}; accepted=${line##*accepted=}
    [ -n "$raw" ] && [ -n "$accepted" ] && [ "$raw" -gt 0 ] 2>/dev/null || return 1
    [ $((accepted * 100)) -lt $((raw * MIN_ACCEPTED_PERCENT)) ] || return 1
    echo "$raw $accepted"
}

# Sort the baker/VRF output of a failed bake into a cause an operator can act on.
classify_failure() {
    local log=$1
    if grep -q 'VRF CLI not found' "$log"; then echo "tool-missing"
    elif grep -qE 'Unknown KVType|UnexpectedMagicException|NotImplementedException|InvalidDataException' "$log"; then echo "unsupported-format"
    elif grep -q 'VPK entry not found: .*world_physics' "$log"; then echo "missing-physics"
    elif grep -q 'did not emit a physics GLB' "$log"; then echo "no-physics-glb"
    elif grep -q 'no accepted physics triangles' "$log"; then echo "empty-geometry"
    elif grep -q 'non-indexed or non-triangle' "$log"; then echo "invalid-geometry"
    elif grep -q 'VRF CLI timed out' "$log"; then echo "vrf-timeout"
    elif grep -q 'VRF CLI failed' "$log"; then echo "vrf-error"
    elif grep -qE 'could not open VPK|unsupported VPK header' "$log"; then echo "unreadable-vpk"
    else echo "baker-error"
    fi
}

# For a map the baker found no world physics for: say which world physics the container (and
# the nested map VPK, if any) does hold, so a renamed map is told apart from a helper scene.
probe_physics() {
    local container=$1 map=$2 probe="$staging/.probe" found
    found=$("$vrf" -i "$container" --vpk_list -f "*world_physics.vmdl_c" 2>/dev/null | grep ' CRC:' | cut -d' ' -f1)
    rm -rf "$probe"; mkdir -p "$probe"
    if "$vrf" -i "$container" -f "maps/$map.vpk" -o "$probe/" >/dev/null 2>&1 && [ -f "$probe/maps/$map.vpk" ]; then
        found+=$'\n'$("$vrf" -i "$probe/maps/$map.vpk" --vpk_list -f "*world_physics.vmdl_c" 2>/dev/null \
            | grep ' CRC:' | cut -d' ' -f1 | sed "s#^#(inside maps/$map.vpk) #")
    fi
    rm -rf "$probe"
    found=$(echo "$found" | grep . | head -5)
    if [ -n "$found" ]; then
        echo "world physics present under another name:"; echo "$found" | sed 's/^/  /'
    else
        echo "the container holds no world_physics.vmdl_c at all"
    fi
}

json_field() { echo "$1" | grep -o "\"$2\":\"\\?[^,\"}]*" | head -1 | sed 's/.*:"\{0,1\}//'; }

ok=0; skipped=0; failed=(); no_physics=(); ambiguous=(); excluded=(); timings=()
for arg in "${not_found[@]:-}"; do
    [ -n "$arg" ] || continue
    echo "== $arg: NOT FOUND in any VPK under $server_root"
    failed+=("$arg (not in cache)")
done
total_start=$(date +%s)
for key in "${keys[@]:-}"; do
    [ -n "$key" ] || continue
    identity=${key%%|*}; map=${key#*|}; name="$identity/$map"
    if [ -n "${skip[$map]:-}" ] || [ -n "${skip[$name]:-}" ]; then
        excluded+=("$name")
        [ "${g_crc[$key]:--}" = "-" ] && { m_status[$key]="unbaked"; m_class[$key]="skip-maps.txt"; }
        continue
    fi
    resolve_container "$key"; rc=$?
    if [ "$rc" = 1 ]; then
        echo "== $name: AMBIGUOUS — $resolved_note:"
        while IFS= read -r c; do [ -n "$c" ] && echo "     $c"; done <<< "${candidates[$key]}"
        m_status[$key]="ambiguous"; m_class[$key]="duplicate-in-identity"
        ambiguous+=("$name")
        continue
    fi
    container=$resolved_container
    published="$output_dir/$identity/$map.bvh8"
    current_src=$(sources_fp "$container")
    if [ "$force" = 0 ] && [ -f "$published" ] && [ "${m_status[$key]:-}" = "ok" ] \
        && [ "${g_src[$key]:-}" = "$current_src" ] && [ "${g_tools[$key]:-}" = "$tools_fp" ] \
        && [ "${g_container[$key]:-}" = "$container" ] \
        && ! kept_too_little "$output_dir/logs/$identity/$map.log" > /dev/null; then
        skipped=$((skipped + 1))
        continue
    fi

    echo "== $name: baking from $container${resolved_note:+ [$resolved_note]}"
    m_container[$key]=$container; m_src[$key]=$current_src; m_tools[$key]=$tools_fp
    stage="$staging/$identity/$map.bvh8"
    log="$output_dir/logs/$identity/$map.log"
    mkdir -p "$(dirname "$stage")" "$(dirname "$log")" "$(dirname "$published")"
    map_start=$(date +%s)
    # Run from the staging area: VRF drops an exceptions.txt into its working directory.
    (cd "$staging" && "$baker" --game "$server_root" --map "$map" --vpk "$container" \
        --vrf "$vrf" --output "$stage" --low-priority) > "$log" 2>&1
    bake_rc=$?
    # The baker's own report (every physics group, its surface property and whether it was
    # kept) is what explains a thin bake; keep it beside the log instead of losing it with
    # the staging area.
    [ -f "${stage%.bvh8}.json" ] && mv -f "${stage%.bvh8}.json" "${log%.log}.report.json"

    class=""
    if [ "$bake_rc" != 0 ]; then
        class=$(classify_failure "$log")
    elif ! info=$("$baker" --inspect-bvh8 "$stage" 2>> "$log"); then
        class="invalid-output"
    else
        baked_map=$(json_field "$info" map); crc=$(json_field "$info" source_crc32)
        triangles=$(json_field "$info" triangles)
        if [ "$baked_map" != "$map" ] || [ -z "$crc" ] || [ "${triangles:-0}" -le 0 ] 2>/dev/null; then
            echo "validation: inspect says map='$baked_map' crc='$crc' triangles='$triangles'" >> "$log"
            class="invalid-output"
        elif kept=$(kept_too_little "$log"); then
            echo "validation: the baker kept ${kept#* } of ${kept% *} triangles, under $MIN_ACCEPTED_PERCENT % — a bake nearly everything is visible through" >> "$log"
            class="filtered-out"
        fi
    fi

    if [ -n "$class" ]; then
        rm -f "$stage"
        probe=""
        if [ "$class" = "missing-physics" ]; then
            probe=$(probe_physics "$container" "$map"); echo "$probe" >> "$log"
            # Physics that exists under another name is a real failure (a renamed map), not
            # a helper scene.
            case $probe in world\ physics\ present*) class="name-mismatch" ;; esac
        fi
        m_status[$key]="failed"; m_class[$key]=$class
        if [ "$class" = "missing-physics" ]; then
            echo "   no world physics in the VPK (helper scene?) — nothing to bake"
            no_physics+=("$name")
        else
            echo "== $name: BAKE FAILED [$class] — full output in $log"
            { grep -E 'Exception|cs2fow_baker:|validation:' "$log" || tail -5 "$log"; } | head -6 | sed 's/^/     /'
            [ -n "$probe" ] && echo "$probe" | sed 's/^/     /'
            failed+=("$name [$class]")
        fi
        if [ "$class" = "filtered-out" ] && [ -f "$published" ] \
            && old_info=$("$baker" --inspect-bvh8 "$published" 2>/dev/null) \
            && [ "$(json_field "$old_info" source_crc32)" = "$crc" ] \
            && [ "$(json_field "$old_info" triangles)" = "$triangles" ]; then
            # The published file is this same near-empty bake, written before the rule existed.
            archived="$output_dir/archive/$identity/$map-$crc.bvh8"
            mkdir -p "$(dirname "$archived")"
            [ -f "$archived" ] || cp -p "$published" "$archived"
            if [ -f "$archived" ]; then
                rm -f "$published"
                g_src[$key]=""; g_crc[$key]=""; g_tools[$key]=""; g_date[$key]=""; g_container[$key]=""
                echo "     the published $name.bvh8 was this same near-empty bake: withdrawn (kept as ${archived#"$output_dir"/})"
            fi
        fi
        [ -f "$published" ] && echo "     the published $name.bvh8 is left as it was"
        [ "$class" = "tool-missing" ] && { write_manifest; die "the VRF CLI disappeared mid-run"; }
        continue
    fi

    elapsed=$(($(date +%s) - map_start))
    echo "   ${elapsed}s, $(du -h "$stage" | cut -f1), $triangles triangles, source crc $crc"
    timings+=("$elapsed $name")
    # Archive first, publish second: the archive copy exists before anything live changes.
    archived="$output_dir/archive/$identity/$map-$crc.bvh8"
    mkdir -p "$(dirname "$archived")"
    if [ ! -f "$archived" ]; then
        cp "$stage" "$archived" || die "could not archive $name"
    elif ! cmp -s "$stage" "$archived"; then
        # Same map source, different triangles: the tools changed what they extract.
        variant="$output_dir/archive/$identity/$map-$crc.t${vrf_sha:0:8}.bvh8"
        echo "   note: differs from the archived bake of the same source (tool change) — kept as $(basename "$variant")"
        [ -f "$variant" ] || cp "$stage" "$variant"
    fi
    mv -f "$stage" "$published" || die "could not publish $name"
    today=$(date -u +%F)
    printf '%s\t%s\t%s\n' "$today" "$map" "$crc" >> "$output_dir/archive/bakes-history.tsv"
    printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$today" "$identity" "$map" "$crc" "$container" "$tools_fp" \
        >> "$output_dir/archive/bakes-history-v2.tsv"
    m_status[$key]="ok"; m_class[$key]="-"
    g_src[$key]=$current_src; g_crc[$key]=$crc; g_tools[$key]=$tools_fp
    g_date[$key]=$today; g_container[$key]=$container
    ok=$((ok + 1))
done

# The manifest is also how the plugin learns which identities a map name has, so every
# identity+map in the index gets a row whether or not it was baked: a variant that failed, was
# never attempted, or is listed in skip-maps.txt still makes its name a shared one. Without
# this, the one variant that did bake would look like the only map of that name.
for key in "${!candidates[@]}"; do
    [ -n "${m_status[$key]:-}" ] && [ "${m_status[$key]}" != "orphan" ] && [ "${m_status[$key]}" != "unlisted" ] && continue
    map=${key#*|}
    if [ -n "${skip[$map]:-}" ] || [ -n "${skip[${key%%|*}/$map]:-}" ]; then
        m_status[$key]="unbaked"; m_class[$key]="skip-maps.txt"
    else
        m_status[$key]="unbaked"; m_class[$key]="not-attempted"
    fi
done
# A row whose identity+map is no longer in the index: if its container file is gone, the map
# left the server ("orphan" — it keeps its files and history, and no longer counts as a
# variant of the name). If the container is still there and merely did not list, the map may
# well still be loadable: it stays a variant ("unlisted"), and nothing is assumed.
for key in "${!m_status[@]}"; do
    [ -n "${candidates[$key]:-}" ] && continue
    container=${g_container[$key]:-${m_container[$key]:--}}
    [ "$container" = "-" ] && container=${m_container[$key]:--}
    if [ "$container" != "-" ] && [ -f "$container" ]; then
        m_status[$key]="unlisted"; m_class[$key]="container-not-listed"
    else
        m_status[$key]="orphan"; m_class[$key]="not-in-cache"
    fi
done
write_manifest
rm -rf "${staging:?}"/*

echo
echo "== done: $ok baked, $skipped skipped, ${#failed[@]} failed, ${#ambiguous[@]} ambiguous, ${#no_physics[@]} without world physics, $(($(date +%s) - total_start))s total"
if [ ${#timings[@]} -gt 0 ]; then
    echo "== slowest first:"
    printf '%s\n' "${timings[@]}" | sort -rn | head -20 | while read -r t m; do printf '   %4ss  %s\n' "$t" "$m"; done
fi
for f in "${failed[@]:-}"; do [ -n "$f" ] && echo "   FAILED: $f"; done
for f in "${ambiguous[@]:-}"; do [ -n "$f" ] && echo "   AMBIGUOUS: $f"; done
for f in "${no_physics[@]:-}"; do [ -n "$f" ] && echo "   NO WORLD PHYSICS: $f"; done
for f in "${excluded[@]:-}"; do [ -n "$f" ] && echo "   NOT BAKED (listed in skip-maps.txt): $f"; done
[ ${#failed[@]} -eq 0 ] && [ ${#ambiguous[@]} -eq 0 ]
