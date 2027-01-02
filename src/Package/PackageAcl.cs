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
//     тот, у кого уже есть права администратора;
//   • путь до папки службы (папки над ней и ссылки) — писать внутрь можно, а переименовать или
//     удалить сам путь нельзя: иначе юзер уберёт закрытую папку целиком и подставит свою.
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

    // Чем убирают с дороги саму папку, не трогая содержимого.
    private const FileSystemRights SwapRights =
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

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

        var (folders, guards) = ServicePath(root, profile);
        foreach (var folder in folders)
        {
            if (OpenCode(folder) is { Count: > 0 } open)
            {
                result.Add(new WeakSpot(open[0], BroadWriter(open[0])!, $"файл службы (работает от SYSTEM), таких в папке: {open.Count}"));
            }
        }

        foreach (var guard in guards)
        {
            if (BroadWriter(guard, SwapRights) is { } who)
            {
                result.Add(new WeakSpot(guard, who, "путь к папке службы: её можно подменить целиком"));
            }
            else if (IsWiped(guard))
            {
                result.Add(new WeakSpot(guard, "никто", WipedText));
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
        dataTargets.AddRange(ProgramFolders(root, profile, dataTargets));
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

        // Права «как было» — до первой правки: по ним «Открыть обратно» вернёт всё на место.
        // Куда программа пишет внутри папок служб, тоже выясняем до правок.
        var (services, guards) = ServicePath(root, profile);
        var writable = services.SelectMany(WritableInside).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!RememberAcl(root, [root, .. dataTargets, .. services, .. guards, .. writable, .. services.SelectMany(OpenCode)], log))
        {
            return false;
        }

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

        // 2а. Путь до папок служб. Сверху вниз: права ниже считаются от уже поправленных.
        foreach (var guard in guards)
        {
            ok &= GuardPath(guard, guards.Any(g => RewritesOwnAcl(g) && string.Equals(Path.GetDirectoryName(g), guard, StringComparison.OrdinalIgnoreCase)), log);
        }

        // 3. Папки exe служб — как Program Files: только чтение. Последним шагом, потому что
        //    папка службы может лежать внутри (или совпадать с) папкой данных из шага 2.
        foreach (var folder in services)
        {
            ok &= Icacls(log, folder, "/grant:r", $"{admins}:(OI)(CI)F", $"{system}:(OI)(CI)F", $"{users}:(OI)(CI)RX");
            ok &= Icacls(log, folder, "/inheritance:r");
            ok &= Icacls(log, folder, "/remove:g", broadExceptUsers);
            ok &= InheritRights(OpenCode(folder), log);
        }

        // 4. Но логи, кэш и настройки внутри папки службы программа пишет без админа (в Program
        //    Files такие права ей выдаёт установщик, а при переезде они теряются). Исполняемых
        //    файлов там нет — службу через них не подменить.
        foreach (var place in writable)
        {
            ok &= Icacls(log, place, "/grant", Directory.Exists(place) ? $"{users}:(OI)(CI)M" : $"{users}:M");
            log($"  программа сюда пишет, оставляю открытым: {place}");
        }

        var left = FindWeakSpots(root, profile);
        foreach (var spot in left)
        {
            log($"  всё ещё открыто на запись: {spot.Path} ({spot.Who})");
        }

        if (ok && left.Count == 0)
        {
            log("Права пакета: обычным пользователям — только чтение служебных файлов и папок служб, данные программы — как раньше.");
        }

        return ok && left.Count == 0;
    }

    /// <summary>
    /// Папка службы закрыта, а файлы в ней снова открыты: самообновление собирает их в соседней папке
    /// и переносит, а перенесённый файл сохраняет права старого места (Epic, 25.12.2026). Возвращает
    /// таким права их папки. Папки, которые не закрыты, и пакет, открытый человеком, не трогает.
    /// </summary>
    public static void CloseMovedFiles(string portableRoot, AppProfile? profile, Action<string> log)
    {
        var root = Path.GetFullPath(portableRoot).TrimEnd('\\');
        var open = ServicePath(root, profile).Folders.Where(f => BroadWriter(f) is null).SelectMany(OpenCode).ToList();
        if (open.Count == 0 || PackageWatchState.Load(root).KeepOpen || !RememberAcl(root, open, log))
        {
            return;
        }

        if (InheritRights(open, log))
        {
            log($"Файлы служб после обновления программы были открыты на запись всем ({open.Count}) — закрыл.");
        }
    }

    // Исполняемые файлы рядом со службой, которые может менять любой юзер.
    private static List<string> OpenCode(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder)
                .Where(f => CodeExtensions.Contains(Path.GetExtension(f)) && BroadWriter(f) is not null)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // Убрать у файлов свои и устаревшие унаследованные права: Windows пересчитает их от папки.
    private static bool InheritRights(IEnumerable<string> files, Action<string> log)
    {
        var ok = true;
        foreach (var file in files)
        {
            try
            {
                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                new FileInfo(file).SetAccessControl(security);
            }
            catch (Exception ex)
            {
                ok = false;
                log($"  права не выставлены: {file}: {ex.Message}");
            }
        }

        return ok;
    }

    // Программа, которая запускается прямо из пакета, а не из Data\ (портативная сборка в
    // <пакет>\App\…): она пишет рядом с собой, и закрыть её папку — сломать её. Папка — верхняя
    // под корнем. exe в самом корне = корень и есть данные, такой пакет не закрываем.
    internal static List<string> ProgramFolders(string root, AppProfile? profile, IReadOnlyCollection<string> dataTargets)
    {
        var result = new List<string>();
        foreach (var batch in profile?.AllBatches() ?? [])
        {
            string exe;
            try
            {
                exe = Path.GetFullPath(PathTokens.Expand(batch.TargetExe, profile!));
            }
            catch
            {
                continue;   // битый путь поймает verify
            }

            if (!IsSameOrUnder(exe, root) || dataTargets.Any(t => IsSameOrUnder(exe, t))
                || IsSameOrUnder(exe, Path.Combine(root, ConfigStore.PortableDirectoryName)))
            {
                continue;
            }

            var top = exe[(root.Length + 1)..].Split('\\')[0];
            result.Add(exe.Length == root.Length + 1 + top.Length ? root : Path.Combine(root, top));
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".ocx", ".cpl", ".drv", ".node", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".msi", ".scr", ".com", ".jar", ".py"
    };

    private static readonly HashSet<string> WritableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "logs", "log", "cache", "webcache", "temp", "tmp", "crashes", "crashdumps", "dumps", "saves", "savegames", "screenshots", "settings", "config", "userdata"
    };

    /// <summary>
    /// Куда программа пишет внутри папки службы: подпапки и файлы первого уровня без кода, у
    /// которых говорящее имя или есть данные новее самой программы (установщик кладёт всё разом,
    /// значит более новое записала она сама).
    /// </summary>
    internal static List<string> WritableInside(string folder)
    {
        var result = new List<string>();
        try
        {
            var code = Directory.EnumerateFiles(folder).Where(f => CodeExtensions.Contains(Path.GetExtension(f))).ToList();
            var installed = (code.Count == 0
                ? Directory.GetCreationTimeUtc(folder)
                : code.Max(f => Later(File.GetLastWriteTimeUtc(f), File.GetCreationTimeUtc(f)))).AddMinutes(10);

            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (!CodeExtensions.Contains(Path.GetExtension(file)) && File.GetLastWriteTimeUtc(file) > installed)
                {
                    result.Add(file);
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(folder))
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                // Не досмотрели (слишком много файлов) — считаем, что код там есть, и не открываем.
                var files = Directory.EnumerateFiles(sub, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
                }).Take(20001).ToList();
                if (files.Count > 20000 || files.Any(f => CodeExtensions.Contains(Path.GetExtension(f)))) continue;
                if (WritableNames.Contains(Path.GetFileName(sub)) || files.Any(f => File.GetLastWriteTimeUtc(f) > installed))
                {
                    result.Add(sub);
                }
            }
        }
        catch
        {
            // не прочитали — лишнего не открываем
        }

        return result;
    }

    private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

    // SDDL мест пакета до закрытия. Уже запомнены — новые места дописываем, старые не трогаем:
    // повторное закрытие не должно затереть исходные права закрытыми.
    private static bool RememberAcl(string root, IEnumerable<string> places, Action<string> log)
    {
        try
        {
            var state = PackageWatchState.Load(root);
            var before = new Dictionary<string, string>(state.AclBefore ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (var place in places)
            {
                var relative = Path.GetRelativePath(root, place);
                if (!before.ContainsKey(relative))
                {
                    before[relative] = Security(place).GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                }
            }

            state.AclBefore = before;
            state.KeepOpen = false;
            state.Save(root);
            return true;
        }
        catch (Exception ex)
        {
            log($"Права не меняю: не удалось запомнить прежние, вернуть их было бы нечем ({ex.Message}).");
            return false;
        }
    }

    /// <summary>
    /// Вернуть права, которые были до закрытия, и больше не закрывать пакет самому. Для случая,
    /// когда программа после закрытия ругается, что не может писать.
    /// </summary>
    public static bool Reopen(string portableRoot, Action<string> log)
    {
        var root = Path.GetFullPath(portableRoot).TrimEnd('\\');
        var state = PackageWatchState.Load(root);
        if (state.AclBefore is not { Count: > 0 } before)
        {
            log("Прежние права не записаны: этот линкер пакет не закрывал.");
            return false;
        }

        var ok = true;
        // Сначала корень: вложенные места могли наследовать от него.
        foreach (var (relative, sddl) in before.OrderBy(p => p.Key == "." ? 0 : p.Key.Length))
        {
            var place = Path.GetFullPath(Path.Combine(root, relative));
            if (!IsSameOrUnder(place, root) || (!Directory.Exists(place) && !File.Exists(place)))
            {
                continue;
            }

            // watch.json лежал в открытом пакете: через подложенную ссылку права ушли бы на чужую папку.
            if (HasLinkInside(root, place))
            {
                ok = false;
                log($"  права не вернул, на пути ссылка: {place}");
                continue;
            }

            try
            {
                var security = Security(place);
                security.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
                if (security is DirectorySecurity folder) new DirectoryInfo(place).SetAccessControl(folder);
                else new FileInfo(place).SetAccessControl((FileSecurity)security);
            }
            catch (Exception ex)
            {
                ok = false;
                log($"  права не вернулись: {place}: {ex.Message}");
            }
        }

        if (ok)
        {
            state.AclBefore = null;
            state.KeepOpen = true;
            state.Save(root);
            log("Права пакета вернул как были. Сам больше не закрываю.");
        }

        return ok;
    }

    private static bool HasLinkInside(string root, string place)
    {
        // Последнее звено — ссылка внутри этого же пакета (путь к службе EA): .NET меняет права самой
        // ссылки, а не её цели. Ссылку наружу не трогаем: её могли подложить.
        var start = place.Length > root.Length && new DirectoryInfo(place).LinkTarget is { } target
                    && IsSameOrUnder(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(place)!, target)), root)
            ? Path.GetDirectoryName(place)!
            : place;
        for (var path = start; path.Length > root.Length; path = Path.GetDirectoryName(path)!)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return true;
        }

        return false;
    }

    /// <summary>Пакет закрывал линкер, и прежние права записаны.</summary>
    public static bool CanReopen(string portableRoot) => PackageWatchState.Load(portableRoot).AclBefore is { Count: > 0 };

    private static FileSystemSecurity Security(string path) => Directory.Exists(path)
        ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
        : new FileInfo(path).GetAccessControl(AccessControlSections.Access);

    // Что проверяем и как это назвать в отчёте.
    private static IEnumerable<(string Path, string What)> ProtectedPlaces(string root, AppProfile? profile)
    {
        yield return (root, "папка пакета");
        var portable = Path.Combine(root, ConfigStore.PortableDirectoryName);
        if (Directory.Exists(portable))
        {
            yield return (portable, "служебная папка (.reg, скрипты запуска)");
        }

        foreach (var name in new[] { "Run.bat", "Stop.bat", PackageUndo.RemoveBat, "Run.cmd", "Stop.cmd" })
        {
            var file = Path.Combine(root, name);
            if (File.Exists(file))
            {
                yield return (file, name);
            }
        }

        foreach (var folder in ServicePath(root, profile).Folders)
        {
            yield return (folder, "папка службы (работает от SYSTEM)");
        }
    }

    // Кто из «всех подряд» может писать сюда (null — никто).
    internal const string WipedText = "права папки стёрты, программа не откроется";

    // Лаунчер сам переписал права своей папки и оставил список пустым (Epic, 22.12.2026):
    // не войти даже администратору, а «юзер писать не может» выглядело как «всё закрыто».
    private static bool IsWiped(string path)
    {
        try
        {
            return new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
                .GetAccessRules(true, true, typeof(SecurityIdentifier)).Count == 0;
        }
        catch
        {
            return false;
        }
    }

    // Папки, чьи права лаунчер переписывает сам, — из рецептов.
    private static bool RewritesOwnAcl(string path) => RecipeStore.All
        .SelectMany(r => r.SelfAclFolders)
        .Any(tail => path.EndsWith("\\" + tail.Trim('\\'), StringComparison.OrdinalIgnoreCase));

    internal static string? BroadWriter(string path) => BroadWriter(path, WriteRights);

    private static string? BroadWriter(string path, FileSystemRights wanted)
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

        // Запрет, действующий на саму папку. Нужен только для «удалить или переименовать».
        var denied = rules.Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Deny && !r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)
                        && r.IdentityReference is SecurityIdentifier sid && (sid == Users || sid == BroadGroups[0] || sid == BroadGroups[1]))
            .Aggregate((FileSystemRights)0, (all, r) => all | r.FileSystemRights);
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
            if ((rule.FileSystemRights & wanted & ~denied) != 0 || (rights & GenericAll) != 0 ||
                (wanted == WriteRights && (rights & GenericWrite) != 0))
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

    // Настоящие папки служб и всё, через что к ним идёт путь внутри пакета: папки над ними и ссылки
    // (EA: «EA Desktop» → «13.778…\\EA Desktop»; icacls по такой ссылке правит только цель).
    internal static (List<string> Folders, List<string> Guards) ServicePath(string root, AppProfile? profile)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var guards = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in ServiceFolders(root, profile).Where(Directory.Exists))
        {
            var rest = new Stack<string>(Path.GetRelativePath(root, folder).Split('\\').Reverse());
            var path = root;
            var hops = 0;
            while (rest.Count > 0)
            {
                var next = Path.Combine(path, rest.Pop());
                if (new DirectoryInfo(next).LinkTarget is not { } target)
                {
                    path = next;
                    if (rest.Count > 0) guards.Add(path);
                    continue;
                }

                guards.Add(next);
                var real = Path.GetFullPath(Path.Combine(path, target)).TrimEnd('\\');
                if (++hops > 16 || !IsSameOrUnder(real, root))
                {
                    path = ""; // ссылка наружу пакета: чужие права не трогаем
                    break;
                }

                foreach (var part in Path.GetRelativePath(root, real).Split('\\').Reverse()) rest.Push(part);
                path = root;
            }

            if (path.Length > 0) folders.Add(path);
        }

        return (folders.ToList(), guards
            .Where(g => !folders.Any(f => IsSameOrUnder(g, f)) || new DirectoryInfo(g).LinkTarget is not null)
            .OrderBy(g => g.Length).ToList());
    }

    // Юзер пишет внутрь, но не может удалить или переименовать саму папку. У ссылки — только чтение.
    // Права ставит .NET, а не icacls: он правит саму ссылку, а не её цель.
    //
    // Лаунчер, который переписывает права своей папки, стирает всё заданное явно, и остаётся пустой
    // список. Такой папке явного не даём: и доступ, и запрет она наследует от папки выше
    // (denyBelow). Администратор переименует её всё равно: у него полный доступ к папке выше.
    private static bool GuardPath(string path, bool denyBelow, Action<string> log)
    {
        try
        {
            var folder = new DirectoryInfo(path);
            var security = new DirectorySecurity();
            if (RewritesOwnAcl(path) && folder.LinkTarget is null)
            {
                security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                folder.SetAccessControl(security);
                return true;
            }

            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var isLink = folder.LinkTarget is not null;
            foreach (var full in new[] { Administrators, LocalSystem })
            {
                security.AddAccessRule(new(full, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            }

            security.AddAccessRule(new(Users, isLink ? FileSystemRights.ReadAndExecute : FileSystemRights.ReadAndExecute | FileSystemRights.Write,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            if (!isLink)
            {
                security.AddAccessRule(new(Users, FileSystemRights.Modify, all, PropagationFlags.InheritOnly, AccessControlType.Allow));
            }

            if (denyBelow)
            {
                security.AddAccessRule(new(Users, FileSystemRights.Delete, InheritanceFlags.ContainerInherit,
                    PropagationFlags.NoPropagateInherit | PropagationFlags.InheritOnly, AccessControlType.Deny));
            }

            folder.SetAccessControl(security);
            return true;
        }
        catch (Exception ex)
        {
            log($"  права не выставлены: {path}: {ex.Message}");
            return false;
        }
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
