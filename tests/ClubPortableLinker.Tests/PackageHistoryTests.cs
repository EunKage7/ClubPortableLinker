using System.Text;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Журнал .portable\history.jsonl — единственный источник фактов «что пакет реально сделал
// с этой машиной». Ломаться он не имеет права ни в одну сторону: ни ронять применение,
// ни терять записи из-за одной битой строки.
public class PackageHistoryTests
{
    [Fact]
    public void Entries_are_written_and_read_back_in_order()
    {
        var root = NewTempDir();
        try
        {
            var profile = NewProfile(root);
            PackageHistory.Append(profile, HistoryOperations.SourceMoved, @"C:\Program Files\Epic", root + @"\ProgramFiles\Epic");
            PackageHistory.Append(profile, HistoryOperations.LinkCreated, @"C:\Program Files\Epic", root + @"\ProgramFiles\Epic", "Epic");

            var entries = PackageHistory.Read(root);

            Assert.Equal(2, entries.Count);
            Assert.Equal(HistoryOperations.SourceMoved, entries[0].Operation);
            Assert.Equal(HistoryOperations.LinkCreated, entries[1].Operation);
            Assert.Equal(@"C:\Program Files\Epic", entries[1].Source);
            Assert.Equal("Epic", entries[1].Note);
            Assert.Equal("TestPack", entries[1].Profile);
            Assert.False(string.IsNullOrWhiteSpace(entries[1].Timestamp));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Last_count_returns_newest_entries()
    {
        var root = NewTempDir();
        try
        {
            var profile = NewProfile(root);
            for (var i = 0; i < 5; i++)
            {
                PackageHistory.Append(profile, HistoryOperations.LinkCreated, $@"C:\App{i}", root);
            }

            var entries = PackageHistory.Read(root, lastCount: 2);

            Assert.Equal(2, entries.Count);
            Assert.Equal(@"C:\App3", entries[0].Source);
            Assert.Equal(@"C:\App4", entries[1].Source);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Truncated_line_does_not_hide_the_rest_of_the_journal()
    {
        // Обрыв питания на бездисковой машине оставляет недописанную последнюю строку.
        var root = NewTempDir();
        try
        {
            var profile = NewProfile(root);
            PackageHistory.Append(profile, HistoryOperations.LinkCreated, @"C:\Good", root);

            var path = PackageHistory.GetPath(root);
            File.AppendAllText(path, "{\"Operation\":\"link_cre", new UTF8Encoding(false));

            var entries = PackageHistory.Read(root);

            Assert.Single(entries);
            Assert.Equal(@"C:\Good", entries[0].Source);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Cyrillic_paths_stay_readable_in_the_file()
    {
        // Журнал читают глазами: \u0418\u0433... вместо «Игры» делал бы его бесполезным.
        var root = NewTempDir();
        try
        {
            var profile = NewProfile(root);
            PackageHistory.Append(profile, HistoryOperations.SourceBackedUp, @"D:\Игры\Мой Лаунчер", root);

            var text = File.ReadAllText(PackageHistory.GetPath(root));

            Assert.Contains(@"D:\\Игры\\Мой Лаунчер", text);
            Assert.Equal(@"D:\Игры\Мой Лаунчер", PackageHistory.Read(root)[0].Source);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Missing_journal_reads_as_empty()
    {
        var root = NewTempDir();
        try
        {
            // Пакет собран версией без журнала — это не ошибка, а пустая история.
            Assert.Empty(PackageHistory.Read(root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Append_never_throws_on_broken_profile()
    {
        // Журнал зовётся В СЕРЕДИНЕ переноса данных: исключение отсюда оставило бы
        // пакет полусобранным из-за диагностики.
        var profile = new AppProfile { Name = "Broken", PortableRoot = "" };
        PackageHistory.Append(profile, HistoryOperations.LinkCreated, @"C:\App");

        var onNonExistentDisk = new AppProfile { Name = "Broken", PortableRoot = @"Z:\нет\такого\диска" };
        PackageHistory.Append(onNonExistentDisk, HistoryOperations.LinkCreated, @"C:\App");
    }

    [Fact]
    public void Reader_works_while_file_is_open_for_writing()
    {
        // Run.bat применяет пакет при каждом запуске; --history не должен падать в это время.
        var root = NewTempDir();
        try
        {
            var profile = NewProfile(root);
            PackageHistory.Append(profile, HistoryOperations.LinkCreated, @"C:\App", root);

            using var writer = new FileStream(
                PackageHistory.GetPath(root), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

            Assert.Single(PackageHistory.Read(root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Restore_reports_replaced_data_that_it_does_not_return()
    {
        // Данные, уехавшие в _Replaced, откат не возвращает (в пакете уже свои). Раньше их
        // путь знал только лог сборки, и оператор сносил пакет вместе с единственной копией.
        var root = NewTempDir();
        try
        {
            var profile = NewProfile(root);
            var replaced = Path.Combine(root, "_Replaced", "C_Users_Тест_AppData_Local_App");
            Directory.CreateDirectory(replaced);
            File.WriteAllText(Path.Combine(replaced, "save.txt"), "старые данные");

            PackageHistory.Append(profile, HistoryOperations.SourceBackedUp,
                @"C:\Users\Тест\AppData\Local\App", replaced, "_Replaced");

            var lines = new List<string>();
            PortableEngine.Restore(profile, apply: false, lines.Add);

            var text = string.Join("\n", lines);
            Assert.Contains("замещённые данные", text);
            Assert.Contains(replaced, text);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Restore_stays_silent_when_replaced_folder_is_already_gone()
    {
        // Копию уже забрали/удалили — сообщать о несуществующем пути незачем.
        var root = NewTempDir();
        try
        {
            var profile = NewProfile(root);
            PackageHistory.Append(profile, HistoryOperations.SourceBackedUp,
                @"C:\Users\Тест\AppData\Local\App", Path.Combine(root, "_Replaced", "нет-такой"), "_Replaced");

            var lines = new List<string>();
            PortableEngine.Restore(profile, apply: false, lines.Add);

            Assert.DoesNotContain("замещённые данные", string.Join("\n", lines));
        }
        finally { Cleanup(root); }
    }

    private static AppProfile NewProfile(string root)
    {
        return new AppProfile { Name = "TestPack", PortableRoot = root, ConfigDirectory = root };
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cplhist-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, ConfigStore.PortableDirectoryName));
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* временная папка */ }
    }
}
