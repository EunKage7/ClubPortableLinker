using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace ClubPortableLinker;

// Кто сейчас меняет пакеты на этом ПК. Фоновое слежение — отдельный процесс, и без отметки оно
// влезло бы посреди сборки или репетиции отката, когда ссылки сняты нарочно.
//
// Именованное событие живёт, пока жив хоть один его держатель: упал процесс — Windows убрала
// отметку сама, залипнуть она не может.
public static class MachineGate
{
    private const string WorkName = @"Global\ClubPortableLinker-work";
    private const string WatchName = @"Global\ClubPortableLinker-watch";

    /// <summary>Отметить «идёт работа с пакетами» до Dispose.</summary>
    public static IDisposable? HoldWork() => Hold(WorkName);

    internal static IDisposable? HoldWatch() => Hold(WatchName);

    public static bool WorkRunning => Exists(WorkName);

    public static bool WatchRunning => Exists(WatchName);

    private static IDisposable? Hold(string name)
    {
        try { return new EventWaitHandle(false, EventResetMode.ManualReset, name); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException) { return null; }
    }

    private static bool Exists(string name)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var handle)) return false;
            handle.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;   // есть, но создан процессом с другими правами
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Итог последнего фонового обхода — его показывает «Обслуживание».</summary>
public sealed class WatchSummary
{
    public DateTime AtUtc { get; set; }
    public int Packages { get; set; }
    public List<string> Fixed { get; set; } = [];
    public List<string> Waiting { get; set; } = [];
    public List<string> NeedsYou { get; set; } = [];

    public static WatchSummary From(IReadOnlyList<PackageServiceResult> results, DateTime nowUtc) => new()
    {
        AtUtc = nowUtc,
        Packages = results.Count,
        Fixed = Lines(results, WatchKind.Fixed),
        Waiting = Lines(results, WatchKind.Waiting),
        NeedsYou = Lines(results, WatchKind.NeedsYou)
    };

    /// <summary>Строки одного вида. Одинаковые у разных пакетов складываются в одну: четырнадцать
    /// раз «открыт на запись» человек читать не будет.</summary>
    public static List<string> Lines(IEnumerable<PackageServiceResult> results, WatchKind kind) => results
        .SelectMany(r => r.WatchNotes.Where(n => n.Kind == kind).Select(n => (r.ProfileName, n.Line)))
        .GroupBy(x => x.Line)
        .Select(g =>
        {
            var names = g.Select(x => x.ProfileName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var who = names.Count <= 4 ? string.Join(", ", names) : string.Join(", ", names.Take(3)) + $" и ещё {names.Count - 3}";
            return $"{who}: {g.Key}";
        })
        .ToList();

    private static string DefaultFolder => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "Logs");

    public static WatchSummary? Load(string? folder = null)
    {
        try { return JsonSerializer.Deserialize<WatchSummary>(File.ReadAllText(Path.Combine(folder ?? DefaultFolder, "watch-last.json"))); }
        catch { return null; }
    }

    /// <summary>Сохранить итог; если линкер что-то поправил — дописать строку в watch.log.</summary>
    public void Save(string? folder = null)
    {
        try
        {
            folder ??= DefaultFolder;
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "watch-last.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(path + ".tmp", path, overwrite: true);
            if (Fixed.Count > 0)
            {
                File.AppendAllLines(Path.Combine(folder, "watch.log"), Fixed.Select(f => $"{AtUtc.ToLocalTime():dd.MM.yyyy HH:mm}  {f}"));
            }
        }
        catch
        {
            // папка exe только для чтения — итог останется в выводе команды
        }
    }
}

// Фоновое слежение: задача планировщика раз в час зовёт `ClubPortableLinker.exe --watch`.
//
// Задача — от имени того, кто её включил, и только пока он вошёл в Windows: часть лаунчеров
// помнит игры в HKCU, а у SYSTEM он свой, пустой. Права наивысшие: ссылки, службы и права
// папок без администратора не поправить.
public static class WatchTask
{
    public const string TaskName = @"ClubPortableLinker\Watch";
    public const int EveryMinutes = 60;

