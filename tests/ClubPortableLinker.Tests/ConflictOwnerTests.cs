using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Кому принадлежит занятый путь, если диск с чужим пакетом сейчас отключён.
//
// Журнал обслуживания 25.09: «Путь C:\ProgramData\Ubisoft уже принадлежит пакету
// D:\Programs\Ubisoft\ProgramData\Ubisoft» — вместо пакета называлась его подпапка, потому что
// манифест на отключённом D: прочитать нельзя. Корень пакета восстанавливается по раскладке.
public class ConflictOwnerTests
{
    [Theory]
    [InlineData(@"D:\Programs\Ubisoft\ProgramData\Ubisoft", @"D:\Programs\Ubisoft")]
    [InlineData(@"D:\Programs\Ubisoft\ProgramFilesX86\Ubisoft", @"D:\Programs\Ubisoft")]
    [InlineData(@"D:\Programs\Rodina\Local\Programs\Arizona Games Launcher", @"D:\Programs\Rodina")]
    [InlineData(@"D:\Programs\BattleNet\Roaming\Battle.net", @"D:\Programs\BattleNet")]
    // Имя пакета само совпадает с разделом — берётся раздел ближе к концу пути.
    [InlineData(@"E:\Pk\Local\Roaming\App", @"E:\Pk\Local")]
    public void Package_root_is_guessed_from_layout(string target, string expected)
    {
        Assert.Equal(expected, PortableEngine.GuessPackageRootByLayout(target), ignoreCase: true);
    }

    [Theory]
    [InlineData(@"D:\Games\Steam")]          // не пакет линкера — разделов нет
    [InlineData(@"D:\ProgramData\Something")] // раздел прямо в корне диска — не пакет
    public void Foreign_links_are_not_guessed(string target)
    {
        Assert.Null(PortableEngine.GuessPackageRootByLayout(target));
    }
}
