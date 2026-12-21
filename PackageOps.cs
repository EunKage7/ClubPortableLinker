namespace ClubPortableLinker;

using System.Diagnostics;

// Общие для обоих окон операции «Создать пакет» и «Применить / Проверить» без UI: имя папки,
// куда собирать, проверки назначения, скачивание установщика, ярлык. Раньше всё это жило
// приватно в Form1, и новое окно могло только открыть старое. Теперь WPF-окно зовёт то же
// самое, и правила одни на оба окна.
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

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        using var response = http.GetAsync(uri).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        using (var inputStream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
        using (var outputStream = File.Create(target))
        {
            inputStream.CopyTo(outputStream);
        }

        log("Установщик скачан: " + target);
        return target;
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

    // Ярлык Run.bat пакета на рабочем столе с иконкой из exe лаунчера.
    public static string CreateDesktopShortcut(AppProfile profile, out bool withIcon)
    {
        var root = PackageRoot(profile);
        var runBat = Path.Combine(root, "Run.bat");
        if (!File.Exists(runBat))
        {
            throw new InvalidOperationException("Run.bat не найден в пакете — сначала соберите или примените пакет.");
        }

        var mainBatch = profile.AllBatches().FirstOrDefault(b =>
                Path.GetFileName(PathTokens.Expand(b.Path, profile)).Equals("Run.bat", StringComparison.OrdinalIgnoreCase))
            ?? profile.AllBatches().FirstOrDefault();
        var iconExe = mainBatch is null ? "" : PathTokens.Expand(mainBatch.TargetExe, profile);
        withIcon = !string.IsNullOrWhiteSpace(iconExe) && File.Exists(iconExe);

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var lnkPath = Path.Combine(desktop, SafeFolderName(profile.Name) + ".lnk");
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
