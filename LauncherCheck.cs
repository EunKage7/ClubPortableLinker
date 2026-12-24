namespace ClubPortableLinker;

// Проверка лаунчера живым откатом: нужен ли ему линкер и какой режим (2026-12-22).
//
// Вопрос проверки: лаунчер стоит в образе C:, игра лежит на игровом диске, ПК перезагрузили.
// Увидит ли лаунчер игру, и если нет — чего ему не хватает? Ответ получаем опытом:
//   1. как есть: лаунчер запускается и видит игру (иначе проверять нечего);
//   2. откат: всё, что лаунчер записал на C:, отложено в сторону. Увидел игру → «не нужен»;
//   3. вернули ветки реестра про игры. Увидел → «только reg»;
//   4. вернули ещё и файлы про игры. Увидел → известно, какой файл решает. Рецепт умеет вписать
//      в него игру (Games.Write с File: Wargaming, Lesta) → «только reg», иначе «полный»;
//   5. не увидел и так → «полный».
// Этапы 3–4 идут поверх этапа 2 без повторного отката: человек входит в аккаунт один раз.
// В конце всё возвращается как было — и при успехе, и при отмене, и после падения (журнал).
//
// Программа и то, что записал установщик, остаются на месте: в образе они есть.
public sealed record CheckGame(string Name, string Folder);

public sealed class CheckState
{
    public required string MainFolder { get; init; }
    public required string Exe { get; init; }
    public List<CheckGame> Games { get; } = [];
    // Данные лаунчера на C: — папки целиком.
    public List<string> DataPaths { get; } = [];
    // Файлы внутри папки программы, где записаны игры (WGC держит preferences.xml рядом с exe).
    public List<string> MainFiles { get; } = [];
    public List<string> UserKeys { get; } = [];
    public List<string> GameKeys { get; } = [];
    public List<(string Key, string Name)> GameValues { get; } = [];
    // Файлы, где записан путь к игре; с сессией входа — отдельно, их не возвращаем.
    public List<string> GameFiles { get; } = [];
    public List<string> SessionFiles { get; } = [];
}

public enum CheckOutcome { Verdict, Inconclusive, Cancelled, Refused }

public sealed record CheckResult(CheckOutcome Outcome, LauncherCheckRecord? Record, string Message, bool Restored);

// Запуск и закрытие лаунчера. Подменяется в тестах.
public interface ICheckRunner
{
    /// <summary>Запустить и дождаться окна. false — окно не появилось.</summary>
    bool Launch(string exe, string mainFolder, Action<string> log);
    void Close(IReadOnlyCollection<string> folders, Action<string> log);
}

public sealed class CheckRequest
{
    public required string Folder { get; init; }
    public string? Name { get; init; }
    // Папка игры, если линкер не нашёл её сам.
    public string? Game { get; init; }
    public string JournalRoot { get; init; } = CheckRollback.DefaultRoot;
    public string? StoreRoot { get; init; }
    // Сколько ждать, пока лаунчер сам найдёт игру после входа.
    public int DiscoverySeconds { get; init; } = 45;
}

public sealed partial class LauncherCheck(ICheckRunner runner, Func<WizardPrompt, string> ask, Action<string> log)
{
    /// <summary>Показать, что проверка отложит, ничего не меняя.</summary>
    public bool Plan(CheckRequest request)
    {
        if (!Prepare(request, out var refusal, out var report, out var recipe, out var state))
        {
            log(refusal!);
            return false;
        }

        log($"Лаунчер: {request.Name ?? report!.Product} — {state!.Exe}" + (recipe is null ? ", рецепта нет" : $", рецепт {recipe.Id}"));
        void Section(string title, IEnumerable<string> lines)
        {
            var list = lines.ToList();
            log($"{title}: {(list.Count == 0 ? "нет" : "")}");
            list.ForEach(l => log("  " + l));
        }

        Section("Игры", state.Games.Select(g => $"{g.Name} — {g.Folder}"));
        Section("Данные на C:, которые откатятся", state.DataPaths);
        Section("Файлы с играми в папке лаунчера", state.MainFiles);
        Section("Ветки реестра лаунчера", state.UserKeys);
        Section("Ветки реестра игр", state.GameKeys.Concat(state.GameValues.Select(v => $"{v.Key} [{v.Name}]")));
        Section("Файлы, где записаны игры", state.GameFiles);
        Section("То же, но вместе со входом в аккаунт", state.SessionFiles);
        return state.Games.Count > 0;
    }

