#!/usr/bin/env bash
# Bakes CS2FOW .bvh8 visibility files from the game server's own map data — the only
# reliable source for workshop maps (some, like de_nache, are delisted from Workshop).
# Run ON the game server (linux x86-64 with AVX).
#
# usage: bake-maps.sh <server-root> <output-dir> <map>... [options]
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
# MAP IDENTITY. Workshop maps are not <map>.vpk files: each workshop item is a numeric
# container VPK holding maps/<map>.vpk nested inside. Every VPK under the server root is
# indexed (sorted, so the result is the same every run). A map name found in more than one
# container is baked only when the copies hold the same world physics or when
# <output-dir>/map-sources.tsv settles it; otherwise it is reported as "ambiguous" and
# nothing is published for it. Lines in that file are <map><TAB><choice>, where the choice
# is a workshop id, a container path, or the word "workshop" or "game" (the copy under the
# Steam workshop tree, or the game's own). A line for the map "*" is the default for every
# name without its own line — "*<TAB>workshop" on a server that runs workshop maps.
# The choice "skip" leaves a map out of the run on purpose (a stub scene that lists as a map);
# it is named in the summary every run.
#
# INCREMENTAL. <output-dir>/manifest.v2.tsv records, per map, the source files the published
# bake was built from (container plus every multipart segment: name|size|mtime) and the
# fingerprint of both tools. A map is rebaked when its sources or either tool changed. The
# plugin reads the same file to decide whether a bake still describes the map on disk.
#
# PUBLICATION. A bake is written to <output-dir>/.staging, validated with --inspect-bvh8, and
# only then moved over <map>.bvh8. A failed bake never touches the published file. Every new
# bake is also copied to <output-dir>/archive/<map>-<crc>.bvh8 and appended to the era
# indexes there (bakes-history.tsv, unchanged format; bakes-history-v2.tsv adds identity).
# Nothing in archive/ is ever overwritten or deleted. Per-map tool output: <output-dir>/logs/.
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

MANIFEST_HEADER="#osac-bake-manifest v2"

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
echo "== indexing VPKs under $server_root"
declare -A candidates
unreadable=0
while IFS= read -r vpk_file; do
    if listing=$("$baker" --list-maps --vpk "$vpk_file" 2>/dev/null); then
        while IFS= read -r found; do
            [ -n "$found" ] && candidates[$found]+="$vpk_file"$'\n'
        done <<< "$listing"
    else
        unreadable=$((unreadable + 1))
    fi
done < <(find "$server_root" -name "*.vpk" ! -name "*_[0-9][0-9][0-9].vpk" 2>/dev/null | sort)
echo "   ${#candidates[@]} maps found in cache ($unreadable VPKs without a readable map directory)"

# Workshop item id from the container path (.../workshop/content/730/<id>/...), or "-".
workshop_id_of() {
    local id
    id=$(echo "$1" | sed -n 's#.*/content/730/\([0-9][0-9]*\)/.*#\1#p')
    if [ -z "$id" ]; then
        id=$(basename "$1" .vpk); id=${id%_dir}
        case $id in ''|*[!0-9]*) id="-" ;; esac
    fi
    echo "$id"
}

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
# extracted and read the same way — a nested copy and a loose copy of the same map compare
# equal. Empty when it cannot be read (then nothing is assumed equal).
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

declare -A pin
pin_default=""
[ -f "$output_dir/map-sources.tsv" ] && while IFS=$'\t' read -r m p _; do
    case $m in ''|\#*) continue ;; esac
    if [ "$m" = "*" ]; then pin_default=$p; else pin[$m]=$p; fi
done < "$output_dir/map-sources.tsv"

