using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace ClubPortableLinker;

// Игра, найденная НА ДИСКЕ — по её собственным файлам, а не по тому, что помнит платформа.
public sealed record DiscoveredGame(
    string Platform,
    string Name,
    string InstallDir,
    string? GameId,
    string Evidence,
    IReadOnlyList<RegistryValue> RegistryPlan)
{
    // Платформу опознать не удалось: игра из репака, портабл-сборки или просто скопированная
    // папка. Такую линкер всё равно умеет упаковать — только регистрировать её не в чем.
    public bool Standalone => Platform == StandalonePlatform;

    public const string StandalonePlatform = "Без платформы";
}

// Одно значение реестра, которое нужно создать, чтобы платформа увидела игру.
public sealed record RegistryValue(string Key, string Name, string Value, string Kind = "string");

// Поиск игр НА ДИСКЕ по файлам-маркерам, которые кладёт сама платформа.
//
// Зачем отдельно от PlatformGameScanner: тот спрашивает у платформы её список игр, то есть
// читает РЕЕСТР. Это работает ровно до тех пор, пока реестр цел. А в клубе типичная картина
// обратная: файлы игры лежат на игровом диске (их принесли с другой машины, скопировали
// папку, восстановили после переустановки лаунчера), а записи о них нет — и платформа
// показывает пустую библиотеку, предлагая скачать 60 ГБ заново.
//
// Живой случай на этой машине: Apex Legends лежит в D:\Games\Apex, а в списке игр линкера
// его нет вообще — сканер реестра искал EA-игры в «EA Games», тогда как Apex прописывается
// в вендорскую ветку «Respawn\Apex».
//
// Здесь наоборот: смотрим, что реально лежит на диске, и по файлам самой игры выясняем,
// какой она платформы, какой у неё идентификатор и какие ключи реестра ей нужны.
public static class DiskGameScanner
{
    // Папки, которые игрой не являются никогда: сюда лезть бессмысленно и долго.
    private static readonly string[] SkipFolders =
    [
        "windows", "program files", "program files (x86)", "programdata", "$recycle.bin",
        "system volume information", "recovery", "perflogs", "appdata", "temp", "tmp",
        ".portable", "_backups", "_replaced", "steamapps",
        // Служебные подпапки внутри самих игр. Нужны на случай, когда игру не удалось
        // опознать по маркеру и обход всё-таки спускается на второй уровень: без этого
        // «Support», «bin» и «EasyAntiCheat» попадали бы в список как отдельные игры.
        "support", "support64", "__installer", "easyanticheat", "easyanticheat_eos",
        "battleye", "bin", "binaries", "engine", "content", "redist", "_commonredist",
        "directx", "vcredist", "dotnet", "docs", "sdk", "tools", "logs", "cache",
        "savegames", "screenshots", "crashes", "crashreports"
    ];

    public static IReadOnlyList<DiscoveredGame> Scan(IEnumerable<string> roots, Action<string>? log = null)
    {
        var found = new List<DiscoveredGame>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            string full;
            try
            {
                full = Path.GetFullPath(root).TrimEnd('\\');
            }
            catch
            {
                continue;
            }

            if (!Directory.Exists(full))
            {
                log?.Invoke($"  корень не найден: {full}");
                continue;
            }

            foreach (var first in SafeDirectories(full))
            {
                if (!seen.Add(first))
                {
                    continue;
                }

                var game = Identify(first);
                if (game is not null)
                {
                    found.Add(game);
                    log?.Invoke($"  {game.Platform}: {game.Name}  ({game.Evidence})");
                    // Внутрь опознанной игры НЕ спускаемся. Иначе её собственные подпапки
                    // уезжают в отчёт как отдельные игры: у StarCraft II это «SC2Data»,
                    // «Support», «Support64», у Apex — «__Installer» и «EasyAntiCheat».
                    // Оператор видит восемь «игр» вместо трёх и перестаёт читать список.
                    continue;
                }

                // Не игра — возможно, папка-контейнер вида «D:\Games\Ubisoft\<игры>».
                foreach (var second in SafeDirectories(first))
                {
                    if (!seen.Add(second))
                    {
                        continue;
                    }

                    var nested = Identify(second);
                    if (nested is not null)
                    {
                        found.Add(nested);
                        log?.Invoke($"  {nested.Platform}: {nested.Name}  ({nested.Evidence})");
                    }
                }
            }
        }

