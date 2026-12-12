using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Профили-файлы (папка «profiles» рядом с exe) — способ добавить программу без правки кода.
// Главная опасность здесь не в том, что профиль не сработает, а в том, что он сработает НЕ ТАМ:
// маркер профиля инди-игры лежит на диске всегда, и без привязки к тому, что собирают сейчас,
// её папки уехали бы в чужой пакет (например в Steam).
public class ExternalProfileTests
{
    private static string NewDir(string suffix)
    {
        var path = Path.Combine(Path.GetTempPath(), "cpl-extprof-" + Guid.NewGuid().ToString("N")[..8] + suffix);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void Profile_without_markers_never_matches()
    {
        var source = NewDir("-app");
        try
        {
            var external = new ExternalAppProfile { Name = "Без маркера", Folders = { source } };
            var profile = new AppProfile { Name = "Pack" };

            Assert.False(InvokeMatches(external, profile, [source]));
        }
        finally { TryDelete(source); }
    }

    [Fact]
    public void Profile_of_another_program_does_not_stick_to_this_build()
    {
        var building = NewDir("-steam");   // собираем это
        var foreign = NewDir("-indie");    // а маркер чужого профиля лежит вот здесь
        try
        {
            var external = new ExternalAppProfile { Name = "Чужая игра", DetectPaths = { foreign } };
            var profile = new AppProfile { Name = "Steam" };

            // Маркер существует на диске — но к текущей сборке отношения не имеет.
            Assert.False(InvokeMatches(external, profile, [building]));
        }
        finally { TryDelete(building); TryDelete(foreign); }
    }

    [Fact]
    public void Profile_matches_when_marker_belongs_to_what_is_being_built()
    {
        var app = NewDir("-app");
        var inner = Path.Combine(app, "bin");
        Directory.CreateDirectory(inner);
        try
        {
            var profile = new AppProfile { Name = "Pack" };

            // Маркер — сама собираемая папка.
            Assert.True(InvokeMatches(new ExternalAppProfile { Name = "A", DetectPaths = { app } }, profile, [app]));

            // Маркер — файл/папка ВНУТРИ собираемой папки: тоже про эту программу.
            Assert.True(InvokeMatches(new ExternalAppProfile { Name = "B", DetectPaths = { inner } }, profile, [app]));

            // Несуществующий маркер не срабатывает, даже если путь «похож».
            Assert.False(InvokeMatches(
                new ExternalAppProfile { Name = "C", DetectPaths = { Path.Combine(app, "нет-такой-папки") } },
                profile, [app]));
        }
        finally { TryDelete(app); }
    }

    [Fact]
    public void Broken_paths_in_someone_elses_json_do_not_crash_the_build()
    {
        foreach (var junk in new[] { "", "   ", "\"C:\\«кавычки»\"", "%НЕТ_ТАКОЙ_ПЕРЕМЕННОЙ%\\app", "C:\\<>|" })
        {
            var expanded = ExternalProfileStore.ExpandPath(junk);
            Assert.True(expanded.Length == 0 || Path.IsPathRooted(expanded), $"мусор развернулся во что-то странное: {junk} → {expanded}");
        }
    }

    private static bool InvokeMatches(ExternalAppProfile external, AppProfile profile, string[] paths)
    {
        var confirmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = NewDir("-root");
        try
        {
            // AddExternalProfileRules сам читает папку профилей рядом с exe, поэтому проверяем
            // именно решение о совпадении — через реальный вызов с подставленным профилем.
            return ExternalProfileMatchesProxy(external, profile, paths);
        }
        finally { TryDelete(root); _ = confirmed; }
    }

    // Тонкая обёртка: метод сопоставления внутренний, но именно он решает судьбу профиля.
    private static bool ExternalProfileMatchesProxy(ExternalAppProfile external, AppProfile profile, string[] paths)
    {
        var method = typeof(AutoPortableBuilder).GetMethod(
            "ExternalProfileMatches",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);
        return (bool)method!.Invoke(null, [external, profile, paths])!;
    }

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, true); } catch { /* временная папка */ }
    }
}