    public static IEnumerable<string> Describe(CheckResult result)
    {
        if (result.Record is { } r)
        {
            yield return $"{r.Name}: {ModeDecider.Label(ModeDecider.ParseMode(r.Mode)!.Value).ToUpperInvariant()}";
            yield return "  Почему: " + r.Reason;
            foreach (var fact in r.Facts)
            {
                yield return "  • " + fact;
            }

            yield return "  Режим — для лаунчера, который стоит в образе C:. Если его в образе нет, нужен полный пакет.";
        }
        else
        {
            yield return result.Message;
        }

        if (!result.Restored)
        {
            yield return "✖ Данные лаунчера вернулись НЕ полностью. Закрой лаунчер и запусти --check-launcher --undo.";
        }
    }

    private const string Busy = "Проверка лаунчера уже идёт в другом окне линкера. Дождись её конца.";

    public CheckResult Run(CheckRequest request)
    {
        using var gate = CheckRollback.TryLock(request.JournalRoot);
        if (gate is null)
        {
            return new(CheckOutcome.Refused, null, Busy, true);
        }

        if (CheckRollback.Pending(request.JournalRoot, log) is { } unfinished)
        {
            log($"Прошлая проверка («{unfinished.Journal.Launcher}») оборвалась. Сначала возвращаю всё на место.");
            runner.Close([unfinished.Journal.Folder, .. unfinished.Journal.Moved], log);
            if (!unfinished.Restore())
            {
                return new(CheckOutcome.Refused, null, "Прошлая проверка не вернулась на место: закрой лаунчер и повтори.", false);
            }
        }

        return Prepare(request, out var refusal, out var report, out var recipe, out var state)
            ? RunStages(request, report!, recipe, state!)
            : new(CheckOutcome.Refused, null, refusal!, true);
    }

    private bool Prepare(CheckRequest request, out string? refusal, out FootprintReport? report, out LauncherRecipe? recipe, out CheckState? state)
    {
        (report, recipe, state) = (null, null, null);
        var folder = Path.GetFullPath(request.Folder).TrimEnd('\\');
        if ((refusal = Refusal(folder)) is not null)
        {
            return false;
        }

        log("Смотрю, что лаунчер хранит на C:…");
        report = ProgramFootprint.Analyze(folder, request.Name);
        var exe = new WizardBackend().FindMainExe(folder, request.Name ?? report.Product) ?? report.MainExe;
        if (exe is null)
        {
            refusal = $"В папке {folder} не нашёл, что запускать. Укажи папку, где лежит exe лаунчера.";
            return false;
        }

        recipe = RelatedRecipe(folder, exe);
        state = CollectState(folder, exe, report, recipe, request.Game);
        return true;
    }

