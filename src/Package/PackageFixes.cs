namespace ClubPortableLinker;

// Правки одного пакета за проход слежения, по порядку: игры → лаунчер → Run.bat → права.
// Порядок важен: Run.bat зависит от игр и папок, а права ставят, когда всё уже на местах.
// Каждая правка оставляет строку итога (WatchNote) и запись в журнале пакета.
internal sealed class PackageFixes(
    string package, PortableConfig config, AppProfile profile, IReadOnlyList<GameCoverage> coverage,
    PackageVerificationReport report, WatchOptions options, IReadOnlyCollection<string> claimedByOthers,
    List<WatchNote> notes, Action<string> log)
{
    private readonly string _root = Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile));

    public bool Changed { get; private set; }

    public string? Failure { get; private set; }

    /// <summary>Поправить всё, что можно по фактам. Возвращает число забранных новых игр.</summary>
    public int Run()
    {
        var before = notes.Count;
        var captured = Games();
        if (Failure is null) Launcher();
        if (Failure is null) RunBat();
        if (Failure is null) Rights();

        foreach (var note in notes.Skip(before).Where(n => n.Kind == WatchKind.Fixed))
        {
            PackageHistory.Append(profile, HistoryOperations.WatchFixed, note: note.Text);
        }

        return captured;
    }

    private void Fixed(string code, string text)
    {
        notes.Add(new WatchNote(WatchKind.Fixed, code, text));
        Changed = true;
    }

    private void NeedsYou(string code, string text, string whatToDo) =>
        notes.Add(new WatchNote(WatchKind.NeedsYou, code, text, whatToDo));

    private int Games()
    {
        var state = PackageWatchState.Load(_root);
        var changed = false;

        // 1. Перенесённые: у лаунчера уже новый путь, в пакете старый.
        var moved = PackageWatch.RefreshMovedGames(profile, _root, GameStalenessCheck.Analyze(profile), coverage, line => log("  " + line));
        foreach (var name in moved)
        {
            Fixed("game_moved", $"Игру «{name}» перенесли: взял у лаунчера её новое место.");
            changed = true;
        }

        // 2. Новые. Игру на C: не берём: её файлы сотрёт откат, и запись о ней вела бы в пустоту.
        var fresh = coverage.Where(c => !c.VisibleOnClient && !c.DataOnSystemDrive && !moved.Contains(c.Game.Name)).ToList();
        var captured = fresh.Count == 0 ? 0 : GameSync.Sync(profile, _root, fresh, line => log("  " + line));
        if (captured > 0)
        {
            changed = true;
            var now = GameSync.Analyze(fresh.Select(c => c.Game), profile.Games.Where(g => g.Enabled).Select(g => g.Name),
                GameSync.ReadCoveredRegistryKeys(profile), Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
            var names = now.Where(c => c.VisibleOnClient).Select(c => $"«{c.Game.Name}»").ToList();
            if (names.Count > 0) Fixed("game_captured", $"{(names.Count == 1 ? "Новая игра" : "Новые игры")} в лаунчере: {string.Join(", ", names)}. Добавил в пакет.");
        }

        foreach (var onSystem in coverage.Where(c => c.DataOnSystemDrive))
        {
            NeedsYou("game_on_system_drive", $"Игра «{onSystem.Game.Name}» стоит на C: и пропадёт после отката.",
                "Перенеси её на игровой диск через лаунчер, дальше я подхвачу сам.");
        }

        // 3. Уехавшие на другую букву и удалённые. Букву переписываем сами, только если игра на
        //    диске самого пакета: на другом могла оказаться временно воткнутая флешка.
        var games = GameStalenessCheck.Analyze(profile);
        var packageDrive = Path.GetPathRoot(Path.GetFullPath(package))!;
        var remembered = string.Join('|', state.MissingSince.OrderBy(p => p.Key).Select(p => p.Key + p.Value.Ticks));
        var due = PackageWatch.DueForPrune(state, games, DateTime.UtcNow, notes);
        var toDrive = games.Where(g => g.State == GamePathState.WrongDrive).ToList();
        if (due.Count > 0 || toDrive.Count > 0)
        {
            var tidy = GameStalenessCheck.Tidy(profile, _root, prune: due.Count > 0, apply: true, log,
                onlyToRoot: packageDrive, pruneOnly: g => due.Contains(g.Game.Name));
            changed |= tidy.Changed;
            var after = GameStalenessCheck.Analyze(profile);
            foreach (var game in toDrive)
            {
                if (after.Any(g => ReferenceEquals(g.Game, game.Game) && g.State == GamePathState.Ok))
                {
                    Fixed("game_path_wrong_drive", $"Игра «{game.Game.Name}» теперь на диске {Letter(game.NewRoot)}. Поправил её путь в пакете.");
                }
                else
                {
                    NeedsYou("game_path_wrong_drive", $"Игра «{game.Game.Name}» нашлась на диске {Letter(game.NewRoot)}, а пакет лежит на {Letter(packageDrive)}.",
                        "Если так и задумано, нажми «Навести порядок в играх».");
                }
            }

            foreach (var name in due.Where(n => !after.Any(g => g.Game.Name.Equals(n, StringComparison.OrdinalIgnoreCase) && g.State == GamePathState.Missing)))
            {
                state.MissingSince.Remove(name);
                Fixed("game_files_missing", $"Игру «{name}» удалили с диска: убрал её из пакета, чтобы лаунчер не качал её заново.");
            }
        }

        foreach (var drive in games.Where(g => g.State == GamePathState.DriveAbsent).GroupBy(g => GameStalenessCheck.RootOf(GameStalenessCheck.Normalize(g.Primary!.Path))))
        {
            NeedsYou("game_drive_absent", $"Нет диска {Letter(drive.Key)} с играми: {string.Join(", ", drive.Select(g => $"«{g.Game.Name}»"))}.", "Подключи игровой диск.");
        }

        if (remembered != string.Join('|', state.MissingSince.OrderBy(p => p.Key).Select(p => p.Key + p.Value.Ticks)))
        {
            state.Save(_root);
        }

        if (changed)
        {
            ConfigStore.SavePackage(_root, config);
            Rebuild("регистрация игр в пакете изменена, но Run.bat пересобрать не удалось");
        }

        return captured;
    }

    private static string Letter(string? root) => (root ?? "").TrimEnd('\\');

    private void Launcher()
    {
        // Лаунчер обновился и поставил себя на C:, пакет пуст. До отката его надо забрать.
        if (report.Issues.FirstOrDefault(i => i.Code == PackageVerifier.LauncherLeft) is { Path: { } folder })
        {
            var backend = new WizardBackend();
            if (backend.BusyProcesses([folder]).Count > 0)
            {
                NeedsYou(PackageVerifier.LauncherLeft, "Лаунчер обновился и встал на C: мимо пакета.", "Закрой его, и я заберу новую версию в пакет.");
            }
            else if (backend.ReapplyPackage(package, line => log("  " + line)))
            {
                Fixed(PackageVerifier.LauncherLeft, "Лаунчер обновился и встал на C: мимо пакета. Забрал новую версию обратно в пакет.");
            }
        }

        // Старый пакет без отметки версии — ставим.
        if (profile.LauncherStamps is not { Count: > 0 } && LauncherStamps.EnsureStamped(profile) > 0)
        {
            ConfigStore.SavePackage(_root, config);
            PackageIntegrity.Write(_root, _ => { });
            log("  запомнил версию лаунчера: теперь замечу его обновление");
        }

        // Новые папки ищем на путях Windows — это имеет смысл, только если пакет здесь применён.
        if (report.State == PackageState.Ok)
        {
            SpareCopy.Refresh(profile, line => log(line));
            Changed |= PackageWatch.FollowLauncher(_root, config, profile, claimedByOthers, notes, line => log("  " + line));
        }
    }

    private void RunBat()
    {
        // Пакет собран старым линкером: службы и ветки реестра на чистом ПК остаются без прав установщика.
        if (AutoPortableBuilder.MissingRights(profile, _root) is { Count: > 0 } rights
            && AutoPortableBuilder.WriteServicesPreRun(profile, _root, line => log("  " + line)) > 0
            && Rebuild("права служб и веток реестра записаны, но Run.bat пересобрать не удалось"))
        {
            Fixed("rights_missing", $"Пакет не возвращал права программы: {string.Join(", ", rights)}. Теперь возвращает.");
        }

        if (PackageWatch.StaleBatches(profile, log).Count == 0)
        {
            if (PackageIntegrity.NeedsUpgrade(_root))
            {
                PackageIntegrity.Write(_root, _ => { });
                log("  контроль целостности расширен: скрипты запуска .portable теперь под ним");
            }

            return;
        }

        var missing = report.Issues.Any(i => i.Code == "batch_missing");
        if (Rebuild("Run.bat отстал от пакета, но пересобрать его не удалось"))
        {
            Fixed("batch_outdated", missing ? "Не хватало Run.bat: собрал его заново." : "Run.bat отстал от пакета: собрал его заново.");
        }
    }

    private void Rights()
    {
        if (PackageAcl.FindWeakSpots(_root, profile).Count == 0)
        {
            return;
        }

        if (PackageWatchState.Load(_root).KeepOpen)
        {
            log("  пакет открыт на запись по решению человека — не трогаю");
            return;
        }

        const string what = "Обычные пользователи могут менять файлы, которые Run.bat запускает под администратором.";
        if (options.Harden is null)
        {
            NeedsYou("package_acl_weak", what, "Реши один раз: переключатель «Закрывать пакеты от записи» в «Обслуживании».");
        }
        else if (options.Harden == false)
        {
            log("  пакет открыт на запись обычным пользователям; закрывать пакеты ты запретил — не трогаю");
        }
        else if (!PortableEngine.IsAdministrator())
        {
            NeedsYou("package_acl_weak", what, "Запусти линкер от имени администратора, и я закрою пакет сам.");
        }
        else if (PackageAcl.Harden(_root, profile, line => log("  " + line)))
        {
            Fixed("package_acl_weak", "Закрыл служебные файлы пакета от записи. Если программа станет ругаться на запись, нажми на пакет правой кнопкой и выбери «Открыть обратно».");
        }
        else
        {
            NeedsYou("package_acl_weak", what + " Закрыть его безопасно не вышло: программа пишет прямо в папку пакета.",
                "Нажми «Переложить в Data», если кнопка есть, иначе смотри журнал.");
        }
    }

    private bool Rebuild(string failure)
    {
        var batch = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), line => log("  " + line));
        PackageIntegrity.Write(_root, line => log("  " + line));
        Changed = true;
        if (!batch.Success) Failure = failure;
        return batch.Success;
    }
}
