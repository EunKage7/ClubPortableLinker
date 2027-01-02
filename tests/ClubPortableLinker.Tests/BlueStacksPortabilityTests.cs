using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Живой тест 2026-12-12: пакет BlueStacks перенесён на «чистый ПК» (с машины снесено всё, что
// ставил установщик: COM-классы движка, служба-драйвер, ветки реестра, ссылки). Голый Run.bat
// давал «Упс! BlueStacks не смог запуститься»: движку (BstkSVC = VirtualBox) нужны COM-классы,
// а службу, импортированную reg-файлом, Windows видит только после перезагрузки — на бездисковом ПК
// же перезагрузка откатывает реестр. PreRun теперь регистрирует движок и драйвер сам.
public class BlueStacksPortabilityTests
{
    [Fact]
    public void PreRun_registers_engine_and_driver_before_launch()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-bs-" + Guid.NewGuid().ToString("N"));
        try
        {
            AutoPortableBuilder.WriteBlueStacksPreRun(root, "Rvc64", _ => { });
            var bat = File.ReadAllText(Path.Combine(root, ConfigStore.PortableDirectoryName, "PortablePreRun.bat"));

            Assert.Contains(@"BstkSVC.exe"" /RegServer", bat);
            Assert.Contains(@"regsvr32 /s ""%BS_DIR%\BstkC.dll""", bat);
            Assert.Contains(@"regsvr32 /s ""%BS_DIR%\BstkProxyStub.dll""", bat);
            Assert.Contains("sc create BlueStacksDrv_nxt type= kernel", bat);
            Assert.Contains("sc start BlueStacksDrv_nxt", bat);

            // Регистрация — только если чего-то нет (повторный запуск ничего не трогает) ...
            Assert.Contains("LocalServer32\" >nul 2>nul && goto :bs_com_ok", bat);
            Assert.Contains("sc query BlueStacksDrv_nxt >nul 2>nul && goto :bs_drv_ok", bat);
            // ... и до выбора инстанса; setlocal нельзя — BS_INSTANCE должна дожить до Run.bat.
            Assert.True(bat.IndexOf("sc start", StringComparison.Ordinal) < bat.IndexOf("set \"BS_INSTANCE=", StringComparison.Ordinal));
            Assert.DoesNotContain("setlocal", bat, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
