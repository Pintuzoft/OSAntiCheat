# Visibility oracle (CS2FOW BVH8 bakes)

`src/Visibility/` answers the question our wallhack detectors previously had to
approximate through CS2's spotted system: **was there an actual line of sight between
two points, or was it blocked by static map geometry?**

It is a C# port of the `.bvh8` reader and segment raycaster from
[CS2FOW](https://github.com/karola3vax/CS2FOW) (MIT), the open source server-side
anti-wallhack plugin. CS2FOW bakes each map's static collision triangles into an
8-wide BVH; we read the same files and run the same query.

## Why the "static geometry only" limitation works in our favor

The bake knows nothing about doors, breakables, props, or smoke. That means:

- **BLOCKED is trustworthy** — a baked wall really blocks sight. This is the
  incriminating direction: a player tracking an enemy through a BLOCKED sightline had
  no legitimate visual.
- **CLEAR is inconclusive** — the sightline may still have been occluded by a door,
  prop, or smoke. Never treat CLEAR as proof a player *did* see someone.

This is CS2FOW's fail-open design mirrored into detection: their uncertainty shows
players; ours declines to flag.

## Usage

```csharp
var map = Bvh8Format.Load("de_dust2.bvh8");           // throws Bvh8FormatException if invalid
var hit = Bvh8Raycaster.SegmentBlocked(map, eyePos, targetPos);
if (hit.Blocked) { /* no static sightline; hit.PacketIndex identifies the wall */ }

// Consecutive queries against a near-stationary pair: pass the previous blocking
// packet to retest it first and usually skip the full tree descent.
hit = Bvh8Raycaster.SegmentBlocked(map, eyePos, targetPos, hit.PacketIndex);
```

The loader enforces the full upstream validation contract (format version 3, bake
recipe 1, exact offsets, single rooted tree, payload CRC). A bake either loads
completely or throws — there is no partially-valid state.

Query endpoints are *excluded* (open segment): a segment starting exactly on a wall
surface is not blocked by that surface. Use eye/hitbox positions, not wall-adjacent
points.

## CLI

```
tools/VisOracle:
  osac-visoracle info  <bake.bvh8>                      # header + validation
  osac-visoracle ray   <bake.bvh8> x1 y1 z1 x2 y2 z2    # BLOCKED/CLEAR
  osac-visoracle bench <bake.bvh8> [queries]            # throughput check
  osac-visoracle compare <old.bvh8> <new.bvh8> [queries] [--dump diffs.tsv]
                                                        # same triangles? same verdicts?
```

## Getting bakes

Official-map bakes are published in CS2FOW's GitHub releases (`maps-v2` at the time
of writing; SHA256SUMS provided). Custom maps can be baked with CS2FOW's own baker; on a game
server, `tools/bake-maps.sh` does it for every map in the cache (next section).

**Never commit `.bvh8` files** (enforced via `.gitignore`): they are derived from
Valve map data and carry CS2FOW's separate `DATA_NOTICE`, not the MIT license.
Each bake is tied to a specific map version via source CRC; when Valve updates a map,
fetch or bake a matching replacement.

## Baking on the server (`tools/bake-maps.sh`)

The script ships in the release zip and bakes every map in the server's own cache. What it
guarantees, and what the plugin relies on:

**Two pinned tools, verified separately.** The baker is CS2FOW 0.3.1. The Source 2 decompiler
it drives is ValveResourceFormat's CLI, pinned on its own to 21.2 — CS2FOW 0.3.1 bundles VRF
19.2, which cannot read maps compiled with the newer KV3 encoding (`Unknown KVType ... 26
(0x1A)`), and exits 0 after a decode exception, which leaves the baker reporting only "VRF
did not emit a physics GLB". Both archives are SHA256-checked on download and both binaries are hash-checked on every
run. A failed download or a mismatch aborts; the bundled VRF is never a fallback. `--vrf
<path>` / `VRF_CLI` selects another CLI explicitly (one older than the pin is refused unless
`ALLOW_OLD_VRF=1`); `CS2FOW_DIR` selects another unpacked CS2FOW.

**Publication is staged.** A bake is written to `<bakes>/.staging`, checked with
`--inspect-bvh8` (parses, right map name, has triangles), copied to `archive/`, and only then
moved over `<map>.bvh8`. A failed bake leaves the published file exactly as it was. Nothing in
`archive/` is overwritten: a rebake of the same map source that comes out different (a tool
change) is kept beside the original as `<map>-<crc>.t<tool>.bvh8`.

