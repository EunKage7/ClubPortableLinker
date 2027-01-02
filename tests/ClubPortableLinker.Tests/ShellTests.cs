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
    public void Broken_settings_file_is_not_lost()
    {
        var file = LinkerSettings.SettingsPath;
        var before = File.Exists(file) ? File.ReadAllBytes(file) : null;
        try
        {
            const string typo = """{"ReportTelegramToken":"test" "CatalogRoots":[]}""";
            File.WriteAllText(file, typo);
            LinkerSettings.MarkChecked(Path.GetTempPath(), new PackageVerificationReport("", null, "", true, []));
            Assert.Equal(typo, File.ReadAllText(file));
            File.Delete(file + ".bad");
            new LinkerSettings().Save();
            Assert.Equal(typo, File.ReadAllText(file + ".bad"));
        }
        finally
        {
            File.Delete(file + ".bad");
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

    [Theory]
    [InlineData("почин", "Починить: Epic|Починить сломанные")]          // исправный Steam не предлагаем
    [InlineData("gjxby", "Починить: Epic|Починить сломанные")]          // забыл переключить раскладку
    [InlineData("почин steam", "Починить: Steam")]
    [InlineData("steam zip", "Запаковать в ZIP: Steam")]
    [InlineData("epic", "Epic|Починить: Epic")]
    [InlineData("ничего такого", "")]
    public void CommandLine_FindsPackageAndAction(string query, string expected)
    {
        void None() { }
        CommandEntry[] all =
        [
            new("Epic", "", "", None, "Epic", 1), new("Починить: Epic", "", "починка", None, "Epic", 2),
            new("Steam", "", "", None, "Steam", 1), new("Починить: Steam", "", "починка", None, "Steam", 0, Quiet: true),
            new("Запаковать в ZIP: Steam", "", "архив", None, "Steam"), new("Починить сломанные", "", "", None, null, 1)
        ];
        Assert.Equal(expected, string.Join("|", CommandSearch.Find(all, query).Select(e => e.Title)));
    }

    [Theory]
    [InlineData("", PackageState.Ok, "none")]
    [InlineData("warning:link_orphan", PackageState.Ok, "heal")]
    [InlineData("warning:package_acl_weak", PackageState.Ok, "heal")]            // Epic открыл папку служб, а кнопка писала «пакет исправен»
    [InlineData("warning:rights_missing warning:batch_outdated", PackageState.Ok, "heal")]
    [InlineData("warning:package_kept_open", PackageState.Ok, "none")]          // открыл сам человек
    [InlineData("warning:batch_outdated", PackageState.Ok, "batches")]
    [InlineData("pending:link_not_applied warning:batch_outdated", PackageState.NotApplied, "links")]   // после отката
    [InlineData("pending:package_empty pending:link_not_applied", PackageState.NotApplied, "manual")]        // подключать нечего
    [InlineData("pending:link_not_moved pending:package_returned", PackageState.NotApplied, "returned")]    // вернули на C: сами, обратно не зовём
    [InlineData("pending:package_superseded", PackageState.NotApplied, "manual")]                       // рабочий пакет в другом месте
    [InlineData("error:link_target_mismatch", PackageState.Broken, "links")]
    [InlineData("error:integrity_mismatch error:link_target_mismatch", PackageState.Broken, "reseal")]
    [InlineData("error:integrity_mismatch error:registry_forbidden_key", PackageState.Broken, "manual")] // подмену не узакониваем
    [InlineData("error:link_target_mismatch error:link_foreign_program", PackageState.Broken, "heal")]   // чужое линкер уберёт сам
    [InlineData("error:launcher_missing", PackageState.Broken, "heal")]
    [InlineData("error:launcher_missing error:link_data_lost", PackageState.Broken, "manual")]
    [InlineData("error:link_target_missing", PackageState.Broken, "manual")]                            // ссылкой данные не вернуть
    public void Repair_PicksOneFittingFix(string found, PackageState state, string expected)
    {
        var issues = found.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(f => f.Split(':')).Select(f => new PackageVerificationIssue(f[0], f[1], "")).ToList();
        Assert.Equal(expected, PackageCard.RepairFor(issues, state));
    }

    [Fact]
    public void Cable_TellsHealthyFromCut()
    {
        var root = Directory.CreateTempSubdirectory("cable").FullName;
        try
        {
            string At(string name) => Path.Combine(root, name);
            static void Junction(string link, string target) =>
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true })!.WaitForExit();
            foreach (var d in new[] { "data", "other", "plain" }) Directory.CreateDirectory(At(d));
            Junction(At("good"), At("data"));
            Junction(At("astray"), At("other"));
            Directory.CreateDirectory(At("gone"));
            Junction(At("dangling"), At("gone"));
            Directory.Delete(At("gone"));

            Assert.Equal(CableState.Ok, Cable.Inspect(At("good"), At("data")).State);
            Assert.Equal("ведёт не туда", Cable.Inspect(At("astray"), At("data")).Label);
            Assert.Equal("данных нет", Cable.Inspect(At("dangling"), At("gone")).Label);
            Assert.Equal(CableState.Warn, Cable.Inspect(At("plain"), At("data")).State);
            var absent = Cable.Inspect(At("absent"), At("data"));
            Assert.Equal(CableState.Cut, absent.Settle(applied: true).State);
            Assert.Equal(CableState.Idle, absent.Settle(applied: false).State);
        }
        finally
        {
            foreach (var link in new[] { "good", "astray", "dangling" }) Directory.Delete(Path.Combine(root, link));
            Directory.Delete(root, true);
        }
    }

    // Клавиатура командной строки целиком: набрал, стрелка вниз, Enter — запустилась вторая строка.
    [Fact]
    public void CommandBar_ArrowsEnterEscape()
    {
        Exception? failure = null;
        var ran = "";
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App();
                app.InitializeComponent();
                CommandEntry[] all = [new("Починить: Epic", "", "", () => ran += "epic"), new("Починить: Steam", "", "", () => ran += "steam")];
                var bar = new CommandBar(() => all);
                using var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("bar")) { RootVisual = bar };
                void Press(System.Windows.Input.Key key) => bar.Box.RaiseEvent(
                    new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });

                bar.SetText("почин");
                Press(System.Windows.Input.Key.Down);
                Press(System.Windows.Input.Key.Enter);
                Assert.Equal("steam", ran);
                Assert.Equal("", bar.Box.Text);

                bar.SetText("почин");
                Press(System.Windows.Input.Key.Escape);
                Press(System.Windows.Input.Key.Enter);
                Assert.Equal("steam", ran);
                Assert.Equal(System.Windows.Visibility.Collapsed, bar.Results.Visibility);
            }
            catch (Exception ex) { failure = ex; }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Exception(failure.ToString());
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
    [InlineData(System.Windows.Input.Key.K, "command")]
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
    public void OperationGate_CarriesStepAndCancelNote_OnlyWhileBusy()
    {
        var stepped = 0;
        void Count() => stepped++;
        OperationGate.Stepped += Count;
        try
        {
            OperationGate.Report("мимо");   // никто не работает — показывать нечего
            Assert.Null(OperationGate.Step);
            Assert.True(OperationGate.TryEnter("обход", () => { }, "Доделает пакет."));
            Assert.Equal("Доделает пакет.", OperationGate.CancelNote);
            OperationGate.Report("Пакет 2 из 5: Epic");
            Assert.Equal("Пакет 2 из 5: Epic", OperationGate.Step);
        }
        finally
        {
            OperationGate.Leave();
            OperationGate.Stepped -= Count;
        }

        Assert.Null(OperationGate.Step);
        Assert.Null(OperationGate.Cancel);
        Assert.Equal(1, stepped);
    }

    // Проверка неприменённого пакета ничего не меняла: он вечно оставался «Нужна проверка».
    [Fact]
    public void CheckedButNotApplied_IsNotCalledUnchecked()
    {
        var item = new PackageItem(@"D:\Programs\DaVinci");
        Assert.Equal("Нужна проверка", item.StatusLabel);
        item.NotReady = Library.NotReady("не подключён")!.Value.Label;
        Assert.Equal("Не подключён", item.StatusLabel);
        item.Status = TileStatus.Broken;
        Assert.NotEqual("Не подключён", item.StatusLabel);
    }

    // DaVinci: сборку не закончили, а окно советовало «запусти Run.bat, он подключится сам».
    [Theory]
    [InlineData("link_not_applied", "Не подключён", true)]
    [InlineData("package_empty", "Пустой", false)]
    [InlineData("package_superseded", "Заготовка", false)]
    public void OnlyWholePackage_IsToldToRunBat(string code, string label, bool runBat)
    {
        var report = new PackageVerificationReport("p", null, "p", true, [new("pending", code, "")]);
        var (shown, explain) = Library.NotReady(report.StateText)!.Value;
        Assert.Equal(label, shown);
        Assert.Equal(runBat, explain.Contains("Run.bat"));
    }

    [Fact]
    public void Recheck_ReplacesOnlyTouchedPackages()
    {
        static PackageServiceResult R(string path, PackageState state) => new(path, path, state, 0, 0, 0, [], [], []);
        PackageServiceResult[] before = [R(@"D:\A", PackageState.Broken), R(@"D:\B", PackageState.Broken), R(@"D:\Stub", PackageState.NotApplied)];
        var after = MaintenanceView.MergeResults(before, [@"d:\a\", @"D:\Stub"], [R(@"D:\A", PackageState.Ok)]);
        Assert.Equal([(@"D:\A", PackageState.Ok), (@"D:\B", PackageState.Broken)], after.Select(r => (r.PackagePath, r.State)));
    }

    [Theory]
    [InlineData("Это план. Добавьте --apply, чтобы реально вернуть данные на исходные пути.", "Это план, ничего не изменено.")]
    [InlineData("  Это ПЛАН, добавьте --apply.", "  Это план, ничего не изменено.")]
    [InlineData("Будет переложено папок: 2. Чтобы выполнить — повторите с --apply.", "Будет переложено папок: 2. Это план, ничего не изменено.")]
    [InlineData("  режим: только показать (добавьте --apply)", "  режим: только показать")]
    [InlineData("Закройте программу и запустите Run.bat (или --apply-package): он заберёт новую версию.", "Закройте программу и запустите Run.bat: он заберёт новую версию.")]
    [InlineData("Убрать регистрацию: --sync-games --prune", "Убрать регистрацию: «Обслуживание» → «Навести порядок в играх»")]
    [InlineData("«Обслуживание» → «Исправить» или --clean-package --apply.", "«Обслуживание» → «Исправить».")]
    [InlineData("Продолжить с того же места: --port --resume (или «Продолжить прерванное» в окне).", "Продолжить с того же места: «Продолжить прерванное».")]
    [InlineData("Закрой эти программы вручную, потом --resume.", "Закрой эти программы вручную, нажми «Продолжить прерванное».")]
    [InlineData("Верни всё как было. Команда: ClubPortableLinker.exe --restore-package --package \"D:\\A\" --apply", "Верни всё как было. Вернуть: открой пакет → «Все действия» → «Вернуть на C:».")]
    [InlineData("Проверьте -- и всё", "Проверьте -- и всё")]
    public void EngineHints_SpeakWindowLanguage(string engine, string window) => Assert.Equal(window, PlainText.Of(engine));

    // Окно читает не разработчик: ни служебных слов, ни того, для кого линкер задумывался.
    [Fact]
    public void WindowTexts_HaveNoJargon()
    {
        static string Here([System.Runtime.CompilerServices.CallerFilePath] string here = "") => here;
        var folder = Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "ClubPortableLinker.Wpf");
        var bad = new Regex("клуб|бездиск|юзер|game-disk|манифест|Проверить сервер", RegexOptions.IgnoreCase);
        var found = Directory.GetFiles(folder, "*.cs").SelectMany(file => File.ReadLines(file)
            .Where(line => !line.TrimStart().StartsWith("//"))
            .SelectMany(line => Regex.Matches(line, "\"(?:[^\"\\\\]|\\\\.)*\"").Select(m => m.Value))
            .Where(text => bad.IsMatch(text)).Select(text => Path.GetFileName(file) + ": " + text)).ToList();
        Assert.Empty(found);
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
