using System.IO.Compression;
using System.Numerics;
using DemoFile;
using DemoFile.Game.Cs;
using OSAntiCheat.Detection.Detectors;
using OSAntiCheat.Model;
using OSAntiCheat.Visibility;

// Parameter sweep against a demo containing a KNOWN cheater plus legit players in the same
// match — the controlled experiment. Parses the demo once into a trace of per-poll observations,
// then replays that trace through wallhack.track under thousands of parameter combinations.
//
// Metric is signals per alive-minute, not total score: score accumulates, so a 20-minute player
// out-scores a 2-minute player regardless of behaviour. Rate removes that confound.
//
// The question it answers: does ANY configuration make the cheater stand out from the controls?
// If none does, the approach doesn't work and no amount of tuning will save it.
//
// usage: osac-sweep <demo.dem>:<cheaterSteamId> [more...]
//
// Pass several demo:cheater pairs. A config that happens to rank ONE cheater first is chance;
// one that ranks EVERY cheater first, each against their own match's legit players, is evidence.

if (args.Length < 1)
{
    Console.Error.WriteLine("usage: osac-sweep <demo.dem>:<cheaterSteamId> [more...]");
    return 1;
}

// --eval bc,ff,br,ts,at  => don't sweep; run ONE config over every demo and print every
// player-session ranked, cheaters marked. This is the population view: ranking first inside
// your own match means nothing if legit players elsewhere score higher.
//
// --bakes <dir>  => load CS2FOW .bvh8 bakes (standard/ and workshop/<id>/ folders, or flat
// <map>.bvh8; map name and workshop item are read from the demo header) and trace, per observation, whether EVERY sampled point on the enemy body was
// occluded by static geometry. --eval then reports each session twice: the spotted-only
// baseline and a geometry-gated variant where only provably-occluded targets count.
// Demos without a bake run baseline-only and are excluded from the geo arm.
Combo? evalCombo = null;
string? bakesDir = null;
string? geoDumpPath = null;
string? traceDumpPath = null;
float[] minMoves = [];
var inputs = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--eval" && i + 1 < args.Length)
    {
        var p = args[++i].Split(',').Select(s => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        evalCombo = new Combo(p[0], p[1], p[2], p[3], p[4]);
        continue;
    }
    // --minmove 0,50,100  => in eval mode, additionally report the GEO+TEAM arm under each
    // WallhackMinEnemyMoveUnits value. Measures the fix for the observer-motion artifact
    // (stationary enemy + moving observer generates the bearing sweep, TODO 2026-07-29).
    if (args[i] == "--minmove" && i + 1 < args.Length)
    {
        minMoves = args[++i].Split(',').Select(s => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        continue;
    }
    if (args[i] == "--bakes" && i + 1 < args.Length)
    {
        bakesDir = args[++i];
        continue;
    }
    if (args[i] == "--geo-dump" && i + 1 < args.Length)
    {
        geoDumpPath = args[++i];
        continue;
    }
    // --trace-dump <path>  => write EVERY parsed observation (one row per player per 50 ms poll,
    // candidate or not) as TSV, so a gaze/dwell analysis can be run outside the detector's own
    // gates — what did the crosshair do around unspotted enemies at ANY cone up to 25°?
    if (args[i] == "--trace-dump" && i + 1 < args.Length)
    {
        traceDumpPath = args[++i];
        continue;
    }
    inputs.Add(args[i]);
}

var cases = new List<Case>();
foreach (var arg in inputs)
{
    // "demo.dem:steamid" = known cheater present; "demo.dem" = assumed-clean demo.
    int sep = arg.LastIndexOf(':');
    if (sep > 1 && ulong.TryParse(arg[(sep + 1)..], out var cid))
        cases.Add(await LoadCase(arg[..sep], cid, bakesDir));
    else
        cases.Add(await LoadCase(arg, 0, bakesDir));
}

if (traceDumpPath is not null)
{
    using var td = new StreamWriter(traceDumpPath);
    td.WriteLine("demo\tplayer\tsteamid\tslot\ttime\tenemyId\taimErr\tviewYaw\tbearingYaw\tgeoBlocked\tteamUnspotted\tenemySpeed\teyeX\teyeY\teyeZ\tenemyX\tenemyY\tenemyZ");
    foreach (var k in cases)
        foreach (var (slot, obs) in k.BySlot)
        {
            string name = k.Names.GetValueOrDefault(slot, "?");
            ulong sid = k.SteamIds.GetValueOrDefault(slot);
            foreach (var o in obs)
                td.WriteLine($"{Path.GetFileName(k.Demo)}\t{name}\t{sid}\t{slot}\t{o.Time:F2}\t{o.EnemyId}\t{o.AimErr:F2}\t{o.ViewYaw:F1}\t{o.BearingYaw:F1}\t" +
                             $"{(o.GeoBlocked ? 1 : 0)}\t{(o.TeamUnspotted ? 1 : 0)}\t{o.EnemySpeed:F0}\t{o.Eye.X:F0}\t{o.Eye.Y:F0}\t{o.Eye.Z:F0}\t{o.EnemyPos.X:F0}\t{o.EnemyPos.Y:F0}\t{o.EnemyPos.Z:F0}");
        }
    Console.WriteLine($"  trace dumped to {traceDumpPath}");
}

if (evalCombo is { } ec)
{
    Console.WriteLine($"\n=== Every player-session under config " +
                      $"bearing={ec.BearingChange:F0} follow={ec.FollowFraction:F1} rate={ec.BearingRate:F0} " +
                      $"track={ec.TrackSeconds:F1} aim={ec.AimThreshold:F0}" +
                      (bakesDir is not null ? " — A/B: baseline vs geometry-gated" : "") + " ===\n");

    // Runs one session's trace through the detector under one gating arm. geoGated requires
    // the candidate provably occluded by static geometry; teamGated additionally requires
    // the enemy unspotted by the observer's ENTIRE team (no radar dot to follow). Signal
    // observations are collected for the optional --geo-dump.
    // Quiet = below footstep speed: the enemy emits no sound cue while tracked.
    const float QuietSpeed = 120f;
    static int CountSignals(int slot, Obs[] obs, Combo c, bool geoGated, bool teamGated,
        bool quietGated = false, List<Obs>? signalObs = null, float minMove = 0f)
    {
        var det = new WallhackDetector(c.TrackSeconds, minMove, c.BearingChange, c.FollowFraction, c.BearingRate);
        int signals = 0;
        foreach (var o in obs)
        {
            WallhackDetector.WallTarget? t =
                (o.EnemyId >= 0 && o.AimErr <= c.AimThreshold
                 && (!geoGated || o.GeoBlocked) && (!teamGated || o.TeamUnspotted)
                 && (!quietGated || o.EnemySpeed <= QuietSpeed))
                    ? new WallhackDetector.WallTarget(o.EnemyId, o.EnemyPos, o.AimErr, o.ViewYaw, o.BearingYaw)
                    : null;
            if (det.Observe(slot, o.Time, t) is not null)
            {
                signals++;
                signalObs?.Add(o);
            }
        }
        return signals;
    }

    using var geoDump = geoDumpPath is not null ? new StreamWriter(geoDumpPath) : null;
    geoDump?.WriteLine("demo\tplayer\tsteamid\ttime\teyeX\teyeY\teyeZ\tenemyX\tenemyY\tenemyZ\taimErr\tteamUnspotted\tenemySpeed");

    var all = new List<(string name, ulong sid, float rate, float geoRate, float teamRate, float quietRate,
                        bool hasBake, float minutes, int signals, int geoSignals, int teamSignals,
                        int quietSignals, bool cheater, string demo)>();
    foreach (var k in cases)
        foreach (var (slot, obs) in k.BySlot)
        {
            float minutes = k.AlivePolls.GetValueOrDefault(slot) * 0.05f / 60f;
            if (minutes < 0.5f) continue; // sub-30s cameos: rate is meaningless
            string name = k.Names.GetValueOrDefault(slot, "?");
            int signals = CountSignals(slot, obs, ec, geoGated: false, teamGated: false);
            var geoObs = geoDump is not null ? new List<Obs>() : null;
            int geoSignals = k.HasBake ? CountSignals(slot, obs, ec, geoGated: true, teamGated: false, signalObs: geoObs) : 0;
            int teamSignals = k.HasBake ? CountSignals(slot, obs, ec, geoGated: true, teamGated: true) : 0;
            int quietSignals = k.HasBake ? CountSignals(slot, obs, ec, geoGated: true, teamGated: true, quietGated: true) : 0;
            if (geoObs is not null)
                foreach (var o in geoObs)
                    geoDump!.WriteLine($"{Path.GetFileName(k.Demo)}\t{name}\t{k.SteamIds.GetValueOrDefault(slot)}\t{o.Time:F1}\t" +
                        $"{o.Eye.X:F0}\t{o.Eye.Y:F0}\t{o.Eye.Z:F0}\t{o.EnemyPos.X:F0}\t{o.EnemyPos.Y:F0}\t{o.EnemyPos.Z:F0}\t" +
                        $"{o.AimErr:F1}\t{o.TeamUnspotted}\t{o.EnemySpeed:F0}");
            all.Add((name, k.SteamIds.GetValueOrDefault(slot),
                     signals / minutes, geoSignals / minutes, teamSignals / minutes, quietSignals / minutes,
                     k.HasBake, minutes, signals, geoSignals, teamSignals, quietSignals,
                     slot == k.CheaterSlot, Path.GetFileName(k.Demo)));
        }

    Console.WriteLine("  base/min   geo/min  team/min quiet/min  sig  geo  team quiet  min   player                    demo                       flag");
    foreach (var r in all.OrderByDescending(r => r.hasBake ? r.geoRate : r.rate).ThenByDescending(r => r.rate))
        Console.WriteLine($"  {r.rate,8:F2}  {(r.hasBake ? r.geoRate.ToString("F2") : "-"),8}  {(r.hasBake ? r.teamRate.ToString("F2") : "-"),8}  {(r.hasBake ? r.quietRate.ToString("F2") : "-"),8}  " +
                          $"{r.signals,3}  {(r.hasBake ? r.geoSignals.ToString() : "-"),3}  {(r.hasBake ? r.teamSignals.ToString() : "-"),4}  {(r.hasBake ? r.quietSignals.ToString() : "-"),5}  {r.minutes,4:F1}  " +
                          $"{r.name,-24}  {r.demo,-26} {(r.cheater ? "<<< BANNED CHEATER" : "")}");

    foreach (var (label, mode) in new[]
        { ("BASELINE (spotted only)", 0), ("GEO-GATED (+ occluded)", 1),
          ("GEO+TEAM (+ team-unspotted)", 2), ("GEO+TEAM+QUIET (+ silent enemy)", 3) })
    {
        var pool = mode > 0 ? all.Where(r => r.hasBake).ToList() : all;
        var cheats = pool.Where(r => r.cheater).ToList();
        var legits = pool.Where(r => !r.cheater).ToList();
        if (cheats.Count == 0 || legits.Count == 0) continue;
        float Rate((string name, ulong sid, float rate, float geoRate, float teamRate, float quietRate,
                    bool hasBake, float minutes, int signals, int geoSignals, int teamSignals,
                    int quietSignals, bool cheater, string demo) r)
            => mode switch { 0 => r.rate, 1 => r.geoRate, 2 => r.teamRate, _ => r.quietRate };
        int above = legits.Count(l => Rate(l) >= cheats.Min(Rate));
        int noisy = legits.Count(l => Rate(l) > 0f);
        Console.WriteLine($"\n  [{label}] " + (mode > 0 ? $"({pool.Count} sessions with bake) " : "") +
                          $"legit >= lowest cheater: {above} / {legits.Count}; legit sessions with any signal: {noisy}");
        Console.WriteLine($"    cheaters: {string.Join(", ", cheats.OrderByDescending(Rate).Select(c => $"{c.name}={Rate(c):F2}"))}");
        Console.WriteLine($"    legit max/median: {legits.Max(Rate):F2} / {Rate(legits.OrderBy(Rate).ElementAt(legits.Count / 2)):F2}");
    }

    // Min-enemy-move axis: rerun the live gate arm (GEO+TEAM) under each candidate value of
    // WallhackMinEnemyMoveUnits. What we want to see: legit noise (observer-motion artifact)
    // drops while the cheaters' rates hold — the value where legit stops improving is the gate.
    if (minMoves.Length > 0)
    {
        Console.WriteLine("\n=== GEO+TEAM arm under WallhackMinEnemyMoveUnits sweep ===");
        Console.WriteLine("  minMove  legit-sessions-w-signal  legit-max/min  legit-signals  cheaters");
        foreach (float mm in minMoves)
        {
            var rows = new List<(float rate, int signals, bool cheater, string name)>();
            foreach (var k in cases)
            {
                if (!k.HasBake) continue;
                foreach (var (slot, obs) in k.BySlot)
                {
                    float minutes = k.AlivePolls.GetValueOrDefault(slot) * 0.05f / 60f;
                    if (minutes < 0.5f) continue;
                    int n = CountSignals(slot, obs, ec, geoGated: true, teamGated: true, minMove: mm);
                    rows.Add((n / minutes, n, slot == k.CheaterSlot, k.Names.GetValueOrDefault(slot, "?")));
                }
            }
            var legit = rows.Where(r => !r.cheater).ToList();
            var cheat = rows.Where(r => r.cheater).ToList();
            Console.WriteLine($"  {mm,7:F0}  {legit.Count(r => r.signals > 0),23}  {legit.Max(r => r.rate),13:F2}  " +
                              $"{legit.Sum(r => r.signals),13}  " +
                              string.Join(", ", cheat.OrderByDescending(r => r.rate).Select(r => $"{r.name}={r.rate:F2} ({r.signals})")));
        }
    }
    return 0;
}

cases = cases.Where(c => c.CheaterSlot >= 0).ToList();
if (cases.Count == 0) { Console.Error.WriteLine("no cheater cases to sweep"); return 1; }

// ---- 2. sweep every config across every case ----
float[] bearingChanges = { 5f, 10f, 15f, 20f, 30f };
float[] followFractions = { 0.3f, 0.4f, 0.5f, 0.6f, 0.7f };
float[] bearingRates = { 0f, 5f, 10f, 15f };
float[] trackSeconds = { 0.2f, 0.4f, 0.6f, 1.0f };
float[] aimThresholds = { 3f, 5f, 8f, 12f };

var combos = new List<Combo>();
foreach (float bc in bearingChanges)
foreach (float ff in followFractions)
foreach (float br in bearingRates)
foreach (float ts in trackSeconds)
foreach (float at in aimThresholds)
    combos.Add(new Combo(bc, ff, br, ts, at));

Console.WriteLine($"Sweeping {combos.Count:N0} configs across {cases.Count} case(s)...\n");

var scored = new List<MultiResult>();
foreach (var c in combos)
{
    var ranks = new List<int>();
    var margins = new List<float>();
    bool anySignal = false;

    foreach (var kase in cases)
    {
        var (rank, cheatRate, maxControl) = Evaluate(kase, c);
        ranks.Add(rank);
        margins.Add(cheatRate / MathF.Max(maxControl, 0.0001f));
        if (cheatRate > 0f) anySignal = true;
    }

    scored.Add(new MultiResult(c, ranks.ToArray(), margins.ToArray(), anySignal));
}

var allFirst = scored.Where(r => r.Ranks.All(x => x == 1) && r.AnySignal).ToList();

Console.WriteLine($"Configs ranking the cheater #1 in EVERY case: {allFirst.Count} / {scored.Count}\n");
if (allFirst.Count > 0)
{
    Console.WriteLine("  bearing follow rate track aim | ranks        worst-margin");
    foreach (var r in allFirst.OrderByDescending(r => r.Margins.Min()).Take(15))
        Console.WriteLine($"  {r.C.BearingChange,7:F0} {r.C.FollowFraction,6:F1} {r.C.BearingRate,4:F0} {r.C.TrackSeconds,5:F1} {r.C.AimThreshold,3:F0} | " +
                          $"{string.Join(",", r.Ranks),-12} {r.Margins.Min(),8:F2}x");
}
else
{
    Console.WriteLine("NO config ranks every cheater first. Best by average rank:");
    Console.WriteLine("  bearing follow rate track aim | ranks        avg");
    foreach (var r in scored.Where(r => r.AnySignal).OrderBy(r => r.Ranks.Average()).Take(15))
        Console.WriteLine($"  {r.C.BearingChange,7:F0} {r.C.FollowFraction,6:F1} {r.C.BearingRate,4:F0} {r.C.TrackSeconds,5:F1} {r.C.AimThreshold,3:F0} | " +
                          $"{string.Join(",", r.Ranks),-12} {r.Ranks.Average(),5:F1}");
}

Console.WriteLine($"\nPer-case cheater playtime (tiny samples = noisy rates):");
foreach (var k in cases)
    Console.WriteLine($"  {k.CheaterName,-22} {k.AlivePolls.GetValueOrDefault(k.CheaterSlot) * 0.05f / 60f,5:F1} alive-min in {Path.GetFileName(k.Demo)}");

return 0;

static (int rank, float cheatRate, float maxControl) Evaluate(Case k, Combo c)
{
    var rates = new Dictionary<int, float>();
    foreach (var (slot, obs) in k.BySlot)
    {
        var det = new WallhackDetector(c.TrackSeconds, 0f, c.BearingChange, c.FollowFraction, c.BearingRate);
        int signals = 0;
        foreach (var o in obs)
        {
            WallhackDetector.WallTarget? t = (o.EnemyId >= 0 && o.AimErr <= c.AimThreshold)
                ? new WallhackDetector.WallTarget(o.EnemyId, o.EnemyPos, o.AimErr, o.ViewYaw, o.BearingYaw)
                : null;
            if (det.Observe(slot, o.Time, t) is not null) signals++;
        }
        float minutes = k.AlivePolls.GetValueOrDefault(slot) * 0.05f / 60f;
        rates[slot] = minutes > 0.5f ? signals / minutes : 0f;
    }

    float cheat = rates.GetValueOrDefault(k.CheaterSlot);
    var controls = rates.Where(kv => kv.Key != k.CheaterSlot).Select(kv => kv.Value).ToList();
    float maxControl = controls.Count > 0 ? controls.Max() : 0f;
    int rank = 1 + controls.Count(x => x > cheat);
    return (rank, cheat, maxControl);
}

static async Task<Case> LoadCase(string demoPath, ulong cheaterId, string? bakesDir)
{
    Console.WriteLine($"Parsing {Path.GetFileName(demoPath)} once into a trace...");

    // Which map this is comes from the demo's own header — map name plus the workshop item it
    // was played from — not from the file name: two workshop items can share a map name.
    Bvh8Map? bake = null;
    if (bakesDir is not null)
    {
        var parts = Path.GetFileName(demoPath).Split('-', 3);
        var identity = DemoMapIdentity.TryRead(demoPath);
        var mapName = identity?.MapName ?? (parts.Length == 3
            ? parts[2].Replace(".dem.gz", "").Replace(".dem", "")
            : "?");
        var bakePath = BakeManifest.FindForDemo(bakesDir, mapName, identity?.WorkshopIds ?? [], out string note);
        if (bakePath is not null)
        {
            bake = Bvh8Format.Load(bakePath);
            Console.WriteLine($"  bake: {mapName} [{note}] ({bake.TriangleCount:N0} triangles, source crc 0x{bake.SourceCrc32:x8})");
        }
        else
        {
            Console.WriteLine($"  bake: {mapName} NOT USED ({note}) — baseline arm only");
        }
    }

    var trace = new List<Obs>(1 << 20);
    var alivePolls = new Dictionary<int, int>();
    var names = new Dictionary<int, string>();
    var steamIds = new Dictionary<int, ulong>();
    var geoCache = new Dictionary<(int Observer, int Enemy), uint>();
    var lastPos = new Dictionary<int, (Vector3 Pos, float Time)>();
    var speeds = new Dictionary<int, float>();

    const float WidestCone = 25f; // nearest unspotted enemy up to here; per-config cone filters later
    var demo = new CsDemoParser();
    float last = -1f;
    float Now() => demo.CurrentDemoTick.Value / (float)Math.Max(1, CsDemoParser.TickRate);

    demo.OnCommandFinishPersistent = () =>
    {
    float now = Now();
    if (now - last < 0.05f) return;
    last = now;

    var players = demo.Players.ToList();

    // Per-pawn speed from successive poll positions (u/s) — no API velocity dependency.
    // Quiet movement (shift-walk/crouch, ≲120 u/s) makes no footsteps: tracking a quiet,
    // team-unseen enemy through geometry has no legitimate information channel at all.
    foreach (var p in players)
    {
        if (!p.PawnIsAlive || p.PlayerPawn is not { } pw) continue;
        int id = (int)p.EntityIndex.Value;
        var pos = new Vector3(pw.Origin.X, pw.Origin.Y, pw.Origin.Z);
        if (lastPos.TryGetValue(id, out var prev) && now > prev.Time)
            speeds[id] = Vector3.Distance(pos, prev.Pos) / (now - prev.Time);
        lastPos[id] = (pos, now);
    }

    foreach (var observer in players)
    {
        if (!observer.PawnIsAlive || observer.SteamID == 0) continue;
        var team = observer.CSTeamNum;
        if (team != CSTeamNumber.Terrorist && team != CSTeamNumber.CounterTerrorist) continue;
        var pawn = observer.PlayerPawn;
        if (pawn is null) continue;

        int slot = (int)observer.EntityIndex.Value - 1;
        if (slot < 0) continue;
        names[slot] = observer.PlayerName ?? $"slot {slot}";
        steamIds[slot] = observer.SteamID;
        alivePolls[slot] = alivePolls.GetValueOrDefault(slot) + 1;

        var eye = new Vector3(pawn.Origin.X, pawn.Origin.Y, pawn.Origin.Z + 64f);
        var angles = new ViewAngles(pawn.EyeAngles.Pitch, pawn.EyeAngles.Yaw, pawn.EyeAngles.Roll);

        // Nearest UNSPOTTED enemy to the crosshair (the nearest one is the same regardless of
        // which cone we later apply, so one trace serves every aim-threshold in the sweep).
        float bestErr = WidestCone;
        Vector3 bestPos = default;
        int bestId = -1;
        float bestBearing = 0f;
        bool bestTeamUnspotted = false;

        foreach (var enemy in players)
        {
            if (ReferenceEquals(enemy, observer) || !enemy.PawnIsAlive) continue;
            if (enemy.CSTeamNum == team) continue;
            if (enemy.CSTeamNum != CSTeamNumber.Terrorist && enemy.CSTeamNum != CSTeamNumber.CounterTerrorist) continue;
            var ep = enemy.PlayerPawn;
            if (ep is null) continue;

            var mask = ep.EntitySpottedState.SpottedByMask;
            if (mask is null || mask.Length <= slot / 32) continue;
            if ((mask[slot / 32] & (1u << (slot % 32))) != 0) continue; // spotted => not a candidate

            var feet = new Vector3(ep.Origin.X, ep.Origin.Y, ep.Origin.Z);
            float err = OSAntiCheat.Detection.Geometry.NearestBodyAimError(eye, angles, feet);
            if (err < bestErr)
            {
                bestErr = err;
                bestPos = feet;
                bestId = (int)enemy.EntityIndex.Value;
                bestBearing = MathF.Atan2(feet.Y - eye.Y, feet.X - eye.X) * (180f / MathF.PI);
                // Unspotted by EVERYONE => no teammate radar dot to legitimately follow.
                bestTeamUnspotted = mask.All(bits => bits == 0);
            }
        }

        // Geometry verdict for the candidate: TRUE only when eye→EVERY sampled body point is
        // occluded by baked static geometry. Any clear sample (or no bake) => false, so the
        // geo-gated arm can only ever be stricter than the baseline — never looser.
        bool geoBlocked = bake is not null && bestId >= 0
            && AllSamplesBlocked(bake, eye, bestPos, geoCache, (slot, bestId));

        trace.Add(new Obs(slot, now, bestId, bestPos, bestErr, angles.Yaw, bestBearing,
            geoBlocked, bestTeamUnspotted, eye,
            bestId >= 0 ? speeds.GetValueOrDefault(bestId) : 0f));
    }
    };

    await using var raw = File.OpenRead(demoPath);
    Stream input = raw;
    if (demoPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
    {
        // The parser needs a seekable stream. Inflate to a delete-on-close temp file
        // rather than memory — uncompressed demos run 100-400 MB and multi-demo runs
        // OOM small machines otherwise.
        var inflated = new FileStream(
            Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16,
            FileOptions.DeleteOnClose);
        await using (var gz = new GZipStream(raw, CompressionMode.Decompress, leaveOpen: true))
            await gz.CopyToAsync(inflated);
        inflated.Position = 0;
        input = inflated;
    }
    await using var owned = input;
    var reader = DemoFileReader.Create(demo, input);
    await reader.ReadAllAsync();

    int cheaterSlot = -1;
    if (cheaterId != 0)
    {
        foreach (var (slot, sid) in steamIds)
            if (sid == cheaterId) cheaterSlot = slot;
        if (cheaterSlot < 0)
            throw new InvalidOperationException($"cheater {cheaterId} not in {Path.GetFileName(demoPath)}");
    }

    var bySlot = trace.GroupBy(o => o.Slot).ToDictionary(g => g.Key, g => g.OrderBy(o => o.Time).ToArray());
    int geoObs = trace.Count(o => o.GeoBlocked);
    Console.WriteLine($"  {trace.Count:N0} obs, {alivePolls.Count} players" +
                      (bake is not null ? $", {geoObs:N0} geo-blocked candidates" : "") +
                      (cheaterSlot >= 0 ? $", cheater = {names[cheaterSlot]}" : ""));

    return new Case(demoPath, cheaterSlot, cheaterSlot >= 0 ? names[cheaterSlot] : "", bySlot,
        alivePolls, names, steamIds, bake is not null);
}

// Body sampling lives in the shared BodyOcclusion (same code the live plugin runs); this
// wrapper just threads the per-(observer, enemy) blocking-packet cache through it.
static bool AllSamplesBlocked(
    Bvh8Map bake, Vector3 eye, Vector3 feet,
    Dictionary<(int Observer, int Enemy), uint> cache, (int Observer, int Enemy) key)
{
    uint cached = cache.TryGetValue(key, out var previous) ? previous : Bvh8Map.InvalidRef;
    bool blocked = BodyOcclusion.AllSamplesBlocked(bake, eye, feet, ref cached);
    if (blocked) cache[key] = cached;
    return blocked;
}

internal readonly record struct Obs(
    int Slot, float Time, int EnemyId, Vector3 EnemyPos, float AimErr, float ViewYaw, float BearingYaw,
    bool GeoBlocked, bool TeamUnspotted, Vector3 Eye, float EnemySpeed);

internal readonly record struct Combo(
    float BearingChange, float FollowFraction, float BearingRate, float TrackSeconds, float AimThreshold);

internal sealed record Case(
    string Demo, int CheaterSlot, string CheaterName,
    Dictionary<int, Obs[]> BySlot, Dictionary<int, int> AlivePolls,
    Dictionary<int, string> Names, Dictionary<int, ulong> SteamIds, bool HasBake);

internal sealed record MultiResult(Combo C, int[] Ranks, float[] Margins, bool AnySignal);
