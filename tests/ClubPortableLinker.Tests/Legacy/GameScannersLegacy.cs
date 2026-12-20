using System.Text.Json;
using System.Text.RegularExpressions;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests.Legacy;

// Прежние захардкоженные сканеры игр Ubisoft, EA, Battle.net и Epic (PlatformGameScanner и
// DiskGameScanner до перехода на рецепты, коммит 23be130) — ДОСЛОВНО, только чтение реестра
// идёт через IRegistryView, чтобы тест мог подставить реестр в памяти.
//
// Живут только здесь, для GameRecipeParityTests: рецепт обязан давать те же игры, пути, ветки и
// записи, что старый код. Когда паритет станет не нужен — удалить вместе с тестом.
internal static class GameScannersLegacy
{
    public static List<InstalledGame> ScanUbisoft(IRegistryView reg)
    {
        var games = new List<InstalledGame>();
        const string root = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs";
        foreach (var id in reg.SubKeyNames(root))
        {
            var dir = reg.Value($@"{root}\{id}", "InstallDir") as string;
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            dir = dir.Replace('/', '\\').TrimEnd('\\');
            games.Add(new InstalledGame(
                "Ubisoft Connect",
                NameFromFolder(dir, "Ubisoft-игра " + id),
                dir,
                [$@"{root}\{id}"],
                "реестр Ubisoft Launcher\\Installs"));
        }

        return games;
    }

