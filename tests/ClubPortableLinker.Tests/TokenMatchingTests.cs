using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Токен-матчинг — источник самых опасных багов (перенос ЧУЖИХ папок и захват чужого реестра).
// Каждый Theory-кейс ниже — реальный случай из аудита, а не выдуманный пример.
public class TokenMatchingTests
{
    [Theory]
    // Своё — должно находиться.
    [InlineData("sirus-launcher-v2", "sirus", true)]          // папка с дефисами
    [InlineData("SirusLauncher", "sirus", true)]              // camelCase-граница
    [InlineData("BlueStacks_nxt", "bluestacks", true)]        // граница по «_»
    [InlineData("Epic Games", "epic", true)]                  // граница по пробелу
    [InlineData("obsidian", "obsidian", true)]                // точное совпадение
    // Чужое — НЕ должно (иначе данные соседних приложений уедут в чужой пакет).
    [InlineData("Twitch", "itch", false)]                     // подстрока в середине
    [InlineData("WitchIt", "itch", false)]                    // подстрока в начале слова-хвоста
    [InlineData("Programs", "pro", false)]                    // «Video Studio Pro» → корень per-user установок
    [InlineData("Windows Defender Advanced Threat Protection", "pro", false)]
    [InlineData("Storage Wars", "rage", false)]               // «rage» внутри «Storage»
    [InlineData("Average Joe", "rage", false)]
    public void Token_matches_only_whole_words(string folderName, string token, bool expected)
    {
        Assert.Equal(expected, AutoPortableBuilder.ContainsTokenAtWordStart(folderName, token));
    }

    [Fact]
    public void Generic_words_do_not_become_tokens()
    {
        // «Video Studio Pro» раньше давало токены Video/Studio/Pro и уносило Visual Studio,
        // Defender ATP и %LOCALAPPDATA%\Programs.
        var tokens = AutoPortableBuilder.BuildTokens("Video Studio Pro", "");

        Assert.DoesNotContain("Video", tokens, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Studio", tokens, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Pro", tokens, StringComparer.OrdinalIgnoreCase);

        // При этом специфичность имени сохраняется — иначе приложение не найдётся вовсе.
        Assert.Contains("Video Studio Pro", tokens, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Specific_name_still_yields_usable_tokens()
    {
        // Как в жизни: имя сборки + ГЛАВНАЯ ПАПКА приложения (из неё и берутся точные токены —
        // «SirusLauncher» сам по себе папку «sirus-launcher-v2» не находит из-за дефисов).
        var tokens = AutoPortableBuilder.BuildTokens(
            "SirusLauncher",
            @"C:\Users\Test\AppData\Local\Programs\sirus-launcher-v2");

        Assert.Contains(tokens, t => AutoPortableBuilder.ContainsTokenAtWordStart("sirus-launcher-v2", t));
        // И связанную папку апдейтера тоже (её линкер выносит в пакет).
        Assert.Contains(tokens, t => AutoPortableBuilder.ContainsTokenAtWordStart("sirus-launcher-v2-updater", t));
    }

    [Fact]
    public void Foreign_folders_are_not_matched_by_generic_name()
    {
        var tokens = AutoPortableBuilder.BuildTokens("Media Player Classic", "");

        // Реальные папки этой машины, которые раньше попадали в пакет.
        Assert.False(AutoPortableBuilder.MatchesTokens("Windows Media Player", tokens));
        Assert.False(AutoPortableBuilder.MatchesTokens("HD-Player", tokens));
    }
}
