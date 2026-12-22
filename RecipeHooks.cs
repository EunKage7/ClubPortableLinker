using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// То, что о играх лаунчера в данные рецепта не ложится: разбор protobuf Ubisoft, кода продукта
// Blizzard, installerdata.xml EA, манифеста .mancpn Epic. Рецепт называет хук строкой
// (Games.OnDisk.IdHook, Games.Registry.Hook), реализация — здесь, в одном месте.
//
// Новый хук = новый код в exe, поэтому их мало и каждый обсуждается. Рецепт с хуком, которого
// этот exe не знает, грузится, но функция с хуком выключена (RecipeStore пишет об этом в журнал).
public static class RecipeHooks
{
    public static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "ubisoft.state-protobuf",
        "blizzard.build-info",
        "epic.item",
        "blizzard.uninstall",
        "ea.installerdata"
    };

    // Что хук узнал о папке игры. Id/Name = null — не узнал (имя тогда берётся из папки).
    // HookPlan — записи реестра, которые назвал САМ файл игры (EA): они проходят строгую
    // проверку GameWriteGuard, а не правило «под Owns рецепта».
    public sealed record Identity(string? Id, string? Name, string Evidence, IReadOnlyList<RegistryValue> HookPlan);

    public static Identity? Identify(string hook, string folder, LauncherRecipe recipe, IRegistryView registry)
    {
        var marker = recipe.Games?.OnDisk?.Marker ?? "";
        var markerPath = Path.Combine(folder, marker.Replace('\\', Path.DirectorySeparatorChar));

        switch (hook.ToLowerInvariant())
        {
            case "ubisoft.state-protobuf":
            {
                // Самый надёжный источник номера — сам лаунчер: если он когда-то знал эту папку,
                // номер лежит в его ветке. Это главный случай — «игра была видна, потом реестр
                // откатился вместе с образом». Нет — разбираем uplay_install.state.
                var id = IdFromRegistryByDir(recipe, folder, registry)
                    ?? DiskGameScanner.UbisoftIdFromState(markerPath, number => InstallKnown(recipe, number.ToString(), registry));
                return new Identity(id, null,
                    id is null ? $"{marker} (ID не определён)" : $"{marker}, ID {id}", []);
            }

            case "blizzard.build-info":
            {
                var product = DiskGameScanner.BattleNetProduct(markerPath);
                string? name = null;
                if (product is not null && recipe.Games?.OnDisk?.IdNames.TryGetValue(product, out var known) == true)
                {
                    name = known;
                }

                return new Identity(product, name,
                    product is null ? marker : $"{marker}, продукт {product}", []);
            }

            case "ea.installerdata":
                return EaInstallerData(markerPath, folder);

            case "epic.item":
            {
                var appName = EpicAppName(markerPath);
                return new Identity(appName, null,
                    appName is null ? marker : $"{marker}, AppName {appName}", []);
            }

            default:
                return null;
        }
    }

    // Номер установки по пути: подключ корня рецепта, у которого значение пути совпадает с папкой.
    internal static string? IdFromRegistryByDir(LauncherRecipe recipe, string folder, IRegistryView registry)
    {
        var games = recipe.Games?.Registry;
        if (games is null)
        {
            return null;
        }

        var target = folder.Replace('/', '\\').TrimEnd('\\');
        foreach (var root in games.AllRoots)
        {
            foreach (var id in registry.SubKeyNames(root))
            {
                foreach (var valueName in games.AllInstallDirValues)
                {
                    var dir = (registry.Value($@"{root}\{id}", valueName) as string)?.Replace('/', '\\').TrimEnd('\\');
                    if (!string.IsNullOrWhiteSpace(dir) && string.Equals(dir, target, StringComparison.OrdinalIgnoreCase))
                    {
                        return id;
                    }
                }
            }
        }

        return null;
    }

    // Ветки, которыми лаунчер и Windows помнят установку с этим номером (корень рецепта и
    // ConfirmKeys). Наличие любой — подтверждение, что число действительно номер, а не кусок
    // метки времени из protobuf.
    internal static bool InstallKnown(LauncherRecipe recipe, string id, IRegistryView registry)
    {
        var games = recipe.Games?.Registry;
        if (games is null)
        {
            return false;
        }

        return games.AllRoots.Any(root => registry.KeyExists($@"{root}\{id}"))
            || games.ConfirmKeys.Any(key => registry.KeyExists(key.Replace("{id}", id, StringComparison.OrdinalIgnoreCase)));
    }

    // installerdata.xml EA: contentID, название и ветка, в которой игра хочет «Install Dir».
    // Ветку называет файл игры (Apex — «Respawn\Apex»), поэтому записи идут в HookPlan и
    // проходят строгую проверку, а не правило Owns рецепта EA.
    private static Identity? EaInstallerData(string installerData, string folder)
    {
        string xml;
        try
        {
            xml = File.ReadAllText(installerData);
        }
        catch
        {
            return null;
        }

        var contentId = FirstGroup(xml, @"<contentID>\s*([^<\s]+)\s*</contentID>");
        var title = (FirstGroup(xml, @"<gameTitle\s+locale=""en_US"">\s*([^<]+)</gameTitle>")
            ?? Path.GetFileName(folder)).Trim();

        var plan = new List<RegistryValue>();
        var installDirKey = FirstGroup(xml, @"\[(HKEY_[^\]]*?)\\Install Dir\]");
        if (installDirKey is not null)
        {
            // Путь EA хранит с завершающим обратным слешем: «D:\Games\Apex\».
            plan.Add(new RegistryValue(installDirKey, "Install Dir", folder.TrimEnd('\\') + "\\"));
            plan.Add(new RegistryValue(installDirKey, "DisplayName", title));

            var guid = FirstGroup(xml, @"Uninstall\\(\{[0-9A-Fa-f-]+\})");
            if (guid is not null)
            {
                plan.Add(new RegistryValue(installDirKey, "Product GUID", guid));
            }
        }

        return new Identity(contentId, title,
            contentId is null ? @"__Installer\installerdata.xml" : $"installerdata.xml, contentID {contentId}", plan);
    }

    // .egstore\*.mancpn: AppName (или CatalogItemId) — идентификатор игры в каталоге Epic.
    private static string? EpicAppName(string store)
    {
        string? appName = null;
        string? catalogItemId = null;
        try
        {
            foreach (var file in Directory.GetFiles(store, "*.mancpn"))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(file));
                if (document.RootElement.TryGetProperty("AppName", out var appNode))
                {
                    appName = appNode.GetString();
                }

                if (document.RootElement.TryGetProperty("CatalogItemId", out var catalogNode))
                {
                    catalogItemId = catalogNode.GetString();
                }

                break;
            }
        }
        catch
        {
            // .mancpn не прочитался — останется имя папки
        }

        return appName ?? catalogItemId;
    }

    // ── Хуки сканера реестра ──────────────────────────────────────────────────────

    // Battle.net раскладывает данные об игре по ДВУМ местам, и путь — не там, где ждёшь:
    //   • HKLM\...\Blizzard Entertainment\<игра> — только Capabilities (протоколы), пути нет;
    //   • HKLM\...\Uninstall\<игра>\InstallLocation — вот здесь настоящий путь.
    // Поймано живьём на StarCraft II: сканер видел игру, но говорил «папка неизвестна».
    // Для клиента в пакет нужны ОБЕ ветки: по первой лаунчер понимает, что игра
    // зарегистрирована, по второй — где она лежит.
    internal sealed record RegistryGame(string Name, string? InstallDir, List<string> Keys, string Source);

    internal static RegistryGame Enrich(string hook, RegistryGame game, IRegistryView registry, ref Dictionary<string, UninstallEntry>? uninstallCache)
    {
        if (!hook.Equals("blizzard.uninstall", StringComparison.OrdinalIgnoreCase))
        {
            return game;
        }

        uninstallCache ??= ReadUninstallEntries(registry);
        if (!uninstallCache.TryGetValue(game.Name, out var entry))
        {
            return game;
        }

        var keys = new List<string>(game.Keys) { entry.RegistryKey };
        return game with
        {
            InstallDir = string.IsNullOrWhiteSpace(game.InstallDir) ? entry.InstallLocation : game.InstallDir,
            Keys = keys,
            Source = game.Source + " + запись Uninstall"
        };
    }

    internal sealed record UninstallEntry(string RegistryKey, string? InstallLocation);

    internal static readonly string[] UninstallRoots =
    [
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"
    ];

    // Ветка Uninstall — общий для Windows справочник «что установлено и где».
    internal static Dictionary<string, UninstallEntry> ReadUninstallEntries(IRegistryView registry)
    {
        var map = new Dictionary<string, UninstallEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in UninstallRoots)
        {
            foreach (var name in registry.SubKeyNames(root))
            {
                var key = $@"{root}\{name}";
                var display = registry.Value(key, "DisplayName") as string;
                var location = registry.Value(key, "InstallLocation") as string;
                var entry = new UninstallEntry(key, string.IsNullOrWhiteSpace(location) ? null : location.TrimEnd('\\'));

                // Ключ ветки и DisplayName могут различаться («StarCraft II» против
                // «StarCraft II 5.0.14») — кладём оба, чтобы найти по любому из них.
                map[name] = entry;
                if (!string.IsNullOrWhiteSpace(display))
                {
                    map[display!] = entry;
                }
            }
        }

        return map;
    }

    private static string? FirstGroup(string input, string pattern)
    {
        var match = Regex.Match(input, pattern, RegexOptions.IgnoreCase);
        return match.Success && match.Groups.Count > 1 ? match.Groups[1].Value.Trim() : null;
    }
}
