using System.Text.RegularExpressions;
using System.Windows;
using ClubPortableLinker.Wpf;

namespace ClubPortableLinker.Tests;

// Оболочка окна: место между запусками, одна операция за раз, справка без мёртвых ссылок.
public class ShellTests
{
    private static readonly Rect Screen = new(0, 0, 1920, 1080);

    private static LinkerSettings Place(int x, int y, int w, int h) => new() { WindowX = x, WindowY = y, WindowWidth = w, WindowHeight = h };

    [Fact]
    public void SavedPlace_IsUsed_WhenVisible()
    {
        Assert.Equal(new Rect(100, 50, 1300, 800), WindowPlace.Fit(Place(100, 50, 1300, 800), Screen, 1080, 700));
    }

    [Theory]
    [InlineData(2500, 100)]   // второй монитор отключили
    [InlineData(100, -400)]   // заголовок выше экрана — окно не ухватить
    [InlineData(100, 1075)]
    public void SavedPlace_IsDropped_WhenTitleIsOffScreen(int x, int y)
    {
        Assert.Null(WindowPlace.Fit(Place(x, y, 1300, 800), Screen, 1080, 700));
    }

    [Fact]
    public void SavedPlace_IsClampedToScreenAndMinimum()
    {
        var place = WindowPlace.Fit(Place(0, 0, 3840, 100), Screen, 1080, 700)!.Value;
        Assert.Equal(1920, place.Width);
        Assert.Equal(700, place.Height);
        Assert.Null(WindowPlace.Fit(new LinkerSettings { WindowWidth = 0, WindowHeight = 0 }, Screen, 1080, 700));
    }

    [Fact]
    public void BuiltPackage_IsRememberedForLibrary()
    {
        var settings = new LinkerSettings();
        settings.CatalogRoots.Add(@"Z:\Club");
        Assert.False(settings.RememberPackage(@"Z:\Club\Steam\"));
        var file = LinkerSettings.SettingsPath;
        var before = File.Exists(file) ? File.ReadAllBytes(file) : null;
        try
        {
            Assert.True(settings.RememberPackage(@"Z:\Other\Epic"));
            Assert.True(settings.RememberPackage(@"Z:\Steam"));   // в корне диска — сам пакет, не весь диск
        }
        finally
        {
            if (before is null) File.Delete(file); else File.WriteAllBytes(file, before);
        }

        Assert.Equal([@"Z:\Club", @"Z:\Other", @"Z:\Steam"], settings.CatalogRoots);
    }

    [Fact]
    public void TelegramWrittenByHand_SurvivesSaveFromOpenWindow()
    {
        var file = LinkerSettings.SettingsPath;
        var before = File.Exists(file) ? File.ReadAllBytes(file) : null;
        try
        {
            File.WriteAllText(file, """{"ReportTelegramToken":"test","ReportTelegramChatId":"42"}""");
            new LinkerSettings { WindowWidth = 1200 }.Save();   // окно открыли до правки файла
            var saved = LinkerSettings.Load();
            Assert.Equal(("test", "42", 1200), (saved.ReportTelegramToken, saved.ReportTelegramChatId, saved.WindowWidth));
        }
        finally
        {
            if (before is null) File.Delete(file); else File.WriteAllBytes(file, before);
        }
    }

    [Fact]
    public void ClosingPromptWithCross_IsCancelWhenThereIsOne()
    {
        PromptAction[] busy = [new("close", "Закрыть их", true), new("cancel", "Отмена")];
        Assert.Equal("cancel", new WizardPrompt("", PromptKind.BusyFolders, "", "", busy).DismissAction);
        Assert.Equal("next", new WizardPrompt("", PromptKind.Login, "", "", [new("next", "Готово", true)]).DismissAction);
    }

    [Fact]
    public void Journal_OkLineAboutRefusals_IsNotError()
    {
        Assert.Equal(JournalKind.Success, Journal.Classify("мастер:   [OK] Run.bat не сообщал об отказах — журнал не пополнялся"));
        Assert.Equal(JournalKind.Error, Journal.Classify("  [FAIL] Run.bat отработал"));
        Assert.Equal(JournalKind.Error, Journal.Classify("Отказано в доступе"));
    }

    [Theory]
    [InlineData(System.Windows.Input.Key.D1, "library")]
    [InlineData(System.Windows.Input.Key.D3, "apply")]
    [InlineData(System.Windows.Input.Key.NumPad7, "journal")]
    [InlineData(System.Windows.Input.Key.J, "journal")]
    [InlineData(System.Windows.Input.Key.F, "search")]
    [InlineData(System.Windows.Input.Key.D8, null)]
    [InlineData(System.Windows.Input.Key.C, null)]
    public void Shortcuts_LeadToSections(System.Windows.Input.Key key, string? target)
    {
        Assert.Equal(target, MainWindow.Shortcut(key));
    }

    [Fact]
    public void OperationGate_LetsOnlyOneIn()
    {
        Assert.True(OperationGate.TryEnter("первая"));
        try
        {
            Assert.False(OperationGate.TryEnter("вторая"));
            Assert.Equal("первая", OperationGate.What);
        }
        finally
        {
            OperationGate.Leave();
        }

        Assert.False(OperationGate.Busy);
    }

    [Fact]
    public void Guide_EveryErrorHelpLinkLeadsToSection()
    {
        var guide = GuideText.Guide();
        foreach (var entry in ErrorHelp.All)
        {
            Assert.Contains(guide.Split('\n'), line => line.StartsWith(entry.GuideSection, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Guide_SectionsGoInOrder_AndOldWindowIsGone()
    {
        var full = GuideText.Full();
        // Заголовок раздела — строка «N. …», под которой линейка из дефисов.
        var numbers = Regex.Matches(full, @"^(\d+)\. [^\r\n]+\r?\n-{5,}", RegexOptions.Multiline).Select(m => int.Parse(m.Groups[1].Value)).ToList();
        Assert.True(numbers.Count > 10);
        Assert.Equal(Enumerable.Range(0, numbers.Count), numbers);
        foreach (var gone in new[] { "--classic", "старое окно", "«Библиотека»", "Способ A", "Способ B", "жёлтой полосе" })
        {
            Assert.DoesNotContain(gone, full);
        }
    }
}
