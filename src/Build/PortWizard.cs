namespace ClubPortableLinker;

// Всё, что мастер делает с системой. Настоящая реализация — WizardBackend (PortWizard.Backend.cs),
// в тестах — подделка: так маршрут мастера (какой этап пропустить, где остановиться, где
// спросить оператора) проверяется без установщиков, junction и реестра.
public interface IWizardBackend
{
    bool IsAdmin();
    string? FindGamesDisk();
    long FreeBytes(string root);
    string WorkFolder(string gamesDisk, string key);

    (WizardInputKind Kind, InstallerFamily Family, string? ProductName) Classify(string path);
    string Download(string url, string nameHint, string folder, Action<string> log);
    string MainFolderFor(string exeOrFolder);
    string? FindMainExe(string mainFolder, string name);
    LauncherVerdict? Decide(string name, string? folder, InImageAnswer inImage);

    void CaptureSnapshots(string fsPath, string regPath, Action<string> log);
    IInstallerRun StartInstaller(string path, InstallerFamily family, bool silent, Action<string> log);
    (string MainFolder, IReadOnlyList<string> NewFolders)? FindInstalled(string fsSnapshotPath, string nameHint, IReadOnlyCollection<string> startedExes, Action<string> log);

    IReadOnlyList<string> BusyProcesses(IReadOnlyCollection<string> folders);
    int CloseProcesses(IReadOnlyCollection<string> folders, Action<string> log);
    IDisposable? StartProgram(string exe, Action<string> log);

    bool PackageExists(string folder);
    string? ExistingPackageFor(string folder);
    bool FolderHasForeignData(string folder);
    PackageBuildResult BuildFromSnapshot(string fsSnapshotPath, string name, string destination, string mainFolder, Action<string> log);
    PackageBuildResult BuildFromFolder(string mainFolder, string name, string destination, Action<string> log);
    bool ReapplyPackage(string packageFolder, Action<string> log);
    IReadOnlyList<MovedFolder> MovedFolders(string packageFolder);
    IReadOnlyList<(string Name, string Url)> RuntimeNeeds(string packageFolder);

    PackageVerificationReport Verify(string packageFolder);

    // Самопочинка: запись «куда пишет программа», лечение по итогам проверки и репетиции.
    IProgramTrace? StartTrace(Action<string> log);
    IReadOnlyList<string> FixVerify(SelfFixContext context, PackageVerificationReport report, Action<string> log);
    IReadOnlyList<string> FixDrill(SelfFixContext context, DrillResult drill, Action<string> log);
    SelfFixResult AddWrittenFolders(SelfFixContext context, IReadOnlyCollection<string> written, Action<string> log);
    bool AddFolder(string packageFolder, string folder, Action<string> log);

    // Запоминание: что известно о программе до переезда и рецепт по проверенному пакету.
    FootprintReport? Explore(string mainFolder, string name, Action<string> log);
    RecipeLearner.Result LearnRecipe(string packageFolder, FootprintReport footprint, Action<string> log);
    (DrillResult Result, string? Screenshot) Drill(string packageFolder, string? regSnapshotPath, Action<string> log);

    void SaveJson<T>(string path, T value);
    void KeepRegSnapshot(string regSnapshotPath, string packageFolder);
    void DeleteFolder(string folder);
}

// Запущенный установщик. Exited — закрылось всё дерево его процессов (или остались только
// процессы самой программы, которую установщик запустил галочкой «Запустить после установки»).
public interface IInstallerRun : IDisposable
{
    bool WaitForExit(TimeSpan timeout);
    int? ExitCode { get; }
    IReadOnlyList<string> LeftoverExes { get; }
}

// Мастер «портировать программу» (2026-12-20): один вход — exe, установщик, папка или ссылка —
// и дальше без оператора: распознать, решить, нужен ли пакет, поставить, запустить первый раз,
// собрать, проверить, отрепетировать чистый ПК, показать итог. Оператор нужен только там,
// где без него нельзя: вход в аккаунт, кнопки установщика, сомнительный вердикт.
//
// Чего мастер НЕ делает молча: не откатывает перенос сам (показывает готовую команду
// --restore-package), не трогает чужую папку назначения (берёт соседнюю), не пакует
// программу, которой пакет не нужен, без явного «всё равно собрать».
public sealed class PortWizard(IWizardHost host, IWizardBackend backend)
{
    private static readonly WizardStage[] Order =
    [
        WizardStage.Preflight, WizardStage.Identify, WizardStage.Decide, WizardStage.Install,
        WizardStage.FirstRun, WizardStage.Build, WizardStage.Verify, WizardStage.Drill
    ];

    private WizardRequest _request = new();
    private WizardState _state = new();
    private WizardReport _report = new();
    private string? _workFolder;
    private bool _stop;
    private bool _resumingStage;
    private SelfFixContext? _fix;
    private FootprintReport? _footprint;

    // Сборка + четыре репетиции по ~2 минуты: дальше чинить самому бессмысленно, нужен человек.
    private const int MaxDrills = 4;

    public const string StateFileName = "wizard-state.json";
    public const string ReportFileName = "wizard-report.json";
    public const string WorkRoot = ".cpl-wizard";

    public CancellationToken Cancellation { get; set; }