    public static List<InstalledGame> ScanEa(IRegistryView reg)
    {
        var games = new List<InstalledGame>();
        foreach (var root in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\EA Games", @"HKEY_LOCAL_MACHINE\SOFTWARE\EA Games" })
        {
            foreach (var name in reg.SubKeyNames(root))
            {
                var key = $@"{root}\{name}";
                var dir = (reg.Value(key, "Install Dir") ?? reg.Value(key, "InstallDir")) as string;
                games.Add(new InstalledGame(
                    "EA App",
                    name,
                    string.IsNullOrWhiteSpace(dir) ? null : dir.TrimEnd('\\'),
                    [key],
                    "реестр EA Games"));
            }
        }

        return games;
    }

    public static List<InstalledGame> ScanBattleNet(IRegistryView reg)
    {
        var games = new List<InstalledGame>();
        var uninstall = ReadUninstallEntries(reg);

        foreach (var root in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Blizzard Entertainment", @"HKEY_LOCAL_MACHINE\SOFTWARE\Blizzard Entertainment" })
        {
            foreach (var name in reg.SubKeyNames(root))
            {
                if (name.Equals("Battle.net", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Agent", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var key = $@"{root}\{name}";
                var dir = (reg.Value(key, "InstallPath") ?? reg.Value(key, "InstallLocation")) as string;
                var keys = new List<string> { key };
                var source = "реестр Blizzard Entertainment";

                if (uninstall.TryGetValue(name, out var entry))
                {
                    if (string.IsNullOrWhiteSpace(dir))
                    {
                        dir = entry.Location;
                    }

                    keys.Add(entry.Key);
                    source += " + запись Uninstall";
                }

                games.Add(new InstalledGame(
                    "Battle.net",
                    name,
                    string.IsNullOrWhiteSpace(dir) ? null : dir!.TrimEnd('\\'),
                    keys,
                    source));
            }
        }

        return games;
    }

    private static Dictionary<string, (string Key, string? Location)> ReadUninstallEntries(IRegistryView reg)
    {
        var map = new Dictionary<string, (string, string?)>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[]
                 {
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"
                 })
        {
            foreach (var name in reg.SubKeyNames(root))
            {
                var key = $@"{root}\{name}";
                var display = reg.Value(key, "DisplayName") as string;
                var location = reg.Value(key, "InstallLocation") as string;
                var entry = (key, string.IsNullOrWhiteSpace(location) ? null : location.TrimEnd('\\'));
                map[name] = entry;
                if (!string.IsNullOrWhiteSpace(display))
                {
                    map[display!] = entry;
                }
            }
        }

        return map;
    }

    public static List<InstalledGame> ScanEpic(string manifests)
    {
        var games = new List<InstalledGame>();
        if (!Directory.Exists(manifests))
        {
            return games;
        }

        foreach (var file in Directory.EnumerateFiles(manifests, "*.item"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var rootEl = doc.RootElement;
                var name = rootEl.TryGetProperty("DisplayName", out var d) ? d.GetString() : null;
                var dir = rootEl.TryGetProperty("InstallLocation", out var i) ? i.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                games.Add(new InstalledGame("Epic", name!, string.IsNullOrWhiteSpace(dir) ? null : dir!.TrimEnd('\\'), [],
                    "манифест " + Path.GetFileName(file)));
            }
            catch
            {
            }
        }

        return games;
    }

    // ── Опознание папки на диске ──────────────────────────────────────────────────

    public static DiscoveredGame? IdentifyUbisoft(string folder, IRegistryView reg)
    {
        var state = Path.Combine(folder, "uplay_install.state");
        if (!File.Exists(state))
        {
            return null;
        }

        var name = Path.GetFileName(folder);
        var id = UbisoftIdFromRegistry(folder, reg)
            ?? DiskGameScanner.UbisoftIdFromState(state, n => UbisoftInstallKnown(n, reg));

        var plan = new List<RegistryValue>();
        if (id is not null)
        {
            plan.Add(new RegistryValue(
                $@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\{id}",
                "InstallDir",
                folder.Replace('\\', '/').TrimEnd('/') + "/"));
        }

        return new DiscoveredGame("Ubisoft Connect", name, folder, id,
            id is null ? "uplay_install.state (ID не определён)" : $"uplay_install.state, ID {id}", plan);
    }

    private static string? UbisoftIdFromRegistry(string folder, IRegistryView reg)
    {
        const string root = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs";
        foreach (var id in reg.SubKeyNames(root))
        {
            var dir = (reg.Value($@"{root}\{id}", "InstallDir") as string)?.Replace('/', '\\').TrimEnd('\\');
            if (!string.IsNullOrWhiteSpace(dir) && string.Equals(dir, folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                return id;
            }
        }

        return null;
    }

    private static bool UbisoftInstallKnown(long id, IRegistryView reg) =>
        reg.KeyExists($@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\{id}") ||
        reg.KeyExists($@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Uplay Install {id}");

    public static DiscoveredGame? IdentifyEa(string folder)
    {
        var installerData = Path.Combine(folder, "__Installer", "installerdata.xml");
        if (!File.Exists(installerData))
        {
            return null;
        }

        var xml = File.ReadAllText(installerData);
        var contentId = FirstGroup(xml, @"<contentID>\s*([^<\s]+)\s*</contentID>");
        var title = FirstGroup(xml, @"<gameTitle\s+locale=""en_US"">\s*([^<]+)</gameTitle>") ?? Path.GetFileName(folder);

        var plan = new List<RegistryValue>();
        var installDirKey = FirstGroup(xml, @"\[(HKEY_[^\]]*?)\\Install Dir\]");
        if (installDirKey is not null)
        {
            plan.Add(new RegistryValue(installDirKey, "Install Dir", folder.TrimEnd('\\') + "\\"));
            plan.Add(new RegistryValue(installDirKey, "DisplayName", title));
            var guid = FirstGroup(xml, @"Uninstall\\(\{[0-9A-Fa-f-]+\})");
            if (guid is not null)
            {
                plan.Add(new RegistryValue(installDirKey, "Product GUID", guid));
            }
        }

        return new DiscoveredGame("EA App", title.Trim(), folder, contentId,
            contentId is null ? "__Installer\\installerdata.xml" : $"installerdata.xml, contentID {contentId}", plan);
    }

    public static DiscoveredGame? IdentifyBattleNet(string folder)
    {
        var buildInfo = Path.Combine(folder, ".build.info");
        if (!File.Exists(buildInfo))
        {
            return null;
        }

        var product = DiskGameScanner.BattleNetProduct(buildInfo);
        var name = product is not null && BlizzardProductNames.TryGetValue(product, out var known) ? known : Path.GetFileName(folder);
        var plan = new List<RegistryValue>
        {
            new($@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Blizzard Entertainment\{name}", "InstallPath", folder.TrimEnd('\\'))
        };

        return new DiscoveredGame("Battle.net", name, folder, product,
            product is null ? ".build.info" : $".build.info, продукт {product}", plan);
    }

    public static readonly Dictionary<string, string> BlizzardProductNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sc2"] = "StarCraft II",
        ["s2"] = "StarCraft II",
        ["s1"] = "StarCraft",
        ["war3"] = "Warcraft III",
        ["w3"] = "Warcraft III",
        ["wow"] = "World of Warcraft",
        ["wow_classic"] = "World of Warcraft Classic",
        ["d3"] = "Diablo III",
        ["d2r"] = "Diablo II Resurrected",
        ["fenris"] = "Diablo IV",
        ["hero"] = "Heroes of the Storm",
        ["hsb"] = "Hearthstone",
        ["pro"] = "Overwatch",
        ["prometheus"] = "Overwatch",
        ["odin"] = "Call of Duty Modern Warfare",
        ["viper"] = "Call of Duty Black Ops 4"
    };

    public static DiscoveredGame? IdentifyEpic(string folder)
    {
        var store = Path.Combine(folder, ".egstore");
        if (!Directory.Exists(store))
        {
            return null;
        }

        string? appName = null;
        string? catalogItemId = null;
        try
        {
            foreach (var file in Directory.GetFiles(store, "*.mancpn"))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(file));
                if (document.RootElement.TryGetProperty("AppName", out var appNode)) { appName = appNode.GetString(); }
                if (document.RootElement.TryGetProperty("CatalogItemId", out var catalogNode)) { catalogItemId = catalogNode.GetString(); }
                break;
            }
        }
        catch
        {
        }

        return new DiscoveredGame("Epic Games", Path.GetFileName(folder), folder, appName ?? catalogItemId,
            appName is null ? ".egstore" : $".egstore, AppName {appName}", []);
    }

    private static string NameFromFolder(string dir, string fallback)
    {
        try
        {
            var leaf = new DirectoryInfo(dir).Name;
            return string.IsNullOrWhiteSpace(leaf) ? fallback : leaf;
        }
        catch
        {
            return fallback;
        }
    }

    private static string? FirstGroup(string input, string pattern)
    {
        var match = Regex.Match(input, pattern, RegexOptions.IgnoreCase);
        return match.Success && match.Groups.Count > 1 ? match.Groups[1].Value.Trim() : null;
    }
}