    // Разведка отделена от этапов: тест подаёт готовое состояние на временных папках.
    internal CheckResult RunStages(CheckRequest request, FootprintReport report, LauncherRecipe? recipe, CheckState state)
    {
        var name = request.Name ?? report.Product;
        if (state.Games.Count == 0)
        {
            return new(CheckOutcome.Refused, null,
                $"У «{name}» не нашёл ни одной игры на игровом диске. Поставь через него любую маленькую игру на игровой диск и повтори, иначе проверять нечего.", true);
        }

        foreach (var game in state.Games)
        {
            log($"  игра: {game.Name} — {game.Folder}");
        }

        foreach (var path in state.DataPaths)
        {
            log($"  данные на C:: {path}");
        }

        var games = string.Join(", ", state.Games.Select(g => g.Name));
        if (Ask("start", $"Проверить «{name}»?",
                "Линкер закроет лаунчер, на время уберёт его данные с C:, как после перезагрузки с откатом, и посмотрит, увидит ли он игру. " +
                "В конце всё вернётся на место, ничего не удаляется.\n\n" +
                $"Проверяю на: {games}.\nУберу на время: {string.Join(", ", state.DataPaths)}. Если тут есть чужая папка, жми «Отмена».\n\nЛаунчер запустится несколько раз, один раз надо будет войти в аккаунт. Игры в это время не ставь и не удаляй.",
                ("go", "Начать"), ("cancel", "Отмена")) != "go")
        {
            return new(CheckOutcome.Cancelled, null, "Проверка отменена, ничего не менял.", true);
        }

        var record = new LauncherCheckRecord
        {
            Name = name,
            Folder = ProgramFootprint.Portablize(state.MainFolder),
            Exe = Path.GetRelativePath(state.MainFolder, state.Exe),
            Version = LauncherStamps.ReadVersion(state.Exe) ?? "",
            CheckedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm"),
            Games = [.. state.Games.Select(g => g.Name)]
        };
        record.Id = RecordId(state.MainFolder, name, recipe);

        var own = OwnFolders(state);
        log("=== 1. Как есть ===");
        runner.Close(own, log);
        if (!runner.Launch(state.Exe, state.MainFolder, log))
        {
            runner.Close(own, log);
            return new(CheckOutcome.Inconclusive, null, "Лаунчер не открыл окно ещё до отката. Почини его и повтори проверку.", true);
        }

        var before = Ask("before", "Лаунчер сейчас видит игру?",
            $"Если лаунчер просит войти, войди. Открой библиотеку: «{games}» показана как установленная (кнопка «Играть», а не «Установить»)?",
            ("yes", "Да, видит"), ("no", "Нет, не видит"), ("cancel", "Прервать"));
        runner.Close(own, log);
        if (before != "yes")
        {
            return before == "no"
                ? new(CheckOutcome.Inconclusive, null, "Лаунчер не видит игру и без отката, поэтому сравнивать не с чем. Добейся, чтобы игра была видна, и повтори.", true)
                : new(CheckOutcome.Cancelled, null, "Проверка прервана, ничего не менял.", true);
        }

        var rollback = new CheckRollback(request.JournalRoot, new CheckJournal
        {
            Launcher = name, Folder = state.MainFolder, StartedUtc = DateTime.UtcNow.ToString("O")
        }, log);

        (CheckOutcome Outcome, string Message) end;
        var restored = false;
        try
        {
            end = Experiment(request, state, record, rollback, games);
        }
        catch (Exception ex)
        {
            end = (CheckOutcome.Inconclusive, "Проверка сорвалась: " + ex.Message);
        }
        finally
        {
            log("=== Возвращаю всё как было ===");
            runner.Close(own, log);
            restored = rollback.Restore();
        }

        if (end.Outcome != CheckOutcome.Verdict)
        {
            return new(end.Outcome, null, end.Message, restored);
        }

        log("Итог записан: " + LauncherCheckStore.Save(record, request.StoreRoot));
        return new(CheckOutcome.Verdict, record, end.Message, restored);
    }

