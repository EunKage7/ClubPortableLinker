using System.Text;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Опознание игры по её собственным файлам и восстановление записей о ней.
//
// Зачем это есть: сканер платформ читает РЕЕСТР, то есть работает ровно до тех пор, пока
// реестр цел. В клубе типичная картина обратная — файлы игры на игровом диске лежат, а
// записи о них нет: игру принесли папкой, переустановили лаунчер, откатился образ C:.
// Лаунчер показывает пустую библиотеку и предлагает качать 60 ГБ заново.
public class GameDiscoveryTests
{
    [Fact]
    public void Ubisoft_install_id_is_read_from_game_file()
    {
        // Хвост настоящего uplay_install.state от Assassin's Creed Syndicate.
        // Поле 27 встречается ДВАЖДЫ (2265 и 2266 — это номера DLC, они же лежат в папке
        // игры как dlc_11 и dlc_13), поле 28 — один раз со значением 1875, сама игра.
        var bytes = new byte[]
        {
            0xd8, 0x01, 0xd9, 0x11,   // поле 27 = 2265
            0xd8, 0x01, 0xda, 0x11,   // поле 27 = 2266
            0xe0, 0x01, 0xd3, 0x0e,   // поле 28 = 1875  ← номер установки
            0xe8, 0x01, 0x01,         // поле 29 = 1
            0xf8, 0x01, 0x00          // поле 31 = 0
        };

        var path = WriteTemp(bytes);
        Assert.Equal("1875", DiskGameScanner.UbisoftIdFromState(path));
    }

    [Fact]
    public void Timestamp_tail_is_not_mistaken_for_install_id()
    {
        // Первая версия читала байты «с конца, пока не попадётся правдоподобное число»
        // и на живой игре выдавала 238 вместо 1875: файл заканчивается меткой времени,
        // последние два байта которой сами по себе читаются как «238». Прописать ветку с
        // чужим номером хуже, чем не прописать ничего — в лаунчере появится установка,
        // которой не существует.
        var bytes = new byte[]
        {
            0xe0, 0x01, 0xd3, 0x0e,                                          // поле 28 = 1875
            0x80, 0x02, 0x8a, 0xe3, 0x85, 0x81, 0xb3, 0xf9, 0xbc, 0xee, 0x01 // поле 32 = метка времени
        };

        var path = WriteTemp(bytes);
        Assert.Equal("1875", DiskGameScanner.UbisoftIdFromState(path));
    }

    [Fact]
    public void Protobuf_walk_skips_strings_and_reads_numbers()
    {
        // Внутри state лежат и строки (имя игры, ветки реестра). Их надо пропускать по
        // длине, не заглядывая внутрь, иначе байты текста читались бы как числа.
        var bytes = new List<byte> { 0x0a, 0x03 };          // поле 1, тип 2 (строка), длина 3
        bytes.AddRange("abc"u8.ToArray());
        bytes.AddRange([0xe0, 0x01, 0xd3, 0x0e]);           // поле 28 = 1875

        var fields = DiskGameScanner.ProtobufVarintFields(bytes.ToArray());

        Assert.Single(fields);
        Assert.Equal(28, fields[0].Number);
        Assert.Equal(1875, fields[0].Value);
    }

    [Fact]
    public void Battlenet_product_is_read_from_build_info()
    {
        // .build.info — таблица с «|»: первая строка описывает колонки, дальше значения.
        // Код продукта прячется в «CDN Path» вида «tpr/sc2».
        var path = Path.Combine(Path.GetTempPath(), $"cpl-build-{Guid.NewGuid():N}.info");
        File.WriteAllLines(path,
        [
            "Branch!STRING:0|Active!DEC:1|Build Key!HEX:16|CDN Path!STRING:0|Tags!STRING:0",
            "eu|1|5bc8dcc1fade3a320c12936586b7c0ed|tpr/sc2|Windows x86_64"
        ]);

        Assert.Equal("sc2", DiskGameScanner.BattleNetProduct(path));
    }

    [Theory]
    // Пакет платформы забирает только СВОИ игры. Первый живой прогон показал, зачем:
    // StarCraft II уехал в манифест пакета Ubisoft Connect, и на клубной машине такой
    // пакет импортировал бы ветки Blizzard — а проверка справедливо назвала бы их чужими.
    [InlineData("Ubisoft Connect", "Ubisoft Connect", true)]
    [InlineData("BattleNet", "Battle.net", true)]
    [InlineData("Ubisoft Connect", "Battle.net", false)]
    [InlineData("Epic", "EA App", false)]
    public void Game_belongs_only_to_its_own_package(string packageName, string platform, bool expected)
    {
        var profile = new AppProfile { Name = packageName, PortableRoot = @"D:\Programs\Pack" };
        var game = new DiscoveredGame(platform, "Игра", @"D:\Games\Игра", null, "тест", []);

        Assert.Equal(expected, GameRegistrar.BelongsToPackage(profile, game));
    }

    [Theory]
    // Платформы пишут путь кто во что горазд: Ubisoft — с прямыми слешами и завершающим,
    // EA — с обратным слешем на конце. Сравнение «как строки» объявляло бы уже правильную
    // запись расходящейся и переписывало её на каждом прогоне.
    [InlineData(@"D:/Games/Assassin's Creed Syndicate/", @"D:\Games\Assassin's Creed Syndicate", true)]
    [InlineData(@"D:\Games\Apex\", @"D:\Games\Apex", true)]
    [InlineData(@"D:\Games\Apex", @"D:\Games\ApexLegends", false)]
    public void Registry_paths_compare_as_paths(string left, string right, bool same)
    {
        Assert.Equal(same, GameRegistrar.SamePath(left, right));
    }

    [Fact]
    public void Reg_content_escapes_backslashes()
    {
        // Без экранирования путь «D:\Games\X» при импорте превращается в «D:GamesX»,
        // и лаунчер ищет игру в несуществующей папке.
        var game = new DiscoveredGame("Ubisoft Connect", "Игра", @"D:\Games\Игра", "1875", "тест",
        [
            new RegistryValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Test", "InstallDir", @"D:\Games\Игра")
        ]);

        var content = GameRegistrar.BuildRegContent(game);

        Assert.Contains(@"""InstallDir""=""D:\\Games\\Игра""", content);
        Assert.StartsWith("Windows Registry Editor Version 5.00", content);
    }

    private static string WriteTemp(byte[] bytes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cpl-state-{Guid.NewGuid():N}.state");
        File.WriteAllBytes(path, bytes);
        return path;
    }
}
