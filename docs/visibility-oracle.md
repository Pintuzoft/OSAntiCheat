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
did not emit a physics GLB". Both archives are SHA256-checked on download and both binaries
are hash-checked on every run. A failed download or a mismatch aborts; the bundled VRF is
never a fallback. `--vrf <path>` / `VRF_CLI` selects another CLI explicitly (one older than
the pin is refused unless `ALLOW_OLD_VRF=1`); `CS2FOW_DIR` selects another unpacked CS2FOW.

**A bake belongs to a map identity, not a map name.** The game ships `de_nuke` and a workshop
item ships another `de_nuke`; two workshop items ship a summer and a winter `de_island` under
one name. Bakes are kept apart by where their source lives:

```
<bakes>/standard/<map>.bvh8                 a VPK outside the Steam workshop tree
<bakes>/workshop/<workshop id>/<map>.bvh8   a VPK under .../workshop/content/<app>/<id>/
<bakes>/archive/<same structure>/<map>-<crc>.bvh8
<bakes>/bake-manifest.tsv
```

One workshop item may hold several maps; each is its own file under that id. The VPK index is
sorted, so the result is the same on every run. `--index` prints the identity → map →
container table and lists every name that exists under more than one identity.

**Publication is staged.** A bake is written to `<bakes>/.staging`, checked with
`--inspect-bvh8` (parses, right map name, has triangles), copied to `archive/`, and only then
moved into place. A failed bake leaves the published file exactly as it was. Nothing in
`archive/` is overwritten: a rebake of the same map source that comes out different (a tool
change) is kept beside the original as `<map>-<crc>.t<tool>.bvh8`.

**`bake-manifest.tsv` is the record of what each bake describes.** One row per identity and
map: the last attempt (status, failure class, container, tools) and the published bake's
provenance (`good_*`: its source files as `name|size|mtime` for the container and every
multipart segment, its source CRC32, the tools, the date) and path. A bake is rebuilt when its
sources or either tool changed; unchanged ones are skipped. `archive/bakes-history-v2.tsv`
is the era index with the same identity (`date, identity, map, crc, container, tools`).

**The plugin first decides which bake is the loaded map.** The engine does not tell plugins
which copy of a map name it loaded: `server_spawn` never reaches them and no ConVar carries
the workshop item (observed live, 2026-12-20). So the plugin reads it off the packages the
server process itself holds open (`/proc/self/fd`, Linux): a workshop map shows as
`.../workshop/content/730/<id>/<id>[_NNN].vpk`, a standard map as `.../csgo/maps/<map>.vpk`.
That is the map that IS loaded, whatever was asked for — the same item id a SourceTV demo
header records as `addons`. The packages are opened during the first seconds of a map, so the
plugin looks from 2 s after map start, once a second, and acts when two readings in a row
agree; until then no bake is loaded. It logs the outcome
(`[geo] map 'de_island' identity: Workshop — workshop item 3113300441 is mounted (2 reading(s))`).
"Standard" is never assumed from finding nothing — it takes the standard package being open
and no workshop item mounted; a workshop item and the standard package open together, or
neither after 20 readings, is `Unknown`. Then:

| the open packages show | the map name exists as | bake used |
|---|---|---|
| a workshop item | …that item, among others | that item's |
| a workshop item | only other identities | none — a standard `de_nuke` is not a substitute for a workshop `de_nuke` |
| the standard package, no item | …`standard`, among others | the standard one |
| the standard package, no item | only workshop identities | none |
| nothing conclusive (`Unknown`) | exactly one identity | that one |
| nothing conclusive (`Unknown`) | several identities | none |

Every identity of a name counts as a variant whether or not it has a bake: the manifest
carries a row for each identity+map in the index, including ones that failed (`failed`), were
never attempted (`unbaked`, `not-attempted`), are listed in `skip-maps.txt` (`unbaked`), or
whose container no longer lists its maps (`unlisted`). A variant that failed to bake therefore
never leaves its sibling looking like the only map of that name. Only an `orphan` — its
container file is gone from the server — stops counting.

"Nothing reported" means not known, never "standard". Several mounted addons are matched
against the map name, not taken in order. Whenever no bake is chosen the log says why —
`[geo] bake for 'de_island' not used: the map name exists as workshop/3113300441,
workshop/3500198546 and the server did not report which workshop item is loaded — geo gate
inactive, wallhack.track silent this map`. Since v0.9.117 a map without a usable bake raises no
`wallhack.track` finding at all (`WallhackRequireBake`, default true); set it false for the
earlier behaviour, where the detector ran ungated on the spotted flags alone.

