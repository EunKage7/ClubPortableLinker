using System.Text;
using System.Text.Json;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Пакет тянет ЧУЖУЮ программу, совпавшую по родовому слову в названии.
// Живой случай 2026-08-21: пакет «EA Desktop» держал ссылки на Roaming\Telegram Desktop,
// Docker Desktop и GitHub Desktop — общее у них только слово «Desktop». Применение увезло бы
// 2,3 ГБ переписки Telegram внутрь пакета EA, а на клубных машинах — у каждого пользователя.
// Сборщик так больше не делает, но пакеты СТАРЫХ версий лежат на дисках и остаются опасными.
public class ForeignLinkTests
{
    private static PackageVerificationReport VerifyWith(string profileName, string source)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cplforeign-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, ConfigStore.PortableDirectoryName));
        try
        {
            var json =
                "{\"Profiles\":[{\"Name\":" + JsonSerializer.Serialize(profileName) +
                ",\"PortableRoot\":\"{configDir}\",\"Links\":[{\"Name\":\"x\",\"Source\":" +
                JsonSerializer.Serialize(source) +
                ",\"Target\":\"{portableRoot}\\\\Data\"}],\"Batches\":[],\"RegistryFiles\":[],\"Games\":[]}]}";

            File.WriteAllText(
                Path.Combine(dir, ConfigStore.PortableDirectoryName, ConfigStore.ManifestFileName),
                json,
                new UTF8Encoding(false));

            return PackageVerifier.Verify(dir);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* временная папка */ }
        }
    }

    private static bool HasForeign(PackageVerificationReport report) =>
        report.Issues.Any(i => i.Code == "link_foreign_program");

    [Fact]
    public void Foreign_program_matched_only_by_generic_word_is_rejected()
    {
        var report = VerifyWith("EA Desktop", @"C:\Users\U\AppData\Roaming\Telegram Desktop");
        Assert.True(HasForeign(report), "ссылка на Telegram Desktop должна быть отмечена как чужая");
    }

    [Fact]
    public void Package_own_folder_is_not_flagged()
    {
        // «EA» короче порога слова, общим остаётся родовое «Desktop» — но это СВОЯ папка.
        var report = VerifyWith("EA Desktop", @"C:\Program Files\Electronic Arts\EA Desktop");
        Assert.False(HasForeign(report), "собственная папка пакета не должна считаться чужой");
    }

    [Fact]
    public void Vendor_folder_from_special_rule_is_not_flagged()
    {
        // Спец-правила добавляют вендорские папки, не совпадающие по имени вовсе:
        // Battle.net → Blizzard Entertainment, DaVinci → Blackmagic Design.
        Assert.False(HasForeign(VerifyWith("Battle.net", @"C:\ProgramData\Blizzard Entertainment")));
        Assert.False(HasForeign(VerifyWith("DaVinci", @"C:\ProgramData\Blackmagic Design")));
    }
}
