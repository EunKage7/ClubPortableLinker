using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Знания PortableApps.com → профиль-файл линкера.
//
// У PortableApps.com на тысячу программ есть launcher.ini (App\AppInfo\Launcher\<Имя>.ini), где
// люди уже выяснили главное: какие папки программа держит в профиле ([DirectoriesMove]) и какие
// ветки реестра ([RegistryKeys]). Ровно то, что линкеру надо знать, чтобы собрать пакет без
// угадываний. Здесь такой ini превращается в profiles\<Имя>.json (ExternalAppProfile): папки
// уедут в пакет, ветки — в .reg.
//
// Что НЕ переносится (и почему), пишется в заметки импорта:
//   - [FilesMove] — линкер ссылается на папки, а не на отдельные файлы; файл обычно лежит в
//     папке, которая и так едет;
//   - «-=…» (DirectoriesMove/RegistryKeys без сохранения) — PortableApps выбрасывает изменения,
//     линкеру такое не нужно;
//   - [RegistryValueWrite], [FileWriteN] — правки под «свой» путь PortableApps (%PAL:DataDir%),
//     у линкера путь настоящий.
// Безопасность: папки — только в профиле пользователя, ProgramData и Program Files; ветки —
// только HKCU/HKLM\Software (не Classes целиком, не Microsoft\Windows). Чужой ini не может
// заставить пакет тащить системные ветки.
public sealed record PafImport(ExternalAppProfile Profile, IReadOnlyList<string> Notes);

public static class PortableAppsImport
{
    public static string FindLauncherIni(string path)
    {
        if (File.Exists(path))
        {
            return path;
        }

        var dir = Path.Combine(path, "App", "AppInfo", "Launcher");
        if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.ini").FirstOrDefault() is { } ini)
        {
            return ini;
        }

        throw new FileNotFoundException(
            $"Не нашёл launcher.ini PortableApps в «{path}». Укажите файл App\\AppInfo\\Launcher\\<Имя>.ini или папку <Имя>Portable.");
    }

    public static PafImport Convert(string iniPath, string? installedFolder = null)
    {
        var sections = ReadIni(File.ReadAllLines(iniPath));
        var notes = new List<string>();
        var name = Path.GetFileNameWithoutExtension(iniPath);
        if (name.EndsWith("Portable", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^"Portable".Length];
        }

        var profile = new ExternalAppProfile
        {
            Name = name,
            Hint = $"из PortableApps.com ({Path.GetFileName(iniPath)})"
        };

        foreach (var (key, value) in sections.GetValueOrDefault("DirectoriesMove") ?? [])
        {
            if (key == "-")
            {
                notes.Add($"папка {value}: PortableApps не сохраняет изменения («-») — пропущена");
                continue;
            }

            var local = MapVariables(value, installedFolder);
            if (local is null || !IsAllowedFolder(local))
            {
                notes.Add($"папка {value}: вне профиля/ProgramData/Program Files или с переменной PortableApps — пропущена");
                continue;
            }

            profile.Folders.Add(local);
        }

        foreach (var (key, value) in sections.GetValueOrDefault("RegistryKeys") ?? [])
        {
            if (key == "-")
            {
                notes.Add($"ветка {value}: без сохранения («-») — пропущена");
                continue;
            }

            var full = FullKey(value);
            if (full is null)
            {
                notes.Add($"ветка {value}: только HKCU/HKLM\\Software (не Classes целиком, не Microsoft\\Windows) — пропущена");
                continue;
            }

            profile.RegistryKeys.Add(full);
        }

        if (sections.ContainsKey("FilesMove"))
        {
            notes.Add($"[FilesMove] ({sections["FilesMove"].Count}) не переносится: линкер ссылается на папки целиком.");
        }

        if (sections.ContainsKey("RegistryValueWrite") || sections.Keys.Any(k => k.StartsWith("FileWrite", StringComparison.OrdinalIgnoreCase)))
        {
            notes.Add("[RegistryValueWrite]/[FileWriteN] не переносятся: это правки под путь PortableApps, у пакета путь настоящий.");
        }

        var exe = sections.GetValueOrDefault("Launch")?.FirstOrDefault(p => p.Key.Equals("ProgramExecutable", StringComparison.OrdinalIgnoreCase)).Value;
        if (!string.IsNullOrWhiteSpace(exe) && !string.IsNullOrWhiteSpace(installedFolder))
        {
            // ProgramExecutable — путь относительно App\ PortableApps («Foo\foo.exe»): берём имя exe в установленной папке.
            var candidate = Path.Combine(installedFolder, Path.GetFileName(exe.Replace('/', '\\')));
            profile.LauncherExe = candidate;
            profile.DetectPaths.Add(installedFolder);
        }
        else if (!string.IsNullOrWhiteSpace(exe))
        {
            notes.Add($"Запуск: {exe} (относительно папки PortableApps). Укажите --installed <папка программы>, чтобы профиль знал exe.");
        }

        profile.DetectPaths.AddRange(profile.Folders);
        profile.DetectPaths = profile.DetectPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (profile.Folders.Count == 0 && profile.RegistryKeys.Count == 0)
        {
            notes.Add("В ini нет ни папок, ни веток, которые можно перенести — профиль будет пустым.");
        }

        return new PafImport(profile, notes);
    }