    private (CheckOutcome, string) Experiment(CheckRequest request, CheckState state, LauncherCheckRecord record,
        CheckRollback rollback, string games)
    {
        var own = OwnFolders(state);
        log("=== 2. Откат C: ===");
        foreach (var path in state.DataPaths.Concat(state.MainFiles))
        {
            rollback.SetAside(path);
        }

        // От частного к общему: игра сохраняется отдельно от ветки лаунчера и возвращается одна.
        foreach (var (key, value) in state.GameValues)
        {
            rollback.RemoveValue(key, value);
        }

        foreach (var key in state.GameKeys.Concat(state.UserKeys))
        {
            rollback.RemoveKey(key);
        }

        record.GameRegistry = [.. state.GameKeys, .. state.GameValues.Select(v => $"{v.Key} [{v.Name}]")];

        if (!runner.Launch(state.Exe, state.MainFolder, log))
        {
            record.Mode = "full";
            record.Reason = "Без своих данных на C: лаунчер не открывает окно, поэтому после отката он не запустится. Нужен полный пакет.";
            record.Facts.Add("После отката окно лаунчера не появилось.");
            return (CheckOutcome.Verdict, record.Reason);
        }

        var login = Ask("login", "Лаунчер запущен как после отката",
            "Он помнит вход в аккаунт?\n\nЕсли просит войти: войди, открой библиотеку и только потом нажми «Просил войти, я вошёл».",
            ("lost", "Просил войти, я вошёл"), ("kept", "Вход остался"), ("cancel", "Прервать"));
        if (login is not ("lost" or "kept"))
        {
            return (CheckOutcome.Cancelled, "Проверка прервана, данные лаунчера на месте.");
        }

        record.Facts.Add(login == "lost" ? "Вход в аккаунт после отката забыт: каждый входит сам." : "Вход в аккаунт откат пережил.");

        switch (Sees(request, state, rollback, games, [], "после отката"))
        {
            case null: return (CheckOutcome.Cancelled, "Проверка прервана, данные лаунчера на месте.");
            case true:
                record.Mode = "none";
                record.Reason = "После отката лаунчер сам нашёл игру на игровом диске. Линкер не нужен: хватит лаунчера в образе и ярлыка.";
                record.Facts.Add($"После отката игра видна без помощи: {games}.");
                return (CheckOutcome.Verdict, record.Reason);
        }

        record.Facts.Add($"После отката игра забыта: {games}.");

        if (state.GameKeys.Count + state.GameValues.Count > 0)
        {
            log("=== 3. Возвращаю только ветки реестра про игры ===");
            runner.Close(own, log);
            rollback.PutBackRegistry(state.GameKeys, state.GameValues);
            if (!runner.Launch(state.Exe, state.MainFolder, log))
            {
                return (CheckOutcome.Inconclusive, "Лаунчер не открылся на этапе «реестр». Повтори проверку.");
            }

            switch (Sees(request, state, rollback, games, [], "после возврата веток реестра"))
            {
                case null: return (CheckOutcome.Cancelled, "Проверка прервана, данные лаунчера на месте.");
                case true:
                    record.Mode = "reg";
                    record.Reason = $"После отката лаунчер забывает игру, но узнаёт её по реестру: {record.GameRegistry[0]}. Если лаунчер стоит в образе, хватит .reg этих веток.";
                    record.Facts.Add($"Хватило веток реестра: {string.Join("; ", record.GameRegistry)}.");
                    return (CheckOutcome.Verdict, record.Reason);
            }

            record.Facts.Add("Одних веток реестра лаунчеру мало.");
        }

        if (state.GameFiles.Count > 0)
        {
            log("=== 4. Возвращаю файлы, где записаны игры ===");
            runner.Close(own, log);
            foreach (var file in state.GameFiles)
            {
                rollback.PutBackCopy(file);
            }

            if (!runner.Launch(state.Exe, state.MainFolder, log))
            {
                return (CheckOutcome.Inconclusive, "Лаунчер не открылся на этапе «файлы». Повтори проверку.");
            }

            switch (Sees(request, state, rollback, games, state.GameFiles, "после возврата файлов"))
            {
                case null: return (CheckOutcome.Cancelled, "Проверка прервана, данные лаунчера на месте.");
                case true:
                    record.GameFiles = [.. state.GameFiles.Select(ProgramFootprint.Portablize)];
                    record.Facts.Add($"Хватило файлов: {string.Join("; ", record.GameFiles)}.");
                    var writable = RecipeStore.All.FirstOrDefault(r => GameFileWriter.Supports(r) &&
                        state.GameFiles.Any(f => Path.GetFullPath(f).Equals(GameFileWriter.FilePath(GameFileWriter.FileWrite(r)!), StringComparison.OrdinalIgnoreCase)));
                    record.Mode = writable is null ? "full" : "reg";
                    record.Reason = $"После отката лаунчер забывает игру: он помнит её в файле {record.GameFiles[0]}, а не в реестре. " +
                                    (writable is null
                                        ? "Файл откатывается вместе с C:, и .reg его не вернёт, поэтому нужен полный пакет."
                                        : "Линкер умеет вписать её туда сам при каждом запуске, полный пакет не нужен.");
                    return (CheckOutcome.Verdict, record.Reason);
            }

            record.Facts.Add("Файлов про игры лаунчеру тоже мало.");
        }

        if (state.SessionFiles.Count > 0)
        {
            record.Facts.Add("Не возвращал отдельно файлы, где вместе с игрой лежит вход в аккаунт: " +
                             string.Join("; ", state.SessionFiles.Select(ProgramFootprint.Portablize)) + ".");
        }

        record.Mode = "full";
        record.Reason = "После отката лаунчер забывает игру, и ветками реестра и отдельными файлами её не вернуть. Нужны все его данные, то есть полный пакет.";
        return (CheckOutcome.Verdict, record.Reason);
    }

