using System.Text.Json;

namespace ClubPortableLinker;

public static class ConfigStore
{
    public const string PortableDirectoryName = ".portable";
    public const string ManifestFileName = "manifest.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static PortableConfig Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Путь к настройкам пустой.");
        }

        var resolvedPath = ResolveConfigPath(path);
        if (!File.Exists(resolvedPath))
        {
            // Причины разные, и действия оператора тоже разные, поэтому и говорить надо разное.
            // Раньше все три случая давали одинаковое «Файл настроек не найден»: в клубе, где
            // игровой диск регулярно отваливается, оператор шёл искать испорченный пакет вместо
            // того, чтобы воткнуть диск обратно.
            throw new FileNotFoundException(DescribeMissingPackage(path), resolvedPath);
        }

        var json = File.ReadAllText(resolvedPath);

        PortableConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<PortableConfig>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            // Оператору клуба нечего делать с текстом вида «'0xD1' is an invalid start of a
            // value. Path: $ | LineNumber: 0» — а именно его он и видел на повреждённом
            // манифесте (обрыв копирования, вырезанный антивирусом файл, правка руками).
            throw new InvalidOperationException(
                $"Манифест пакета повреждён и не читается: {resolvedPath}. "
                + "Восстановите пакет из архива или соберите заново. "
                + $"(техническая причина: {ex.Message})", ex);
        }

        if (config is null)
        {
            throw new InvalidOperationException($"Манифест пакета пустой: {resolvedPath}. Соберите пакет заново.");
        }

        // Защита от null-коллекций в манифесте ("Profiles": null, "Games": null и т.п.):
        // иначе .Count / AllLinks() бросят NRE на ручном/частичном манифесте.
        config.Profiles ??= [];
        if (config.Profiles.Count == 0)
        {
            throw new InvalidOperationException("В файле настроек нет сборок.");
        }

        // Пакет из БУДУЩЕЙ версии линкера читать нельзя: поля могли поменять смысл, а тихо
        // «понять как получится» на необратимой операции — худший вариант.
        if (config.SchemaVersion > PortableConfig.CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Пакет собран более новой версией линкера (формат {config.SchemaVersion}, эта версия понимает {PortableConfig.CurrentSchemaVersion}). " +
                "Обновите ClubPortableLinker.");
        }

        var configDirectory = ResolvePortableRootFromConfigPath(resolvedPath);
        foreach (var profile in config.Profiles)
        {
            profile.Links ??= [];
            profile.RegistryFiles ??= [];
            profile.Batches ??= [];
            profile.Games ??= [];
            foreach (var game in profile.Games)
            {
                game.Links ??= [];
                game.RegistryFiles ??= [];
                game.Batches ??= [];
            }

            profile.ConfigDirectory = configDirectory;
            // Столбец папок в Run.bat можно править руками — он главнее манифеста.
            try
            {
                RunBatLinks.Sync(profile, PathTokens.Expand(profile.PortableRoot, profile));
            }
            catch
            {
                // нечитаемый Run.bat не должен мешать открыть пакет — работаем по манифесту
            }

            ValidateProfilePaths(profile);
        }

        return config;
    }

    // Символы, которые НЕ МОГУТ встречаться в реальном пути Windows, но ломают
    // командную строку cmd: кавычка закрывает аргумент, дальше идёт своя команда.
    // Пути из манифеста попадают в `cmd /c mklink ...` и в текст Run.bat, а пакеты
    // раздаются между ПК клуба и применяются под админом — то есть манифест это
    // НЕДОВЕРЕННЫЙ ввод. Кавычкой в Source можно было выполнить произвольную команду.
    // ВАЖНО: `&`, `^`, `%` здесь НЕ запрещаем — они легальны в именах папок
    // («Tom & Jerry»), и внутри кавычек cmd их не исполняет.
    private static readonly char[] ForbiddenPathChars = ['"', '|', '<', '>', '\r', '\n', '\0'];

    private static void ValidateProfilePaths(AppProfile profile)
    {
        CheckPath(profile.Name, "имя сборки");
        CheckPath(profile.PortableRoot, "PortableRoot");

        // Пустой/ОТНОСИТЕЛЬНЫЙ PortableRoot раньше молча резолвился от ТЕКУЩЕГО каталога
        // процесса: `--apply-package` из скрипта с любым `cd` (или запуск из System32 под
        // админом) физически переносил данные приложений туда и ставил junction с C: на этот
        // каталог, возвращая 0. Требуем токен {configDir}/{portableRoot} либо абсолютный путь;
        // пустое значение приводим к папке манифеста — так же, как это делает SavePackage.
        if (string.IsNullOrWhiteSpace(profile.PortableRoot))
        {
            profile.PortableRoot = "{configDir}";
        }
        else if (!profile.PortableRoot.Contains('{') && !Path.IsPathRooted(profile.PortableRoot))
        {
            throw new InvalidOperationException(
                $"Манифест отклонён: PortableRoot «{profile.PortableRoot}» относительный. " +
                "Укажите абсолютный путь или токен {configDir} — иначе данные уедут в случайную папку.");
        }

        foreach (var link in profile.AllLinks())
        {
            CheckPath(link.Source, $"ссылка «{link.Name}» → Source");
            CheckPath(link.Target, $"ссылка «{link.Name}» → Target");
        }

        foreach (var batch in profile.AllBatches())
        {
            CheckPath(batch.Path, $"запускатель «{batch.Name}» → Path");
            CheckPath(batch.TargetExe, $"запускатель «{batch.Name}» → TargetExe");
            CheckPath(batch.WorkingDirectory, $"запускатель «{batch.Name}» → WorkingDirectory");
        }

        foreach (var registryFile in profile.AllRegistryFiles())
        {
            CheckPath(registryFile, "reg-файл");
        }
    }

    private static void CheckPath(string? value, string what)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        var index = value.IndexOfAny(ForbiddenPathChars);
        if (index >= 0)
        {
            var shown = value[index] switch
            {
                '\r' => "\\r",
                '\n' => "\\n",
                '\0' => "\\0",
                var c => c.ToString()
            };
            throw new InvalidOperationException(
                $"Манифест отклонён: в поле «{what}» есть недопустимый символ «{shown}». " +
                "В путях Windows он невозможен — вероятно, пакет подделан. Применение отменено.");
        }
    }

    public static string GetManifestPath(string portableRoot)
    {
        return Path.Combine(Path.GetFullPath(portableRoot), PortableDirectoryName, ManifestFileName);
    }

    public static bool HasHiddenManifest(string portableRoot)
    {
        return File.Exists(GetManifestPath(portableRoot));
    }

    /// <summary>Объяснить, ПОЧЕМУ пакет не открылся: нет диска, нет папки или это не пакет.</summary>
    internal static string DescribeMissingPackage(string path)
    {
        var input = (path ?? "").Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(input))
        {
            return "Не указана папка пакета.";
        }

        try
        {
            var full = Path.GetFullPath(input);
            var root = Path.GetPathRoot(full);

            // Диск не смонтирован — самый частый случай в клубе (внешний игровой диск).
            if (!string.IsNullOrEmpty(root) && root.Length <= 3 && !Directory.Exists(root))
            {
                return $"Диск {root.TrimEnd('\\')} недоступен — проверьте, подключён ли игровой диск. Данные пакета целы, ищите их на нём.";
            }

            if (!Directory.Exists(full))
            {
                return $"Папки нет: {full}. Проверьте путь — возможно, папку переименовали или перенесли.";
            }

            return $"В папке {full} нет пакета: не найден {PortableDirectoryName}\\{ManifestFileName}. "
                + "Укажите папку, СОБРАННУЮ линкером (в ней лежит Run.bat), а не папку самой программы.";
        }
        catch
        {
            return $"Путь не годится: {input}";
        }
    }

    public static string ResolvePortableRoot(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (Directory.Exists(fullPath))
        {
            return fullPath;
        }

        return ResolvePortableRootFromConfigPath(ResolveConfigPath(path));
    }

    public static string ResolveConfigPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (Directory.Exists(fullPath))
        {
            var hiddenManifest = GetManifestPath(fullPath);
            if (File.Exists(hiddenManifest))
            {
                return hiddenManifest;
            }

            var legacyProfile = Path.Combine(fullPath, "profiles.json");
            if (File.Exists(legacyProfile))
            {
                return legacyProfile;
            }

            return hiddenManifest;
        }

        // Путь не существует. Раньше он считался путём к ФАЙЛУ манифеста, и корнем пакета
        // становился его родитель: указал «C:\нет-такой-папки» — линкер молча брал «C:\».
        // В сообщениях это выглядело как «в папке C:\ нет пакета» (оператор такого не вводил),
        // а команды, которые пишут манифест, работали бы не с тем каталогом.
        // Ключ --package задаёт ПАПКУ пакета, поэтому так и трактуем — кроме явного .json.
        if (!fullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return GetManifestPath(fullPath);
        }

        return fullPath;
    }

    public static string SavePackage(string portableRoot, PortableConfig config)
    {
        var root = Path.GetFullPath(portableRoot);
        var portableMeta = Path.Combine(root, PortableDirectoryName);
        Directory.CreateDirectory(portableMeta);

        try
        {
            var attributes = File.GetAttributes(portableMeta);
            File.SetAttributes(portableMeta, attributes | FileAttributes.Hidden);
        }
        catch
        {
            // Скрытый атрибут не критичен (FAT/сеть/гонка могут бросить) — не валим Save.
        }

        // Штампуем версию формата — по ней будущие версии поймут, что перед ними.
        config.SchemaVersion = PortableConfig.CurrentSchemaVersion;

        foreach (var profile in config.Profiles)
        {
            profile.ConfigDirectory = root;
            if (string.IsNullOrWhiteSpace(profile.PortableRoot))
            {
                profile.PortableRoot = "{configDir}";
            }

            // Версия запускателя — только тем, у кого отметки ещё нет: принятие обновления
            // отдельной командой (--accept-launcher), а не любым сохранением.
            LauncherStamps.EnsureStamped(profile);
        }

        // Атомарная запись: пишем во временный файл и заменяем — обрыв питания
        // на бездисковой машине не оставит обрезанный/битый manifest.json.
        var manifestPath = Path.Combine(portableMeta, ManifestFileName);
        // Уникальный temp на запись — иначе два одновременных Save через общий
        // manifest.json.tmp могли затереть данные друг друга.
        var tempPath = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(config, JsonOptions));
            File.Move(tempPath, manifestPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) { try { File.Delete(tempPath); } catch { } }
        }

        // Манифест записали мы сами — его сумма в контроле целостности должна это знать.
        PackageIntegrity.RefreshEntry(root, manifestPath);
        return manifestPath;
    }

    public static void WriteSample(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(CreateSample(), JsonOptions));
    }

    public static PortableConfig CreateSample()
    {
        return new PortableConfig
        {
            Profiles =
            [
                new AppProfile
                {
                    Name = "BlueStacks",
                    PortableRoot = @"{configDir}",
                    Links =
                    [
                        new LinkRule
                        {
                            Name = "BlueStacks program files",
                            Source = @"C:\Program Files\BlueStacks_nxt",
                            Target = @"{portableRoot}\ProgramFiles\BlueStacks_nxt",
                        },
                        new LinkRule
                        {
                            Name = "BlueStacks ProgramData",
                            Source = @"C:\ProgramData\BlueStacks_nxt",
                            Target = @"{portableRoot}\ProgramData\BlueStacks_nxt",
                        },
                        new LinkRule
                        {
                            Name = "BlueStacks user data",
                            Source = @"%LOCALAPPDATA%\BlueStacks",
                            Target = @"{portableRoot}\UserData\BlueStacks",
                        }
                    ],
                    RegistryFiles =
                    [
                        @"{appDir}\Profiles\BlueStacks\Regs\install.reg"
                    ],
                    Batches =
                    [
                        new BatchRule
                        {
                            Name = "Run BlueStacks",
                            Path = @"{portableRoot}\RunBlueStacks.bat",
                            TargetExe = @"C:\Program Files\BlueStacks_nxt\HD-Player.exe",
                            Arguments = "",
                            WorkingDirectory = @"C:\Program Files\BlueStacks_nxt"
                        }
                    ]
                },

                // Платформа-лаунчер + вложенные игры. Сам RSI Launcher — это оболочка,
                // а игра (Star Citizen) ставится уже внутри него и имеет свои папки/.exe.
                // Каждая игра — отдельный GameModule: её можно включить/выключить, не трогая
                // остальные, и все данные лежат внутри одного portable-корня платформы.
                new AppProfile
                {
                    Name = "RSI Launcher",
                    PortableRoot = @"{configDir}",
                    KeepBackups = false,
                    Links =
                    [
                        new LinkRule
                        {
                            Name = "RSI Launcher program files",
                            Source = @"%ProgramFiles%\Roberts Space Industries\RSI Launcher",
                            Target = @"{portableRoot}\Launcher\RSI Launcher",
                        },
                        new LinkRule
                        {
                            Name = "RSI Launcher user data",
                            Source = @"%AppData%\rsilauncher",
                            Target = @"{portableRoot}\Launcher\rsilauncher",
                        }
                    ],
                    Games =
                    [
                        new GameModule
                        {
                            Name = "Star Citizen",
                            Enabled = true,
                            Links =
                            [
                                new LinkRule
                                {
                                    Name = "Star Citizen LIVE",
                                    Source = @"%ProgramFiles%\Roberts Space Industries\StarCitizen\LIVE",
                                    Target = @"{portableRoot}\Games\StarCitizen\LIVE",
                                }
                            ],
                            Batches =
                            [
                                new BatchRule
                                {
                                    Name = "Run RSI Launcher",
                                    Path = @"{portableRoot}\RunStarCitizen.bat",
                                    TargetExe = @"%ProgramFiles%\Roberts Space Industries\RSI Launcher\RSI Launcher.exe"
                                }
                            ]
                        }
                    ]
                }
            ]
        };
    }

    private static string ResolvePortableRootFromConfigPath(string configPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        if (string.Equals(Path.GetFileName(directory), PortableDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetDirectoryName(directory)!;
        }

        return directory;
    }
}
