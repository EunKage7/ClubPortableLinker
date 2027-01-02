namespace ClubPortableLinker;

// Кирпичи самопочинки (PackageSelfFix): что можно добавить в готовый пакет и чего нельзя.
public static partial class AutoPortableBuilder
{
    // Где программы держат своё на C: (те же корни, что у снимка «до установки», плюс LocalLow).
    internal static IReadOnlyList<string> DataRoots() =>
        [.. WatchRoots()
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow"))
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Path.GetFullPath(r).TrimEnd('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    // Общие свалки: пишут туда все подряд, настроек программы там нет.
    private static readonly HashSet<string> SharedDataFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Temp", "CrashDumps", "D3DSCache", "Packages", "INetCache", "VirtualStore", "ConnectedDevicesPlatform",
        "Comms", "SquirrelTemp", "NVIDIA", "NVIDIA Corporation", "AMD", "Intel", "Programs", "USOShared", "USOPrivate",
        "regid.1991-06.com.microsoft", "SoftwareDistribution", "Publishers", "PlaceholderTileLogoFolder", "Application Data"
    };

    internal sealed record MissingFolders(IReadOnlyList<string> Take, IReadOnlyList<string> Ask);

    // Папки, куда программа пишет, а в пакете их нет. Take — берём сами: папка появилась уже после
    // снимка «до установки» или названа как программа. Ask — программа туда пишет, но папка стояла
    // раньше и зовётся иначе: в ней могут жить данные соседей, решает оператор.
    // written — «корень\А» или «корень\А\Б» из ProgramTrace, covered — источники и цели ссылок пакета.
    internal static MissingFolders FindMissingFolders(string packageName, string mainFolder, IEnumerable<string> written,
        IReadOnlyCollection<string> covered, Func<string, bool?> existedBefore, Func<string, bool> isLink, IReadOnlyCollection<string>? roots = null)
    {
        roots ??= DataRoots();
        var tokens = BuildTokens(packageName, mainFolder);
        var mainName = Path.GetFileName(mainFolder.TrimEnd('\\'));
        var take = new List<string>();
        var ask = new List<string>();
        foreach (var path in written.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p.Length))
        {
            if (covered.Any(c => ProgramFootprint.IsUnder(path, c)) || take.Any(t => ProgramFootprint.IsUnder(path, t)))
            {
                continue;
            }

            var root = roots.Where(r => ProgramFootprint.IsUnder(path, r)).OrderByDescending(r => r.Length).FirstOrDefault();
            if (root is null || path.Length <= root.Length + 1)
            {
                continue;
            }

            var parts = path[(root.Length + 1)..].Split('\\');
            var top = Path.Combine(root, parts[0]);
            var second = parts.Length > 1 ? Path.Combine(top, parts[1]) : null;
            if (isLink(top) || !IsOwnDataFolder(packageName, tokens, top))
            {
                continue;
            }

            // Внутри уже есть наша ссылка (Вендор\Продукт): верх целиком брать нельзя — ссылка в ссылке.
            var wholeAllowed = !covered.Any(c => ProgramFootprint.IsUnder(c, top));
            if (wholeAllowed && (StartsWithOwnWord(parts[0], tokens) && IsNamedAs(parts[0], packageName, mainName) || existedBefore(top) == false))
            {
                take.Add(top);
            }
            else if (second is not null && !isLink(second) && IsNamedAs(parts[1], packageName, mainName) && IsOwnDataFolder(packageName, tokens, second))
            {
                take.Add(second);
            }
            else
            {
                var candidate = wholeAllowed ? top : second;
                if (candidate is not null && !isLink(candidate) && !ask.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                {
                    ask.Add(candidate);
                }
            }
        }

        return new MissingFolders(take, [.. ask.Where(a => !take.Any(t => ProgramFootprint.IsUnder(t, a)))]);
    }

    private static bool IsOwnDataFolder(string packageName, IReadOnlyCollection<string> tokens, string folder)
    {
        var name = Path.GetFileName(folder);
        return !SharedDataFolders.Contains(name)
               && !IsSystemComponentFolder(name)
               && !CommonFilesShared.Contains(name, StringComparer.OrdinalIgnoreCase)
               && !IsRelinkBackup(folder)
               && !IsSelfHealingFolder(folder)
               && !IsTemporaryInstallerFolder(folder)
               && !PortableEngine.IsDangerousSourceRoot(folder, packageName)
               && MapPortableTarget(folder) is not null
               && ForeignSoftware.OwnerOfPath(packageName, folder) is null
               && !PackageVerifier.LooksLikeForeignName(packageName, name)
               && !IsOtherLaunchers(folder, tokens)
               && (MatchesTokens(name, tokens) || !IsInstalledElsewhere(name));
    }

    // В Program Files стоит программа с точно таким именем — папка её. Живой случай: Windhawk
    // внедряется во все окна и пишет в ProgramData\Windhawk от имени любой программы.
    private static bool IsInstalledElsewhere(string name) =>
        new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath)
            .Any(root => root.Length > 0 && Directory.Exists(Path.Combine(root, name)));

