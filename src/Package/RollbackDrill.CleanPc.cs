using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ClubPortableLinker;

// Режим «чистый ПК» (--rollback-drill --clean-pc). Обычная репетиция сносит только то, что
// лежит в пакете, — и поэтому не видит класс поломок, на котором споткнулся BlueStacks:
//
//  1. Службы и драйверы. Пакет кладёт их ветку в реестр, Run.bat импортирует, но диспетчер
//     служб (SCM) про такую службу не знает до перезагрузки. На этой машине служба уже
//     зарегистрирована установщиком, поэтому репетиция её не трогала и проходила. Здесь
//     служба удаляется из SCM (sc delete) — ровно как её нет на чужом ПК.
//  2. Ключи установщика вне пакета (COM-классы движка и т.п.). Их видно только по снимку
//     реестра, сделанному ДО установки (--reg-snapshot): всё, что появилось после него и не
//     лежит в пакете, на чужом ПК отсутствует. Сносится с бэкапом и всегда возвращается.
//  3. Запуск. «Ссылки и ветки вернулись» не значит «программа работает». Здесь ждём окно
//     программы, проверяем, что процесс жив, и снимаем окно в Drill\launch.png.
public sealed record DrillOptions
{
    public bool CleanPc { get; init; }
    public string? RegSnapshotPath { get; init; }
    public int LaunchTimeoutSeconds { get; init; } = 90;

    // Отмена человеком: репетиция прерывается, снятые ссылки, ветки и службы возвращаются.
    public CancellationToken Cancel { get; init; }

    // Что происходит прямо сейчас, одной строкой для окна (с обратным отсчётом ожидания).
    public Action<string>? Progress { get; init; }
}

public static partial class RollbackDrill
{
    private static readonly string ScExePath = Path.Combine(Environment.SystemDirectory, "sc.exe");

    internal sealed record ServiceState(
        string Name, int Type, int Start, string ImagePath, string DisplayName, string ObjectName, bool WasRunning, string BackupFile);

