namespace ClubPortableLinker.Wpf;

using System.Windows;
using System.Windows.Threading;

// Точка входа нового интерфейса. С аргументами — тот же CLI, что у старого exe (Program.Main):
// скрипты, Run.bat-хелперы и автотесты не должны замечать, каким exe их вызвали.
static class WpfProgram
{
    [STAThread]
    static int Main(string[] args)
    {
        // Снимок окна без экрана: строит окно за пределами монитора, ждёт скан библиотеки
        // и сохраняет PNG. Ничего не меняет в системе (как --ui-selftest у старого окна).
        if (args.Length > 1 && args[0].Equals("--wpf-shot", StringComparison.OrdinalIgnoreCase))
        {
            return Shot(args[1], args.Length > 2 ? args[2] : "library", args.Length > 3 && int.TryParse(args[3], out var w) ? w : 0);
        }

        if (args.Length > 0)
        {
            return Program.Main(args);
        }

        Program.AppendCrashLog($"старт WPF, pid {Environment.ProcessId}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Program.AppendCrashLog("НЕОБРАБОТАННОЕ ИСКЛЮЧЕНИЕ (WPF): " + (e.ExceptionObject as Exception));
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Program.AppendCrashLog("ИСКЛЮЧЕНИЕ ФОНОВОЙ ЗАДАЧИ (WPF): " + e.Exception);
            e.SetObserved();
        };

        // Старое окно (Form1) открывается из нового как обычная немодальная форма. Без этого
        // WinForms-окно под циклом сообщений WPF теряет Tab, Enter и горячие клавиши.
        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
        System.Windows.Forms.Integration.WindowsFormsHost.EnableWindowsFormsInterop();

        var app = new App();
        app.InitializeComponent();
        app.DispatcherUnhandledException += OnUiException;
        var code = app.Run(new MainWindow());
        Program.AppendCrashLog("выход WPF штатно");
        return code;
    }

    // width > 0 — снять окно в этой ширине (проверка вёрстки на минимальном окне).
    private static int Shot(string file, string what, int width = 0)
    {
        var app = new App();
        app.InitializeComponent();
        var window = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        if (width > 0) window.Width = width;
        window.Lib.Log += line => Program.AppendCrashLog("--wpf-shot: " + line);
        var code = 1;
        window.Loaded += async (_, _) =>
        {
            var started = DateTime.Now;
            await Task.WhenAny(window.FirstScan, Task.Delay(TimeSpan.FromMinutes(3)));
            Program.AppendCrashLog($"--wpf-shot: скан {(window.FirstScan.IsCompleted ? "готов" : "НЕ успел")} за {(DateTime.Now - started).TotalSeconds:0.0} с");
            try
            {
                window.ShowForShot(what);
                await Task.Delay(2500);   // анимации появления доиграли
                var root = (System.Windows.FrameworkElement)window.Content;
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bmp.Render(root);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var stream = File.Create(file);
                png.Save(stream);
                code = window.FirstScan.IsCompleted ? 0 : 2;
            }
            catch (Exception ex)
            {
                Program.AppendCrashLog("--wpf-shot не снял окно: " + ex);
            }
            finally
            {
                app.Shutdown(code);
            }
        };
        return app.Run(window);
    }

    private static void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Program.AppendCrashLog("ИСКЛЮЧЕНИЕ В ПОТОКЕ UI (WPF): " + e.Exception);
        MessageBox.Show(
            "Что-то пошло не так в интерфейсе: " + e.Exception.Message + "\n\n" +
            "Подробности записаны в " + Program.CrashLogPath + ". Окно продолжит работу.",
            "Club Portable Linker", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
