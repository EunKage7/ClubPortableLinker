using System.Diagnostics;
using System.Text;
using ClubPortableLinker;
using Xunit;

namespace ClubPortableLinker.Tests;

// Скрипты библиотек реально выполняются Windows PowerShell 5.1 (как на клубном ПК) на
// поддельных конфигах: APPDATA/LOCALAPPDATA/ProgramData подменены на временную папку.
public class LibraryScriptTests
{
    private static string Spec(string id, string drive, string lib, Action<string> arrange)
    {
        var root = Path.Combine(drive, "env");
        Directory.CreateDirectory(Path.Combine(root, "Roaming"));
        Directory.CreateDirectory(Path.Combine(root, "Local"));
        Directory.CreateDirectory(Path.Combine(root, "ProgramData"));
        Directory.CreateDirectory(lib);
        arrange(root);
        var spec = AutoPortableBuilder.LibrarySpecs.Single(s => s.Id == id);
        var script = Path.Combine(drive, AutoPortableBuilder.LibraryScriptName(spec));
        File.WriteAllText(script, spec.Script, new UTF8Encoding(true));
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" \"{lib}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true
        };
        psi.Environment["APPDATA"] = Path.Combine(root, "Roaming");
        psi.Environment["LOCALAPPDATA"] = Path.Combine(root, "Local");
        psi.Environment["ProgramData"] = Path.Combine(root, "ProgramData");
        // Временная папка лежит на C:, а скрипт считает системный диск «подлежащим замене» —
        // в тесте системным объявляем несуществующий диск.
        psi.Environment["SystemDrive"] = "Q:";
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit(60000);
        return err;
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    private static void WithDrive(Action<string> body)
    {
        var drive = LibraryLocatorTests.NewDrive();
        try { body(drive); }
        finally { Directory.Delete(drive, recursive: true); }
    }

    [Fact]
    public void Ubisoft_yaml_path_on_C_is_moved_to_games_disk()
    {
        WithDrive(d =>
        {
            var lib = Path.Combine(d, "Games");
            var f = "";
            Spec("Ubisoft", d, lib, env =>
            {
                f = Path.Combine(env, "Local", "Ubisoft Game Launcher", "settings.yaml");
                Write(f, "misc:\r\n  game_installation_path: C:/Program Files (x86)/Ubisoft/Ubisoft Game Launcher/games/\r\n  other: 1\r\n");
            });
            var text = File.ReadAllText(f);
            Assert.Contains("  game_installation_path: " + lib.Replace('\\', '/') + "/\r\n  other: 1", text);
        });
    }

    [Fact]
    public void Ubisoft_deliberate_path_on_another_disk_is_kept()
    {
        WithDrive(d =>
        {
            var lib = Path.Combine(d, "Games");
            var keep = Path.Combine(d, "Mine");
            Directory.CreateDirectory(keep);
            var f = "";
            Spec("Ubisoft", d, lib, env =>
            {
                f = Path.Combine(env, "Local", "Ubisoft Game Launcher", "settings.yaml");
                Write(f, $"misc:\r\n  game_installation_path: {keep.Replace('\\', '/')}/\r\n");
            });
            Assert.Contains(keep.Replace('\\', '/') + "/", File.ReadAllText(f));
        });
    }

    [Fact]
    public void Ubisoft_missing_key_is_added_under_misc()
    {
        WithDrive(d =>
        {
            var lib = Path.Combine(d, "Games");
            var f = "";
            Spec("Ubisoft", d, lib, env =>
            {
                f = Path.Combine(env, "Local", "Ubisoft Game Launcher", "settings.yaml");
                Write(f, "overlay:\r\n  enabled: true\r\nmisc:\r\n  other: 1\r\n");
            });
            Assert.Contains("misc:\r\n  game_installation_path: " + lib.Replace('\\', '/') + "/\r\n  other: 1", File.ReadAllText(f));
        });
    }

    [Fact]
    public void BattleNet_json_default_path_is_rewritten_in_its_escaping()
    {
        WithDrive(d =>
        {
            var lib = Path.Combine(d, "Games");
            var f = "";
            Spec("BattleNet", d, lib, env =>
            {
                f = Path.Combine(env, "Roaming", "Battle.net", "Battle.net.config");
                Write(f, "{\n  \"Client\": {\n    \"Install\": {\n      \"DefaultInstallPath\": \"C:\\/cpl-nope-bnet\"\n    }\n  }\n}\n");
            });
            var text = File.ReadAllText(f);
            Assert.Contains("\"DefaultInstallPath\": \"" + lib.Replace('\\', '/').Replace("/", "\\/") + "\"", text);
            Assert.Equal(lib.Replace('\\', '/'), System.Text.Json.JsonDocument.Parse(text).RootElement
                .GetProperty("Client").GetProperty("Install").GetProperty("DefaultInstallPath").GetString());
        });
    }

    [Fact]
    public void EA_machine_ini_download_dir_is_rewritten()
    {
        WithDrive(d =>
        {
            var lib = Path.Combine(d, "Games");
            var f = "";
            Spec("EA", d, lib, env =>
            {
                f = Path.Combine(env, "ProgramData", "EA Desktop", "machine.ini");
                Write(f, "machine.a=1\r\nmachine.downloadinplacedir=C:\\cpl-nope-ea\\\r\nmachine.b=2\r\n");
            });
            Assert.Equal("machine.a=1\r\nmachine.downloadinplacedir=" + lib + "\\\r\nmachine.b=2\r\n", File.ReadAllText(f));
        });
    }

