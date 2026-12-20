using System.Text.Json;

namespace ClubPortableLinker;

// Умный линкер для незнакомых программ — из командной строки:
//   --footprint "<папка>" [--name X] [--write-recipe] [--json]   разведка: что программе принадлежит и почему
//   --learn-games --package "<пакет>"                              выучить, как лаунчер регистрирует игры
//   --import-paf "<ini|папка XPortable>" [--installed "<папка>"]   знания PortableApps.com → profiles\<имя>.json
// Все три ничего не переносят и не импортируют: только читают и пишут свои файлы-знания.
public static partial class Cli
{
    private static int RunFootprint(string[] args, TextWriter output)
    {
        var folder = ValueAfter(args, "--footprint") ?? ValueAfter(args, "--source")
            ?? throw new InvalidOperationException("Укажите папку программы: --footprint \"C:\\Program Files\\Программа\".");
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"Папка не найдена: {folder}. Укажите папку, куда программа установлена.");
        }

        var report = ProgramFootprint.Analyze(folder, ValueAfter(args, "--name"));
        if (args.Contains("--json", StringComparer.OrdinalIgnoreCase))
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                report.Product, report.Vendor, report.MainFolder, report.MainExe, report.ModeGuess, report.ModeWhy,
                Folders = report.Folders, Registry = report.Registry, report.Protocols, report.Services,
                report.Firewall, report.Tasks, report.Skipped, report.Libraries
            }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        else
        {
            foreach (var line in ProgramFootprint.Describe(report))
            {
                output.WriteLine(line);
            }
        }

        if (args.Contains("--write-recipe", StringComparer.OrdinalIgnoreCase))
        {
            var recipe = ProgramFootprint.DraftRecipe(report);
            var errors = RecipeStore.Validate(recipe, recipe.Id);
            if (errors.Count > 0)
            {
                output.WriteLine("Черновик рецепта не годится: " + string.Join("; ", errors));
                return 2;
            }

            if (RecipeStore.BuiltIn.Any(r => r.Id.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase)))
            {
                output.WriteLine($"Встроенный рецепт «{recipe.Id}» уже есть — черновик не пишу, чтобы не перекрыть проверенное знание.");
                return 2;
            }

            var path = ProgramFootprint.SaveDraft(recipe);
            output.WriteLine($"Черновик рецепта: {path}");
            output.WriteLine("Режим в нём — гипотеза (Verified.Mode = null). Проверьте откатом (--rollback-drill --clean-pc) и впишите дату в Verified.");
        }

        return 0;
    }

    private static int RunLearnGames(string[] args, TextWriter output)
    {
        var package = ValueAfter(args, "--package")
            ?? throw new InvalidOperationException("Не указан --package для --learn-games.");
        var config = ConfigStore.Load(package);
        var profile = ResolveProfile(args, config);
        var portableRoot = PathTokens.Expand(profile.PortableRoot, profile);

        var result = LearnedGames.Learn(profile, portableRoot, output.WriteLine);
        foreach (var note in result.Notes)
        {
            output.WriteLine(note);
        }

        if (result.Learned is null)
        {
            return 2;
        }

        PackageIntegrity.Write(portableRoot, output.WriteLine);
        output.WriteLine($"Схема записана: {LearnedGames.PathFor(portableRoot)}. Новые игры этого лаунчера заберёт --sync-games (и --serve).");
        return 0;
    }

    private static int RunImportPaf(string[] args, TextWriter output)
    {
        var source = ValueAfter(args, "--import-paf")
            ?? throw new InvalidOperationException("Укажите launcher.ini PortableApps: --import-paf \"…\\App\\AppInfo\\Launcher\\FooPortable.ini\".");
        var ini = PortableAppsImport.FindLauncherIni(source);
        var import = PortableAppsImport.Convert(ini, ValueAfter(args, "--installed"));
        if (ValueAfter(args, "--name") is { Length: > 0 } name)
        {
            import.Profile.Name = name;
        }

        foreach (var folder in import.Profile.Folders)
        {
            output.WriteLine($"  + папка {folder}");
        }

        foreach (var key in import.Profile.RegistryKeys)
        {
            output.WriteLine($"  + реестр {key}");
        }

        foreach (var note in import.Notes)
        {
            output.WriteLine($"  - {note}");
        }

        if (import.Profile.Folders.Count == 0 && import.Profile.RegistryKeys.Count == 0)
        {
            return 2;
        }

        var path = ExternalProfileStore.Save(import.Profile);
        output.WriteLine($"Профиль записан: {path}. Следующая сборка этой программы возьмёт папки и ветки из него.");
        return 0;
    }
}
