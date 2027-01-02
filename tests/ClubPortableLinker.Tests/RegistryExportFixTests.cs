using System.Diagnostics;
using System.Text;
using ClubPortableLinker;
using Microsoft.Win32;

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

    // reg export пишет каждый \n как \r\n, и \r\n внутри значения выходит \r\r\n. Значение должно
    // вернуться точно таким, каким было, а не с удвоенными переводами строк.
    [Theory]
    [InlineData("a\r\nb")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    [InlineData("\r\n\r\nпервые пустые, \"кавычки\" и C:\\путь\\\r\n")]
    public void Multiline_value_survives_export_and_import(string value)
    {
        var key = @"Software\CplReg" + Guid.NewGuid().ToString("N")[..8];
        var file = Path.GetTempFileName();
        try
        {
            using (var created = Registry.CurrentUser.CreateSubKey(key))
            {
                created.SetValue("Desc", value);
                created.SetValue("After", "хвост");
            }

            Reg("export", @"HKCU\" + key, file, "/y");
            Assert.True(RegistryExportFix.HasMultilineStringValue(file));
            Assert.Equal(1, RegistryExportFix.NormalizeMultilineValues(file));
            Registry.CurrentUser.DeleteSubKeyTree(key);
            Reg("import", file);

            using var back = Registry.CurrentUser.OpenSubKey(key)!;
            Assert.Equal(value, back.GetValue("Desc"));
            Assert.Equal("хвост", back.GetValue("After"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, false);
            File.Delete(file);
        }

        static void Reg(params string[] args)
        {
            using var process = Process.Start(new ProcessStartInfo("reg.exe", args) { UseShellExecute = false, CreateNoWindow = true })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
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

    // Принесённый руками REGEDIT4 в cp1251 (ревью 20.12): раньше читался как UTF-8, кириллица
    // становилась «�», и NormalizeMultilineValues записывал мусор обратно.
    private const string AnsiReg =
        "REGEDIT4\r\n" +
        "\r\n" +
        "[HKEY_CURRENT_USER\\Software\\{0}]\r\n" +
        "\"Desc\"=\"Первая строка.\r\n" +
        "Вторая строка.\"\r\n" +
        "\"After\"=\"хвост на кириллице\"\r\n";

    [Fact]
    public void Ansi_regedit4_keeps_cyrillic_after_normalize()
    {
        var cp1251 = RegistryExportFix.AnsiEncoding;
        Assert.Equal(1251, cp1251.CodePage);
        var file = Path.Combine(Path.GetTempPath(), $"cpl-ansi-{Guid.NewGuid():N}.reg");
        try
        {
            File.WriteAllText(file, string.Format(AnsiReg, "TestPack"), cp1251);
            Assert.Equal(1251, RegistryExportFix.DetectEncoding(file).CodePage);

            Assert.Equal(1, RegistryExportFix.NormalizeMultilineValues(file));
            var bytes = File.ReadAllBytes(file);
            var text = cp1251.GetString(bytes);

            Assert.DoesNotContain('\uFFFD', text);
            Assert.StartsWith("REGEDIT4", text);
            Assert.Contains("\"After\"=\"хвост на кириллице\"", text);
            // hex(1) и в REGEDIT4 — UTF-16LE: reg import кладёт эти байты в реестр как есть.
            Assert.Contains("\"Desc\"=hex(1):1f,04,35,04", text);
            Assert.Contains("\"Desc\"=hex(1):" + RegistryExportFix.ToHexBytes("Первая строка.\nВторая строка."), text.Replace("\r\n", "\n"));
            // Файл остался в cp1251, без BOM и без UTF-8.
            Assert.False(bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE);
            Assert.Throws<DecoderFallbackException>(() => new UTF8Encoding(false, true).GetString(bytes));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Bomless_file_that_is_not_utf8_is_read_as_ansi()
    {
        var file = Path.Combine(Path.GetTempPath(), $"cpl-ansi-{Guid.NewGuid():N}.reg");
        try
        {
            File.WriteAllText(file, "Windows Registry Editor Version 5.00\r\n\r\n\"x\"=\"Игра\"\r\n", RegistryExportFix.AnsiEncoding);
            Assert.Equal(1251, RegistryExportFix.DetectEncoding(file).CodePage);

            File.WriteAllText(file, "Windows Registry Editor Version 5.00\r\n\r\n\"x\"=\"Игра\"\r\n", new UTF8Encoding(false));
            Assert.IsType<UTF8Encoding>(RegistryExportFix.DetectEncoding(file));

            File.WriteAllText(file, "Windows Registry Editor Version 5.00\r\n", new UTF8Encoding(true));
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, RegistryExportFix.DetectEncoding(file).GetPreamble());
        }
        finally
        {
            File.Delete(file);
        }
    }

    // Настоящий reg import исправленного REGEDIT4-файла в изолированную ветку HKCU:
    // многострочное значение с кириллицей возвращается целым. Админ не нужен.
    [Fact]
    public void Ansi_regedit4_after_normalize_imports_cyrillic_intact()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var tag = "CplAnsiTest-" + Guid.NewGuid().ToString("N")[..8];
        var file = Path.Combine(Path.GetTempPath(), tag + ".reg");
        try
        {
            File.WriteAllText(file, string.Format(AnsiReg, tag), RegistryExportFix.AnsiEncoding);
            Assert.Equal(1, RegistryExportFix.NormalizeMultilineValues(file));

            using (var reg = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reg.exe"), $"import \"{file}\"")
                   {
                       UseShellExecute = false,
                       CreateNoWindow = true,
                       RedirectStandardError = true,
                       RedirectStandardOutput = true
                   })!)
            {
                reg.WaitForExit(30_000);
                Assert.Equal(0, reg.ExitCode);
            }

            using var key = Registry.CurrentUser.OpenSubKey($@"Software\{tag}");
            Assert.NotNull(key);
            Assert.Equal("Первая строка.\nВторая строка.", ((string)key!.GetValue("Desc")!).Replace("\r\n", "\n"));
            Assert.Equal("хвост на кириллице", key.GetValue("After"));
        }
        finally
        {
            File.Delete(file);
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\{tag}", throwOnMissingSubKey: false);
        }
    }

    private static string WriteReg(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cpl-regfix-{Guid.NewGuid():N}.reg");
        // Так пишет reg.exe: UTF-16 LE с BOM.
        File.WriteAllText(path, content, new UnicodeEncoding(false, true));
        return path;
    }
}
