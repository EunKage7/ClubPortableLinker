using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// robocopy /MOVE удаляет из источника только то, что реально скопировал: файл, уже лежащий
// в цели с тем же размером и временем, он считает совпадающим и пропускает — а значит и не
// удаляет. Источник остаётся непустым, применение отказывает с «часть файлов осталась,
// возможно, заняты другим процессом», и оператор попадает в тупик: занятость тут ни при чём.
//
// Живой случай этапа 6 (пакет Battle.net): служба Update Helper пересоздала на C: свой
// AgentHelper.exe, байт в байт равный копии в пакете. Пакет не применялся вообще.
public class MergeLeftoverTests
{
    [Fact]
    public void Identical_leftovers_are_dropped_from_source()
    {
        var (source, target) = CreatePair();
        try
        {
            var stamp = new DateTime(2026, 8, 25, 7, 0, 0, DateTimeKind.Utc);
            WriteFile(Path.Combine(source, "AgentHelper.exe"), "same-bytes", stamp);
            WriteFile(Path.Combine(target, "AgentHelper.exe"), "same-bytes", stamp);

            var dropped = PortableEngine.DropSourceFilesAlreadyInTarget(source, target, _ => { });

            Assert.Equal(1, dropped);
            Assert.False(File.Exists(Path.Combine(source, "AgentHelper.exe")));
            // Копия в пакете обязана остаться — иначе «дочистка» стала бы потерей данных.
            Assert.True(File.Exists(Path.Combine(target, "AgentHelper.exe")));
        }
        finally
        {
            Cleanup(source, target);
        }
    }

    [Fact]
    public void Different_content_is_never_dropped()
    {
        var (source, target) = CreatePair();
        try
        {
            var stamp = new DateTime(2026, 8, 25, 7, 0, 0, DateTimeKind.Utc);
            // Тот же путь и то же время, но РАЗНЫЙ размер: это другой файл, и удалить
            // его из источника значило бы потерять данные, которых в пакете нет.
            WriteFile(Path.Combine(source, "config.ini"), "новая версия, длиннее", stamp);
            WriteFile(Path.Combine(target, "config.ini"), "старая", stamp);

            var dropped = PortableEngine.DropSourceFilesAlreadyInTarget(source, target, _ => { });

            Assert.Equal(0, dropped);
            Assert.True(File.Exists(Path.Combine(source, "config.ini")));
        }
        finally
        {
            Cleanup(source, target);
        }
    }

    [Fact]
    public void Newer_source_file_is_kept()
    {
        var (source, target) = CreatePair();
        try
        {
            // Размер совпал случайно, а время — нет: файл в источнике новее, значит это
            // свежие данные пользователя. Их место в пакете, но решает перенос, не дочистка.
            WriteFile(Path.Combine(source, "save.dat"), "aaaaa", new DateTime(2026, 8, 25, 7, 0, 0, DateTimeKind.Utc));
            WriteFile(Path.Combine(target, "save.dat"), "bbbbb", new DateTime(2026, 8, 20, 7, 0, 0, DateTimeKind.Utc));

            var dropped = PortableEngine.DropSourceFilesAlreadyInTarget(source, target, _ => { });

            Assert.Equal(0, dropped);
            Assert.True(File.Exists(Path.Combine(source, "save.dat")));
        }
        finally
        {
            Cleanup(source, target);
        }
    }

    [Fact]
    public void File_missing_in_package_is_kept()
    {
        var (source, target) = CreatePair();
        try
        {
            WriteFile(Path.Combine(source, "only-here.log"), "данные", DateTime.UtcNow);

            var dropped = PortableEngine.DropSourceFilesAlreadyInTarget(source, target, _ => { });

            Assert.Equal(0, dropped);
            Assert.True(File.Exists(Path.Combine(source, "only-here.log")));
        }
        finally
        {
            Cleanup(source, target);
        }
    }

    [Fact]
    public void Nested_folders_are_walked()
    {
        var (source, target) = CreatePair();
        try
        {
            var stamp = new DateTime(2026, 8, 25, 7, 0, 0, DateTimeKind.Utc);
            // Реальная раскладка случая: файл лежит в подпапке службы, а не в корне.
            WriteFile(Path.Combine(source, "battlenet_helpersvc", "AgentHelper.exe"), "same", stamp);
            WriteFile(Path.Combine(target, "battlenet_helpersvc", "AgentHelper.exe"), "same", stamp);

            var dropped = PortableEngine.DropSourceFilesAlreadyInTarget(source, target, _ => { });

            Assert.Equal(1, dropped);
        }
        finally
        {
            Cleanup(source, target);
        }
    }

    private static (string Source, string Target) CreatePair()
    {
        var root = Path.Combine(Path.GetTempPath(), $"cpl-merge-{Guid.NewGuid():N}");
        var source = Path.Combine(root, "src");
        var target = Path.Combine(root, "dst");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        return (source, target);
    }

    private static void WriteFile(string path, string content, DateTime writeTimeUtc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, writeTimeUtc);
    }

    private static void Cleanup(string source, string target)
    {
        try
        {
            var root = Path.GetDirectoryName(source.TrimEnd('\\'));
            if (root is not null && Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch
        {
            // временная папка — переживём
        }
    }
}
