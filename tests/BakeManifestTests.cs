using System.Diagnostics;
using OSAntiCheat.Visibility;
using Xunit;

namespace OSAntiCheat.Tests;

public class BakeManifestTests
{
    private const uint Crc = 0x15e98d89;
    private const string Multi = "de_x_dir.vpk|273|1700000000;de_x_000.vpk|3000002|1700000001";
    private static readonly string[] NoIds = [];

    private static string RowLine(string identity, string map, string status = "ok", string failure = "-",
        string goodSources = Multi, string goodCrc = "0x15e98d89", string container = "/srv/csgo/maps/de_x_dir.vpk",
        string? bakePath = null) =>
        $"{identity}\t{map}\t{status}\t{failure}\t{container}\tattempt\ttools\t{goodSources}\t{goodCrc}\ttools\t2026-12-19\t{container}\t{bakePath ?? $"{identity}/{map}.bvh8"}";

    private static IReadOnlyList<BakeManifest.Row> Rows(params string[] rowLines)
    {
        var lines = new List<string>
        {
            "#osac-bake-manifest v3",
            "#identity\tmap\tstatus\tclass\tcontainer\tattempt_sources\tattempt_tools\tgood_sources\tgood_crc32\tgood_tools\tgood_date\tgood_container\tbake_path",
        };
        lines.AddRange(rowLines);
        return BakeManifest.Parse(lines, out _)!;
    }

    private static BakeManifest.Row One(string status = "ok", string failure = "-", string goodSources = Multi,
        string goodCrc = "0x15e98d89") =>
        Rows(RowLine("standard", "de_x", status, failure, goodSources, goodCrc))[0];

    private static BakeManifest.FileStat Disk(params (string Path, long Size, long Mtime)[] files) =>
        path => files.Where(f => f.Path == path).Select(f => ((long, long)?)(f.Size, f.Mtime)).FirstOrDefault();

    private static readonly BakeManifest.FileStat Unchanged = Disk(
        ("/srv/csgo/maps/de_x_dir.vpk", 273, 1700000000), ("/srv/csgo/maps/de_x_000.vpk", 3000002, 1700000001));

    // ---- which bake is this map -----------------------------------------------------------

    private static readonly string[] Island =
    [
        RowLine("workshop/3113300441", "de_island"),   // winter
        RowLine("workshop/3500198546", "de_island"),   // summer
    ];

    private static readonly string[] Nuke =
    [
        RowLine("standard", "de_nuke"),
        RowLine("workshop/3253703883", "de_nuke"),
    ];

    [Fact]
    public void SingleIdentity_IsSelectedWithoutAnAddonName()
    {
        var selection = BakeManifest.Select(Rows(RowLine("workshop/3070226055", "de_toscan_d")), "DE_TOSCAN_D", NoIds);
        Assert.Equal("workshop/3070226055", selection.Row?.Identity);
    }

    [Theory]
    [InlineData("3113300441")]
    [InlineData("3500198546")]
    public void TwoWorkshopVariants_AreToldApartByTheActiveItem(string active)
    {
        var selection = BakeManifest.Select(Rows(Island), "de_island", [active]);
        Assert.Equal("workshop/" + active, selection.Row?.Identity);
        Assert.Equal($"workshop/{active}/de_island.bvh8", selection.Row?.BakePath);
    }

    [Fact]
    public void TwoWorkshopVariants_WithoutAnActiveItem_SelectNothing()
    {
        var selection = BakeManifest.Select(Rows(Island), "de_island", NoIds);
        Assert.Null(selection.Row);
        Assert.True(selection.MapKnown);
        Assert.Contains("workshop/3113300441, workshop/3500198546", selection.Reason);
        Assert.Contains("could not be established", selection.Reason);
    }

    [Fact]
    public void StandardAndWorkshopCopy_WithTheWorkshopItemActive_SelectsTheWorkshopBake()
        => Assert.Equal("workshop/3253703883", BakeManifest.Select(Rows(Nuke), "de_nuke", ["3253703883"]).Row?.Identity);