    public WizardReport Run(WizardRequest request, WizardState? resume = null, string? resumeFolder = null)
    {
        var started = DateTime.UtcNow;
        _request = request;
        _state = resume ?? new WizardState { Source = request.Source.Trim().Trim('"') };
        // План ничего не пишет: иначе он затёр бы состояние прерванной работы и снимок «до установки».
        _workFolder = request.PlanOnly ? null : resumeFolder;
        _report = new WizardReport { Source = _state.Source };
        if (resume is not null)
        {
            ReopenUnreachedStages();
        }

        try
        {
            foreach (var stage in Order)
            {
                Cancellation.ThrowIfCancellationRequested();
                var result = _state.StageOf(stage);
                if (_stop)
                {
                    if (result.State is StageState.Pending or StageState.Running)
                    {
                        Set(stage, StageState.Skipped, result.Text.Length > 0 ? result.Text : _request.PlanOnly ? "план — не выполняю" : "не нужен");
                    }

                    continue;
                }

                if (result.State is StageState.Done or StageState.Skipped or StageState.Warning)
                {
                    // --resume: пройденный этап не повторяем, только показываем.
                    host.Report(new WizardEvent(stage, result.State, result.Text));
                    // «Только решить» поверх прерванной работы: решение уже есть, дальше не идём.
                    _stop |= _request.PlanOnly && stage == WizardStage.Decide;
                    continue;
                }

                _resumingStage = result.State is StageState.Running or StageState.WaitingOperator or StageState.Failed
                                 && resume is not null;
                Set(stage, StageState.Running, StageTitle(stage));
                var (state, text) = RunStage(stage);
                Set(stage, state, text);
            }

            // Успех — это проверенный пакет либо честная остановка (план, «линкер не нужен»).
            // «Проверки не было» успехом не считается.
            _report.Success = _state.Stages.All(s => s.State != StageState.Failed) &&
                              _report.DrillPassed != false &&
                              (_stop || (_state.PackageFolder is not null && _report.VerifyState == "исправен"));
        }
        catch (WizardStageException ex)
        {
            Fail(ex.Failure);
        }
        catch (OperationCanceledException)
        {
            Fail(new StageFailure("Остановлен по твоей просьбе, сделанное сохранено.",
                "Продолжить с того же места: --port --resume (или «Продолжить прерванное» в окне)."));
        }
        catch (Exception ex)
        {
            Fail(new StageFailure(ex.Message, FixHintFor(ex)));
        }
        finally
        {
            _report.Duration = DateTime.UtcNow - started;
            Finish();
        }

        return _report;
    }

    // После сбоя все этапы за упавшим записаны в состояние как «не дошли» (Skipped). Продолжение
    // считало их пройденными: доделывало один этап, рапортовало успех без пакета и стирало
    // снимок «до установки». Возвращаем в очередь всё после места остановки, и проверку —
    // всегда: её итог живёт только в отчёте, а без него репетиция пропускалась.
    private void ReopenUnreachedStages()
    {
        var stopped = Order.FirstOrDefault(
            s => _state.StageOf(s).State is StageState.Failed or StageState.Running or StageState.WaitingOperator or StageState.Pending,
            WizardStage.Verify);
        foreach (var stage in Order.Where(s => s > stopped || s >= WizardStage.Verify))
        {
            var result = _state.StageOf(stage);
            result.State = StageState.Pending;
            result.Text = "";
        }

        foreach (var result in _state.Stages)
        {
            result.Failure = null;
        }
    }

    // ---------- этапы ----------

    private (StageState, string) RunStage(WizardStage stage) => stage switch
    {
        WizardStage.Preflight => Preflight(),
        WizardStage.Identify => Identify(),
        WizardStage.Decide => DecideStage(),
        WizardStage.Install => Install(),
        WizardStage.FirstRun => FirstRun(),
        WizardStage.Build => Build(),
        WizardStage.Verify => VerifyStage(),
        WizardStage.Drill => DrillStage(),
        _ => (StageState.Skipped, "")
    };