# "workshop" for a container under the Steam workshop content tree, "game" for anything else.
kind_of() { case $1 in */workshop/content/*) echo workshop ;; *) echo game ;; esac; }

# Sets resolved_container / resolved_note for a map; returns 1 when the name is ambiguous.
resolve_container() {
    local map=$1 list=() c first_id id
    while IFS= read -r c; do [ -n "$c" ] && list+=("$c"); done <<< "${candidates[$map]:-}"
    resolved_container=""; resolved_note=""
    [ ${#list[@]} -gt 0 ] || return 2
    if [ ${#list[@]} -eq 1 ]; then resolved_container=${list[0]}; return 0; fi
    local want=${pin[$map]:-$pin_default}
    if [ "$want" = workshop ] || [ "$want" = game ]; then
        # A kind, not a container: keep the copies of that kind and carry on with those.
        local kept=()
        for c in "${list[@]}"; do [ "$(kind_of "$c")" = "$want" ] && kept+=("$c"); done
        if [ ${#kept[@]} -eq 1 ]; then
            resolved_container=${kept[0]}; resolved_note="the $want copy, by map-sources.tsv (${#list[@]} containers)"
            return 0
        fi
        if [ ${#kept[@]} -eq 0 ]; then
            resolved_note="map-sources.tsv asks for the $want copy and none of ${#list[@]} containers is one"
            return 1
        fi
        list=("${kept[@]}")
    elif [ -n "$want" ]; then
        for c in "${list[@]}"; do
            if [ "$c" = "$want" ] || [ "$(workshop_id_of "$c")" = "$want" ]; then
                resolved_container=$c; resolved_note="pinned by map-sources.tsv (${#list[@]} containers)"
                return 0
            fi
        done
        resolved_note="pin '$want' matches none of ${#list[@]} containers"
        return 1
    fi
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
    resolved_note="${#list[@]} containers with different content"
    return 1
}

if [ "$index_only" = 1 ]; then
    for map in $(printf '%s\n' "${!candidates[@]}" | sort); do
        resolve_container "$map"; rc=$?
        n=$(printf '%s' "${candidates[$map]}" | grep -c .)
        while IFS= read -r c; do
            [ -n "$c" ] || continue
            mark=" "; [ "$c" = "$resolved_container" ] && mark="*"
            [ "$rc" = 1 ] && mark="?"
            printf '%s %s\tworkshop=%s\t%s\n' "$mark" "$map" "$(workshop_id_of "$c")" "$c"
        done <<< "${candidates[$map]}"
        [ "$n" -gt 1 ] && echo "    ^ $map: $resolved_note"
    done
    exit 0
fi

if [ "$bake_all" = 1 ]; then
    # Skip 3D-skybox sub-maps and editor/prefab scenes by name, as before. Anything that
    # slips through and has no world physics is reported in its own section below, from the
    # baker's own "VPK entry not found" — evidence, not a name guess.
    maps=()
    while IFS= read -r m; do maps+=("$m"); done < <(printf '%s\n' "${!candidates[@]}" \
        | grep -viE 'skybox|3d_?sky|_sky$|^sky/|^ui/|^prefabs/|/prefabs/|^editor/|^lobby_|^glass_test$|^dynamic$' | sort)
    echo "== --all: ${#maps[@]} maps to consider"
fi
[ ${#maps[@]} -gt 0 ] || die "no maps given (name them, or pass --all)"

staging="$output_dir/.staging"
mkdir -p "$output_dir/archive" "$output_dir/logs" "$staging" || die "cannot create output folders"
# One run at a time: two overlapping runs would race on the manifest and the staging area.
exec 9> "$output_dir/.bake.lock"
flock -n 9 || die "another bake-maps run holds $output_dir/.bake.lock"
rm -rf "${staging:?}"/*

# ---- manifest ----------------------------------------------------------------------------
# One row per map. "good_*" describes the bake currently published as <map>.bvh8; the other
# columns describe the last attempt. A failed attempt never rewrites the good_* columns.
manifest="$output_dir/manifest.v2.tsv"
declare -A m_status m_class m_container m_workshop m_src m_tools g_src g_crc g_tools g_date g_container
if [ -f "$manifest" ]; then
    while IFS=$'\t' read -r map st cl co ws sr tl gs gc gt gd gco; do
        case $map in ''|\#*) continue ;; esac
        m_status[$map]=$st; m_class[$map]=$cl; m_container[$map]=$co; m_workshop[$map]=$ws
        m_src[$map]=$sr; m_tools[$map]=$tl
        g_src[$map]=$gs; g_crc[$map]=$gc; g_tools[$map]=$gt; g_date[$map]=$gd; g_container[$map]=$gco
    done < "$manifest"
elif [ -f "$output_dir/manifest.tsv" ]; then
    echo "== no manifest.v2.tsv yet: existing bakes were made by unknown tools and are rebuilt once"
fi

write_manifest() {
    {
        echo "$MANIFEST_HEADER"
        printf '#map\tstatus\tclass\tcontainer\tworkshop_id\tattempt_sources\tattempt_tools\tgood_sources\tgood_crc32\tgood_tools\tgood_date\tgood_container\n'
        for map in "${!m_status[@]}"; do
            printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$map" \
                "${m_status[$map]}" "${m_class[$map]:--}" "${m_container[$map]:--}" "${m_workshop[$map]:--}" \
                "${m_src[$map]:--}" "${m_tools[$map]:--}" "${g_src[$map]:--}" "${g_crc[$map]:--}" \
                "${g_tools[$map]:--}" "${g_date[$map]:--}" "${g_container[$map]:--}"
        done | sort
    } > "$manifest.tmp" && mv -f "$manifest.tmp" "$manifest"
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
total_start=$(date +%s)
for map in "${maps[@]}"; do
    if [ "${pin[$map]:-}" = skip ]; then
        excluded+=("$map")
        continue
    fi
    resolve_container "$map"; rc=$?
    if [ "$rc" = 2 ]; then
        echo "== $map: NOT FOUND in any VPK under $server_root"
        failed+=("$map (not in cache)")
        continue
    fi
    if [ "$rc" = 1 ]; then
        echo "== $map: AMBIGUOUS — $resolved_note; pin one in $output_dir/map-sources.tsv:"
        while IFS= read -r c; do
            [ -n "$c" ] && echo "     workshop=$(workshop_id_of "$c")  $c"
        done <<< "${candidates[$map]}"
        m_status[$map]="ambiguous"; m_class[$map]="duplicate-name"
        ambiguous+=("$map")
        continue
    fi
    container=$resolved_container
    current_src=$(sources_fp "$container")
    if [ "$force" = 0 ] && [ -f "$output_dir/$map.bvh8" ] && [ "${m_status[$map]:-}" = "ok" ] \
        && [ "${g_src[$map]:-}" = "$current_src" ] && [ "${g_tools[$map]:-}" = "$tools_fp" ] \
        && [ "${g_container[$map]:-}" = "$container" ]; then
        skipped=$((skipped + 1))
        continue
    fi

    echo "== $map: baking from $container${resolved_note:+ [$resolved_note]}"
    m_container[$map]=$container; m_workshop[$map]=$(workshop_id_of "$container")
    m_src[$map]=$current_src; m_tools[$map]=$tools_fp
    stage="$staging/$map.bvh8"
    log="$output_dir/logs/$map.log"
    mkdir -p "$(dirname "$stage")" "$(dirname "$log")" "$(dirname "$output_dir/$map.bvh8")"
    map_start=$(date +%s)
    # Run from the staging area: VRF drops an exceptions.txt into its working directory.
    (cd "$staging" && "$baker" --game "$server_root" --map "$map" --vpk "$container" \
        --vrf "$vrf" --output "$stage" --low-priority) > "$log" 2>&1
    bake_rc=$?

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
        fi
    fi

    if [ -n "$class" ]; then
        rm -f "$stage"
        m_status[$map]="failed"; m_class[$map]=$class
        probe=""
        if [ "$class" = "missing-physics" ]; then
            probe=$(probe_physics "$container" "$map"); echo "$probe" >> "$log"
            # Physics that exists under another name is a real failure (a renamed map), not
            # a helper scene.
            case $probe in world\ physics\ present*) class="name-mismatch" ;; esac
        fi
        m_class[$map]=$class
        if [ "$class" = "missing-physics" ]; then
            echo "   no world physics in the VPK (helper scene?) — nothing to bake"
            no_physics+=("$map")
        else
            echo "== $map: BAKE FAILED [$class] — full output in $log"
            { grep -E 'Exception|cs2fow_baker:|validation:' "$log" || tail -5 "$log"; } | head -6 | sed 's/^/     /'
            [ -n "$probe" ] && echo "$probe" | sed 's/^/     /'
            failed+=("$map [$class]")
        fi
        [ -f "$output_dir/$map.bvh8" ] && echo "     the published $map.bvh8 is left as it was"
        [ "$class" = "tool-missing" ] && { write_manifest; die "the VRF CLI disappeared mid-run"; }
        continue
    fi

    elapsed=$(($(date +%s) - map_start))
    echo "   ${elapsed}s, $(du -h "$stage" | cut -f1), $triangles triangles, source crc $crc"
    timings+=("$elapsed $map")
    # Archive first, publish second: the archive copy exists before anything live changes.
    archived="$output_dir/archive/$map-$crc.bvh8"
    mkdir -p "$(dirname "$archived")"
    if [ ! -f "$archived" ]; then
        cp "$stage" "$archived" || die "could not archive $map"
    elif ! cmp -s "$stage" "$archived"; then
        # Same map source, different triangles: the tools changed what they extract.
        variant="$output_dir/archive/$map-$crc.t${vrf_sha:0:8}.bvh8"
        echo "   note: differs from the archived bake of the same source (tool change) — kept as $(basename "$variant")"
        [ -f "$variant" ] || cp "$stage" "$variant"
    fi
    mv -f "$stage" "$output_dir/$map.bvh8" || die "could not publish $map"
    today=$(date -u +%F)
    printf '%s\t%s\t%s\n' "$today" "$map" "$crc" >> "$output_dir/archive/bakes-history.tsv"
    printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$today" "$map" "$crc" "${m_workshop[$map]}" "$container" "$tools_fp" \
        >> "$output_dir/archive/bakes-history-v2.tsv"
    m_status[$map]="ok"; m_class[$map]="-"
    g_src[$map]=$current_src; g_crc[$map]=$crc; g_tools[$map]=$tools_fp
    g_date[$map]=$today; g_container[$map]=$container
    ok=$((ok + 1))
done

# A full run knows the whole cache: a map that is no longer in it keeps its files and its
# history but is marked, so nothing treats its bake as describing a map on disk.
if [ "$bake_all" = 1 ]; then
    for map in "${!m_status[@]}"; do
        [ -n "${candidates[$map]:-}" ] || { m_status[$map]="orphan"; m_class[$map]="not-in-cache"; }
    done
fi
write_manifest
rm -rf "${staging:?}"/*

echo
echo "== done: $ok baked, $skipped skipped, ${#failed[@]} failed, ${#ambiguous[@]} ambiguous, ${#no_physics[@]} without world physics, $(($(date +%s) - total_start))s total"
if [ ${#timings[@]} -gt 0 ]; then
    echo "== slowest first:"
    printf '%s\n' "${timings[@]}" | sort -rn | head -20 | while read -r t m; do printf '   %4ss  %s\n' "$t" "$m"; done
fi
for f in "${failed[@]:-}"; do [ -n "$f" ] && echo "   FAILED: $f"; done
for f in "${ambiguous[@]:-}"; do [ -n "$f" ] && echo "   AMBIGUOUS: $f (pin a container in map-sources.tsv)"; done
for f in "${no_physics[@]:-}"; do [ -n "$f" ] && echo "   NO WORLD PHYSICS: $f"; done
for f in "${excluded[@]:-}"; do [ -n "$f" ] && echo "   NOT BAKED (skip in map-sources.tsv): $f"; done
[ ${#failed[@]} -eq 0 ] && [ ${#ambiguous[@]} -eq 0 ]
