namespace ClubPortableLinker;

// Каталог «изученных» платформ-лаунчеров: единый список того, что линкер умеет
// собирать спец-правилами (AutoPortableBuilder.Add*Rules). Используется UI-вкладкой
// «Платформы» для показа, авто-поиска установки на ПК и быстрой сборки/рецепта.
//
// Name ДОЛЖЕН попадать в соответствующий Is*-детектор (по подстроке), чтобы при
// сборке сработало нужное спец-правило. DefaultDirs — типовые папки установки
// (первая существующая считается «найденной» и подставляется как источник).
// Notes — то, что оператор должен знать ДО сборки: где программа держит аккаунт, есть ли
// службы/античит, обновляется ли сама, проверен ли путь живьём. Показывается при выборе.
// MarkerFile — файл, который ДОЛЖЕН лежать в папке, чтобы считать программу установленной.
// Без него прерванная установка (папка с парой id-файлов) выдавала себя за готовый лаунчер.
// Slug — Id рецепта recipes/<id>.json (схема v2). Не задан — берётся из имени (латиница и цифры).
public sealed record KnownLauncher(string Name, string Hint, string[] DefaultDirs, string Notes = "", string MarkerFile = "", string? Slug = null)
{
    public string Id => Slug ?? MakeSlug(Name);

