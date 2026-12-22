using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Запись «куда пишет программа» (2026-12-22). Зачем: папку настроек находили по имени, и если
// издатель назвал её иначе (программа «Foo», настройки в AppData\Roaming\BarSoft), линкер писал
// «пропуск (посторонняя новая папка)» — на чистом ПК настройки и вход пропадали, а разбираться
// приходилось руками. Теперь Windows сама говорит, какой процесс какой файл создал: берём только
// то, что создали процессы ИЗ папок программы, имя папки больше не играет роли.
//
// Пишет штатный журнал событий ядра (logman, те же провайдеры, что у Process Monitor), только
// старт процессов и создание НОВЫХ файлов — это сотни строк, а не гигабайты. Нужен админ; не
// завелось — мастер работает как раньше, просто без этой подсказки.
public interface IProgramTrace : IDisposable
{
    /// <summary>Остановить запись. Папки (корень\А или корень\А\Б), где создавали файлы процессы из programFolders.</summary>
    IReadOnlyList<string> Stop(IReadOnlyCollection<string> programFolders);
}

internal sealed record TraceEvent(int Pid, string? ProcessImage, string? CreatedFile, int ParentPid = 0);

public sealed class ProgramTrace : IProgramTrace
{
    private static readonly string Logman = Path.Combine(Environment.SystemDirectory, "logman.exe");
    private const string SessionPrefix = "ClubPortableLinker-trace-";

    private readonly string _session;
    private readonly string _file;
    private readonly Action<string> _log;
    private bool _stopped;

    private ProgramTrace(string session, string file, Action<string> log)
    {
        _session = session;
        _file = file;
        _log = log;
    }

    public static IProgramTrace? Start(Action<string> log)
    {
        var session = SessionPrefix + Environment.ProcessId;
        var file = Path.Combine(Path.GetTempPath(), $"{session}-{Guid.NewGuid():N}.etl");
        StopAbandoned();
        // 0x10 — старт и конец процессов, 0x1000 — создание нового файла.
        if (Run($"start \"{session}\" -p Microsoft-Windows-Kernel-Process 0x10 -o \"{file}\" -max 512 -ets") != 0)
        {
            // Ответа не дождались — сессия могла завестись позже.
            Run($"stop \"{session}\" -ets");
            TryDelete(file);
            log("Запись «куда пишет программа» не включилась — ищу папки по именам, как раньше.");
            return null;
        }

        if (Run($"update \"{session}\" -p Microsoft-Windows-Kernel-File 0x1000 -ets") != 0)
        {
            Run($"stop \"{session}\" -ets");
            TryDelete(file);
            log("Запись «куда пишет программа» не включилась — ищу папки по именам, как раньше.");
            return null;
        }

        return new ProgramTrace(session, file, log);
    }

