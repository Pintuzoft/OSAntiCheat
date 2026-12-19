using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using OSAntiCheat.Visibility;

// Inspect and query CS2FOW .bvh8 map bakes: the static-geometry visibility oracle
// used by the demo-analysis tools. See docs/visibility-oracle.md.

if (args.Length < 2)
{
    Console.Error.WriteLine(
        """
        usage: osac-visoracle info <bake.bvh8>
               osac-visoracle ray <bake.bvh8> <x1> <y1> <z1> <x2> <y2> <z2>
               osac-visoracle bench <bake.bvh8> [queries]
               osac-visoracle compare <old.bvh8> <new.bvh8> [queries] [--dump diffs.tsv]
        """);
    return 2;
}

var command = args[0];
Bvh8Map map;
var loadTimer = Stopwatch.StartNew();
try
{
    map = Bvh8Format.Load(args[1]);
}
catch (Exception exception) when (exception is Bvh8FormatException or IOException)
{
    Console.Error.WriteLine($"error: {exception.Message}");
    return 1;
}
loadTimer.Stop();

switch (command)
{
    case "info":
        Console.WriteLine($"map:        {map.MapName}");
        Console.WriteLine($"flags:      0x{map.Flags:x}");
        Console.WriteLine($"source:     crc32 0x{map.SourceCrc32:x8}, {map.SourceSize} bytes");
        Console.WriteLine($"world min:  {map.WorldMin}");
        Console.WriteLine($"world max:  {map.WorldMax}");
        Console.WriteLine($"nodes:      {map.NodeCount}");
        Console.WriteLine($"packets:    {map.PacketCount}");
        Console.WriteLine($"triangles:  {map.TriangleCount}");
        Console.WriteLine($"max depth:  {map.MaxDepth}");
        Console.WriteLine($"loaded in:  {loadTimer.ElapsedMilliseconds} ms (validated, payload CRC ok)");
        return 0;

    case "ray" when args.Length == 8:
    {
        var values = new float[6];
        for (int index = 0; index < 6; index++)
        {
            if (!float.TryParse(args[index + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out values[index]))
            {
                Console.Error.WriteLine($"error: '{args[index + 2]}' is not a number");
                return 2;
            }
        }
        var origin = new Vector3(values[0], values[1], values[2]);
        var target = new Vector3(values[3], values[4], values[5]);
        var hit = Bvh8Raycaster.SegmentBlocked(map, origin, target);
        Console.WriteLine(hit.Blocked ? $"BLOCKED (packet {hit.PacketIndex})" : "CLEAR");
        return 0;
    }

    case "bench":
    {
        int queries = args.Length > 2 && int.TryParse(args[2], out int parsed) ? parsed : 100_000;
        // Deterministic pseudo-random segments spanning the playable volume.
        var random = new Random(1337);
        var extent = map.WorldMax - map.WorldMin;
        Vector3 RandomPoint() => map.WorldMin + extent * new Vector3(
            (float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble());

        var segments = new (Vector3 Origin, Vector3 Target)[queries];
        for (int index = 0; index < queries; index++)
            segments[index] = (RandomPoint(), RandomPoint());

        int blocked = 0;
        var timer = Stopwatch.StartNew();
        foreach (var (origin, target) in segments)
        {
            if (Bvh8Raycaster.SegmentBlocked(map, origin, target).Blocked)
                blocked++;
        }
        timer.Stop();
        double perQuery = timer.Elapsed.TotalMicroseconds / queries;
        Console.WriteLine($"{queries} queries in {timer.ElapsedMilliseconds} ms "
            + $"({perQuery:f2} us/query), {blocked} blocked ({100.0 * blocked / queries:f1}%)");
        return 0;
    }

    case "compare" when args.Length >= 3:
    {
        // Two bakes of what should be the same map (e.g. made with different VRF versions):
        // are the triangles the same, and does any line of sight get a different verdict?
        // A is the reference (old), B the candidate (new). The geo gate keeps a wallhack
        // candidate only when the line of sight is BLOCKED, so CLEAR -> BLOCKED is the
        // direction that could add signals; BLOCKED -> CLEAR could only remove them.
        Bvh8Map other;
        try { other = Bvh8Format.Load(args[2]); }
        catch (Exception exception) when (exception is Bvh8FormatException or IOException)
        {
            Console.Error.WriteLine($"error: {exception.Message}");
            return 1;
        }
        int queries = 500_000;
        string? dumpPath = null;
        for (int index = 3; index < args.Length; index++)
        {
            if (args[index] == "--dump" && index + 1 < args.Length) dumpPath = args[++index];
            else if (int.TryParse(args[index], out int parsed)) queries = parsed;
        }
        Console.WriteLine($"A: {map.MapName}  crc 0x{map.SourceCrc32:x8}  {map.TriangleCount} triangles  {map.NodeCount} nodes  {map.PacketCount} packets  depth {map.MaxDepth}");
        Console.WriteLine($"B: {other.MapName}  crc 0x{other.SourceCrc32:x8}  {other.TriangleCount} triangles  {other.NodeCount} nodes  {other.PacketCount} packets  depth {other.MaxDepth}");
        if (map.SourceCrc32 != other.SourceCrc32)
            Console.WriteLine("note: different source CRC — these are bakes of different map versions");

        var trianglesA = Triangles(map);
        var trianglesB = Triangles(other);
        // Exact: the three corners bit for bit, in any stored order.
        {
            var counts = new Dictionary<(Vector3, Vector3, Vector3), int>();
            foreach (var triangle in trianglesA)
            {
                var key = Canonical(triangle, 0f);
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
            int exactShared = 0;
            foreach (var triangle in trianglesB)
            {
                var key = Canonical(triangle, 0f);
                if (counts.TryGetValue(key, out int left) && left > 0) { counts[key] = left - 1; exactShared++; }
            }
            Console.WriteLine($"triangles, bit-exact: {exactShared} shared of {trianglesA.Count} / {trianglesB.Count}");
        }
        // Within tolerance: pair each triangle of A with an unused triangle of B whose three
        // corners (in any order) each lie within `tolerance` units. A different export path
        // moves coordinates in the last float digits; this measures by how much, and leaves
        // only triangles that really have no counterpart.
        const float tolerance = 0.1f;
        var grid = new Dictionary<(int, int, int), List<int>>();
        static (int, int, int) Cell(Vector3 v) => ((int)MathF.Floor(v.X / 4f), (int)MathF.Floor(v.Y / 4f), (int)MathF.Floor(v.Z / 4f));
        for (int index = 0; index < trianglesB.Count; index++)
        {
            var cell = Cell(Centroid(trianglesB[index]));
            if (!grid.TryGetValue(cell, out var list)) grid[cell] = list = new List<int>(2);
            list.Add(index);
        }
        var usedB = new bool[trianglesB.Count];
        var deviations = new List<float>(trianglesA.Count);
        var uniqueA = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        foreach (var triangle in trianglesA)
        {
            var (cx, cy, cz) = Cell(Centroid(triangle));
            int bestIndex = -1; float bestDeviation = tolerance;
            for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!grid.TryGetValue((cx + dx, cy + dy, cz + dz), out var list)) continue;
                foreach (int candidate in list)
                {
                    if (usedB[candidate]) continue;
                    float deviation = CornerDeviation(triangle, trianglesB[candidate]);
                    if (deviation <= bestDeviation) { bestDeviation = deviation; bestIndex = candidate; }
                }
            }
            if (bestIndex >= 0) { usedB[bestIndex] = true; deviations.Add(bestDeviation); }
            else uniqueA.Add(triangle);
        }
        var uniqueB = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        for (int index = 0; index < trianglesB.Count; index++)
            if (!usedB[index]) uniqueB.Add(trianglesB[index]);
        deviations.Sort();
        float Percentile(double p) => deviations.Count == 0 ? 0f : deviations[(int)Math.Min(deviations.Count - 1, p * deviations.Count)];
        Console.WriteLine(FormattableString.Invariant(
            $"triangles, corners within {tolerance} u: {deviations.Count} paired, {uniqueA.Count} only in A, {uniqueB.Count} only in B"));
        Console.WriteLine(FormattableString.Invariant(
            $"  corner movement of paired triangles: median {Percentile(0.5):g3} u, p99 {Percentile(0.99):g3} u, p99.9 {Percentile(0.999):g3} u, max {Percentile(1.0):g3} u"));
        Console.WriteLine(FormattableString.Invariant(
            $"  unpaired area: only-A {uniqueA.Sum(Area):f2} u², only-B {uniqueB.Sum(Area):f2} u²"));
        foreach (var (name, list) in new[] { ("A", uniqueA), ("B", uniqueB) })
            foreach (var triangle in list.OrderByDescending(Area).Take(15))
                Console.WriteLine(FormattableString.Invariant(
                    $"  only in {name}: area {Area(triangle):f3} u², corners ({triangle.A.X:f3} {triangle.A.Y:f3} {triangle.A.Z:f3}) ({triangle.B.X:f3} {triangle.B.Y:f3} {triangle.B.Z:f3}) ({triangle.C.X:f3} {triangle.C.Y:f3} {triangle.C.Z:f3})"));
        var uniquePoints = uniqueA.Concat(uniqueB).Take(5000)
            .SelectMany(t => new[] { t.A, t.B, t.C, (t.A + t.B + t.C) / 3f }).ToArray();

        using var dump = dumpPath is null ? null : new StreamWriter(dumpPath);
        dump?.WriteLine("regime\tchange\tx1\ty1\tz1\tx2\ty2\tz2\tlength\tnearest_unpaired_triangle_u\tgrazing");
        var random = new Random(1337);
        int totalDiffer = 0;
        // Two regimes. "long": from near one surface to near another across the map, fight
        // distances. "near": starts a body-width off a surface (along its normal) and runs a
        // short way in a random direction — the mix a player hugging cover produces, with far
        // more CLEAR answers than the long regime.
        foreach (string regime in new[] { "long", "near" })
        {
            int tested = 0, blockedA = 0, blockedB = 0, clearToBlocked = 0, blockedToClear = 0, attempts = 0, grazing = 0;
            var examples = new List<string>();
            while (tested < queries && attempts < queries * 30)
            {
                attempts++;
                Vector3 origin, target;
                var first = trianglesA[random.Next(trianglesA.Count)];
                if (regime == "long")
                {
                    origin = Jitter(Centroid(first), 200f, random);
                    target = Jitter(Centroid(trianglesA[random.Next(trianglesA.Count)]), 200f, random);
                    float distance = Vector3.Distance(origin, target);
                    if (distance < 50f || distance > 4000f) continue;
                }
                else
                {
                    var normal = Vector3.Cross(first.B - first.A, first.C - first.A);
                    if (normal.LengthSquared() < 1e-6f) continue;
                    normal = Vector3.Normalize(normal) * (random.Next(2) == 0 ? 1f : -1f);
                    origin = Centroid(first) + normal * (16f + 56f * (float)random.NextDouble());
                    var direction = new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f,
                        ((float)random.NextDouble() - 0.5f) * 0.4f);
                    if (direction.LengthSquared() < 1e-4f) continue;
                    target = origin + Vector3.Normalize(direction) * (50f + 750f * (float)random.NextDouble());
                }
                tested++;
                bool a = Bvh8Raycaster.SegmentBlocked(map, origin, target).Blocked;
                bool b = Bvh8Raycaster.SegmentBlocked(other, origin, target).Blocked;
                if (a) blockedA++;
                if (b) blockedB++;
                if (a == b) continue;
                if (b) clearToBlocked++; else blockedToClear++;
                float nearest = float.NaN;
                if (uniquePoints.Length > 0)
                    nearest = uniquePoints.Min(point => DistanceToSegment(point, origin, target));
                // Knife-edge: moving both ends by at most 0.05 u changes the verdict inside one
                // and the same bake — the segment starts on a surface or skims an edge, and
                // which side of it the last float digit lands on is not a difference in geometry.
                // A robust difference is one where each bake keeps its own verdict under every nudge.
                var nudge = new Random(tested);
                int nudges = 256, flipsA = 0, flipsB = 0;
                for (int k = 0; k < nudges; k++)
                {
                    Vector3 Small() => new Vector3((float)nudge.NextDouble() - 0.5f, (float)nudge.NextDouble() - 0.5f,
                        (float)nudge.NextDouble() - 0.5f) * 0.1f;
                    var movedOrigin = origin + Small();
                    var movedTarget = target + Small();
                    if (Bvh8Raycaster.SegmentBlocked(map, movedOrigin, movedTarget).Blocked != a) flipsA++;
                    if (Bvh8Raycaster.SegmentBlocked(other, movedOrigin, movedTarget).Blocked != b) flipsB++;
                }
                bool grazes = flipsA > 0 || flipsB > 0;
                if (grazes) grazing++;
                string line = FormattableString.Invariant(
                    $"{regime}\t{(b ? "CLEAR->BLOCKED" : "BLOCKED->CLEAR")}\t{origin.X:f2}\t{origin.Y:f2}\t{origin.Z:f2}\t{target.X:f2}\t{target.Y:f2}\t{target.Z:f2}\t{Vector3.Distance(origin, target):f1}\t{nearest:f1}\t{(grazes ? $"knife-edge (verdict flips in {flipsA}/{nudges} nudges of A, {flipsB}/{nudges} of B)" : "robust")}");
                dump?.WriteLine(line);
                if (examples.Count < 8) examples.Add("  " + line.Replace('\t', ' '));
            }
            totalDiffer += clearToBlocked + blockedToClear;
            Console.WriteLine(FormattableString.Invariant(
                $"segments [{regime}]: {tested} tested, blocked A {100.0 * blockedA / Math.Max(1, tested):f2}% / B {100.0 * blockedB / Math.Max(1, tested):f2}%"));
            Console.WriteLine(FormattableString.Invariant(
                $"  CLEAR->BLOCKED {clearToBlocked} ({100.0 * clearToBlocked / Math.Max(1, tested):f5}%)   BLOCKED->CLEAR {blockedToClear} ({100.0 * blockedToClear / Math.Max(1, tested):f5}%)"));
            if (clearToBlocked + blockedToClear > 0)
                Console.WriteLine($"  of those, {grazing} are knife-edge (a nudge of at most 0.05 u flips the verdict within one bake), {clearToBlocked + blockedToClear - grazing} are robust");
            foreach (var example in examples) Console.WriteLine(example);
        }
        return totalDiffer == 0 ? 0 : 3;
    }

    default:
        Console.Error.WriteLine($"error: unknown command '{command}' or wrong argument count");
        return 2;
}

