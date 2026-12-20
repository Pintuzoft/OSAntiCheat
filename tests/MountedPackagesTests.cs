using OSAntiCheat.Visibility;
using Xunit;
using Origin = OSAntiCheat.Visibility.MountedPackages.Origin;

namespace OSAntiCheat.Tests;

/// <summary>
/// The paths are the ones the live server's process held open on 2026-12-20, three seconds
/// into each of the test maps (OSMapProbe 0.1.2).
/// </summary>
public class MountedPackagesTests
{
    private const string Game = "/home/cs2/serverfiles/game";
    private const string Workshop = Game + "/bin/linuxsteamrt64/steamapps/workshop/content/730";

    // Open on every map: the game's own packages and the shared intro prefabs.
    private static readonly string[] Always =
    [
        Game + "/csgo/pak01_000.vpk",
        Game + "/csgo/shaders_vulkan_dir.vpk",
        Game + "/csgo/maps/prefabs/misc/end_of_match.vpk",
        Game + "/csgo/maps/prefabs/misc/team_select.vpk",
        Game + "/csgo/maps/prefabs/misc/terrorist_team_intro.vpk",
    ];

    private static MountedPackages.Identity Identify(string map, params string[] open) =>
        MountedPackages.Identify([.. Always, .. open], map);

    [Fact]
    public void WinterAndSummerIsland_AreToldApart()
    {
        var winter = Identify("de_island", Workshop + "/3113300441/3113300441_000.vpk", Workshop + "/3113300441/3113300441_004.vpk");
        var summer = Identify("de_island", Workshop + "/3500198546/3500198546_000.vpk", Workshop + "/3500198546/3500198546_001.vpk",
            Workshop + "/3500198546/3500198546_008.vpk");
        Assert.Equal(Origin.Workshop, winter.Origin);
        Assert.Equal(["3113300441"], winter.WorkshopIds);
        Assert.Equal(["3500198546"], summer.WorkshopIds);
        Assert.False(winter.SameAs(summer));
    }

    [Fact]
    public void SingleFileWorkshopItem_IsRead()
    {
        var identity = Identify("de_nuke_night", Workshop + "/3253703883/3253703883.vpk");
        Assert.Equal(Origin.Workshop, identity.Origin);
        Assert.Equal(["3253703883"], identity.WorkshopIds);
    }

    [Fact]
    public void StandardMap_IsProvenByItsOwnPackage()
    {
        var identity = Identify("de_nuke", Game + "/csgo/maps/de_nuke.vpk", Game + "/csgo/maps/prefabs/de_nuke/de_nuke_skybox02.vpk");
        Assert.Equal(Origin.Standard, identity.Origin);
        Assert.Empty(identity.WorkshopIds);
    }

    [Fact]
    public void WorkshopCopyOfAStandardName_IsTheWorkshopMap()
    {
        // de_train from item 3070284539: the game's maps/de_train.vpk exists on disk but is not open.
        var identity = Identify("de_train", Workshop + "/3070284539/3070284539.vpk");
        Assert.Equal(Origin.Workshop, identity.Origin);
        Assert.Equal(["3070284539"], identity.WorkshopIds);
    }

    [Fact]
    public void NothingOpenYet_IsUnknown_NotStandard()
    {
        // What map start looked like for de_nuke, de_train and the winter de_island.
        var identity = Identify("de_nuke");
        Assert.Equal(Origin.Unknown, identity.Origin);
        Assert.Contains("neither", identity.Reason);
    }

    [Fact]
    public void AnotherMapsStandardPackage_ProvesNothingAboutThisOne()
    {
        Assert.Equal(Origin.Unknown, Identify("de_train", Game + "/csgo/maps/de_nuke.vpk").Origin);
    }

    [Fact]
    public void PrefabPackage_IsNotTheMap()
    {
        // maps/prefabs/de_nuke/de_nuke_skybox02.vpk must not read as the standard map "de_nuke_skybox02".
        Assert.Equal(Origin.Unknown, Identify("de_nuke_skybox02", Game + "/csgo/maps/prefabs/de_nuke/de_nuke_skybox02.vpk").Origin);
    }

    [Fact]
    public void WorkshopItemAndStandardPackageTogether_AreAmbiguous()
    {
        var identity = Identify("de_train", Workshop + "/3070284539/3070284539.vpk", Game + "/csgo/maps/de_train.vpk");
        Assert.Equal(Origin.Unknown, identity.Origin);
        Assert.Contains("both", identity.Reason);
    }

    [Fact]
    public void TwoMountedItems_AreBothReported()
    {
        var identity = Identify("de_island", Workshop + "/3113300441/3113300441_000.vpk", Workshop + "/3500198546/3500198546_000.vpk");
        Assert.Equal(Origin.Workshop, identity.Origin);
        Assert.Equal(["3113300441", "3500198546"], identity.WorkshopIds);
    }

    [Fact]
    public void NoFileList_IsUnknown()
    {
        var identity = MountedPackages.Identify(null, "de_nuke");
        Assert.Equal(Origin.Unknown, identity.Origin);
        Assert.Contains("cannot be listed", identity.Reason);
    }

    [Fact]
    public void MissingDescriptorFolder_ReadsAsNoList()
    {
        Assert.Null(MountedPackages.ReadOpenPackages(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())));
    }

    [Fact]
    public void OpenFileOfThisProcess_IsListed()
    {
        if (!Directory.Exists(MountedPackages.ProcDescriptors)) return; // Linux only
        string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(),
            "workshop", "content", "730", "3113300441")).FullName;
        string file = Path.Combine(dir, "3113300441_000.vpk");
        File.WriteAllBytes(file, [0]);
        using (File.OpenRead(file))
        {
            var identity = MountedPackages.Identify(MountedPackages.ReadOpenPackages(), "de_island");
            Assert.Equal(Origin.Workshop, identity.Origin);
            Assert.Equal(["3113300441"], identity.WorkshopIds);
        }
        Assert.Equal(Origin.Unknown, MountedPackages.Identify(MountedPackages.ReadOpenPackages(), "de_island").Origin);
    }

    [Fact]
    public void Readings_AgreeOnlyOnTheSameOriginAndItems()
    {
        var workshop = Identify("de_island", Workshop + "/3113300441/3113300441_000.vpk");
        Assert.True(workshop.SameAs(Identify("de_island", Workshop + "/3113300441/3113300441_004.vpk")));
        Assert.False(workshop.SameAs(null));
        Assert.False(workshop.SameAs(Identify("de_island")));
    }
}
