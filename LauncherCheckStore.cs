using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClubPortableLinker;

// Итог проверки лаунчера живым откатом. Лежит отдельно от рецепта (recipes\checks\<id>.json):
// копия встроенного рецепта, перекрытая оператором, теряла бы свой Library-скрипт и не получала бы
// обновлений с новым exe. Здесь только то, что проверка узнала на этом ПК.
public sealed class LauncherCheckRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    // С переменными окружения: файл подходит любому пользователю.
    public string Folder { get; set; } = "";
    public string Exe { get; set; } = "";
    public string Version { get; set; } = "";
    public string CheckedUtc { get; set; } = "";
    public string Mode { get; set; } = "full";
    public string Reason { get; set; } = "";
    public List<string> Facts { get; set; } = [];
    public List<string> Games { get; set; } = [];
    // Что надо вернуть, чтобы лаунчер снова увидел игру.
    public List<string> GameRegistry { get; set; } = [];
    public List<string> GameFiles { get; set; } = [];

    [JsonIgnore] public string ExpandedFolder => Environment.ExpandEnvironmentVariables(Folder).TrimEnd('\\');
}

public static class LauncherCheckStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true, AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Root => Path.Combine(RecipeStore.OperatorRoot, "checks");

    public static IReadOnlyList<LauncherCheckRecord> Load(string? root = null)
    {
        var result = new List<LauncherCheckRecord>();
        try
        {
            root ??= Root;
            if (!Directory.Exists(root))
            {
                return result;
            }

            foreach (var file in Directory.GetFiles(root, "*.json").Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (JsonSerializer.Deserialize<LauncherCheckRecord>(File.ReadAllText(file), Options) is { } record &&
                        record.Id.Length > 0 && ModeDecider.ParseMode(record.Mode) is not null)
                    {
                        result.Add(record);
                    }
                }
                catch
                {
                    // битый файл проверки — вердикт остаётся за рецептом
                }
            }
        }
        catch
        {
            // папка недоступна — работаем без проверок
        }

        return result;
    }

    public static string Save(LauncherCheckRecord record, string? root = null)
    {
        root ??= Root;
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, record.Id + ".json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(record, Options));
        File.Move(path + ".tmp", path, overwrite: true);
        return path;
    }

    // Папка важнее Id: у нового лаунчера Epic тот же exe и то же имя, но живёт он в другом месте и
    // знания старого к нему не относятся.
    public static LauncherCheckRecord? Find(IReadOnlyList<LauncherCheckRecord> records, string? id, string? folder)
    {
        if (!string.IsNullOrWhiteSpace(folder))
        {
            return records.FirstOrDefault(r => ProgramFootprint.IsUnder(folder, r.ExpandedFolder) ||
                                               ProgramFootprint.IsUnder(r.ExpandedFolder, folder));
        }

        return records.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Другая старшая версия — лаунчер переписали, проверке верить нельзя.</summary>
    public static bool IsStale(LauncherCheckRecord record, string? versionNow)
    {
        static string Major(string v) => new(v.Trim().TakeWhile(char.IsDigit).ToArray());
        return record.Version.Length > 0 && versionNow is { Length: > 0 } && Major(record.Version) != Major(versionNow);
    }

    public static bool IsStale(LauncherCheckRecord record) =>
        ExeNow(record) is not { } exe || IsStale(record, LauncherStamps.ReadVersion(exe));

    // Самообновляющиеся лаунчеры держат exe в папке с номером версии: после обновления он в соседней.
    private static string? ExeNow(LauncherCheckRecord record)
    {
        var path = Path.Combine(record.ExpandedFolder, record.Exe);
        if (File.Exists(path))
        {
            return path;
        }

        return Directory.Exists(record.ExpandedFolder)
            ? Directory.EnumerateFiles(record.ExpandedFolder, Path.GetFileName(record.Exe),
                    new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
    }
}