    // Агент Battle.net и службы EA живут не рядом с лаунчером, а в папках данных.
    private static List<string> OwnFolders(CheckState state) => [state.MainFolder, .. state.DataPaths.Where(Directory.Exists)];

    // Видит ли лаунчер игру. Сам линкер уверен в одном случае: лаунчер заново записал её путь к
    // себе, хотя мы его отовсюду убрали, — взять его он мог только с диска. Иначе спрашиваем
    // человека: он сидит перед открытым лаунчером, а «не нашёл следа» ещё не значит «не видит».
    private bool? Sees(CheckRequest request, CheckState state, CheckRollback rollback, string games,
        IReadOnlyCollection<string> putBack, string when)
    {
        log("Жду, найдёт ли лаунчер игру сам…");
        var deadline = DateTime.UtcNow.AddSeconds(request.DiscoverySeconds);
        do
        {
            if (FreshMention(state, putBack) is { } where)
            {
                log($"  лаунчер сам записал путь к игре: {where}");
                return true;
            }

            Thread.Sleep(Math.Min(2000, Math.Max(50, request.DiscoverySeconds * 100)));
        }
        while (DateTime.UtcNow < deadline);

        return Ask("sees", $"Видит ли лаунчер игру {when}?",
            $"Открой библиотеку: «{games}» показана как установленная (кнопка «Играть», а не «Установить»)?",
            ("yes", "Да, видит"), ("no", "Нет, забыл"), ("cancel", "Прервать")) switch
        {
            "yes" => true,
            "no" => false,
            _ => null
        };
    }

    internal static string? FreshMention(CheckState state, IReadOnlyCollection<string> putBack)
    {
        foreach (var file in state.DataPaths.Concat(state.MainFiles).SelectMany(PathMentions.Files))
        {
            if (PathMentions.IsNoise(file) || putBack.Contains(file, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (PathMentions.ReadShared(file) is { } data && state.Games.All(g => PathMentions.Contains(data, g.Folder)))
            {
                return file;
            }
        }

        return null;
    }

    private string Ask(string id, string title, string text, params (string Id, string Label)[] actions) =>
        ask(new WizardPrompt("check-" + id, PromptKind.Login, title, text,
            [.. actions.Select((a, i) => new PromptAction(a.Id, a.Label, i == 0))]));

    /// <summary>Вернуть всё после оборванной проверки. null — возвращать нечего.</summary>
    public static bool? Undo(ICheckRunner runner, Action<string> log, string? root = null)
    {
        using var gate = CheckRollback.TryLock(root ?? CheckRollback.DefaultRoot);
        if (gate is null)
        {
            log(Busy);
            return false;
        }

        if (CheckRollback.Pending(root ?? CheckRollback.DefaultRoot, log) is not { } pending)
        {
            return null;
        }

        log($"Возвращаю данные «{pending.Journal.Launcher}» после оборванной проверки.");
        runner.Close([pending.Journal.Folder, .. pending.Journal.Moved], log);
        return pending.Restore();
    }
}

public sealed class LauncherRunner : ICheckRunner
{
    private readonly WizardBackend backend = new();

    public bool Launch(string exe, string mainFolder, Action<string> log)
    {
        using var started = backend.StartProgram(exe, log);
        var alive = RollbackDrill.WaitForWindow([mainFolder], 120);
        log(alive ? "  окно лаунчера открылось" : "  окно лаунчера не появилось за 2 минуты");
        return alive;
    }

    public void Close(IReadOnlyCollection<string> folders, Action<string> log) => backend.CloseProcesses(folders, log, wholeTree: false);
}