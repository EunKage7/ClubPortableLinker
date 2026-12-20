namespace ClubPortableLinker;

// Обслуживание → «Разведать программу» и «Из PortableApps»: то же, что --footprint и --import-paf.
// Оба только читают ПК и пишут файлы-знания (черновик рецепта, профиль) — ничего не переносят.
public partial class Form1
{
    private void ExploreProgram()
    {
        if (_busy)
        {
            Warn("Операция уже выполняется. Дождитесь «Готово» и повторите.");
            return;
        }

        using var dialog = new FolderBrowserDialog { Description = "Папка установленной программы, которую линкер не знает" };
        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            return;
        }

        var folder = dialog.SelectedPath;
        Append($"⏳ Разведка: {folder}");
        RunBusy(
            () => ProgramFootprint.Analyze(folder, null),
            report =>
            {
                foreach (var line in ProgramFootprint.Describe(report))
                {
                    Append(line);
                }

                var answer = DarkDialog.Show(this,
                    $"{report.Product}: {ModeDecider.Label(ModeDecider.ParseMode(report.ModeGuess) ?? LauncherMode.Full)}.\n{report.ModeWhy}\n\n"
                    + "Подробности с причинами — в журнале.\n\n"
                    + "Записать черновик рецепта (recipes\\<id>.json рядом с exe)? Следующая сборка этой программы возьмёт его, "
                    + "а режим останется гипотезой, пока не проверите откатом.",
                    "Разведка программы", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (answer != DialogResult.Yes)
                {
                    return;
                }

                var recipe = ProgramFootprint.DraftRecipe(report);
                var errors = RecipeStore.Validate(recipe, recipe.Id);
                if (errors.Count > 0)
                {
                    Warn("Черновик рецепта не годится: " + string.Join("; ", errors));
                    return;
                }

                if (RecipeStore.BuiltIn.Any(r => r.Id.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    Warn($"Встроенный рецепт «{recipe.Id}» уже есть — черновик не пишу, чтобы не перекрыть проверенное знание.");
                    return;
                }

                Append($"Черновик рецепта: {ProgramFootprint.SaveDraft(recipe)}");
            });
    }

    private void ImportPortableApps()
    {
        if (_busy)
        {
            Warn("Операция уже выполняется. Дождитесь «Готово» и повторите.");
            return;
        }

        using var ini = new OpenFileDialog
        {
            Title = "launcher.ini из PortableApps (App\\AppInfo\\Launcher\\<Имя>Portable.ini)",
            Filter = "launcher.ini PortableApps|*.ini"
        };
        if (ini.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        using var installed = new FolderBrowserDialog { Description = "Где программа установлена на этом ПК (Отмена — без запуска)" };
        var installedFolder = installed.ShowDialog(this) == DialogResult.OK ? installed.SelectedPath : null;
        try
        {
            var import = PortableAppsImport.Convert(ini.FileName, installedFolder);
            foreach (var folder in import.Profile.Folders)
            {
                Append($"  + папка {folder}");
            }

            foreach (var key in import.Profile.RegistryKeys)
            {
                Append($"  + реестр {key}");
            }

            foreach (var note in import.Notes)
            {
                Append($"  - {note}");
            }

            if (import.Profile.Folders.Count == 0 && import.Profile.RegistryKeys.Count == 0)
            {
                Warn("В этом ini нечего переносить — профиль не записан.");
                return;
            }

            Append($"Профиль записан: {ExternalProfileStore.Save(import.Profile)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn($"Не удалось прочитать ini: {ex.Message}");
        }
    }
}
