using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace ClubPortableLinker;

// Настоящие руки мастера: всё, что трогает систему. Логики маршрута тут нет (она в PortWizard),
// только «как»: распознать установщик, дождаться всего дерева его процессов, найти, что он
// поставил, запустить и закрыть программу, собрать, проверить, отрепетировать.
public sealed class WizardBackend : IWizardBackend
{
    // «Остановить мастер» прерывает и ожидание окна в репетиции: снятое она вернёт сама.
    public CancellationToken Cancellation { get; init; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public bool IsAdmin()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    // Игровой диск ищем по содержимому, а не по букве: в клубе она плавает (USB-диск, флешка
    // Ventoy, переподключение). Пакеты в \Programs — самый сильный признак, папки игр — следующий.
    // Съёмный диск без этих признаков (флешка) игровым не считаем никогда.
    public string? FindGamesDisk()
    {
        var system = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var best = (Root: (string?)null, Score: long.MinValue);
        foreach (var drive in SafeDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable) ||
                    string.Equals(drive.Name, system, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var root = drive.RootDirectory.FullName;
                long score = 0;
                var programs = Path.Combine(root, "Programs");
                if (Directory.Exists(programs) && SafeDirs(programs).Any(ConfigStore.HasHiddenManifest))
                {
                    score += 1000;
                }
                else if (Directory.Exists(programs))
                {
                    score += 300;
                }

                if (new[] { "Games", "OnlineGames", "Игры" }.Any(f => Directory.Exists(Path.Combine(root, f))))
                {
                    score += 500;
                }

                if (drive.DriveType == DriveType.Removable && score == 0)
                {
                    continue;
                }

                if (drive.DriveType == DriveType.Fixed)
                {
                    score += 100;
                }

                // Равные по признакам — где больше места (в ГБ, чтобы не перебить признаки).
                score += Math.Min(drive.AvailableFreeSpace / (1024L * 1024 * 1024), 99);
                if (score > best.Score)
                {
                    best = (root, score);
                }
            }
            catch
            {
                // недоступный диск — просто не кандидат
            }
        }

        return best.Root;
    }

    public long FreeBytes(string root)
    {
        try
        {
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return 0;
        }
    }

    public string WorkFolder(string gamesDisk, string key)
    {
        var folder = Path.Combine(gamesDisk, "Programs", PortWizard.WorkRoot, key);
        Directory.CreateDirectory(folder);
        try
        {
            // Скрытая: в списке пакетов клуба служебной папке мастера делать нечего.
            var root = new DirectoryInfo(Path.Combine(gamesDisk, "Programs", PortWizard.WorkRoot));
            root.Attributes |= FileAttributes.Hidden;
        }
        catch
        {
        }

        return folder;
    }

    // ---------- что за вход ----------

    public (WizardInputKind Kind, InstallerFamily Family, string? ProductName) Classify(string path)
    {
        if (Directory.Exists(path))
        {
            return (WizardInputKind.Folder, InstallerFamily.Unknown, null);
        }

        var ext = Path.GetExtension(path).ToLowerInvariant();
        string? product = null;
        string description = "";
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            product = string.IsNullOrWhiteSpace(info.ProductName) ? null : info.ProductName.Trim();
            description = $"{info.FileDescription} {info.Comments} {info.InternalName} {info.OriginalFilename}";
        }
        catch
        {
        }

        if (ext == ".msi")
        {
            return (WizardInputKind.Installer, InstallerFamily.Msi, product);
        }

        var family = DetectFamily(path);
        if (family != InstallerFamily.Unknown || LooksLikeInstaller(Path.GetFileName(path) + " " + description))
        {
            return (WizardInputKind.Installer, family, product);
        }

