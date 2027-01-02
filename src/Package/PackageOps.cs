namespace ClubPortableLinker;

using System.Diagnostics;

// Общее для окна и командной строки: «создать пакет» и «применить» без UI — имя папки, куда
// собирать, проверка назначения, исправление запускателя, ярлык. Окно только зовёт эти методы.
public static class PackageOps
{
    public static string SafeFolderName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(value.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "PortableApp" : safe;
    }

    // Пользователь выбрал базовую папку (например D:\Programs) — пакет ляжет в подпапку с
    // именем программы. Выбрал сам пакет или папку, уже названную как программа, — берём как есть.
    public static string BuildPackageDestination(string selectedPath, string appName)
    {
        var fullPath = Path.GetFullPath(selectedPath);
        if (ConfigStore.HasHiddenManifest(fullPath))
        {
            return fullPath;
        }

        if (string.IsNullOrWhiteSpace(appName))
        {
            return fullPath;
        }

        var safeName = SafeFolderName(appName);
        var last = Path.GetFileName(fullPath.TrimEnd('\\', '/'));
        return last.Equals(safeName, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : Path.Combine(fullPath, safeName);
    }

    public static string SystemRoot => Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    // Игровой диск: сначала по содержимому (папки Programs/Games — буква USB-диска плавает),
    // потом несистемный фиксированный диск с наибольшим свободным местом, в крайнем случае C:.
    public static string PreferredGameDisk(Func<string?>? byContent = null)
    {
        try
        {
            if (byContent?.Invoke() is { Length: > 0 } found)
            {
                return found;
            }

            var best = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .Where(d => !string.Equals(d.Name, SystemRoot, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => d.AvailableFreeSpace)
                .FirstOrDefault();
            return best?.Name ?? SystemRoot;
        }
        catch
        {
            return SystemRoot;
        }
    }

    public static string DefaultDestination(string appName, string disk) =>
        Path.Combine(disk, "Programs", SafeFolderName(appName));

    public static bool IsOnSystemDisk(string path)
    {
        try
        {
            return string.Equals(Path.GetPathRoot(Path.GetFullPath(path))?.TrimEnd('\\'), SystemRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    // Назначение внутри исходной папки (или совпадает с ней): перенос пошёл бы сам в себя.
    public static bool IsSameOrInside(string child, string parent)
    {
        var c = Path.GetFullPath(child).TrimEnd('\\');
        var p = Path.GetFullPath(parent).TrimEnd('\\');
        return c.Equals(p, StringComparison.OrdinalIgnoreCase) || c.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase);
    }

    public enum DestinationState
    {
        Empty,        // нет папки или пустая — можно собирать
        OwnPackage,   // уже наш пакет: сборка его пересоберёт
        ForeignData   // чужие файлы: смешаем сборку с посторонним
    }

    public static DestinationState InspectDestination(string dest)
    {
        if (!Directory.Exists(dest))
        {
            return DestinationState.Empty;
        }

        if (ConfigStore.HasHiddenManifest(dest))
        {
            return DestinationState.OwnPackage;
        }

        return Directory.EnumerateFileSystemEntries(dest).Any() ? DestinationState.ForeignData : DestinationState.Empty;
    }

    // Ближайшая существующая папка пути: «Открыть» у ещё не созданного пакета показывает,
    // куда он ляжет, а не падает.
    public static string? NearestExisting(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var current = Path.GetFullPath(path.Trim().Trim('"'));
            while (!string.IsNullOrEmpty(current))
            {
                if (Directory.Exists(current))
                {
                    return current;
                }

                if (File.Exists(current))
                {
                    return Path.GetDirectoryName(current);
                }

                current = Path.GetDirectoryName(current) ?? "";
            }
        }
        catch
        {
            // кривой путь — открывать нечего
        }

        return null;
    }

    public static bool IsInstallerUrl(string input) =>
        Uri.TryCreate(input, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    // Ссылка на установщик → скачать во временную папку. Обычный путь возвращается как есть.
    // Без обращения к UI: зовётся из фонового потока.
    public static string ResolveInstallerPath(string input, string appName, Action<string> log)
    {
        if (!IsInstallerUrl(input))
        {
            return input;
        }

        var uri = new Uri(input);
        var downloads = Path.Combine(Path.GetTempPath(), "ClubPortableLinker", "Downloads");
        Directory.CreateDirectory(downloads);

        var fileName = Path.GetFileName(uri.LocalPath);
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(Path.GetExtension(fileName)))
        {
            fileName = SafeFileName(string.IsNullOrWhiteSpace(appName) ? "installer" : appName) + "-installer.exe";
        }

        var target = Path.Combine(downloads, SafeFileName(fileName));
        log("Скачиваю установщик: " + uri);

        DownloadTo(uri, target, IdleTimeout, log);
        log("Установщик скачан: " + target);
        return target;
    }

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    // Лимит — на ТИШИНУ, а не на всю загрузку: раньше стоял общий предел 10 минут, и установщик
    // на пару гигабайт с медленного канала не скачивался никогда. Тело пишется сразу на диск (а
    // не копится в памяти) в .part: оборванная загрузка не выглядит готовым установщиком.
    internal static void DownloadTo(Uri uri, string target, TimeSpan idle, Action<string> log)
    {
        var part = target + ".part";
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var silence = new CancellationTokenSource(idle);
            using var response = http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, silence.Token).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            var expected = response.Content.Headers.ContentLength;
            long received = 0;
            using (var input = response.Content.ReadAsStreamAsync(silence.Token).GetAwaiter().GetResult())
            using (var output = File.Create(part))
            {
                var buffer = new byte[128 * 1024];
                var nextReport = DateTime.UtcNow.AddSeconds(5);
                while (true)
                {
                    silence.CancelAfter(idle);
                    var read = input.ReadAsync(buffer, silence.Token).AsTask().GetAwaiter().GetResult();
                    if (read == 0)
                    {
                        break;
                    }

                    output.Write(buffer, 0, read);
                    received += read;
                    if (DateTime.UtcNow >= nextReport)
                    {
                        nextReport = DateTime.UtcNow.AddSeconds(5);
                        log($"  скачано {received / 1048576} МБ{(expected is > 0 ? $" из {expected / 1048576} МБ" : "")}");
                    }
                }
            }

            if (expected is > 0 && received != expected)
            {
                throw new InvalidOperationException($"Загрузка оборвалась: получено {received} из {expected} байт. Повторите.");
            }

            File.Move(part, target, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException($"Сервер молчит больше {idle.TotalSeconds:0} с — загрузка остановлена: {uri.Host}");
        }
        finally
        {
            try { File.Delete(part); } catch { /* занят — перезапишется в следующий раз */ }
        }
    }

    public static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "installer" : safe;
    }

    public static string PackageRoot(AppProfile profile) => PathTokens.Expand(profile.PortableRoot, profile);

    public static string RegistryFolder(AppProfile profile) =>
        Path.Combine(PackageRoot(profile), ConfigStore.PortableDirectoryName, "Registry");

    /// <summary>Куда ведёт ярлык. null — не прочитался или цели нет на диске.</summary>
    internal static string? ShortcutTarget(string lnk)
    {
        object? shell = null;
        try
        {
            shell = Type.GetTypeFromProgID("WScript.Shell") is { } type ? Activator.CreateInstance(type) : null;
            if (shell is null) return null;
            dynamic dShell = shell;
            string target = dShell.CreateShortcut(lnk).TargetPath;
            return File.Exists(target) || Directory.Exists(target) ? target : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (shell is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }

    /// <summary>Ярлыки всех пакетов на рабочем столе. true — ни один не сорвался.</summary>
    public static bool CreateDesktopShortcuts(IReadOnlyList<string> packages, Action<string> log, string? desktop = null)
    {
        var done = 0;
        foreach (var package in packages)
        {
            try
            {
                foreach (var profile in ConfigStore.Load(package).Profiles)
                {
                    log("✔ Ярлык: " + CreateDesktopShortcut(profile, out _, desktop));
                }

                done++;
            }
            catch (Exception ex)
            {
                log($"⚠ {package}: ярлык не создан. {ex.Message}");
            }
        }

        log(packages.Count == 0 ? "Пакетов не найдено: ярлыки делать не из чего." : $"Ярлыки: {done} из {packages.Count}.");
        return packages.Count > 0 && done == packages.Count;
    }

    // Ярлык Run.bat пакета на рабочем столе с иконкой из exe лаунчера.
    public static string CreateDesktopShortcut(AppProfile profile, out bool withIcon, string? desktop = null)
    {
        var root = PackageRoot(profile);
        var runBat = PackageLayout.RunScript(root);
        if (!File.Exists(runBat))
        {
            throw new InvalidOperationException("Run.bat не найден в пакете — сначала соберите или примените пакет.");
        }

        var mainBatch = profile.AllBatches().FirstOrDefault(b =>
                Path.GetFileName(PathTokens.Expand(b.Path, profile)).Equals(Path.GetFileName(runBat), StringComparison.OrdinalIgnoreCase))
            ?? profile.AllBatches().FirstOrDefault();
        var iconExe = mainBatch is null ? "" : PathTokens.Expand(mainBatch.TargetExe, profile);
        // Иконку берём из самого пакета: пути на C: после отката нет, пока не запустят Run.bat.
        if (iconExe.Length > 0 && AutoPortableBuilder.PackageFileOf(profile, iconExe) is { } inside && File.Exists(inside))
        {
            iconExe = inside;
        }

        withIcon = !string.IsNullOrWhiteSpace(iconExe) && File.Exists(iconExe);

        desktop ??= Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var lnkPath = Path.Combine(desktop, SafeFolderName(profile.Name) + ".lnk");
        // Под этим именем уже живой ярлык на другое (сама программа, вторая копия пакета) — не затираем.
        if (File.Exists(lnkPath) && ShortcutTarget(lnkPath) is { } other && !other.Equals(runBat, StringComparison.OrdinalIgnoreCase))
        {
            lnkPath = Path.Combine(desktop, $"{SafeFolderName(profile.Name)} ({Path.GetFileName(root.TrimEnd('\\'))}, пакет).lnk");
        }

        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("в системе отключён Windows Script Host. Запустите Run.bat из папки пакета или создайте ярлык вручную (правый клик по Run.bat → «Отправить» → «Рабочий стол»).");

        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType)!;
            dynamic dShell = shell;
            shortcut = dShell.CreateShortcut(lnkPath);
            dynamic dShortcut = shortcut;
            dShortcut.TargetPath = runBat;
            dShortcut.WorkingDirectory = root;
            if (withIcon)
            {
                dShortcut.IconLocation = iconExe + ",0";
            }

            dShortcut.Description = profile.Name + " (portable)";
            dShortcut.Save();
        }
        finally
        {
            // RCW освобождаем явно, иначе каждый ярлык оставлял два объекта до GC.
            if (shortcut is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
            if (shell is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }

        return lnkPath;
    }

    // Проводник на папке (или на файле — с выделением).
    public static void Reveal(string path)
    {
        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose();
            return;
        }

        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true })?.Dispose();
    }
}