    [Fact]
    public void StandardAndWorkshopCopy_WithoutAnActiveItem_SelectNothing()
    {
        // No addon reported is "not known", not "the standard map": picking standard/ here
        // would gate a workshop de_nuke against the game's walls whenever the event is missing.
        var selection = BakeManifest.Select(Rows(Nuke), "de_nuke", NoIds);
        Assert.Null(selection.Row);
        Assert.Contains("standard, workshop/3253703883", selection.Reason);
    }

    [Fact]
    public void ActiveItemWithoutABake_DoesNotFallBackToAnotherIdentity()
    {
        // The server runs a workshop de_nuke that has not been baked; the standard bake of
        // the same name is a different map.
        var selection = BakeManifest.Select(Rows(RowLine("standard", "de_nuke")), "de_nuke", ["999"]);
        Assert.Null(selection.Row);
        Assert.Contains("999", selection.Reason);
        Assert.Contains("no bake of this map", selection.Reason);
    }

    [Theory]
    [InlineData("failed", "unsupported-format")]   // tried, never succeeded
    [InlineData("unbaked", "not-attempted")]       // the run named only the other variant
    [InlineData("unbaked", "skip-maps.txt")]       // left out on purpose
    [InlineData("ambiguous", "duplicate-in-identity")]
    [InlineData("unlisted", "container-not-listed")]
    public void VariantWithoutABake_StillMakesTheNameShared(string status, string failure)
    {
        // Summer baked, winter did not: winter is still a map this name could be, so summer
        // must not be taken for the only de_island.
        var rows = Rows(
            RowLine("workshop/3113300441", "de_island", status, failure, goodSources: "-", goodCrc: "-", bakePath: "-"),
            RowLine("workshop/3500198546", "de_island"));
        var selection = BakeManifest.Select(rows, "de_island", NoIds);
        Assert.Null(selection.Row);
        Assert.Contains("workshop/3113300441, workshop/3500198546", selection.Reason);

        // Named by the server, the unbaked variant is selected — and has nothing to load.
        var winter = BakeManifest.Select(rows, "de_island", ["3113300441"]).Row!;
        Assert.Equal("workshop/3113300441", winter.Identity);
        Assert.Null(BakeManifest.BakeFile("/bakes", winter));
        Assert.False(BakeManifest.Verify(winter, Crc, Unchanged).Verified);
        // The baked variant is unaffected.
        Assert.Equal("workshop/3500198546", BakeManifest.Select(rows, "de_island", ["3500198546"]).Row?.Identity);
    }

    [Fact]
    public void FailedStandardBake_DoesNotMakeTheWorkshopCopyTheOnlyOne()
    {
        var rows = Rows(
            RowLine("standard", "de_nuke", "failed", "vrf-error", goodSources: "-", goodCrc: "-", bakePath: "-"),
            RowLine("workshop/3253703883", "de_nuke"));
        Assert.Null(BakeManifest.Select(rows, "de_nuke", NoIds).Row);
    }

    [Fact]
    public void VariantWhoseContainerIsGone_NoLongerCounts()
    {
        // The winter item was removed from the server: its row stays for the history, but it
        // cannot be the loaded map any more.
        var rows = Rows(
            RowLine("workshop/3113300441", "de_island", "orphan", "not-in-cache"),
            RowLine("workshop/3500198546", "de_island"));
        Assert.Equal("workshop/3500198546", BakeManifest.Select(rows, "de_island", NoIds).Row?.Identity);
    }

    [Fact]
    public void SeveralMountedItems_PickTheOneHoldingTheMap()
        => Assert.Equal("workshop/3500198546",
            BakeManifest.Select(Rows(Island), "de_island", ["111", "3500198546"]).Row?.Identity);

    [Fact]
    public void SeveralMountedItemsHoldingTheMap_SelectNothing()
        => Assert.Null(BakeManifest.Select(Rows(Island), "de_island", ["3113300441", "3500198546"]).Row);

