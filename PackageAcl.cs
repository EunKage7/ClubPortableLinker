using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ClubPortableLinker;

// Права на папку пакета: кто может менять то, что Run.bat исполняет под администратором.
//
// Пакет лежит на игровом диске. У не-системного тома права по умолчанию дают «Прошедшим
// проверку» (любому юзеру клуба) изменение всех подпапок — линкер права не трогал вообще.
// Значит, любой юзер мог:
//   • подложить .reg в .portable\Registry — Run.bat импортирует его под админом;
//   • поправить PortablePreRun.bat / ServicesPreRun.bat / Library-*.ps1 — то же самое;
//   • подменить exe службы (EpicGamesUpdater, UpcElevationService, Rockstar Service) или
//     положить DLL рядом с ним — служба работает от SYSTEM.
// На сервере в «супер-режиме» это сразу уезжает на весь клуб.
//
// Правило — как на обычной установке Windows:
//   • корень пакета, .portable, Run.bat, Stop.bat — юзерам только чтение и запуск;
//   • данные программы (Data\ и папки ссылок) — юзерам изменение, как сейчас: лаунчер
//     пишет туда настройки, кэш, обновления. Это поведение не меняется;
//   • папки, где лежат exe служб, — только чтение, как в Program Files: службу обновляет
//     тот, у кого уже есть права администратора.
// Администраторы и SYSTEM — полный доступ везде.
public static class PackageAcl
{
    public sealed record WeakSpot(string Path, string Who, string What);

    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    // «Все подряд»: эти группы есть у любого юзера клуба.
    private static readonly SecurityIdentifier[] BroadGroups =
    [
        new(WellKnownSidType.WorldSid, null),              // Все
        new(WellKnownSidType.AuthenticatedUserSid, null),  // Прошедшие проверку
        Users,                                             // Пользователи
        new(WellKnownSidType.InteractiveSid, null),        // Интерактивные
        new(WellKnownSidType.BuiltinGuestsSid, null)       // Гости
    ];

    private const int GenericAll = 0x10000000;
    private const int GenericWrite = 0x40000000;

    private const FileSystemRights WriteRights =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
        FileSystemRights.TakeOwnership;

    private static readonly string IcaclsPath = Path.Combine(Environment.SystemDirectory, "icacls.exe");

    /// <summary>
    /// Места пакета, которые юзер может менять, хотя не должен. Пусто — пакет закрыт.
    /// Только чтение, ничего не меняет.
    /// </summary>
    public static IReadOnlyList<WeakSpot> FindWeakSpots(string portableRoot, AppProfile? profile)
    {
        var root = Path.GetFullPath(portableRoot).TrimEnd('\\');
        var result = new List<WeakSpot>();
        foreach (var (path, what) in ProtectedPlaces(root, profile))
        {
            var who = BroadWriter(path);
            if (who is not null)
            {
                result.Add(new WeakSpot(path, who, what));
            }
        }

        return result;
    }

    /// <summary>
    /// Закрыть пакет от записи юзерами (см. правило в шапке). Идемпотентно: повторный вызов
    /// на закрытом пакете ничего не портит. false — что-то не получилось (подробности в журнале).
    /// </summary>
    public static bool Harden(string portableRoot, AppProfile? profile, Action<string> log)
    {
        var root = Path.GetFullPath(portableRoot).TrimEnd('\\');
        if (!Directory.Exists(root))
        {
            log($"Права не выставлены: папки пакета нет ({root}).");
            return false;
        }

        // Только настоящая папка пакета: корень диска или папка без манифеста — никогда.
        // /inheritance:r на «D:\» или на папке со всеми пакетами отрезал бы права у всего тома.
        if (root.Length <= 3 || !File.Exists(ConfigStore.GetManifestPath(root)))
        {
            log($"Права не выставлены: {root} — не папка пакета (нет манифеста).");
            return false;
        }

        // Пакет старого вида, где сама папка пакета и есть данные программы (цель ссылки):
        // закрыть корень = запретить программе писать свои файлы. Такой не трогаем.
        var dataTargets = DataTargets(root, profile);
        if (dataTargets.Any(t => string.Equals(t, root, StringComparison.OrdinalIgnoreCase)))
        {
            log("Права не выставлены: папка пакета сама является папкой данных программы (старая раскладка). Переложите пакет в Data\\ (--relayout).");
            return false;
        }

        var ok = true;
        var admins = Sid(Administrators);
        var system = Sid(LocalSystem);
        var users = Sid(Users);
        var broadExceptUsers = string.Join(' ', BroadGroups.Where(g => g != Users).Select(Sid));

        // 1. Корень: свои явные права, наследование с диска отключено. Дети, у которых
        //    права унаследованы, пересчитываются Windows сами — /T не нужен (и не нужен
        //    проход по 30 ГБ файлов игры поштучно).
        ok &= Icacls(log, root, "/grant:r", $"{admins}:(OI)(CI)F", $"{system}:(OI)(CI)F", $"{users}:(OI)(CI)RX");
        ok &= Icacls(log, root, "/inheritance:r");
        ok &= Icacls(log, root, "/remove:g", broadExceptUsers);

        // 2. Данные программы — юзерам изменение, как было: лаунчер туда пишет.
        foreach (var target in dataTargets.Where(Directory.Exists))
        {
            ok &= Icacls(log, target, "/grant", $"{users}:(OI)(CI)M");
        }

        // 3. Папки exe служб — как Program Files: только чтение. Последним шагом, потому что
        //    папка службы может лежать внутри (или совпадать с) папкой данных из шага 2.
        foreach (var folder in ServiceFolders(root, profile).Where(Directory.Exists))
        {
            ok &= Icacls(log, folder, "/grant:r", $"{admins}:(OI)(CI)F", $"{system}:(OI)(CI)F", $"{users}:(OI)(CI)RX");
            ok &= Icacls(log, folder, "/inheritance:r");
            ok &= Icacls(log, folder, "/remove:g", broadExceptUsers);
        }

        var left = FindWeakSpots(root, profile);
        foreach (var spot in left)
        {
            log($"  всё ещё открыто на запись: {spot.Path} ({spot.Who})");
        }

        if (ok && left.Count == 0)
        {
            log("Права пакета: юзерам — только чтение служебных файлов и папок служб, данные программы — как раньше.");
        }

        return ok && left.Count == 0;
    }