    internal static Dictionary<string, List<KeyValuePair<string, string>>> ReadIni(IEnumerable<string> lines)
    {
        var result = new Dictionary<string, List<KeyValuePair<string, string>>>(StringComparer.OrdinalIgnoreCase);
        List<KeyValuePair<string, string>>? current = null;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var name = line[1..^1].Trim();
                if (!result.TryGetValue(name, out current))
                {
                    current = [];
                    result[name] = current;
                }

                continue;
            }

            var eq = line.IndexOf('=');
            if (current is not null && eq > 0)
            {
                current.Add(new(line[..eq].Trim(), line[(eq + 1)..].Trim()));
            }
        }

        return result;
    }

    // Переменные PortableApps → переменные Windows. Неизвестная %PAL:…% — null (не угадываем).
    internal static string? MapVariables(string value, string? installedFolder)
    {
        var text = value.Trim().Replace('/', '\\');
        var map = new (string From, string To)[]
        {
            ("%ALLUSERSAPPDATA%", "%ProgramData%"),
            ("%ALLUSERSPROFILE%", "%ProgramData%"),
            ("%DOCUMENTS%", "%USERPROFILE%\\Documents"),
            ("%PAL:AppDir%", installedFolder ?? "%PAL:AppDir%"),
        };
        foreach (var (from, to) in map)
        {
            text = text.Replace(from, to, StringComparison.OrdinalIgnoreCase);
        }

        if (text.Contains("%PAL:", StringComparison.OrdinalIgnoreCase) || text.Contains('*'))
        {
            return null;
        }

        return text;
    }

    internal static bool IsAllowedFolder(string withVariables)
    {
        var expanded = ProgramFootprint.Norm(Environment.ExpandEnvironmentVariables(withVariables));
        if (expanded.Contains("..") || !Regex.IsMatch(expanded, @"^[A-Za-z]:\\"))
        {
            return false;
        }

        // Корни сами по себе (весь AppData, весь Documents) — никогда: только папка программы внутри.
        var forbiddenRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
        };
        if (forbiddenRoots.Any(r => !string.IsNullOrWhiteSpace(r) && ProgramFootprint.Norm(r).Equals(expanded, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var allowed = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        };
        // Сам корень (весь профиль, весь ProgramData) — нельзя; только папка внутри.
        return allowed.Any(root => !string.IsNullOrWhiteSpace(root) &&
                                   ProgramFootprint.IsUnder(expanded, root) &&
                                   !expanded.Equals(ProgramFootprint.Norm(root), StringComparison.OrdinalIgnoreCase) &&
                                   !AutoPortableBuilder.IsSystemComponentFolder(expanded[(ProgramFootprint.Norm(root).Length + 1)..].Split('\\')[0]));
    }

    internal static string? FullKey(string key)
    {
        var text = key.Trim().TrimEnd('\\');
        var m = Regex.Match(text, @"^(HKCU|HKEY_CURRENT_USER|HKLM|HKEY_LOCAL_MACHINE)\\(?<rest>Software\\.+)$", RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            return null;
        }

        var rest = m.Groups["rest"].Value;
        var below = rest.Split('\\').Skip(1).Where(p => !p.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase)).ToList();
        if (below.Count == 0 || below[0].Equals("Policies", StringComparison.OrdinalIgnoreCase) ||
            (below[0].Equals("Classes", StringComparison.OrdinalIgnoreCase) &&
             (below.Count < 2 || !RecipeStore.IsNarrowSystemEntry(["SOFTWARE", "Classes", below[1]]))) ||
            (below[0].Equals("Microsoft", StringComparison.OrdinalIgnoreCase) && below.Count > 1 && below[1].Equals("Windows", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var hive = m.Groups[1].Value.ToUpperInvariant() is "HKCU" or "HKEY_CURRENT_USER" ? "HKEY_CURRENT_USER" : "HKEY_LOCAL_MACHINE";
        return hive + "\\" + rest;
    }
}