    [Fact]
    public void OneWorkshopItemWithSeveralMaps_EachMapHasItsOwnBake()
    {
        var rows = Rows(RowLine("workshop/777", "de_one"), RowLine("workshop/777", "de_two"));
        Assert.Equal("workshop/777/de_two.bvh8", BakeManifest.Select(rows, "de_two", ["777"]).Row?.BakePath);
        Assert.Equal("workshop/777/de_one.bvh8", BakeManifest.Select(rows, "de_one", NoIds).Row?.BakePath);
    }

    [Fact]
    public void UnknownMap_IsNotKnownToTheManifest()
    {
        var selection = BakeManifest.Select(Rows(Nuke), "de_unknown", NoIds);
        Assert.Null(selection.Row);
        Assert.False(selection.MapKnown);
    }

    [Theory]
    [InlineData("3113300441", new[] { "3113300441" })]
    [InlineData("3113300441,3500198546", new[] { "3113300441", "3500198546" })]
    [InlineData(" 3113300441 ; 3113300441 ", new[] { "3113300441" })]
    [InlineData("", new string[0])]
    [InlineData(null, new string[0])]
    [InlineData("de_island", new string[0])]
    public void WorkshopIds_AreReadFromTheAddonName(string? addon, string[] expected)
        => Assert.Equal(expected, BakeManifest.WorkshopIds(addon));

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("/abs/de_x.bvh8")]
    [InlineData("standard//de_x.bvh8")]
    [InlineData("-")]
    public void BakePathOutsideTheBakesFolder_IsRefused(string bakePath)
        => Assert.Null(BakeManifest.BakeFile("/bakes", Rows(RowLine("standard", "de_x", bakePath: bakePath))[0]));

    [Fact]
    public void BakePath_ResolvesInsideTheBakesFolder()
        => Assert.Equal(Path.Combine("/bakes", "workshop", "777", "de_one.bvh8"),
            BakeManifest.BakeFile("/bakes", Rows(RowLine("workshop/777", "de_one"))[0]));

    // ---- does it still describe the files on disk -----------------------------------------

    [Fact]
    public void UnchangedSources_Verify()
    {
        var verdict = BakeManifest.Verify(One(), Crc, Unchanged);
        Assert.True(verdict.Verified, verdict.Reason);
    }

    [Fact]
    public void ChangedSegment_IsStale()
    {
        // Only the multipart data segment changed — the directory file is byte-for-byte the same.
        var disk = Disk(("/srv/csgo/maps/de_x_dir.vpk", 273, 1700000000), ("/srv/csgo/maps/de_x_000.vpk", 3000002, 1800000000));
        var verdict = BakeManifest.Verify(One(), Crc, disk);
        Assert.False(verdict.Verified);
        Assert.Contains("de_x_000.vpk changed", verdict.Reason);
    }

    [Fact]
    public void MissingSource_IsStale()
    {
        var verdict = BakeManifest.Verify(One(), Crc, Disk(("/srv/csgo/maps/de_x_dir.vpk", 273, 1700000000)));
        Assert.False(verdict.Verified);
        Assert.Contains("is gone", verdict.Reason);
    }

    [Fact]
    public void FailedRebakeOfUnchangedMap_KeepsTheLastValidBake()
    {
        // A tool upgrade broke the rebake but the map itself did not change: the published
        // bake still describes it.
        var verdict = BakeManifest.Verify(One(status: "failed", failure: "vrf-error"), Crc, Unchanged);
        Assert.True(verdict.Verified, verdict.Reason);
    }

    [Fact]
    public void FailedRebakeOfChangedMap_NamesTheFailure()
    {
        var disk = Disk(("/srv/csgo/maps/de_x_dir.vpk", 999, 1800000000), ("/srv/csgo/maps/de_x_000.vpk", 3000002, 1700000001));
        var verdict = BakeManifest.Verify(One(status: "failed", failure: "unsupported-format"), Crc, disk);
        Assert.False(verdict.Verified);
        Assert.Contains("unsupported-format", verdict.Reason);
    }

    [Fact]
    public void NeverBaked_IsUnverified()
    {
        var verdict = BakeManifest.Verify(
            One(status: "failed", failure: "unsupported-format", goodSources: "-", goodCrc: "-"), Crc, Unchanged);
        Assert.False(verdict.Verified);
        Assert.Contains("no bake was ever verified", verdict.Reason);
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("orphan")]
    [InlineData("unbaked")]
    [InlineData("something-new")]
    public void UntrustedStatuses_AreUnverified(string status)
        => Assert.False(BakeManifest.Verify(One(status: status), Crc, Unchanged).Verified);

    [Fact]
    public void BakeFileFromAnotherVersion_IsUnverified()
    {
        // The .bvh8 on disk is not the one the manifest row was written for (hand-copied file).
        var verdict = BakeManifest.Verify(One(), 0xdeadbeef, Unchanged);
        Assert.False(verdict.Verified);
        Assert.Contains("0xdeadbeef", verdict.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("de_x\t1:2")]
    [InlineData("#osac-bake-manifest v2")]
    public void UnknownFormat_IsNotRead(string firstLine)
        => Assert.Null(BakeManifest.Parse(new[] { firstLine }, out _));

    [Theory]
    [InlineData("de_x_dir.vpk|273")]
    [InlineData("de_x_dir.vpk|abc|1700000000")]
    [InlineData("../../etc/passwd|1|1")]
    public void MalformedSources_AreUnverified(string sources)
        => Assert.False(BakeManifest.Verify(One(goodSources: sources), Crc, Unchanged).Verified);

    [Fact]
    public void MissingManifestFile_IsNotRead()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())).FullName;
        Assert.Null(BakeManifest.Read(dir, out string error));
        Assert.Contains("no bake-manifest.tsv", error);
    }

    [Fact]
    public void StatFile_MatchesWhatTheBakeScriptRecords()
    {
        // bake-maps.sh fingerprints sources with `stat -c '%s|%Y'`; the plugin must read the
        // same two numbers or every bake would look stale.
        if (!OperatingSystem.IsLinux()) return;
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllText(path, "map data");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 19, 6, 0, 0, 750, DateTimeKind.Utc));
        using var process = Process.Start(new ProcessStartInfo("stat", $"-c %s|%Y {path}") { RedirectStandardOutput = true })!;
        string shell = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        var stat = BakeManifest.StatFile(path)!.Value;
        Assert.Equal(shell, $"{stat.Size}|{stat.MtimeUnix}");
        Assert.Null(BakeManifest.StatFile(path + ".missing"));
    }
}