    private (StageState, string) Preflight()
    {
        var source = _state.Source;
        if (source.Length == 0)
        {
            throw Stop("Не указано, что портировать.", "Выбери exe программы, её установщик или папку (CLI: --source).");
        }

        var isUrl = IsUrl(source);
        if (!isUrl && !File.Exists(source) && !Directory.Exists(source))
        {
            throw Stop($"Не найдено: {source}", "Проверь путь. Если файл на сетевой шаре или флешке — убедись, что она подключена.");
        }

        if (!_request.PlanOnly && !backend.IsAdmin())
        {
            throw Stop("Линкер запущен без прав администратора — ссылки (mklink /J) и .reg не применятся.",
                "Закрой линкер и запусти от имени администратора (правый клик → «Запуск от имени администратора»).");
        }

        if (_state.Name.Length == 0)
        {
            _state.Name = string.IsNullOrWhiteSpace(_request.Name) ? GuessName(source) : _request.Name.Trim();
        }

        // Куда собирать. Буква игрового диска в клубе плавает (USB-диск, флешка Ventoy заняла
        // D:), поэтому без явного --destination ищем диск по его содержимому, а не по букве.
        string? disk = null;
        if (!string.IsNullOrWhiteSpace(_request.Destination))
        {
            _state.Destination = Path.GetFullPath(_request.Destination);
            disk = Path.GetPathRoot(_state.Destination);
        }
        else
        {
            disk = backend.FindGamesDisk();
            for (var attempt = 0; disk is null && !_request.PlanOnly; attempt++)
            {
                if (attempt >= 3)
                {
                    throw Stop("Игровой диск не найден.", "Подключи игровой диск или укажи папку пакета явно (CLI: --destination).");
                }

                var answer = Ask(PromptKind.NeedGamesDisk, "Игровой диск не найден",
                    "Пакеты живут на игровом диске (D:, E:…), а его не видно. Подключи диск и нажми «Искать снова».",
                    [new("retry", "Искать снова", true), new("cancel", "Отмена")], null);
                if (answer == "cancel")
                {
                    throw Stop("Игровой диск не найден.", "Подключи игровой диск или укажи папку пакета явно (CLI: --destination).");
                }

                disk = backend.FindGamesDisk();
            }
        }

        // В плане ничего не пишем на диск: ни рабочей папки, ни состояния.
        if (disk is not null && !_request.PlanOnly)
        {
            _workFolder ??= backend.WorkFolder(disk, SafeName(_state.Name) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            SaveState();
        }

        var free = disk is null ? 0 : backend.FreeBytes(disk);
        var where = disk is null ? "игровой диск не найден (план — ничего не меняю)" : $"игровой диск {disk.TrimEnd('\\')}, свободно {Gb(free)}";
        if (disk is not null && free < 2L * 1024 * 1024 * 1024)
        {
            return (StageState.Warning, where + " — меньше 2 ГБ, большой лаунчер может не влезть");
        }

        return (StageState.Done, where);
    }

    private (StageState, string) Identify()
    {
        var source = _state.Source;
        if (IsUrl(source))
        {
            if (_request.PlanOnly)
            {
                _state.InputKind = WizardInputKind.Url;
                return (StageState.Done, "установщик по ссылке (в плане не скачиваю)");
            }

            _state.LocalInstaller ??= backend.Download(source, _state.Name, RequireWork(), host.Log);
            source = _state.LocalInstaller;
        }

        var (kind, family, product) = backend.Classify(source);
        _state.InputKind = kind;
        _state.InstallerFamily = family;
        if (_request.Name is null && !string.IsNullOrWhiteSpace(product) && kind == WizardInputKind.Installer)
        {
            _state.Name = CleanName(product) ?? _state.Name;
        }

        string text;
        if (kind == WizardInputKind.Installer)
        {
            _state.LocalInstaller ??= source;
            text = $"установщик{(family == InstallerFamily.Unknown ? "" : " " + FamilyLabel(family))}: «{_state.Name}»";
        }
        else
        {
            _state.MainFolder = backend.MainFolderFor(source);
            // Дальше мастер закрывает процессы этой папки и переносит её целиком.
            if (WizardBackend.IsSharedContainer(_state.MainFolder))
            {
                throw Stop($"«{_state.MainFolder}» — общая папка, а не папка одной программы.",
                    @"Положи программу в свою папку (например D:\Games\Название) или укажи папку самой программы.");
            }

            _state.MainExe = kind == WizardInputKind.InstalledExe ? source : backend.FindMainExe(_state.MainFolder, _state.Name);
            if (_request.Name is null)
            {
                _state.Name = CleanName(Path.GetFileName(_state.MainFolder.TrimEnd('\\'))) ?? _state.Name;
            }

            text = $"установленная программа «{_state.Name}»: {_state.MainFolder}";
            // Указали папку глубже — в пакет уедет вся программа, и об этом надо сказать до переноса.
            if (Directory.Exists(source) && !string.Equals(Path.GetFullPath(source).TrimEnd('\\'), _state.MainFolder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                text += $" (беру её целиком, а не только «{Path.GetFileName(source.TrimEnd('\\'))}»)";
            }

            if (backend.ExistingPackageFor(_state.MainFolder) is { } existing)
            {
                _state.PackageFolder = existing;
                _state.ExistingPackage = true;
                text += $"; уже в пакете {existing}";
            }
        }

        var verdict = backend.Decide(_state.Name, _state.MainFolder, _request.InImage);
        if (verdict is not null)
        {
            _state.Verdict = ToVerdict(verdict);
            text += $"; опознан лаунчер {verdict.Name}";
        }

        return (StageState.Done, text);
    }

    private (StageState, string) DecideStage()
    {
        // Лаунчер не опознан, но папка есть — режим по разведке, а не слепое «full».
        _state.Verdict ??= ToVerdict(!string.IsNullOrWhiteSpace(_state.MainFolder) && Directory.Exists(_state.MainFolder)
            ? ModeDecider.Explore(_state.Name, _state.MainFolder, _request.InImage)
            : ModeDecider.Unknown(_state.Name, _request.InImage));
        ApplyVerdict(_state.Verdict);
        foreach (var warning in _state.Verdict.Warnings)
        {
            host.Log("Внимание: " + warning);
        }

        var text = _state.Verdict.Describe();
        if (_request.PlanOnly)
        {
            _stop = true;
            return (StageState.Done, text + " (план: дальше ничего не делаю)");
        }

        return (StageState.Done, text);
    }

    // Вердикт «не нужен / только reg»: останавливаемся, если оператор (или таймаут) не сказал
    // «собрать полный всё равно». true — мастер остановлен.
    private bool ApplyVerdict(WizardVerdict verdict)
    {
        if (verdict.Mode == "full" || _request.ForceFull || _request.PlanOnly || _state.ExistingPackage)
        {
            return false;
        }

        var why = verdict.Mode == "none"
            ? $"Линкер не нужен: {verdict.Reason}."
            : $"Нужен только реестр игр, а не полный пакет: {verdict.Reason}.";
        var advice = verdict.Advice.Count > 0 ? "\n\n" + string.Join("\n", verdict.Advice) : "";
        var hypothesis = verdict.Verified ? "" : "\n\nВнимание: это не проверено на откате — гипотеза из рецепта.";
        var answer = Ask(PromptKind.ConfirmVerdict, "Пакет, скорее всего, не нужен", why + advice + hypothesis,
            [new("skip", "Не паковать", true), new("full", "Собрать полный всё равно")], 120);
        if (answer == "full")
        {
            host.Log("Оператор выбрал полный пакет вопреки вердикту.");
            return false;
        }

        _stop = true;
        _report.OperatorTodo.AddRange(verdict.Advice);
        return true;
    }

    private (StageState, string) Install()
    {
        if (_state.InputKind != WizardInputKind.Installer)
        {
            return (StageState.Skipped, "программа уже установлена");
        }

        var work = RequireWork();
        _state.FsSnapshotPath ??= Path.Combine(work, "before-fs.json");
        _state.RegSnapshotPath ??= Path.Combine(work, "before-reg.json");

        var resumed = _resumingStage && File.Exists(_state.FsSnapshotPath);
        var runInstaller = true;
        if (resumed)
        {
            var again = Ask(PromptKind.RunInstaller, "Установка была прервана",
                "Мастер остановился во время установки. Если установщик дошёл до конца — продолжаем; если нет — запущу его снова.",
                [new("done", "Установка закончена", true), new("rerun", "Запустить установщик снова")], 120);
            runInstaller = again == "rerun";
        }
        else
        {
            host.Log("Снимаю состояние папок и реестра до установки…");
            backend.CaptureSnapshots(_state.FsSnapshotPath, _state.RegSnapshotPath, host.Log);
            SaveState();
        }

        if (runInstaller)
        {
            RunInstaller();
        }

        var found = backend.FindInstalled(_state.FsSnapshotPath, _state.Name, _state.StartedExes, host.Log)
            ?? throw Stop("После установки не появилось новых папок программы.",
                "Либо установка не дошла до конца, либо программа уже стояла до снимка. Для уже установленной — запусти мастер на её exe или папке.");
        _state.MainFolder = found.MainFolder;
        if (_request.Name is null)
        {
            _state.Name = CleanName(Path.GetFileName(found.MainFolder.TrimEnd('\\'))) ?? _state.Name;
        }

        _state.MainExe = backend.FindMainExe(found.MainFolder, _state.Name);

        // Программа, которую установщик запустил сам («Запустить после установки»), держит
        // свои папки — закрываем, первый запуск мастер сделает сам.
        backend.CloseProcesses(Roots(), host.Log);

        // Теперь, когда программа на диске, её проще опознать (папка совпала с рецептом).
        if (backend.Decide(_state.Name, _state.MainFolder, _request.InImage) is { } verdict &&
            (_state.Verdict is null || _state.Verdict.Source == "нет данных"))
        {
            _state.Verdict = ToVerdict(verdict);
            Set(WizardStage.Decide, StageState.Done, _state.Verdict.Describe());
            if (ApplyVerdict(_state.Verdict))
            {
                return (StageState.Done, $"установлено в {found.MainFolder}; пакет не нужен — дальше не иду");
            }
        }

        return (StageState.Done, $"установлено: {found.MainFolder} (новых папок: {found.NewFolders.Count})");
    }

    private void RunInstaller()
    {
        var installer = _state.LocalInstaller ?? _state.Source;
        if (IsUrl(_state.Source) && !File.Exists(installer))
        {
            installer = _state.LocalInstaller = backend.Download(_state.Source, _state.Name, RequireWork(), host.Log);
            SaveState();
        }

        var silent = _request.Silent && _state.InstallerFamily is InstallerFamily.Msi or InstallerFamily.Nsis or InstallerFamily.Inno;
        if (_request.Silent && !silent)
        {
            host.Log("Тихая установка для этого установщика неизвестна — запускаю обычную.");
        }

        Set(WizardStage.Install, StageState.WaitingOperator, silent
            ? "тихая установка идёт…"
            : "установщик открыт — пройди его шаги (папку оставь по умолчанию), мастер ждёт закрытия");

        using var run = backend.StartInstaller(installer, _state.InstallerFamily, silent, host.Log);
        var waited = TimeSpan.Zero;
        var chunk = TimeSpan.FromMinutes(20);
        while (!run.WaitForExit(chunk))
        {
            Cancellation.ThrowIfCancellationRequested();
            waited += chunk;
            if (waited >= TimeSpan.FromHours(3))
            {
                throw Stop("Установщик работает больше трёх часов.", "Закрой его вручную и запусти мастер с --resume.");
            }

            var answer = Ask(PromptKind.RunInstaller, "Установщик всё ещё работает",
                $"Прошло {waited.TotalMinutes:0} мин. Установщик ждёт кнопку, качает файлы или завис?",
                [new("wait", "Ждать дальше", true), new("done", "Установка закончена — дальше")], 600);
            if (answer == "done")
            {
                break;
            }
        }

        // 1602 — MSI «отменено пользователем», 1223 — отказ в UAC.
        if (run.ExitCode is 1602 or 1223)
        {
            throw Stop("Установка отменена.", "Запусти мастер снова и пройди установщик до конца.");
        }

        if (run.ExitCode is { } code and not (0 or 3010 or 1641))
        {
            host.Log($"Установщик закрылся с кодом {code} — проверяю, что он успел поставить.");
        }

        if (run.LeftoverExes.Count > 0)
        {
            _state.StartedExes = [.. run.LeftoverExes];
            SaveState();
            host.Log("Установщик сам запустил программу: " + string.Join(", ", run.LeftoverExes.Select(Path.GetFileName)) + " — закрою перед сборкой.");
        }

        Set(WizardStage.Install, StageState.Running, "установщик закрылся, ищу, что он поставил…");
    }

    private (StageState, string) FirstRun()
    {
        if (_request.SkipFirstRun)
        {
            return (StageState.Skipped, "пропущен по запросу");
        }

        if (_state.ExistingPackage)
        {
            return (StageState.Skipped, "программа уже в пакете");
        }

        if (_state.MainExe is null || !File.Exists(_state.MainExe))
        {
            return (StageState.Warning, "главный exe не найден — первый запуск пропущен, настройки первого старта в пакет не попадут");
        }

        // Заодно смотрим, куда программа пишет: её папка настроек может зваться как угодно.
        using var trace = backend.StartTrace(host.Log);
        using (backend.StartProgram(_state.MainExe, host.Log))
        {
            var answer = Ask(PromptKind.Login, "Первый запуск",
                $"Запустил {Path.GetFileName(_state.MainExe)}. Если нужен вход в аккаунт, выбор папки игр (лучше на игровом диске) " +
                "или первичная настройка — сделай сейчас. Потом нажми «Готово» — закрою программу и соберу пакет.",
                [new("next", "Готово, дальше", true), new("wait", "Подожди, ещё не всё")], _request.FirstRunSeconds is { } wait ? Math.Max(15, wait) : null);
            if (answer == "wait")
            {
                Ask(PromptKind.Login, "Первый запуск", "Жду. Нажми «Готово», когда закончишь.",
                    [new("next", "Готово, дальше", true)], null);
            }
        }

        var closed = backend.CloseProcesses(Roots(), host.Log);
        _state.WrittenFolders = [.. trace?.Stop(Roots()) ?? []];
        return (StageState.Done, closed > 0 ? $"программа отработала первый запуск, закрыто процессов: {closed}" : "первый запуск отработал");
    }

    private (StageState, string) Build()
    {
        if (_state.ExistingPackage && _state.PackageFolder is not null)
        {
            // Пересборка поверх живого пакета — отдельное решение оператора (--auto-folder),
            // мастер его молча не принимает. Проверить и отрепетировать — пожалуйста.
            _report.MovedFolders = [.. backend.MovedFolders(_state.PackageFolder)];
            return (StageState.Skipped, $"уже собран: {_state.PackageFolder} — проверяю его");
        }

        var name = _state.Name;
        var destination = _state.Destination.Length > 0 ? _state.Destination : DefaultDestination(name);
        _state.Destination = destination;
        SaveState();

        // Резюм после падения посреди переноса: манифест уже есть — не пересобираем (снимок
        // «до» сравнился бы с полупереехавшей системой), а применяем пакет заново: перенос
        // домержит остаток и поставит недостающие ссылки.
        if (_resumingStage && backend.PackageExists(destination))
        {
            EnsureFoldersFree();
            if (!backend.ReapplyPackage(destination, host.Log))
            {
                throw Stop("Повторное применение пакета не прошло.", "Смотри журнал: обычно папку держит процесс программы.",
                    RestoreCommand(destination));
            }

            return Built(destination, "пакет применён повторно после прерванного переноса");
        }

        // Папку указали явно, а в ней уже чей-то пакет или файлы: две программы смешались бы в одном пакете.
        if (!string.IsNullOrWhiteSpace(_request.Destination) && !_resumingStage
            && (backend.PackageExists(destination) || backend.FolderHasForeignData(destination))
            && Ask(PromptKind.ConfirmVerdict, "Папка пакета уже занята",
                $"В «{destination}» уже лежит {(backend.PackageExists(destination) ? "пакет" : "что-то постороннее")}. Собирать «{name}» поверх? Если там другая программа, данные перемешаются.",
                [new("cancel", "Остановиться", true), new("over", "Собрать поверх")], null) != "over")
        {
            throw Stop($"Папка пакета уже занята: {destination}", "Укажи другую папку в «Куда собрать» или оставь поле пустым.");
        }

        EnsureFoldersFree();
        // До переезда: потом папки программы станут ссылками, и разведка их не увидит.
        _footprint = backend.Explore(_state.MainFolder!, name, host.Log);
        Set(WizardStage.Build, StageState.Running, $"собираю в {destination} и переношу данные…");
        PackageBuildResult built;
        try
        {
            built = _state.InputKind == WizardInputKind.Installer && _state.FsSnapshotPath is not null
                ? backend.BuildFromSnapshot(_state.FsSnapshotPath, name, destination, _state.MainFolder!, host.Log)
                : backend.BuildFromFolder(_state.MainFolder!, name, destination, host.Log);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Stop("Сборка не прошла: " + ex.Message, FixHintFor(ex),
                backend.PackageExists(destination) ? RestoreCommand(destination) : null);
        }

        return Built(built.PackageFolder, null);
    }

    private (StageState, string) Built(string packageFolder, string? note)
    {
        _state.PackageFolder = packageFolder;
        SaveState();
        _report.MovedFolders = [.. backend.MovedFolders(packageFolder)];
        var total = _report.MovedFolders.Sum(m => m.Bytes);
        return (StageState.Done, note ?? $"пакет собран: {packageFolder}; перенесено папок {_report.MovedFolders.Count}, {Gb(total)}");
    }

    private void EnsureFoldersFree()
    {
        IReadOnlyList<string> busy = [];
        for (var attempt = 0; attempt < 4; attempt++)
        {
            busy = backend.BusyProcesses(Roots());
            if (busy.Count == 0)
            {
                return;
            }

            var answer = Ask(PromptKind.BusyFolders, "Папки программы заняты",
                "Переносить нельзя, пока работают: " + string.Join(", ", busy) + ". Закрыть их?",
                [new("close", "Закрыть их", true), new("retry", "Я закрыл сам — проверить"), new("cancel", "Отмена")], 60);
            if (answer == "cancel")
            {
                throw Stop("Перенос отменён: папки заняты.", "Закрой программу (в трее тоже) и запусти мастер с --resume.");
            }

            if (answer == "close")
            {
                backend.CloseProcesses(Roots(), host.Log);
            }
        }

        throw Stop("Папки так и остались заняты: " + string.Join(", ", busy) + ".", "Закрой эти программы вручную, потом --resume.");
    }

    private (StageState, string) VerifyStage()
    {
        var package = _state.PackageFolder ?? throw Stop("Пакет не собран — проверять нечего.", "Запусти мастер заново.");
        var report = CheckPackage(package, reapply: true);

        return report.State switch
        {
            PackageState.Ok => (StageState.Done, "пакет исправен"),
            PackageState.NotApplied => (StageState.Warning, "пакет собран, но к этому ПК не подключён — репетиция невозможна"),
            _ => throw Stop($"Проверка нашла проблемы: {report.ErrorCount}.",
                string.Join("; ", report.Issues.Where(i => i.Severity == "error").Take(3).Select(i => i.Message)),
                $"--verify-package --package \"{package}\"")
        };
    }

    // Проверка, и если что-то нашла — чиним, что умеем, и проверяем снова.
    // reapply — папка переехала не до конца или ссылки нет: применяем пакет ещё раз, один раз.
    private PackageVerificationReport CheckPackage(string package, bool reapply = false)
    {
        var report = backend.Verify(package);
        if (reapply && report.State == PackageState.NotApplied && FixContext(package).Tried.Add("reapply"))
        {
            host.Log("Пакет применён не полностью — применяю ещё раз.");
            backend.CloseProcesses([.. Roots(), package], host.Log);
            if (backend.ReapplyPackage(package, host.Log))
            {
                Fixed(["применил пакет ещё раз: часть папок была не на месте"]);
            }

            report = backend.Verify(package);
        }

        if (report.Issues.Count > 0 && Fixed(backend.FixVerify(FixContext(package), report, host.Log)))
        {
            report = backend.Verify(package);
        }

        _report.VerifyState = report.StateText;
        _report.VerifyIssues = report.Issues
            .Where(i => !i.Severity.Equals("info", StringComparison.OrdinalIgnoreCase))
            .Select(i => $"[{i.Severity}] {i.Message}")
            .ToList();
        return report;
    }

    private SelfFixContext FixContext(string package) =>
        _fix ??= new SelfFixContext(package, _state.MainFolder ?? "", _state.FsSnapshotPath);

    private bool Fixed(IReadOnlyList<string> fixes)
    {
        foreach (var fix in fixes)
        {
            host.Log("Починил сам: " + fix);
            _report.SelfFixes.Add(fix);
        }

        return fixes.Count > 0;
    }

    // Папки, куда программа пишет мимо пакета. Свои забираем, про сомнительные спрашиваем.
    // Changed — пакет стал полнее, нужна новая репетиция. Ok — после переноса пакет цел: и неудачный
    // перенос мог оставить часть данных в пакете, поэтому проверяем после любой попытки.
    private (bool Changed, bool Ok) TakeWrittenFolders(string package, IReadOnlyCollection<string> written)
    {
        if (written.Count == 0)
        {
            return (false, true);
        }

        backend.CloseProcesses([.. Roots(), package], host.Log);
        var result = backend.AddWrittenFolders(FixContext(package), written, host.Log);
        var changed = Fixed(result.Fixes);
        var failed = result.Failed.ToList();
        foreach (var folder in result.Ask)
        {
            var answer = Ask(PromptKind.ConfirmFolder, "Это папка программы?",
                $"«{_state.Name}» хранит что-то в {folder}, но папка была тут раньше и называется иначе. " +
                "Если в ней только данные этой программы — забери её в пакет, иначе на чистом ПК они пропадут. Сомневаешься — не трогай.",
                [new("take", "Забрать в пакет"), new("skip", "Не трогать", true)], 60);
            if (answer != "take")
            {
                host.Log($"Не забрал: {folder} — может быть общей с другими программами.");
                _report.OperatorTodo.Add($"Программа пишет ещё и в {folder}. Если на чистом ПК пропадут её настройки, нажми «Портировать» ещё раз и ответь «Забрать в пакет».");
            }
            else if (backend.AddFolder(package, folder, host.Log))
            {
                changed |= Fixed([PackageSelfFix.FolderTaken(folder)]);
            }
            else
            {
                failed.Add(folder);
            }
        }

        foreach (var folder in failed)
        {
            _report.OperatorTodo.Add($"Не смог забрать в пакет {folder}: её держит другая программа или нет места на игровом диске. Закрой лишнее и нажми «Портировать» ещё раз.");
        }

        return (changed, !(changed || failed.Count > 0) || CheckPackage(package, reapply: true).State == PackageState.Ok);
    }

    private (StageState, string) DrillStage()
    {
        if (_request.SkipDrill)
        {
            return (StageState.Skipped, "пропущена по запросу");
        }

        var package = _state.PackageFolder!;
        if (_report.VerifyState != "исправен")
        {
            return (StageState.Skipped, "пакет не применён — репетировать нечего");
        }

        // То, что программа писала на первом запуске, забираем до репетиции — она это и проверит.
        if (!TakeWrittenFolders(package, _state.WrittenFolders).Ok)
        {
            return DrillFailed(package, null);
        }

        DrillResult result;
        for (var round = 1; ; round++)
        {
            Cancellation.ThrowIfCancellationRequested();
            Set(WizardStage.Drill, StageState.Running, round == 1
                ? "репетиция: как будто программу никогда не ставили…"
                : $"починил, репетирую ещё раз (попытка {round})…");
            result = DrillOnce(package, out var written);
            Cancellation.ThrowIfCancellationRequested(); // отменённая репетиция — не провал, чинить нечего
            // Последний круг прошёл, но программа впервые дошла до своих папок — забираем их и
            // проверяем ещё одной репетицией, иначе итог был бы зелёным без её настроек.
            if (round > MaxDrills || round == MaxDrills && !result.Success)
            {
                break;
            }

            var changed = false;
            if (!result.Success)
            {
                if (result.Checks.Any(c => c is { Ok: false, Code: "busy" }) && FixContext(package).Tried.Add("busy"))
                {
                    changed = backend.CloseProcesses([.. Roots(), package], host.Log) > 0;
                }

                changed |= Fixed(backend.FixDrill(FixContext(package), result, host.Log));
            }

            // Окно открылось, а программа пишет мимо пакета — на чистом ПК это пропадёт.
            var fixedByDrill = changed;
            var taken = TakeWrittenFolders(package, written);
            if (!taken.Ok || fixedByDrill && CheckPackage(package).State != PackageState.Ok)
            {
                return DrillFailed(package, null);
            }

            if (!fixedByDrill && !taken.Changed)
            {
                break;
            }
        }

        _report.MovedFolders = [.. backend.MovedFolders(package)];
        if (!result.Success)
        {
            return DrillFailed(package, result);
        }

        Learn(package);
        var note = _report.SelfFixes.Count > 0 ? $"; починил сам: {_report.SelfFixes.Count}" : "";
        return (StageState.Done, $"чистый ПК: Run.bat всё вернул, программа открылась ({result.Checks.Count(c => c.Ok)}/{result.Checks.Count}){note}");
    }

    private DrillResult DrillOnce(string package, out IReadOnlyList<string> written)
    {
        using var trace = backend.StartTrace(host.Log);
        var (result, shot) = backend.Drill(package, _state.RegSnapshotPath, host.Log);
        written = trace?.Stop([.. Roots(), package]) ?? [];
        _report.DrillPassed = result.Success;
        _report.DrillChecks = result.Checks.Select(c => $"{(c.Ok ? "OK" : "FAIL")} {c.Name}: {c.Detail}").ToList();
        _report.DrillScreenshotPath = shot;
        return result;
    }

    // Сам не справился: простыми словами, что случилось и что нажать. null — после починки
    // не прошла уже проверка пакета, до репетиции не дошло.
    private (StageState, string) DrillFailed(string package, DrillResult? result)
    {
        _report.DrillPassed = false;
        if (result is null)
        {
            _report.OperatorTodo.Add($"Репетиция не прошла: после починки пакет не проходит проверку. Верни всё как было и портируй заново. Команда: ClubPortableLinker.exe {RestoreCommand(package)}");
            return (StageState.Warning, "после починки пакет не проходит проверку");
        }

        var failed = result.Checks.Where(c => !c.Ok).Select(c => c.Name).ToList();
        _report.OperatorTodo.AddRange(PackageSelfFix.Explain(result).Select(a => "Репетиция не прошла. " + a));
        return (StageState.Warning, "репетиция нашла проблемы: " + string.Join(", ", failed));
    }

    private void Learn(string package)
    {
        // Продолжили после обрыва — разведку снимаем сейчас: главный exe и имя она найдёт и по ссылке.
        _footprint ??= backend.Explore(_state.MainFolder ?? "", _state.Name, host.Log);
        if (_footprint is null)
        {
            return;
        }

        var learned = backend.LearnRecipe(package, _footprint, host.Log);
        _report.LearnedRecipePath = learned.Path;
        if (learned.Message.Length > 0)
        {
            host.Log(learned.Message);
        }
    }

    // ---------- итог ----------

    private void Finish()
    {
        _report.Name = _state.Name;
        _report.InputKind = _state.InputKind;
        _report.Verdict = _state.Verdict;
        _report.PackageFolder = _state.PackageFolder;
        _report.Stages = _state.Stages.Select(s => new WizardStageResult { Stage = s.Stage, State = s.State, Text = s.Text, Failure = s.Failure }).ToList();
        if (_state.PackageFolder is { } built && backend.PackageExists(built))
        {
            _report.OperatorTodo.AddRange(backend.RuntimeNeeds(built).Select(n =>
                $"Программе нужен {n.Name}, в чистой Windows его нет. На другом ПК поставь его один раз: {n.Url}. Если забудешь, Run.bat напомнит."));
        }

        _report.Summary = Summarize();

        var targets = new List<string>();
        if (_state.PackageFolder is not null && backend.PackageExists(_state.PackageFolder))
        {
            targets.Add(Path.Combine(_state.PackageFolder, ConfigStore.PortableDirectoryName, ReportFileName));
        }

        var failed = _state.Stages.Any(s => s.State == StageState.Failed);
        if (_workFolder is not null && failed)
        {
            // Пакета может и не быть — отчёт о сбое остаётся рядом с состоянием для --resume.
            targets.Add(Path.Combine(_workFolder, ReportFileName));
        }

        foreach (var target in targets)
        {
            try
            {
                _report.ReportPath ??= target;
                backend.SaveJson(target, _report);
            }
            catch (Exception ex)
            {
                host.Log($"Отчёт не записан ({target}): {ex.Message}");
            }
        }

        try
        {
            if (_workFolder is null)
            {
            }
            else if (failed)
            {
                SaveState();
            }
            else
            {
                // Снимок реестра «до установки» нужен и потом — для --rollback-drill --clean-pc.
                if (_state.PackageFolder is not null && _state.RegSnapshotPath is not null && File.Exists(_state.RegSnapshotPath))
                {
                    backend.KeepRegSnapshot(_state.RegSnapshotPath, _state.PackageFolder);
                }

                // Дошли до конца (пакет собран или не нужен) — продолжать нечего, рабочую папку
                // убираем, иначе она висела бы в «Продолжить прерванное».
                backend.DeleteFolder(_workFolder);
            }
        }
        catch (Exception ex)
        {
            host.Log("Рабочая папка мастера не убрана: " + ex.Message);
        }

        host.Report(new WizardEvent(WizardStage.Done, failed ? StageState.Failed : _report.Success ? StageState.Done : StageState.Warning, _report.Summary));
    }

    private string Summarize()
    {
        var failed = _state.Stages.FirstOrDefault(s => s.State == StageState.Failed);
        if (failed is not null)
        {
            return $"Остановился на этапе «{StageTitle(failed.Stage)}»: {failed.Failure?.Message}";
        }

        if (_state.Verdict is { Mode: not "full" } v && _state.PackageFolder is null)
        {
            return v.Mode == "none"
                ? $"Линкер не нужен: {v.Reason}."
                : $"Полный пакет не нужен, нужен только реестр игр: {v.Reason}.";
        }

        if (_request.PlanOnly)
        {
            return $"План: {_state.Verdict?.Describe()}.";
        }

        if (_state.PackageFolder is null)
        {
            return "Пакет не собран.";
        }

        return _report.DrillPassed switch
        {
            true => $"Готово: {_state.PackageFolder} — проверка зелёная, репетиция чистого ПК пройдена."
                    + (_report.SelfFixes.Count > 0 ? $" Сам починил: {string.Join("; ", _report.SelfFixes)}." : "")
                    + (_report.LearnedRecipePath is null ? "" : " Программу запомнил: в следующий раз узнаю её сам."),
            false => $"Пакет собран ({_state.PackageFolder}), но на чистом ПК он пока не работает: сам починить не смог, что сделать — ниже.",
            _ => $"Пакет собран: {_state.PackageFolder} — проверка: {_report.VerifyState}."
        };
    }

    // ---------- служебное ----------

    private void Set(WizardStage stage, StageState state, string text)
    {
        var result = _state.StageOf(stage);
        result.State = state;
        result.Text = text;
        host.Report(new WizardEvent(stage, state, text));
        if (state != StageState.Running && state != StageState.WaitingOperator)
        {
            host.Log($"[{StageTitle(stage)}] {text}");
        }

        SaveState();
    }

    private void Fail(StageFailure failure)
    {
        var running = _state.Stages.FirstOrDefault(s => s.State is StageState.Running or StageState.WaitingOperator)
                      ?? _state.StageOf(Order.FirstOrDefault(o => _state.StageOf(o).State == StageState.Pending));
        running.Failure = failure;
        Set(running.Stage, StageState.Failed, failure.Message);
        host.Log("Как починить: " + failure.FixHint);
        if (failure.FixCommand is not null)
        {
            host.Log("Команда: ClubPortableLinker.exe " + failure.FixCommand);
            _report.OperatorTodo.Add($"{failure.FixHint} Команда: ClubPortableLinker.exe {failure.FixCommand}");
        }
        else
        {
            _report.OperatorTodo.Add(failure.FixHint);
        }

        foreach (var stage in Order.Where(o => _state.StageOf(o).State == StageState.Pending))
        {
            Set(stage, StageState.Skipped, "не дошли");
        }
    }

    private string Ask(PromptKind kind, string title, string text, IReadOnlyList<PromptAction> actions, int? timeout)
    {
        var stage = _state.Stages.FirstOrDefault(s => s.State is StageState.Running or StageState.WaitingOperator)?.Stage ?? WizardStage.Preflight;
        var previous = _state.StageOf(stage).Text;
        host.Report(new WizardEvent(stage, StageState.WaitingOperator, title));
        var prompt = new WizardPrompt(Guid.NewGuid().ToString("N"), kind, title, text, actions, timeout);
        var answer = host.Ask(prompt);
        if (actions.All(a => a.Id != answer))
        {
            answer = prompt.DefaultAction;
        }

        host.Log($"{title}: {actions.First(a => a.Id == answer).Label}");
        host.Report(new WizardEvent(stage, StageState.Running, previous));
        return answer;
    }

    private void SaveState()
    {
        if (_workFolder is null)
        {
            return;
        }

        try
        {
            backend.SaveJson(Path.Combine(_workFolder, StateFileName), _state);
        }
        catch (Exception ex)
        {
            host.Log("Состояние мастера не сохранено: " + ex.Message);
        }
    }

    private string RequireWork() => _workFolder
        ?? throw Stop("Нет рабочей папки мастера на игровом диске.", "Подключи игровой диск или укажи --destination.");

    private IReadOnlyCollection<string> Roots()
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(_state.MainFolder))
        {
            roots.Add(_state.MainFolder);
        }

        return roots;
    }

