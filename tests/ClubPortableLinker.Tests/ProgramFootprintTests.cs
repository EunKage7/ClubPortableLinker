using ClubPortableLinker;
using Xunit;

namespace ClubPortableLinker.Tests;

// Машина в памяти для разведки: папки, файлы, версии exe, реестр.
internal sealed class FakeFootprintHost : IFootprintHost
{
    public FakeRegistryView Reg { get; } = new();
    public IRegistryView Registry => Reg;
    public string SystemDrive => @"C:\";
    public Dictionary<string, string> Known { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> dirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> links = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Size, string Text)> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string, string)> versions = new(StringComparer.OrdinalIgnoreCase);

    public FakeFootprintHost()
    {
        Known["ProgramFiles"] = @"C:\Program Files";
        Known["ProgramFilesX86"] = @"C:\Program Files (x86)";
        Known["ProgramData"] = @"C:\ProgramData";
        Known["Local"] = @"C:\Users\u\AppData\Local";
        Known["LocalPrograms"] = @"C:\Users\u\AppData\Local\Programs";
        Known["Roaming"] = @"C:\Users\u\AppData\Roaming";
        Known["LocalLow"] = @"C:\Users\u\AppData\LocalLow";
        Known["Documents"] = @"C:\Users\u\Documents";
        foreach (var root in Known.Values)
        {
            Dir(root);
        }
    }

    public FakeFootprintHost Dir(string path, bool link = false)
    {
        path = path.TrimEnd('\\');
        while (path.Length > 3)
        {
            dirs.Add(path);
            path = Path.GetDirectoryName(path)!.TrimEnd('\\');
        }

        return this;
    }

    public FakeFootprintHost Link(string path)
    {
        Dir(path);
        links.Add(path);
        return this;
    }

    public FakeFootprintHost File(string path, long size = 10, string text = "", string company = "", string product = "")
    {
        Dir(Path.GetDirectoryName(path)!);
        files[path] = (size, text);
        if (company.Length > 0 || product.Length > 0)
        {
            versions[path] = (company, product);
        }

        return this;
    }

    public string? KnownFolder(string id) => Known.GetValueOrDefault(id);
    public bool DirectoryExists(string path) => dirs.Contains(path.TrimEnd('\\'));
    public bool IsLink(string path) => links.Contains(path.TrimEnd('\\'));

    public IEnumerable<string> Directories(string path)
    {
        var prefix = path.TrimEnd('\\') + "\\";
        return dirs.Where(d => d.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !d[prefix.Length..].Contains('\\')).ToList();
    }

    public IEnumerable<string> Files(string path, string pattern, bool recursive)
    {
        var prefix = path.TrimEnd('\\') + "\\";
        var ext = pattern.StartsWith("*.") ? pattern[1..] : null;
        return files.Keys.Where(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                                     && (recursive || !f[prefix.Length..].Contains('\\'))
                                     && (ext is null || f.EndsWith(ext, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    public long FileSize(string path) => files.TryGetValue(path, out var f) ? f.Size : 0;
    public (string Company, string Product) VersionInfo(string exe) => versions.GetValueOrDefault(exe, ("", ""));
    public string? ReadText(string path, int maxBytes) => files.TryGetValue(path, out var f) ? f.Text : null;
}

public class ProgramFootprintTests
{
    private const string Uninstall = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    [Fact]
    public void Vendor_product_folders_are_found_through_uninstall_identity()
    {
        // EVE: папка программы «eve-online», а настройки — %LOCALAPPDATA%\CCP\EVE. По имени
        // «eve-online» верхний уровень CCP не находился никогда.
        var host = new FakeFootprintHost()
            .File(@"C:\Users\u\AppData\Local\eve-online\eve-online.exe", 5_000_000, company: "CCP hf.", product: "EVE Online")
            .Dir(@"C:\Users\u\AppData\Local\CCP\EVE\settings");
        host.Reg.Set(Uninstall + @"\eve-online", "DisplayName", "EVE Online")
            .Set(Uninstall + @"\eve-online", "Publisher", "CCP hf.")
            .Set(Uninstall + @"\eve-online", "InstallLocation", @"C:\Users\u\AppData\Local\eve-online");

        var r = ProgramFootprint.Analyze(@"C:\Users\u\AppData\Local\eve-online", null, host, null);

        Assert.Equal("EVE Online", r.Product);
        Assert.Equal("CCP", r.Vendor);
        Assert.Contains(r.Folders, f => f.Path == @"C:\Users\u\AppData\Local\CCP\EVE" && f.Take);
        Assert.Contains(Uninstall + @"\eve-online", r.UninstallKeys);
        Assert.Contains(r.Registry, f => f.Path == Uninstall + @"\eve-online");
    }

    [Fact]
    public void Whole_vendor_folder_only_when_vendor_has_no_other_programs()
    {
        var host = new FakeFootprintHost()
            .File(@"D:\Games\HoYoPlay\launcher.exe", 9_000_000, company: "Cognosphere Pte. Ltd.", product: "HoYoPlay")
            .Dir(@"C:\Users\u\AppData\Roaming\Cognosphere\HYP");
        var r = ProgramFootprint.Analyze(@"D:\Games\HoYoPlay", "HoYoPlay", host, null);
        Assert.Contains(r.Folders, f => f.Path.EndsWith(@"Roaming\Cognosphere") && f.Take);

        // У издателя есть другая программа на ПК — папку целиком не берём.
        host.Reg.Set(Uninstall + @"\Other", "Publisher", "Cognosphere Pte. Ltd.")
            .Set(Uninstall + @"\Other", "InstallLocation", @"C:\Other");
        r = ProgramFootprint.Analyze(@"D:\Games\HoYoPlay", "HoYoPlay", host, null);
        Assert.DoesNotContain(r.Folders, f => f.Path.EndsWith(@"Roaming\Cognosphere"));
        Assert.Contains(r.Skipped, f => f.Path.EndsWith(@"Roaming\Cognosphere"));
    }

    [Fact]
    public void LocalLow_and_documents_exact_name_are_scanned()
    {
        var host = new FakeFootprintHost()
            .File(@"D:\Games\Black Desert\BlackDesertLauncher.exe", 3_000_000, company: "Pearl Abyss", product: "Black Desert")
            .Dir(@"C:\Users\u\AppData\LocalLow\Pearl Abyss\Black Desert")
            .Dir(@"C:\Users\u\Documents\Black Desert\UserCache")
            .Dir(@"C:\Users\u\Documents\Black Desert Screenshots Old"); // не точное имя — не трогаем

        var r = ProgramFootprint.Analyze(@"D:\Games\Black Desert", "Black Desert", host, null);

        Assert.Contains(r.Folders, f => f.Path == @"C:\Users\u\AppData\LocalLow\Pearl Abyss\Black Desert");
        Assert.Contains(r.Folders, f => f.Path == @"C:\Users\u\Documents\Black Desert");
        Assert.DoesNotContain(r.Folders, f => f.Path.Contains("Screenshots"));
    }

    [Fact]
    public void Linked_and_foreign_folders_are_skipped()
    {
        var host = new FakeFootprintHost()
            .File(@"C:\Program Files\Kuro\launcher.exe", 1_000_000)
            .Link(@"C:\Users\u\AppData\Roaming\Kuro");
        var r = ProgramFootprint.Analyze(@"C:\Program Files\Kuro", "Kuro", host, null);
        Assert.DoesNotContain(r.Folders, f => f.Path.EndsWith(@"Roaming\Kuro"));
        Assert.Contains(r.Skipped, f => f.Why.Contains("ссылка"));
    }

    [Fact]
    public void Registry_named_by_studio_is_found_by_value_pointing_into_folder()
    {
        var host = new FakeFootprintHost().File(@"D:\Games\Apex\r5apex.exe", 50_000_000);
        host.Reg.Set(@"HKEY_LOCAL_MACHINE\SOFTWARE\Respawn\R5", "Install Dir", @"D:\Games\Apex\")
            .Set(@"HKEY_LOCAL_MACHINE\SOFTWARE\Unrelated\Thing", "Path", @"D:\Other");

        var r = ProgramFootprint.Analyze(@"D:\Games\Apex", "Apex", host, null);

        Assert.Contains(r.Registry, f => f.Path == @"HKEY_LOCAL_MACHINE\SOFTWARE\Respawn\R5" && f.Why.Contains("Install Dir"));
        Assert.DoesNotContain(r.Registry, f => f.Path.Contains("Unrelated"));
        Assert.Equal("reg", r.ModeGuess);
    }

    [Fact]
    public void Foreign_key_remembering_exe_path_is_not_taken()
    {
        // Живой прогон 20.12: док-панель RocketDock помнила путь к Discord.exe и попала в пакет Discord.
        var host = new FakeFootprintHost().File(@"C:\Users\u\AppData\Local\Discord\Discord.exe", 9_000_000);
        host.Reg.Set(@"HKEY_CURRENT_USER\SOFTWARE\RocketDock\Icons", "6-FileName", @"C:\Users\u\AppData\Local\Discord\Discord.exe")
            .Set(@"HKEY_CURRENT_USER\SOFTWARE\SomeStudio\Chat", "InstallPath", @"C:\Users\u\AppData\Local\Discord");

        var r = ProgramFootprint.Analyze(@"C:\Users\u\AppData\Local\Discord", "Discord", host, null);

        Assert.DoesNotContain(r.Registry, f => f.Path.Contains("RocketDock"));
        Assert.Contains(r.Registry, f => f.Path.EndsWith(@"SomeStudio\Chat"));
    }

    [Fact]
    public void Main_exe_named_like_folder_beats_bigger_exe()
    {
        // EVE: eve-online.exe (500 КБ) — запуск, LogLite.exe (27 МБ) — утилита рядом.
        var host = new FakeFootprintHost()
            .File(@"C:\Users\u\AppData\Local\eve-online\eve-online.exe", 500_000)
            .File(@"C:\Users\u\AppData\Local\eve-online\LogLite.exe", 27_000_000)
            .File(@"C:\Users\u\AppData\Local\eve-online\Update.exe", 2_000_000);

        Assert.EndsWith("eve-online.exe", ProgramFootprint.PickMainExe(@"C:\Users\u\AppData\Local\eve-online", host));
    }

    [Fact]
    public void Unrelated_links_are_not_listed_as_skipped()
    {
        var host = new FakeFootprintHost()
            .File(@"C:\Program Files\Astra\Astra.exe", 9_000_000)
            .Link(@"C:\Program Files\Rockstar Games")
            .Link(@"C:\Users\u\AppData\Roaming\Astra");

        var r = ProgramFootprint.Analyze(@"C:\Program Files\Astra", "Astra", host, null);

        Assert.DoesNotContain(r.Skipped, f => f.Path.Contains("Rockstar"));
        Assert.Contains(r.Skipped, f => f.Path.EndsWith(@"Roaming\Astra"));
    }

    [Fact]
    public void Url_protocol_pointing_into_folder_is_taken()
    {
        var host = new FakeFootprintHost().File(@"C:\Users\u\AppData\Local\Roblox\Versions\v1\RobloxPlayerBeta.exe", 9_000_000);
        host.Reg.Set(@"HKEY_CURRENT_USER\SOFTWARE\Classes\roblox-player", "URL Protocol", "")
            .Set(@"HKEY_CURRENT_USER\SOFTWARE\Classes\roblox-player\shell\open\command", "",
                "\"C:\\Users\\u\\AppData\\Local\\Roblox\\Versions\\v1\\RobloxPlayerBeta.exe\" %1")
            .Set(@"HKEY_CURRENT_USER\SOFTWARE\Classes\steam", "URL Protocol", "")
            .Set(@"HKEY_CURRENT_USER\SOFTWARE\Classes\steam\shell\open\command", "", "\"C:\\Steam\\steam.exe\" %1");

        var r = ProgramFootprint.Analyze(@"C:\Users\u\AppData\Local\Roblox", "Roblox", host, null);

        Assert.Single(r.Protocols);
        Assert.Equal(@"HKEY_CURRENT_USER\SOFTWARE\Classes\roblox-player", r.Protocols[0].Path);
        Assert.Equal("full", r.ModeGuess);
    }

    [Fact]
    public void Firewall_rules_become_prerun_lines_for_machine_phase_only()
    {
        var host = new FakeFootprintHost().File(@"C:\Program Files (x86)\ICCup\Launcher\iccup.exe", 2_000_000);
        const string rules = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        host.Reg.Set(rules, "{1}", @"v2.30|Action=Allow|Active=TRUE|Dir=In|Protocol=17|App=C:\Program Files (x86)\ICCup\Launcher\iccup.exe|Name=iccup|")
            .Set(rules, "{2}", @"v2.30|Action=Block|Active=TRUE|Dir=In|App=C:\Program Files (x86)\ICCup\Launcher\iccup.exe|")
            .Set(rules, "{3}", @"v2.30|Action=Allow|Dir=In|App=C:\Other\x.exe|");

        var r = ProgramFootprint.Analyze(@"C:\Program Files (x86)\ICCup\Launcher", "ICCup", host, null);

        Assert.Single(r.FirewallRules);
        var lines = ProgramFootprint.FirewallPreRunLines(r.FirewallRules, "ICCup");
        Assert.Contains(lines, l => l.Contains("\"%CPL_PHASE%\"==\"user\" goto :cpl_fw_done"));
        Assert.Contains(lines, l => l.Contains("dir=in action=allow program=\"C:\\Program Files (x86)\\ICCup\\Launcher\\iccup.exe\""));
    }

    [Fact]
    public void Batch_path_refuses_cmd_metacharacters_and_maps_profile()
    {
        Assert.Null(ProgramFootprint.BatchPath(@"C:\Games\A&B\x.exe"));
        Assert.Null(ProgramFootprint.BatchPath(@"C:\Games\100%\x.exe"));
        Assert.Equal(@"%USERPROFILE%\AppData\Local\X\x.exe", ProgramFootprint.BatchPath(@"C:\Users\Вася\AppData\Local\X\x.exe"));
    }

    [Fact]
    public void Library_path_in_launcher_config_is_reported_with_json_key()
    {
        var host = new FakeFootprintHost()
            .File(@"C:\Program Files\NextRP\NextRP.exe", 80_000_000)
            .File(@"C:\Users\u\AppData\Roaming\NextRP\config.json", 200, """{ "game": { "installPath": "D:\\OnlineGames\\NextRP" }, "cache": "C:\\Temp" }""")
            .Dir(@"D:\OnlineGames\NextRP");

        var r = ProgramFootprint.Analyze(@"C:\Program Files\NextRP", "NextRP", host, null);

        var lib = Assert.Single(r.Libraries);
        Assert.Equal("json", lib.Format);
        Assert.Equal("game.installPath", lib.Key);
        Assert.Equal(@"D:\OnlineGames\NextRP", lib.Value);
    }

    [Fact]
    public void Ini_and_yaml_keys_are_named()
    {
        var ini = ProgramFootprint.ConfigPaths("[Settings]\nGamePath=D:\\Games\\X\n", ".ini").ToList();
        Assert.Contains(ini, x => x.Key == "Settings/GamePath" && x.Value == @"D:\Games\X");
        var yaml = ProgramFootprint.ConfigPaths("misc:\n  game_installation_path: D:/Games/Y\n", ".yaml").ToList();
        Assert.Contains(yaml, x => x.Key == "game_installation_path" && x.Value == @"D:\Games\Y");
    }

    [Fact]
    public void Program_entirely_on_games_disk_needs_no_package()
    {
        var host = new FakeFootprintHost().File(@"D:\Games\Wuthering Waves\launcher.exe", 400_000_000);
        var r = ProgramFootprint.Analyze(@"D:\Games\Wuthering Waves", "Wuthering Waves", host, null);
        Assert.Equal("none", r.ModeGuess);
    }

    [Fact]
    public void Draft_recipe_is_valid_and_owns_only_its_keys()
    {
        var host = new FakeFootprintHost()
            .File(@"C:\Program Files\Astrum\astrum.exe", 90_000_000, company: "Astrum Entertainment")
            .Dir(@"C:\Users\u\AppData\Roaming\astrum-launcher");
        host.Reg.Set(@"HKEY_CURRENT_USER\SOFTWARE\Astrum\Launcher", "Dir", @"C:\Program Files\Astrum")
            .Set(@"HKEY_CURRENT_USER\SOFTWARE\Classes\astrum", "URL Protocol", "")
            .Set(@"HKEY_CURRENT_USER\SOFTWARE\Classes\astrum\shell\open\command", "", "\"C:\\Program Files\\Astrum\\astrum.exe\" \"%1\"");

        var r = ProgramFootprint.Analyze(@"C:\Program Files\Astrum", "Astrum", host, null);
        var recipe = ProgramFootprint.DraftRecipe(r);

        Assert.Empty(RecipeStore.Validate(recipe, recipe.Id));
        Assert.Null(recipe.Verified!.Mode);
        Assert.Contains(@"SOFTWARE\Classes\astrum", recipe.Registry.Owns.Prefixes);
        Assert.Contains(recipe.Registry.Export, k => k.EndsWith(@"Classes\astrum"));
        Assert.Equal("astrum.exe", recipe.Launcher!.Exe[0]);
    }

    [Theory]
    [InlineData("Kuro Games Co., Ltd.", "Kuro Games")]
    [InlineData("Cognosphere Pte. Ltd.", "Cognosphere")]
    [InlineData("CCP hf.", "CCP")]
    [InlineData("NetEase Inc.", "NetEase")]
    public void Vendor_name_is_cleaned(string raw, string clean) =>
        Assert.Equal(clean, ProgramFootprint.CleanVendor(raw));

    [Theory]
    [InlineData("\"C:\\A B\\x.exe\" --flag", @"C:\A B\x.exe")]
    [InlineData(@"C:\A\x.exe,0", @"C:\A\x.exe")]
    [InlineData("C:/A/B/", @"C:\A\B")]
    [InlineData("%1", null)]
    public void Paths_are_extracted_from_values(string raw, string? expected) =>
        Assert.Equal(expected, ProgramFootprint.ExtractPath(raw));
}

public class RecipeSafetyTests
{
    [Theory]
    [InlineData(@"SOFTWARE\Classes\discord", false)]
    [InlineData(@"SOFTWARE\Classes\exefile", true)]
    [InlineData(@"SOFTWARE\Classes\.txt", true)]
    [InlineData(@"SOFTWARE\Classes\*", true)]
    [InlineData(@"SOFTWARE\Classes", true)]
    [InlineData(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\lotrbfme2.exe", false)]
    [InlineData(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Foo", false)]
    [InlineData(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true)]
    [InlineData(@"SOFTWARE\Microsoft\Windows", true)]
    public void Narrow_system_entries_are_the_only_exceptions(string prefix, bool tooBroad) =>
        Assert.Equal(tooBroad, RecipeStore.IsTooBroadPrefix(prefix));

    [Theory]
    [InlineData(@"%APPDATA%\discord\Local Storage", true)]
    [InlineData(@"%APPDATA%\discord", false)]
    [InlineData(@"%APPDATA%\discord\..\..", false)]
    [InlineData(@"C:\Users\x\AppData\Roaming\discord\Local Storage", false)]
    [InlineData(@"%APPDATA%\a&b\c", false)]
    public void Secret_paths_are_narrow(string path, bool ok) =>
        Assert.Equal(ok, RecipeStore.IsSafeSecretPath(path));

    [Fact]
    public void New_launcher_recipes_are_built_in_and_valid()
    {
        foreach (var id in new[] { "hoyoplay", "pearlabyss", "astrum", "deltaforce", "arenabreakoutinfinite", "tlauncher", "oncehuman",
                     "kuro", "roblox", "discord", "iccup", "eveonline", "gameloop", "bfmeallinone", "nextrp" })
        {
            var recipe = RecipeStore.BuiltIn.SingleOrDefault(r => r.Id == id);
            Assert.True(recipe is not null, id);
            Assert.Empty(RecipeStore.Validate(recipe!, id));
            // Каталог и вердикт находят рецепт по имени.
            Assert.Contains(LauncherCatalog.All, l => l.Name == recipe!.Name);
        }
    }

    [Fact]
    public void Discord_wipes_session_only_inside_its_own_links_and_starts_zapret()
    {
        var discord = RecipeStore.Require("discord");
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var profile = new AppProfile { Name = "Discord" };
        Assert.Empty(AutoPortableBuilder.SecretWipeLines(discord, profile));   // нет ссылки — не трогаем профиль оператора

        profile.Links.Add(new LinkRule { Source = Path.Combine(appData, "discord"), Target = @"{portableRoot}\Data\x" });
        var lines = AutoPortableBuilder.SecretWipeLines(discord, profile);
        Assert.Contains(lines, l => l.Contains("rd /s /q \"%APPDATA%\\discord\\Local Storage\""));
        Assert.Contains(lines, l => l.Contains("==\"machine\" goto"));

        var req = AutoPortableBuilder.RequirementLines(discord.Requires.Single());
        Assert.Contains(req, l => l.Contains("sc query \"zapret\""));
        Assert.Contains(req, l => l.Contains("winws.exe"));
        Assert.Contains(req, l => l.Contains("\"%~d0\""));
        Assert.Contains(req, l => l.Contains("==\"user\" goto"));
    }
}
