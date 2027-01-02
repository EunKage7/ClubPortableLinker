using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Правила «куда собрать» и проверки назначения.
public class PackageOpsTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "cpl-ops-" + Guid.NewGuid().ToString("N"));

    public PackageOpsTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { Directory.Delete(_temp, true); } catch { }
    }

    [Fact]
    public void SafeFolderName_ReplacesInvalidChars_AndFallsBack()
    {
        Assert.Equal("Steam_ Beta", PackageOps.SafeFolderName(" Steam: Beta "));
        Assert.Equal("PortableApp", PackageOps.SafeFolderName("   "));
    }

    [Fact]
    public void BuildPackageDestination_AddsNameSubfolder_Once()
    {
        var baseDir = Path.Combine(_temp, "Programs");
        Assert.Equal(Path.Combine(baseDir, "Steam"), PackageOps.BuildPackageDestination(baseDir, "Steam"));
        // Уже выбрана папка с именем программы — второй раз не добавляем.
        Assert.Equal(Path.Combine(baseDir, "Steam"), PackageOps.BuildPackageDestination(Path.Combine(baseDir, "Steam"), "steam"));
        // Без названия — берём выбранную папку как есть.
        Assert.Equal(baseDir, PackageOps.BuildPackageDestination(baseDir, ""));
    }

    [Fact]
    public void IsSameOrInside_CatchesNestedAndEqual_NotSiblingsWithPrefix()
    {
        var src = Path.Combine(_temp, "App");
        Assert.True(PackageOps.IsSameOrInside(src, src));
        Assert.True(PackageOps.IsSameOrInside(Path.Combine(src, "Pkg"), src));
        Assert.False(PackageOps.IsSameOrInside(Path.Combine(_temp, "App2"), src));
    }

    [Fact]
    public void InspectDestination_DistinguishesEmptyForeignAndMissing()
    {
        var missing = Path.Combine(_temp, "nope");
        Assert.Equal(PackageOps.DestinationState.Empty, PackageOps.InspectDestination(missing));
        var empty = Directory.CreateDirectory(Path.Combine(_temp, "empty")).FullName;
        Assert.Equal(PackageOps.DestinationState.Empty, PackageOps.InspectDestination(empty));
        var foreign = Directory.CreateDirectory(Path.Combine(_temp, "foreign")).FullName;
        File.WriteAllText(Path.Combine(foreign, "x.txt"), "x");
        Assert.Equal(PackageOps.DestinationState.ForeignData, PackageOps.InspectDestination(foreign));
    }

    [Fact]
    public void NearestExisting_WalksUpToExistingFolder()
    {
        var deep = Path.Combine(_temp, "a", "b", "c");
        Assert.Equal(Path.GetFullPath(_temp), PackageOps.NearestExisting(deep));
        Assert.Null(PackageOps.NearestExisting(""));
    }

    [Fact]
    public void IsInstallerUrl_OnlyHttp()
    {
        Assert.True(PackageOps.IsInstallerUrl("https://example.com/setup.exe"));
        Assert.False(PackageOps.IsInstallerUrl(@"C:\setup.exe"));
        Assert.False(PackageOps.IsInstallerUrl("ftp://example.com/setup.exe"));
    }

    [Fact]
    public void DefaultDestination_IsProgramsOnDisk()
    {
        Assert.Equal(Path.Combine(@"D:\", "Programs", "Epic Games"), PackageOps.DefaultDestination("Epic Games", @"D:\"));
    }

    [Theory]
    [InlineData("Run.bat")]
    [InlineData("Run.cmd")]
    public void Shortcuts_of_all_packages_keep_foreign_ones(string run)
    {
        var desktop = Directory.CreateDirectory(Path.Combine(_temp, "desk")).FullName;
        var root = Directory.CreateDirectory(Path.Combine(_temp, "Prog & [1]")).FullName;
        File.WriteAllText(Path.Combine(root, run), "@echo off");
        ConfigStore.SavePackage(root, new PortableConfig { Profiles = [new AppProfile { Name = "Моя программа", PortableRoot = root }] });
        var log = new List<string>();

        Assert.True(PackageOps.CreateDesktopShortcuts([root], log.Add, desktop), string.Join("\n", log));
        Assert.True(PackageOps.CreateDesktopShortcuts([root], log.Add, desktop));   // повтор второго ярлыка не заводит
        var lnk = Assert.Single(Directory.GetFiles(desktop));
        Assert.Equal(Path.Combine(root, run), PackageOps.ShortcutTarget(lnk), ignoreCase: true);

        // Под тем же именем ярлык другой программы — остаётся как был.
        var other = Directory.CreateDirectory(Path.Combine(_temp, "other")).FullName;
        File.WriteAllText(Path.Combine(other, run), "@echo off");
        PackageOps.CreateDesktopShortcut(new AppProfile { Name = "Моя программа", PortableRoot = other }, out _, desktop);
        Assert.Equal(Path.Combine(root, run), PackageOps.ShortcutTarget(lnk), ignoreCase: true);
        Assert.Equal(2, Directory.GetFiles(desktop).Length);
    }
}