    private string DefaultDestination(string name)
    {
        var disk = Path.GetPathRoot(_workFolder ?? "") is { Length: > 0 } root ? root : backend.FindGamesDisk()
            ?? throw Stop("Игровой диск не найден.", "Подключи игровой диск или укажи --destination.");
        var baseFolder = Path.Combine(disk, "Programs", SafeName(name));
        var candidate = baseFolder;
        // Папка занята чужими файлами (не нашим пакетом) — берём соседнюю, а не смешиваем.
        for (var i = 2; backend.FolderHasForeignData(candidate); i++)
        {
            candidate = $"{baseFolder} ({i})";
        }

        return candidate;
    }

    private static WizardStageException Stop(string message, string hint, string? command = null) =>
        new(new StageFailure(message, hint, command));

    private static string RestoreCommand(string package) => $"--restore-package --package \"{package}\" --apply";

    internal static WizardVerdict ToVerdict(LauncherVerdict v) => new(
        v.Effective.ToString().ToLowerInvariant(), v.Name, v.Reason.Trim().TrimEnd('.'), v.Source, v.Verified,
        [.. v.Advice], [.. v.Warnings], v.Recommended.ToString().ToLowerInvariant());

    internal static string ModeLabel(string mode) => mode switch
    {
        "none" => "линкер не нужен",
        "reg" => "только реестр",
        _ => "полный портабл"
    };

