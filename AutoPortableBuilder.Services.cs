using System.Text;
using Microsoft.Win32;

namespace ClubPortableLinker;

// Службы и драйверы программы. Ветка службы в реестре пакета ничего не даёт: диспетчер
// служб (SCM) читает Services только при загрузке Windows, поэтому служба, импортированная
// reg-файлом, «не существует» до перезагрузки (sc query → 1060). А бездисковый ПК при
// перезагрузке откатывает реестр — то есть в клубе службы пакета не было бы НИКОГДА.
//
// Живые случаи: BlueStacks (драйвер гипервизора — эмулятор не стартует), Rockstar Games
// Launcher («Rockstar Service» — без неё лаунчер не ставит и не запускает игры). На
// сборочном ПК всё работало, потому что службы зарегистрировал установщик.
//
// Лечение общее: при сборке находим службы, чей exe/sys лежит в папках программы, и пишем
// .portable\ServicesPreRun.bat — он регистрирует отсутствующие службы через sc create перед
// каждым запуском. Если служба уже есть (ПК со своей установкой, повторный запуск), sc query
// проходит и ничего не трогается.
public static partial class AutoPortableBuilder
{
    internal const string ServicesPreRunFile = "ServicesPreRun.bat";
    private const string ServicesCallLine = "call \"%~dp0ServicesPreRun.bat\"";

    internal sealed record PackageService(
        string Name, int Type, int Start, string ImagePath, string DisplayName, string ObjectName,
        // Права для «sc sdset», если установщик разрешил запуск обычным пользователям (ServiceSddl).
        string UserSddl = "");

