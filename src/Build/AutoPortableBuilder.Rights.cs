using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ClubPortableLinker;

// То, что установщик делает помимо файлов и значений реестра и что на чистом ПК терялось
// (прогон пакетов на чистой Windows 24.12.2026):
//  • права службы — «sc create» даёт обычные, и battlenet_helpersvc игрок без админа уже не запустит;
//  • права ветки реестра — .reg их не хранит: Ubisoft Connect не может писать в Installs и просит UAC;
//  • COM-сервер программы — ключ зовётся GUID-ом, по имени программы его не найти;
//  • папка настроек, которая появляется после первого запуска, — собранный до него пакет (RSI) её не взял.
public static partial class AutoPortableBuilder
{
    // Обычные пользователи во всех видах, как их называют установщики. Другим учёткам прав не раздаём:
    // на чужом ПК их нет.
    private static readonly string[] OrdinaryUsers = ["S-1-1-0", "S-1-5-11", "S-1-5-4", "S-1-5-32-545"];

    // ---------- права служб ----------

    private const int ServiceStartStopRights = 0x70;        // запуск, остановка, пауза
    private const int ServiceSafeRights = 0x201FD;          // то же и чтение; без настройки, удаления и смены прав
    private const string ServiceDefaultSddl =
        "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";

    // SDDL для «sc sdset» или "", если обычных прав хватает. Дескриптор собираем сами: из прав установщика
    // берём ровно то, что он дал, кроме настройки, удаления и смены прав. BlueStacks разрешает пользователю менять драйвер — это готовый
    // путь к правам админа, такое на клубные ПК не разносим.
    internal static string ServiceSddl(byte[]? descriptor)
    {
        if (descriptor is null)
        {
            return "";
        }

        RawAcl? acl;
        try
        {
            acl = new RawSecurityDescriptor(descriptor, 0).DiscretionaryAcl;
        }
        catch (ArgumentException)
        {
            return "";
        }

        var extra = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var ace in acl?.OfType<CommonAce>() ?? [])
        {
            var rights = ace.AccessMask & ServiceSafeRights;
            if (ace.AceQualifier == AceQualifier.AccessAllowed && (rights & ServiceStartStopRights) != 0 && OrdinaryUsers.Contains(ace.SecurityIdentifier.Value))
            {
                extra[ace.SecurityIdentifier.Value] = extra.GetValueOrDefault(ace.SecurityIdentifier.Value) | rights;
            }
        }