    // Что проверяем и как это назвать в отчёте.
    private static IEnumerable<(string Path, string What)> ProtectedPlaces(string root, AppProfile? profile)
    {
        yield return (root, "папка пакета");
        var portable = Path.Combine(root, ConfigStore.PortableDirectoryName);
        if (Directory.Exists(portable))
        {
            yield return (portable, "служебная папка (.reg, скрипты запуска)");
        }

        foreach (var name in new[] { "Run.bat", "Stop.bat", "Run.cmd", "Stop.cmd" })
        {
            var file = Path.Combine(root, name);
            if (File.Exists(file))
            {
                yield return (file, name);
            }
        }

        foreach (var folder in ServiceFolders(root, profile).Where(Directory.Exists))
        {
            yield return (folder, "папка службы (работает от SYSTEM)");
        }
    }

    // Кто из «всех подряд» может писать сюда (null — никто).
    internal static string? BroadWriter(string path)
    {
        AuthorizationRuleCollection rules;
        try
        {
            FileSystemSecurity security = Directory.Exists(path)
                ? new DirectoryInfo(path).GetAccessControl()
                : new FileInfo(path).GetAccessControl();
            rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        }
        catch
        {
            return null; // прочитать права не можем — не выдумываем находку
        }

        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow ||
                rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) ||
                rule.IdentityReference is not SecurityIdentifier sid ||
                !BroadGroups.Contains(sid))
            {
                continue;
            }

            var rights = (int)rule.FileSystemRights;
            if ((rule.FileSystemRights & WriteRights) != 0 || (rights & (GenericAll | GenericWrite)) != 0)
            {
                return FriendlyName(sid);
            }
        }

        return null;
    }

    // Цели ссылок внутри пакета + Data\: туда программа пишет.
    internal static List<string> DataTargets(string root, AppProfile? profile)
    {
        var result = new List<string>();
        var data = Path.Combine(root, PackageLayout.DataFolder);
        if (Directory.Exists(data))
        {
            result.Add(data);
        }

        if (profile is null)
        {
            return result;
        }

        foreach (var link in profile.AllLinks())
        {
            try
            {
                var target = Path.GetFullPath(PathTokens.Expand(link.Target, profile)).TrimEnd('\\');
                if (IsSameOrUnder(target, root) && !IsSameOrUnder(target, data) &&
                    !IsSameOrUnder(target, Path.Combine(root, ConfigStore.PortableDirectoryName)))
                {
                    result.Add(target);
                }
            }
            catch
            {
                // битый путь поймает verify
            }
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Папки внутри пакета, где лежат exe служб из ServicesPreRun.bat. Путь службы записан
    // как на C: (через ссылку) — переводим его в папку пакета по правилам ссылок.
    internal static List<string> ServiceFolders(string root, AppProfile? profile)
    {
        var result = new List<string>();
        if (profile is null)
        {
            return result;
        }

        var script = Path.Combine(root, ConfigStore.PortableDirectoryName, AutoPortableBuilder.ServicesPreRunFile);
        if (!File.Exists(script))
        {
            return result;
        }

        var links = new List<(string Source, string Target)>();
        foreach (var link in profile.AllLinks())
        {
            try
            {
                links.Add((Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\'),
                           Path.GetFullPath(PathTokens.Expand(link.Target, profile)).TrimEnd('\\')));
            }
            catch
            {
                // битый путь поймает verify
            }
        }

        foreach (var line in File.ReadLines(script))
        {
            if (AutoPortableBuilder.ParseServiceLine(line) is not { } service)
            {
                continue;
            }

            var image = RollbackDrill.NormalizeImagePath(service.BinPath.Replace("%%", "%"));
            var dir = Path.GetDirectoryName(image)?.TrimEnd('\\');
            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }

            foreach (var (source, target) in links.OrderByDescending(l => l.Source.Length))
            {
                if (!IsSameOrUnder(dir, source))
                {
                    continue;
                }

                var inPackage = (target + dir[source.Length..]).TrimEnd('\\');
                if (IsSameOrUnder(inPackage, root))
                {
                    result.Add(inPackage);
                }

                break;
            }
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool Icacls(Action<string> log, string path, params string[] args)
    {
        var arguments = $"\"{path}\" " + string.Join(' ', args) + " /C /Q";
        try
        {
            using var process = Process.Start(new ProcessStartInfo(IcaclsPath, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode == 0)
            {
                return true;
            }

            log($"  icacls {string.Join(' ', args)} не прошёл для {path}: {output.Trim()}");
            return false;
        }
        catch (Exception ex)
        {
            log($"  icacls не запустился для {path}: {ex.Message}");
            return false;
        }
    }

    private static string Sid(SecurityIdentifier sid) => "*" + sid.Value;

    private static string FriendlyName(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch
        {
            return sid.Value;
        }
    }

    private static bool IsSameOrUnder(string path, string root)
    {
        var p = path.TrimEnd('\\');
        var r = root.TrimEnd('\\');
        return p.Equals(r, StringComparison.OrdinalIgnoreCase) ||
               p.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