    // Службы этой машины, чей исполняемый файл лежит внутри путей программы (источников
    // ссылок). Общие корни (Program Files целиком, профиль) не годятся: под ними живут
    // службы чужих программ.
    internal static List<PackageService> FindProgramServices(AppProfile profile)
    {
        var roots = ServiceRoots(profile);
        var result = new List<PackageService>();
        if (roots.Count == 0)
        {
            return result;
        }

        RegistryKey? services;
        try
        {
            services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        }
        catch
        {
            return result;
        }

        using (services)
        {
            foreach (var name in services?.GetSubKeyNames() ?? [])
            {
                try
                {
                    using var key = services!.OpenSubKey(name);
                    var raw = key?.GetValue("ImagePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
                    if (raw.Length == 0)
                    {
                        continue;
                    }

                    var image = RollbackDrill.NormalizeImagePath(raw);
                    if (!roots.Any(root => image.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    // Программу удалили или она переехала, а запись службы осталась (старый Epic после
                    // перехода на новый): нести в пакет службу без файла незачем.
                    if (!File.Exists(image) && !(PackageFileOf(profile, image) is { } packed && File.Exists(packed)))
                    {
                        continue;
                    }

                    var type = Convert.ToInt32(key!.GetValue("Type", 16));
                    // Только настоящие службы и драйверы. Type 0 — служебные ветки без SCM.
                    if (type is not (1 or 2 or 16 or 32 or 0x110 or 0x120))
                    {
                        continue;
                    }

                    using var security = key.OpenSubKey("Security");
                    result.Add(new PackageService(
                        name,
                        type,
                        Convert.ToInt32(key.GetValue("Start", 3)),
                        raw,
                        key.GetValue("DisplayName", name) as string ?? name,
                        key.GetValue("ObjectName", "") as string ?? "",
                        ServiceSddl(security?.GetValue("Security") as byte[])));
                }
                catch
                {
                    // ветка без прав на чтение — не наша забота
                }
            }
        }

        return result.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> ServiceRoots(AppProfile profile)
    {
        var broad = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
        }.Where(p => p.Length > 0).Select(p => p.TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var roots = new List<string>();
        foreach (var link in profile.AllLinks())
        {
            try
            {
                var source = Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\');
                if (source.Length > 3 && !broad.Contains(source))
                {
                    roots.Add(source);
                }
            }
            catch
            {
                // битый путь — его поймает verify
            }
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Строка «зарегистрировать, если нет». Всё, что уходит в .bat, экранируем: % удваиваем
    // (иначе cmd раскроет переменную), кавычки внутри binPath — через \", как ждёт sc.
    internal static string ServiceCreateLine(PackageService service)
    {
        static string Bat(string value) => value.Replace("%", "%%");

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
        var name = Bat(service.Name.Replace("\"", ""));
        var display = Bat(service.DisplayName.Replace("\"", "'"));
        // Именная учётка (не LocalSystem/LocalService/NetworkService) на чужом ПК не
        // существует — регистрируем под системой, иначе sc create упадёт целиком.
        var account = service.ObjectName.Trim();
        var obj = type is "own" or "share"
                  && account.Length > 0
                  && (account.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)
                      || account.StartsWith("NT AUTHORITY\\", StringComparison.OrdinalIgnoreCase))
            ? $" obj= \"{Bat(account)}\""
            : "";
        var binPath = Bat(service.ImagePath.Replace("\"", "\\\""));

        // «&&» связывает сильнее «||»: права ставим только службе, которую создали сами.
        var rights = service.UserSddl.Length > 0 ? $" && sc sdset \"{name}\" \"{service.UserSddl}\" >nul 2>nul" : "";
        return $"sc query \"{name}\" >nul 2>nul || sc create \"{name}\" type= {type} start= {start} binPath= \"{binPath}\" DisplayName= \"{display}\"{obj} >nul 2>nul{rights}";
    }

    // Записать (или убрать) ServicesPreRun.bat и строку его вызова в PortablePreRun.bat.
    // Возвращает число служб. Файл переписывается целиком: он наш и только наш.
    internal static int WriteServicesPreRun(AppProfile profile, string portableRoot, Action<string> log)
    {
        // Чужую службу (NVIDIA, AnyDesk, Tailscale…) в пакет не берём: sc create регистрировал
        // бы её на каждом клиентском ПК при каждом запуске лаунчера.
        var services = new List<PackageService>();
        foreach (var service in FindProgramServices(profile))
        {
            var owner = ForeignSoftware.OwnerOfService(profile.Name, service.Name, service.DisplayName, service.ImagePath);
            if (owner is null)
            {
                services.Add(service);
            }
            else
            {
                log($"Служба пропущена: {service.Name} — принадлежит другой программе ({owner}).");
            }
        }

        var dir = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName);
        var scriptPath = Path.Combine(dir, ServicesPreRunFile);
        var preRunPath = Path.Combine(dir, "PortablePreRun.bat");

        AddFromPreviousScript(profile, scriptPath, services);
        // До проверки прав: служба с файлом, открытым всем, своих прав не получит.
        PackageAcl.CloseMovedFiles(portableRoot, profile, log);
        for (var i = 0; i < services.Count; i++)
        {
            services[i] = services[i] with { UserSddl = UserRightsFor(profile, services[i]) };
        }

        var rights = WithPreviousRights(profile, scriptPath, FindRegistryRights(profile));
        if (services.Count == 0 && rights.Count == 0)
        {
            if (File.Exists(scriptPath))
            {
                File.Delete(scriptPath);
            }

            RemoveServicesCall(preRunPath);
            return 0;
        }

        Directory.CreateDirectory(dir);

        // Только ASCII в теле: cmd читает .bat в OEM-кодировке до chcp, и кириллица в
        // комментариях на чужой системе превращается в мусор, ломающий строки.
        var script = new StringBuilder()
            .AppendLine("@echo off")
            .AppendLine("rem Services of this package. After reg import a service does not exist for Windows")
            .AppendLine("rem until reboot, and a diskless PC rolls the registry back on reboot. Register the")
            .AppendLine("rem missing ones now; existing services are left untouched.");
        foreach (var service in services)
        {
            script.AppendLine(ServiceCreateLine(service));
            if (service.Start is 0 or 1 or 2)
            {
                // Автостарт без перезагрузки не наступит — запускаем сами.
                script.AppendLine($"sc start \"{service.Name.Replace("%", "%%").Replace("\"", "")}\" >nul 2>nul");
            }
        }

        if (rights.Count > 0)
        {
            // Пользовательской части прав на это не хватит, а PowerShell стоит полсекунды.
            script
                .AppendLine("rem .reg files carry no permissions: let users write where the program allowed it.")
                .AppendLine("if /i \"%CPL_PHASE%\"==\"user\" exit /b 0");
            foreach (var line in RegistryRightsLines(rights))
            {
                script.AppendLine(line);
            }
        }

        script.AppendLine("exit /b 0");
        File.WriteAllText(scriptPath, script.ToString(), new UTF8Encoding(false));

        EnsureServicesCall(preRunPath);
        if (services.Count > 0)
        {
            log($"Службы программы ({services.Count}) регистрируются на запуске: {string.Join(", ", services.Select(s => s.Name))}");
        }

        if (rights.Count > 0)
        {
            log($"Права веток реестра возвращаются на запуске: {string.Join(", ", rights.Select(r => r.Key).Distinct(StringComparer.OrdinalIgnoreCase))}");
        }

        return services.Count + rights.Count;
    }

    // Скрипт переписывается по тому, что видно на этом ПК, а служба пакета здесь может быть не заведена
    // или заведена самим пакетом, уже без прав установщика. Прежний скрипт лежит на игровом диске и
    // исполняется под админом, поэтому строки из него не переносим: берём поля, проверяем и собираем
    // строку заново. Дописанное в хвост и чужие exe так не переживают пересборку.
    internal static void AddFromPreviousScript(AppProfile profile, string scriptPath, List<PackageService> services)
    {
        if (!File.Exists(scriptPath))
        {
            return;
        }

        foreach (var line in File.ReadAllLines(scriptPath))
        {
            if (ParsePreviousService(line) is not { } old)
            {
                continue;
            }

            var index = services.FindIndex(s => s.Name.Equals(old.Name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                if (services[index].UserSddl.Length == 0)
                {
                    services[index] = services[index] with { UserSddl = old.UserSddl };
                }
            }
            else if (ForeignSoftware.OwnerOfService(profile.Name, old.Name, old.DisplayName, old.ImagePath) is null
                     && PackageFileOf(profile, RollbackDrill.NormalizeImagePath(old.ImagePath)) is { } file && File.Exists(file))
            {
                services.Add(old);
            }
        }
    }

    private static readonly System.Text.RegularExpressions.Regex PreviousServiceRegex = new(
        @"^sc query ""(?<name>[^""]+)"" >nul 2>nul \|\| sc create ""\k<name>"" type= (?<type>kernel|filesys|share|own) start= (?<start>boot|system|auto|demand|disabled) "
        + @"binPath= ""(?<bin>(?:\\""|[^""])*)"" DisplayName= ""(?<display>[^""]*)""(?: obj= ""(?<obj>[^""]*)"")? >nul 2>nul",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static PackageService? ParsePreviousService(string line)
    {
        var match = PreviousServiceRegex.Match(line);
        string Field(string name) => match.Groups[name].Value.Replace("%%", "%");
        var image = Field("bin").Replace("\\\"", "\"");
        // Путь в binPath для cmd стоит вне кавычек («\"»): с такими знаками он стал бы командой.
        if (!match.Success || (Field("name") + image + Field("display") + Field("obj")).Any(ch => char.IsControl(ch) || ch is '&' or '|' or '<' or '>' or '^'))
        {
            return null;
        }

        var sddl = System.Text.RegularExpressions.Regex.Match(line, @"&& sc sdset ""[^""]+"" ""(D:[A-Za-z0-9:;()\-]+)""").Groups[1].Value;
        return new PackageService(
            Field("name"),
            Field("type") switch { "kernel" => 1, "filesys" => 2, "share" => 32, _ => 16 },
            Field("start") switch { "boot" => 0, "system" => 1, "auto" => 2, "disabled" => 4, _ => 3 },
            image, Field("display"), Field("obj"), SafeSddl(sddl));
    }

    // Файл пакета, который стоит за путём Windows: у неподключённого пакета на C: ничего нет.
    // null — путь вообще не из папок этого пакета.
    internal static string? PackageFileOf(AppProfile profile, string windowsPath)
    {
        foreach (var link in profile.AllLinks().OrderByDescending(l => l.Source.Length))
        {
            var source = SafeFullPath(PathTokens.Expand(link.Source, profile));
            var target = SafeFullPath(PathTokens.Expand(link.Target, profile));
            var full = SafeFullPath(windowsPath);
            if (source.Length > 3 && target.Length > 0 && full.StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return target + full[source.Length..];
            }
        }

        return null;
    }

    internal sealed record ServiceLine(string Name, string BinPath, string DisplayName);

    private static readonly System.Text.RegularExpressions.Regex ServiceCreateRegex = new(
        @"sc create ""(?<name>[^""]+)"".*?binPath= ""(?<bin>(?:\\""|[^""])*)"".*?DisplayName= ""(?<display>[^""]*)""",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Разбирает строку «sc query … || sc create …» из ServicesPreRun.bat.</summary>
    internal static ServiceLine? ParseServiceLine(string line)
    {
        var match = ServiceCreateRegex.Match(line);
        return match.Success
            ? new ServiceLine(match.Groups["name"].Value, match.Groups["bin"].Value.Replace("\\\"", "\""), match.Groups["display"].Value)
            : null;
    }

    /// <summary>Службы из ServicesPreRun.bat пакета, принадлежащие другой программе.</summary>
    internal static List<(ServiceLine Service, string Owner)> ForeignServices(AppProfile profile, string portableRoot)
    {
        var result = new List<(ServiceLine, string)>();
        var path = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, ServicesPreRunFile);
        if (!File.Exists(path))
        {
            return result;
        }

        foreach (var line in File.ReadLines(path))
        {
            if (ParseServiceLine(line) is { } service &&
                ForeignSoftware.OwnerOfService(profile.Name, service.Name, service.DisplayName, service.BinPath) is { } owner)
            {
                result.Add((service, owner));
            }
        }

        return result;
    }

    /// <summary>Вычёркивает строки чужих служб из ServicesPreRun.bat. Возвращает число служб.</summary>
    internal static int RemoveForeignServices(AppProfile profile, string portableRoot, Action<string> log)
    {
        var foreign = ForeignServices(profile, portableRoot);
        if (foreign.Count == 0)
        {
            return 0;
        }

        var names = foreign.Select(f => f.Service.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, ServicesPreRunFile);
        var kept = File.ReadAllLines(path)
            .Where(line => !(line.TrimStart().StartsWith("sc ", StringComparison.OrdinalIgnoreCase) &&
                             names.Any(name => line.Contains("\"" + name + "\"", StringComparison.OrdinalIgnoreCase))))
            .ToList();
        File.WriteAllLines(path, kept, new UTF8Encoding(false));
        foreach (var (service, owner) in foreign)
        {
            log($"  ЧУЖАЯ СЛУЖБА убрана из ServicesPreRun.bat: {service.Name} ({owner})");
        }

        return foreign.Count;
    }

    private static void EnsureServicesCall(string preRunPath)
    {
        var lines = File.Exists(preRunPath)
            ? File.ReadAllLines(preRunPath).ToList()
            : ["@echo off", "exit /b 0"];

        if (lines.Any(l => l.Contains(ServicesPreRunFile, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        // Сразу после «@echo off»: службы нужны раньше всего остального (BlueStacks-блок
        // и прочие профили уже могут на них рассчитывать).
        var echoAt = lines.FindIndex(l => l.Trim().Equals("@echo off", StringComparison.OrdinalIgnoreCase));
        lines.Insert(echoAt >= 0 ? echoAt + 1 : 0, ServicesCallLine);
        if (echoAt < 0)
        {
            lines.Insert(0, "@echo off");
        }

        File.WriteAllLines(preRunPath, lines, new UTF8Encoding(false));
    }

    private static void RemoveServicesCall(string preRunPath)
    {
        if (!File.Exists(preRunPath))
        {
            return;
        }

        var lines = File.ReadAllLines(preRunPath).ToList();
        if (lines.RemoveAll(l => l.Contains(ServicesPreRunFile, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            File.WriteAllLines(preRunPath, lines, new UTF8Encoding(false));
        }
    }
}
