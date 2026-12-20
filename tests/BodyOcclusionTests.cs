using System.Numerics;
using OSAntiCheat.Visibility;
using Xunit;

namespace OSAntiCheat.Tests;

public class BodyOcclusionTests
{
    private static Bvh8Map Wall() => Bvh8Format.Parse(Bvh8Format.Serialize(TestMaps.BuildMap(TestMaps.WallAtXZero)));

    [Fact]
    public void FullyOccludedBody_AllSamplesBlocked()
    {
        var map = Wall();
        // Enemy fully behind the wall: every sample height (feet+4 .. feet+60±shoulder)
        // crosses the wall plane well inside its extent.
        uint cache = Bvh8Map.InvalidRef;
        Assert.True(BodyOcclusion.AllSamplesBlocked(
            map, new Vector3(-50, 0, -20), new Vector3(50, 0, -50), ref cache));
        Assert.NotEqual(Bvh8Map.InvalidRef, cache); // blocking packet cached for the next poll
    }

    [Fact]
    public void HeadAboveWall_IsNotBlocked()
    {
        var map = Wall();
        // Enemy right behind the wall with the observer far away: the standing-head sample
        // (feet z=90 -> z=150) crosses the x=0 plane at z~147, above the wall top (z=100),
        // while the ankle sample crosses at z~94, inside it. One clear sample must veto
        // the whole verdict.
        uint cache = Bvh8Map.InvalidRef;
        Assert.False(BodyOcclusion.AllSamplesBlocked(
            map, new Vector3(-200, 0, 95), new Vector3(10, 0, 90), ref cache));
    }

    [Fact]
    public void CachedPacket_GivesSameVerdictOnRepeat()
    {
        var map = Wall();
        uint cache = Bvh8Map.InvalidRef;
        Assert.True(BodyOcclusion.AllSamplesBlocked(
            map, new Vector3(-50, 0, -20), new Vector3(50, 0, -50), ref cache));
        uint firstCache = cache;
        Assert.True(BodyOcclusion.AllSamplesBlocked(
            map, new Vector3(-50, 1, -20), new Vector3(50, 1, -50), ref cache));
        Assert.Equal(firstCache, cache);
    }
}