        return (WizardInputKind.InstalledExe, InstallerFamily.Unknown, product);
    }

    internal static bool LooksLikeInstaller(string text) =>
        System.Text.RegularExpressions.Regex.IsMatch(text, @"(?i)(setup|install|bootstrap|web.?installer)");

    // Сигнатуры упаковщиков. Читаем начало и конец файла: маркеры NSIS/Inno лежат в манифесте
    // и ресурсах (начало), у части сборок — в оверлее (конец). Весь файл не читаем: веб-
    // установщики бывают по 2 ГБ.
    internal static InstallerFamily DetectFamily(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            const int window = 8 * 1024 * 1024;
            var head = new byte[(int)Math.Min(window, stream.Length)];
            _ = stream.Read(head, 0, head.Length);
            var tail = Array.Empty<byte>();
            if (stream.Length > window)
            {
                stream.Seek(-Math.Min(window, stream.Length - window), SeekOrigin.End);
                tail = new byte[(int)Math.Min(window, stream.Length - window)];
                _ = stream.Read(tail, 0, tail.Length);
            }

            return DetectFamily(head, tail);
        }
        catch
        {
            return InstallerFamily.Unknown;
        }
    }

    internal static InstallerFamily DetectFamily(byte[] head, byte[] tail)
    {
        bool Has(string marker) => Contains(head, marker) || Contains(tail, marker);
        if (Has("Inno Setup") || Has("InnoSetupLdrWindow"))
        {
            return InstallerFamily.Inno;
        }

        if (Has("Nullsoft.NSIS") || Has("NullsoftInst") || Has("Nullsoft Install System"))
        {
            return InstallerFamily.Nsis;
        }

        if (Has("InstallShield"))
        {
            return InstallerFamily.InstallShield;
        }

        if (Has("SquirrelSetup") || Has("Squirrel.Windows"))
        {
            return InstallerFamily.Squirrel;
        }

        return InstallerFamily.Unknown;
    }

    private static bool Contains(byte[] data, string marker)
    {
        var pattern = Encoding.ASCII.GetBytes(marker);
        return data.AsSpan().IndexOf(pattern) >= 0;
    }

    // Качаем в рабочую папку мастера на игровом диске, а не в %TEMP%: после отката C: файла
    // там уже нет, и --resume не мог запустить установщик снова.
    public string Download(string url, string nameHint, string folder, Action<string> log)
    {
        var uri = new Uri(url);
        Directory.CreateDirectory(folder);
        var fileName = Path.GetFileName(uri.LocalPath);
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(Path.GetExtension(fileName)))
        {
            fileName = PortWizard.SafeName(nameHint) + "-installer.exe";
        }

        var target = Path.Combine(folder, PackageOps.SafeFileName(fileName));
        log("Скачиваю установщик: " + uri);
        PackageOps.DownloadTo(uri, target, TimeSpan.FromSeconds(60), log);
        log("Установщик скачан: " + target);
        return target;
    }

    // Главная папка программы по её exe: поднимаемся до папки, которая лежит прямо в известном
    // корне (Program Files, AppData…). Вендорная обёртка («Electronic Arts\EA Desktop») —
    // берём вторую ступень, иначе соседние продукты вендора уехали бы в чужой пакет.
    public string MainFolderFor(string exeOrFolder)
    {
        var start = Directory.Exists(exeOrFolder) ? exeOrFolder : Path.GetDirectoryName(exeOrFolder)!;
        start = Path.GetFullPath(start).TrimEnd('\\');

        foreach (var launcher in LauncherCatalog.All)
        {
            var located = LauncherCatalog.TryLocate(launcher);
            if (located is not null && (Same(located, start) || Under(start, located)))
            {
                return located;
            }
        }

        foreach (var root in KnownRoots())
        {
            if (!Under(start, root))
            {
                continue;
            }

            var rest = start[(root.TrimEnd('\\').Length + 1)..].Split('\\');
            var first = Path.Combine(root, rest[0]);
            if (rest.Length >= 2 && (IsSharedContainer(first) || IsVendorWrapper(first)))
            {
                return Path.Combine(first, rest[1]);
            }

            return first;
        }

        return ProgramFolderOutsideRoots(start, HasTopExe, CountProducts);
    }

    // Не в известном корне (C:\RAGEMP, D:\Games\Foo). Раньше брали верхний уровень диска:
    // программа с рабочего стола давала «C:\Users», игра — «D:\Games», и мастер закрывал все
    // процессы под этой папкой. Идём сверху вниз: общие папки пропускаем, первая за ними и есть
    // программа. Незнакомый верхний уровень (C:\Foo, D:\Клуб) считаем программой, если в нём есть
    // её exe или дальше идёт техническая папка (C:\Foo\bin\foo.exe: взять только bin — потерять
    // C:\Foo\data). Глубже спускаемся, только когда внутри лежат несколько программ.
    internal static string ProgramFolderOutsideRoots(string start, Func<string, bool> hasExe, Func<string, int> countProducts)
    {
        var drive = Path.GetPathRoot(start)!;
        var current = drive;
        var chain = new List<string>();
        foreach (var part in start[drive.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            chain.Add(current);
        }

        var own = chain.SkipWhile(IsSharedContainer).ToList();
        if (own.Count == 0)
        {
            return start;   // сама общая папка — мастер откажется с объяснением
        }

        if (own.Count < chain.Count)
        {
            return own[0];
        }

        for (var i = 0; i < own.Count - 1; i++)
        {
            if (hasExe(own[i]) || IsTechnicalFolder(own[i + 1]) || countProducts(own[i]) < 2)
            {
                return own[i];
            }
        }

        return start;
    }

    private static readonly HashSet<string> ContainerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Games", "Game", "Игры", "OnlineGames", "Online Games", "Programs", "Программы", "Launchers", "Лаунчеры",
        "Program Files", "Program Files (x86)", "ProgramData", "Common Files", "Users", "Portable", "Soft", "Software",
        "Desktop", "Downloads", "Documents", "Рабочий стол", "Загрузки", "Документы", "AppData", "Local", "LocalLow", "Roaming"
    };

    /// <summary>Общая папка, где живут разные программы: переносить или закрывать её целиком нельзя.</summary>
    internal static bool IsSharedContainer(string folder)
    {
        var full = Path.GetFullPath(folder).TrimEnd('\\');
        var parent = Path.GetDirectoryName(full);
        return parent is null
               || PortableEngine.IsDangerousRoot(full)
               || ContainerNames.Contains(Path.GetFileName(full))
               // Профиль любого пользователя: C:\Users\<имя>.
               || string.Equals(Path.GetFileName(parent), "Users", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> TechnicalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "bin32", "bin64", "binaries", "win32", "win64", "x86", "x64", "app", "launcher", "client", "system",
        "tools", "redist", "_redist", "_commonredist", "support", "resources", "data", "release", "retail", "engine"
    };

    private static bool IsTechnicalFolder(string folder) => TechnicalNames.Contains(Path.GetFileName(folder));

    // Установщик, забытый рядом с папками программ, не делает общую папку программой.
    private static bool HasTopExe(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*.exe").Any(f => !LooksLikeInstaller(Path.GetFileName(f)));
        }
        catch
        {
            return false;
        }
    }

    private static int CountProducts(string folder) =>
        SafeDirs(folder).Count(d => !IsTechnicalFolder(d) && SafeHasExe(d));

    internal static IEnumerable<string> KnownRoots()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        };
        // Длинные первыми: LocalAppData\Programs раньше LocalAppData.
        return roots.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(r => r.Length);
    }

    // Обёртка вендора: в ней 2+ подпапки, и каждая сама похожа на продукт (есть exe).
    private static bool IsVendorWrapper(string folder)
    {
        try
        {
            if (Directory.EnumerateFiles(folder, "*.exe").Any())
            {
                return false;
            }

            return SafeDirs(folder).Count(d => SafeHasExe(d)) >= 2;
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeHasExe(string folder)
    {
        try
        {
            return AutoPortableBuilder.SafeEnumerateExe(folder).Take(1).Any();
        }
        catch
        {
            return false;
        }
    }

    public string? FindMainExe(string mainFolder, string name)
    {
        foreach (var launcher in LauncherCatalog.All.Where(l => l.MarkerFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            var candidate = Path.Combine(mainFolder, launcher.MarkerFile);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return AutoPortableBuilder.FindBestLauncher([mainFolder], AutoPortableBuilder.BuildTokens(name, mainFolder), _ => { });
    }

    // Опознать лаунчер: сначала по папке (каталог и рецепты знают, где он живёт), потом по
    // точному имени. Подстроку не берём: «App» не должен приписать программе чужой режим.
    public LauncherVerdict? Decide(string name, string? folder, InImageAnswer inImage)
    {
        var recipes = ModeDecider.LoadRecipes();
        if (inImage == InImageAnswer.Unknown)
        {
            inImage = ModeDecider.ParseInImage(LinkerSettings.Load().LaunchersInImage);
        }

        if (!string.IsNullOrWhiteSpace(folder))
        {
            foreach (var launcher in LauncherCatalog.All)
            {
                var dirs = launcher.DefaultDirs.Append(LauncherCatalog.TryLocate(launcher) ?? "").Where(d => d.Length > 0);
                if (dirs.Any(d => Same(d, folder) || Under(folder, d) || Under(d, folder) && IsVendorChild(d, folder)))
                {
                    return ModeDecider.Decide(launcher, inImage, recipes, folder);
                }
            }

            foreach (var recipe in recipes)
            {
                var dirs = recipe.InstallDirs.Select(Environment.ExpandEnvironmentVariables);
                if (dirs.Any(d => Same(d, folder) || Under(folder, d)))
                {
                    return ModeDecider.Decide(recipe, inImage, folder);
                }
            }
        }

        var (known, byRecipe, _) = ModeDecider.Resolve(name, LauncherCatalog.All, recipes);
        var exact = known is not null && (Same2(known.Name, name) || Same2(known.Id, name)) ? known : null;
        if (exact is not null)
        {
            return ModeDecider.Decide(exact, inImage, recipes, folder);
        }

        if (byRecipe is not null && (Same2(byRecipe.Name, name) || Same2(byRecipe.Id, name) ||
                                     byRecipe.Aliases.Any(a => Same2(a, name))))
        {
            return ModeDecider.Decide(byRecipe, inImage, folder);
        }

        return null;
    }

    private static bool IsVendorChild(string child, string parent) =>
        Path.GetDirectoryName(child.TrimEnd('\\')) is { } p && Same(p, parent);

    // ---------- установка ----------

    public void CaptureSnapshots(string fsPath, string regPath, Action<string> log)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(fsPath)!);
        var fs = AutoPortableBuilder.CaptureSnapshot(log);
        SaveJson(fsPath, fs);
        var reg = RegistryGameCollector.Capture(log);
        SaveJson(regPath, reg);
    }

    public IInstallerRun StartInstaller(string path, InstallerFamily family, bool silent, Action<string> log)
    {
        string file, args;
        if (family == InstallerFamily.Msi)
        {
            file = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
            args = $"/i \"{path}\"" + (silent ? " /qb /norestart" : "");
        }
        else
        {
            file = path;
            args = !silent ? "" : family switch
            {
                InstallerFamily.Nsis => "/S",
                InstallerFamily.Inno => "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-",
                _ => ""
            };
        }

        log($"Запускаю установщик: {Path.GetFileName(path)} {args}".TrimEnd());
        return InstallerRun.Start(file, args, path, log, Cancellation);
    }

    public (string MainFolder, IReadOnlyList<string> NewFolders)? FindInstalled(string fsSnapshotPath, string nameHint, IReadOnlyCollection<string> startedExes, Action<string> log)
    {
        var before = LoadJson<InstallSnapshot>(fsSnapshotPath)
                     ?? throw new InvalidOperationException("Снимок «до установки» не читается: " + fsSnapshotPath);
        var skipped = new List<string>();
        var changed = AutoPortableBuilder.DetectChangedDirectories(before, AutoPortableBuilder.BuildTokens(nameHint, ""), log, skipped);
        var all = changed.Concat(skipped).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (all.Count == 0)
        {
            return null;
        }

        // Установщик сам запустил программу отсюда — папка наша, даже если зовётся иначе, чем он
        // (новый Epic: установщик «eglv2», программа в Local\Epic Games).
        foreach (var folder in skipped.Where(f => startedExes.Any(exe => Under(exe, f))))
        {
            log($"  папка программы: {folder} (установщик запустил её отсюда)");
            changed.Add(folder);
        }

        var main = PickMainFolder(all, nameHint, startedExes);
        return main is null ? null : (main, changed);
    }

    // Главная папка новой программы: где лежит её exe. Откуда установщик запустил программу —
    // решающий признак, затем Program Files, затем
    // %LOCALAPPDATA%\Programs (Electron/Squirrel), затем совпадение с именем.
    internal static string? PickMainFolder(IReadOnlyCollection<string> folders, string nameHint, IReadOnlyCollection<string>? startedExes = null)
    {
        var pf = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        var localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        var tokens = AutoPortableBuilder.BuildTokens(nameHint, "");
        return folders
            .Where(SafeHasExe)
            .Select(f => (Folder: f, Score:
                (startedExes?.Any(exe => Under(exe, f)) == true ? 200 : 0) +
                (pf.Any(r => Under(f, r)) ? 100 : 0) +
                (Under(f, localPrograms) ? 60 : 0) +
                (tokens.Any(t => Path.GetFileName(f).Contains(t, StringComparison.OrdinalIgnoreCase)) ? 40 : 0)))
            .OrderByDescending(x => x.Score)
            // Поровну (рядом ставилась другая программа в Program Files) — решает имя, а не длина пути.
            .ThenByDescending(x => tokens.Any(t => Path.GetFileName(x.Folder).Contains(t, StringComparison.OrdinalIgnoreCase)))
            .ThenBy(x => x.Folder.Length)
            .Select(x => x.Folder)
            .FirstOrDefault();
    }

    // ---------- процессы ----------

    public IReadOnlyList<string> BusyProcesses(IReadOnlyCollection<string> folders)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, path) in ProcessesUnder(folders))
        {
            names.Add(Path.GetFileName(path));
        }

        foreach (var folder in folders)
        {
            foreach (var holder in LockingProcesses.FindForFolder(folder))
            {
                names.Add(holder.Name);
            }
        }

        return [.. names];
    }

    // Закрыть по-хорошему (окно получает WM_CLOSE — лаунчер успевает сохранить настройки и
    // токен входа), через 15 секунд — принудительно, всем деревом.
    public int CloseProcesses(IReadOnlyCollection<string> folders, Action<string> log) => CloseProcesses(folders, log, wholeTree: true);

    // wholeTree: false — только процессы из этих папок. Иначе вместе с лаунчером закрылись бы игра
    // и браузер, который он открыл для входа.
    internal int CloseProcesses(IReadOnlyCollection<string> folders, Action<string> log, bool wholeTree)
    {
        var targets = ProcessesUnder(folders).ToList();
        if (targets.Count == 0)
        {
            return 0;
        }

        foreach (var (pid, path) in targets)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                process.CloseMainWindow();
            }
            catch
            {
            }
        }

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && ProcessesUnder(folders).Any())
        {
            Thread.Sleep(500);
        }

        foreach (var (pid, path) in ProcessesUnder(folders))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: wholeTree);
                log($"  закрыт принудительно: {Path.GetFileName(path)} (pid {pid})");
            }
            catch
            {
            }
        }

        return targets.Count;
    }

    private static IEnumerable<(int Pid, string Path)> ProcessesUnder(IReadOnlyCollection<string> folders)
    {
        var self = Environment.ProcessId;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == self || process.Id <= 4)
                {
                    continue;
                }

                var path = RollbackDrill.ProcessPath(process.Id);
                if (path.Length > 0 && folders.Any(f => Under(path, f)))
                {
                    yield return (process.Id, path);
                }
            }
        }
    }

    public IDisposable? StartProgram(string exe, Action<string> log)
    {
        log("Первый запуск: " + exe);
        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = true
        })?.Dispose();
        return null;
    }

    // ---------- сборка ----------

    public bool PackageExists(string folder) => Directory.Exists(folder) && ConfigStore.HasHiddenManifest(folder);

    // Папка программы (или её родитель) — junction в пакет на игровом диске? Тогда возвращаем
    // корень этого пакета: ищем вверх от цели ссылки папку с манифестом.
    public string? ExistingPackageFor(string folder)
    {
        try
        {
            for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
            {
                if (!dir.Exists || !dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                var target = dir.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                for (var up = target is null ? null : new DirectoryInfo(target); up is not null; up = up.Parent)
                {
                    if (up.Exists && ConfigStore.HasHiddenManifest(up.FullName))
                    {
                        return up.FullName;
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }

    public bool FolderHasForeignData(string folder)
    {
        try
        {
            return Directory.Exists(folder) && !ConfigStore.HasHiddenManifest(folder) && Directory.EnumerateFileSystemEntries(folder).Any();
        }
        catch
        {
            return true;
        }
    }

    public PackageBuildResult BuildFromSnapshot(string fsSnapshotPath, string name, string destination, string mainFolder, Action<string> log)
    {
        var before = LoadJson<InstallSnapshot>(fsSnapshotPath)
                     ?? throw new InvalidOperationException("Снимок «до установки» не читается: " + fsSnapshotPath);
        return AutoPortableBuilder.BuildFromSnapshot(before, new AutoBuildRequest
        {
            AppName = name,
            PortableRoot = destination,
            MainFolder = mainFolder,
            ApplyAfterBuild = true,
            ApplyMode = OperationMode.All
        }, log);
    }

    public PackageBuildResult BuildFromFolder(string mainFolder, string name, string destination, Action<string> log) =>
        AutoPortableBuilder.BuildFromInstalledFolder(new AutoBuildRequest
        {
            AppName = name,
            PortableRoot = destination,
            MainFolder = mainFolder,
            ApplyAfterBuild = true,
            ApplyMode = OperationMode.All
        }, log);

    public bool ReapplyPackage(string packageFolder, Action<string> log)
    {
        var config = ConfigStore.Load(packageFolder);
        var result = PortableEngine.Execute(config.Profiles[0], new ExecutionOptions(true, OperationMode.All), log);
        return result.Success;
    }

    public IReadOnlyList<(string Name, string Url)> RuntimeNeeds(string packageFolder)
    {
        try
        {
            return [.. ConfigStore.Load(packageFolder).Profiles.SelectMany(ClubPortableLinker.RuntimeNeeds.Names).Distinct()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return [];   // подсказка, а не проверка: итог мастера из-за неё не рушим
        }
    }

    public IReadOnlyList<MovedFolder> MovedFolders(string packageFolder)
    {
        var result = new List<MovedFolder>();
        try
        {
            var config = ConfigStore.Load(packageFolder);
            foreach (var profile in config.Profiles)
            {
                foreach (var link in profile.Links)
                {
                    var target = PathTokens.Expand(link.Target, profile);
                    result.Add(new MovedFolder(PathTokens.Expand(link.Source, profile), target, FolderBytes(target)));
                }
            }
        }
        catch
        {
        }

        return result;
    }

    // Размер с потолком по числу файлов: отчёт не должен минутами считать кэш лаунчера.
    private static long FolderBytes(string folder)
    {
        long total = 0;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            var count = 0;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
            {
                total += file.Length;
                if (++count > 200_000)
                {
                    break;
                }
            }
        }
        catch
        {
        }

        return total;
    }

    public PackageVerificationReport Verify(string packageFolder) => PackageVerifier.Verify(packageFolder);

    // ---------- самопочинка и запоминание ----------

    public IProgramTrace? StartTrace(Action<string> log) => ProgramTrace.Start(log);

    public IReadOnlyList<string> FixVerify(SelfFixContext context, PackageVerificationReport report, Action<string> log) =>
        PackageSelfFix.FixVerify(context, report, log);

    public IReadOnlyList<string> FixDrill(SelfFixContext context, DrillResult drill, Action<string> log) =>
        PackageSelfFix.FixDrill(context, drill, log);

    public SelfFixResult AddWrittenFolders(SelfFixContext context, IReadOnlyCollection<string> written, Action<string> log) =>
        Guarded(() => PackageSelfFix.AddWrittenFolders(context, written, log), log);

    private static SelfFixResult Guarded(Func<SelfFixResult> action, Action<string> log)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            log("Папки программы разобрать не вышло: " + ex.Message);
            return SelfFixResult.Nothing;
        }
    }

    public bool AddFolder(string packageFolder, string folder, Action<string> log) => PackageSelfFix.TryAddFolder(packageFolder, folder, log);

    public FootprintReport? Explore(string mainFolder, string name, Action<string> log)
    {
        try
        {
            return ProgramFootprint.Analyze(mainFolder, name, log);
        }
        catch (Exception ex)
        {
            log("Разведка не удалась: " + ex.Message);
            return null;
        }
    }

    public RecipeLearner.Result LearnRecipe(string packageFolder, FootprintReport footprint, Action<string> log)
    {
        try
        {
            return RecipeLearner.Learn(ConfigStore.Load(packageFolder).Profiles[0], footprint, RecipeStore.All);
        }
        catch (Exception ex)
        {
            // Пакет готов и проверен; рецепт — удобство на будущее, ронять из-за него нечего.
            return new RecipeLearner.Result(null, "Рецепт не сохранён: " + ex.Message);
        }
    }

    public (DrillResult Result, string? Screenshot) Drill(string packageFolder, string? regSnapshotPath, Action<string> log)
    {
        var result = RollbackDrill.Run(packageFolder, apply: true, stopAfter: true, log, new DrillOptions
        {
            CleanPc = true,
            Cancel = Cancellation,
            RegSnapshotPath = regSnapshotPath is not null && File.Exists(regSnapshotPath) ? regSnapshotPath : null
        });
        var shot = Path.Combine(ConfigStore.ResolvePortableRoot(packageFolder), ConfigStore.PortableDirectoryName, "Drill", "launch.png");
        return (result, File.Exists(shot) ? shot : null);
    }

    // ---------- файлы ----------

    public void SaveJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Атомарно: обрыв питания посреди записи не должен оставить битое состояние мастера.
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    public T? LoadJson<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;
        }
        catch
        {
            return null;
        }
    }

    public void KeepRegSnapshot(string regSnapshotPath, string packageFolder)
    {
        var target = Path.Combine(ConfigStore.ResolvePortableRoot(packageFolder), ConfigStore.PortableDirectoryName, "install-reg-snapshot.json");
        File.Copy(regSnapshotPath, target, overwrite: true);
    }

    public void DeleteFolder(string folder)
    {
        // Только папку мастера внутри \Programs\.cpl-wizard\ — защита от промаха пути.
        var full = Path.GetFullPath(folder);
        if (!full.Contains(@"\" + PortWizard.WorkRoot + @"\", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Directory.Delete(full, recursive: true);
    }

    // Незаконченные портирования на всех дисках — для --resume и кнопки «Продолжить прерванное».
    public static IReadOnlyList<(string Folder, WizardState State)> FindUnfinished()
    {
        var found = new List<(string, WizardState, DateTime)>();
        var backend = new WizardBackend();
        foreach (var drive in SafeDrives().Where(d => { try { return d.IsReady; } catch { return false; } }))
        {
            var root = Path.Combine(drive.RootDirectory.FullName, "Programs", PortWizard.WorkRoot);
            foreach (var folder in SafeDirs(root))
            {
                var file = Path.Combine(folder, PortWizard.StateFileName);
                if (backend.LoadJson<WizardState>(file) is { } state)
                {
                    found.Add((folder, state, File.GetLastWriteTimeUtc(file)));
                }
            }
        }

        return found.OrderByDescending(f => f.Item3).Select(f => (f.Item1, f.Item2)).ToList();
    }

    // ---------- мелочи ----------

    private static IEnumerable<DriveInfo> SafeDrives()
    {
        try
        {
            return DriveInfo.GetDrives();
        }
        catch
        {
            return [];
        }
    }

    private static IEnumerable<string> SafeDirs(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.GetDirectories(folder) : [];
        }
        catch
        {
            return [];
        }
    }

    internal static bool Under(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        try
        {
            return Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static bool Same(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool Same2(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

// Установщик в Job object. Зачем: половина установщиков — это распаковщик, который запускает
// настоящий setup.exe и тут же выходит. Ждать только первый процесс — значит начать сборку
// посреди установки. Все потомки попадают в job автоматически, и мы ждём, пока в нём не
// останется никого (или только сама программа, запущенная галочкой «Запустить после установки»).
internal sealed class InstallerRun : IInstallerRun
{
    private readonly IntPtr _job;
    private readonly Process _root;
    private readonly string _installerPath;
    private readonly List<string> _leftovers = [];

    public int? ExitCode { get; private set; }
    public IReadOnlyList<string> LeftoverExes => _leftovers;

    /// <summary>«Остановить» в мастере: сам установщик не трогаем, только перестаём его ждать.</summary>
    public CancellationToken Cancellation { get; init; }

    private InstallerRun(IntPtr job, Process root, string installerPath)
    {
        _job = job;
        _root = root;
        _installerPath = installerPath;
    }

    public static InstallerRun Start(string file, string args, string installerPath, Action<string> log, CancellationToken cancellation = default)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = file,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? Environment.CurrentDirectory,
                UseShellExecute = false
            }
        };

        try
        {
            process.Start();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 740)
        {
            // ERROR_ELEVATION_REQUIRED: линкер почему-то не от админа — пусть Windows спросит сама.
            process = Process.Start(new ProcessStartInfo { FileName = file, Arguments = args, UseShellExecute = true, Verb = "runas" })
                      ?? throw new InvalidOperationException("Установщик не запустился.");
        }

        if (job != IntPtr.Zero && !AssignProcessToJobObject(job, process.Handle))
        {
            log("  (не удалось следить за дочерними процессами установщика — жду только основной)");
        }

        return new InstallerRun(job, process, installerPath) { Cancellation = cancellation };
    }

    public bool WaitForExit(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var aloneSince = (DateTime?)null;
        while (DateTime.UtcNow < deadline)
        {
            Cancellation.ThrowIfCancellationRequested();
            if (_root.HasExited)
            {
                ExitCode ??= SafeExitCode();
                var alive = JobPids().Where(pid => pid != _root.Id).Select(pid => (Pid: pid, Path: RollbackDrill.ProcessPath(pid)))
                    .Where(p => p.Path.Length > 0).ToList();
                if (alive.Count == 0)
                {
                    return true;
                }

                // Остались только процессы, не похожие на установщик (не из TEMP, не setup/msiexec/
                // unins) — это запущенная программа. Даём 10 секунд, чтобы не принять за неё
                // промежуточный шаг установщика.
                if (alive.All(p => !LooksLikeInstallerProcess(p.Path)))
                {
                    aloneSince ??= DateTime.UtcNow;
                    if (DateTime.UtcNow - aloneSince > TimeSpan.FromSeconds(10))
                    {
                        _leftovers.AddRange(alive.Select(p => p.Path).Distinct(StringComparer.OrdinalIgnoreCase));
                        return true;
                    }
                }
                else
                {
                    aloneSince = null;
                }
            }

            Thread.Sleep(1000);
        }

        return false;
    }

    private bool LooksLikeInstallerProcess(string path)
    {
        var temp = Path.GetTempPath();
        return WizardBackend.Under(path, temp) || WizardBackend.Same(path, _installerPath) ||
               WizardBackend.LooksLikeInstaller(Path.GetFileName(path)) ||
               Path.GetFileName(path).StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
               Path.GetFileName(path).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) ||
               // Squirrel (Discord и прочие Electron): установку ведёт Update.exe из папки программы.
               Path.GetFileName(path).Equals("Update.exe", StringComparison.OrdinalIgnoreCase);
    }

    private int? SafeExitCode()
    {
        try
        {
            return _root.ExitCode;
        }
        catch
        {
            return null;
        }
    }

    private List<int> JobPids()
    {
        var result = new List<int>();
        if (_job == IntPtr.Zero)
        {
            return result;
        }

        // JOBOBJECT_BASIC_PROCESS_ID_LIST: два uint + массив ULONG_PTR.
        const int max = 512;
        var size = 8 + IntPtr.Size * max;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buffer, 0, max);
            if (!QueryInformationJobObject(_job, 3, buffer, size, out _))
            {
                return result;
            }

            var count = Marshal.ReadInt32(buffer, 4);
            for (var i = 0; i < count && i < max; i++)
            {
                result.Add((int)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    public void Dispose()
    {
        _root.Dispose();
        // Job без KILL_ON_JOB_CLOSE: закрытие хэндла процессы НЕ убивает (программа, которую
        // запустил установщик, живёт дальше — её закроет мастер по пути).
        if (_job != IntPtr.Zero)
        {
            CloseHandle(_job);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, IntPtr info, int length, out int returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