    // Службы из .reg пакета, чей исполняемый файл лежит в путях программы. Чужие (системные)
    // службы, случайно попавшие в экспорт, не трогаем никогда.
    internal static List<string> CollectPackageServices(AppProfile profile, IReadOnlyCollection<string> programRoots)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in PortableEngine.CollectRegistryFilesForApply(profile))
        {
            string path;
            try
            {
                path = Path.GetFullPath(PathTokens.Expand(file, profile));
            }
            catch
            {
                continue;
            }

            if (!File.Exists(path))
            {
                continue;
            }

            foreach (var key in ParseReg(path).Keys)
            {
                var name = ServiceNameOf(key);
                if (name is not null)
                {
                    names.Add(name);
                }
            }
        }

        // Плюс службы, которых в пакете НЕТ, но чей exe лежит в папках программы: установщик
        // зарегистрировал их на этой машине, а на чужом ПК их не будет вовсе. Живой случай —
        // «Rockstar Service»: ветки в пакете нет, на сборочном ПК служба есть, проверка проходила.
        foreach (var name in AllServiceNames())
        {
            names.Add(name);
        }

        var result = new List<string>();
        foreach (var name in names)
        {
            var image = ReadServiceImage(name);
            if (image.Length > 0 && programRoots.Any(root => image.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(name);
            }
        }

        return result;
    }

    private static IEnumerable<string> AllServiceNames()
    {
        try
        {
            using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            return services?.GetSubKeyNames() ?? [];
        }
        catch
        {
            return [];
        }
    }

    internal static string? ServiceNameOf(string key)
    {
        var match = Regex.Match(key,
            @"^(?:HKEY_LOCAL_MACHINE|HKLM)\\SYSTEM\\(?:CurrentControlSet|ControlSet\d{3})\\Services\\([^\\]+)$",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    // Путь к exe/sys службы в обычном виде: без \??\, кавычек, аргументов и переменных.
    internal static string NormalizeImagePath(string raw)
    {
        var value = Environment.ExpandEnvironmentVariables(raw.Trim());
        // \??\C:\… и "\\?\C:\…" (GOG Galaxy) — тот же путь в служебной записи.
        value = Regex.Replace(value, """^("?)\\(?:\\\?|\?\?)\\""", "$1");

        if (value.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
        {
            value = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), value[12..]);
        }

        if (value.StartsWith('"'))
        {
            var end = value.IndexOf('"', 1);
            return end > 1 ? value[1..end] : value.Trim('"');
        }

        var exe = Regex.Match(value, @"^.+?\.(?:exe|sys|dll)", RegexOptions.IgnoreCase);
        return exe.Success ? exe.Value : value;
    }

    private static string ReadServiceImage(string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
            var raw = key?.GetValue("ImagePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
            return raw.Length == 0 ? "" : NormalizeImagePath(raw);
        }
        catch
        {
            return "";
        }
    }

    // Папки, которые считаются «программой пакета»: всё, куда ведут ссылки, и сам пакет.
    // По ним узнаём и службы пакета, и процессы, которые запустил Run.bat.
    internal static List<string> ProgramRoots(AppProfile profile, string portableRoot)
    {
        var roots = new List<string> { portableRoot.TrimEnd('\\') };
        foreach (var link in profile.AllLinks())
        {
            foreach (var raw in new[] { link.Source, link.Target })
            {
                try
                {
                    roots.Add(Path.GetFullPath(PathTokens.Expand(raw, profile)).TrimEnd('\\'));
                }
                catch
                {
                    // битый путь в манифесте — его поймает verify, здесь просто пропускаем
                }
            }
        }

        foreach (var batch in profile.AllBatches())
        {
            try
            {
                var exe = Path.GetFullPath(PathTokens.Expand(batch.TargetExe, profile));
                var dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrEmpty(dir))
                {
                    roots.Add(dir.TrimEnd('\\'));
                }
            }
            catch
            {
                // нет запускателя — нет и корня
            }
        }

        // Слишком общий корень (C:\, C:\Program Files) превратил бы в «нашу» любую службу
        // и любой процесс. Такие отсеиваем: пакет не владеет целым диском.
        var tooBroad = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        }.Where(p => p.Length > 0).Select(p => p.TrimEnd('\\')).ToList();

        return roots
            .Where(r => r.Length > 3 && !tooBroad.Contains(r, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ---- службы ----

    private static ServiceState? CaptureService(string name, string drillDir)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
            if (key is null)
            {
                return null;
            }

            var backupDir = Path.Combine(drillDir, "services");
            Directory.CreateDirectory(backupDir);
            var backup = Path.Combine(backupDir, SafeFileName(name) + ".reg");
            RunReg($"export \"HKLM\\SYSTEM\\CurrentControlSet\\Services\\{name}\" \"{backup}\" /y");

            return new ServiceState(
                name,
                Convert.ToInt32(key.GetValue("Type", 16)),
                Convert.ToInt32(key.GetValue("Start", 3)),
                key.GetValue("ImagePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "",
                key.GetValue("DisplayName", name) as string ?? name,
                key.GetValue("ObjectName", "") as string ?? "",
                QueryService(name).State == "RUNNING",
                backup);
        }
        catch
        {
            return null;
        }
    }

    internal static (bool Exists, string State) QueryService(string name)
    {
        var output = RunProcessOutput(ScExePath, $"query \"{name}\"", out var code);
        if (code != 0)
        {
            return (false, "");
        }

        // Подпись поля локализована («СОСТОЯНИЕ» на русской Windows), а само значение —
        // нет: ищем по нему, иначе служба навсегда «UNKNOWN» и не удаляется.
        var match = Regex.Match(output, @":\s*\d+\s+(RUNNING|STOPPED|START_PENDING|STOP_PENDING|PAUSED|CONTINUE_PENDING|PAUSE_PENDING)\b");
        return (true, match.Success ? match.Groups[1].Value.ToUpperInvariant() : "UNKNOWN");
    }

    // Убрать службу из SCM так, как её нет на чужом ПК. Запущенную сначала останавливаем:
    // sc delete работающей службы лишь «помечает к удалению», и Run.bat потом получит
    // ошибку 1072 вместо честного «службы нет».
    private static bool RemoveService(string name, Action<string> log)
    {
        RunProcess(ScExePath, $"stop \"{name}\"");
        for (var i = 0; i < 30 && QueryService(name).State is not ("STOPPED" or ""); i++)
        {
            Thread.Sleep(500);
        }

        var state = QueryService(name);
        if (state.Exists && state.State != "STOPPED")
        {
            log($"  служба {name} не остановилась ({state.State}) — пропускаю, иначе удаление повиснет");
            return false;
        }

        if (RunProcess(ScExePath, $"delete \"{name}\"") != 0)
        {
            log($"  служба {name}: sc delete не прошёл");
            return false;
        }

        for (var i = 0; i < 20 && QueryService(name).Exists; i++)
        {
            Thread.Sleep(250);
        }

        log($"  служба удалена из системы: {name}");
        return true;
    }

    private static void RestoreService(ServiceState service, Action<string> log)
    {
        if (!QueryService(service.Name).Exists)
        {
            var type = service.Type switch
            {
                1 => "kernel",
                2 => "filesys",
                32 or 0x120 => "share",
                _ => "own"
            };
            var start = service.Start switch
            {
                0 => "boot",
                1 => "system",
                2 => "auto",
                4 => "disabled",
                _ => "demand"
            };
            var obj = service.ObjectName.Length > 0 && type is "own" or "share"
                ? $" obj= \"{service.ObjectName}\""
                : "";
            var code = RunProcess(ScExePath,
                $"create \"{service.Name}\" type= {type} start= {start} binPath= \"{service.ImagePath.Replace("\"", "\\\"")}\" DisplayName= \"{service.DisplayName}\"{obj}");
            log(code == 0
                ? $"  служба возвращена: {service.Name}"
                : $"  СЛУЖБА НЕ ВОЗВРАЩЕНА: {service.Name} (sc create → {code}, бэкап: {service.BackupFile})");
        }

        // Остальные значения (описание, Parameters, зависимости) — из бэкапа ветки.
        if (File.Exists(service.BackupFile))
        {
            RunReg($"import \"{service.BackupFile}\"");
        }

        if (service.WasRunning && QueryService(service.Name).State != "RUNNING")
        {
            RunProcess(ScExePath, $"start \"{service.Name}\"");
        }
    }

    // ---- ключи установщика по снимку ----

    internal static List<string> InstallerKeysSinceSnapshot(
        RegistryKeySnapshot snapshot, IReadOnlyCollection<string> packageKeys, HashSet<string> current)
    {
        var fresh = current
            .Where(key => !snapshot.Keys.Contains(key))
            .Where(key => !IsSystemKey(key))
            .Where(key => !IsNoiseKey(key))
            .Where(key => !packageKeys.Any(root =>
                key.Equals(root, StringComparison.OrdinalIgnoreCase)
                || key.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return RootKeysOf(fresh);
    }

    // Ветки, которые Windows и чужие программы переписывают сами по себе. Это не след
    // установщика, и их снос шумел бы в отчёте, ничего не проверяя.
    private static bool IsNoiseKey(string key)
    {
        string[] noise =
        [
            @"\Classes\Local Settings", @"\Classes\Extensions\", @"\Classes\AppX", @"\Classes\ActivatableClasses",
            @"\Classes\PackagedCom", @"\Classes\Interface\", @"\Classes\Record\"
        ];
        return noise.Any(n => key.Contains(n, StringComparison.OrdinalIgnoreCase));
    }

    // ---- запуск программы ----

    internal sealed record LaunchProbe(bool Started, bool Alive, string Title, string ProcessPath, string Screenshot, string Detail);

    private static HashSet<int> CurrentProcessIds()
    {
        return Process.GetProcesses().Select(p =>
        {
            using (p)
            {
                return p.Id;
            }
        }).ToHashSet();
    }

    private static LaunchProbe WaitForProgramWindow(
        IReadOnlyCollection<string> roots, HashSet<int> pidsBefore, string drillDir, DrillOptions options, Action<string> log)
    {
        var timeoutSeconds = options.LaunchTimeoutSeconds;
        void Pause(int ms)
        {
            options.Cancel.WaitHandle.WaitOne(ms);
            options.Cancel.ThrowIfCancellationRequested();
        }

        // Игра часто не открывается сама, а передаёт запуск лаунчеру (Ubisoft Connect, Steam) и
        // выходит. Окно тогда принадлежит лаунчеру вне пакета, и ждать его среди «своих» бесполезно.
        var launchers = LauncherProcessNames(RecipeStore.All);
        string? handedTo = null;
        var lastAlive = DateTime.UtcNow;
        var nextLog = DateTime.UtcNow.AddSeconds(LogEverySeconds);
        var gaveUp = false;
        DateTime? launcherShown = null;
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        (IntPtr Handle, int Pid, string Title, string Path)? found = null;
        var ourProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (DateTime.UtcNow < deadline)
        {
            foreach (var window in VisibleWindows())
            {
                if (pidsBefore.Contains(window.Pid))
                {
                    continue;
                }

                var path = ProcessPath(window.Pid);
                if (path.Length == 0 || !roots.Any(root => path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                ourProcesses.Add(Path.GetFileName(path));
                found = (window.Handle, window.Pid, window.Title, path);
                break;
            }

            if (found is not null)
            {
                break;
            }

            var launcher = NewLauncher(launchers, roots, pidsBefore);
            if (launcher is not null && launcher != handedTo)
            {
                handedTo = launcher;
                log($"  игра передала запуск лаунчеру: {launcher}");
            }

            if (launcher is not null || NewProcessesUnder(roots, pidsBefore).Count > 0)
            {
                lastAlive = DateTime.UtcNow;
            }
            else if ((DateTime.UtcNow - lastAlive).TotalSeconds >= NobodyAliveSeconds)
            {
                gaveUp = true;
                break;
            }

            // Окно лаунчера держится — больше ждать нечего: вход и загрузка игры уже за человеком.
            if (handedTo is not null && NewLauncher(launchers, roots, pidsBefore, withWindow: true) is not null)
            {
                launcherShown ??= DateTime.UtcNow;
                if ((DateTime.UtcNow - launcherShown.Value).TotalSeconds >= NobodyAliveSeconds)
                {
                    break;
                }
            }
            else
            {
                launcherShown = null;
            }

            var left = Math.Max(0, (int)(deadline - DateTime.UtcNow).TotalSeconds);
            options.Progress?.Invoke(handedTo is null
                ? $"Жду окно программы, ещё до {left} с"
                : $"Игра открывается через {handedTo}, жду её окно ещё до {left} с");
            if (DateTime.UtcNow >= nextLog)
            {
                log($"  окна пока нет, жду ещё до {left} с");
                nextLog = DateTime.UtcNow.AddSeconds(LogEverySeconds);
            }

            Pause(1000);
        }

        if (found is null)
        {
            var started = NewProcessesUnder(roots, pidsBefore);
            if (handedTo is not null && started.Count == 0)
            {
                // Лаунчер с открытым окном — пакет своё дело сделал: дальше вход и сама игра за лаунчером.
                var shown = !gaveUp && NewLauncher(launchers, roots, pidsBefore, withWindow: true) is not null;
                return new LaunchProbe(true, shown, "", handedTo, "", HandoffText(handedTo, shown));
            }

            // Процесс без окна — не «открыла окно»: так выглядит и лаунчер, который завис или
            // молча ждёт недостающую службу. Раньше такая проверка проходила зелёной.
            return new LaunchProbe(started.Count > 0, false, "", string.Join(", ", started), "",
                started.Count > 0
                    ? $"процессы есть ({string.Join(", ", started)}), но окна за {timeoutSeconds} с не появилось"
                    : gaveUp
                        ? $"программа закрылась сразу или не запустилась: {NobodyAliveSeconds} с нет ни одного её процесса. Запусти её через Run.bat и посмотри, что она пишет"
                        : $"за {timeoutSeconds} с не запустился ни один процесс программы");
        }

        var (handle, pid, title, processPath) = found.Value;
        log($"  окно появилось: «{title}» ({Path.GetFileName(processPath)}, pid {pid})");

        // Окно, которое тут же умирает, — это падение, а не запуск. Лаунчеры ещё и меняют
        // окна: сплэш → «обновление» → вход/главное. Наблюдаем полминуты, запоминаем
        // последнее живое окно программы (самое крупное) и снимаем его в конце — снимок
        // сплэша ничего не доказывает.
        // Маленькое окно — обычно ещё загрузчик («Идёт подключение…»): ждём главное до минуты дольше.
        const int settleSeconds = 30;
        const int smallWindowSeconds = 90;
        (IntPtr Handle, int Pid, string Title, string Path) last = default;
        var settleFrom = DateTime.UtcNow;
        var settleUntil = settleFrom.AddSeconds(settleSeconds);
        while (DateTime.UtcNow < settleUntil
               || last.Handle != IntPtr.Zero && IsSmall(last.Handle) && DateTime.UtcNow < settleFrom.AddSeconds(smallWindowSeconds))
        {
            options.Progress?.Invoke($"Окно открылось, смотрю, не упадёт ли: ещё {Math.Max(0, (int)(settleUntil - DateTime.UtcNow).TotalSeconds)} с");
            Pause(2000);
            var current = VisibleWindows()
                .Where(w => !pidsBefore.Contains(w.Pid))
                .Select(w => (w.Handle, w.Pid, w.Title, Path: ProcessPath(w.Pid)))
                .Where(w => w.Path.Length > 0 && roots.Any(root => w.Path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(w => WindowArea(w.Handle))
                .FirstOrDefault();
            if (current.Handle != IntPtr.Zero)
            {
                last = current;
            }
            else if (last.Handle != IntPtr.Zero && !IsWindowVisible(last.Handle))
            {
                // Было окно и не стало ни одного — дадим шанс следующему (смена сплэша),
                // но запомним, что видимых окон сейчас нет.
                last = default;
            }
        }

        var crash = NewProcessesNamed("WerFault", pidsBefore);
        var aliveWindow = last;

        var shot = "";
        if (aliveWindow.Handle != IntPtr.Zero)
        {
            title = aliveWindow.Title ?? title;
            processPath = aliveWindow.Path ?? processPath;
            shot = Path.Combine(drillDir, "launch.png");
            if (!CaptureWindow(aliveWindow.Handle, shot))
            {
                shot = "";
            }
        }

        // Кроме окошка с сообщением ничего не открылось — это отказ, а не запуск (WGC, 8015).
        if (aliveWindow.Handle != IntPtr.Zero && IsMessageBox(aliveWindow.Handle))
        {
            return new LaunchProbe(true, false, title, processPath, shot,
                $"вместо программы окно с сообщением «{title}» ({Path.GetFileName(processPath)})" + (shot.Length > 0 ? $", снимок: {shot}" : ""));
        }

        var alive = aliveWindow.Handle != IntPtr.Zero;
        var detail = alive
            ? $"окно «{title}» ({Path.GetFileName(processPath)}) живо через {(int)(DateTime.UtcNow - settleFrom).TotalSeconds} с"
              + (IsSmall(aliveWindow.Handle) ? ", но маленькое: похоже на заставку или вопрос, посмотри на снимок" : "")
              + (shot.Length > 0 ? $", снимок: {shot}" : ", снимок пустой (окно свёрнуто или рисуется через GPU)")
            : WindowGoneText(NewProcessesUnder(roots, pidsBefore));
        if (crash > 0)
        {
            detail += $"; появился WerFault (отчёт о падении): {crash}";
        }

        return new LaunchProbe(true, alive && crash == 0, title, processPath, shot, detail);
    }

    // Живые процессы без окна и полный выход — разные поломки, и искать их надо в разных местах.
    internal static string WindowGoneText(IReadOnlyCollection<string> stillRunning) => stillRunning.Count > 0
        ? $"окно было, но закрылось, а программа ещё работает ({string.Join(", ", stillRunning)}): она могла уйти в трей или открыть новое окно позже"
        : "окно было, но закрылось — программа упала, закрылась сама или её закрыли вручную";

    // Дождаться окна программы из этих папок. Программа до запуска закрыта, поэтому любое её
    // окно — новое. Даём ему ещё 5 секунд: окно-заставка, за которым всё упало, не считается.
    internal static bool WaitForWindow(IReadOnlyCollection<string> roots, int timeoutSeconds)
    {
        bool Visible() => VisibleWindows().Any(w => ProcessPath(w.Pid) is { Length: > 0 } path &&
            roots.Any(root => path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)));

        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (Visible())
            {
                Thread.Sleep(5000);
                if (Visible())
                {
                    return true;
                }
            }

            Thread.Sleep(1000);
        }

        return false;
    }

    // #32770 — стандартное диалоговое окно Windows. Программа целиком на таком окне тоже бывает
    // (старые утилиты), поэтому отказом считаем только маленькое: сообщение, а не интерфейс.
    private static bool IsMessageBox(IntPtr handle)
    {
        var name = new StringBuilder(64);
        return GetClassName(handle, name, name.Capacity) > 0 && WindowSize(handle) is { } size
               && LooksLikeMessage(name.ToString(), size.Width, size.Height);
    }

    internal static bool LooksLikeMessage(string windowClass, int width, int height) =>
        windowClass == "#32770" && width <= 700 && height <= 260;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);

    private static bool IsSmall(IntPtr handle) => WindowSize(handle) is { } size && LooksLikeSplash(size.Width, size.Height);

    internal static bool LooksLikeSplash(int width, int height) => width < 500 && height < 350;

    private static long WindowArea(IntPtr handle)
    {
        return WindowSize(handle) is { } size ? (long)size.Width * size.Height : 0;
    }

    // У свёрнутого окна GetWindowRect отдаёт размер заголовка (около 160×28), и живая программа
    // выглядела закрытой. Для него берём размер, в который оно развернётся.
    private static (int Width, int Height)? WindowSize(IntPtr handle)
    {
        if (!GetWindowRect(handle, out var rect))
        {
            return null;
        }

        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        var minimized = IsIconic(handle) && GetWindowPlacement(handle, ref placement);
        return RealSize(minimized, (rect.Right - rect.Left, rect.Bottom - rect.Top),
            (placement.Normal.Right - placement.Normal.Left, placement.Normal.Bottom - placement.Normal.Top));
    }

    internal static (int Width, int Height) RealSize(bool minimized, (int Width, int Height) now, (int Width, int Height) restored) =>
        minimized ? restored : now;

    // Мельче бывают только служебные окошки, интерфейсом они не считаются.
    internal static bool LooksLikeProgramWindow(int width, int height) => width >= 120 && height >= 80;

    // Столько ждём, когда живых процессов нет вовсе: Run.bat к этому времени уже отработал,
    // запускать программу больше некому.
    private const int NobodyAliveSeconds = 30;
    private const int LogEverySeconds = 15;

    internal static string HandoffText(string launcher, bool shown) => shown
        ? $"игра открывается через {launcher}, окно лаунчера есть. На клиенте он тоже нужен: в образе или своим пакетом"
        : $"игра передала запуск в {launcher}, но он закрылся, и окна игры нет. Открой {launcher}, войди в аккаунт и повтори репетицию";

    // Имя процесса лаунчера → название. «Launcher» и подобные общие имена ничего не говорят о том,
    // чей это процесс, поэтому по ним не судим.
    internal static Dictionary<string, string> LauncherProcessNames(IEnumerable<LauncherRecipe> recipes)
    {
        string[] common = ["launcher", "update", "updater", "setup", "client", "game", "start"];
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var recipe in recipes)
        {
            foreach (var exe in recipe.Launcher?.Exe ?? [])
            {
                var name = Path.GetFileNameWithoutExtension(exe);
                if (name.Length > 0 && !common.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    names.TryAdd(name, recipe.Name);
                }
            }
        }

        return names;
    }

    private static string? NewLauncher(Dictionary<string, string> launchers, IReadOnlyCollection<string> roots, HashSet<int> pidsBefore, bool withWindow = false)
    {
        var windows = withWindow ? VisibleWindows().Select(w => w.Pid).ToHashSet() : null;
        string? name = null;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (name is not null || pidsBefore.Contains(process.Id) || windows?.Contains(process.Id) == false)
                {
                    continue;
                }

                if (launchers.TryGetValue(process.ProcessName, out var found)
                    && ProcessPath(process.Id) is { Length: > 0 } path
                    && !roots.Any(root => path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    name = found;
                }
            }
        }

        return name;
    }

    // Только те, что появились за время репетиции: открытый до неё лаунчер — чужая работа.
    private static void CloseNewLaunchers(IReadOnlyCollection<string> roots, HashSet<int> pidsBefore, Action<string> log)
    {
        // Лаунчер из нескольких процессов поднимает закрытую часть заново: проходим, пока не останется ни одного.
        for (var round = 0; round < 4 && CloseNewLaunchersOnce(roots, pidsBefore, log); round++)
        {
            Thread.Sleep(1500);
        }
    }

    private static bool CloseNewLaunchersOnce(IReadOnlyCollection<string> roots, HashSet<int> pidsBefore, Action<string> log)
    {
        var closed = false;
        var launchers = LauncherProcessNames(RecipeStore.All);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (!pidsBefore.Contains(process.Id)
                    && launchers.TryGetValue(process.ProcessName, out var name)
                    && ProcessPath(process.Id) is { Length: > 0 } path
                    && !roots.Any(root => path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    KillTree(process);
                    closed = true;
                    log($"Закрыл лаунчер, который открыла игра: {name}");
                }
            }
        }

        return closed;
    }

    private static List<string> NewProcessesUnder(IReadOnlyCollection<string> roots, HashSet<int> pidsBefore)
    {
        var result = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (pidsBefore.Contains(process.Id))
                {
                    continue;
                }

                var path = ProcessPath(process.Id);
                if (path.Length > 0 && roots.Any(root => path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(Path.GetFileName(path));
                }
            }
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static int NewProcessesNamed(string name, HashSet<int> pidsBefore)
    {
        var count = 0;
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                if (!pidsBefore.Contains(process.Id))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static List<(IntPtr Handle, int Pid, string Title)> VisibleWindows()
    {
        var result = new List<(IntPtr, int, string)>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GwOwner) != IntPtr.Zero)
            {
                return true;
            }

            if (WindowSize(hwnd) is not { } size || !LooksLikeProgramWindow(size.Width, size.Height))
            {
                return true;
            }

            var length = GetWindowTextLength(hwnd);
            var builder = new StringBuilder(Math.Max(length + 1, 2));
            GetWindowText(hwnd, builder, builder.Capacity);
            GetWindowThreadProcessId(hwnd, out var pid);
            result.Add((hwnd, (int)pid, builder.ToString()));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    internal static string ProcessPath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return "";
        }

        try
        {
            var builder = new StringBuilder(1024);
            var size = builder.Capacity;
            return QueryFullProcessImageName(handle, 0, builder, ref size) ? builder.ToString() : "";
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // Снимок через PrintWindow, а не захват экрана: иначе в кадр попадут чужие окна.
    private static bool CaptureWindow(IntPtr handle, string file)
    {
        try
        {
            if (IsIconic(handle) || !GetWindowRect(handle, out var rect))
            {
                return false;
            }

            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0)
            {
                return false;
            }

            using var bitmap = new Bitmap(width, height);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                var hdc = graphics.GetHdc();
                try
                {
                    PrintWindow(handle, hdc, PwRenderFullContent);
                }
                finally
                {
                    graphics.ReleaseHdc(hdc);
                }
            }

            // Окно Electron/Chromium с аппаратной отрисовкой PrintWindow отдаёт чёрным
            // прямоугольником, а свёрнутое (отсеяно выше) — одним заголовком. Такой снимок ничего
            // не доказывает — не сохраняем, а разворачивать окно поверх работы оператора не будем.
            if (IsBlank(bitmap))
            {
                return false;
            }

            bitmap.Save(file, ImageFormat.Png);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsBlank(Bitmap bitmap)
    {
        var first = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
        for (var y = 1; y < 12; y++)
        {
            for (var x = 1; x < 12; x++)
            {
                var pixel = bitmap.GetPixel(bitmap.Width * x / 12, bitmap.Height * y / 12);
                if (Math.Abs(pixel.R - first.R) + Math.Abs(pixel.G - first.G) + Math.Abs(pixel.B - first.B) > 24)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static string RunProcessOutput(string fileName, string arguments, out int exitCode)
    {
        exitCode = -1;
        try
        {
            var info = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(info);
            if (process is null)
            {
                return "";
            }

            var output = process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit(TimeSpan.FromMinutes(1));
            exitCode = process.ExitCode;
            return output;
        }
        catch
        {
            return "";
        }
    }

    private const uint GwOwner = 4;
    private const uint PwRenderFullContent = 2;
    private const int ProcessQueryLimitedInformation = 0x1000;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length, Flags, ShowCmd, MinX, MinY, MaxX, MaxY;
        public Rect Normal;
    }

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