public class MapBakeServiceTests
{
    private static string NewDir() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())).FullName;

    /// <summary>Writes the synthetic test_map bake at <paramref name="relative"/> under the directory.</summary>
    private static void WriteBake(string dir, string relative)
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Bvh8Format.Serialize(TestMaps.BuildMap(TestMaps.WallAtXZero)));
    }

    private static string Row(string identity, string status = "ok", string sources = "test_map.vpk|500|1700000000") =>
        $"{identity}\ttest_map\t{status}\t-\t/srv/maps/test_map.vpk\t{sources}\ttools\t{sources}\t0x12345678\ttools\t2026-12-19\t/srv/maps/test_map.vpk\t{identity}/test_map.bvh8";

    private static void WriteManifest(string dir, params string[] rows)
        => File.WriteAllLines(Path.Combine(dir, BakeManifest.FileName), new[] { "#osac-bake-manifest v3" }.Concat(rows));

    private static readonly BakeManifest.FileStat Unchanged = _ => (500, 1700000000);

    private static (Bvh8Map? Bake, List<string> Log) Load(string dir, bool requireVerified = true,
        string[]? workshopIds = null, BakeManifest.FileStat? stat = null, string map = "test_map",
        bool standardProven = false)
    {
        var service = new MapBakeService();
        var log = new List<string>();
        service.LoadFor(map, dir, line => { lock (log) log.Add(line); }, requireVerified, workshopIds, stat ?? Unchanged,
            standardProven);
        var deadline = DateTime.UtcNow.AddMilliseconds(5000);
        while (DateTime.UtcNow < deadline)
        {
            lock (log) if (log.Count > 0) break;
            Thread.Sleep(10);
        }
        lock (log) return (service.Current, log.ToList());
    }

    [Fact]
    public void VerifiedStandardBake_Loads()
    {
        var dir = NewDir();
        WriteBake(dir, "standard/test_map.bvh8");
        WriteManifest(dir, Row("standard"));
        var (bake, log) = Load(dir);
        Assert.NotNull(bake);
        Assert.Contains(log, line => line.Contains("geo gate active") && line.Contains("standard")
            && line.Contains("verified: sources unchanged"));
    }

    [Theory]
    // gate, requireBake, bakeLoaded -> findings allowed
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]   // the rule: no usable bake, no finding
    [InlineData(true, false, false, true)]   // opted out: ungated without a bake, as before 0.9.117
    [InlineData(false, true, false, true)]   // gate off: geometry plays no part, nothing to require
    [InlineData(false, false, true, true)]
    public void WallFindings_NeedABakeWhileTheGateIsOn(bool gate, bool require, bool loaded, bool allowed)
        => Assert.Equal(allowed, MapBakeService.WallFindingsAllowed(gate, require, loaded));

    [Fact]
    public void FilteredOutBake_LeavesNoBakeLoaded()
    {
        // de_nuke_night after the baker emptied it: a failed row with no published bake.
        var dir = NewDir();
        File.WriteAllLines(Path.Combine(dir, BakeManifest.FileName),
        [
            "#osac-bake-manifest v3",
            "workshop/3253703883\ttest_map\tfailed\tfiltered-out\t/srv/x.vpk\tx.vpk|1|1\ttools\t-\t-\t-\t-\t-\t-",
        ]);
        var (bake, log) = Load(dir, workshopIds: ["3253703883"]);
        Assert.Null(bake);
        Assert.Contains(log, line => line.Contains("filtered-out") && line.Contains("geo gate inactive"));
        Assert.False(MapBakeService.WallFindingsAllowed(true, true, bake is not null));
    }

    [Fact]
    public void StandardCopyOfASharedName_LoadsOnceTheStandardPackageIsProven()
    {
        // de_nuke / de_train on the live server: a standard copy and a workshop copy of one name.
        var dir = NewDir();
        WriteBake(dir, "standard/test_map.bvh8");
        WriteBake(dir, "workshop/3070284539/test_map.bvh8");
        WriteManifest(dir, Row("standard"), Row("workshop/3070284539"));

        var (unknown, unknownLog) = Load(dir);
        Assert.Null(unknown);
        Assert.Contains(unknownLog, line => line.Contains("could not be established") && line.Contains("geo gate inactive"));

        var (standard, standardLog) = Load(dir, standardProven: true);
        Assert.NotNull(standard);
        Assert.Contains(standardLog, line => line.Contains("geo gate active") && line.Contains("standard: no workshop item is mounted"));

        var (workshop, workshopLog) = Load(dir, workshopIds: ["3070284539"]);
        Assert.NotNull(workshop);
        Assert.Contains(workshopLog, line => line.Contains("workshop/3070284539"));
    }

    [Fact]
    public void ProvenStandardMapWithoutAStandardBake_DoesNotBorrowTheWorkshopOne()
    {
        var dir = NewDir();
        WriteBake(dir, "workshop/3070284539/test_map.bvh8");
        WriteManifest(dir, Row("workshop/3070284539"));
        var (bake, log) = Load(dir, standardProven: true);
        Assert.Null(bake);
        Assert.Contains(log, line => line.Contains("no standard bake") && line.Contains("geo gate inactive"));
    }

    [Fact]
    public void WorkshopVariant_IsChosenByTheActiveItem()
    {
        // Two workshop items ship a map under the same name (summer and winter); each has its
        // own bake file and the active item decides which one is loaded.
        var dir = NewDir();
        WriteBake(dir, "workshop/3500198546/test_map.bvh8");
        WriteManifest(dir, Row("workshop/3113300441"), Row("workshop/3500198546"));
        var (bake, log) = Load(dir, workshopIds: ["3500198546"]);
        Assert.NotNull(bake);
        Assert.Contains(log, line => line.Contains("workshop/3500198546") && line.Contains("geo gate active"));
    }

    [Fact]
    public void AmbiguousMapName_LeavesTheGateInactiveAndSaysWhy()
    {
        var dir = NewDir();
        WriteBake(dir, "workshop/3113300441/test_map.bvh8");
        WriteBake(dir, "workshop/3500198546/test_map.bvh8");
        WriteBake(dir, "test_map.bvh8"); // a flat bake from the old layout must not be picked up either
        WriteManifest(dir, Row("workshop/3113300441"), Row("workshop/3500198546"));
        foreach (bool requireVerified in new[] { true, false })
        {
            var (bake, log) = Load(dir, requireVerified);
            Assert.Null(bake);
            Assert.Contains(log, line => line.Contains("workshop/3113300441, workshop/3500198546")
                && line.Contains("could not be established") && line.Contains("geo gate inactive"));
        }
    }

    [Fact]
    public void BakedVariantBesideAFailedOne_IsNotLoadedOnItsNameAlone()
    {
        var dir = NewDir();
        WriteBake(dir, "workshop/3500198546/test_map.bvh8");
        WriteManifest(dir,
            "workshop/3113300441\ttest_map\tfailed\tunsupported-format\t/srv/a.vpk\ts\tt\t-\t-\t-\t-\t-\t-",
            Row("workshop/3500198546"));
        var (unknown, unknownLog) = Load(dir);
        Assert.Null(unknown);
        Assert.Contains(unknownLog, line => line.Contains("could not be established") && line.Contains("geo gate inactive"));

        var (failedVariant, failedLog) = Load(dir, workshopIds: ["3113300441"]);
        Assert.Null(failedVariant);
        Assert.Contains(failedLog, line => line.Contains("workshop/3113300441") && line.Contains("no published bake")
            && line.Contains("unsupported-format"));

        var (baked, _) = Load(dir, workshopIds: ["3500198546"]);
        Assert.NotNull(baked);
    }

    [Fact]
    public void ActiveItemWithoutABake_DoesNotUseTheStandardBake()
    {
        var dir = NewDir();
        WriteBake(dir, "standard/test_map.bvh8");
        WriteManifest(dir, Row("standard"));
        var (bake, log) = Load(dir, workshopIds: ["999"]);
        Assert.Null(bake);
        Assert.Contains(log, line => line.Contains("999") && line.Contains("geo gate inactive"));
    }

    [Fact]
    public void StaleBake_IsNotLoaded()
    {
        // The map file was replaced after the bake and the rebake failed: the old .bvh8 is
        // still on disk (bake-maps.sh never deletes the last valid bake) and must not be used.
        var dir = NewDir();
        WriteBake(dir, "standard/test_map.bvh8");
        WriteManifest(dir, Row("standard", status: "failed"));
        var (bake, log) = Load(dir, stat: _ => (777, 1800000000));
        Assert.Null(bake);
        Assert.Contains(log, line => line.Contains("NOT TRUSTED") && line.Contains("changed since the bake"));
    }

    [Fact]
    public void LegacyFlatBakeWithoutManifest_IsNotTrustedByDefault()
    {
        // An installation upgraded from the flat layout, before the new bake script has run.
        var dir = NewDir();
        WriteBake(dir, "test_map.bvh8");
        var (bake, log) = Load(dir);
        Assert.Null(bake);
        Assert.Contains(log, line => line.Contains("NOT TRUSTED") && line.Contains("no bake-manifest.tsv"));
    }

    [Fact]
    public void LegacyFlatBake_LoadsWhenVerificationIsOff()
    {
        // Hand-placed bakes (e.g. downloaded from CS2FOW's releases): no manifest at all.
        var dir = NewDir();
        WriteBake(dir, "test_map.bvh8");
        var (bake, log) = Load(dir, requireVerified: false);
        Assert.NotNull(bake);
        Assert.Contains(log, line => line.Contains("geo gate active") && line.Contains("unverified"));
    }

    [Fact]
    public void MissingBake_StaysNullAndLogs()
    {
        var (bake, log) = Load(NewDir(), requireVerified: false, map: "no_such_map");
        Assert.Null(bake);
        Assert.Contains(log, line => line.Contains("bake missing"));
    }

    [Fact]
    public void MapNameMismatch_IsRejected()
    {
        // A bake whose embedded map name differs from the requested map must not activate.
        var dir = NewDir();
        WriteBake(dir, "other_map.bvh8");
        var (bake, log) = Load(dir, requireVerified: false, map: "other_map");
        Assert.Null(bake);
        Assert.Contains(log, line => line.Contains("not 'other_map'"));
    }
}
