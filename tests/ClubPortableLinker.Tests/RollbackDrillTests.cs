using System.Text;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Репетиция отката образа C: намеренно СНОСИТ ссылки и ветки реестра на живой машине.
// Цена ошибки здесь выше, чем у любой другой команды: неверно выбранная ветка — это не
// «репетиция не удалась», а сломанная Windows или чужая программа. Поэтому проверяем
// ровно две вещи: что именно попадает под снос и как читается .reg, по которому потом
// сверяется результат самолечения.
public class RollbackDrillTests
{
    [Theory]
    // Кусты и корни целиком — снос такого на рабочей машине необратим.
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SAM\SAM")]
    [InlineData(@"HKEY_CURRENT_USER\Software")]
    // Ветки Windows и её оболочки. Живой случай: в пакете EA лежал Classes\DesktopBackground —
    // меню правой кнопки Рабочего стола.
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion")]
    [InlineData(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKEY_CLASSES_ROOT\DesktopBackground\Shell")]
    [InlineData(@"HKEY_CLASSES_ROOT\Directory\Background")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows")]
    // 32-битное зеркало. Поймано живым прогоном на Ubisoft: WOW6432Node посреди пути
    // разрывал совпадение с префиксом, и системная ветка попадала в список на снос —
    // причём только у 32-битных лаунчеров, то есть почти у всех клубных.
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Policies\Microsoft\Windows")]
    // Сама ветка Uninstall целиком — это список ВСЕХ установленных программ Windows.
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")]
    public void System_keys_are_never_deleted(string key)
    {
        Assert.True(RollbackDrill.IsSystemKey(key), $"ветку {key} репетиция удалять НЕ должна");
    }

    [Theory]
    // Ровно те ветки, ради которых всё и затевалось: платформа помнит установленные игры
    // в реестре, а на клиенте реестр откатывается вместе с образом C:.
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\46")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Blizzard Entertainment\Battle.net")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Blizzard Entertainment\StarCraft II")]
    [InlineData(@"HKEY_CURRENT_USER\Software\Epic Games\Unreal Engine")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Electronic Arts\EA Desktop")]
    // Запись «программа установлена» живёт внутри Microsoft, но принадлежит пакету: без
    // неё лаунчер на клиенте считает себя неустановленным. Ровно эти две ветки Uplay
    // нашлись в живом пакете Ubisoft.
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Uplay")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Uplay Install 1875")]
    public void Package_keys_are_deletable(string key)
    {
        Assert.False(RollbackDrill.IsSystemKey(key), $"ветку {key} репетиция обязана уметь снести");
    }

    [Fact]
    public void Root_keys_only_subkeys_are_dropped()
    {
        // reg export пишет ветку рекурсивно: и корень, и все подключи. Удалять надо только
        // корень — иначе команда сначала снесёт его вместе с потомками, а потом будет
        // безуспешно удалять уже несуществующие подключи и врать в отчёте.
        var roots = RollbackDrill.RootKeysOf(
        [
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher\Installs",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher\Installs\46",
            @"HKEY_CURRENT_USER\Software\Epic Games"
        ]);

        Assert.Equal(2, roots.Count);
        Assert.Contains(@"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher", roots);
        Assert.Contains(@"HKEY_CURRENT_USER\Software\Epic Games", roots);
    }

    [Fact]
    public void Sibling_keys_with_common_prefix_stay_separate()
    {
        // «Launcher» и «Launcher2» — соседи, а не родитель с потомком. Сравнение по
        // подстроке без разделителя схлопнуло бы их в один корень и оставило вторую
        // ветку неудалённой — репетиция отчиталась бы об успехе, ничего не проверив.
        var roots = RollbackDrill.RootKeysOf(
        [
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher2"
        ]);

        Assert.Equal(2, roots.Count);
    }

    [Fact]
    public void Reg_file_is_parsed_with_values()
    {
        var file = WriteTempReg(
            """
            Windows Registry Editor Version 5.00

            [HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher\Installs\46]
            "InstallDir"="D:\\Games\\Assassin's Creed Syndicate/"
            "LangId"=dword:00000001

            [HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher]
            @="C:\\Program Files (x86)\\Ubisoft"
            """);

        var parsed = RollbackDrill.ParseReg(file);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("\"D:\\\\Games\\\\Assassin's Creed Syndicate/\"",
            parsed[@"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher\Installs\46"]["InstallDir"]);
        Assert.Equal("dword:00000001",
            parsed[@"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher\Installs\46"]["LangId"]);
        // Значение по умолчанию пишется как @ — без него ветка лаунчера выглядела бы пустой.
        Assert.True(parsed[@"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher"].ContainsKey("@"));
    }

    [Fact]
    public void Multiline_hex_value_is_glued()
    {
        // Двоичные значения reg export переносит через «\» в конце строки. Без склейки
        // хвост читался бы как отдельная строка без «=», значение терялось — и сверка
        // после самолечения молча пропускала бы именно те ключи, где лежат бинарные данные.
        var file = WriteTempReg(
            """
            Windows Registry Editor Version 5.00

            [HKEY_CURRENT_USER\Software\TestPack]
            "Blob"=hex:01,02,03,\
              04,05,06
            "After"="tail"
            """);

        var parsed = RollbackDrill.ParseReg(file);
        var values = parsed[@"HKEY_CURRENT_USER\Software\TestPack"];

        Assert.Equal("hex:01,02,03,04,05,06", values["Blob"]);
        // Значение ПОСЛЕ многострочного не должно потеряться — на этом ломался буфер склейки.
        Assert.Equal("\"tail\"", values["After"]);
    }

    [Fact]
    public void Multiline_string_value_keeps_all_lines()
    {
        // REG_SZ с переводами строк внутри «reg export» пишет БУКВАЛЬНО: значение занимает
        // несколько строк файла. Живой случай этапа 6 — описание Battle.net на три абзаца
        // в ветке Capabilities. Построчный разбор обрывал значение на первой строке, и
        // сверка после самолечения объявляла провал («нет значения ApplicationDescription»)
        // на совершенно здоровой ветке, которую Run.bat восстановил правильно.
        var file = WriteTempReg(
            "Windows Registry Editor Version 5.00\r\n" +
            "\r\n" +
            "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Blizzard Entertainment\\Battle.net\\Capabilities]\r\n" +
            "\"ApplicationDescription\"=\"Battle.net — это новый этап.\r\n" +
            "\r\n" +
            "Мы собрали воедино все программы запуска.\r\n" +
            "\r\n" +
            "Поддерживать связь с друзьями — просто как никогда!\"\r\n" +
            "\"ApplicationName\"=\"Battle.net\"\r\n");

        var values = RollbackDrill.ParseReg(file)[@"HKEY_LOCAL_MACHINE\SOFTWARE\Blizzard Entertainment\Battle.net\Capabilities"];

        Assert.Contains("Поддерживать связь", values["ApplicationDescription"]);
        // Значение ПОСЛЕ многострочного обязано разобраться как отдельное, а не утонуть в нём.
        Assert.Equal("\"Battle.net\"", values["ApplicationName"]);
    }

    [Fact]
    public void Escaped_quote_does_not_open_multiline()
    {
        // Путь в кавычках внутри значения — обычное дело для ApplicationIcon. Если считать
        // экранированную кавычку открывающей, парсер съест всю оставшуюся ветку как одно
        // значение и потеряет остальные.
        var file = WriteTempReg(
            """
            Windows Registry Editor Version 5.00

            [HKEY_LOCAL_MACHINE\SOFTWARE\TestPack]
            "ApplicationIcon"="\"C:\\Program Files\\Battle.net\\Battle.net.exe\",0"
            "ApplicationName"="Battle.net"
            """);

        var values = RollbackDrill.ParseReg(file)[@"HKEY_LOCAL_MACHINE\SOFTWARE\TestPack"];

        Assert.Equal(2, values.Count);
        Assert.Equal("\"Battle.net\"", values["ApplicationName"]);
    }

    [Fact]
    public void Hex_and_text_forms_of_same_value_are_equal()
    {
        // Пакет хранит многострочное значение как hex(1) (иначе «reg import» вернёт пустоту),
        // а свежий экспорт той же ветки пишет его текстом. Сырое сравнение объявляло провал
        // на ветке, которую Run.bat восстановил ПРАВИЛЬНО.
        var text = "Battle.net — это новый этап.\r\n\r\nМы собрали воедино всё.";
        var hex = "hex(1):" + RegistryExportFix.ToHexBytes(text);
        var quoted = "\"" + text + "\"";

        Assert.Equal(RollbackDrill.CanonicalValue(hex), RollbackDrill.CanonicalValue(quoted));
    }

    [Fact]
    public void Escaped_path_value_canonicalizes_to_real_path()
    {
        // В .reg путь экранирован двойными слешами, в реестре он одинарный.
        Assert.Equal(
            @"D:\Games\Assassin's Creed",
            RollbackDrill.CanonicalValue("\"D:\\\\Games\\\\Assassin's Creed\""));
    }

    [Fact]
    public void Dword_value_is_left_as_is()
    {
        // Числовые и двоичные типы сравниваются как есть — переводить их не во что.
        Assert.Equal("dword:00000001", RollbackDrill.CanonicalValue("dword:00000001"));
    }

    private static string WriteTempReg(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cpl-drill-{Guid.NewGuid():N}.reg");
        // reg.exe экспортирует в UTF-16 LE с BOM — читаем ровно такой файл, а не UTF-8.
        File.WriteAllText(path, content, new UnicodeEncoding(false, true));
        return path;
    }
}