    // Имя целиком или все его значимые слова сразу. Одного слова мало: «War Thunder» по слову «War»
    // забрал бы «Call Of Duty Black Ops Cold War», «Assassin's Creed Syndicate» — остальные части серии.
    internal static bool IsNamedAs(string value, params string?[] names)
    {
        foreach (var name in names)
        {
            var whole = ProgramFootprint.Compact(name ?? "");
            if (whole.Length < 3 || TokenStopWords.Contains(whole, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var words = SplitWords(name!).Where(w => !TokenStopWords.Contains(w, StringComparer.OrdinalIgnoreCase)).ToList();
            if (ProgramFootprint.Compact(value).Equals(whole, StringComparison.OrdinalIgnoreCase)
                || ContainsTokenAtWordStart(value, whole)
                || words.Count > 0 && words.All(w => ContainsTokenAtWordStart(value, w))
                // «Once Human Launcher» и папка OnceHuman.
                || words.Count > 1 && ContainsTokenAtWordStart(value, string.Concat(words))
                || IsCompanyOf(value, words))
            {
                return true;
            }
        }

        return false;
    }

    // Имя папки начинается со слова программы: перед ним только родовые слова и обрывки короче трёх букв
    // («7-Zip», «Launcher Zorblax»). Живой случай 24.12: «cpl-lesta-test» уехала в пакет Lesta.
    internal static bool StartsWithOwnWord(string value, IReadOnlyCollection<string> tokens)
    {
        var first = true;
        foreach (System.Text.RegularExpressions.Match word in WordRegex().Matches(value))
        {
            // com.vendor.app: обратный домен впереди имени.
            var domain = first && value.AsSpan(word.Index + word.Length).StartsWith(".") && ReverseDomains.Contains(word.Value);
            first = false;
            if (domain)
            {
                continue;
            }

            if (tokens.Any(t => value.AsSpan(word.Index).StartsWith(t, StringComparison.OrdinalIgnoreCase) && IsTokenWordEnd(value, word.Index + t.Length)))
            {
                return true;
            }

            if (word.Length >= 3 && !TokenStopWords.Contains(word.Value, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return false;
    }

    private static readonly HashSet<string> ReverseDomains = new(StringComparer.OrdinalIgnoreCase) { "com", "org", "net", "dev", "app", "io", "ru", "gg", "me" };

    // Папка названа по издателю, программа внутри: «Mozilla Firefox» и Mozilla\Firefox. Издателя целиком не берём.
    internal static bool IsProductInside(string vendor, string child, IReadOnlyCollection<string> tokens, params string?[] names) =>
        StartsWithOwnWord(child, tokens) && IsNamedAs(vendor + " " + child, names);

    // «GOG Galaxy» и GOG.com, «BattleState (Tarkov)» и Battlestate Games: первое слово имени и дальше только
    // хвост компании. Просто «Call of Duty» без хвоста — серия, её не берём.
    private static bool IsCompanyOf(string value, IReadOnlyList<string> words)
    {
        var parts = WordRegex().Matches(value).Select(m => m.Value).ToList();
        return words.Count > 0 && parts.Count > 1
               && parts[0].Equals(words[0], StringComparison.OrdinalIgnoreCase)
               && parts.Skip(1).All(p => CompanyTails.Contains(p));
    }

    private static readonly HashSet<string> CompanyTails = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "net", "org", "games", "game", "studio", "studios", "entertainment", "interactive", "software",
        "inc", "ltd", "llc", "gmbh", "corp", "corporation", "sp", "z", "o"
    };

    private static readonly HashSet<string> ClassesShelves = new(StringComparer.OrdinalIgnoreCase)
    {
        "TypeLib", "CLSID", "Interface", "AppID", "Applications", "Installer", "Local Settings", "MIME", "Extensions",
        "Record", "Component Categories", "SystemFileAssociations", "ActivatableClasses", "Drive", "Directory", "Folder", "*", "AllFilesystemObjects", "AppUserModelId"
    };

    private static bool IsClassesShelf(IReadOnlyList<string> parts)
    {
        if (!parts[0].Equals("Classes", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var inside = parts.Skip(1).SkipWhile(p => p.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase)).ToList();
        return inside.Count == 0 || inside.Count == 1 && (ClassesShelves.Contains(inside[0]) || RecipeStore.SystemClasses.Contains(inside[0], StringComparer.OrdinalIgnoreCase));
    }

    // Папка или ветка другого известного лаунчера (Epic, Riot…), если сам пакет не о нём.
    private static bool IsOtherLaunchers(string path, IReadOnlyCollection<string> tokens) =>
        ForeignVendorFragments.Any(f => ContainsVendorFragment(path, f.Fragment) && !MatchesTokens(f.Fragment, tokens))
        // Папка названа ровно как программа из каталога (Discord, Roblox…).
        || LauncherCatalog.All.Any(l => ProgramFootprint.Compact(l.Name).Equals(ProgramFootprint.Compact(Path.GetFileName(path)), StringComparison.OrdinalIgnoreCase)
                                        && !MatchesTokens(l.Name, tokens));

    // Своя ли это ветка: названа как программа или значения ведут в её папки — и при этом не
    // запрещённая, не системная, не чужая. .reg импортируется под админом на каждом старте,
    // поэтому «возможно, пригодится» сюда не попадает.
    internal static bool IsOwnRegistryKey(string packageName, string mainFolder, string key, IReadOnlyList<string> programFolders, IRegistryView registry)
    {
        var tokens = BuildTokens(packageName, mainFolder);
        if (PackageTrust.FindForbiddenInText($"[{key}]").Count > 0 || IsTooBroadRegistryKey(key) || RollbackDrill.IsSystemKey(key)
            || IsOtherLaunchers(key, tokens) || PackageVerifier.LooksLikeForeignRegistryKey(packageName, key))
        {
            return false;
        }

        var parts = NormalizeRegistryKey(key).Split('\\').SkipWhile(p => !p.Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase)).Skip(1)
            .SkipWhile(p => p.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase)).ToList();
        // Classes\TypeLib, Classes\CLSID… — общие полки Windows: внутри есть и наше, но целиком
        // это регистрация всех программ ПК. Живой случай: WinMerge взял бы весь TypeLib.
        if (parts.Count == 0 || IsClassesShelf(parts))
        {
            return false;
        }

        var system = parts[0].Equals("Classes", StringComparison.OrdinalIgnoreCase) || parts[0].Equals("Microsoft", StringComparison.OrdinalIgnoreCase);
        return (!system && parts.Any(p => IsNamedAs(p, packageName, Path.GetFileName(mainFolder.TrimEnd('\\')))))
               || ProgramFootprint.PointsInto(registry, key, programFolders,
                   // У COM-класса путь лежит в InprocServer32 — смотрим вглубь. У остальных только сам ключ
                   // и только «путь установки»: внутри может быть сосед, а списки недавних файлов и доки
                   // просто помнят чужой exe. Вложенное своё найдёт OwnRegistryKeysWithin.
                   depth: system ? 3 : 0, locationNamesOnly: !system) is not null;
    }

    // Сама ветка или то своё, что лежит внутри неё. Живой случай: установщик завёл
    // Software\Вендор\Activation\Программа, в «новых» числится верхняя Software\Вендор — имя чужое,
    // а нужное внутри. Берём только вложенную: рядом у вендора может лежать другая программа.
    internal static IReadOnlyList<string> OwnRegistryKeysWithin(string packageName, string mainFolder, string key, IReadOnlyList<string> programFolders, IRegistryView registry)
    {
        // Полки Classes длинные (CLSID — тысячи ключей), зато вглубь по чужим классам не ходим.
        const int maxDepth = 3;
        var inClasses = key.Contains(@"\Classes\", StringComparison.OrdinalIgnoreCase);
        var maxVisited = inClasses ? 20_000 : 500;
        var own = new List<string>();
        var queue = new Queue<(string Key, int Depth)>([(key, 0)]);
        for (var visited = 0; queue.Count > 0 && visited < maxVisited; visited++)
        {
            var (current, depth) = queue.Dequeue();
            if (IsOwnRegistryKey(packageName, mainFolder, current, programFolders, registry))
            {
                own.Add(current);
            }
            else if (depth < (inClasses ? 1 : maxDepth) && !RollbackDrill.IsSystemKey(current))
            {
                foreach (var child in registry.SubKeyNames(current))
                {
                    queue.Enqueue((current + @"\" + child, depth + 1));
                }
            }
        }

        return own;
    }

    // Экспорт одной своей ветки в готовый пакет. false — не вышло или ветка оказалась чужой.
    internal static bool AddOwnRegistryKey(AppProfile profile, string portableRoot, string key, Action<string> log)
    {
        var folder = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "Registry");
        Directory.CreateDirectory(folder);
        // Отпечаток пути — чтобы 32- и 64-битная ветки с одним хвостом не затёрли друг друга.
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key.ToUpperInvariant())))[..6];
        var name = SafeFileName(profile.Name + "__" + FriendlyRegistryName(key));
        var fileName = (name.Length > 120 ? name[..120] : name) + "_" + hash + ".reg";
        var file = Path.Combine(folder, fileName);
        if (!ProcessReturnsZero(RegExePath, $"export \"{key}\" \"{file}\" /y") || !File.Exists(file))
        {
            return false;
        }

        NormalizeExport(file, profile, log);
        if (!PackageTrust.KeepExport(file, key, log))
        {
            return false;
        }

        if (ForeignSoftware.OwnerOfRegistryFile(profile.Name, file) is { } owner)
        {
            File.Delete(file);
            log($"Пропущено: {key} — ветка другой программы ({owner}).");
            return false;
        }

        profile.RegistryFiles.Add(@"{portableRoot}\" + ConfigStore.PortableDirectoryName + @"\Registry\" + fileName);
        return true;
    }

    // Протоколы программы (link2ea://…), которые есть на этом ПК, но которых нет в пакете.
    internal static List<string> MissingProtocols(AppProfile profile, string portableRoot, IRegistryView registry)
    {
        // Лёгкий пакет: лаунчер стоит в образе вместе со своими ссылками, дописывать нечего.
        if (!profile.AllLinks().Any() && GameFileWriter.RecipesOfPackage(portableRoot).Count > 0)
        {
            return [];
        }

        var folders = RollbackDrill.ProgramRoots(profile, portableRoot);
        var covered = GameSync.ReadCoveredRegistryKeys(profile);
        return ProgramFootprint.ProtocolKeys(registry, folders)
            .Where(key => !covered.Any(c => GameSync.KeyCoveredBy(key, c))
                          && !PackageVerifier.LooksLikeForeignRegistryKey(profile.Name, key)
                          && PackageTrust.FindForbiddenInText($"[{key}]").Count == 0
                          // Тот же отбор, что при экспорте: иначе «Починить» обещает и не добавляет.
                          && ForeignSoftware.OwnerOfRegistryText(profile.Name, $"[{key}]\r\n@=\"{registry.Value(key + @"\shell\open\command", "")}\"") is null)
            .ToList();
    }

    internal static LinkRule? NewLink(string source) => MapPortableTarget(source) is { } target
        ? new LinkRule { Name = Path.GetFileName(source.TrimEnd('\\')), Source = source, Target = target }
        : null;
}