    public static string StageTitle(WizardStage stage) => stage switch
    {
        WizardStage.Preflight => "Подготовка",
        WizardStage.Identify => "Распознать",
        WizardStage.Decide => "Решение",
        WizardStage.Install => "Установка",
        WizardStage.FirstRun => "Первый запуск",
        WizardStage.Build => "Сборка",
        WizardStage.Verify => "Проверка",
        WizardStage.Drill => "Репетиция чистого ПК",
        _ => "Итог"
    };

    private static string FamilyLabel(InstallerFamily family) => family switch
    {
        InstallerFamily.Msi => "MSI",
        InstallerFamily.Nsis => "NSIS",
        InstallerFamily.Inno => "Inno Setup",
        InstallerFamily.InstallShield => "InstallShield",
        InstallerFamily.Squirrel => "Squirrel",
        _ => ""
    };

    private static string FixHintFor(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Нет доступа: запусти линкер от администратора и закрой программу (Stop.bat, трей).",
        IOException => "Файл занят или диск недоступен: закрой программу, проверь игровой диск и запусти мастер с --resume.",
        _ => "Смотри журнал. Продолжить с того же места: --port --resume."
    };

    internal static bool IsUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    // Имя из файла установщика: «EpicInstaller-15.17.1.msi» → «Epic», «SteamSetup.exe» → «Steam».
    internal static string GuessName(string source)
    {
        var raw = IsUrl(source) ? Path.GetFileNameWithoutExtension(new Uri(source).LocalPath) : Path.GetFileNameWithoutExtension(source.TrimEnd('\\'));
        if (Directory.Exists(source))
        {
            raw = Path.GetFileName(source.TrimEnd('\\'));
        }

        return CleanName(raw) ?? "Программа";
    }

    internal static string? CleanName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var name = System.Text.RegularExpressions.Regex.Replace(raw, @"(?i)[-_ .]*(web)?(setup|installer|install|bootstrapper)[-_ .]*", " ");
        name = System.Text.RegularExpressions.Regex.Replace(name, @"[-_ ]*v?\d+(\.\d+)+.*$", "");
        name = System.Text.RegularExpressions.Regex.Replace(name, @"(?i)[-_ ](x64|x86|win64|win32|amd64)\b", "");
        name = name.Replace('_', ' ').Trim(' ', '-', '.');
        return name.Length == 0 ? null : name;
    }

    internal static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(value.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "PortableApp" : safe;
    }

    private static string Gb(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / (1024.0 * 1024 * 1024):0.0} ГБ"
        : $"{bytes / (1024.0 * 1024):0} МБ";
}