    [Fact]
    public void Epic_ini_gets_default_install_location_in_launcher_section()
    {
        WithDrive(d =>
        {
            var lib = Path.Combine(d, "Games");
            var f = "";
            Spec("Epic", d, lib, env =>
            {
                f = Path.Combine(env, "Local", "EpicGamesLauncher", "Saved", "Config", "Windows", "GameUserSettings.ini");
                Write(f, "[RememberMe]\r\nEnable=True\r\n[Launcher]\r\nX=1\r\n");
            });
            Assert.Contains("[Launcher]\r\nDefaultAppInstallLocation=" + lib + "\r\nX=1", File.ReadAllText(f));
        });
    }

    // Настоящий файл нового лаунчера: путь по умолчанию на C:, выбранный клубом и null.
    [Theory]
    [InlineData("\"Q:\\\\Users\\\\club\\\\Epic Games\"", false)]
    [InlineData("null", false)]
    [InlineData("KEEP", true)]
    public void New_Epic_json_gets_games_folder(string value, bool kept)
    {
        WithDrive(d =>
        {
            var lib = Path.Combine(d, "OnlineGames", "Epic Games");
            var mine = Path.Combine(d, "Mine");
            Directory.CreateDirectory(mine);
            var f = "";
            Spec("Epic", d, lib, env =>
            {
                f = Path.Combine(env, "Local", "com.epicgames.eglv2", "settings", "app-settings.json");
                Write(f, "{\n  \"defaultInstallDir\": " + (kept ? System.Text.Json.JsonSerializer.Serialize(mine) : value) + ",\n  \"toolsInstallDir\": null\n}");
            });
            var text = File.ReadAllText(f);
            Assert.Equal(kept ? mine : lib, System.Text.Json.JsonDocument.Parse(text).RootElement.GetProperty("defaultInstallDir").GetString());
            Assert.EndsWith(",\n  \"toolsInstallDir\": null\n}", text);
        });
    }

    [Fact]
    public void EVE_shared_cache_moves_to_EVE_subfolder_of_games()
    {
        WithDrive(d =>
        {
            var lib = Path.Combine(d, "Games");
            var f = "";
            Spec("EVE", d, lib, env =>
            {
                f = Path.Combine(env, "Roaming", "EVE Online", "launcher-data.json");
                Write(f, "{\"state\":{\"shared-cache\":{\"eve-online\":{\"location\":{\"path\":\"C:\\\\Fenris Creations\\\\EVE\",\"isConfirmed\":false}}},\"other\":[1]}}");
            });
            var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(f)).RootElement.GetProperty("state");
            Assert.Equal(Path.Combine(lib, "EVE"), json.GetProperty("shared-cache").GetProperty("eve-online").GetProperty("location").GetProperty("path").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Array, json.GetProperty("other").ValueKind);
        });
    }

    [Fact]
    public void PreRun_block_calls_its_script_with_found_library()
    {
        var spec = AutoPortableBuilder.LibrarySpecs.Single(s => s.Id == "EA");
        var lines = AutoPortableBuilder.LibraryBlockLines(spec, ["D:"]);
        Assert.Contains(lines, l => l.Contains("\"%~dp0Library-EA.ps1\" \"%LIB_EA%\""));
        Assert.Contains(lines, l => l.Contains("\"EA Games\"") && l.Contains("\"Games\\EA Games\"") && l.Contains("\"Games\""));
        Assert.Equal(":lib_ea_done", lines[^1]);
    }

    [Fact]
    public void Ansi_config_with_cyrillic_is_left_untouched()
    {
        WithDrive(d =>
        {
            var lib = Path.Combine(d, "Games");
            var f = "";
            byte[] before = [];
            Spec("EA", d, lib, env =>
            {
                f = Path.Combine(env, "ProgramData", "EA Desktop", "machine.ini");
                Directory.CreateDirectory(Path.GetDirectoryName(f)!);
                // «Игры» в cp1251 — невалидный UTF-8
                before = [.. Encoding.ASCII.GetBytes("machine.downloadinplacedir=C:\\cpl-nope\\"), 0xC8, 0xE3, 0xF0, 0xFB, 0x0D, 0x0A];
                File.WriteAllBytes(f, before);
            });
            Assert.Equal(before, File.ReadAllBytes(f));
        });
    }

    [Fact]
    public void Utf16_ini_keeps_its_encoding()
    {
        WithDrive(d =>
        {
            var lib = Path.Combine(d, "Games");
            var f = "";
            Spec("Epic", d, lib, env =>
            {
                f = Path.Combine(env, "Local", "EpicGamesLauncher", "Saved", "Config", "Windows", "GameUserSettings.ini");
                Directory.CreateDirectory(Path.GetDirectoryName(f)!);
                File.WriteAllText(f, "[Launcher]\r\nX=1\r\n", new UnicodeEncoding(false, true));
            });
            var bytes = File.ReadAllBytes(f);
            Assert.True(bytes[0] == 0xFF && bytes[1] == 0xFE);
            Assert.Contains("DefaultAppInstallLocation=" + lib, File.ReadAllText(f, Encoding.Unicode));
            Assert.False(File.Exists(f + ".cpl-tmp"));
        });
    }

    [Fact]
    public void Epic_launcher_section_as_last_line_is_not_duplicated()
    {
        WithDrive(d =>
        {
            var lib = Path.Combine(d, "Games");
            var f = "";
            Spec("Epic", d, lib, env =>
            {
                f = Path.Combine(env, "Local", "EpicGamesLauncher", "Saved", "Config", "Windows", "GameUserSettings.ini");
                Write(f, "[A]\r\nY=2\r\n[Launcher]");
            });
            var text = File.ReadAllText(f);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, @"\[Launcher\]"));
            Assert.Contains("[Launcher]\r\nDefaultAppInstallLocation=" + lib, text);
        });
    }
}
