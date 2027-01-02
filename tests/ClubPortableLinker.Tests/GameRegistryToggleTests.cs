using ClubPortableLinker;
using Xunit;

namespace ClubPortableLinker.Tests;

// Снятая галочка игры должна выключать её reg: Run.bat импортирует все *.reg глобом,
// поэтому reg выключенной игры уходят в *.reg.off, а включение возвращает имена.
public sealed class GameRegistryToggleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cpl-toggle-" + Guid.NewGuid().ToString("N"));
    private readonly string _games;

    public GameRegistryToggleTests()
    {
        _games = Path.Combine(_root, ".portable", "Registry", "Games");
        Directory.CreateDirectory(_games);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Touch(params string[] parts)
    {
        var path = Path.Combine(new[] { _root }.Concat(parts).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "Windows Registry Editor Version 5.00\r\n");
        return path;
    }

    private AppProfile Profile(params GameModule[] games) => new()
    {
        Name = "Ubisoft Connect",
        PortableRoot = _root,
        Games = games.ToList()
    };

    [Fact]
    public void Disabled_game_reg_goes_off_and_comes_back_when_enabled()
    {
        var listed = Touch(".portable", "Registry", "Games", "AC__1875.reg");
        var unlisted = Touch(".portable", "Registry", "Games", "AC", "AC__Uninstall.reg");
        var other = Touch(".portable", "Registry", "Games", "Other__1.reg");
        var platform = Touch(".portable", "Registry", "Ubisoft Connect__HKCU_Ubisoft.reg");
        var game = new GameModule { Name = "AC", Enabled = false, RegistryFiles = [@"{portableRoot}\.portable\Registry\Games\AC__1875.reg"] };
        var otherGame = new GameModule { Name = "Other", Enabled = true, RegistryFiles = [@"{portableRoot}\.portable\Registry\Games\Other__1.reg"] };
        var profile = Profile(game, otherGame);

        Assert.Equal(2, GameRegistryToggle.Apply(profile, _ => { }));
        Assert.False(File.Exists(listed));
        Assert.True(File.Exists(listed + ".off"));
        Assert.False(File.Exists(unlisted));
        Assert.True(File.Exists(unlisted + ".off"));
        // Соседи по общей папке Games и reg самой платформы не тронуты.
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(platform));
        // Глоб *.reg (как в Run.bat) выключенную игру больше не видит.
        Assert.DoesNotContain(Directory.EnumerateFiles(_root, "*.reg", SearchOption.AllDirectories), f => f.Contains(@"\AC"));

        game.Enabled = true;
        Assert.Equal(2, GameRegistryToggle.Apply(profile, _ => { }));
        Assert.True(File.Exists(listed));
        Assert.True(File.Exists(unlisted));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.off", SearchOption.AllDirectories));
    }

    [Fact]
    public void Repeated_apply_is_a_no_op()
    {
        Touch(".portable", "Registry", "Games", "AC__1875.reg");
        var profile = Profile(new GameModule { Name = "AC", Enabled = false, RegistryFiles = [@"{portableRoot}\.portable\Registry\Games\AC__1875.reg"] });
        Assert.Equal(1, GameRegistryToggle.Apply(profile, _ => { }));
        Assert.Equal(0, GameRegistryToggle.Apply(profile, _ => { }));
    }

    [Fact]
    public void Fresh_reg_wins_over_stale_off_copy()
    {
        var reg = Touch(".portable", "Registry", "Games", "AC__1875.reg");
        File.WriteAllText(reg + ".off", "old");
        var profile = Profile(new GameModule { Name = "AC", Enabled = true, RegistryFiles = [@"{portableRoot}\.portable\Registry\Games\AC__1875.reg"] });
        GameRegistryToggle.Apply(profile, _ => { });
        Assert.True(File.Exists(reg));
        Assert.False(File.Exists(reg + ".off"));
        Assert.NotEqual("old", File.ReadAllText(reg));
    }

    [Fact]
    public void Files_outside_package_registry_are_never_touched()
    {
        var outside = Path.Combine(_root, "Data", "evil.reg");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.WriteAllText(outside, "x");
        var profile = Profile(new GameModule { Name = "..", Enabled = false, RegistryFiles = [outside, @"{portableRoot}\.portable\Registry\Games\..\..\..\Data\evil.reg"] });
        GameRegistryToggle.Apply(profile, _ => { });
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void Off_files_are_not_registry_files_for_run_bat()
    {
        var reg = Touch(".portable", "Registry", "Games", "AC__1875.reg");
        File.Move(reg, reg + ".off");
        Assert.DoesNotContain(PackageTrust.RegistryFilesImportedByRunBat(_root), f => f.EndsWith(".off", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Disabled_game_is_not_a_staleness_finding()
    {
        var profile = Profile(new GameModule { Name = "AC", Enabled = false, RegistryFiles = [@"{portableRoot}\.portable\Registry\Games\AC__1875.reg"] });
        Assert.Empty(GameStalenessCheck.Analyze(profile));
    }
}
