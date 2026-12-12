using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Прогресс переноса считается по выводу robocopy. Разбор идёт по СТРУКТУРЕ строки
// (табы), потому что класс файла локализован, а имя файла само бывает числом.
// Ошибка разбора не ломает перенос — она только врёт оператору о цифрах, поэтому
// строки взяты из реального вывода robocopy /BYTES /NDL /NP /NJH /NJS.
public class RobocopyProgressTests
{
    [Fact]
    public void Real_file_line_gives_its_size()
    {
        const string line = "\t    New File  \t\t 3145728\tC:\\src\\big.bin";
        Assert.Equal(3145728, PortableEngine.TryParseRobocopyFileSize(line));
    }

    [Fact]
    public void Localized_class_column_does_not_matter()
    {
        // На русской Windows колонка класса переведена — разбор от неё не зависит.
        const string line = "\t    Новый файл  \t\t 1048576\tD:\\Игры\\Лаунчер\\data.pak";
        Assert.Equal(1048576, PortableEngine.TryParseRobocopyFileSize(line));
    }

    [Fact]
    public void File_named_as_number_is_not_counted_as_size()
    {
        // Имя файла «12345» — последнее поле; размер берём предпоследним.
        const string line = "\t    New File  \t\t      12\tC:\\src\\sub\\12345";
        Assert.Equal(12, PortableEngine.TryParseRobocopyFileSize(line));
    }

    [Theory]
    // Ошибки, ожидание повтора и служебные строки табов не содержат — не должны
    // попадать в счётчик и завышать прогресс.
    [InlineData("2026/08/01 01:30:00 ERROR 32 (0x00000020) Copying File C:\\src\\locked.bin")]
    [InlineData("Ожидание 30 секунд... Повторение...")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-------------------------------------------------------------------------------")]
    public void Noise_lines_are_ignored(string line)
    {
        Assert.Equal(0, PortableEngine.TryParseRobocopyFileSize(line));
    }

    [Fact]
    public void Progress_accumulates_across_files()
    {
        // Оператор должен видеть, сколько ГБ из скольких уже уехало, а не «выполняется…».
        var lines = new List<string>();
        PortableEngine.ConsumeRobocopyOutput(
            new StringReader(FileLine(300 * MB) + "\n" + FileLine(300 * MB) + "\n" + FileLine(400 * MB)),
            totalBytes: 1000 * MB,
            log: lines.Add,
            interval: TimeSpan.Zero);

        Assert.Equal(4, lines.Count); // три промежуточных + итоговая
        Assert.Contains("30%", lines[0]);
        Assert.Contains("60%", lines[1]);
        Assert.Contains("100%", lines[2]);
        Assert.Equal(lines[2], lines[3]);
    }

    [Fact]
    public void Throttling_keeps_only_the_final_line_for_a_fast_copy()
    {
        // Файлов в пакете бывают десятки тысяч: строка на каждый залипала бы на самом
        // логировании (в UI колбэк идёт через Invoke).
        var lines = new List<string>();
        PortableEngine.ConsumeRobocopyOutput(
            new StringReader(string.Join("\n", Enumerable.Range(0, 500).Select(_ => FileLine(2 * MB)))),
            totalBytes: 1000 * MB,
            log: lines.Add,
            interval: TimeSpan.FromMinutes(5));

        Assert.Single(lines);
        Assert.Contains("100%", lines[0]);
    }

    [Fact]
    public void Progress_never_exceeds_one_hundred_percent()
    {
        // Знаменатель — наш обход дерева, числитель — счёт robocopy. Файл, дописанный
        // после подсчёта, не должен давать «103%» и пугать оператора.
        var lines = new List<string>();
        PortableEngine.ConsumeRobocopyOutput(
            new StringReader(FileLine(1500 * MB)),
            totalBytes: 1000 * MB,
            log: lines.Add,
            interval: TimeSpan.Zero);

        Assert.All(lines, line => Assert.Contains("100%", line));
    }

    [Fact]
    public void Nothing_is_logged_when_size_is_unknown()
    {
        // Размер источника посчитать не удалось (-1) — врать цифрами не начинаем,
        // но поток дочитываем, иначе robocopy встанет на заполненном pipe.
        var lines = new List<string>();
        PortableEngine.ConsumeRobocopyOutput(
            new StringReader(FileLine(100 * MB)),
            totalBytes: -1,
            log: lines.Add,
            interval: TimeSpan.Zero);

        Assert.Empty(lines);
    }

    private const long MB = 1024L * 1024;

    private static string FileLine(long bytes) => $"\t    New File  \t\t {bytes}\tC:\\src\\file-{bytes}.bin";

    [Fact]
    public void Non_numeric_size_column_is_ignored()
    {
        // Без /BYTES размер печатается как «12.3 m» — это не число, счётчик его не берёт
        // (лучше не показать прогресс, чем показать выдуманный).
        const string line = "\t    New File  \t\t    12.3 m\tC:\\src\\big.bin";
        Assert.Equal(0, PortableEngine.TryParseRobocopyFileSize(line));
    }
}
