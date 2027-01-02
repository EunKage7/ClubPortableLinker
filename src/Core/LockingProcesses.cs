using System.Runtime.InteropServices;

namespace ClubPortableLinker;

/// <summary>Кто держит файл или папку. Имя и PID процесса.</summary>
public sealed record LockingProcess(int Pid, string Name);

// Ответ на вопрос «почему папка занята».
//
// Самый частый срыв переноса в клубе: лаунчер (или его фоновый апдейтер) держит файл, и
// операция останавливается. Оператору в этот момент нужно ровно одно — ИМЯ программы,
// которую надо закрыть. Раньше в журнале было «Отказано в доступе», и дальше начиналось
// гадание: Steam? апдейтер? антивирус?
//
// Спрашиваем у Restart Manager — это тот же механизм, которым установщики Windows выясняют,
// какие программы просят закрыть перед обновлением. Работает без прав администратора и без
// перебора всех дескрипторов системы.
public static class LockingProcesses
{
    public static IReadOnlyList<LockingProcess> Find(string path)
    {
        // Ошибки здесь не должны мешать показу самой ошибки операции: не смогли определить —
        // просто не покажем строку про процесс.
        try
        {
            return FindCore(path);
        }
        catch
        {
            return [];
        }
    }

    // Для папки Restart Manager сам по себе бесполезен — он работает по файлам. Берём
    // несколько первых файлов внутри и спрашиваем про них.
    public static IReadOnlyList<LockingProcess> FindForFolder(string folder, int probeFiles = 12)
    {
        try
        {
            if (File.Exists(folder))
            {
                return Find(folder);
            }

            if (!Directory.Exists(folder))
            {
                return [];
            }

            var found = new Dictionary<int, LockingProcess>();
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                MaxRecursionDepth = 3
            };

            var probed = 0;
            foreach (var file in Directory.EnumerateFiles(folder, "*", options))
            {
                foreach (var process in Find(file))
                {
                    found[process.Pid] = process;
                }

                if (++probed >= probeFiles || found.Count > 0)
                {
                    break;
                }
            }

            return found.Values.ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Файл, который не даст унести папку целиком: его держит работающая программа. Программа может
    /// лежать совсем в другом месте (новый Epic: exe в «Epic Games», настройки в com.epicgames.eglv2),
    /// поэтому по путям процессов этого не видно. Ничего не меняет: открывает файл с правом удаления
    /// и сразу закрывает. Папки за ссылками не смотрит.
    /// </summary>
    public static string? FirstBusyFile(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            return Directory.EnumerateFiles(folder, "*", options).FirstOrDefault(IsBusy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsBusy(string file)
    {
        const uint readAndDelete = 0x80000000 | 0x00010000;
        const int sharingViolation = 32;
        const int lockViolation = 33;
        var path = file.StartsWith(@"\\", StringComparison.Ordinal) ? file : @"\\?\" + file;
        using var handle = CreateFileW(path, readAndDelete, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        var error = Marshal.GetLastWin32Error();
        return handle.IsInvalid && error is (sharingViolation or lockViolation);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    private static IReadOnlyList<LockingProcess> FindCore(string path)
    {
        var result = RmStartSession(out var session, 0, Guid.NewGuid().ToString("N"));
        if (result != 0)
        {
            return [];
        }

        try
        {
            result = RmRegisterResources(session, 1, [path], 0, null, 0, null);
            if (result != 0)
            {
                return [];
            }

            uint needed = 0;
            uint count = 0;
            uint reasons = 0;

            // Первый вызов узнаёт размер, второй забирает данные. ERROR_MORE_DATA (234)
            // здесь — норма, а не ошибка.
            result = RmGetList(session, out needed, ref count, null, ref reasons);
            if (result == 234 && needed > 0)
            {
                var infos = new RM_PROCESS_INFO[needed];
                count = needed;
                result = RmGetList(session, out needed, ref count, infos, ref reasons);
                if (result == 0)
                {
                    var list = new List<LockingProcess>();
                    for (var i = 0; i < count; i++)
                    {
                        var pid = (int)infos[i].Process.dwProcessId;
                        var name = infos[i].strAppName;
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            try { name = System.Diagnostics.Process.GetProcessById(pid).ProcessName; }
                            catch { name = "неизвестно"; }
                        }

                        list.Add(new LockingProcess(pid, name));
                    }

                    return list;
                }
            }

            return [];
        }
        finally
        {
            RmEndSession(session);
        }
    }

    private const int CCH_RM_MAX_APP_NAME = 255;
    private const int CCH_RM_MAX_SVC_NAME = 63;

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public uint dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_APP_NAME + 1)]
        public string strAppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_SVC_NAME + 1)]
        public string strServiceShortName;

        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;

        [MarshalAs(UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[]? rgsFilenames,
        uint nApplications,
        RM_UNIQUE_PROCESS[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
        ref uint lpdwRebootReasons);
}
