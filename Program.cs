using System.Runtime.InteropServices;
using System.Text;

namespace ClubPortableLinker;

static class Program
{
    // Приложение собрано как WinExe (GUI-подсистема) — иначе при обычном запуске мигало бы
    // окно консоли. Но у GUI-процесса нет присоединённой консоли, поэтому в CLI-режиме
    // прицепляемся к консоли РОДИТЕЛЯ: без этого вывод не доходил до оператора вовсе, а
    // Console.OutputEncoding = UTF8 всегда падал в IOException и текст уходил в cp1251
    // (кракозябры в отчётах и логах у любого потребителя).
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(IntPtr hFile);

    private const int StdOutputHandle = -11;
    private const uint FileTypeChar = 0x0002;   // консоль
    private const uint FileTypeUnknown = 0x0000;

    // Вывод уже перенаправлен (pipe/файл), если stdout — валидный хэндл и это НЕ консоль.
    private static bool IsOutputRedirected()
    {
        try
        {
            var handle = GetStdHandle(StdOutputHandle);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                return false;
            }

            var type = GetFileType(handle);
            return type != FileTypeChar && type != FileTypeUnknown;
        }
        catch
        {
            return false;
        }
    }

    // internal: новый интерфейс (ClubPortableLinker.Wpf) отдаёт сюда CLI и служебные режимы.
    [STAThread]
    internal static int Main(string[] args)
    {
        // Визуальный автотест интерфейса (ops\ROADMAP.md, этап 1). Не часть CLI-контракта
        // программы — служебный режим для tools\ui-shots.ps1, поэтому перехватываем ДО Cli.Run
        // с его whitelist флагов. Ничего в системе не меняет: строит окно и снимает его.
        if (args.Length > 0 && args[0].Equals("--ui-selftest", StringComparison.OrdinalIgnoreCase))
        {
            ConfigureCliOutput();
            return UiSelfTest.Run(args);
        }

        // Живая проверка оболочки (тосты, шторка журнала, Ctrl+цифры): снимки ЭКРАНА, потому
        // что тосты — отдельные окна и в PrintWindow главного окна не попадают.
        if (args.Length > 0 && args[0].Equals("--shell-demo", StringComparison.OrdinalIgnoreCase))
        {
            ConfigureCliOutput();
            return Form1.ShellDemo(args.Length > 1 ? args[1] : Path.Combine(AppContext.BaseDirectory, "shell-demo"));
        }

        // --classic: старое окно (WinForms) напрямую, мимо нового интерфейса. Запасной выход,
        // если новое окно на каком-то ПК не поднялось (драйвер видео, урезанная Windows).
        var classic = args.Length == 1 && args[0].Equals("--classic", StringComparison.OrdinalIgnoreCase);
        if (args.Length > 0 && !classic)
        {
            ConfigureCliOutput();
            return Cli.Run(args, Console.Out, Console.Error);
        }

        ApplicationConfiguration.Initialize();
        InstallCrashLog();
        Application.Run(new Form1());
        AppendCrashLog("выход: Application.Run завершился штатно");
        return 0;
    }

    // Чёрный ящик окна. На клубном сервере некому смотреть в отладчик: если программа
    // молча исчезла посреди обслуживания, единственный след — этот файл. Ловим и то, что
    // Windows в журнал не пишет: необработанные исключения фоновых задач и «тихий» выход.
    internal static string CrashLogPath =>
        Path.Combine(Path.GetTempPath(), "cpl-crash.log");

    private static void InstallCrashLog()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppendCrashLog("НЕОБРАБОТАННОЕ ИСКЛЮЧЕНИЕ: " + (e.ExceptionObject as Exception)?.ToString());

        Application.ThreadException += (_, e) =>
            AppendCrashLog("ИСКЛЮЧЕНИЕ В ПОТОКЕ UI: " + e.Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppendCrashLog("ИСКЛЮЧЕНИЕ ФОНОВОЙ ЗАДАЧИ: " + e.Exception);
            e.SetObserved();
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            AppendCrashLog("процесс завершается (ProcessExit)");

        AppendCrashLog($"старт GUI, pid {Environment.ProcessId}");
    }

    internal static void AppendCrashLog(string? message)
    {
        try
        {
            File.AppendAllText(CrashLogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Диагностика не имеет права мешать работе.
        }
    }

    private static void ConfigureCliOutput()
    {
        // 1) Прицепиться к консоли родителя (cmd/PowerShell) — но ТОЛЬКО если вывод не
        //    перенаправлен. AttachConsole переустанавливает стандартные хэндлы процесса на
        //    консоль, и при `& cpl.cmd ... | ForEach-Object` весь текст уходил в окно, а в
        //    конвейер приходило ПУСТО: скрипты автоматизации видели код возврата и ни одной
        //    строки вывода (поймано автотестом этапа 3 — четыре сценария падали на пустом
        //    тексте при правильном коде выхода).
        var attached = false;
        try
        {
            if (!IsOutputRedirected())
            {
                attached = AttachConsole(AttachParentProcess);
            }
        }
        catch
        {
            // отсутствие kernel32/консоли не должно ронять CLI
        }

        // 2) Кодировка консоли — UTF-8, чтобы русский текст читался в cmd/PowerShell.
        //    Имеет смысл только когда консоль реально есть.
        if (attached)
        {
            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch (IOException)
            {
                // консоль может не позволить менять кодировку — не критично, ниже пишем UTF-8 сами
            }
        }

        // 3) Пишем UTF-8 напрямую в стандартные потоки. Это закрывает и случай редиректа
        //    (`> report.txt`, RedirectStandardOutput): раньше туда уходил cp1251 и отчёт
        //    было невозможно прочитать ни в VS Code, ни в PowerShell 7.
        TrySetWriter(Console.OpenStandardOutput, Console.SetOut);
        TrySetWriter(Console.OpenStandardError, Console.SetError);
    }

    private static void TrySetWriter(Func<Stream> openStream, Action<TextWriter> setWriter)
    {
        try
        {
            var stream = openStream();
            if (stream == Stream.Null)
            {
                return;
            }

            setWriter(new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true });
        }
        catch
        {
            // нет доступного дескриптора — оставляем стандартный writer
        }
    }
}
