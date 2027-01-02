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

    // Командная строка. Окно (без аргументов) поднимает WpfProgram — он и есть точка входа exe.
    internal static int Main(string[] args)
    {
        ConfigureCliOutput();
        return Cli.Run(args, Console.Out, Console.Error);
    }

    // Чёрный ящик окна. На клубном сервере некому смотреть в отладчик: если программа
    // молча исчезла посреди обслуживания, единственный след — этот файл. Ловим и то, что
    // Windows в журнал не пишет: необработанные исключения фоновых задач и «тихий» выход.
    internal static string CrashLogPath =>
        Path.Combine(Path.GetTempPath(), "cpl-crash.log");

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
