using System.Security.Cryptography;
using System.Text.Json;

namespace ClubPortableLinker;

// Контроль ЦЕЛОСТНОСТИ пакета: SHA-256 манифеста и всех .reg внутри пакета.
//
// Честно о границах: это НЕ подпись. Файл контрольных сумм лежит в самом пакете и секрета в
// нём нет, поэтому подготовленный злоумышленник просто пересчитает суммы. Задача другая и
// вполне реальная для клуба: поймать ПОВРЕЖДЕНИЕ и НЕПОЛНУЮ доставку — обрезанный ZIP,
// прерванное копирование на \\SERVER, .reg, вырезанный антивирусом, ручную правку задним
// числом. Именно от этого пакеты и ломались на клиентах, проходя все зелёные проверки у сборщика.
public sealed class PackageIntegrity
{
    public string CreatedAtUtc { get; set; } = "";
    public string CreatedOnMachine { get; set; } = "";

    // 2 — под контролем ещё и скрипты .portable (PreRun, службы, Library-*.ps1): Run.bat
    // исполняет их под администратором так же, как импортирует .reg. Файлы версии 1 (без
    // поля) скриптов не знают — для них «появился новый скрипт» не считается поломкой,
    // иначе каждый старый пакет разом стал бы битым.
    public int Version { get; set; } = 1;

    public const int CurrentVersion = 2;

    // относительный путь внутри пакета -> SHA-256 (hex)
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public const string FileName = "integrity.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string GetPath(string portableRoot)
    {
        return Path.Combine(Path.GetFullPath(portableRoot), ConfigStore.PortableDirectoryName, FileName);
    }

    // Считает суммы манифеста и всех .reg пакета и пишет integrity.json.
    public static PackageIntegrity Write(string portableRoot, Action<string> log)
    {
        var root = Path.GetFullPath(portableRoot).TrimEnd('\\');
        var integrity = new PackageIntegrity
        {
            CreatedAtUtc = DateTime.UtcNow.ToString("O"),
            CreatedOnMachine = Environment.MachineName,
            Version = CurrentVersion
        };

        foreach (var file in EnumerateProtectedFiles(root, includeScripts: true))
        {
            var relative = Path.GetRelativePath(root, file);
            var hash = TryHash(file);
            if (hash is not null)
            {
                integrity.Files[relative] = hash;
            }
        }

        var path = GetPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Атомарно: обрыв записи не должен оставить обрезанный integrity.json, иначе проверка
        // на клиенте начнёт ругаться на исправный пакет.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(integrity, JsonOptions));
        File.Move(temp, path, overwrite: true);
        log($"Контрольные суммы записаны: {integrity.Files.Count} файлов ({FileName}).");
        return integrity;
    }

