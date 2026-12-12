using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Правило «чужой записи»: имя роднится с пакетом ТОЛЬКО через родовое слово.
//
// Живой случай 2026-08-21: пакет «EA Desktop» держал ссылку на Roaming\Telegram Desktop
// (2,3 ГБ переписки) и 22 чужие ветки реестра из 30 — Telegram, Docker, GitHub, NVIDIA,
// Remote Desktop Manager, меню правой кнопки Рабочего стола Windows. Run.bat импортирует
// ВСЕ .reg пакета глобом под администратором, то есть это уезжало бы на каждый клубный ПК.
public class ForeignNameTests
{
    [Theory]
    // Слитно (camelCase) — именно на этом правило спотыкалось, пока сравнивало целыми словами.
    [InlineData("EA Desktop", "TelegramDesktop")]
    [InlineData("EA Desktop", "GitHubDesktop")]
    [InlineData("EA Desktop", "DesktopBackground")]
    // Через разделители.
    [InlineData("EA Desktop", "docker-desktop")]
    [InlineData("EA Desktop", "Remote Desktop Manager")]
    [InlineData("EA Desktop", "Windows Desktop Search")]
    [InlineData("EA Desktop", "NvApp.DesktopContext")]
    // Другое родовое слово: «Connect» из «Ubisoft Connect» тянул COM-классы Office.
    [InlineData("Ubisoft Connect", "MsoTDAddin.Connect")]
    [InlineData("Ubisoft Connect", "MSOLAPUI140.ConnectDialog")]
    public void Foreign_when_only_generic_word_matches(string package, string candidate)
    {
        Assert.True(PackageVerifier.LooksLikeForeignName(package, candidate),
            $"«{candidate}» должно считаться чужим для пакета «{package}»");
    }

    [Theory]
    // Собственные папки и ветки пакета.
    [InlineData("EA Desktop", "EA Desktop")]
    [InlineData("EA Desktop", "EADesktop")]
    [InlineData("Ubisoft Connect", "Ubisoft")]
    [InlineData("Ubisoft Connect", "Ubisoft Game Launcher")]
    // Вендорские папки из спец-правил: с именем пакета не совпадают ВООБЩЕ, и трогать их
    // нельзя — иначе чистка выкинула бы половину рабочего пакета.
    [InlineData("Battle.net", "Blizzard Entertainment")]
    [InlineData("EA Desktop", "Electronic Arts")]
    [InlineData("EA Desktop", "Origin")]
    [InlineData("DaVinci", "Blackmagic Design")]
    [InlineData("Epic", "UnrealEngine")]
    [InlineData("RSI Launcher", "Roberts Space Industries")]
    public void Own_and_vendor_names_are_not_foreign(string package, string candidate)
    {
        Assert.False(PackageVerifier.LooksLikeForeignName(package, candidate),
            $"«{candidate}» НЕ должно считаться чужим для пакета «{package}»");
    }

    [Fact]
    public void Generic_word_inside_another_word_is_not_a_match()
    {
        // «Connect» внутри «Disconnected» — не граница слова, притягивать нечего.
        Assert.False(PackageVerifier.LooksLikeForeignName("Ubisoft Connect", "Disconnected"));
    }
}
