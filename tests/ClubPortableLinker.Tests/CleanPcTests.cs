using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Живые прогоны «чистый ПК» 2026-12-13:
//  • Rockstar: «Rockstar Service» не попадала в пакет — на чужом ПК лаунчер без службы.
//  • Roblox: плеер в Versions\version-<hash>, после обновления папка другая — Run.bat
//    запускал пустоту, а verify и --refresh-launcher такой формат не узнавали.
public class CleanPcTests
{
    [Fact]
    public void Service_line_registers_only_when_missing_and_escapes_batch_specials()
    {
        var line = AutoPortableBuilder.ServiceCreateLine(new AutoPortableBuilder.PackageService(
            "Rockstar Service", 16, 3,
            "\"C:\\Program Files\\Rockstar Games\\Launcher\\RockstarService.exe\"",
            "Rockstar Game Library Service", "LocalSystem"));

        Assert.StartsWith("sc query \"Rockstar Service\" >nul 2>nul || sc create \"Rockstar Service\"", line);
        Assert.Contains("type= own start= demand", line);
        Assert.Contains("binPath= \"\\\"C:\\Program Files\\Rockstar Games\\Launcher\\RockstarService.exe\\\"\"", line);
        Assert.Contains("obj= \"LocalSystem\"", line);
    }

    [Fact]
    public void Service_line_doubles_percent_and_drops_named_accounts()
    {
        var line = AutoPortableBuilder.ServiceCreateLine(new AutoPortableBuilder.PackageService(
            "Drv", 1, 2, "%SystemRoot%\\drv.sys", "Driver", ".\\someuser"));

        Assert.Contains("%%SystemRoot%%", line);
        Assert.Contains("type= kernel start= auto", line);
        Assert.DoesNotContain("obj=", line);
    }

    [Theory]
    [InlineData("version-d584fb6c717a43d9", true)]
    [InlineData("version-1", false)]
    [InlineData("versions", false)]
    [InlineData("version-zzzzzzzzzzzzzzzz", false)]
    public void Hash_version_segment(string segment, bool expected)
    {
        Assert.Equal(expected, PackageVerifier.IsHashVersionSegment(segment));
    }

    [Fact]
    public void Run_bat_follows_fresh_version_folder()
    {
        var bat = PortableEngine.VersionedExeResolver(
            @"%PORTABLE_ROOT%ProgramFiles\Roblox\Versions\version-d584fb6c717a43d9\RobloxPlayerBeta.exe",
            @"%PORTABLE_ROOT%ProgramFiles\Roblox\Versions\version-d584fb6c717a43d9",
            out var exe, out var dir);

        Assert.Equal("%CPL_EXE%", exe);
        Assert.Equal("%CPL_EXE_DIR%", dir);
        Assert.Contains("dir /b /ad /o-d \"%PORTABLE_ROOT%ProgramFiles\\Roblox\\Versions\\version-*\"", bat);
        Assert.Contains("%%D\\RobloxPlayerBeta.exe", bat);
    }

    [Fact]
    public void Stable_exe_gets_no_resolver()
    {
        var bat = PortableEngine.VersionedExeResolver(@"C:\Games\Steam\steam.exe", @"C:\Games\Steam", out var exe, out _);
        Assert.Equal("", bat);
        Assert.Equal(@"C:\Games\Steam\steam.exe", exe);
    }

    [Fact]
    public void Verifier_finds_newest_sibling_version()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-ver-" + Guid.NewGuid().ToString("N"));
        try
        {
            var fresh = Path.Combine(root, "Versions", "version-aaaaaaaaaaaaaaaa");
            Directory.CreateDirectory(fresh);
            File.WriteAllText(Path.Combine(fresh, "RobloxPlayerBeta.exe"), "");

            var gone = Path.Combine(root, "Versions", "version-d584fb6c717a43d9", "RobloxPlayerBeta.exe");
            Assert.Equal(Path.Combine(fresh, "RobloxPlayerBeta.exe"), PackageVerifier.ResolveVersionedExe(gone));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\BlueStacksDrv_nxt", "BlueStacksDrv_nxt")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SYSTEM\ControlSet001\Services\Rockstar Service", "Rockstar Service")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\X\Parameters", null)]
    public void Service_name_from_key(string key, string? expected)
    {
        Assert.Equal(expected, RollbackDrill.ServiceNameOf(key));
    }