public class DemoMapIdentityTests
{
    /// <summary>A demo file's first bytes: magic, two offsets, then the DEM_FileHeader command.</summary>
    private static byte[] Demo(string map, string? addons, bool gzip = false)
    {
        static void Varint(Stream s, ulong v) { while (v >= 0x80) { s.WriteByte((byte)(v | 0x80)); v >>= 7; } s.WriteByte((byte)v); }
        static void Str(Stream s, int field, string text)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            Varint(s, (ulong)(field << 3 | 2)); Varint(s, (ulong)bytes.Length); s.Write(bytes);
        }
        var header = new MemoryStream();
        Str(header, 1, "PBDEMS2\0");
        Varint(header, 2 << 3); Varint(header, 14000);          // network_protocol (varint)
        Str(header, 3, "a server");
        Str(header, 5, map);
        if (addons is not null) Str(header, 10, addons);
        Str(header, 11, "valve_demo_2");
        var file = new MemoryStream();
        file.Write("PBDEMS2\0"u8); file.Write(new byte[8]);
        Varint(file, 1); Varint(file, 0xffffffff); Varint(file, (ulong)header.Length); // kind, tick -1, size
        file.Write(header.ToArray());
        file.Write(new byte[64]);
        if (!gzip) return file.ToArray();
        var packed = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionMode.Compress))
            gz.Write(file.ToArray());
        return packed.ToArray();
    }

    [Fact]
    public void WorkshopDemo_NamesItsItem()
    {
        var identity = DemoMapIdentity.TryRead(new MemoryStream(Demo("de_island", "3113300441")))!;
        Assert.Equal("de_island", identity.MapName);
        Assert.Equal(new[] { "3113300441" }, identity.WorkshopIds);
    }

    [Fact]
    public void StandardDemo_HasNoItem()
    {
        var identity = DemoMapIdentity.TryRead(new MemoryStream(Demo("de_mirage", null)))!;
        Assert.Equal("de_mirage", identity.MapName);
        Assert.Empty(identity.WorkshopIds);
    }

    [Fact]
    public void GzippedDemoFile_IsRead()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dem.gz");
        File.WriteAllBytes(path, Demo("de_island", "3500198546", gzip: true));
        Assert.Equal("3500198546", DemoMapIdentity.TryRead(path)?.Addons);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18 })]
    public void NotADemo_IsNull(byte[] bytes)
        => Assert.Null(DemoMapIdentity.TryRead(new MemoryStream(bytes)));

    // ---- finding the bake for a demo ------------------------------------------------------

    private static string Bakes(params string[] files)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())).FullName;
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, file))!);
            File.WriteAllText(Path.Combine(dir, file), "bake");
        }
        return dir;
    }

    [Fact]
    public void DemoOfOneVariant_GetsThatVariantsBake()
    {
        var dir = Bakes("workshop/3113300441/de_island.bvh8", "workshop/3500198546/de_island.bvh8");
        Assert.EndsWith(Path.Combine("3500198546", "de_island.bvh8"),
            BakeManifest.FindForDemo(dir, "de_island", ["3500198546"], out _));
        Assert.EndsWith(Path.Combine("3113300441", "de_island.bvh8"),
            BakeManifest.FindForDemo(dir, "de_island", ["3113300441"], out _));
    }

    [Fact]
    public void DemoWithSeveralAddons_MatchesTheOneHoldingTheMap()
    {
        // The first addon in the header is not necessarily the map.
        var dir = Bakes("workshop/3500198546/de_island.bvh8");
        Assert.NotNull(BakeManifest.FindForDemo(dir, "de_island", ["111", "3500198546"], out _));
    }

    [Fact]
    public void WorkshopDemo_NeverGetsTheStandardBake()
    {
        var dir = Bakes("standard/de_nuke.bvh8", "workshop/1/de_other.bvh8");
        Assert.Null(BakeManifest.FindForDemo(dir, "de_nuke", ["3253703883"], out string note));
        Assert.Contains("3253703883", note);
    }

    [Fact]
    public void StandardDemo_GetsTheStandardBake()
    {
        var dir = Bakes("standard/de_nuke.bvh8", "workshop/3253703883/de_nuke.bvh8");
        Assert.EndsWith(Path.Combine("standard", "de_nuke.bvh8"), BakeManifest.FindForDemo(dir, "de_nuke", [], out _));
    }

    [Fact]
    public void OldFlatFolder_StillWorks_AndSaysIdentityIsUnchecked()
    {
        var dir = Bakes("de_island.bvh8");
        Assert.EndsWith("de_island.bvh8", BakeManifest.FindForDemo(dir, "de_island", ["3500198546"], out string note));
        Assert.Contains("NOT checked", note);
    }

    [Fact]
    public void Manifest_DecidesWhenPresent()
    {
        var dir = Bakes("standard/de_nuke.bvh8", "workshop/3253703883/de_nuke.bvh8");
        File.WriteAllLines(Path.Combine(dir, BakeManifest.FileName),
        [
            "#osac-bake-manifest v3",
            "standard\tde_nuke\tok\t-\t/c\ts\tt\ts\t0x1\tt\t2026-12-19\t/c\tstandard/de_nuke.bvh8",
            "workshop/3253703883\tde_nuke\tok\t-\t/c\ts\tt\ts\t0x2\tt\t2026-12-19\t/c\tworkshop/3253703883/de_nuke.bvh8",
        ]);
        Assert.EndsWith(Path.Combine("3253703883", "de_nuke.bvh8"), BakeManifest.FindForDemo(dir, "de_nuke", ["3253703883"], out _));
        Assert.EndsWith(Path.Combine("standard", "de_nuke.bvh8"), BakeManifest.FindForDemo(dir, "de_nuke", [], out _));
        Assert.Null(BakeManifest.FindForDemo(dir, "de_nuke", ["999"], out _));
    }
}
