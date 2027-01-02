using System.Text.Json.Serialization;

namespace ClubPortableLinker;

// Модель мастера «портировать программу» (2026-12-20). Логики здесь нет — только то, чем
// мастер разговаривает с окном и командной строкой. Контракт согласован с редизайном
// интерфейса: окно подписывается на WizardEvent, отвечает на WizardPrompt и рисует
// WizardReport, ничего не зная о том, как устроены шаги внутри.

// Этапы в том порядке, в каком их видит оператор. Ненужный этап получает Skipped, а не
// исчезает: полоса этапов на экране всегда одинаковой длины.
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WizardStage
{
    Preflight,  // права админа, игровой диск, свободное место, куда собрать
    Identify,   // что за вход (установщик / программа / папка), какой лаунчер
    Decide,     // вердикт режима: не нужен / только reg / полный
    Install,    // снимок «до» + установщик (только если вход — установщик)
    FirstRun,   // первый запуск: настройки, путь к играм, вход в аккаунт
    Build,      // сборка пакета и перенос на игровой диск
    Verify,     // --verify-package (+ починка мелочей)
    Drill,      // репетиция «чистый ПК» со снимком окна
    Done
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StageState { Pending, Running, WaitingOperator, Done, Skipped, Warning, Failed }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WizardInputKind { Unknown, Installer, InstalledExe, Folder, Url }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InstallerFamily { Unknown, Msi, Nsis, Inno, InstallShield, Squirrel }

// Событие для полосы этапов. Percent есть только там, где он честный (перенос байтов,
// проверки репетиции), остальное рисуется как «идёт».
public sealed record WizardEvent(
    WizardStage Stage,
    StageState State,
    string Text,
    double? Percent = null,
    long? Bytes = null,
    long? TotalBytes = null);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PromptKind
{
    ConfirmVerdict,  // вердикт «не нужен / только reg» — паковать всё равно?
    RunInstaller,    // установщик открыт: кнопки жмёт оператор, мастер ждёт
    Login,           // первый запуск: войти в аккаунт и нажать «Дальше»
    BusyFolders,     // папки заняты процессами
    NeedGamesDisk,   // игровой диск не найден
    ConfirmFolder    // программа пишет в папку с чужим именем — забрать её в пакет?
}

public sealed record PromptAction(string Id, string Label, bool IsDefault = false);

// Вопрос оператору. TimeoutSeconds: через столько секунд без ответа берётся действие по
// умолчанию — «нажал и забыл» не должен висеть сутки из-за одного окна. null = ждать.
public sealed record WizardPrompt(
    string Id,
    PromptKind Kind,
    string Title,
    string Text,
    IReadOnlyList<PromptAction> Actions,
    int? TimeoutSeconds = null)
{
    public string DefaultAction => Actions.FirstOrDefault(a => a.IsDefault)?.Id ?? Actions[0].Id;

    // Окно закрыли крестиком или показать его некому. Есть «Отмена» — это отмена: крестик на
    // «Закрыть программы и перенести?» не согласие. Нет — действие по умолчанию.
    public string DismissAction => Actions.Any(a => a.Id == "cancel") ? "cancel" : DefaultAction;
}

// Поломка этапа: что случилось, как чинить и, если можно, готовая команда починки.
public sealed record StageFailure(string Message, string FixHint, string? FixCommand = null);

// Окно и CLI реализуют этот интерфейс. Report вызывается из рабочего потока мастера — окно
// само маршалит в UI-поток. Ask блокирует рабочий поток до ответа (или до таймаута).
public interface IWizardHost
{
    void Report(WizardEvent e);
    void Log(string line);
    string Ask(WizardPrompt prompt);
}

public sealed class WizardRequest
{
    // exe установщика, exe установленной программы, её папка или ссылка на установщик.
    public string Source { get; set; } = "";
    public string? Name { get; set; }
    public string? Destination { get; set; }
    public InImageAnswer InImage { get; set; } = InImageAnswer.Unknown;

    // Тихая установка известными ключами (MSI /qb, NSIS /S, Inno /VERYSILENT). По умолчанию
    // выключена: у половины установщиков тихие ключи врут, а окна всё равно смотрит оператор.
    public bool Silent { get; set; }

    // Только распознать и решить: ничего не ставить, не переносить.
    public bool PlanOnly { get; set; }

    // Сколько ждать на первом запуске, если оператор не нажал «Дальше» (вход в аккаунт).
    // null — сколько угодно: в окне человек нажмёт сам, а код из почты за полторы минуты не приходит.
    public int? FirstRunSeconds { get; set; } = 90;
    public bool SkipFirstRun { get; set; }
    public bool SkipDrill { get; set; }

    // Вердикт «не нужен / только reg» — всё равно собрать полный (без вопроса).
    public bool ForceFull { get; set; }
}

public sealed record WizardVerdict(
    string Mode,          // none | reg | full
    string Name,
    string Reason,
    string Source,
    bool Verified,
    IReadOnlyList<string> Advice,
    IReadOnlyList<string> Warnings,
    string Recommended = "full")   // режим рецепта для лаунчера, который переживает откат
{
    // «полный портабл» и, если рецепт советует меньше, — почему и при каком условии.
    public string Describe() => Recommended == Mode
        ? $"{PortWizard.ModeLabel(Mode)}: {Reason}"
        : $"{PortWizard.ModeLabel(Mode)} (если лаунчер остаётся на C: после отката, хватит «{PortWizard.ModeLabel(Recommended)}»: {Reason})";
}

public sealed record MovedFolder(string From, string To, long Bytes);

public sealed class WizardStageResult
{
    public WizardStage Stage { get; set; }
    public StageState State { get; set; } = StageState.Pending;
    public string Text { get; set; } = "";
    public StageFailure? Failure { get; set; }
}

// Итог. Пишется в .portable\wizard-report.json пакета (и в папку мастера, если пакета нет).
public sealed class WizardReport
{
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public WizardInputKind InputKind { get; set; }
    public string? PackageFolder { get; set; }
    public WizardVerdict? Verdict { get; set; }
    public List<MovedFolder> MovedFolders { get; set; } = [];
    public List<string> RegistryFiles { get; set; } = [];
    public List<string> Services { get; set; } = [];
    public string VerifyState { get; set; } = "";
    public List<string> VerifyIssues { get; set; } = [];
    public bool? DrillPassed { get; set; }
    public List<string> DrillChecks { get; set; } = [];
    public string? DrillScreenshotPath { get; set; }
    public List<string> OperatorTodo { get; set; } = [];
    // Что мастер починил сам и куда записал выученную программу (null — не записывал).
    public List<string> SelfFixes { get; set; } = [];
    public string? LearnedRecipePath { get; set; }
    public List<WizardStageResult> Stages { get; set; } = [];
    public bool Success { get; set; }
    public string Summary { get; set; } = "";
    public TimeSpan Duration { get; set; }
    public string? ReportPath { get; set; }
}

// Состояние для --resume. Лежит на ИГРОВОМ диске (<диск>\Programs\.cpl-wizard\<имя>\), а не
// на C: и не в %TEMP%: перезагрузка клубного ПК откатывает C:, и вместе с ним пропал бы
// снимок «до установки» — без него собрать пакет по разнице уже нельзя.
public sealed class WizardState
{
    public int Version { get; set; } = 1;
    public string Source { get; set; } = "";
    public string Name { get; set; } = "";
    public string Destination { get; set; } = "";
    public WizardInputKind InputKind { get; set; }
    public InstallerFamily InstallerFamily { get; set; }
    public string? MainFolder { get; set; }
    public string? MainExe { get; set; }
    public string? LocalInstaller { get; set; }
    public string? FsSnapshotPath { get; set; }
    public string? RegSnapshotPath { get; set; }

    // Программы, которые установщик запустил сам: их папка точно наша, как бы она ни звалась.
    public List<string> StartedExes { get; set; } = [];
    public string? PackageFolder { get; set; }

    // Куда программа писала на первом запуске (ProgramTrace) — для самопочинки.
    public List<string> WrittenFolders { get; set; } = [];

    // Программа уже живёт в пакете (её папка на C: — junction в пакет): не пересобираем,
    // а проверяем и репетируем тот пакет.
    public bool ExistingPackage { get; set; }
    public WizardVerdict? Verdict { get; set; }
    public List<WizardStageResult> Stages { get; set; } = [];
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;

    public WizardStageResult StageOf(WizardStage stage)
    {
        var found = Stages.FirstOrDefault(s => s.Stage == stage);
        if (found is null)
        {
            found = new WizardStageResult { Stage = stage };
            Stages.Add(found);
            Stages.Sort((a, b) => a.Stage.CompareTo(b.Stage));
        }

        return found;
    }
}

// Этап упал так, что дальше идти нельзя. Мастер ловит его, помечает этап Failed и пишет итог.
public sealed class WizardStageException(StageFailure failure) : Exception(failure.Message)
{
    public StageFailure Failure { get; } = failure;
}