    internal static string BuildXml(string exe, string user)
    {
        static string E(string v) => SecurityElement.Escape(v)!;
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Club Portable Linker: следит за пакетами (новые игры, обновления лаунчеров, Run.bat).</Description></RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Repetition><Interval>PT{EveryMinutes}M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
                  <Enabled>true</Enabled><UserId>{E(user)}</UserId><Delay>PT10M</Delay>
                </LogonTrigger>
                <TimeTrigger>
                  <Repetition><Interval>PT{EveryMinutes}M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
                  <StartBoundary>2024-01-01T00:30:00</StartBoundary><Enabled>true</Enabled>
                </TimeTrigger>
              </Triggers>
              <Principals><Principal id="Author"><UserId>{E(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT1H</ExecutionTimeLimit>
                <Priority>7</Priority>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author"><Exec><Command>{E(exe)}</Command><Arguments>--watch</Arguments><WorkingDirectory>{E(Path.GetDirectoryName(exe)!)}</WorkingDirectory></Exec></Actions>
            </Task>
            """;
    }

    public static bool IsInstalled() => Run($"/Query /TN \"{TaskName}\"", out _);

    public static bool Install(Action<string> log)
    {
        var exe = Environment.ProcessPath!;
        // Задача запускает этот exe с правами администратора. Может его подменить любой юзер —
        // значит, любой юзер станет администратором.
        var folder = Path.GetDirectoryName(exe)!;
        if ((PackageAcl.BroadWriter(exe) ?? PackageAcl.BroadWriter(folder)) is { } who)
        {
            log($"Слежение не включено: папку линкера может менять {who} ({folder}), а задача запускает его с правами администратора. " +
                "Перенеси линкер туда, куда юзеры не пишут, например в C:\\Program Files, и включи слежение оттуда.");
            return false;
        }

        var file = Path.Combine(Path.GetTempPath(), "cpl-watch-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            File.WriteAllText(file, BuildXml(exe, WindowsIdentity.GetCurrent().Name), Encoding.Unicode);
            if (!Run($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F", out var output))
            {
                log("Слежение не включено: " + output.Trim());
                return false;
            }
        }
        finally
        {
            File.Delete(file);
        }

        log($"Слежение включено: раз в час обхожу пакеты сам. Задача «{TaskName}», итог в «Обслуживании» и в Logs\\watch.log.");
        return true;
    }

    public static bool Remove(Action<string> log)
    {
        var ok = Run($"/Delete /TN \"{TaskName}\" /F", out var output);
        log(ok ? "Слежение выключено." : "Слежение не выключилось: " + output.Trim());
        return ok;
    }

    /// <summary>Один фоновый обход. Идёт другая работа с пакетами — пропускаем, придём через час.</summary>
    public static int RunOnce(IReadOnlyList<string> packages, bool allPackages, bool? harden, Action<string> log, string? logFolder = null)
    {
        if (MachineGate.WorkRunning || MachineGate.WatchRunning)
        {
            log("Сейчас линкер уже работает с пакетами, обход пропущен.");
            return 0;
        }

        using var hold = MachineGate.HoldWatch();
        var results = ServerMaintenance.Run(packages, captureNewGames: true, log, new WatchOptions(Quick: true, Harden: harden));
        // Обошли один пакет — список автоподключения по нему не переписываем: остальные бы выпали.
        if (allPackages) ClientUp.RefreshIfInstalled(packages, log);
        var summary = WatchSummary.From(results, DateTime.UtcNow);
        // Итог в окне — про весь сервер: проверка одного пакета его не затирает.
        if (allPackages) summary.Save(logFolder);
        log("");
        log("=== ИТОГ СЛЕЖЕНИЯ ===");
        log($"Пакетов: {summary.Packages}");
        foreach (var line in summary.Describe()) log(line);
        return summary.NeedsYou.Count > 0 ? 2 : 0;
    }

    /// <summary>Итог словами: что поправил, что ждёт, где нужен человек.</summary>
    internal static IEnumerable<string> Describe(this WatchSummary summary)
    {
        if (summary.Fixed.Count + summary.Waiting.Count + summary.NeedsYou.Count == 0)
        {
            yield return "Всё в порядке, делать ничего не нужно.";
            yield break;
        }

        (string Title, List<string> Lines)[] parts = [("Поправил сам:", summary.Fixed), ("Доделаю позже сам:", summary.Waiting), ("Нужен ты:", summary.NeedsYou)];
        foreach (var (title, lines) in parts.Where(p => p.Lines.Count > 0))
        {
            yield return title;
            foreach (var line in lines) yield return "  • " + line;
        }
    }

    private static bool Run(string arguments, out string output)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            })!;
            var error = process.StandardError.ReadToEndAsync();
            output = process.StandardOutput.ReadToEnd() + error.GetAwaiter().GetResult();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            output = ex.Message;
            return false;
        }
    }
}