    // Обновить сумму ОДНОГО файла, который линкер только что записал сам (манифест после
    // SavePackage). Без этого любое штатное сохранение манифеста — галочки игр, захват reg,
    // отметки версий лаунчера — превращало исправный пакет в «Сломан: файл изменился
    // manifest.json», и снять это можно было только ручной перепечаткой. Остальные суммы
    // (.reg, скрипты) не трогаем: подмену в них проверка по-прежнему ловит.
    // Нет integrity.json или файла в нём нет — ничего не делаем (старые пакеты как были).
    public static void RefreshEntry(string portableRoot, string file, bool add = false)
    {
        try
        {
            var root = Path.GetFullPath(portableRoot).TrimEnd('\\');
            var path = GetPath(root);
            if (!File.Exists(path))
            {
                return;
            }

            var stored = JsonSerializer.Deserialize<PackageIntegrity>(File.ReadAllText(path), JsonOptions);
            var relative = Path.GetRelativePath(root, Path.GetFullPath(file));
            // add — новый скрипт самого линкера: иначе проверка приняла бы его за подложенный.
            if (stored?.Files is null || (!stored.Files.ContainsKey(relative) && !(add && stored.Version >= 2)))
            {
                return;
            }

            var hash = TryHash(file);
            if (hash is null || string.Equals(stored.Files.GetValueOrDefault(relative), hash, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Словарь из JSON регистрозависимый — пересобираем с тем же сравнением, что у класса.
            stored.Files = new Dictionary<string, string>(stored.Files, StringComparer.OrdinalIgnoreCase) { [relative] = hash };
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(stored, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // Не смогли обновить сумму — проверка честно скажет «файл изменился», это не авария.
        }
    }

    /// <summary>integrity.json для копии пакета, в которой часть файлов другая (ZIP «без входа»). null — его в пакете нет.</summary>
    internal static byte[]? For(string portableRoot, IReadOnlyDictionary<string, byte[]> changed)
    {
        var path = GetPath(Path.GetFullPath(portableRoot).TrimEnd('\\'));
        if (!File.Exists(path) || JsonSerializer.Deserialize<PackageIntegrity>(File.ReadAllText(path), JsonOptions) is not { Files: not null } stored)
        {
            return null;
        }

        stored.Files = new Dictionary<string, string>(stored.Files, StringComparer.OrdinalIgnoreCase);
        foreach (var (relative, bytes) in changed.Where(c => stored.Files.ContainsKey(c.Key)))
        {
            stored.Files[relative] = Convert.ToHexString(SHA256.HashData(bytes));
        }

        return JsonSerializer.SerializeToUtf8Bytes(stored, JsonOptions);
    }

    // Проверяет пакет. Возвращает список проблем (пустой = всё сходится).
    // Отсутствие integrity.json — не проблема: пакеты, собранные старой версией, должны
    // применяться как раньше.
    public static IReadOnlyList<string> Verify(string portableRoot, Action<string> log)
    {
        var root = Path.GetFullPath(portableRoot).TrimEnd('\\');
        var path = GetPath(root);
        if (!File.Exists(path))
        {
            return [];
        }

        PackageIntegrity? stored;
        try
        {
            stored = JsonSerializer.Deserialize<PackageIntegrity>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex)
        {
            return [$"не удалось прочитать {FileName}: {ex.Message}"];
        }

        if (stored?.Files is null || stored.Files.Count == 0)
        {
            return [];
        }

        var problems = new List<string>();
        foreach (var (relative, expected) in stored.Files)
        {
            var file = Path.Combine(root, relative);
            if (!File.Exists(file))
            {
                problems.Add($"файл пропал: {relative}");
                continue;
            }

            var actual = TryHash(file);
            if (actual is null)
            {
                problems.Add($"файл не читается: {relative}");
            }
            else if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"файл изменился: {relative}");
            }
        }

        // Новый .reg, которого не было при сборке — тоже сигнал: Run.bat импортирует папку
        // ГЛОБОМ, то есть подложенный файл выполнится под админом на каждом клиенте.
        foreach (var file in EnumerateProtectedFiles(root, includeScripts: stored.Version >= 2))
        {
            var relative = Path.GetRelativePath(root, file);
            if (!stored.Files.ContainsKey(relative))
            {
                problems.Add($"появился файл, которого не было при сборке: {relative}");
            }
        }

        if (problems.Count == 0)
        {
            log($"Целостность пакета в порядке ({stored.Files.Count} файлов).");
        }

        return problems;
    }

    /// <summary>
    /// integrity.json есть, но старой версии (скрипты .portable не под контролем). Вызывающий
    /// решает, пересчитать ли: только если по старому составу всё сходится.
    /// </summary>
    public static bool NeedsUpgrade(string portableRoot)
    {
        var path = GetPath(Path.GetFullPath(portableRoot).TrimEnd('\\'));
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<PackageIntegrity>(File.ReadAllText(path), JsonOptions);
            return stored is not null && stored.Version < CurrentVersion;
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<string> EnumerateProtectedFiles(string root, bool includeScripts)
    {
        var manifest = ConfigStore.GetManifestPath(root);
        if (File.Exists(manifest))
        {
            yield return manifest;
        }

        // Скрипты, которые Run.bat зовёт под администратором: PortablePreRun.bat,
        // ServicesPreRun.bat, Library-*.ps1 и прочие из верхнего уровня .portable.
        if (includeScripts)
        {
            var portable = Path.Combine(root, ConfigStore.PortableDirectoryName);
            if (Directory.Exists(portable))
            {
                List<string> scripts;
                try
                {
                    scripts = Directory.EnumerateFiles(portable, "*", SearchOption.TopDirectoryOnly)
                        .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".bat" or ".cmd" or ".ps1")
                        .ToList();
                }
                catch
                {
                    scripts = [];
                }

                foreach (var script in scripts)
                {
                    yield return script;
                }
            }
        }

        // Run.bat импортирует .reg рекурсивно из ТРЁХ папок (globFolders в PortableEngine),
        // а под контролем целостности была только первая. Подложенный файл в «Registry» или
        // «Reg» проходил проверку молча и выполнялся под администратором на каждом клиенте —
        // ровно та угроза, ради которой контроль целостности и заводился.
        var registryRoots = new[]
        {
            Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry"),
            Path.Combine(root, "Registry"),
            Path.Combine(root, "Reg")
        };

        foreach (var registryRoot in registryRoots)
        {
            if (!Directory.Exists(registryRoot))
            {
                continue;
            }

            IEnumerable<string> regFiles;
            try
            {
                regFiles = Directory.EnumerateFiles(registryRoot, "*.reg", SearchOption.AllDirectories).ToList();
            }
            catch
            {
                continue;
            }

            foreach (var file in regFiles)
            {
                yield return file;
            }
        }
    }

    private static string? TryHash(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return null;
        }
    }
}