    // Мастер сняли через диспетчер задач — запись живёт до перезагрузки. Гасим те, чей процесс умер.
    private static void StopAbandoned()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Path.GetTempPath(), SessionPrefix + "*.etl"))
            {
                var id = Path.GetFileName(file)[SessionPrefix.Length..].Split('-')[0];
                if (int.TryParse(id, out var pid) && (pid == Environment.ProcessId || !IsAlive(pid)))
                {
                    Run($"stop \"{SessionPrefix}{pid}\" -ets");
                    TryDelete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // чистка хвостов — не повод отказываться от записи
        }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName.Contains("ClubPortableLinker", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public IReadOnlyList<string> Stop(IReadOnlyCollection<string> programFolders)
    {
        if (_stopped)
        {
            return [];
        }

        _stopped = true;
        Run($"stop \"{_session}\" -ets");
        try
        {
            return FoldersWrittenBy(Read(_file), programFolders, AutoPortableBuilder.DataRoots());
        }
        catch (Exception ex)
        {
            _log("Запись «куда пишет программа» не прочиталась: " + ex.Message);
            return [];
        }
        finally
        {
            TryDelete(_file);
        }
    }

    public void Dispose()
    {
        if (!_stopped)
        {
            _stopped = true;
            Run($"stop \"{_session}\" -ets");
            TryDelete(_file);
        }
    }

    // Чистое ядро: чьи файлы и в каких папках. Процесс наш, если его exe лежит в папке
    // программы. Дочерние со стороны (браузер, открытый для входа) пишут своё — их не берём;
    // исключение — WebView2, который запустила сама программа: это её окно и её профиль.
    internal static IReadOnlyList<string> FoldersWrittenBy(
        IEnumerable<TraceEvent> events, IReadOnlyCollection<string> programFolders, IReadOnlyCollection<string> dataRoots)
    {
        var mine = new HashSet<int>();
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in events)
        {
            if (e.ProcessImage is { } image)
            {
                // Номер процесса переиспользуется: новый процесс отменяет прежний ответ.
                mine.Remove(e.Pid);
                if (programFolders.Any(f => ProgramFootprint.IsUnder(image, f)) || IsWebView(image) && mine.Contains(e.ParentPid))
                {
                    mine.Add(e.Pid);
                }

                continue;
            }

            if (e.CreatedFile is { } file && mine.Contains(e.Pid) && FolderKey(file, dataRoots) is { } folder)
            {
                found.Add(folder);
            }
        }

        return [.. found];
    }

    private static bool IsWebView(string image) =>
        Path.GetFileName(image).Equals("msedgewebview2.exe", StringComparison.OrdinalIgnoreCase);

    // Файл → «корень\А\Б» (или «корень\А», если лежит прямо в А). Файл прямо в корне — ничей.
    internal static string? FolderKey(string file, IReadOnlyCollection<string> dataRoots)
    {
        var root = dataRoots.Where(r => ProgramFootprint.IsUnder(file, r)).OrderByDescending(r => r.Length).FirstOrDefault();
        if (root is null)
        {
            return null;
        }

        var parts = ProgramFootprint.Norm(file)[ProgramFootprint.Norm(root).Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2 ? null : Path.Combine([ProgramFootprint.Norm(root), .. parts.Take(Math.Min(2, parts.Length - 1))]);
    }

    private static IEnumerable<TraceEvent> Read(string file)
    {
        var volumes = Volumes();
        using var reader = new EventLogReader(file, PathType.FilePath);
        while (reader.ReadEvent() is { } record)
        {
            using (record)
            {
                if (record.ProviderName == "Microsoft-Windows-Kernel-Process" && record.Id == 1)
                {
                    // Поля события меняются от версии к версии Windows — берём по именам.
                    var xml = record.ToXml();
                    var pid = Regex.Match(xml, @"Name=['""]ProcessID['""]>(\d+)<");
                    var parent = Regex.Match(xml, @"Name=['""]ParentProcessID['""]>(\d+)<");
                    var image = Regex.Match(xml, @"Name=['""]ImageName['""]>([^<]+)<");
                    if (pid.Success && image.Success)
                    {
                        yield return new TraceEvent(int.Parse(pid.Groups[1].Value), DosPath(System.Net.WebUtility.HtmlDecode(image.Groups[1].Value), volumes), null,
                            parent.Success ? int.Parse(parent.Groups[1].Value) : 0);
                    }
                }
                else if (record.ProviderName == "Microsoft-Windows-Kernel-File" && record.Id == 30 && record.ProcessId is { } writer
                         && record.Properties.Select(p => p.Value).OfType<string>().LastOrDefault() is { Length: > 0 } created)
                {
                    yield return new TraceEvent(writer, null, DosPath(created, volumes));
                }
            }
        }
    }

    // \Device\HarddiskVolume3\Users\… → C:\Users\…
    internal static string DosPath(string path, IReadOnlyDictionary<string, string> volumes)
    {
        foreach (var (device, letter) in volumes)
        {
            if (path.StartsWith(device + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return letter + path[device.Length..];
            }
        }

        return path;
    }

    private static Dictionary<string, string> Volumes()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var letter = 'A'; letter <= 'Z'; letter++)
        {
            var target = new StringBuilder(512);
            if (QueryDosDevice(letter + ":", target, target.Capacity) != 0)
            {
                result.TryAdd(target.ToString(), letter + ":");
            }
        }

        return result;
    }

    private static int Run(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Logman, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process is null || !process.WaitForExit(20_000))
            {
                process?.Kill();
                return -1;
            }

            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch { /* временный файл */ }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int QueryDosDevice(string device, StringBuilder target, int max);
}
