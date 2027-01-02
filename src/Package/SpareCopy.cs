using System.Runtime.InteropServices;

namespace ClubPortableLinker;

// Запасная копия самообновляемой программы (electron-builder: Majestic, Arizona, RSI).
//
// Обновляясь, такой лаунчер удаляет свою папку через ссылку, то есть опустошает пакет, и ставит
// новую версию на C:. Пока C: живой, Run.bat забирает её обратно (:absorb). Но если ПК успел
// перезагрузиться с откатом, программы нет уже нигде: ни в пакете, ни на C: (Majestic, 24.12.2026).
//
// Копия лежит в Data\.spare\<папка> жёсткими ссылками: места не занимает, а удаление файлов
// обновлятором снимает только имена. Опустел пакет — Run.bat (:absorb) возвращает программу отсюда.
internal static class SpareCopy
{
    internal const string FolderName = ".spare";

    internal static string PathFor(string portableRoot, string source) =>
        Path.Combine(portableRoot, PackageLayout.DataFolder, FolderName, Path.GetFileName(source.TrimEnd('\\')));

    /// <summary>Обновить копии всех самообновляемых папок пакета. Сбой не мешает собрать пакет.</summary>
    internal static void Refresh(AppProfile profile, Action<string> log)
    {
        var root = Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)).TrimEnd('\\');
        foreach (var link in profile.AllLinks())
        {
            try
            {
                var source = Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\');
                var target = Path.GetFullPath(PathTokens.Expand(link.Target, profile)).TrimEnd('\\');
                if (AutoPortableBuilder.IsSelfUpdating(source, target))
                {
                    Refresh(target, PathFor(root, source), log);
                }
            }
            catch (Exception ex)
            {
                log($"  запасная копия «{link.Name}» не сделана: {ex.Message}");
            }
        }
    }

    internal static void Refresh(string target, string spare, Action<string> log)
    {
        // Пустой пакет копию не затирает: она и нужна ровно на этот случай.
        if (!Directory.Exists(target) || Stamp(target) is not { Length: > 0 } stamp || stamp == Stamp(spare))
        {
            return;
        }

        // В пакете нет ни одного exe из копии — там обрывок обновления, а не новая версия.
        var programs = Directory.Exists(spare) ? Directory.GetFiles(spare, "*.exe") : [];
        if (programs.Length > 0 && !programs.Any(exe => File.Exists(Path.Combine(target, Path.GetFileName(exe)))))
        {
            log($"  запасную копию не обновляю: в пакете нет {Path.GetFileName(programs[0])}, похоже на незаконченное обновление");
            return;
        }

        var fresh = spare + ".new";
        if (Directory.Exists(fresh)) Directory.Delete(fresh, recursive: true);
        foreach (var file in Files(target))
        {
            var copy = Path.Combine(fresh, Path.GetRelativePath(target, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            // Другая файловая система (сетевой диск, exFAT) жёстких ссылок не знает.
            if (!CreateHardLink(copy, file, IntPtr.Zero)) File.Copy(file, copy);
        }

        if (Directory.Exists(spare)) Directory.Delete(spare, recursive: true);
        Directory.Move(fresh, spare);
        log($"  запасная копия на случай обновления: {spare}");
    }

    /// <summary>Копии, без которых пакет не соберётся обратно: своей папки программы в нём сейчас нет.</summary>
    internal static bool IsNeeded(string root)
    {
        try
        {
            var profile = ConfigStore.Load(ConfigStore.ResolveConfigPath(root)).Profiles.FirstOrDefault();
            return profile is null || profile.AllLinks().Any(link =>
            {
                var target = PathTokens.Expand(link.Target, profile);
                return Directory.Exists(PathFor(root, PathTokens.Expand(link.Source, profile)))
                       && (!Directory.Exists(target) || !Directory.EnumerateFileSystemEntries(target).Any());
            });
        }
        catch
        {
            return true;   // не разобрались — лишний объём лучше потерянной программы
        }
    }

    private static string Stamp(string folder) => !Directory.Exists(folder) ? "" : string.Join("\n", Files(folder)
        .Select(f => new FileInfo(f))
        .Select(f => $"{Path.GetRelativePath(folder, f.FullName)}|{f.Length}|{f.LastWriteTimeUtc.Ticks}")
        .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

    // За ссылки внутри папки не заходим: там чужое.
    private static IEnumerable<string> Files(string folder) => Directory.EnumerateFiles(folder, "*",
        new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false });

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);
}