**`manifest.v2.tsv` is the record of what each bake describes.** One row per map: the last
attempt (status, failure class, container, workshop id, tools) and the published bake's
provenance (`good_*`: its source files as `name|size|mtime` for the container and every
multipart segment, its source CRC, the tools, the date). A map is rebaked when its sources or
either tool changed; unchanged maps are skipped.

**The plugin trusts a bake only while that record still matches the disk.** At map load
`MapBakeService` re-stats the recorded source files (`RequireVerifiedBakes`, default true). If
the map changed and no rebake succeeded, or the map has no row, or the name is ambiguous, the
log says `[geo] bake for '<map>' NOT TRUSTED: <why> — geo gate inactive this map` and
`wallhack.track` runs as it does without a bake (spotted-only). A failed rebake of a map that
did *not* change keeps its last valid bake in use. Servers that place bakes by hand have no
manifest: set `RequireVerifiedBakes` to false there and keep the bakes current yourself.

**Map names found in several containers.** The index is sorted, so the choice is the same on
every run. Copies with identical content bake from the first; copies that differ are reported
as `AMBIGUOUS` and nothing is published until `<bakes>/map-sources.tsv` settles it. A line is
`<map><TAB><choice>`: a workshop id, a container path, or the word `workshop` or `game` (the
copy under the Steam workshop tree, or the game's own). The map `*` sets the default for every
name without its own line — `*<TAB>workshop` on a server that runs workshop maps, where the
game's own `de_nuke` sits beside a workshop `de_nuke`. The choice `skip` leaves a name out of the run on purpose (a stub scene that lists as a map)
and names it in every summary. Two servers that run different versions
of one map name need separate bakes directories (`BakesDir`), each with its own file. `--index` prints the whole map → container
table without baking anything.

**Failure classes** (per-map tool output is kept in `<bakes>/logs/<map>.log`):

| class | meaning |
|---|---|
| `unsupported-format` | VRF threw while decoding (e.g. an unknown KV3 type) — a newer VRF is needed |
| `no-physics-glb` | VRF produced nothing and said nothing — with an old VRF this hides a decode error |
| `name-mismatch` | no world physics under this map name, but the container holds physics under another name (renamed map) |
| `missing-physics` | the container holds no world physics at all — a helper/skybox scene; listed apart, not counted as a failure |
| `empty-geometry` / `invalid-geometry` | physics decoded but held no usable triangles |
| `invalid-output` | the baker wrote a file that does not validate, or one for another map name |
| `vrf-error` / `vrf-timeout` / `unreadable-vpk` / `baker-error` | as named |

**Upgrading from the v1 script.** The first run finds no `manifest.v2.tsv` and rebuilds every
map once with the pinned tools (the old manifest says nothing about which tools made a bake).
Until that run has finished, a plugin with `RequireVerifiedBakes` on treats every bake as
unverified. Order: let the new script complete one `--all` run, then load the new plugin — or
load the plugin first and accept spotted-only behaviour until the next bake.

**Rolling back.** The v1 files are untouched: `manifest.tsv` is never written by the new
script and `archive/bakes-history.tsv` keeps its three-column format. Put the previous
`bake-maps.sh` back and it continues from its own manifest; `manifest.v2.tsv`, `logs/`,
`.staging/`, `vrf-cli-21.2/` and `archive/bakes-history-v2.tsv` can stay or be removed. To keep
the new script but return to trusting any bake that is present, set `RequireVerifiedBakes` to
false.

`tests/bake-maps.test.sh` exercises all of the above against stand-in tools (no game data
needed).

## Fidelity and performance

The port is verified against upstream by differential testing: 200 000 random
segments per map on `de_dust2` and `de_mirage` bakes produce bit-identical results
(same verdict, same blocking packet) between CS2FOW's AVX implementation and this
scalar C# port. Deterministic tests live in `tests/Bvh8Tests.cs`.

Measured on `de_dust2` (404k triangles): ~130 ms load+validate, ~1.6 µs per query
single-threaded. Demo analysis needs at most a few thousand queries per round, so
scalar is more than fast enough; the traversal is structured so a `Vector256`
version can be dropped in if live per-tick use ever demands it.

Pinned upstream: format version 3, bake recipe 1, CS2FOW v0.3.1 (2026-07-23). If
CS2FOW bumps the format, port their loader changes deliberately — the strict version
check means new bakes will be rejected, never misread.