    internal static string MakeSlug(string name) =>
        new string(name.ToLowerInvariant().Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9').ToArray());
}

public sealed record LauncherStatus(KnownLauncher Launcher, string? Folder)
{
    public bool Installed => !string.IsNullOrEmpty(Folder);
}

public static class LauncherCatalog
{
    private static string PF(params string[] parts) =>
        Path.Combine(new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) }.Concat(parts).ToArray());

    private static string PFx86(params string[] parts) =>
        Path.Combine(new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }.Concat(parts).ToArray());

    private static string PD(params string[] parts) =>
        Path.Combine(new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) }.Concat(parts).ToArray());

    private static string APD(params string[] parts) =>
        Path.Combine(new[] { Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) }.Concat(parts).ToArray());

    // Путь, который игрок выбирает сам при установке. Такие лаунчеры надёжно собираются только
    // снимком: «Шаг 1 → установить → Шаг 2» ловит всё, где бы оно ни встало.
    private const string ChosenPath = "Папку игрок выбирает при установке — если не нашлось, соберите снимком (Шаг 1 → установка → Шаг 2).";

    private static string LAD(params string[] parts) =>
        Path.Combine(new[] { Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) }.Concat(parts).ToArray());

    // Платформа, описанная рецептом (recipes/<id>.json): имя, подсказка, папки установки и
    // маркер берутся из рецепта, а не из этого списка.
    private static KnownLauncher FromRecipe(string id)
    {
        var recipe = RecipeStore.Require(id);
        var marker = recipe.Detect.Install.Select(i => i.Marker).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)) ?? "";
        return new KnownLauncher(recipe.Name, recipe.Hint, AutoPortableBuilder.RecipeInstallDirs(recipe), recipe.Notes, marker, Slug: id);
    }

    // Полный список изученных платформ. Порядок — как удобно видеть в окне.
    public static IReadOnlyList<KnownLauncher> All { get; } =
    [
        new("Steam", "Valve Steam (steam.exe)", [PFx86("Steam"), PF("Steam")]),
        FromRecipe("epic"),
        FromRecipe("battlenet"),
        FromRecipe("ea"),
        FromRecipe("ubisoft"),
        new("GOG Galaxy", "GOG Galaxy (GalaxyClient.exe)", [PFx86("GOG Galaxy"), PF("GOG Galaxy")], MarkerFile: "GalaxyClient.exe"),
        new("Rockstar Games", "Rockstar Games Launcher", [PF("Rockstar Games", "Launcher"), PFx86("Rockstar Games", "Launcher")]),
        new("Riot Client", "Riot Games (Valorant/LoL)", [PF("Riot Games"), PFx86("Riot Games")]),
        new("FACEIT", "FACEIT Anti-Cheat", [PF("FACEIT AC"), PFx86("FACEIT AC")]),
        new("BlueStacks", "BlueStacks (Android-эмулятор)", [PF("BlueStacks_nxt"), PFx86("BlueStacks_nxt")]),
        new("RSI Launcher", "Star Citizen (RSI)", [PF("Roberts Space Industries", "RSI Launcher")]),
        new("RAGE MP", "RAGE Multiplayer (GTA RP)", [@"C:\RAGEMP", @"C:\RAGE MP"]),
        new("Wargaming Game Center", "World of Tanks/Warships (wgc.exe)", [PD("Wargaming.net", "GameCenter"), PFx86("Wargaming.net", "GameCenter"), PF("Wargaming.net", "GameCenter")],
            "Новые версии ставятся в ProgramData\\Wargaming.net\\GameCenter, старые — в Program Files. Обновляется сам. Папка без wgc.exe = установка не завершена.",
            MarkerFile: "wgc.exe", Slug: "wargaming"),
        FromRecipe("lesta"),
        new("BattleState (Tarkov)", "Escape from Tarkov (BsgLauncher)", [@"C:\Battlestate Games\BsgLauncher", PF("Battlestate Games", "BsgLauncher")]),
        new("VK Play", "VK Play (Warface, STALCRAFT…)", [LAD("VKPlay"), LAD("GameCenter"), PF("VK", "VK Play")]),
        new("4game", "4game / Innova (L2, Aion, BDO)", [PFx86("4game"), PF("4game"), LAD("4game")]),
        // ---- список клуба (2026-12-13). Пути «проверен» — видели живьём на этой машине. ----
        new("Roblox", "Roblox Player (RobloxPlayerBeta.exe)", [PF("Roblox"), PFx86("Roblox"), LAD("Roblox")],
            "Путь проверен. Плеер в Versions\\version-<hash> — Run.bat сам берёт свежую папку после обновления. Закройте Roblox перед сборкой."),
        new("Discord", "Discord (Squirrel, Discord.exe)", [LAD("Discord")],
            "Путь проверен. Сессия входа (%APPDATA%\\discord\\Local Storage и т.п.) стирается при старте пакета — каждый гость входит сам. Обновляется сам (app-<версия>), запускается стаб Discord.exe. Где Discord режут — нужен обход блокировки отдельно."),
        new("Arizona Games Launcher", "Arizona / Родина RP (Electron)", [LAD("Programs", "Arizona Games Launcher"), APD("arizona-launcher")],
            "Путь проверен. Аккаунт и путь к игре — %APPDATA%\\arizona-launcher. Клиент в bin\\<проект> после распаковки не нужен (11 ГБ). Игру держите на игровом диске."),
        new("ICCup", "ICCup Launcher (StarCraft/WarCraft III)", [PFx86("ICCup", "Launcher"), PFx86("ICCup"), PF("ICCup")],
            "Путь проверен (Program Files (x86)\\ICCup). Пустая папка Launcher = лаунчер не доустановлен — поставьте заново."),
        new("HoYoPlay", "HoYoverse: Genshin, HSR, ZZZ (launcher.exe)", [PF("HoYoPlay"), PFx86("HoYoPlay"), @"C:\HoYoPlay"],
            "Ветки HKCU\\Software\\Cognosphere\\HYP, кэш %LOCALAPPDATA%\\HoYoPlay. Обновляется сам. Игры ставит отдельно — держите их на игровом диске. " + ChosenPath),
        new("Gaijin.net", "War Thunder (launcher.exe, Gaijin)", [LAD("WarThunder"), LAD("Gaijin", "Program Files (x86)", "NetAgent")],
            "Путь проверен (18.12): лаунчер и САМА ИГРА — одна папка, по умолчанию %LOCALAPPDATA%\\WarThunder (~25 ГБ после докачки). " +
            "Настройки — Documents\\My Games\\WarThunder, кэш — ProgramData\\WarThunder и Gaijin. Пакет не нужен: держите папку на игровом диске и запускайте launcher.exe ярлыком (проверено 24.12).",
            MarkerFile: "gaijin_downloader.exe"),
        new("Pearl Abyss (Black Desert)", "Black Desert (BlackDesertLauncher.exe)", [@"C:\Pearlabyss", PFx86("Black Desert Online"), PF("Pearl Abyss")],
            "Путь не изучен живьём. Античит XIGNCODE ставится игрой на запуске. " + ChosenPath),
        new("Astrum (Warface RU)", "Warface RU — лаунчер Astrum", [LAD("Programs", "astrum-launcher"), PF("Astrum"), PFx86("Astrum")],
            "Путь не изучен живьём — лаунчер новый (2025). " + ChosenPath),
        new("Delta Force", "Delta Force (TiMi/Garena)", [PF("Delta Force"), @"C:\Delta Force", PFx86("Delta Force"), LAD("DeltaForceMiniloader")],
            "Античит ACE — драйвер в System32\\drivers и ProgramData\\AntiCheatExpert, ставится из папки игры (AntiCheatExpert\\ACE-Setup64.exe) под админом. " + ChosenPath),
        new("Arena Breakout Infinite", "Arena Breakout: Infinite (лаунчер)", [PF("Arena Breakout Infinite"), @"C:\Arena Breakout Infinite", PFx86("Arena Breakout Infinite")],
            "Античит ACE, как у Delta Force: драйвер ставится игрой под админом. " + ChosenPath),
        new("TLauncher", "Minecraft через TLauncher (install.bat / TLauncher.exe)", [APD(".minecraft"), APD(".tlauncher")],
            "Мир, настройки и аккаунты — %APPDATA%\\.minecraft и .tlauncher. Если запуск через install.bat — укажите его запускателем: Run.bat умеет стартовать .bat. Нужна Java (в образ C:)."),
        new("NetEase (Once Human)", "Once Human Launcher (NetEase)", [PF("Once Human Launcher"), PF("Once Human"), @"C:\Once Human"],
            "Путь не изучен живьём. Античит NetEase ставит драйвер на запуске игры. " + ChosenPath),
        new("Kuro (Wuthering Waves)", "Wuthering Waves (launcher.exe)", [PF("Wuthering Waves"), @"C:\Wuthering Waves", PFx86("Wuthering Waves")],
            "Игра — в подпапке «Wuthering Waves Game», держите её на игровом диске. " + ChosenPath),
        new("Minecraft Launcher", "Официальный Minecraft Launcher (Xbox)", [PFx86("Minecraft Launcher"), PF("Minecraft Launcher"), APD(".minecraft")],
            "Путь проверен (18.12): MSI-версия — Program Files (x86)\\Minecraft Launcher, а игра, профили, вход и путь к игре — %APPDATA%\\.minecraft (появляется при первом запуске, правило берёт её в пакет сразу). Store/Xbox-версия — MSIX в WindowsApps, её не переносим.",
            MarkerFile: "MinecraftLauncher.exe"),
        new("NextRP", "NextRP Launcher (GTA RP)", [LAD("Programs", "NextRP"), LAD("Programs", "nextrp-launcher"), LAD("Programs", "next-rp-launcher")],
            "Путь не изучен живьём. Electron-лаунчеры RP-проектов обновляются сами — пакет это переживает (втягивает обновлённую программу). " + ChosenPath),
        new("Majestic", "Majestic RP Launcher (GTA V RP)", [LAD("MajesticLauncher"), LAD("Programs", "majestic-launcher")],
            "Путь проверен (18.12): бинари — %LOCALAPPDATA%\\MajesticLauncher, настройки и вход — %APPDATA%\\majestic-launcher " +
            "(появляется при первом запуске). GTA V ищет по реестру Rockstar/Steam/Epic — пакет перед запуском прописывает " +
            "найденную на игровом диске GTA V (D:\\OnlineGames, D:\\Games, Steam…).",
            MarkerFile: "Majestic Launcher.exe"),
        new("EVE Online", "EVE Online Launcher (Squirrel)", [LAD("eve-online"), LAD("CCP", "EVE")],
            "Лаунчер — %LOCALAPPDATA%\\eve-online (app-<версия>, запускать стаб eve-online.exe), настройки — %LOCALAPPDATA%\\CCP\\EVE. Клиент игры — своя папка, держите на игровом диске."),
        new("GameLoop", "GameLoop — PUBG Mobile, Brawl Stars (AppMarket.exe)", [PF("TxGameAssistant"), PFx86("TxGameAssistant")],
            "Ставится в Program Files\\TxGameAssistant. Драйвер эмулятора aow_drv лежит в версионной папке UI\\<версия>, есть служба QMEmulatorService — пакет регистрирует службы сам. Нужна виртуализация (VT-x) в BIOS."),
        new("BFME All in One", "Battle for Middle-earth — All in One Launcher", [PF("BFME All In One Launcher"), LAD("Programs", "bfme-all-in-one-launcher"), LAD("Programs", "BFME All In One Launcher")],
            "Путь не изучен живьём. Сами игры BFME — на игровом диске, их реестр (ключи EA Games) нужен — соберите снимком. " + ChosenPath),
        new("DaVinci Resolve", "Blackmagic DaVinci Resolve (Resolve.exe)", [PF("Blackmagic Design", "DaVinci Resolve"), PFx86("Blackmagic Design", "DaVinci Resolve")]),
    ];

    public static string? TryLocate(KnownLauncher launcher)
    {
        foreach (var dir in launcher.DefaultDirs)
        {
            try
            {
                if (IsReachable(dir) &&
                    (string.IsNullOrEmpty(launcher.MarkerFile) || File.Exists(Path.Combine(dir, launcher.MarkerFile))))
                {
                    return dir;
                }
            }
            catch
            {
                // недоступный путь — пропускаем
            }
        }

        return null;
    }

    // Directory.Exists верит и битой ссылке: игровой диск отключили, а Epic «установлен», потому что
    // ссылкой стоит сама его папка. Смотрим, есть ли то, куда она ведёт.
    internal static bool IsReachable(string folder) =>
        Directory.Exists(folder) && Directory.Exists(PlatformGameScanner.ResolveThroughLinks(folder));

    // Каталог плюс лаунчеры, которых в нём нет, но их проверили на этом ПК (--check-launcher).
    public static IReadOnlyList<LauncherStatus> DetectAll()
    {
        var found = All.Select(l => new LauncherStatus(l, TryLocate(l))).ToList();
        foreach (var check in LauncherCheckStore.Load())
        {
            if (IsReachable(check.ExpandedFolder) &&
                !found.Any(s => s.Folder is { } f && (ProgramFootprint.IsUnder(f, check.ExpandedFolder) || ProgramFootprint.IsUnder(check.ExpandedFolder, f))))
            {
                // Имя — ключ строки в окне: у нового Epic оно может совпасть со старым.
                var name = found.Any(s => s.Launcher.Name.Equals(check.Name, StringComparison.OrdinalIgnoreCase)) ? check.Name + " (новый)" : check.Name;
                found.Add(new LauncherStatus(new KnownLauncher(name, check.Exe, [check.ExpandedFolder], Slug: check.Id), check.ExpandedFolder));
            }
        }

        return found;
    }
}