        return extra.Count == 0
            ? ""
            : ServiceDefaultSddl + string.Concat(extra.Select(e => $"(A;;0x{e.Value:x};;;{e.Key})"));
    }

    // Права, с которыми пакет создаст службу. Служба работает от SYSTEM: если её файлы может подменить
    // любой игрок, право запустить её дало бы ему права SYSTEM — такой оставляем обычные. Служба на этом ПК
    // могла быть уже пересоздана пакетом без прав установщика, тогда они берутся из рецепта.
    internal static string UserRightsFor(AppProfile profile, PackageService service, Func<string, string?>? broadWriter = null)
    {
        var sddl = service.UserSddl.Length > 0 ? service.UserSddl : RecipeSddl(service.Name);
        if (sddl.Length == 0)
        {
            return "";
        }

        // Смотрим сам файл пакета: ссылки на C: может не быть, и «прав не видно» сошло бы за «закрыто».
        var image = RollbackDrill.NormalizeImagePath(service.ImagePath);
        image = PackageFileOf(profile, image) ?? image;
        broadWriter ??= path => Path.Exists(path) ? PackageAcl.BroadWriter(path) : "файла нет";
        return new[] { image, Path.GetDirectoryName(image) ?? "" }.Any(p => p.Length > 0 && broadWriter(p) is not null) ? "" : sddl;
    }

    private static string RecipeSddl(string serviceName) =>
        SafeSddl(RecipeStore.BuiltIn.SelectMany(r => r.Services)
            .FirstOrDefault(s => s.Name.Equals(serviceName, StringComparison.OrdinalIgnoreCase))?.Sddl ?? "");

    // Права из текста (рецепт, прежний скрипт) — через то же сито, что и снятые с живой службы.
    private static string SafeSddl(string sddl)
    {
        if (sddl.Length == 0)
        {
            return "";
        }

        try
        {
            var descriptor = new RawSecurityDescriptor(sddl);
            var bytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(bytes, 0);
            return ServiceSddl(bytes);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "";
        }
    }

    // ---------- права веток реестра ----------

    internal sealed record RegistryRight(string Key, string Sid, int Rights, int Inheritance);

    // Ветки программы (HKLM\SOFTWARE, не Microsoft и не Classes), куда она сама разрешила писать обычным
    // пользователям. Смотрим только права, записанные на самой ветке: унаследованные придут от родителя.
    internal static List<RegistryRight> FindRegistryRights(AppProfile profile)
    {
        var result = new List<RegistryRight>();
        foreach (var key in PackageMachineKeys(profile))
        {
            try
            {
                using var opened = Registry.LocalMachine.OpenSubKey(key, RegistryKeyPermissionCheck.Default, RegistryRights.ReadPermissions);
                foreach (RegistryAccessRule rule in opened?.GetAccessControl(AccessControlSections.Access).GetAccessRules(true, false, typeof(SecurityIdentifier)) ?? new AuthorizationRuleCollection())
                {
                    if (rule.AccessControlType == AccessControlType.Allow && OrdinaryUsers.Contains(rule.IdentityReference.Value)
                        && (rule.RegistryRights & (RegistryRights.SetValue | RegistryRights.CreateSubKey)) != 0)
                    {
                        result.Add(new RegistryRight(key, rule.IdentityReference.Value, (int)rule.RegistryRights, (int)rule.InheritanceFlags));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // права не прочитались — ветка останется с обычными, как раньше
            }
        }

        return result;
    }

    private static readonly Regex RightItem = new(@"'(?<sid>S-[0-9-]+)\|(?<rights>\d{1,9})\|(?<inherit>[0-3])\|(?<key>SOFTWARE\\(?:[^'|""]|'')+)'",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Ветка здесь может быть создана из .reg, уже без прав, или её нет вовсе (пакет не подключён): тогда
    // права берём из прежнего скрипта. Только для веток этого пакета и только обычным пользователям.
    internal static List<RegistryRight> WithPreviousRights(AppProfile profile, string scriptPath, List<RegistryRight> found)
    {
        if (!File.Exists(scriptPath))
        {
            return found;
        }

        var own = PackageMachineKeys(profile).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previous = RightItem.Matches(File.ReadAllText(scriptPath))
            .Select(m => new RegistryRight(m.Groups["key"].Value.Replace("''", "'").Replace("%%", "%"), m.Groups["sid"].Value,
                int.Parse(m.Groups["rights"].Value) & (int)RegistryRights.FullControl, int.Parse(m.Groups["inherit"].Value)))
            .Where(r => own.Contains(r.Key) && OrdinaryUsers.Contains(r.Sid) && r.Rights != 0
                        && !found.Any(f => f.Key.Equals(r.Key, StringComparison.OrdinalIgnoreCase)))
            .Distinct();
        return [.. found, .. previous];
    }

    private static readonly Regex MachineKeyLine = new(@"^\[HKEY_LOCAL_MACHINE\\(SOFTWARE\\[^\]]+)\]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static List<string> PackageMachineKeys(AppProfile profile)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in PortableEngine.CollectRegistryFilesForApply(profile))
        {
            try
            {
                foreach (Match match in MachineKeyLine.Matches(File.ReadAllText(PathTokens.Expand(file, profile))))
                {
                    if (IsProgramBranch(match.Groups[1].Value))
                    {
                        keys.Add(match.Groups[1].Value);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // нет файла — об этом скажет проверка пакета
            }
        }

        return [.. keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)];
    }

    // Права раздаём только внутри ветки производителя: Microsoft, Classes и Policies — это Windows.
    internal static bool IsProgramBranch(string key)
    {
        var parts = key.Split('\\').Skip(1).SkipWhile(p => p.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase)).ToList();
        return parts.Count > 0 && parts[0].Length > 0
               && !new[] { "Microsoft", "Classes", "Policies", "ClubPortableLinker" }.Contains(parts[0], StringComparer.OrdinalIgnoreCase)
               && !key.Any(c => char.IsControl(c) || c is '"' or '|');
    }

    // Строки для ServicesPreRun.bat. Ни одной двойной кавычки внутри команды и ни одного одиночного «%».
    internal static List<string> RegistryRightsLines(IEnumerable<RegistryRight> rights)
    {
        const int maxLine = 6000;   // предел строки cmd — 8191
        var lines = new List<string>();
        var items = new StringBuilder();
        void Flush()
        {
            if (items.Length > 0)
            {
                lines.Add("powershell -NoProfile -Command \"foreach($i in @(" + items + ")){ $p=$i.Split('|'); "
                    + "$k=[Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($p[3],[Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree,[Security.AccessControl.RegistryRights]'ReadPermissions,ChangePermissions'); "
                    + "if($k){ $a=$k.GetAccessControl(); $s=New-Object Security.Principal.SecurityIdentifier($p[0]); "
                    + "$a.AddAccessRule((New-Object Security.AccessControl.RegistryAccessRule($s,[Security.AccessControl.RegistryRights][int]$p[1],[Security.AccessControl.InheritanceFlags][int]$p[2],[Security.AccessControl.PropagationFlags]0,[Security.AccessControl.AccessControlType]0))); "
                    + "$k.SetAccessControl($a); $k.Close() } }\" >nul 2>nul");
                items.Clear();
            }
        }

        foreach (var right in rights)
        {
            var item = $"'{right.Sid}|{right.Rights}|{right.Inheritance}|{right.Key.Replace("'", "''").Replace("%", "%%")}'";
            if (items.Length + item.Length > maxLine)
            {
                Flush();
            }

            items.Append(items.Length > 0 ? "," : "").Append(item);
        }

        Flush();
        return lines;
    }

    // ---------- что из этого пакет ещё не умеет ----------

    // Права, которые есть на этом ПК, но которых нет в скрипте пакета (собран старым линкером).
    internal static List<string> MissingRights(AppProfile profile, string portableRoot)
    {
        // Лёгкий пакет: лаунчер в образе, права его служб и веток переживают откат вместе с ним.
        if (!profile.AllLinks().Any())
        {
            return [];
        }

        var script = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, ServicesPreRunFile);
        var text = File.Exists(script) ? File.ReadAllText(script) : "";
        // Пакет здесь может быть не подключён: тогда живой службы нет, но в его скрипте она записана.
        var services = FindProgramServices(profile);
        AddFromPreviousScript(profile, script, services);
        return
        [
            .. services
                .Where(s => UserRightsFor(profile, s).Length > 0
                            && ForeignSoftware.OwnerOfService(profile.Name, s.Name, s.DisplayName, s.ImagePath) is null
                            && !text.Contains($"sc sdset \"{s.Name}\"", StringComparison.OrdinalIgnoreCase))
                .Select(s => "служба " + s.Name),
            .. FindRegistryRights(profile)
                .Where(r => !text.Contains("|" + r.Key.Replace("'", "''").Replace("%", "%%") + "'", StringComparison.OrdinalIgnoreCase))
                .Select(r => "ветка " + r.Key)
                .Distinct(StringComparer.OrdinalIgnoreCase)
        ];
    }

    internal static List<string> MissingComServers(AppProfile profile, string portableRoot, IRegistryView registry)
    {
        if (!profile.AllLinks().Any())
        {
            return [];
        }

        var covered = GameSync.ReadCoveredRegistryKeys(profile);
        return ProgramFootprint.ComServerKeys(registry, RollbackDrill.ProgramRoots(profile, portableRoot))
            .Where(key => !covered.Any(c => GameSync.KeyCoveredBy(key, c)))
            .ToList();
    }

    // Папки данных, которые особое правило кладёт в пакет, но которых не было на диске в день сборки.
    // Берём только настройки (AppData, ProgramData, «Документы»): саму программу в пакете могли не
    // держать намеренно.
    internal static List<string> MissingRuleFolders(AppProfile profile, string portableRoot)
    {
        var sources = profile.AllLinks().Select(l => SafeFullPath(PathTokens.Expand(l.Source, profile))).Where(p => p.Length > 0).ToList();
        if (sources.Count == 0)
        {
            return [];
        }

        var paths = profile.AllLinks()
            .SelectMany(link => new[] { PathTokens.Expand(link.Source, profile), PathTokens.Expand(link.Target, profile) })
            .Where(path => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var clone = JsonSerializer.Deserialize<AppProfile>(JsonSerializer.Serialize(profile))!;
        clone.ConfigDirectory = profile.ConfigDirectory;
        clone.Batches.Clear();

        // Правило пишет свои скрипты на диск — отдаём ему временную папку, пакет не трогаем.
        var probe = Path.Combine(Path.GetTempPath(), "cpl-folders-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            if (!AddSpecialAppRules(clone, paths, probe, new HashSet<string>(StringComparer.OrdinalIgnoreCase), _ => { }))
            {
                return [];
            }
        }
        finally
        {
            try { Directory.Delete(probe, true); } catch { /* временная папка — не критично */ }
        }

        return SettingsFoldersToAdd(clone.Links.Select(l => SafeFullPath(PathTokens.Expand(l.Source, clone))), sources, DataRoots());
    }

    internal static List<string> SettingsFoldersToAdd(IEnumerable<string> byRule, IReadOnlyCollection<string> inPackage, IReadOnlyCollection<string> dataRoots) =>
        byRule
            .Where(folder => folder.Length > 0
                             && dataRoots.Any(r => ProgramFootprint.IsUnder(folder, r) && folder.Length > r.TrimEnd('\\').Length)
                             && !inPackage.Any(p => ProgramFootprint.IsUnder(folder, p) || ProgramFootprint.IsUnder(p, folder))
                             && IsRealNonEmptyFolder(folder))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool IsRealNonEmptyFolder(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            return info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.EnumerateFileSystemInfos().Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return "";
        }
    }
}