        return found;
    }

    private static IEnumerable<string> SafeDirectories(string path)
    {
        string[] items;
        try
        {
            items = Directory.GetDirectories(path);
        }
        catch
        {
            yield break;
        }

        foreach (var item in items)
        {
            var name = Path.GetFileName(item);
            if (name.StartsWith('.') || SkipFolders.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            yield return item;
        }
    }

    // Опознание по файлам-маркерам. Порядок важен: платформенные маркеры проверяем раньше
    // общего случая, иначе любая папка с exe объявлялась бы игрой без платформы.
    public static DiscoveredGame? Identify(string folder)
    {
        try
        {
            return IdentifyUbisoft(folder)
                ?? IdentifyEa(folder)
                ?? IdentifyBattleNet(folder)
                ?? IdentifyGog(folder)
                ?? IdentifySteam(folder)
                ?? IdentifyEpic(folder)
                ?? IdentifyStandalone(folder);
        }
        catch
        {
            return null;
        }
    }

    // ── Ubisoft ───────────────────────────────────────────────────────────────────
    // Маркер: uplay_install.state в корне игры. Внутри — имя игры, нужные ей ветки реестра
    // и числовой идентификатор, которым лаунчер помнит установку.
    private static DiscoveredGame? IdentifyUbisoft(string folder)
    {
        var state = Path.Combine(folder, "uplay_install.state");
        if (!File.Exists(state))
        {
            return null;
        }

        var name = Path.GetFileName(folder);
        var id = UbisoftIdFromRegistry(folder) ?? UbisoftIdFromState(state);

        var plan = new List<RegistryValue>();
        if (id is not null)
        {
            // Путь лаунчер хранит с прямыми слешами и завершающим слешем — ровно так,
            // как его пишет сам Ubisoft Connect: «D:/Games/Assassin's Creed Syndicate/».
            // С обратными слешами лаунчер игру не подхватывает.
            plan.Add(new RegistryValue(
                $@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\{id}",
                "InstallDir",
                folder.Replace('\\', '/').TrimEnd('/') + "/"));
        }

        return new DiscoveredGame(
            "Ubisoft Connect",
            name,
            folder,
            id,
            id is null ? "uplay_install.state (ID не определён)" : $"uplay_install.state, ID {id}",
            plan);
    }

    // Самый надёжный источник ID — сам лаунчер: если он когда-то знал эту папку, номер
    // установки лежит в его ветке. Это покрывает главный случай — «игра была видна, потом
    // реестр откатился вместе с образом».
    private static string? UbisoftIdFromRegistry(string folder)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs");
            if (key is null)
            {
                return null;
            }

            foreach (var id in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(id);
                var dir = (sub?.GetValue("InstallDir") as string)?.Replace('/', '\\').TrimEnd('\\');
                if (!string.IsNullOrWhiteSpace(dir) &&
                    string.Equals(dir, folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    return id;
                }
            }
        }
        catch
        {
            // реестр недоступен — попробуем достать ID из файла игры
        }

        return null;
    }

    // uplay_install.state — protobuf. Номер установки лежит в нём отдельным числовым полем.
    //
    // Читать байты «с конца, пока не попадётся правдоподобное число» нельзя, и это не
    // теория: первая версия так и делала — и на живой AC Syndicate выдала 238 вместо 1875.
    // Хвост файла заканчивается меткой времени 0x8a,0xe3,...,0xee,0x01, и её последние два
    // байта сами по себе читаются как «238». Прописать такую ветку хуже, чем не прописать
    // ничего: в лаунчере появится установка с чужим номером.
    //
    // Поэтому разбираем формат честно — поле за полем — и берём числовые поля целиком.
    internal static string? UbisoftIdFromState(string statePath)
    {
        try
        {
            var candidates = ProtobufVarintFields(File.ReadAllBytes(statePath))
                // Номера установок Ubisoft — трёх-пятизначные. Флаги (0/1) и метки
                // времени в этот диапазон не попадают.
                .Where(field => field.Value >= 100 && field.Value <= 99999)
                .ToList();

            if (candidates.Count == 0)
            {
                return null;
            }

            // Если сама машина ещё помнит установку с таким номером — это подтверждение
            // из независимого источника, лучше не бывает.
            foreach (var field in candidates)
            {
                if (UbisoftInstallKnown(field.Value))
                {
                    return field.Value.ToString();
                }
            }

            // Реестр пуст (ровно так выглядит клиент после отката образа) — разбираем
            // структуру. У AC Syndicate кандидатов три: поле 27 дважды (2265 и 2266 — это
            // номера DLC, они же лежат в папке игры как dlc_11 и dlc_13) и поле 28 один
            // раз со значением 1875 — сама игра.
            //
            // Отсюда правило: номер установки записан ПОСЛЕ списка дополнений и встречается
            // единожды. Повторяющееся поле — всегда список, а не идентификатор игры.
            var single = candidates
                .GroupBy(field => field.Number)
                .Where(group => group.Select(f => f.Value).Distinct().Count() == 1)
                .OrderByDescending(group => group.Key)
                .FirstOrDefault();

            return single?.First().Value.ToString();
        }
        catch
        {
            // нечитаемый файл — ID не узнали, оператор укажет вручную
        }

        return null;
    }

    // Ветки, которыми Windows и лаунчер помнят установку с этим номером. Наличие любой —
    // подтверждение, что число действительно идентификатор, а не кусок метки времени.
    private static bool UbisoftInstallKnown(long id)
    {
        try
        {
            using var installs = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\{id}");
            if (installs is not null)
            {
                return true;
            }

            using var uninstall = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Uplay Install {id}");
            return uninstall is not null;
        }
        catch
        {
            return false;
        }
    }

    internal sealed record ProtoField(int Number, long Value);

    // Минимальный разбор protobuf: только то, что нужно для поиска числовых полей верхнего
    // уровня. Строки и вложенные сообщения пропускаем по длине, не заглядывая внутрь.
    internal static List<ProtoField> ProtobufVarintFields(byte[] bytes)
    {
        var fields = new List<ProtoField>();
        var position = 0;

        while (position < bytes.Length)
        {
            var tag = ReadVarint(bytes, ref position);
            if (tag is null || tag == 0)
            {
                break;
            }

            var number = (int)(tag.Value >> 3);
            var wireType = (int)(tag.Value & 0x7);

            switch (wireType)
            {
                case 0:
                    var value = ReadVarint(bytes, ref position);
                    if (value is null)
                    {
                        return fields;
                    }

                    fields.Add(new ProtoField(number, value.Value));
                    break;

                case 1:
                    position += 8;
                    break;

                case 2:
                    var length = ReadVarint(bytes, ref position);
                    if (length is null || length < 0 || position + length > bytes.Length)
                    {
                        return fields;
                    }

                    position += (int)length.Value;
                    break;

                case 5:
                    position += 4;
                    break;

                default:
                    // Неизвестный тип — дальше разбирать нечего, формат не тот.
                    return fields;
            }
        }

        return fields;
    }

    private static long? ReadVarint(byte[] bytes, ref int position)
    {
        long result = 0;
        var shift = 0;

        while (position < bytes.Length && shift < 64)
        {
            var b = bytes[position++];
            result |= (long)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }

        return null;
    }

    // ── EA App ────────────────────────────────────────────────────────────────────
    // Маркер: __Installer\installerdata.xml. Этот файл сам перечисляет ветки реестра,
    // которыми игра прописывается, — гадать не нужно. Проверено на Apex Legends:
    // «[HKEY_LOCAL_MACHINE\SOFTWARE\Respawn\Apex\Install Dir]», то есть ВЕНДОРСКАЯ ветка,
    // а вовсе не «EA Games», куда смотрел сканер реестра.
    private static DiscoveredGame? IdentifyEa(string folder)
    {
        var installerData = Path.Combine(folder, "__Installer", "installerdata.xml");
        if (!File.Exists(installerData))
        {
            return null;
        }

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
        var title = FirstGroup(xml, @"<gameTitle\s+locale=""en_US"">\s*([^<]+)</gameTitle>")
            ?? Path.GetFileName(folder);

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

        return new DiscoveredGame(
            "EA App",
            title.Trim(),
            folder,
            contentId,
            contentId is null ? "__Installer\\installerdata.xml" : $"installerdata.xml, contentID {contentId}",
            plan);
    }

    // ── Battle.net ────────────────────────────────────────────────────────────────
    // Маркер: .build.info в корне. Код продукта лежит в колонке «CDN Path» («tpr/sc2»),
    // а ветку реестра лаунчер заводит по человеческому имени игры.
    private static DiscoveredGame? IdentifyBattleNet(string folder)
    {
        var buildInfo = Path.Combine(folder, ".build.info");
        if (!File.Exists(buildInfo))
        {
            return null;
        }

        var product = BattleNetProduct(buildInfo);
        var name = product is not null && BlizzardProductNames.TryGetValue(product, out var known)
            ? known
            : Path.GetFileName(folder);

        var plan = new List<RegistryValue>
        {
            new($@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Blizzard Entertainment\{name}",
                "InstallPath",
                folder.TrimEnd('\\'))
        };

        return new DiscoveredGame(
            "Battle.net",
            name,
            folder,
            product,
            product is null ? ".build.info" : $".build.info, продукт {product}",
            plan);
    }

    // Коды продуктов Blizzard: в файлах игры лежит короткий код, а лаунчер помнит игру по
    // полному имени. Без этой таблицы ветка называлась бы «sc2» и лаунчер её не увидел бы.
    private static readonly Dictionary<string, string> BlizzardProductNames = new(StringComparer.OrdinalIgnoreCase)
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

    // .build.info — таблица с «|» в качестве разделителя: первая строка описывает колонки
    // («CDN Path!STRING:0»), вторая и далее — значения. Продукт достаём из «tpr/<код>».
    internal static string? BattleNetProduct(string buildInfoPath)
    {
        try
        {
            var lines = File.ReadAllLines(buildInfoPath);
            if (lines.Length < 2)
            {
                return null;
            }

            var headers = lines[0].Split('|');
            var index = Array.FindIndex(headers, h => h.StartsWith("CDN Path", StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return null;
            }

            foreach (var line in lines.Skip(1))
            {
                var cells = line.Split('|');
                if (index >= cells.Length)
                {
                    continue;
                }

                var cdnPath = cells[index].Trim();
                var slash = cdnPath.LastIndexOf('/');
                if (slash >= 0 && slash + 1 < cdnPath.Length)
                {
                    return cdnPath[(slash + 1)..];
                }
            }
        }
        catch
        {
            // битый .build.info — продукт не узнали, имя возьмём из папки
        }

        return null;
    }

    // ── GOG ───────────────────────────────────────────────────────────────────────
    // Маркер: goggame-<id>.info рядом с игрой. Идентификатор прямо в имени файла, а внутри
    // JSON с названием и списком запускаемых задач.
    private static DiscoveredGame? IdentifyGog(string folder)
    {
        string[] infos;
        try
        {
            infos = Directory.GetFiles(folder, "goggame-*.info", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return null;
        }

        if (infos.Length == 0)
        {
            return null;
        }

        var file = infos[0];
        var id = Path.GetFileNameWithoutExtension(file).Replace("goggame-", "", StringComparison.OrdinalIgnoreCase);
        var name = Path.GetFileName(folder);
        string? exe = null;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            if (document.RootElement.TryGetProperty("name", out var nameNode) && nameNode.GetString() is { } parsed)
            {
                name = parsed;
            }

            if (document.RootElement.TryGetProperty("playTasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
            {
                foreach (var task in tasks.EnumerateArray())
                {
                    if (task.TryGetProperty("path", out var pathNode) && pathNode.GetString() is { } taskPath)
                    {
                        exe = taskPath;
                        break;
                    }
                }
            }
        }
        catch
        {
            // повреждённый .info — обойдёмся именем папки
        }

        var key = $@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\GOG.com\Games\{id}";
        var plan = new List<RegistryValue>
        {
            new(key, "path", folder.TrimEnd('\\')),
            new(key, "PATH", folder.TrimEnd('\\')),
            new(key, "gameID", id),
            new(key, "gameName", name)
        };

        if (exe is not null)
        {
            plan.Add(new RegistryValue(key, "exe", Path.Combine(folder, exe)));
        }

        return new DiscoveredGame("GOG Galaxy", name, folder, id, $"goggame-{id}.info", plan);
    }

    // ── Steam ─────────────────────────────────────────────────────────────────────
    // Steam помнит игры файлами (appmanifest_<id>.acf), а не реестром, поэтому ветки для
    // него не строим — регистрация будет восстановлением манифеста.
    private static DiscoveredGame? IdentifySteam(string folder)
    {
        var appIdFile = Path.Combine(folder, "steam_appid.txt");
        string? appId = null;

        if (File.Exists(appIdFile))
        {
            try
            {
                appId = File.ReadAllText(appIdFile).Trim();
            }
            catch
            {
                appId = null;
            }
        }

        // Папка внутри steamapps\common — тоже верный признак, даже без steam_appid.txt.
        var parent = Path.GetDirectoryName(folder.TrimEnd('\\'));
        var insideSteamLibrary = parent is not null
            && string.Equals(Path.GetFileName(parent), "common", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(parent) is { } grand
            && string.Equals(Path.GetFileName(grand), "steamapps", StringComparison.OrdinalIgnoreCase);

        if (appId is null && !insideSteamLibrary)
        {
            return null;
        }

        return new DiscoveredGame(
            "Steam",
            Path.GetFileName(folder),
            folder,
            appId,
            appId is null ? "папка в steamapps\\common" : $"steam_appid.txt, appid {appId}",
            []);
    }

    // ── Epic ──────────────────────────────────────────────────────────────────────
    // Epic тоже держит установки файлами — манифестами .item. В самой игре лежит папка
    // .egstore с .mancpn, откуда берутся идентификаторы каталога.
    private static DiscoveredGame? IdentifyEpic(string folder)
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

        return new DiscoveredGame(
            "Epic Games",
            Path.GetFileName(folder),
            folder,
            appName ?? catalogItemId,
            appName is null ? ".egstore" : $".egstore, AppName {appName}",
            []);
    }

    // ── Игра без платформы ────────────────────────────────────────────────────────
    // Репак, портабл-сборка, просто скопированная папка. Регистрировать её не в чем, но
    // упаковать линкер обязан: в клубе таких игр не меньше, чем лицензионных.
    private static DiscoveredGame? IdentifyStandalone(string folder)
    {
        string[] executables;
        try
        {
            executables = Directory.GetFiles(folder, "*.exe", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return null;
        }

        // Один только exe в корне — слабый признак, но вместе с весом папки уже надёжный:
        // у игры это гигабайты данных, а не десяток файлов рядом с утилитой.
        if (executables.Length == 0 && !HasGameLikeSubfolder(folder))
        {
            return null;
        }

        if (!LooksHeavyEnough(folder))
        {
            return null;
        }

        return new DiscoveredGame(
            DiscoveredGame.StandalonePlatform,
            Path.GetFileName(folder),
            folder,
            null,
            executables.Length > 0 ? "exe в корне папки" : "папка с данными игры",
            []);
    }

    private static bool HasGameLikeSubfolder(string folder)
    {
        string[] markers = ["bin", "binaries", "game", "data", "content", "engine"];
        try
        {
            return Directory.GetDirectories(folder)
                .Any(dir => markers.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    // Порог намеренно грубый: считаем не весь объём (это минуты на гигабайтах), а размер
    // верхнего уровня плюс наличие подпапок. Задача — отсечь папку с парой утилит, а не
    // измерить игру точно.
    private static bool LooksHeavyEnough(string folder)
    {
        try
        {
            var files = Directory.GetFiles(folder, "*", SearchOption.TopDirectoryOnly);
            var topLevelBytes = files.Sum(f => new FileInfo(f).Length);
            var hasSubfolders = Directory.GetDirectories(folder).Length > 0;

            return topLevelBytes > 20L * 1024 * 1024 || hasSubfolders;
        }
        catch
        {
            return false;
        }
    }

    private static string? FirstGroup(string input, string pattern)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            input, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success && match.Groups.Count > 1 ? match.Groups[1].Value.Trim() : null;
    }
}
