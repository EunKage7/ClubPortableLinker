using System.Text;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// «reg.exe export» записывает многострочное строковое значение буквально — с переводами
// строк внутри кавычек. «reg.exe import» такой файл читает НЕПРАВИЛЬНО: возвращает код 0,
// печатает «операция успешно завершена», а значение в реестре становится ПУСТЫМ.
//
// Проверено round-trip'ом на изолированной ветке HKCU\Software\CplDrillTest: значение из
// трёх абзацев уехало в пустоту, соседнее однострочное вернулось целым. Для пакета это
// тихая потеря данных на каждой клубной машине. Нашла репетиция отката на Battle.net —
// «ApplicationDescription» из ветки Capabilities не восстанавливался.
public class RegistryExportFixTests
{
    [Fact]
    public void Multiline_value_is_rewritten_to_hex()
    {
        var file = WriteReg(
            "Windows Registry Editor Version 5.00\r\n" +
            "\r\n" +
            "[HKEY_CURRENT_USER\\Software\\TestPack]\r\n" +
            "\"Desc\"=\"Первая строка.\r\n" +
            "\r\n" +
            "Вторая строка.\"\r\n" +
            "\"After\"=\"хвост\"\r\n");

        var fixedCount = RegistryExportFix.NormalizeMultilineValues(file);
        var text = File.ReadAllText(file, Encoding.Unicode);

        Assert.Equal(1, fixedCount);
        Assert.Contains("\"Desc\"=hex(1):", text);
        // Соседнее однострочное значение трогать нельзя — оно и так импортируется верно.
        Assert.Contains("\"After\"=\"хвост\"", text);
    }

    [Fact]
    public void Hex_encodes_utf16_with_terminator()
    {
        // REG_SZ в реестре хранится как UTF-16LE с завершающим нулевым символом. «A» —
        // это 41,00, и без хвостовых 00,00 импортированное значение осталось бы без
        // терминатора.
        Assert.Equal("41,00,00,00", RegistryExportFix.ToHexBytes("A"));
    }

    [Fact]
    public void Single_line_file_is_left_untouched()
    {
        var original =
            "Windows Registry Editor Version 5.00\r\n" +
            "\r\n" +
            "[HKEY_CURRENT_USER\\Software\\TestPack]\r\n" +
            "\"InstallDir\"=\"D:\\\\Games\\\\Assassin's Creed\"\r\n" +
            "\"LangId\"=dword:00000001\r\n";
        var file = WriteReg(original);

        var fixedCount = RegistryExportFix.NormalizeMultilineValues(file);

        Assert.Equal(0, fixedCount);
        Assert.Equal(original, File.ReadAllText(file, Encoding.Unicode));
        Assert.False(RegistryExportFix.HasMultilineStringValue(file));
    }

    [Fact]
    public void Escaped_quote_inside_path_is_not_multiline()
    {
        // ApplicationIcon хранит путь в кавычках: "\"C:\\…\\app.exe\",0". Если считать
        // экранированную кавычку открывающей, «починка» съела бы половину ветки.
        var file = WriteReg(
            "Windows Registry Editor Version 5.00\r\n" +
            "\r\n" +
            "[HKEY_CURRENT_USER\\Software\\TestPack]\r\n" +
            "\"ApplicationIcon\"=\"\\\"C:\\\\Battle.net\\\\Battle.net.exe\\\",0\"\r\n" +
            "\"Name\"=\"Battle.net\"\r\n");

        Assert.False(RegistryExportFix.HasMultilineStringValue(file));
        Assert.Equal(0, RegistryExportFix.NormalizeMultilineValues(file));
    }

    [Fact]
    public void Multiline_is_detected_for_already_built_packages()
    {
        // Пакеты, собранные до фикса, такие значения уже содержат — проверка обязана
        // сказать об этом оператору, иначе потеря останется невидимой.
        var file = WriteReg(
            "Windows Registry Editor Version 5.00\r\n" +
            "\r\n" +
            "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Blizzard Entertainment\\Battle.net\\Capabilities]\r\n" +
            "\"ApplicationDescription\"=\"Battle.net — это новый этап.\r\n" +
            "\r\n" +
            "Мы собрали воедино все программы запуска.\"\r\n");

        Assert.True(RegistryExportFix.HasMultilineStringValue(file));
    }

    private static string WriteReg(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cpl-regfix-{Guid.NewGuid():N}.reg");
        // Так пишет reg.exe: UTF-16 LE с BOM.
        File.WriteAllText(path, content, new UnicodeEncoding(false, true));
        return path;
    }
}
