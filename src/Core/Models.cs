using System.Text.Json.Serialization;

namespace ClubPortableLinker;

public sealed class PortableConfig
{
    // Версия формата манифеста. Формат уже переживал миграции (Run.cmd→Run.bat, вырезанные
    // Kind/MoveExisting), и определять «какой версией собран пакет» приходилось по косвенным
    // признакам. Теперь: 0 (поля нет) — пакет старой версии, читаем как есть; больше текущей —
    // честная ошибка вместо непредсказуемого поведения.
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; }

    public List<AppProfile> Profiles { get; set; } = [];

    public AppProfile FindProfile(string name)
    {
        // Profiles может быть null, если manifest правили вручную ("Profiles": null) —
        // даём понятную ошибку вместо NullReferenceException.
        if (Profiles is null || Profiles.Count == 0)
        {
            throw new InvalidOperationException($"Сборка не найдена: {name} (в пакете нет сборок).");
        }

        return Profiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Сборка не найдена: {name}");
    }
}

public sealed class AppProfile
{
    public string Name { get; set; } = "";
    public string PortableRoot { get; set; } = "";
    [JsonIgnore]
    public string ConfigDirectory { get; set; } = "";
    public List<LinkRule> Links { get; set; } = [];
    public List<string> RegistryFiles { get; set; } = [];
    public List<BatchRule> Batches { get; set; } = [];

    /// <summary>
    /// Игры, установленные внутри платформы-лаунчера (RSI Launcher → Star Citizen,
    /// Steam → конкретная игра, Riot → Valorant и т.д.). У каждой игры свои пути,
    /// reg-файлы и запускатели, но все они лежат внутри portable-папки платформы.
    /// </summary>
    public List<GameModule> Games { get; set; } = [];

    /// <summary>
    /// Делать резервные копии при конфликте путей. В клубной бездисковой среде
    /// система откатывается при перезагрузке, поэтому по умолчанию выключено.
    /// </summary>
    public bool KeepBackups { get; set; }

    /// <summary>
    /// Версии запускателей платформы, с которыми пакет собран или последний раз принят
    /// (--accept-launcher). Разошлась с exe на диске — проверка говорит launcher_updated.
    /// Старые пакеты поля не имеют: отметка ставится при первом сохранении манифеста.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<LauncherStamp>? LauncherStamps { get; set; }

    /// <summary>Платформа + все включённые игры как единый набор ссылок.</summary>
    public IEnumerable<LinkRule> AllLinks()
        => Links.Concat(Games.Where(g => g.Enabled).SelectMany(g => g.Links));

    public IEnumerable<string> AllRegistryFiles()
        => RegistryFiles.Concat(Games.Where(g => g.Enabled).SelectMany(g => g.RegistryFiles));

    public IEnumerable<BatchRule> AllBatches()
        => Batches.Concat(Games.Where(g => g.Enabled).SelectMany(g => g.Batches));
}

/// <summary>
/// Игра внутри платформы. Платформа — это лаунчер (RSI Launcher, Steam, Riot Client),
/// а игра ставится уже внутри него и имеет собственные папки данных, reg-файлы и .exe.
/// </summary>
public sealed class GameModule
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public List<LinkRule> Links { get; set; } = [];
    public List<string> RegistryFiles { get; set; } = [];
    public List<BatchRule> Batches { get; set; } = [];
}

public sealed class LinkRule
{
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    // Убраны как мёртвые (хвост от вырезанных symlink/hardlink): `Kind` нигде не читался
    // (CreateLink всегда делает junction), `MoveExisting` только присваивался, а решение
    // принимает ExistingSourceAction. Старые манифесты с этими полями читаются как раньше —
    // System.Text.Json молча игнорирует неизвестные свойства.
    public bool OverwriteEmptySource { get; set; } = true;
    public ExistingSourceAction ExistingSourceAction { get; set; } = ExistingSourceAction.MoveToTargetOrBackup;
}

public sealed class BatchRule
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string TargetExe { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
}

public enum OperationMode
{
    All,
    Links,
    Registry,
    Batches,
    SafeMode
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ExistingSourceAction
{
    Stop,
    MoveToTargetOrBackup,
    BackupOnly
}

public sealed record ExecutionOptions(bool Apply, OperationMode Mode);

/// <summary>
/// Операция остановлена: исходные папки держат работающие программы. Несёт их имена,
/// чтобы экран ошибки сказал «закройте Everything», а не «проверьте лог».
/// </summary>
public sealed class PackageBusyException(IReadOnlyList<string> holders)
    : InvalidOperationException(
        "Папки заняты работающими программами: " + string.Join(", ", holders))
{
    public IReadOnlyList<string> Holders { get; } = holders;
}

/// <param name="BusyHolders">
/// Программы, державшие исходные папки, если применение остановлено из-за занятости.
/// Движок ЗНАЛ их имена и печатал в журнал, но наверх отдавал только «неуспех» — и экран
/// ошибки показывал оператору «Проверьте лог» вместо «закройте Everything». Поймано на
/// живом прогоне 2026-08-29.
/// </param>
public sealed record ExecutionResult(bool Success, int Errors, IReadOnlyList<string>? BusyHolders = null)
{
    public IReadOnlyList<string> Holders => BusyHolders ?? [];
}

public sealed record PackageBuildResult(string PackageFolder, string ConfigPath, AppProfile Profile);
