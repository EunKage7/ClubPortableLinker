using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClubPortableLinker;

/// <summary>
/// Профиль программы, заданный ФАЙЛОМ рядом с exe, а не кодом.
/// </summary>
/// <remarks>
/// Встроенные профили (Steam, Epic, BlueStacks…) живут в коде: добавить новую программу
/// нельзя без правки исходников и пересборки exe. Для клуба это тупик — инди-игр и
/// самописных лаунчеров больше, чем изученных платформ, и оператор должен добавлять их сам.
///
/// Файл профиля кладётся в папку «profiles» рядом с ClubPortableLinker.exe и переживает
/// обновление программы. В путях можно писать переменные окружения: %LOCALAPPDATA%,
/// %APPDATA%, %ProgramData%, %ProgramFiles(x86)%.
/// </remarks>
public sealed class ExternalAppProfile
{
    /// <summary>Имя программы — попадёт в журнал и в список профилей.</summary>
    public string Name { get; set; } = "";

    /// <summary>Пояснение для оператора (необязательно).</summary>
    public string Hint { get; set; } = "";

    /// <summary>
    /// Пути-маркеры. Профиль срабатывает, если хотя бы один из них существует НА ЭТОЙ машине
    /// И относится к тому, что сейчас собирают (иначе профиль инди-игры цеплялся бы к Steam).
    /// </summary>
    public List<string> DetectPaths { get; set; } = [];

    /// <summary>Папки, которые должны уехать в пакет. Несуществующие тихо пропускаются.</summary>
    public List<string> Folders { get; set; } = [];

    /// <summary>Ветки реестра для экспорта, полными именами: HKEY_CURRENT_USER\SOFTWARE\…</summary>
    public List<string> RegistryKeys { get; set; } = [];

    /// <summary>Чем запускать. Полный путь к exe (можно с переменными окружения).</summary>
    public string LauncherExe { get; set; } = "";

    /// <summary>Аргументы запуска. Разрешены %*, %1…%9 и %BS_INSTANCE%/%CPL_LAUNCH_ARGS%.</summary>
    public string LauncherArgs { get; set; } = "";

    /// <summary>Строки, которые допишутся в .portable\PortablePreRun.bat (выполняются перед стартом).</summary>
    public List<string> PreRunLines { get; set; } = [];

    /// <summary>Временно отключить профиль, не удаляя файл.</summary>
    public bool Disabled { get; set; }

    /// <summary>Откуда прочитан — для журнала. В файл не пишется.</summary>
    [JsonIgnore]
    public string SourceFile { get; set; } = "";
}

/// <summary>Загрузка профилей-файлов из папки «profiles» рядом с exe.</summary>
public static class ExternalProfileStore
{
    public const string DirectoryName = "profiles";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,  // оператор вправе комментировать свой файл
        AllowTrailingCommas = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Папка профилей — рядом с exe, чтобы линкер оставался переносимым.</summary>
    public static string RootPath => Path.Combine(
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
        DirectoryName);

    /// <summary>
    /// Прочитать все профили. Битый файл не роняет сборку: о нём пишем и идём дальше —
    /// иначе одна опечатка в чужом json лишала бы оператора всех остальных профилей.
    /// </summary>
    public static IReadOnlyList<ExternalAppProfile> Load(Action<string>? log = null)
    {
        var result = new List<ExternalAppProfile>();
        string root;
        try
        {
            root = RootPath;
        }
        catch
        {
            return result;
        }

        if (!Directory.Exists(root))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly).OrderBy(f => f))
        {
            ExternalAppProfile? profile;
            try
            {
                profile = JsonSerializer.Deserialize<ExternalAppProfile>(File.ReadAllText(file), JsonOptions);
            }
            catch (Exception ex)
            {
                log?.Invoke($"Профиль пропущен (не читается): {Path.GetFileName(file)} — {ex.Message}");
                continue;
            }

            if (profile is null || string.IsNullOrWhiteSpace(profile.Name))
            {
                log?.Invoke($"Профиль пропущен (нет имени): {Path.GetFileName(file)}");
                continue;
            }

            if (profile.Disabled)
            {
                continue;
            }

            profile.SourceFile = file;
            result.Add(profile);
        }

        return result;
    }

    /// <summary>Записать профиль в папку профилей и вернуть путь к файлу.</summary>
    public static string Save(ExternalAppProfile profile, string? fileName = null)
    {
        Directory.CreateDirectory(RootPath);
        var name = fileName ?? SafeFileName(profile.Name) + ".json";
        var path = Path.Combine(RootPath, name);
        File.WriteAllText(path, JsonSerializer.Serialize(profile, JsonOptions));
        return path;
    }

    /// <summary>Раскрыть %ПЕРЕМЕННЫЕ% и привести путь к полному виду. Пустая строка — если путь битый.</summary>
    public static string ExpandPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(raw.Trim()).Trim('"');
            return string.IsNullOrWhiteSpace(expanded) ? "" : Path.GetFullPath(expanded).TrimEnd('\\');
        }
        catch
        {
            return ""; // «C:\«кавычки»» и прочий мусор из чужого файла не должен ронять сборку
        }
    }

    private static string SafeFileName(string name)
    {
        var safe = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c).ToArray());
        return string.IsNullOrWhiteSpace(safe) ? "profile" : safe.Trim();
    }
}
