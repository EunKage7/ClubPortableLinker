using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Игры одной платформы не должны попадать в пакет другой.
//
// Сравнение по сырому «содержит подстроку» врало в обе стороны: leaf «EA» совпадал со
// «Steam» (st-EA-m), пустой leaf совпадал со всеми платформами сразу, а пакет с именем
// «Uplay» не находил ни одной игры Ubisoft — и оператор видел спокойное «игр не найдено».
public class PlatformMatchTests
{
    [Theory]
    [InlineData("Ubisoft Connect", @"D:\Programs\Ubisoft")]
    [InlineData("Ubisoft Connect", "Uplay")]
    [InlineData("Ubisoft Connect", "UbisoftConnect")]
    [InlineData("Battle.net", @"D:\Programs\BattleNet")]
    [InlineData("EA App", @"C:\Program Files\Electronic Arts\EA Desktop")]
    [InlineData("Epic", @"D:\Programs\Epic")]
    [InlineData("GOG Galaxy", @"D:\Programs\GOG Galaxy")]
    public void Package_finds_its_own_platform(string platform, string hint)
    {
        Assert.True(PlatformGameScanner.PlatformMatchesHint(platform, hint),
            $"пакет «{hint}» обязан находить игры платформы «{platform}»");
    }

    [Theory]
    [InlineData("Steam", "EA")]                                   // st-EA-m
    [InlineData("Epic", @"D:\Games\Epic Battle Fantasy")]          // игра, а не платформа
    [InlineData("EA App", @"C:\pkg\app")]                          // «app» — не EA App
    [InlineData("Steam", @"\")]                                    // пустой хвост пути
    [InlineData("Ubisoft Connect", @"D:\Programs\Epic")]           // чужой пакет
    [InlineData("Battle.net", @"D:\Programs\EA")]
    public void Package_does_not_grab_foreign_platform(string platform, string hint)
    {
        Assert.False(PlatformGameScanner.PlatformMatchesHint(platform, hint),
            $"пакет «{hint}» не имеет отношения к платформе «{platform}»");
    }
}
