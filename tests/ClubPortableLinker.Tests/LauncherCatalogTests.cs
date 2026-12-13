using ClubPortableLinker;
using Xunit;

public class LauncherCatalogTests
{
    [Fact]
    public void Names_are_unique()
    {
        var dupes = LauncherCatalog.All.GroupBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.Empty(dupes);
    }

    [Fact]
    public void Every_launcher_has_hint_and_dirs()
    {
        foreach (var l in LauncherCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(l.Hint), l.Name);
            Assert.NotEmpty(l.DefaultDirs);
        }
    }

    [Theory]
    [InlineData("HoYoPlay")]
    [InlineData("Gaijin.net")]
    [InlineData("TLauncher")]
    [InlineData("GameLoop")]
    [InlineData("EVE Online")]
    [InlineData("Minecraft Launcher")]
    [InlineData("Delta Force")]
    [InlineData("Arena Breakout Infinite")]
    [InlineData("Kuro (Wuthering Waves)")]
    [InlineData("NetEase (Once Human)")]
    [InlineData("Pearl Abyss (Black Desert)")]
    [InlineData("Astrum (Warface RU)")]
    [InlineData("NextRP")]
    [InlineData("Majestic")]
    [InlineData("BFME All in One")]
    [InlineData("ICCup")]
    [InlineData("Roblox")]
    [InlineData("Discord")]
    public void Club_list_is_in_catalog_with_notes(string name)
    {
        var l = LauncherCatalog.All.Single(x => x.Name == name);
        Assert.False(string.IsNullOrWhiteSpace(l.Notes));
    }

    [Fact]
    public void Marker_file_rejects_unfinished_install()
    {
        var dir = Directory.CreateTempSubdirectory("cpl-cat-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "pc_id.dat"), "x");
            var l = new KnownLauncher("X", "x", [dir], MarkerFile: "wgc.exe");
            Assert.Null(LauncherCatalog.TryLocate(l));
            File.WriteAllText(Path.Combine(dir, "wgc.exe"), "");
            Assert.Equal(dir, LauncherCatalog.TryLocate(l));
        }
        finally { Directory.Delete(dir, true); }
    }
}
