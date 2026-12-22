using System.Text.Json;

namespace ClubPortableLinker;

// --port: мастер «портировать программу» из командной строки. Вопросы оператору (вход в
// аккаунт, сомнительный вердикт) показываются маленьким окном поверх всех — stdin у WinExe
// под cpl.cmd ненадёжен. С --yes окон нет вовсе: берутся ответы по умолчанию.
public static partial class Cli
{
    private static int RunPort(string[] args, TextWriter output)
    {
        var unattended = args.Contains("--yes", StringComparer.OrdinalIgnoreCase);
        var request = new WizardRequest
        {
            Source = ValueAfter(args, "--source") ?? ValueAfter(args, "--port") ?? "",
            Name = ValueAfter(args, "--name"),
            Destination = ValueAfter(args, "--destination"),
            InImage = InImageFrom(args),
            Silent = args.Contains("--silent", StringComparer.OrdinalIgnoreCase),
            PlanOnly = args.Contains("--plan", StringComparer.OrdinalIgnoreCase),
            SkipFirstRun = args.Contains("--no-first-run", StringComparer.OrdinalIgnoreCase),
            SkipDrill = args.Contains("--no-drill", StringComparer.OrdinalIgnoreCase),
            ForceFull = args.Contains("--full", StringComparer.OrdinalIgnoreCase)
        };
        if (int.TryParse(ValueAfter(args, "--first-run-wait"), out var seconds) && seconds > 0)
        {
            request.FirstRunSeconds = seconds;
        }

        // «--port --source X» и «--port X» — оба законны; флаг после --port значением не считаем.
        if (request.Source.StartsWith("--", StringComparison.Ordinal))
        {
            request.Source = "";
        }

        WizardState? resume = null;
        string? resumeFolder = null;
        if (args.Contains("--resume", StringComparer.OrdinalIgnoreCase))
        {
            var unfinished = WizardBackend.FindUnfinished()
                .Where(u => request.Source.Length == 0 || string.Equals(u.State.Source, request.Source, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (unfinished.Count == 0)
            {
                output.WriteLine("Прерванных портирований не найдено (ищу в <диск>\\Programs\\.cpl-wizard на всех дисках).");
                return 2;
            }

            (resumeFolder, resume) = unfinished[0];
            request.Source = resume.Source;
            request.Name ??= resume.Name;
            output.WriteLine($"Продолжаю прерванное портирование «{resume.Name}» ({resume.Source}).");
        }

        if (request.Source.Length == 0)
        {
            throw new InvalidOperationException("Не указано, что портировать: --port --source <exe | установщик | папка | ссылка>.");
        }

        var host = new ConsoleWizardHost(output, unattended);
        var report = new PortWizard(host, new WizardBackend()).Run(request, resume, resumeFolder);

        output.WriteLine();
        output.WriteLine("ИТОГ: " + report.Summary);
        if (report.Verdict is { } verdict)
        {
            output.WriteLine($"  режим: {verdict.Describe()} [{verdict.Source}]");
        }

        if (report.PackageFolder is not null)
        {
            output.WriteLine($"  пакет: {report.PackageFolder}");
        }

        if (report.VerifyState.Length > 0)
        {
            output.WriteLine($"  проверка: {report.VerifyState}");
        }

        if (report.DrillPassed is { } drill)
        {
            output.WriteLine($"  репетиция чистого ПК: {(drill ? "пройдена" : "НЕ пройдена")}" +
                             (report.DrillScreenshotPath is null ? "" : $", снимок окна: {report.DrillScreenshotPath}"));
        }

        foreach (var fix in report.SelfFixes)
        {
            output.WriteLine("  починил сам: " + fix);
        }

        if (report.LearnedRecipePath is not null)
        {
            output.WriteLine($"  рецепт: {report.LearnedRecipePath}");
        }

        foreach (var todo in report.OperatorTodo.Distinct())
        {
            output.WriteLine("  сделать: " + todo);
        }

        if (report.ReportPath is not null)
        {
            output.WriteLine($"  отчёт: {report.ReportPath}");
        }

        if (args.Contains("--json", StringComparer.OrdinalIgnoreCase))
        {
            output.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        }

        return report.Success ? 0 : 2;
    }

    private sealed class ConsoleWizardHost(TextWriter output, bool unattended) : IWizardHost
    {
        private readonly Dictionary<WizardStage, StageState> _shown = [];

        public void Report(WizardEvent e)
        {
            // Один и тот же статус не дублируем — в логе остаются переходы, а не шум.
            if (_shown.TryGetValue(e.Stage, out var last) && last == e.State && e.State == StageState.Running)
            {
                return;
            }

            _shown[e.Stage] = e.State;
            var mark = e.State switch
            {
                StageState.Running => "…",
                StageState.WaitingOperator => "⏸",
                StageState.Done => "✓",
                StageState.Skipped => "–",
                StageState.Warning => "!",
                StageState.Failed => "✗",
                _ => " "
            };
            if (e.Stage == WizardStage.Done || e.State is StageState.Running or StageState.WaitingOperator)
            {
                var title = PortWizard.StageTitle(e.Stage);
                output.WriteLine(e.Text == title || e.Text.Length == 0 ? $"{mark} {title}" : $"{mark} {title}: {e.Text}");
            }
        }

        public void Log(string line) => output.WriteLine("  " + line);

        public string Ask(WizardPrompt prompt)
        {
            output.WriteLine($"  ? {prompt.Title}: {prompt.Text.Replace("\n", " ")}");
            if (unattended)
            {
                // Первый запуск: программе нужно время на свои файлы (настройки, путь к играм) —
                // ждём положенное и закрываем. Остальное — ответ по умолчанию сразу.
                if (prompt.Kind == PromptKind.Login && prompt.TimeoutSeconds is { } wait)
                {
                    output.WriteLine($"  (--yes: жду {wait} с и закрываю программу)");
                    Thread.Sleep(TimeSpan.FromSeconds(wait));
                }

                output.WriteLine($"  (--yes: «{prompt.Actions.First(a => a.Id == prompt.DefaultAction).Label}»)");
                return prompt.DefaultAction;
            }

            return Wpf.CliPrompt.Ask(prompt);
        }
    }
}
