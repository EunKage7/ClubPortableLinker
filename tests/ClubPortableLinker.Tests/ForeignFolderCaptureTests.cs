using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Пакет не имеет права утащить чужую программу.
//
// Живой случай: пакет «EA Desktop» забрал в себя Telegram Desktop (13 696 файлов, 2,3 ГБ),
// Docker Desktop и GitHub Desktop — их данные уехали на игровой диск внутрь чужого пакета,
// а на исходных путях остались junction. Работало, но удаление пакета EA унесло бы с собой
// всю переписку Telegram. Тест фиксирует, что такое совпадение больше не проходит.
public class ForeignFolderCaptureTests
{
    private static IReadOnlyCollection<string> EaTokens()
        => AutoPortableBuilder.BuildTokens("EA Desktop", @"C:\Program Files\Electronic Arts\EA Desktop");

    [Theory]
    [InlineData("Telegram Desktop")]
    [InlineData("Docker Desktop")]
    [InlineData("GitHub Desktop")]
    [InlineData("Remote Desktop Manager")]
    public void Ea_package_does_not_match_foreign_desktop_apps(string foreignFolder)
    {
        Assert.False(
            AutoPortableBuilder.MatchesTokens(foreignFolder, EaTokens()),
            $"«{foreignFolder}» не имеет отношения к EA, но попал под токены пакета: "
            + string.Join(", ", EaTokens()));
    }

    [Theory]
    // Папку «Electronic Arts» в пакет приносят спец-правила платформы EA, а не токены имени,
    // поэтому её здесь нет: тест фиксирует именно работу токенов.
    [InlineData("EA Desktop")]
    [InlineData("EADesktop")]
    public void Ea_package_still_matches_its_own_folders(string ownFolder)
    {
        Assert.True(
            AutoPortableBuilder.MatchesTokens(ownFolder, EaTokens()),
            $"«{ownFolder}» — своя папка EA, но под токены не попала");
    }

    [Fact]
    public void Two_word_name_does_not_leak_through_its_generic_half()
    {
        // Общая половина многословного имени («… Desktop», «… Games», «… Launcher») не должна
        // работать самостоятельным токеном: иначе один клуб-пакет заберёт себе половину
        // пользовательских программ.
        var tokens = AutoPortableBuilder.BuildTokens("Rockstar Games", @"C:\Program Files\Rockstar Games\Launcher");

        Assert.False(AutoPortableBuilder.MatchesTokens("Epic Games", tokens));
        Assert.False(AutoPortableBuilder.MatchesTokens("Riot Games", tokens));

        // «window» в имени программы собирал в пакет записи всех «… Windows Desktop Runtime …».
        var window = AutoPortableBuilder.BuildTokens("Demo Window", @"C:\Program Files\demo-window");
        Assert.False(AutoPortableBuilder.MatchesTokens("Microsoft Windows Desktop Runtime - 8.0.34 (x64)", window));
        Assert.True(AutoPortableBuilder.MatchesTokens("Rockstar Games", tokens));
    }
}
