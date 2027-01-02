using System.Text;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// reg export ВСЕГДА рекурсивен, поэтому экспорт общей ветки лаунчера утаскивает подключи
// ЧУЖИХ игр. Кейсы ниже — с живого прогона: пакет Rayman Origins (id 80) уносил с собой
// Installs\1875 → «D:/Games/Assassin's Creed Syndicate/» и Installs\920 (Far Cry 6).
public class RegistryPruneTests
{
    private const string Root = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs";

    private static string WriteReg(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cpl-prune-{Guid.NewGuid():N}.reg");
        File.WriteAllText(path, "Windows Registry Editor Version 5.00\r\n\r\n" + body, new UnicodeEncoding(false, true));
        return path;
    }

    [Fact]
    public void Foreign_games_are_dropped_but_own_key_survives()
    {
        var path = WriteReg(
            $"[{Root}]\r\n\r\n" +
            $"[{Root}\\1875]\r\n\"InstallDir\"=\"D:/Games/Assassin's Creed Syndicate/\"\r\n\r\n" +
            $"[{Root}\\80]\r\n\"InstallDir\"=\"C:/Games/Rayman Origins/\"\r\n");

        RegistryGameCollector.PruneForeignSubkeys(path, Root, [$"{Root}\\80"], ["rayman"], _ => { });

        var text = File.ReadAllText(path, Encoding.Unicode);
        Assert.Contains($"[{Root}\\80]", text);
        Assert.Contains("Rayman Origins", text);
        Assert.DoesNotContain("1875", text);
        Assert.DoesNotContain("Syndicate", text);
        // Сам экспортированный ключ обязан остаться, иначе импорт не создаст родителя.
        Assert.Contains($"[{Root}]", text);
        File.Delete(path);
    }

    [Fact]
    public void Subkeys_matching_game_tokens_survive_even_without_snapshot_hit()
    {
        var path = WriteReg(
            $"[{Root}]\r\n\r\n" +
            $"[{Root}\\Rayman Origins]\r\n\"Language\"=\"en-US\"\r\n\r\n" +
            $"[{Root}\\920]\r\n\"InstallState\"=dword:00000001\r\n");

        RegistryGameCollector.PruneForeignSubkeys(path, Root, [$"{Root}\\somethingelse"], ["rayman"], _ => { });

        var text = File.ReadAllText(path, Encoding.Unicode);
        Assert.Contains("Rayman Origins", text);
        Assert.DoesNotContain("920", text);
        File.Delete(path);
    }

    [Fact]
    public void Changed_subkeys_and_their_path_survive_but_foreign_siblings_do_not()
    {
        var path = WriteReg(
            $"[{Root}]\r\n\r\n" +
            $"[{Root}\\80]\r\n\"InstallDir\"=\"C:/Games/RO/\"\r\n\r\n" +
            $"[{Root}\\80\\Settings]\r\n\"Volume\"=dword:00000005\r\n\r\n" +
            $"[{Root}\\1875\\Settings]\r\n\"Volume\"=dword:00000009\r\n");

        RegistryGameCollector.PruneForeignSubkeys(
            path, Root, [$"{Root}\\80", $"{Root}\\80\\Settings"], ["rayman"], _ => { });

        var text = File.ReadAllText(path, Encoding.Unicode);
        Assert.Contains($"[{Root}\\80\\Settings]", text);
        Assert.DoesNotContain("1875", text);
        File.Delete(path);
    }

    [Fact]
    public void Node_on_the_way_to_changed_key_survives()
    {
        // Экспортируется общий корень «…\Ubisoft»: промежуточный «…\Launcher\Installs»
        // обязан уцелеть, иначе импорт не создаст родителя для «…\Installs\80».
        const string ubisoft = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft";
        var path = WriteReg(
            $"[{ubisoft}]\r\n\r\n" +
            $"[{ubisoft}\\Launcher\\Installs]\r\n\r\n" +
            $"[{ubisoft}\\Launcher\\Installs\\80]\r\n\"InstallDir\"=\"C:/Games/RO/\"\r\n\r\n" +
            $"[{ubisoft}\\Launcher\\Installs\\1875]\r\n\"InstallDir\"=\"D:/Games/AC/\"\r\n");

        // Живой случай: установка игры меняет и общий «Installs» (в нём появился подключ).
        // Раньше это вытягивало ВСЕХ его братьев — то есть чужие игры.
        RegistryGameCollector.PruneForeignSubkeys(
            path, ubisoft,
            [$"{ubisoft}\\Launcher\\Installs", $"{ubisoft}\\Launcher\\Installs\\80"],
            ["rayman"], _ => { });

        var text = File.ReadAllText(path, Encoding.Unicode);
        Assert.Contains($"[{ubisoft}\\Launcher\\Installs]", text);
        Assert.Contains($"[{ubisoft}\\Launcher\\Installs\\80]", text);
        Assert.DoesNotContain("1875", text);
        File.Delete(path);
    }

    [Fact]
    public void Without_snapshot_file_is_left_untouched()
    {
        // --reg-capture без --snapshot: изменившихся ключей нет, резать не по чему.
        var body =
            $"[{Root}]\r\n\r\n" +
            $"[{Root}\\1875]\r\n\"InstallDir\"=\"D:/Games/AC/\"\r\n";
        var path = WriteReg(body);

        RegistryGameCollector.PruneForeignSubkeys(path, Root, [], ["rayman"], _ => { });

        Assert.Contains("1875", File.ReadAllText(path, Encoding.Unicode));
        File.Delete(path);
    }
}
