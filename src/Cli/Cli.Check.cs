namespace ClubPortableLinker;

// Проверка лаунчера живым откатом из командной строки:
//   --check-launcher <имя|папка> [--name X] [--game "<папка игры>"]   проверить и записать режим
//   --check-launcher <имя|папка> --plan                             что будет отложено, ничего не меняя
//   --check-launcher --undo                                         вернуть всё после оборванной проверки
// Вопросы («войди», «видит ли игру?») задаёт окно, как у --port.
public static partial class Cli
{
    private static int RunCheckLauncher(string[] args, TextWriter output)
    {
        var runner = new LauncherRunner();
        if (args.Contains("--undo", StringComparer.OrdinalIgnoreCase))
        {
            switch (LauncherCheck.Undo(runner, output.WriteLine))
            {
                case null: output.WriteLine("Оборванных проверок нет, возвращать нечего."); return 0;
                case true: output.WriteLine("Готово: данные лаунчера на месте."); return 0;
                default: return 2;
            }
        }

        var query = ValueAfter(args, "--check-launcher")
            ?? throw new InvalidOperationException("Укажи лаунчер: --check-launcher Ubisoft или --check-launcher \"C:\\папка лаунчера\".");
        var folder = query;
        var name = ValueAfter(args, "--name");
        if (!Directory.Exists(query))
        {
            var status = LauncherCatalog.DetectAll().FirstOrDefault(s => s.Launcher.Name.Equals(query, StringComparison.OrdinalIgnoreCase) || s.Launcher.Id.Equals(query, StringComparison.OrdinalIgnoreCase));
            if (status is null)
            {
                var (launcher, _, candidates) = ModeDecider.Resolve(query, LauncherCatalog.All, ModeDecider.LoadRecipes());
                if (launcher is null)
                {
                    output.WriteLine(candidates.Count > 0
                        ? $"«{query}» подходит к нескольким лаунчерам: {string.Join(", ", candidates)}. Уточни имя."
                        : $"Лаунчер «{query}» не знаю. Укажи его папку: --check-launcher \"C:\\папка лаунчера\".");
                    return 2;
                }

                status = new LauncherStatus(launcher, LauncherCatalog.TryLocate(launcher));
            }

            if (!status.Installed)
            {
                output.WriteLine($"«{status.Launcher.Name}» на этом ПК не найден. Укажи его папку: --check-launcher \"C:\\папка лаунчера\".");
                return 2;
            }

            folder = status.Folder!;
            name ??= status.Launcher.Name;
        }

        var request = new CheckRequest { Folder = folder, Name = name, Game = ValueAfter(args, "--game") };
        var check = new LauncherCheck(runner, Wpf.CliPrompt.Ask, output.WriteLine);
        if (args.Contains("--plan", StringComparer.OrdinalIgnoreCase))
        {
            return check.Plan(request) ? 0 : 2;
        }

        var result = check.Run(request);
        output.WriteLine();
        foreach (var line in LauncherCheck.Describe(result))
        {
            output.WriteLine(line);
        }

        return result.Outcome == CheckOutcome.Verdict && result.Restored ? 0 : 2;
    }
}