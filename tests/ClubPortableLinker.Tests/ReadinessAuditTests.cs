using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Проверка достаточности пакета: заведётся ли он на ЧИСТОЙ машине.
//
// Главная ловушка этой проверки — отвечать на неправильный вопрос. Машина сборщика годами
// обрастает Visual C++, DirectX и .NET, поэтому «есть ли библиотека в System32» здесь всегда
// «да» — и аудит рапортовал бы готовность пакету, который в клубе не стартует. Runtime-пакеты
// обязаны считаться недостающими независимо от того, что стоит у сборщика.
public class ReadinessAuditTests
{
    [Theory]
    [InlineData("MSVCP140.dll")]
    [InlineData("VCRUNTIME140_1.dll")]
    [InlineData("msvcr100.dll")]
    [InlineData("d3dx9_43.dll")]
    [InlineData("xinput1_3.dll")]
    public void Redistributables_are_never_treated_as_part_of_Windows(string dll)
    {
        Assert.NotNull(ReadinessAudit.KnownRuntime(dll));
    }

    [Theory]
    [InlineData("kernel32.dll")]
    [InlineData("user32.dll")]
    [InlineData("ws2_32.dll")]
    [InlineData("Qt5Core.dll")]
    public void Ordinary_libraries_are_not_reported_as_runtime_packages(string dll)
    {
        Assert.Null(ReadinessAudit.KnownRuntime(dll));
    }

    [Fact]
    public void Pe_imports_are_read_from_a_real_executable()
    {
        var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        Assert.True(File.Exists(notepad), "в System32 нет notepad.exe — тест негде выполнить");

        var imports = PeImports.Read(notepad);

        Assert.NotEmpty(imports);
        Assert.Contains(imports, dll => dll.StartsWith("KERNEL32", StringComparison.OrdinalIgnoreCase)
                                     || dll.StartsWith("api-ms-win-core", StringComparison.OrdinalIgnoreCase));
    }

    // Первая версия поиска зашитых путей смотрела одно написание — и молча пропускала именно
    // те файлы, ради которых делалась: в JSON обратный слэш экранируется, в yaml/ini путь
    // часто пишут через прямой. Тест ловил бы это сразу.
    [Fact]
    public void Hardcoded_path_is_found_in_every_writing_used_by_configs()
    {
        const string path = @"D:\Programs\Rodina";

        Assert.True(ReadinessAudit.ContainsPath(@"gamePath=D:\Programs\Rodina", path));
        Assert.True(ReadinessAudit.ContainsPath(@"{ ""gamePath"": ""D:\\Programs\\Rodina"" }", path));
        Assert.True(ReadinessAudit.ContainsPath(@"gamePath: D:/Programs/Rodina", path));
        Assert.True(ReadinessAudit.ContainsPath(@"путь = d:\programs\rodina", path)); // регистр не важен

        Assert.False(ReadinessAudit.ContainsPath(@"D:\Programs\Другая", path));
        Assert.False(ReadinessAudit.ContainsPath("", path));
    }

    // Служебные артефакты линкера и логи содержат абсолютные пути по построению. Если ругаться
    // и на них, единственная настоящая находка тонет среди десятка ложных — и отчёт перестают читать.
    [Theory]
    [InlineData(@".portable\Registry\App__HKCU.reg", true)]
    [InlineData(@".portable\Drill\links.json", true)]
    [InlineData(@".portable\Removed\Foreign.reg", true)]
    [InlineData(@"logs\launcher_log.txt", true)]
    [InlineData(@"Local\App\cache\state.json", true)]
    [InlineData(@"App\service.log", true)]
    [InlineData(@"Local\WarThunder\.launcher_log\2026_12_18_08_37_33_19704.txt", true)]   // живой --serve 20.12
    [InlineData(@"Roaming\EVE Online\sentry\scope_v3.json", true)]
    [InlineData(@"Roaming\App\crash-logs\last.json", true)]
    [InlineData(@"Roaming\Catalog\settings.json", false)]                              // «log» внутри слова — не лог
    [InlineData(@".portable\PortablePreRun.bat", false)]   // выполняется на клиенте — проверяем
    [InlineData(@"Roaming\arizona-launcher\settings.json", false)]
    [InlineData(@"App\config.ini", false)]
    public void Service_files_and_logs_are_ignored_but_real_configs_are_not(string relative, bool expectedNoise)
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-noise-root");
        Assert.Equal(expectedNoise, ReadinessAudit.IsNoise(root, Path.Combine(root, relative)));
    }

    [Fact]
    public void Non_executable_files_do_not_crash_the_reader()
    {
        var file = Path.Combine(Path.GetTempPath(), "cpl-notpe-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        File.WriteAllText(file, "это не PE, а обычный текст");
        try
        {
            Assert.Empty(PeImports.Read(file));
        }
        finally
        {
            try { File.Delete(file); } catch { /* временный файл */ }
        }
    }
}