// Every triangle a bake holds, as its three corners, by walking the tree's leaves (unused
// lanes of a packet hold padding and are not triangles).
static List<(Vector3 A, Vector3 B, Vector3 C)> Triangles(Bvh8Map map)
{
    var triangles = new List<(Vector3, Vector3, Vector3)>((int)map.TriangleCount);
    var stack = new Stack<uint>();
    stack.Push(0);
    while (stack.Count > 0)
    {
        uint node = stack.Pop();
        for (int lane = 0; lane < 8; lane++)
        {
            uint reference = map.Child[node * 8 + lane];
            if (reference == Bvh8Map.InvalidRef) continue;
            if (!Bvh8Map.IsLeafRef(reference)) { stack.Push(reference); continue; }
            long packet = Bvh8Map.LeafIndex(reference);
            for (int t = 0; t < Bvh8Map.LeafTriangleCount(reference); t++)
            {
                long i = packet * 8 + t;
                var v0 = new Vector3(map.V0X[i], map.V0Y[i], map.V0Z[i]);
                triangles.Add((v0,
                    v0 + new Vector3(map.Edge1X[i], map.Edge1Y[i], map.Edge1Z[i]),
                    v0 + new Vector3(map.Edge2X[i], map.Edge2Y[i], map.Edge2Z[i])));
            }
        }
    }
    return triangles;
}

