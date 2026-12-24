using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

public enum WatchKind
{
    /// <summary>Линкер заметил и сам поправил.</summary>
    Fixed,
    /// <summary>Поправит сам при следующей проверке — сейчас рано или файлы заняты.</summary>
    Waiting,
    /// <summary>Решить может только человек: сказано, что сделать.</summary>
    NeedsYou
}

/// <summary>Одна строка итога для человека: что случилось и (если нужен он) что сделать.</summary>
public sealed record WatchNote(WatchKind Kind, string Code, string Text, string? WhatToDo = null)
{
    public string Line => WhatToDo is null ? Text : Text + " " + WhatToDo;
}

/// <summary>Что слежению можно менять.</summary>
/// <param name="Quick">Фоновый обход: без разбора переносимости (он читает файлы программ).</param>
/// <param name="Harden">Закрывать открытые пакеты от записи. null — человека ещё не спросили:
/// пакет не трогаем, а в итоге просим решить.</param>
public sealed record WatchOptions(bool Quick = false, bool? Harden = null);

// Память слежения по пакету: .portable\watch.json. Без неё нельзя отличить «игру удалили» от
// «игру прямо сейчас переносят или переустанавливают».
public sealed class PackageWatchState
{
    /// <summary>Игра → когда впервые увидели, что её папки нет (UTC).</summary>
    public Dictionary<string, DateTime> MissingSince { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Пакет открыли обратно вручную: сам линкер его больше не закрывает.</summary>
    public bool KeepOpen { get; set; }

    /// <summary>Права мест пакета до закрытия (путь внутри пакета → SDDL).</summary>
    public Dictionary<string, string>? AclBefore { get; set; }

    internal static string PathFor(string root) =>
        Path.Combine(Path.GetFullPath(root), ConfigStore.PortableDirectoryName, "watch.json");

    public static PackageWatchState Load(string root)
    {
        try
        {
            var state = JsonSerializer.Deserialize<PackageWatchState>(File.ReadAllText(PathFor(root))) ?? new PackageWatchState();
            state.MissingSince = new Dictionary<string, DateTime>(state.MissingSince ?? [], StringComparer.OrdinalIgnoreCase);
            return state;
        }
        catch
        {
            return new PackageWatchState();   // нет файла или битый — начинаем с чистого листа
        }
    }

    public void Save(string root)
    {
        var path = PathFor(root);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}

// Слежение: линкер сам замечает, что пакет отстал от жизни, и сам поправляет.
//
// Раньше проверка почти всё это видела, но заканчивала словами «примите версию:
// --accept-launcher» или «--sync-games --prune», то есть решать и печатать команды должен был
// человек. Здесь решения, которые можно принять по фактам, принимает линкер:
//   • лаунчер обновился и новых папок не завёл — принять версию;
//   • завёл СВОЮ папку уже после обновления — забрать её в пакет;
//   • игру перенесли — взять её свежую регистрацию из лаунчера;
//   • игры нет дольше суток — убрать регистрацию в карантин.
// Человеку остаётся то, что по фактам не решить, и каждая такая строка говорит, что сделать.
// Всё обратимо: .reg лежат в .portable\Removed, папки возвращает --restore-package.
public static class PackageWatch
{
    // Удалённую игру убираем не с первого взгляда: её могут переносить или переустанавливать.
    // 20 часов, а не 24: ежедневная проверка «в то же время» иначе промахивалась бы на минуты.
    internal static readonly TimeSpan MissingGrace = TimeSpan.FromHours(20);

    // ─── игры ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Каким удалённым играм пора убрать регистрацию. Обновляет память слежения: новые
    /// пропажи запоминает, вернувшиеся забывает.
    /// </summary>
    internal static HashSet<string> DueForPrune(
        PackageWatchState state, IReadOnlyList<GameStaleness> games, DateTime nowUtc, List<WatchNote> notes)
    {
        var due = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = games.Where(g => g.State == GamePathState.Missing).ToList();
        foreach (var back in state.MissingSince.Keys.Where(n => !missing.Any(m => m.Game.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            state.MissingSince.Remove(back);
        }

        // Пропали ВСЕ игры разом — это не «удалили все», а библиотеку перенесли или не докопировали.
        var judged = games.Count(g => g.State != GamePathState.Unknown);
        var allGone = missing.Count > 1 && missing.Count == judged;

        foreach (var item in missing)
        {
            var name = item.Game.Name;
            if (!state.MissingSince.TryGetValue(name, out var since) || since > nowUtc)
            {
                state.MissingSince[name] = since = nowUtc;
            }

            if (allGone || !item.SafeToPrune)
            {
                continue;
            }

            if (nowUtc - since >= MissingGrace)
            {
                due.Add(name);
            }
            else
            {
                notes.Add(new WatchNote(WatchKind.Waiting, "game_files_missing",
                    $"Игры «{name}» нет на диске. Если она не вернётся, через сутки уберу её из пакета сам."));
            }
        }

        if (allGone)
        {
            notes.Add(new WatchNote(WatchKind.NeedsYou, "game_files_missing",
                $"Пропали сразу все игры пакета ({missing.Count}).",
                "Проверь, на месте ли папка с играми. Если их правда удалили, нажми «Навести порядок в играх»."));
        }
        else
        {
            foreach (var item in missing.Where(m => !m.SafeToPrune))
            {
                notes.Add(new WatchNote(WatchKind.NeedsYou, "game_files_missing",
                    $"Нет ни игры «{item.Game.Name}», ни папки, где она лежала.",
                    "Проверь, не переименовали ли папку с играми. Если игру удалили, нажми «Навести порядок в играх»."));
            }
        }

        return due;
    }

    /// <summary>
    /// Игру перенесли: в пакете старый путь, а лаунчер знает её на новом месте. Старые .reg
    /// уходят в карантин, свежие берём у лаунчера. Возвращает имена обновлённых игр.
    /// </summary>
    internal static List<string> RefreshMovedGames(
        AppProfile profile, string portableRoot, IReadOnlyList<GameStaleness> games,
        IReadOnlyList<GameCoverage> installed, Action<string> log)
    {
        var refreshed = new List<string>();
        foreach (var item in games.Where(g => g.State is GamePathState.Missing or GamePathState.WrongDrive))
        {
            var live = installed.FirstOrDefault(c => c.Game.Name.Equals(item.Game.Name, StringComparison.OrdinalIgnoreCase));
            if (live is null || live.DataOnSystemDrive || live.Game.RegistryKeys.Count == 0
                || string.IsNullOrWhiteSpace(live.Game.InstallDir) || !Directory.Exists(live.Game.InstallDir))
            {
                continue;
            }

            var quarantine = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, PackageCleaner.QuarantineFolderName,
                "moved-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..4]);
            Directory.CreateDirectory(quarantine);

            // Все файлы со старым путём, а не только главный: Run.bat импортирует папку целиком,
            // и забытый старый .reg перебил бы свежий.
            var entries = item.Game.RegistryFiles.ToList();
            var moved = new List<(string From, string To)>();
            try
            {
                foreach (var file in item.Paths.Select(p => p.RegFile).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var to = Path.Combine(quarantine, moved.Count + "-" + Path.GetFileName(file));
                    File.Move(file, to);
                    moved.Add((file, to));
                }

                item.Game.RegistryFiles.RemoveAll(e =>
                    moved.Any(m => m.From.Equals(Path.GetFullPath(PathTokens.Expand(e, profile)), StringComparison.OrdinalIgnoreCase)));
                var fresh = GameSync.Sync(profile, portableRoot, [live with { InManifest = true, RegistryCovered = false }], log);
                var stillStale = GameStalenessCheck.Analyze(profile).FirstOrDefault(g => ReferenceEquals(g.Game, item.Game));
                if (fresh > 0 && stillStale?.State == GamePathState.Ok)
                {
                    refreshed.Add(item.Game.Name);
                    continue;
                }

                log($"  {item.Game.Name}: свежей регистрации у лаунчера взять не вышло — возвращаю прежнюю.");
            }
            catch (Exception ex)
            {
                log($"  {item.Game.Name}: {ex.Message} — возвращаю прежнюю регистрацию.");
            }

            foreach (var (from, to) in moved)
            {
                File.Move(to, from, overwrite: true);
            }

            // Новые файлы неудачного захвата импортировать нельзя — их строк в манифесте не будет.
            foreach (var extra in item.Game.RegistryFiles.Except(entries, StringComparer.OrdinalIgnoreCase))
            {
                File.Delete(Path.GetFullPath(PathTokens.Expand(extra, profile)));
            }

            item.Game.RegistryFiles = entries;
        }

        return refreshed;
    }

    // ─── лаунчер обновился ──────────────────────────────────────────────────────────

    // Чем может кончаться имя папки ТОЙ ЖЕ программы: «EpicGamesLauncher» → «EpicGamesUpdater».
    private static readonly HashSet<string> OwnSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "launcher", "app", "client", "data", "updater", "update", "helper", "service", "services",
        "cache", "logs", "config", "settings", "web", "crashes", "components"
    };

    /// <summary>
    /// Папка точно принадлежит программе пакета: имя то же (с точностью до «Launcher», «Updater»…)
    /// и появилась она ПОСЛЕ версии, с которой собран пакет. Похожего имени мало: Wargaming.net
    /// когда-то находил «своим» Microsoft.NET.
    /// </summary>
    internal static bool IsOwnFreshFolder(string folder, DateTime createdUtc, DateTime stampedUtc, IEnumerable<string> ownNames)
    {
        var name = Compact(Path.GetFileName(folder.TrimEnd('\\')));
        return createdUtc > stampedUtc && ownNames
            .Select(n => TrimSuffix(Compact(n)))
            .Any(own => own.Length >= 5 && name.StartsWith(own, StringComparison.Ordinal) && OwnSuffixes.Contains(name[own.Length..]));
    }

    private static string Compact(string name) => Regex.Replace(name, @"[^\p{L}\p{Nd}]+", "").ToLowerInvariant();

    private static string TrimSuffix(string name)
    {
        var suffix = OwnSuffixes.Where(s => s.Length > 0 && name.EndsWith(s, StringComparison.Ordinal)).MaxBy(s => s.Length);
        return suffix is not null && name.Length - suffix.Length >= 5 ? name[..^suffix.Length] : name;
    }

    /// <summary>
    /// Лаунчер обновился: сверить, что он завёл вне пакета, забрать своё и принять версию.
    /// true — пакет поменялся (манифест уже сохранён).
    /// </summary>
    internal static bool FollowLauncher(
        string root, PortableConfig config, AppProfile profile, IReadOnlyCollection<string> claimedByOthers,
        List<WatchNote> notes, Action<string> log)
    {
        var drift = LauncherStamps.FindDrift(profile);
        if (drift.Count == 0)
        {
            // Номер версии уже принят, а папка в пакете прежняя (отметку поставили после обновления).
            if (!VersionFolder.IsBehind(profile))
            {
                return false;
            }

            Accept(root, config, profile, log);
            notes.Add(new WatchNote(WatchKind.Fixed, "launcher_updated", "Программа обновилась в новую папку: записал её в пакет."));
            return true;
        }

        var what = string.Join(", ", drift.Select(d => $"«{d.Batch}» {d.Was} → {d.Now}"));
        if (drift.Any(d => d.Downgraded))
        {
            // Старая версия поверх новой — чаще всего восстановили старую копию. Данные новой
            // версии она может не понять, поэтому молча не принимаем.
            notes.Add(new WatchNote(WatchKind.NeedsYou, "launcher_updated",
                $"Лаунчер стал старее, чем был при сборке: {what}.",
                "Если это не ты откатил его, обнови лаунчер. Если так и надо, нажми «Принять обновление лаунчера»."));
            return false;
        }

        var stamped = profile.LauncherStamps!.Max(s => s.StampedUtc);
        var fresh = AutoPortableBuilder.FindNewFolders(profile)
            .Where(f => !claimedByOthers.Any(c => Under(f, c) || Under(c, f)))
            .ToList();
        var names = OwnNames(profile);
        var own = fresh.Where(f => IsOwnFreshFolder(f, Directory.GetCreationTimeUtc(f), stamped, names)).ToList();
        var unsure = fresh.Except(own, StringComparer.OrdinalIgnoreCase)
            // Папка старше отметки лежала рядом ещё при сборке — к обновлению она отношения не имеет.
            .Where(f => Directory.GetCreationTimeUtc(f) > stamped)
            .ToList();

        if (own.Count > 0)
        {
            var (ok, busy) = AdoptFolders(root, config, profile, own, log);
            if (!ok)
            {
                notes.Add(busy.Count > 0
                    ? new WatchNote(WatchKind.Waiting, "launcher_updated",
                        $"Лаунчер обновился ({what}) и завёл новые папки, но сейчас они заняты: {string.Join(", ", busy)}. Заберу их, когда программа будет закрыта.")
                    : new WatchNote(WatchKind.NeedsYou, "launcher_updated",
                        $"Лаунчер обновился ({what}), но забрать его новые папки не вышло: {string.Join(", ", own)}.",
                        "Подробности в журнале. Закрой лаунчер и проверь ещё раз."));
                return false;
            }
        }

        if (unsure.Count > 0)
        {
            if (own.Count > 0)
            {
                notes.Add(new WatchNote(WatchKind.Fixed, "launcher_updated", $"Забрал в пакет новые папки лаунчера: {string.Join(", ", own)}."));
            }

            notes.Add(new WatchNote(WatchKind.NeedsYou, "launcher_updated",
                $"Лаунчер обновился ({what}), и рядом появились папки, в которых я не уверен: {string.Join(", ", unsure)}.",
                "Нажми «Принять обновление лаунчера»: там можно забрать их в пакет или оставить."));
            return own.Count > 0;
        }

        Accept(root, config, profile, log);
        notes.Add(new WatchNote(WatchKind.Fixed, "launcher_updated", own.Count > 0
            ? $"Лаунчер обновился: {what}. Забрал в пакет его новые папки: {string.Join(", ", own)}."
            : $"Лаунчер обновился: {what}. Новых папок он не завёл, версию принял."));
        return true;
    }

    /// <summary>Принять текущую версию лаунчера.</summary>
    public static void Accept(string root, PortableConfig config, AppProfile profile, Action<string> log)
    {
        var moved = VersionFolder.Adopt(profile, log);
        LauncherStamps.Restamp(profile);
        ConfigStore.SavePackage(root, config);
        if (moved)
        {
            PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log);
        }

        PackageIntegrity.Write(root, log);
    }

    /// <summary>
    /// Забрать папки в пакет: данные переезжают в Data\, на старом месте остаётся ссылка.
    /// Не вышло — правила непереехавших папок из манифеста убираются, пакет остаётся прежним.
    /// </summary>
    public static (bool Ok, IReadOnlyList<string> Busy) AdoptFolders(
        string root, PortableConfig config, AppProfile profile, IReadOnlyList<string> folders, Action<string> log)
    {
        var added = new List<LinkRule>();
        foreach (var folder in folders)
        {
            if (AutoPortableBuilder.MapPortableTarget(folder) is not { } target || PortableEngine.IsDangerousRoot(folder))
            {
                log($"  пропуск, такую папку забирать нельзя: {folder}");
                continue;
            }

            added.Add(new LinkRule
            {
                Name = Path.GetFileName(folder.TrimEnd('\\')),
                Source = folder,
                Target = target,
                OverwriteEmptySource = true,
                ExistingSourceAction = ExistingSourceAction.MoveToTargetOrBackup
            });
        }

        if (added.Count != folders.Count)
        {
            return (false, []);
        }

        // Манифест — ДО переноса: оборвись питание посреди него, пакет должен знать о папке,
        // иначе данные остались бы в Data\ без ссылки и без записи.
        profile.Links.AddRange(added);
        ConfigStore.SavePackage(root, config);
        var links = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Links), line => log("  " + line));
        if (links.Success)
        {
            var batches = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), line => log("  " + line));
            PackageIntegrity.Write(root, line => log("  " + line));
            return (batches.Success, []);
        }

        // Оставляем только то, что реально переехало (на старом месте уже ссылка) или успело
        // частично попасть в пакет: забыть про такие данные нельзя.
        profile.Links.RemoveAll(l => added.Contains(l) && !IsLink(l.Source)
            && !PackageVerifier.HasContent(PathTokens.Expand(l.Target, profile)));
        ConfigStore.SavePackage(root, config);
        PackageIntegrity.Write(root, line => log("  " + line));
        return (false, links.Holders);
    }

    private static List<string> OwnNames(AppProfile profile)
    {
        // Имена папок ссылок, кроме родовых («Launcher», «Client») — они есть у кого угодно.
        return profile.Links
            .Select(l => Path.GetFileName(PathTokens.Expand(l.Source, profile).TrimEnd('\\')))
            .Append(profile.Name)
            .Where(n => AutoPortableBuilder.BuildTokens(n, "").Count > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    private static bool Under(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    // ─── Run.bat ────────────────────────────────────────────────────────────────────

    /// <summary>Запускатели, чей батник отстал от пакета или пропал.</summary>
    internal static List<BatchRule> StaleBatches(AppProfile profile, Action<string> log)
    {
        var stale = new List<BatchRule>();
        foreach (var batch in profile.AllBatches())
        {
            try
            {
                if (PortableEngine.IsRunBatStale(profile, batch)) stale.Add(batch);
            }
            catch (Exception ex)
            {
                log($"  «{batch.Name}»: сверить батник не вышло — {ex.Message}");
            }
        }

        return stale;
    }
}
