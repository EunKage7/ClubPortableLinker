namespace ClubPortableLinker;

// Галочка игры в пакете должна реально выключать её регистрацию.
//
// Run.bat импортирует ВСЕ *.reg из .portable\Registry глобом (for /r) — это намеренно: у
// Ubisoft reg игр живут в Registry\Games\<игра>\ и не все записаны в манифест, старые пакеты
// на это опираются. Поэтому снятая галочка раньше выключала только ссылки и батники игры, а
// её reg продолжал импортироваться на каждом запуске.
//
// Решение без правки глоба: у выключенной игры её .reg переименовываются в *.reg.off (глоб
// *.reg и в cmd, и в .NET их не берёт: расширение у файла — «off»), включение возвращает
// имена. Манифест хранит прежние пути *.reg — включил галочку, и всё на своих местах.
// Старые пакеты не ломаются: пока галочки не трогали, ни одного .off нет.
public static class GameRegistryToggle
{
    public const string OffSuffix = ".off";

    // Привести файлы на диске в соответствие галочкам. Возвращает число переименованных файлов.
    public static int Apply(AppProfile profile, Action<string> log)
    {
        var root = SafeFull(PathTokens.Expand(profile.PortableRoot, profile));
        if (root is null || !Directory.Exists(root))
        {
            log("Галочки игр: папка пакета не найдена — reg игр не трогаю.");
            return 0;
        }

        var registry = Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry");
        var games = Path.Combine(registry, "Games");
        var changed = 0;
        foreach (var game in profile.Games)
        {
            foreach (var file in FilesOf(game, profile, registry, games))
            {
                changed += game.Enabled ? TurnOn(file, log) : TurnOff(file, log);
            }
        }

        if (changed > 0)
        {
            log($"Галочки игр: reg-файлов переключено — {changed}.");
        }

        return changed;
    }

    // Reg-файлы игры: из манифеста (только внутри .portable\Registry) плюс всё из её личной
    // папки Registry\Games\<игра>\ — туда пишет захват по снимку, и не всё попадает в манифест.
    // Общий корень Registry\Games не трогаем целиком: там лежат файлы и других игр.
    internal static IEnumerable<string> FilesOf(GameModule game, AppProfile profile, string registry, string games)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in game.RegistryFiles)
        {
            string? path;
            try { path = SafeFull(PathTokens.Expand(entry, profile)); }
            catch { path = null; }
            if (path is null || !Inside(path, registry)) continue;
            path = Strip(path);
            if (seen.Add(path)) yield return path;
            var dir = Path.GetDirectoryName(path);
            if (dir is not null && Inside(dir, games) && !Same(dir, games)) folders.Add(dir);
        }

        foreach (var name in new[] { game.Name, SafeName(game.Name) })
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var own = SafeFull(Path.Combine(games, name));
            if (own is not null && Inside(own, games) && !Same(own, games)) folders.Add(own);
        }

        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                    .Where(f => f.EndsWith(".reg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".reg" + OffSuffix, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            catch
            {
                continue;
            }

            foreach (var f in files)
            {
                var path = Strip(f);
                if (seen.Add(path)) yield return path;
            }
        }
    }

    private static int TurnOff(string reg, Action<string> log)
    {
        if (!File.Exists(reg)) return 0;
        try
        {
            File.Move(reg, reg + OffSuffix, overwrite: true);
            return 1;
        }
        catch (Exception ex)
        {
            log($"  ✖ не выключил {Path.GetFileName(reg)}: {ex.Message}");
            return 0;
        }
    }

    private static int TurnOn(string reg, Action<string> log)
    {
        var off = reg + OffSuffix;
        if (!File.Exists(off)) return 0;
        try
        {
            // Есть и .reg, и .off (свежий захват после выключения) — свежий .reg главнее.
            if (File.Exists(reg)) { File.Delete(off); return 1; }
            File.Move(off, reg);
            return 1;
        }
        catch (Exception ex)
        {
            log($"  ✖ не включил {Path.GetFileName(reg)}: {ex.Message}");
            return 0;
        }
    }

    // Путь .reg без хвоста .off — по нему решаем, в какую сторону переключать.
    private static string Strip(string path) =>
        path.EndsWith(".reg" + OffSuffix, StringComparison.OrdinalIgnoreCase) ? path[..^OffSuffix.Length] : path;

    private static string SafeName(string value)
    {
        var bad = Path.GetInvalidFileNameChars();
        return new string(value.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
    }

    private static string? SafeFull(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path).TrimEnd('\\'); }
        catch { return null; }
    }

    private static bool Inside(string path, string folder) =>
        path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static bool Same(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