**Then it checks the bake still describes the disk.** `MapBakeService` re-stats the recorded
source files (`RequireVerifiedBakes`, default true). If the map changed and no rebake
succeeded: `[geo] bake for '<map>' NOT TRUSTED: <why> — geo gate inactive this map`. A failed
rebake of a map that did *not* change keeps its last valid bake in use.

**Recorded demos** carry the identity in their header (`CDemoFileHeader.map_name` /
`.addons`). `DemoMapIdentity` reads it without a demo parser and `tools/Sweep --bakes` uses
it to pick the bake; a demo header with no addon is a standard map.

**Leaving a scene out on purpose.** `<bakes>/skip-maps.txt`, one name per line (`<map>` or
`<identity>/<map>`), for a stub scene that lists as a map and can never bake. Skipped names
are printed in every summary.

**Failure classes** (tool output per bake is kept in `<bakes>/logs/<identity>/<map>.log`):

| class | meaning |
|---|---|
| `unsupported-format` | VRF threw while decoding (e.g. an unknown KV3 type) — a newer VRF is needed |
| `no-physics-glb` | VRF produced nothing and said nothing — with an old VRF this hides a decode error |
| `name-mismatch` | no world physics under this map name, but the container holds physics under another name (renamed map) |
| `missing-physics` | the container holds no world physics at all — a helper/skybox scene; listed apart, not counted as a failure |
| `empty-geometry` / `invalid-geometry` | physics decoded but held no usable triangles |
| `filtered-out` | the baker kept under 2 % of the map's triangles (`raw=`/`accepted=` in the per-bake log; `MIN_ACCEPTED_PERCENT`): a file that validates but blocks almost no sight line. Not published; a published copy of the same bake is withdrawn to `archive/`. Measured on 192 maps: four at 0.06–0.60 % (`de_nuke_night`, `de_nuke_snow`, `de_nuke_halloween`, `object_d17`), the next at 5.2 %, median 92 %. Why the baker drops these maps' geometry is not known |
| `invalid-output` | the baker wrote a file that does not validate, or one for another map name |
| `duplicate-in-identity` (status `ambiguous`) | two containers of one identity hold different maps under the name |
| `vrf-error` / `vrf-timeout` / `unreadable-vpk` / `baker-error` | as named |

### Existing installations

What an installation baked by the previous script has, and what happens to it:

| existing | after the upgrade |
|---|---|
| `<bakes>/<map>.bvh8` (flat) | left in place, never written again, not read by the plugin while `RequireVerifiedBakes` is on |
| `<bakes>/manifest.tsv` | untouched |
| `<bakes>/archive/<map>-<crc>.bvh8` | untouched; new archive files go under `archive/standard/` and `archive/workshop/<id>/` |
| `<bakes>/archive/bakes-history.tsv` | still appended, same three columns (it cannot tell two identities of one name apart — use `bakes-history-v2.tsv` for that) |
| `BakesDir` in the plugin config | unchanged — same directory |
| the bake cron line | unchanged — same arguments |

- The first run of the new script bakes every map once into the new layout (the old
  manifest says neither which tools made a bake nor which identity it is). Expect minutes.
- Until that run has finished, a plugin with `RequireVerifiedBakes` on has nothing it can
  verify and the geo gate is inactive. Order: let the new script finish one `--all` run, then
  load the new plugin — or load the plugin first and accept a silent `wallhack.track` until the next bake.
- Bakes placed by hand as flat `<map>.bvh8` files, with no manifest: set `RequireVerifiedBakes`
  to false and the plugin keeps loading them exactly as before.
- The flat files are stale from the upgrade on. Delete them once the new layout is in use and
  no rollback is planned; nothing does it automatically.

**Rolling back.** Put the previous `bake-maps.sh` and plugin back: the old script continues
from its own `manifest.tsv` and rewrites the flat files whose maps changed in the meantime.
`standard/`, `workshop/`, `bake-manifest.tsv`, `logs/`, `.staging/`, `vrf-cli-21.2/` and
`archive/bakes-history-v2.tsv` can stay or be removed.

`tests/bake-maps.test.sh` exercises the script against stand-in tools (no game data needed).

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