// Corners in a fixed order (and optionally snapped to 1/scale units) so the same triangle
// compares equal whatever order its corners were stored in.
static (Vector3, Vector3, Vector3) Canonical((Vector3 A, Vector3 B, Vector3 C) triangle, float scale)
{
    Vector3 Snap(Vector3 v) => scale <= 0f ? v
        : new Vector3(MathF.Round(v.X * scale), MathF.Round(v.Y * scale), MathF.Round(v.Z * scale));
    var corners = new[] { Snap(triangle.A), Snap(triangle.B), Snap(triangle.C) };
    Array.Sort(corners, (p, q) => p.X != q.X ? p.X.CompareTo(q.X) : p.Y != q.Y ? p.Y.CompareTo(q.Y) : p.Z.CompareTo(q.Z));
    return (corners[0], corners[1], corners[2]);
}

static Vector3 Centroid((Vector3 A, Vector3 B, Vector3 C) t) => (t.A + t.B + t.C) / 3f;

static float Area((Vector3 A, Vector3 B, Vector3 C) t) => Vector3.Cross(t.B - t.A, t.C - t.A).Length() / 2f;

static Vector3 Jitter(Vector3 point, float spread, Random random) => point + new Vector3(
    ((float)random.NextDouble() - 0.5f) * 2f * spread,
    ((float)random.NextDouble() - 0.5f) * 2f * spread,
    ((float)random.NextDouble() - 0.5f) * spread);

static float DistanceToSegment(Vector3 point, Vector3 a, Vector3 b)
{
    var ab = b - a;
    float t = Math.Clamp(Vector3.Dot(point - a, ab) / ab.LengthSquared(), 0f, 1f);
    return Vector3.Distance(point, a + ab * t);
}

// Largest distance any corner of `a` has to move to become the matching corner of `b`, over
// the best of the six corner orders.
static float CornerDeviation((Vector3 A, Vector3 B, Vector3 C) a, (Vector3 A, Vector3 B, Vector3 C) b)
{
    float Worst(Vector3 p, Vector3 q, Vector3 r) =>
        MathF.Max(Vector3.Distance(a.A, p), MathF.Max(Vector3.Distance(a.B, q), Vector3.Distance(a.C, r)));
    return MathF.Min(MathF.Min(Worst(b.A, b.B, b.C), Worst(b.A, b.C, b.B)),
        MathF.Min(MathF.Min(Worst(b.B, b.A, b.C), Worst(b.B, b.C, b.A)),
            MathF.Min(Worst(b.C, b.A, b.B), Worst(b.C, b.B, b.A))));
}
