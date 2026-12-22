using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClubPortableLinker;

/// <summary>
/// Журнал РЕАЛЬНО выполненных операций пакета (.portable\history.jsonl).
///
/// Зачем: манифест описывает, что ДОЛЖНО быть, и по нему работает --restore-package.
/// Чего он не знает — что произошло на конкретной машине: какой junction стоял на пути
/// ДО нас и куда он вёл, что уехало в _Replaced, какие ветки реестра импортированы.
/// Без этих фактов на вопрос «почему у этой машины пропали данные» ответить было нечем.
///
/// Формат — JSON Lines (одна операция = одна строка): дописывается атомарно, переживает
/// обрыв питания на бездисковой машине (битой будет максимум последняя строка) и читается
/// глазами/скриптом без парсера всего файла.
/// </summary>
public static class PackageHistory
{
    public const string FileName = "history.jsonl";

    // Пакет применяется при КАЖДОМ запуске Run.bat, т.е. журнал растёт годами. При
    // превышении лимита текущий файл уезжает в history.1.jsonl (одно поколение), а новый
    // начинается с нуля — так журнал не съедает диск клубной машины и не тормозит чтение.
    private const long MaxBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Пути кириллические (D:\Игры\...): без этого в журнале был бы нечитаемый \uXXXX.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string GetPath(string portableRoot)
    {
        return Path.Combine(
            Path.GetFullPath(portableRoot), ConfigStore.PortableDirectoryName, FileName);
    }

    /// <summary>
    /// Дописать факт в журнал. НИКОГДА не бросает: журнал — диагностика, и уронить им
    /// применение пакета (на середине переноса данных!) было бы хуже, чем его потерять.
    /// </summary>
    public static void Append(AppProfile profile, string operation, string? source = null, string? target = null, string? note = null)
    {
        try
        {
            var root = PathTokens.Expand(profile.PortableRoot, profile);
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            Append(root, new HistoryEntry
            {
                Timestamp = DateTimeOffset.UtcNow.ToString("o"),
                Operation = operation,
                Profile = profile.Name,
                Machine = SafeMachineName(),
                Source = source,
                Target = target,
                Note = note
            });
        }
        catch
        {
            // Журнал не должен мешать работе пакета ни при каких обстоятельствах.
        }
    }

    public static void Append(string portableRoot, HistoryEntry entry)
    {
        var path = GetPath(portableRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Rotate(path);

        var line = JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine;
        var bytes = new UTF8Encoding(false).GetBytes(line);

        // FileShare.ReadWrite: Run.bat применяет пакет при каждом запуске, и параллельный
        // просмотр журнала (--history) не должен ронять применение блокировкой файла.
        using var stream = new FileStream(
            path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        stream.Write(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// Прочитать журнал (старые записи первыми). Битые строки пропускаются: оборванная
    /// последняя строка после отключения питания не должна прятать весь журнал.
    /// </summary>
    public static IReadOnlyList<HistoryEntry> Read(string portableRoot, int lastCount = 0)
    {
        var path = GetPath(portableRoot);
        if (!File.Exists(path))
        {
            return [];
        }

        var entries = new List<HistoryEntry>();
        // Открываем через FileStream с FileShare.ReadWrite: File.ReadAllLines падает,
        // если пакет прямо сейчас применяется и держит файл на дозапись.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                if (JsonSerializer.Deserialize<HistoryEntry>(line, JsonOptions) is { } entry)
                {
                    entries.Add(entry);
                }
            }
            catch (JsonException)
            {
                // Обрезанная строка — пропускаем, остальной журнал остаётся полезным.
            }
        }

        if (lastCount > 0 && entries.Count > lastCount)
        {
            entries.RemoveRange(0, entries.Count - lastCount);
        }

        return entries;
    }

    private static void Rotate(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaxBytes)
            {
                return;
            }

            var previous = path + ".1";
            if (File.Exists(previous))
            {
                File.Delete(previous);
            }

            File.Move(path, previous);
        }
        catch
        {
            // Не смогли повернуть (файл занят) — продолжаем писать в текущий.
        }
    }

    private static string? SafeMachineName()
    {
        // Имя ПК — ключевое поле при разборе «у этой машины пропали данные»: пакеты
        // раздаются по клубу, и журнал внутри пакета собирает записи с разных клиентов.
        try { return Environment.MachineName; } catch { return null; }
    }
}

/// <summary>Одна строка журнала: что именно сделали с путями и когда.</summary>
public sealed class HistoryEntry
{
    /// <summary>UTC, ISO 8601. UTC, а не местное время: клубные ПК бывают с разными часовыми поясами.</summary>
    public string Timestamp { get; set; } = "";

    /// <summary>Код операции (см. HistoryOperations).</summary>
    public string Operation { get; set; } = "";

    public string Profile { get; set; } = "";

    public string? Machine { get; set; }

    /// <summary>Путь Windows, которого касалась операция.</summary>
    public string? Source { get; set; }

    /// <summary>Путь внутри пакета (или путь резервной копии).</summary>
    public string? Target { get; set; }

    public string? Note { get; set; }
}

/// <summary>Коды операций журнала — строками, чтобы старые журналы читались новыми версиями.</summary>
public static class HistoryOperations
{
    public const string ApplyStarted = "apply_started";
    public const string ApplyFinished = "apply_finished";
    public const string LinkCreated = "link_created";
    public const string LinkReplaced = "link_replaced";
    public const string EmptySourceRemoved = "empty_source_removed";
    public const string SourceMoved = "source_moved";
    public const string SourceMerged = "source_merged";
    public const string SourceBackedUp = "source_backed_up";
    public const string RegistryImported = "registry_imported";
    public const string RestoreStarted = "restore_started";
    public const string LinkRemoved = "link_removed";
    public const string RestoreMoveStarted = "restore_move_started";
    public const string DataRestored = "data_restored";
    public const string RestoreFinished = "restore_finished";

    // Репетиция отката образа: пакет намеренно «ломают» и смотрят, чинит ли себя Run.bat.
    // В журнале нужна, чтобы потом не гадать, кто снёс ссылки и ветки в этот час.
    public const string DrillStarted = "drill_started";
    public const string DrillFinished = "drill_finished";

    // Слежение поправило пакет само: что именно — в Note.
    public const string WatchFixed = "watch_fixed";
}
