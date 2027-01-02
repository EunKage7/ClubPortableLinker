using System.Diagnostics;
using Microsoft.Win32;

namespace ClubPortableLinker;

// Пока мастер ставит программу, на ПК может ставиться и другая. Новые папки Program Files линкер
// берёт все: имя папки издателя часто не похоже на имя программы («Blackmagic Design» у DaVinci).
// Так чужая программа целиком уехала бы в пакет (22.12.2026, соседний тестовый лаунчер в плане).
//
// Отличаем по «Установленным программам»: у чужой папки своя запись от другого издателя. Записи
// нет или издатель тот же — это часть нашей установки, берём и называем в журнале.
internal static class NeighborInstall
{
    internal sealed record Entry(string Name, string Publisher, IReadOnlyList<string> Paths);

    /// <summary>Чужие папки среди новых: папка и чья она.</summary>
    internal static IReadOnlyList<(string Folder, string Owner)> Find(
        IEnumerable<string> folders, string mainFolder, IReadOnlyCollection<string> tokens, IReadOnlyList<Entry> installed, string? mainPublisher)
    {
        var result = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(mainFolder))
        {
            return result;
        }

        var own = OwnersOf(mainFolder, installed).Select(e => e.Publisher).Append(mainPublisher ?? "").Select(Key).Where(k => k.Length > 0).ToHashSet();
        foreach (var folder in folders)
        {
            if (Inside(folder, mainFolder) || Inside(mainFolder, folder) || AutoPortableBuilder.MatchesTokens(Path.GetFileName(folder), tokens))
            {
                continue;
            }

            // Хоть одна запись похожа на нашу — папка общая, не выбрасываем.
            var owners = OwnersOf(folder, installed);
            if (owners.Count > 0 && owners.All(e => !own.Contains(Key(e.Publisher)) && !AutoPortableBuilder.MatchesTokens(e.Name, tokens)))
            {
                result.Add((folder, owners[0].Name));
            }
        }

        return result;
    }

    private static List<Entry> OwnersOf(string folder, IReadOnlyList<Entry> installed) =>
        installed.Where(e => e.Paths.Any(p => Inside(p, folder))).ToList();

    private static bool Inside(string path, string folder) => ProgramFootprint.IsUnder(path, folder);

    // «Epic Games, Inc.» и «Epic Games» — один издатель: сравниваем по первому слову.
    private static string Key(string publisher) =>
        publisher.Split([' ', ',', '.', '(', '™', '®'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToUpperInvariant() ?? "";

    internal static string? PublisherOf(string? exe)
    {
        try
        {
            return exe is null ? null : FileVersionInfo.GetVersionInfo(exe).CompanyName;
        }
        catch
        {
            return null;
        }
    }

    internal static IReadOnlyList<Entry> Installed()
    {
        const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        var result = new List<Entry>();
        foreach (var (hive, view) in new[]
                 {
                     (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32),
                     (RegistryHive.CurrentUser, RegistryView.Default)
                 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var list = root.OpenSubKey(path);
                foreach (var id in list?.GetSubKeyNames() ?? [])
                {
                    using var key = list!.OpenSubKey(id);
                    string Text(string name) => key?.GetValue(name) as string ?? "";
                    var paths = new[] { Text("InstallLocation"), Text("DisplayIcon"), Text("UninstallString") }
                        .Select(PathIn).OfType<string>().ToList();
                    if (Text("DisplayName") is { Length: > 0 } name && paths.Count > 0)
                    {
                        result.Add(new(name, Text("Publisher"), paths));
                    }
                }
            }
            catch
            {
                // ветка не читается — просто меньше подсказок
            }
        }

        return result;
    }

    // «"C:\X\unins000.exe" /S», «C:\X\app.exe,0», «C:\X\» → путь.
    internal static string? PathIn(string value)
    {
        value = value.Trim();
        value = value.StartsWith('"') ? value[1..].Split('"')[0] : value;
        var exe = value.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        value = (exe > 0 ? value[..(exe + 4)] : value.Split(',')[0]).TrimEnd('\\');
        return value.Length > 3 && value[1] == ':' && value[2] == '\\' ? value : null;
    }
}
