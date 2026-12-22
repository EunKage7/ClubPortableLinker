namespace ClubPortableLinker.Wpf;

using System.Threading;
using System.Windows;
using System.Windows.Threading;

// Вопрос мастера из командной строки (--port без --yes): то же тёмное окно, что и в программе.
// У CLI нет WPF-приложения, поэтому при первом вопросе поднимается один фоновый STA-поток с App
// (темой и шрифтами) и живёт до конца процесса: App в процессе может быть только один.
internal static class CliPrompt
{
    private static readonly Lazy<Dispatcher?> Ui = new(StartUi);

    public static string Ask(WizardPrompt prompt)
    {
        try
        {
            return Ui.Value is { } ui ? ui.Invoke(() => PromptWindow.Ask(null, prompt)) : prompt.DefaultAction;
        }
        catch (Exception ex)
        {
            Program.AppendCrashLog("вопрос мастера из CLI: " + ex);
            return prompt.DefaultAction;
        }
    }

    private static Dispatcher? StartUi()
    {
        Dispatcher? dispatcher = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
                dispatcher = Dispatcher.CurrentDispatcher;
            }
            catch (Exception ex)
            {
                Program.AppendCrashLog("окно вопроса из CLI не поднялось: " + ex);
            }
            finally
            {
                ready.Set();
            }

            if (dispatcher is not null) Dispatcher.Run();
        }) { IsBackground = true, Name = "CliPrompt" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return dispatcher;
    }
}
