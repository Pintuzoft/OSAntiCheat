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
               osac-visoracle compare <a.bvh8> <b.bvh8> [queries]   # same geometry? same verdicts?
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
        Bvh8Map other;
        try { other = Bvh8Format.Load(args[2]); }
        catch (Exception exception) when (exception is Bvh8FormatException or IOException)
        {
            Console.Error.WriteLine($"error: {exception.Message}");
            return 1;
        }
        int queries = args.Length > 3 && int.TryParse(args[3], out int parsed) ? parsed : 500_000;
        Console.WriteLine($"A: {map.MapName}  crc 0x{map.SourceCrc32:x8}  {map.TriangleCount} triangles  {map.NodeCount} nodes  {map.PacketCount} packets  depth {map.MaxDepth}");
        Console.WriteLine($"B: {other.MapName}  crc 0x{other.SourceCrc32:x8}  {other.TriangleCount} triangles  {other.NodeCount} nodes  {other.PacketCount} packets  depth {other.MaxDepth}");
        if (map.SourceCrc32 != other.SourceCrc32)
            Console.WriteLine("note: different source CRC — these are bakes of different map versions");

        var trianglesA = Triangles(map);
        var trianglesB = Triangles(other);
        // Exact: the three corners bit for bit, order-independent. Rounded: corners snapped to
        // 1/8 unit, which forgives float noise from a different export path.
        foreach (var (label, scale) in new[] { ("exact", 0f), ("to 1/8 unit", 8f) })
        {
            var counts = new Dictionary<(Vector3, Vector3, Vector3), int>();
            foreach (var triangle in trianglesA)
            {
                var key = Canonical(triangle, scale);
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
            int onlyB = 0;
            foreach (var triangle in trianglesB)
            {
                var key = Canonical(triangle, scale);
                if (counts.TryGetValue(key, out int left) && left > 0) counts[key] = left - 1;
                else onlyB++;
            }
            int onlyA = counts.Values.Sum();
            Console.WriteLine($"triangles ({label}): {trianglesA.Count - onlyA} shared, {onlyA} only in A, {onlyB} only in B");
        }

        // Segments anchored near real geometry (a random point in the whole bounding box is
        // mostly empty sky): from near one triangle to near another, at fight distances.
        var random = new Random(1337);
        Vector3 Near((Vector3 A, Vector3 B, Vector3 C) triangle, float spread) =>
            (triangle.A + triangle.B + triangle.C) / 3f + new Vector3(
                ((float)random.NextDouble() - 0.5f) * 2f * spread,
                ((float)random.NextDouble() - 0.5f) * 2f * spread,
                ((float)random.NextDouble() - 0.5f) * spread);
        int tested = 0, blockedA = 0, blockedB = 0, differ = 0, attempts = 0;
        var examples = new List<string>();
        while (tested < queries && attempts < queries * 20)
        {
            attempts++;
            var origin = Near(trianglesA[random.Next(trianglesA.Count)], 200f);
            var target = Near(trianglesA[random.Next(trianglesA.Count)], 200f);
            float distance = Vector3.Distance(origin, target);
            if (distance < 50f || distance > 4000f) continue;
            tested++;
            bool a = Bvh8Raycaster.SegmentBlocked(map, origin, target).Blocked;
            bool b = Bvh8Raycaster.SegmentBlocked(other, origin, target).Blocked;
            if (a) blockedA++;
            if (b) blockedB++;
            if (a != b)
            {
                differ++;
                if (examples.Count < 5)
                    examples.Add(FormattableString.Invariant(
                        $"  A {(a ? "BLOCKED" : "CLEAR")} / B {(b ? "BLOCKED" : "CLEAR")}: {origin.X:f1} {origin.Y:f1} {origin.Z:f1} -> {target.X:f1} {target.Y:f1} {target.Z:f1}"));
            }
        }
        Console.WriteLine($"segments: {tested} tested (50-4000u, anchored near geometry), blocked A {100.0 * blockedA / Math.Max(1, tested):f1}% / B {100.0 * blockedB / Math.Max(1, tested):f1}%");
        Console.WriteLine($"verdicts differ: {differ} ({100.0 * differ / Math.Max(1, tested):f4}%)");
        foreach (var example in examples) Console.WriteLine(example);
        return differ == 0 ? 0 : 3;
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
