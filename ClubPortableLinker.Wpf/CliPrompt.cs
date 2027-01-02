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
        // Планировщик или служба: рабочего стола нет, окно никто не увидит и вопрос без таймаута
        // висел бы вечно. С таймаутом ответ и так был бы по умолчанию.
        if (!Environment.UserInteractive) return prompt.TimeoutSeconds is null ? prompt.DismissAction : prompt.DefaultAction;
        try
        {
            return Ui.Value is { } ui ? ui.Invoke(() => PromptWindow.Ask(null, prompt)) : prompt.DismissAction;
        }
        catch (Exception ex)
        {
            Program.AppendCrashLog("вопрос мастера из CLI: " + ex);
            return prompt.DismissAction;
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
                var app = new App();
                app.InitializeComponent();
                // Только после InitializeComponent: XAML ставит свой ShutdownMode, и с ним приложение гасло
                // вместе с первым окном, а второй вопрос молча становился «отменой».
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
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
