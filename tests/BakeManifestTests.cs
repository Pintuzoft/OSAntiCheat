using System.Diagnostics;
using OSAntiCheat.Visibility;
using Xunit;

namespace OSAntiCheat.Tests;

public class BakeManifestTests
{
    private const uint Crc = 0x15e98d89;
    private const string Multi = "de_x_dir.vpk|273|1700000000;de_x_000.vpk|3000002|1700000001";

    private static string[] Manifest(string status = "ok", string failure = "-", string goodSources = Multi,
        string goodCrc = "0x15e98d89", string container = "/srv/csgo/maps/de_x_dir.vpk") =>
    [
        "#osac-bake-manifest v2",
        "#map\tstatus\tclass\tcontainer\tworkshop_id\tattempt_sources\tattempt_tools\tgood_sources\tgood_crc32\tgood_tools\tgood_date\tgood_container",
        "de_other\tok\t-\t/srv/o.vpk\t-\to.vpk|1|1\tt\to.vpk|1|1\t0x00000001\tt\t2026-12-01\t/srv/o.vpk",
        $"de_x\t{status}\t{failure}\t{container}\t3070226055\tattempt\ttools\t{goodSources}\t{goodCrc}\ttools\t2026-12-19\t{container}",
    ];

    private static BakeManifest.FileStat Disk(params (string Path, long Size, long Mtime)[] files) =>
        path => files.Where(f => f.Path == path).Select(f => ((long, long)?)(f.Size, f.Mtime)).FirstOrDefault();

    private static readonly BakeManifest.FileStat Unchanged = Disk(
        ("/srv/csgo/maps/de_x_dir.vpk", 273, 1700000000), ("/srv/csgo/maps/de_x_000.vpk", 3000002, 1700000001));

    [Fact]
    public void UnchangedSources_Verify()
    {
        var verdict = BakeManifest.Verify(Manifest(), "de_x", Crc, Unchanged);
        Assert.True(verdict.Verified, verdict.Reason);
    }

    [Fact]
    public void MapNameLookup_IgnoresCase()
        => Assert.True(BakeManifest.Verify(Manifest(), "DE_X", Crc, Unchanged).Verified);

    [Fact]
    public void ChangedSegment_IsStale()
    {
        // Only the multipart data segment changed — the directory file is byte-for-byte the same.
        var disk = Disk(("/srv/csgo/maps/de_x_dir.vpk", 273, 1700000000), ("/srv/csgo/maps/de_x_000.vpk", 3000002, 1800000000));
        var verdict = BakeManifest.Verify(Manifest(), "de_x", Crc, disk);
        Assert.False(verdict.Verified);
        Assert.Contains("de_x_000.vpk changed", verdict.Reason);
    }

    [Fact]
    public void MissingSource_IsStale()
    {
        var verdict = BakeManifest.Verify(Manifest(), "de_x", Crc, Disk(("/srv/csgo/maps/de_x_dir.vpk", 273, 1700000000)));
        Assert.False(verdict.Verified);
        Assert.Contains("is gone", verdict.Reason);
    }

    [Fact]
    public void FailedRebakeOfUnchangedMap_KeepsTheLastValidBake()
    {
        // A tool upgrade broke the rebake but the map itself did not change: the published
        // bake still describes it.
        var verdict = BakeManifest.Verify(Manifest(status: "failed", failure: "vrf-error"), "de_x", Crc, Unchanged);
        Assert.True(verdict.Verified, verdict.Reason);
    }

    [Fact]
    public void FailedRebakeOfChangedMap_NamesTheFailure()
    {
        var disk = Disk(("/srv/csgo/maps/de_x_dir.vpk", 999, 1800000000), ("/srv/csgo/maps/de_x_000.vpk", 3000002, 1700000001));
        var verdict = BakeManifest.Verify(Manifest(status: "failed", failure: "unsupported-format"), "de_x", Crc, disk);
        Assert.False(verdict.Verified);
        Assert.Contains("unsupported-format", verdict.Reason);
    }

    [Fact]
    public void NeverBaked_IsUnverified()
    {
        var verdict = BakeManifest.Verify(
            Manifest(status: "failed", failure: "unsupported-format", goodSources: "-", goodCrc: "-"), "de_x", Crc, Unchanged);
        Assert.False(verdict.Verified);
        Assert.Contains("no bake was ever verified", verdict.Reason);
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("orphan")]
    [InlineData("something-new")]
    public void UntrustedStatuses_AreUnverified(string status)
        => Assert.False(BakeManifest.Verify(Manifest(status: status), "de_x", Crc, Unchanged).Verified);

    [Fact]
    public void BakeFileFromAnotherVersion_IsUnverified()
    {
        // The .bvh8 on disk is not the one the manifest row was written for (hand-copied file).
        var verdict = BakeManifest.Verify(Manifest(), "de_x", 0xdeadbeef, Unchanged);
        Assert.False(verdict.Verified);
        Assert.Contains("0xdeadbeef", verdict.Reason);
    }

    [Fact]
    public void UnknownMap_IsUnverified()
        => Assert.False(BakeManifest.Verify(Manifest(), "de_unknown", Crc, Unchanged).Verified);

    [Theory]
    [InlineData("")]
    [InlineData("de_x\t1:2")]
    [InlineData("#osac-bake-manifest v3")]
    public void UnknownFormat_IsUnverified(string firstLine)
        => Assert.False(BakeManifest.Verify(new[] { firstLine }, "de_x", Crc, Unchanged).Verified);

    [Theory]
    [InlineData("de_x_dir.vpk|273")]
    [InlineData("de_x_dir.vpk|abc|1700000000")]
    [InlineData("../../etc/passwd|1|1")]
    public void MalformedSources_AreUnverified(string sources)
        => Assert.False(BakeManifest.Verify(Manifest(goodSources: sources), "de_x", Crc, Unchanged).Verified);

    [Fact]
    public void MissingManifestFile_IsUnverified()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())).FullName;
        Assert.False(BakeManifest.Verify(dir, "de_x", Crc).Verified);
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