    [Theory]
    [InlineData(@"\??\C:\Program Files\BlueStacks_nxt\BstkDrv_nxt.sys", @"C:\Program Files\BlueStacks_nxt\BstkDrv_nxt.sys")]
    [InlineData("\"C:\\Program Files\\Rockstar Games\\Launcher\\RockstarService.exe\" -arg", @"C:\Program Files\Rockstar Games\Launcher\RockstarService.exe")]
    [InlineData(@"C:\Tools\svc.exe /run", @"C:\Tools\svc.exe")]
    public void Image_path_normalized(string raw, string expected)
    {
        Assert.Equal(expected, RollbackDrill.NormalizeImagePath(raw));
    }

    // WGC, запущенный с диска D:, отвечает «уже установлен на C:» (8015): ему нужен путь Windows.
    [Fact]
    public void Launcher_that_checks_its_own_path_starts_from_the_windows_path()
    {
        var root = Directory.CreateTempSubdirectory("cpl-winpath-").FullName;
        try
        {
            var target = Path.Combine(root, "Data", "ProgramData", "Wargaming.net");
            string Exe(string name)
            {
                var profile = new AppProfile
                {
                    Name = "P",
                    PortableRoot = root,
                    Links = [new LinkRule { Name = "l", Source = @"C:\ProgramData\Wargaming.net", Target = target }],
                    Batches = [new BatchRule { Name = "P", Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(target, "GameCenter", name) }]
                };
                PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
                return File.ReadLines(Path.Combine(root, "Run.bat")).First(l => l.StartsWith("call :exe "));
            }

            Assert.Equal(@"call :exe ""%ProgramData%\Wargaming.net\GameCenter\wgc.exe"" || goto :end", Exe("wgc.exe"));
            Assert.Equal(@"call :exe ""%ProgramData%\Wargaming.net\GameCenter\lgc.exe"" || goto :end", Exe("lgc.exe"));
            Assert.Equal(@"call :exe ""%PORTABLE_ROOT%Data\ProgramData\Wargaming.net\GameCenter\other.exe"" || goto :end", Exe("other.exe"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Epic, запущенный с D:, не узнаёт свою службу обновления (она записана на C:) и просит
    // обновиться при каждом запуске, а обычный пользователь без админа обновить не может.
    [Fact]
    public void Epic_starts_from_the_path_its_update_service_knows()
    {
        var root = Directory.CreateTempSubdirectory("cpl-epicpath-").FullName;
        try
        {
            var target = Path.Combine(root, "Data", "Program Files", "Epic Games");
            var profile = new AppProfile
            {
                Name = "Epic",
                PortableRoot = root,
                Links = [new LinkRule { Name = "l", Source = @"C:\Program Files\Epic Games", Target = target }],
                Batches = [new BatchRule { Name = "Epic", Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(target, @"Launcher\Engine\Binaries\Win64\EpicGamesLauncher.exe") }]
            };
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            Assert.Equal(@"call :exe ""%ProgramFiles%\Epic Games\Launcher\Engine\Binaries\Win64\EpicGamesLauncher.exe"" || goto :end",
                File.ReadLines(Path.Combine(root, "Run.bat")).First(l => l.StartsWith("call :exe ")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("#32770", 592, 185, true)]
    [InlineData("#32770", 1000, 700, false)]
    [InlineData("Chrome_WidgetWin_1", 460, 125, false)]
    public void Message_box_instead_of_program_is_not_a_launch(string windowClass, int width, int height, bool message) =>
        Assert.Equal(message, RollbackDrill.LooksLikeMessage(windowClass, width, height));
}
