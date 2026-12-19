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
        // Exact: the three corners bit for bit, in any stored order. Snapped: corners rounded
        // to 1/8 unit, which forgives float noise from a different export path.
        var uniqueA = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        var uniqueB = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        foreach (var (label, scale) in new[] { ("exact", 0f), ("corners snapped to 1/8 unit", 8f) })
        {
            var counts = new Dictionary<(Vector3, Vector3, Vector3), List<int>>();
            for (int index = 0; index < trianglesA.Count; index++)
            {
                var key = Canonical(trianglesA[index], scale);
                if (!counts.TryGetValue(key, out var list)) counts[key] = list = new List<int>(1);
                list.Add(index);
            }
            var onlyB = new List<(Vector3, Vector3, Vector3)>();
            foreach (var triangle in trianglesB)
            {
                if (counts.TryGetValue(Canonical(triangle, scale), out var list) && list.Count > 0) list.RemoveAt(list.Count - 1);
                else onlyB.Add(triangle);
            }
            var onlyA = counts.Values.SelectMany(list => list).Select(index => trianglesA[index]).ToList();
            Console.WriteLine($"triangles, {label}: {trianglesA.Count - onlyA.Count} shared, {onlyA.Count} only in A, {onlyB.Count} only in B" +
                FormattableString.Invariant($" (area only-A {onlyA.Sum(Area):f1} u², only-B {onlyB.Sum(Area):f1} u²)"));
            if (scale > 0f) { uniqueA = onlyA; uniqueB = onlyB; }
        }
        foreach (var (name, list) in new[] { ("A", uniqueA), ("B", uniqueB) })
            foreach (var triangle in list.OrderByDescending(Area).Take(10))
                Console.WriteLine(FormattableString.Invariant(
                    $"  only in {name}: area {Area(triangle):f2} u², corners ({triangle.A.X:f2} {triangle.A.Y:f2} {triangle.A.Z:f2}) ({triangle.B.X:f2} {triangle.B.Y:f2} {triangle.B.Z:f2}) ({triangle.C.X:f2} {triangle.C.Y:f2} {triangle.C.Z:f2})"));
        var uniquePoints = uniqueA.Concat(uniqueB).Take(5000)
            .SelectMany(t => new[] { t.A, t.B, t.C, (t.A + t.B + t.C) / 3f }).ToArray();

        using var dump = dumpPath is null ? null : new StreamWriter(dumpPath);
        dump?.WriteLine("regime\tchange\tx1\ty1\tz1\tx2\ty2\tz2\tlength\tnearest_differing_triangle_u");
        var random = new Random(1337);
        int totalDiffer = 0;
        // Two regimes. "long": from near one surface to near another across the map, fight
        // distances. "near": starts a body-width off a surface (along its normal) and runs a
        // short way in a random direction — the mix a player hugging cover produces, with far
        // more CLEAR answers than the long regime.
        foreach (string regime in new[] { "long", "near" })
        {
            int tested = 0, blockedA = 0, blockedB = 0, clearToBlocked = 0, blockedToClear = 0, attempts = 0;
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
                string line = FormattableString.Invariant(
                    $"{regime}\t{(b ? "CLEAR->BLOCKED" : "BLOCKED->CLEAR")}\t{origin.X:f2}\t{origin.Y:f2}\t{origin.Z:f2}\t{target.X:f2}\t{target.Y:f2}\t{target.Z:f2}\t{Vector3.Distance(origin, target):f1}\t{nearest:f1}");
                dump?.WriteLine(line);
                if (examples.Count < 8) examples.Add("  " + line.Replace('\t', ' '));
            }
            totalDiffer += clearToBlocked + blockedToClear;
            Console.WriteLine(FormattableString.Invariant(
                $"segments [{regime}]: {tested} tested, blocked A {100.0 * blockedA / Math.Max(1, tested):f2}% / B {100.0 * blockedB / Math.Max(1, tested):f2}%"));
            Console.WriteLine(FormattableString.Invariant(
                $"  CLEAR->BLOCKED {clearToBlocked} ({100.0 * clearToBlocked / Math.Max(1, tested):f5}%)   BLOCKED->CLEAR {blockedToClear} ({100.0 * blockedToClear / Math.Max(1, tested):f5}%)"));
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
