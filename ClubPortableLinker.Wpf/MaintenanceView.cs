namespace ClubPortableLinker.Wpf;

using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shapes = System.Windows.Shapes;

// «Обслуживание» — то же, что команда --serve:
//   • «Проверить сервер»: висячие ссылки на путях Windows, конфликты путей между пакетами,
//     проход по всем пакетам (реестр новых игр, Run.bat), находки проверки пакета;
//   • вердикт одной фразой + три счётчика (ссылки / чужие записи / пути запускателей) с
//     разбором и починкой по клику;
//   • таблица пакетов: открыть папку и одна кнопка «исправить» под самую тяжёлую находку
//     (убрать заготовку, чужие записи, закрыть от записи, путь запуска, игры, принять
//     обновление лаунчера, переложить в Data, применить заново);
//   • автоподхват новых игр, автоподключение при загрузке, отчёт, разведка программы,
//     импорт из PortableApps.
// Тяжёлое — в фоне; одна операция за раз; после любой починки проверка идёт заново, чтобы
// на экране не висел устаревший счётчик.
public sealed class MaintenanceView : UserControl
{
    private readonly LinkerSettings _settings;
    private readonly Button _run = new() { Content = "Проверить сервер" };
    private readonly Border _verdict = new();
    private readonly Border _verdictLed = new() { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 6, 14, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _verdictTitle = new() { FontSize = 19, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _verdictText = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _busyText = new() { Foreground = (Brush)Application.Current.FindResource("Violet"), Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
    private readonly (TextBlock Number, TextBlock Note, Button Card)[] _counters = new (TextBlock, TextBlock, Button)[3];
    private readonly StackPanel _rows = new();
    private readonly TextBlock _rowsEmpty = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 0, 0) };
    private readonly Grid _overlay = new() { Visibility = Visibility.Collapsed };
    private readonly ContentControl _overlayCard = new();
    private readonly List<Button> _actions = [];
    private Switch _capture = null!;
    private Switch _clientUp = null!;
    private Switch _harden = null!;
    private Switch _watch = null!;
    private TextBlock _watchText = null!;
    private readonly StackPanel _notes = new() { Margin = new Thickness(0, 0, 0, 18) };
    private TextBlock _clientUpText = null!;
    private Snapshot? _last;
    private string? _lastReportText;
    private string? _lastReportFile;
    private bool _busy;

    public event Action<string>? Logged;

    // Пакеты на диске поменялись (применили, переложили, убрали заготовку) — библиотеке пересканировать.
    public event Action? PackagesChanged;

    public event Action? JournalRequested;

    public MaintenanceView(LinkerSettings settings)
    {
        _settings = settings;
        var page = new StackPanel { Margin = new Thickness(28, 24, 28, 28) };

        // Шапка: заголовок и главная кнопка.
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        _run.Style = Res<Style>("Primary");
        _run.Padding = new Thickness(22, 11, 22, 11);
        _run.VerticalAlignment = VerticalAlignment.Top;
        _run.ToolTip = "Обойти все пакеты: висячие ссылки, конфликты путей, проверка каждого пакета, реестр новых игр, пересборка Run.bat. То же, что --serve.";
        _run.Click += (_, _) => RunMaintenance();
        _actions.Add(_run);
        DockPanel.SetDock(_run, Dock.Right);
        head.Children.Add(_run);
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = "Обслуживание", Style = Res<Style>("H1") });
        titles.Children.Add(new TextBlock
        {
            Text = "Линкер обходит пакеты, сам чинит то, что можно решить по фактам (новые и удалённые игры, обновления лаунчеров, Run.bat), и говорит, где нужен ты.",
            Style = Res<Style>("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 24, 0), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left
        });
        head.Children.Add(titles);
        page.Children.Add(head);

        // Вердикт.
        _verdict.CornerRadius = new CornerRadius(16);
        _verdict.BorderThickness = new Thickness(1);
        _verdict.Padding = new Thickness(22, 18, 22, 18);
        _verdict.Margin = new Thickness(0, 0, 0, 14);
        _verdictText.Style = Res<Style>("MutedText");
        _verdictText.FontSize = 14;
        var verdictBody = new StackPanel { Children = { _verdictTitle, _verdictText, _busyText } };
        var verdictRow = new DockPanel();
        DockPanel.SetDock(_verdictLed, Dock.Left);
        verdictRow.Children.Add(_verdictLed);
        verdictRow.Children.Add(verdictBody);
        _verdict.Child = verdictRow;
        page.Children.Add(_verdict);
        page.Children.Add(_notes);

        // Переключатели и инструменты.
        var toggles = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        toggles.ColumnDefinitions.Add(new ColumnDefinition());
        toggles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        toggles.ColumnDefinitions.Add(new ColumnDefinition());
        _capture = new Switch(settings.MaintenanceCaptureGames);
        _capture.Toggled += on =>
        {
            _settings.MaintenanceCaptureGames = on;
            _settings.Save();
            if (_settings.LastSaveError is { } err) Log("⚠ Настройка не сохранилась: " + err);
            Log(on ? "Автоподхват новых игр включён: проверка будет забирать их реестр в пакеты." : "Автоподхват новых игр выключен: проверка только смотрит (как --serve --no-capture).");
        };
        toggles.Children.Add(OptionCard("Автоподхват новых игр",
            "Проверка забирает в пакет реестр игр, поставленных после сборки: на чистом ПК лаунчер увидит их установленными. Выключено — только показывает.",
            _capture, null));
        _clientUp = new Switch(false) { IsEnabled = false };
        _clientUp.Toggled += _ => ToggleClientUp();
        _clientUpText = new TextBlock();
        var clientUpCard = OptionCard("Автоподключение при загрузке",
            "Задача планировщика от SYSTEM при запуске ПК подключает ссылки, реестр и службы всех пакетов — лаунчер с ярлыка игры или по ссылке из браузера находит свои данные без Run.bat.",
            _clientUp, _clientUpText);
        Grid.SetColumn(clientUpCard, 2);
        toggles.Children.Add(clientUpCard);
        for (var i = 0; i < 3; i++) toggles.RowDefinitions.Add(new RowDefinition { Height = i == 1 ? new GridLength(14) : GridLength.Auto });
        _watch = new Switch(false) { IsEnabled = false };
        _watch.Toggled += ToggleWatch;
        _watchText = new TextBlock();
        var watchCard = OptionCard("Следить в фоне",
            "Раз в час линкер сам обходит пакеты, даже если окно закрыто. Работает, пока ты вошёл в Windows.",
            _watch, _watchText);
        Grid.SetRow(watchCard, 2);
        toggles.Children.Add(watchCard);
        _harden = new Switch(settings.MaintenanceHarden == true);
        _harden.Toggled += on =>
        {
            _settings.MaintenanceHarden = on;
            _settings.Save();
            if (_settings.LastSaveError is { } err) Log("⚠ Настройка не сохранилась: " + err);
            Log(on ? "Открытые пакеты линкер будет закрывать от записи сам." : "Права на пакеты линкер менять не будет.");
        };
        var hardenCard = OptionCard("Закрывать пакеты от записи",
            "Юзеры клуба не смогут подменить файлы, которые Run.bat запускает под администратором. Папки, куда программа пишет сама, останутся открытыми. Если программа станет ругаться: правой кнопкой по пакету, «Открыть обратно».",
            _harden, null);
        Grid.SetRow(hardenCard, 2);
        Grid.SetColumn(hardenCard, 2);
        toggles.Children.Add(hardenCard);
        page.Children.Add(toggles);

        var tools = new WrapPanel { Margin = new Thickness(0, 0, 0, 18) };
        tools.Children.Add(Tool("Отчёт", "Короткий итог последней проверки: в Telegram, если в linker.settings.json настроен бот (ReportTelegramToken, ReportTelegramChatId), иначе открою файл отчёта из Logs.", SendReport));
        tools.Children.Add(Tool("Открыть журнал", "Всё, что проверка писала по ходу, с подсказками «что делать».", () => JournalRequested?.Invoke()));
        tools.Children.Add(Tool("Разведать программу", "Выбрать папку незнакомой программы: линкер покажет её папки, реестр, протоколы, службы, где путь к играм и какой нужен режим. То же, что --footprint.", ExploreProgram));
        tools.Children.Add(Tool("Из PortableApps", "Взять папки и ветки программы из launcher.ini PortableApps.com и записать профиль-файл. То же, что --import-paf.", ImportPortableApps));
        page.Children.Add(tools);

        // Три счётчика.
        var counters = new Grid { Margin = new Thickness(0, 0, 0, 22) };
        for (var i = 0; i < 5; i++) counters.ColumnDefinitions.Add(new ColumnDefinition { Width = i % 2 == 1 ? new GridLength(14) : new GridLength(1, GridUnitType.Star) });
        (string Title, string Note, string Tip, Action Show)[] defs =
        [
            ("Ссылки Windows", "висячих ссылок", "Junction на путях Windows, ведущие в никуда. Нажми — покажу список и причину.", ShowDangling),
            ("Чужие программы", "записей в пакетах", "Чужие папки и ветки реестра внутри пакетов. Нажми — покажу и предложу убрать.", ShowForeign),
            ("Пути запускателей", "сломаются после обновления", "Запускатели в версионных папках (patch\\13225). Нажми — покажу и переведу на стабильный путь.", ShowVersioned)
        ];
        for (var i = 0; i < defs.Length; i++)
        {
            var card = CounterCard(defs[i].Title, defs[i].Note, defs[i].Tip, defs[i].Show, out var number, out var note);
            Grid.SetColumn(card, i * 2);
            counters.Children.Add(card);
            _counters[i] = (number, note, card);
        }

        page.Children.Add(counters);

        // Пакеты.
        var listHead = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        listHead.Children.Add(new TextBlock { Text = "Пакеты", FontSize = 17, FontWeight = FontWeights.SemiBold });
        listHead.Children.Add(new TextBlock { Text = "  ·  «Открыть папку» — пакет в Проводнике, кнопка справа чинит главную находку пакета", Style = Res<Style>("MutedText"), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 1), TextTrimming = TextTrimming.CharacterEllipsis });
        page.Children.Add(listHead);
        _rowsEmpty.Style = Res<Style>("MutedText");
        page.Children.Add(_rowsEmpty);
        page.Children.Add(_rows);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = page };

        // Разбор находки — панель поверх раздела (не отдельное окно).
        var backdrop = new Border { Background = new SolidColorBrush(Color.FromArgb(0xB8, 0, 0, 0)) };
        backdrop.MouseLeftButtonDown += (_, _) => CloseOverlay();
        _overlay.Children.Add(backdrop);
        _overlayCard.HorizontalAlignment = HorizontalAlignment.Center;
        _overlayCard.VerticalAlignment = VerticalAlignment.Center;
        _overlayCard.Margin = new Thickness(40);
        _overlay.Children.Add(_overlayCard);

        Content = new Grid { Children = { scroll, _overlay } };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && _overlay.Visibility == Visibility.Visible) { CloseOverlay(); e.Handled = true; } };

        ShowIdle();
        RenderRows();
    }

    // Раздел открыли: обновить состояние задач (их могли поменять из CLI) и итог фонового обхода.
    public void OnShown()
    {
        _ = RefreshClientUpAsync();
        _ = RefreshWatchAsync();
        if (_last is null) ShowIdle();
    }

    private async Task RefreshWatchAsync()
    {
        bool on;
        try { on = await Task.Run(WatchTask.IsInstalled); }
        catch { on = false; }
        _watch.SetSilently(on);
        _watch.IsEnabled = !_busy;
        _watchText.Text = on
            ? WatchSummary.Load() is { } last ? $"Включено. Последний обход: {last.AtUtc.ToLocalTime():dd.MM HH:mm}." : "Включено. Первый обход будет в течение часа."
            : "Выключено: пакеты проверяются только по кнопке.";
    }

    private async void ToggleWatch(bool on)
    {
        if (on && !Ask("Линкер создаст задачу планировщика: раз в час она обходит пакеты с правами администратора и сама чинит то же, что кнопка «Проверить сервер».\n\nВключить?", "Следить в фоне")
            || NeedAdmin(on ? "Включать слежение" : "Выключать слежение"))
        {
            await RefreshWatchAsync();
            return;
        }

        string? refusal = null;
        var ok = await RunBusyAsync(on ? "Включаю слежение…" : "Выключаю слежение…", () => on
            ? WatchTask.Install(line => { refusal = line; Log(line); })
            : WatchTask.Remove(line => { refusal = line; Log(line); }));
        if (!ok && refusal is not null) Tell(refusal);
        await RefreshWatchAsync();
    }

    // Итог словами под вердиктом: что поправлено и где нужен человек.
    private void RenderNotes(WatchSummary? summary)
    {
        _notes.Children.Clear();
        if (summary is null) return;
        (string Title, string Tone, List<string> Lines)[] parts =
            [("Нужен ты", "Amber", summary.NeedsYou), ("Поправил сам", "Green", summary.Fixed), ("Доделаю позже сам", "Violet", summary.Waiting)];
        foreach (var (title, tone, lines) in parts.Where(p => p.Lines.Count > 0))
        {
            var body = new StackPanel();
            body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 15, Foreground = Res<Brush>(tone) });
            foreach (var line in lines)
            {
                body.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap, Foreground = Res<Brush>("Soft"), Margin = new Thickness(0, 6, 0, 0) });
            }

            _notes.Children.Add(new Border
            {
                Background = Res<Brush>("Panel"), BorderBrush = Res<Brush>("LineSoft"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14), Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 0, 0, 8), Child = body
            });
        }
    }

    // ───────────── проверка ─────────────

    private sealed record Finding(string Package, string Path, PackageVerificationIssue Issue);

    private sealed record Snapshot(
        IReadOnlyList<ServerMaintenance.DanglingLink> Dangling,
        int Conflicts,
        IReadOnlyList<PackageServiceResult> Packages,
        IReadOnlyList<Finding> Findings)
    {
        public IEnumerable<Finding> Foreign => Findings.Where(IsForeign);
        public IEnumerable<Finding> Versioned => Findings.Where(f => f.Issue.Code == "launcher_versioned_path");
        public IEnumerable<Finding> Stale => Findings.Where(f => f.Issue.Code is "launcher_updated" or "game_files_missing" or "game_path_wrong_drive");
    }

    private static bool IsForeign(Finding f) => f.Issue.Code is "link_foreign_program" or "registry_foreign_key" or "service_foreign" or "registry_forbidden_key";

    private static bool IsGame(Finding f) => f.Issue.Code is "game_files_missing" or "game_path_wrong_drive";

    // Коды, которые считает вкладка (как --serve): info не в счёт — версионный
    // путь с резолвером в Run.bat проверка помечает info, он уже переживает обновление.
    private static readonly HashSet<string> CountedCodes =
    [
        "link_foreign_program", "registry_foreign_key", "service_foreign", "registry_forbidden_key", "package_acl_weak",
        "launcher_versioned_path", "layout_legacy", "launcher_updated", "game_files_missing", "game_path_wrong_drive"
    ];

    private async void RunMaintenance()
    {
        var roots = PackageCatalog.OperatorRoots(_settings);
        var capture = _capture.IsOn;
        // Один раз спрашиваем про права: дальше линкер помнит ответ и закрывает сам.
        var askHarden = capture && _settings.MaintenanceHarden is null;
        var harden = _settings.MaintenanceHarden;
        var snapshot = await RunBusyAsync("Проверяю сервер: ссылки, конфликты, каждый пакет…", () =>
        {
            Log("⏳ Обслуживание сервера…" + (capture ? "" : " (без захвата реестра новых игр)"));
            var dangling = ServerMaintenance.FindDanglingLinks(Log);
            var packages = PackageCatalog.Find(roots);
            var conflicts = ServerMaintenance.FindPathConflicts(packages, Log);
            var results = ServerMaintenance.Run(packages, capture, Log, new WatchOptions(Harden: harden));
            ClientUp.RefreshIfInstalled(packages, Log);
            var findings = new List<Finding>();
            foreach (var item in results)
            {
                try
                {
                    foreach (var issue in PackageVerifier.Verify(item.PackagePath).Issues)
                    {
                        if (!issue.Severity.Equals("info", StringComparison.OrdinalIgnoreCase) && CountedCodes.Contains(issue.Code))
                        {
                            findings.Add(new Finding(item.ProfileName, item.PackagePath, issue));
                        }
                    }
                }
                catch
                {
                    // недоступный пакет уже посчитан в results как проблемный
                }
            }

            return new Snapshot(dangling, conflicts.Count, results, findings);
        });
        if (snapshot is null) return;
        Apply(snapshot);
        PackagesChanged?.Invoke();

        var open = snapshot.Packages.Count(p => p.WatchNotes.Any(n => n.Code == "package_acl_weak"));
        if (askHarden && open > 0)
        {
            var answer = Ask($"Открыты на запись пакетов: {open}. Любой юзер клуба может подменить файлы, которые Run.bat запускает под администратором.\n\n"
                + "Закрыть их и дальше закрывать самому? Папки, куда программы пишут, останутся открытыми. Если какая-то программа станет ругаться, правой кнопкой по пакету есть «Открыть обратно».", "Закрывать пакеты от записи");
            _settings.MaintenanceHarden = answer;
            _settings.Save();
            _harden.SetSilently(answer);
            if (answer) RunMaintenance();
        }
    }

    private void Apply(Snapshot s)
    {
        _last = s;
        var broken = s.Packages.Count(p => p.State == PackageState.Broken);
        var ok = s.Packages.Count(p => p.State == PackageState.Ok);
        var offline = s.Dangling.Count(d => !d.DriveReady);
        var foreign = s.Foreign.Count();
        var versioned = s.Versioned.Count();
        var stale = s.Stale.Count();

        SetCounter(0, s.Dangling.Count, s.Dangling.Count == 0 ? "Green" : "Rose");
        SetCounter(1, foreign, foreign == 0 ? "Green" : "Rose");
        SetCounter(2, versioned, versioned == 0 ? "Green" : "Amber");

        // Тот же вердикт, что в отчёте и --serve (ShiftReport.Decide), но своими словами:
        // интерфейс говорит о пакетах, а не о людях за ПК.
        var input = new ShiftInput(s.Packages, s.Dangling, s.Conflicts, foreign, versioned, stale);
        var level = ShiftReport.Decide(input).Level;
        _lastReportText = ShiftReport.BuildText(input, DateTime.Now, Environment.MachineName);
        _lastReportFile = ShiftReport.Save(_lastReportText, DateTime.Now);
        string title, detail, tone;
        if (offline > 0)
        {
            (title, tone) = ("Игровой диск не подключён", "Rose");
            detail = $"Ссылок в пустоту: {offline}. Данные целы — подключи диск и проверь снова.";
        }
        else if (broken > 0 || s.Conflicts > 0)
        {
            (title, tone) = ("Есть сломанные пакеты", "Rose");
            detail = $"Пакетов с проблемами: {broken}, конфликтов путей: {s.Conflicts}. Ниже у каждого — кнопка починки, подробности в журнале.";
        }
        else if (level == ShiftLevel.Attention)
        {
            (title, tone) = ("Работает, но есть что починить", "Amber");
            detail = $"Висячих ссылок: {s.Dangling.Count}, чужих записей: {foreign}, гниющих путей запуска: {versioned}, устаревших игр и лаунчеров: {stale}. Нажми на счётчик или кнопку у пакета.";
        }
        else
        {
            (title, tone) = ("Всё в порядке", "Green");
            detail = $"Проверено пакетов: {s.Packages.Count}, исправных: {ok}. Висячих ссылок и конфликтов нет.";
        }

        PaintVerdict(title, detail, tone);
        RenderNotes(WatchSummary.From(s.Packages, DateTime.UtcNow));
        Log((tone == "Rose" ? "✖ " : tone == "Amber" ? "⚠ " : "✔ ") + title + ". " + detail);
        RenderRows();
    }

    private void ShowIdle()
    {
        if (WatchSummary.Load() is { } last)
        {
            PaintVerdict($"Последний фоновый обход: {last.AtUtc.ToLocalTime():dd.MM.yyyy HH:mm}",
                last.NeedsYou.Count > 0 ? "Часть находок ждёт тебя, список ниже. «Проверить сервер» обойдёт пакеты заново."
                : $"Пакетов: {last.Packages}. Делать ничего не нужно.", last.NeedsYou.Count > 0 ? "Amber" : "Green");
            RenderNotes(last);
            return;
        }

        PaintVerdict("Сервер ещё не проверяли",
            "Нажми «Проверить сервер»: один проход проверит все пакеты — ссылки, реестр, игры, Run.bat, — поправит что можно и скажет, где нужен ты.", null);
    }

    private void PaintVerdict(string title, string detail, string? tone)
    {
        _verdictTitle.Text = title;
        _verdictText.Text = detail;
        if (tone is null)
        {
            _verdict.Background = Res<Brush>("Surface2");
            _verdict.BorderBrush = Res<Brush>("Line");
            _verdictLed.Background = Brushes.Transparent;
            _verdictLed.BorderBrush = Res<Brush>("Ash");
            _verdictLed.BorderThickness = new Thickness(1.5);
            return;
        }

        var c = ((SolidColorBrush)Res<Brush>(tone)).Color;
        _verdict.Background = new LinearGradientBrush(Color.FromArgb(0x1C, c.R, c.G, c.B), Color.FromArgb(0x06, c.R, c.G, c.B), 0);
        _verdict.BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, c.R, c.G, c.B));
        _verdictLed.Background = new SolidColorBrush(c);
        _verdictLed.BorderThickness = new Thickness(0);
    }

    private void SetCounter(int i, int value, string tone)
    {
        _counters[i].Number.Text = value.ToString();
        _counters[i].Number.Foreground = Res<Brush>(tone);
    }

    // ───────────── таблица пакетов ─────────────

    private enum Fix { None, RetireStub, CleanForeign, Harden, RefreshLaunchers, TidyGames, AcceptLauncher, Relayout, Apply }

    private IReadOnlyList<Finding> FindingsFor(PackageServiceResult item, Func<Finding, bool> filter) =>
        _last?.Findings.Where(f => string.Equals(f.Path, item.PackagePath, StringComparison.OrdinalIgnoreCase) && filter(f)).ToList() ?? [];

    private static bool IsEmptyPackage(PackageServiceResult item) => item.Problems.Any(p => p.StartsWith("package_empty", StringComparison.Ordinal));

    private static bool IsSuperseded(PackageServiceResult item) => item.Problems.Any(p => p.StartsWith("package_superseded", StringComparison.Ordinal));

    // Порядок важен: сначала то, что повторное применение НЕ лечит (чужая ветка
    // после «применить заново» снова импортируется Run.bat'ом, протухший путь тоже останется).
    private Fix FixFor(PackageServiceResult item)
    {
        if (IsSuperseded(item)) return Fix.RetireStub;
        if (IsEmptyPackage(item)) return Fix.None;
        if (FindingsFor(item, IsForeign).Count > 0) return Fix.CleanForeign;
        if (FindingsFor(item, f => f.Issue.Code == "package_acl_weak").Count > 0) return Fix.Harden;
        if (FindingsFor(item, f => f.Issue.Code == "launcher_versioned_path").Count > 0) return Fix.RefreshLaunchers;
        if (FindingsFor(item, IsGame).Count > 0) return Fix.TidyGames;
        if (FindingsFor(item, f => f.Issue.Code == "launcher_updated").Count > 0) return Fix.AcceptLauncher;
        if (FindingsFor(item, f => f.Issue.Code == "layout_legacy").Count > 0) return Fix.Relayout;
        return item.State == PackageState.Ok ? Fix.None : Fix.Apply;
    }

    private static string FixLabel(PackageServiceResult item, Fix fix) => fix switch
    {
        Fix.RetireStub => "Убрать заготовку",
        Fix.CleanForeign => "Убрать чужие записи",
        Fix.Harden => "Закрыть от записи",
        Fix.RefreshLaunchers => "Починить путь запуска",
        Fix.TidyGames => "Навести порядок в играх",
        Fix.AcceptLauncher => "Принять обновление лаунчера",
        Fix.Relayout => "Переложить в Data",
        Fix.Apply when item.State == PackageState.NotApplied => "Применить на этом ПК",
        Fix.Apply => "Починить (применить заново)",
        _ => ""
    };

    private static string FixTip(Fix fix) => fix switch
    {
        Fix.RetireStub => "Пустая заготовка: её пути уже ведут в рабочий пакет. Папка уйдёт в Корзину.",
        Fix.CleanForeign => "Чужие ветки реестра — в карантин .portable\\Removed пакета, применённые чужие ссылки отцепляются с возвратом данных.",
        Fix.Harden => "Служебные файлы пакета (.reg, Run.bat, папки служб) — только чтение для обычных юзеров. Данные программы не трогаются.",
        Fix.RefreshLaunchers => "Найти тот же exe вне версионной папки и переписать Run.bat на него.",
        Fix.TidyGames => "Удалённым играм — регистрацию в карантин, уехавшим на другой диск — переписать букву. Файлы игр не трогаются.",
        Fix.AcceptLauncher => "Сверить, что лаунчер завёл нового вне пакета, и принять его новую версию.",
        Fix.Relayout => "Папки программы переедут внутри пакета в Data\\<путь как на C:>. Ничего не копируется.",
        Fix.Apply => "Применить пакет на этом ПК: вернёт ссылки, реестр и службы. Перед этим закрой программу пакета (Stop.bat).",
        _ => ""
    };

    private void RenderRows()
    {
        _rows.Children.Clear();
        if (_last is null)
        {
            _rowsEmpty.Text = "Список появится после проверки.";
            _rowsEmpty.Visibility = Visibility.Visible;
            return;
        }

        if (_last.Packages.Count == 0)
        {
            _rowsEmpty.Text = "Пакетов не нашёл. Добавь папку с пакетами в разделе «Пакеты» → «Добавить папку».";
            _rowsEmpty.Visibility = Visibility.Visible;
            return;
        }

        _rowsEmpty.Visibility = Visibility.Collapsed;
        _rows.Children.Add(HeaderRow());
        foreach (var item in _last.Packages.OrderBy(p => p.State == PackageState.Ok && FixFor(p) == Fix.None).ThenBy(p => p.ProfileName, StringComparer.CurrentCultureIgnoreCase))
        {
            _rows.Children.Add(Row(item));
        }
    }

    private static Grid Columns()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        return grid;
    }

    private static UIElement HeaderRow()
    {
        var grid = Columns();
        grid.Margin = new Thickness(16, 0, 16, 6);
        string[] heads = ["ПАКЕТ", "ПУТЬ", "ИГРЫ", "СОСТОЯНИЕ", ""];
        for (var i = 0; i < heads.Length; i++)
        {
            var t = new TextBlock { Text = heads[i], FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Res<Brush>("Ash") };
            Grid.SetColumn(t, i);
            grid.Children.Add(t);
        }

        return grid;
    }

    private UIElement Row(PackageServiceResult item)
    {
        var fix = FixFor(item);
        var (stateText, tone) = item.State switch
        {
            PackageState.Ok when FindingsFor(item, f => f.Issue.Code == "layout_legacy").Count > 0 => ("исправен · старая раскладка", "Amber"),
            PackageState.Ok when fix != Fix.None => ("исправен · есть замечание", "Amber"),
            PackageState.Ok => ("исправен", "Green"),
            PackageState.NotApplied when IsSuperseded(item) => ("заготовка", "Ash"),
            PackageState.NotApplied when IsEmptyPackage(item) => ("пустой — пересобери", "Ash"),
            PackageState.NotApplied => ("не применён", "Violet"),
            _ => ($"проблем {item.Problems.Count}", "Rose")
        };

        var grid = Columns();
        var dot = new Shapes.Ellipse { Width = 8, Height = 8, Fill = Res<Brush>(tone), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var name = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(dot);
        name.Children.Add(new TextBlock { Text = item.ProfileName, FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 186 });
        grid.Children.Add(name);

        var path = new TextBlock { Text = item.PackagePath, Style = Res<Style>("PathText"), Foreground = Res<Brush>("Soft"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0), ToolTip = item.PackagePath };
        Grid.SetColumn(path, 1);
        grid.Children.Add(path);

        // Видимых игр — ПОСЛЕ прохода: невидимые до старта минус те, чьи ветки проход забрал.
        var visible = Math.Min(item.GamesTotal, item.GamesTotal - item.GamesInvisibleBefore + item.GamesCaptured);
        var games = new TextBlock { Text = item.GamesTotal == 0 ? "—" : $"{visible} из {item.GamesTotal}", Foreground = Res<Brush>("Muted"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(games, 2);
        grid.Children.Add(games);

        var state = new TextBlock { Text = stateText, Foreground = Res<Brush>(tone == "Ash" ? "Muted" : tone), FontWeight = FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(state, 3);
        grid.Children.Add(state);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var open = new Button { Content = "Открыть папку", Style = Res<Style>("Ghost"), Padding = new Thickness(12, 6, 12, 6), ToolTip = "Открыть папку пакета в Проводнике" };
        open.Click += (_, _) => OpenFolder(item.PackagePath);
        // Имя для экранного диктора и UI-тестов: какая кнопка какого пакета.
        System.Windows.Automation.AutomationProperties.SetName(open, "Открыть папку: " + item.ProfileName);
        buttons.Children.Add(open);
        if (fix != Fix.None)
        {
            var act = new Button { Content = FixLabel(item, fix), Style = Res<Style>(tone == "Rose" ? "Primary" : "Ghost"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0), ToolTip = FixTip(fix) };
            act.Click += (_, _) => FixPackage(item, fix);
            System.Windows.Automation.AutomationProperties.SetName(act, FixLabel(item, fix) + ": " + item.ProfileName);
            _actions.Add(act);
            act.IsEnabled = !_busy;
            buttons.Children.Add(act);
        }

        Grid.SetColumn(buttons, 4);
        grid.Children.Add(buttons);

        var problems = item.Problems.Count > 0 ? string.Join(Environment.NewLine, item.Problems.Take(12)) : null;
        var findings = FindingsFor(item, _ => true).Select(f => f.Issue.Message).Take(12).ToList();
        var tip = string.Join(Environment.NewLine, new[] { problems }.Concat(findings).Where(t => !string.IsNullOrWhiteSpace(t)));
        var row = new Border
        {
            Background = Res<Brush>("Panel"), BorderBrush = Res<Brush>(tone == "Rose" ? "Line" : "LineSoft"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 9, 12, 9), Margin = new Thickness(0, 0, 0, 6), Child = grid,
            ToolTip = tip.Length > 0 ? tip : null
        };
        ToolTipService.SetShowDuration(row, 60000);
        if (PackageAcl.CanReopen(item.PackagePath))
        {
            var reopen = new MenuItem { Header = "Открыть обратно (вернуть права на запись)" };
            reopen.Click += (_, _) => Reopen(item);
            row.ContextMenu = new ContextMenu { Items = { reopen } };
        }

        row.MouseLeftButtonUp += (_, e) => { if (e.ClickCount == 2) OpenFolder(item.PackagePath); };
        return row;
    }

    private void FixPackage(PackageServiceResult item, Fix fix)
    {
        switch (fix)
        {
            case Fix.RetireStub: RetireStub(item); break;
            case Fix.CleanForeign: CleanForeign(FindingsFor(item, IsForeign)); break;
            case Fix.Harden: Harden(item); break;
            case Fix.RefreshLaunchers: RefreshVersioned(FindingsFor(item, f => f.Issue.Code == "launcher_versioned_path")); break;
            case Fix.TidyGames: TidyGames(item, FindingsFor(item, IsGame)); break;
            case Fix.AcceptLauncher: AcceptLauncher(item, FindingsFor(item, f => f.Issue.Code == "launcher_updated")); break;
            case Fix.Relayout: Relayout(item); break;
            case Fix.Apply: ApplyPackage(item); break;
        }
    }

    // ───────────── починки ─────────────

    private bool Ask(string text, string title, bool warning = false) =>
        Ui.Confirm(this, (warning ? "⚠ " : "") + title, text, "Да", "Нет");

    private void Tell(string text, string title = "Обслуживание", bool warning = true) =>
        Ui.Tell(this, (warning ? "⚠ " : "") + title, text);

    private static bool IsAdmin()
    {
        try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
        catch { return false; }
    }

    // Ссылки, реестр машины, права и службы меняются только под администратором: без прав
    // говорим сразу, а не после десятка «ОШИБКА: отказано в доступе» в журнале.
    private bool NeedAdmin(string what)
    {
        if (IsAdmin()) return false;
        Tell($"{what} — только из окна, запущенного от имени администратора.\n\nЗакрой линкер и запусти его правой кнопкой → «Запуск от имени администратора». Проверять можно и без прав.");
        return true;
    }

    private async void RetireStub(PackageServiceResult item)
    {
        if (!Ask($"Пакет «{item.ProfileName}»\n{item.PackagePath}\n\nПод его пути данных нет, а сами пути уже ведут в другой, рабочий пакет. Папка уйдёт в Корзину (можно восстановить). Рабочий пакет не тронется.\n\nУбрать?", "Убрать старую заготовку"))
        {
            Log("Отменено пользователем.");
            return;
        }

        var ok = await RunBusyAsync("Убираю заготовку в Корзину…", () =>
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(item.PackagePath,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            Log($"✔ Заготовка убрана в Корзину: {item.PackagePath}");
            return true;
        });
        if (ok) RunMaintenance();
    }

    private async void CleanForeign(IReadOnlyList<Finding> findings)
    {
        if (findings.Count == 0) return;
        var packages = findings.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!Ask($"Убрать чужие записи из пакетов: {packages.Count}?\n\nВетки реестра переедут в карантин .portable\\Removed внутри самого пакета — ничего не удаляется.\n\n"
                 + "Если чужая ссылка уже применена, она будет ОТЦЕПЛЕНА: ссылка снимается, данные чужой программы возвращаются на их обычный путь Windows. Это перенос файлов — на больших папках он занимает время.",
                 "Почистить пакеты")) return;
        if (NeedAdmin("Отцеплять ссылки")) return;

        var result = await RunBusyAsync("Чищу пакеты от чужих записей…", () =>
        {
            int links = 0, registry = 0, detached = 0;
            var blocked = new List<string>();
            foreach (var package in packages)
            {
                Log("=== " + package);
                var r = PackageCleaner.Clean(package, apply: true, Log);
                links += r.Links; registry += r.RegistryFiles; detached += r.Detached;
                blocked.AddRange(r.BlockedLinks);
            }

            return (Links: links, Registry: registry, Detached: detached, Blocked: blocked);
        });
        if (result.Blocked is null) return;
        Log(result.Links + result.Registry == 0 && result.Blocked.Count == 0
            ? "Чужих записей не осталось."
            : $"✔ Убрано: ссылок {result.Links} (отцеплено с возвратом данных: {result.Detached}), веток реестра {result.Registry}.");
        if (result.Blocked.Count > 0)
        {
            Tell($"Не тронуто ссылок: {result.Blocked.Count}. На пути Windows уже лежат реальные данные — программу переустановили после сборки пакета. Подробности в журнале.");
        }

        RunMaintenance();
    }

    private async void RefreshVersioned(IReadOnlyList<Finding> findings)
    {
        if (findings.Count == 0) return;
        var packages = findings.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!Ask($"Перевести запускатели на стабильные пути в пакетах: {packages.Count}?\n\nЛинкер ищет тот же exe вне версионной папки и переписывает Run.bat на него.", "Починить пути запускателей")) return;

        var fixedCount = await RunBusyAsync("Чиню пути запускателей…", () =>
        {
            var n = 0;
            foreach (var package in packages)
            {
                Log("=== " + package);
                n += PackageCleaner.RefreshLaunchers(package, apply: true, Log);
            }

            return n;
        }, failed: -1);
        if (fixedCount < 0) return;
        if (fixedCount > 0)
        {
            Log($"✔ Переведено запускателей на стабильный путь: {fixedCount}.");
        }
        else
        {
            Log("⚠ Стабильной копии запускателя в пакете нет — путь оставлен как есть.");
            Tell("Стабильного запускателя рядом не нашлось: вендор держит exe только в версионной папке.\n\nТакой пакет надо пересобрать по главной папке программы: «Портировать программу» и выбрать её папку.");
        }

        RunMaintenance();
    }

    private async void Harden(PackageServiceResult item)
    {
        if (NeedAdmin("Менять права на папку пакета")) return;
        var ok = await RunBusyAsync($"Закрываю «{item.ProfileName}» от записи юзерами…", () =>
        {
            var root = ConfigStore.ResolvePortableRoot(item.PackagePath);
            var profile = ConfigStore.Load(root).Profiles[0];
            return PackageAcl.Harden(root, profile, Log);
        });
        if (ok) Log("✔ Пакет закрыт: .reg, скрипты запуска и папки служб юзерам только для чтения.");
        else Tell("Закрыть пакет целиком не вышло — подробности в журнале.");
        RunMaintenance();
    }

    private async void Reopen(PackageServiceResult item)
    {
        if (NeedAdmin("Менять права на папку пакета")) return;
        if (!Ask($"Вернуть пакету «{item.ProfileName}» права, какими они были до закрытия? Сам линкер его больше закрывать не будет.", "Открыть обратно")) return;
        var ok = await RunBusyAsync("Возвращаю права…", () => PackageAcl.Reopen(ConfigStore.ResolvePortableRoot(item.PackagePath), Log));
        if (!ok) Tell("Вернуть права целиком не вышло. Подробности в журнале.");
        RunMaintenance();
    }

    private async void TidyGames(PackageServiceResult item, IReadOnlyList<Finding> findings)
    {
        var lines = string.Join("\n", findings.Take(8).Select(f => "• " + f.Issue.Message.Split(". ")[0]));
        if (!Ask($"Навести порядок в играх пакета «{item.ProfileName}»?\n\n{lines}\n\nУдалённым играм регистрация уйдёт в карантин (.portable\\Removed), уехавшим на другой диск — перепишется буква. Файлы игр не трогаются.", "Игры не на месте")) return;

        var tidy = await RunBusyAsync($"Навожу порядок в играх: {item.ProfileName}…", () =>
        {
            var root = ConfigStore.ResolvePortableRoot(item.PackagePath);
            var config = ConfigStore.Load(root);
            var profile = config.Profiles[0];
            var result = GameStalenessCheck.Tidy(profile, root, prune: true, apply: true, Log);
            if (result.Changed)
            {
                ConfigStore.SavePackage(root, config);
                PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), Log);
                PackageIntegrity.Write(root, Log);
            }

            return result;
        });
        if (tidy is null) return;
        Log(tidy.Changed ? $"✔ Переписано на новый диск: {tidy.Retargeted}, убрано удалённых: {tidy.Pruned}." : "Ничего не изменено — подробности в журнале.");
        if (tidy.Skipped > 0) Tell("Часть игр не тронута: нет папки библиотеки или диска. Подробности в журнале.");
        RunMaintenance();
    }

    private async void AcceptLauncher(PackageServiceResult item, IReadOnlyList<Finding> findings)
    {
        var fresh = await RunBusyAsync($"Сверяю «{item.ProfileName}» после обновления лаунчера…", () => AutoPortableBuilder.DiffPackage(item.PackagePath, null, Log), failed: -1);
        if (fresh < 0) return;
        if (fresh > 0)
        {
            // Папки называем поимённо: согласие «забрать» должно быть про них, а не вообще.
            var folders = await RunBusyAsync("Смотрю новые папки…", () => AutoPortableBuilder.FindNewFolders(ConfigStore.Load(item.PackagePath).Profiles[0]));
            if (folders is null) return;
            var answer = PromptWindow.Ask(Window.GetWindow(this), new WizardPrompt("adopt-folders", PromptKind.ConfirmVerdict, "Обновление лаунчера",
                "Рядом с программой есть папки, которых нет в пакете:\n\n" + string.Join("\n", folders.Take(10)) + (folders.Count > 10 ? $"\nи ещё {folders.Count - 10}" : "")
                + "\n\nНа чистом ПК их не будет. Если это папки лаунчера, забери их: данные переедут в пакет, на старом месте останется ссылка. Если чужие, прими версию без них.",
                [new PromptAction("adopt", "Забрать в пакет", true), new PromptAction("accept", "Принять без них", false), new PromptAction("cancel", "Отмена", false)]), cancel: "cancel");
            if (answer == "cancel" || answer == "adopt" && NeedAdmin("Переносить папки в пакет")) return;
            var done = await RunBusyAsync(answer == "adopt" ? "Забираю папки в пакет…" : "Принимаю версию лаунчера…", () =>
            {
                var root = ConfigStore.ResolvePortableRoot(item.PackagePath);
                var config = ConfigStore.Load(root);
                if (answer == "adopt")
                {
                    var (moved, busy) = PackageWatch.AdoptFolders(root, config, config.Profiles[0], folders, Log);
                    if (!moved) return busy.Count > 0 ? "Папки заняты: " + string.Join(", ", busy) + ". Закрой эти программы и повтори." : "Забрать папки не вышло. Подробности в журнале.";
                }

                PackageWatch.Accept(root, config, config.Profiles[0], Log);
                return "";
            });
            if (done is null) return;
            if (done.Length > 0) Tell(done);
            RunMaintenance();
            return;
        }

        var head = findings.FirstOrDefault()?.Issue.Message.Split(" Проверьте")[0] ?? "Лаунчер обновился.";
        if (!Ask(head + "\n\nНовых папок вне пакета нет. Принять новую версию?", "Обновление лаунчера")) return;

        var ok = await RunBusyAsync("Принимаю версию лаунчера…", () =>
        {
            var root = ConfigStore.ResolvePortableRoot(item.PackagePath);
            var config = ConfigStore.Load(root);
            LauncherStamps.Restamp(config.Profiles[0]);
            ConfigStore.SavePackage(root, config);
            PackageIntegrity.Write(root, Log);
            return true;
        });
        if (!ok) return;
        Log("✔ Версия лаунчера принята.");
        RunMaintenance();
    }

    private async void Relayout(PackageServiceResult item)
    {
        if (!Ask($"Пакет «{item.ProfileName}»\n{item.PackagePath}\n\nПапки программы переедут внутри пакета в Data\\ — по тем же путям, что на C: (Program Files (x86), ProgramData, AppData\\Local…). Run.bat станет коротким.\n\n"
                 + "Данные не копируются и не удаляются. Программу пакета закрой перед переездом (Stop.bat).\n\nПереложить?", "Переложить в Data")) return;
        if (NeedAdmin("Перекладывать и применять пакет")) return;

        var ok = await RunBusyAsync($"Перекладываю «{item.ProfileName}» в Data\\…", () => PackageLayout.MigrateAndApply(item.PackagePath, force: false, Log));
        Log(ok ? $"✔ «{item.ProfileName}» переложен и применён." : $"✖ «{item.ProfileName}»: переезд не завершён — см. журнал выше.");
        RunMaintenance();
    }

    // Применение — та же процедура, что --apply-package: целостность, затем перенос и ссылки.
    // Повторное применение и есть починка: возвращает ссылки на место и импортирует реестр.
    private async void ApplyPackage(PackageServiceResult item)
    {
        if (!Ask($"Применить «{item.ProfileName}» на этом ПК?\n{item.PackagePath}\n\nЧто будет: данные программы переедут в пакет (если они ещё на C:), на путях Windows встанут ссылки, .reg пакета импортируются в реестр под администратором, службы зарегистрируются.\n\n"
                 + "Перед этим закрой программу пакета (Stop.bat), иначе папки будут заняты. Импортируй только пакеты, которые собрал сам.\n\nПрименить?", "Применить пакет", warning: true)) return;
        if (NeedAdmin("Применять пакет")) return;

        var result = await RunBusyAsync($"Применяю «{item.ProfileName}»…", () =>
        {
            var root = ConfigStore.ResolvePortableRoot(item.PackagePath);
            var integrity = PackageIntegrity.Verify(root, Log);
            if (integrity.Count > 0)
            {
                Log("✖ Целостность пакета нарушена — применение отменено:");
                foreach (var p in integrity) Log("  " + p);
                return "integrity";
            }

            var config = ConfigStore.Load(item.PackagePath);
            var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Name, item.ProfileName, StringComparison.OrdinalIgnoreCase))
                          ?? (config.Profiles.Count == 1 ? config.Profiles[0] : throw new InvalidOperationException("В пакете несколько сборок, и ни одна не называется как в проверке — примени нужную из командной строки (--apply-package --profile)."));
            var r = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.All), Log);
            if (r.Success) return "ok";
            return r.BusyHolders is { Count: > 0 } holders ? "busy:" + string.Join(", ", holders) : "fail";
        });
        switch (result)
        {
            case null: return;
            case "ok": Log($"✔ «{item.ProfileName}» применён."); break;
            case "integrity": Tell("Файлы пакета не совпадают с тем, что было при сборке (обрезанный ZIP, прерванное копирование или подложенный .reg). Применение отменено.\n\nПерекопируй пакет заново. Список расхождений — в журнале."); return;
            case var s when s.StartsWith("busy:"): Log($"✖ Не применено: файлы заняты ({s[5..]}). Закрой программы или Stop.bat пакета и повтори."); Tell($"Файлы заняты: {s[5..]}.\n\nЗакрой эти программы (или запусти Stop.bat пакета) и нажми кнопку ещё раз."); break;
            default: Log("✖ Применение завершено с ошибками — смотри строки «ОШИБКА» выше."); break;
        }

        RunMaintenance();
    }

    // ───────────── разбор счётчиков ─────────────

    private void ShowDangling()
    {
        if (!NeedCheck()) return;
        var links = _last!.Dangling;
        Log($"Разбор: висячие ссылки — {links.Count}.");
        var offline = links.Where(d => !d.DriveReady).ToList();
        var drives = offline.Select(d => Path.GetPathRoot(d.Target) ?? "").Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var hint = links.Count == 0
            ? "Висячих ссылок нет — все junction на путях Windows ведут в существующие папки."
            : offline.Count > 0
                ? $"Не подключён диск {string.Join(", ", drives.Select(d => d.TrimEnd('\\')))}. Данные целы: подключи диск (проверь в «Этот компьютер», что буква та же) и нажми «Проверить сервер» снова."
                : "Ссылка ведёт в папку пакета, которой больше нет: пакет удалили или переименовали. Верни папку пакета или собери пакет заново — ссылка починится при применении.";
        var rows = links.Select(l => (l.Link, (l.DriveReady ? "папка пакета не найдена → " : "диск не подключён → ") + l.Target, l.DriveReady ? "Amber" : "Rose")).ToList();
        ShowDetails("Ссылки на путях Windows", hint, "ГДЕ", "КУДА ВЕДЁТ", rows, null, null);
    }

    private void ShowForeign()
    {
        if (!NeedCheck()) return;
        var findings = _last!.Foreign.ToList();
        var rows = findings.Select(f => (f.Package, f.Issue.Message, f.Issue.Code == "registry_forbidden_key" ? "Rose" : "Amber")).ToList();
        ShowDetails("Чужие программы в пакетах",
            findings.Count == 0
                ? "Посторонних ссылок, веток реестра и служб в пакетах нет."
                : "Пакет захватил записи, у которых с ним общее только родовое слово. Применение увезёт их данные внутрь пакета, а Run.bat будет импортировать чужой реестр на каждом запуске.",
            "ПАКЕТ", "ЧТО НАШЛИ", rows,
            findings.Count == 0 ? null : "Убрать чужие записи", () => CleanForeign(findings));
    }

    private void ShowVersioned()
    {
        if (!NeedCheck()) return;
        var findings = _last!.Versioned.ToList();
        var rows = findings.Select(f => (f.Package, f.Issue.Message, "Amber")).ToList();
        ShowDetails("Пути запускателей",
            findings.Count == 0
                ? "Все запускатели ведут на стабильные пути."
                : "Запускатель указывает внутрь версионной папки (patch\\13225, 13.768.7.6285). После обновления программы такой папки не станет, и Run.bat запустит пустоту.",
            "ПАКЕТ", "ЧТО НАШЛИ", rows,
            findings.Count == 0 ? null : "Починить пути", () => RefreshVersioned(findings));
    }

    private bool NeedCheck()
    {
        if (_last is not null) return true;
        Tell("Сначала нажми «Проверить сервер» — разбор строится из её итогов.", warning: false);
        return false;
    }

    private void ShowDetails(string title, string hint, string leftHead, string rightHead, IReadOnlyList<(string Left, string Right, string Tone)> rows, string? actionText, Action? action)
    {
        var card = new Border
        {
            Background = Res<Brush>("Surface"), BorderBrush = Res<Brush>("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16),
            Padding = new Thickness(24, 20, 24, 20), MaxWidth = 980, MinWidth = 640, MaxHeight = 640
        };
        var dock = new DockPanel();
        var top = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        top.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold });
        top.Children.Add(new TextBlock { Text = hint, Style = Res<Style>("MutedText"), FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        if (actionText is not null && action is not null)
        {
            var act = new Button { Content = actionText, Style = Res<Style>("Primary"), Padding = new Thickness(18, 9, 18, 9), Margin = new Thickness(0, 0, 10, 0), IsEnabled = !_busy };
            act.Click += (_, _) => { CloseOverlay(); action(); };
            buttons.Children.Add(act);
        }

        var close = new Button { Content = "Закрыть", Style = Res<Style>("Ghost"), Padding = new Thickness(18, 9, 18, 9) };
        close.Click += (_, _) => CloseOverlay();
        buttons.Children.Add(close);
        DockPanel.SetDock(buttons, Dock.Bottom);
        dock.Children.Add(buttons);

        var list = new StackPanel();
        if (rows.Count == 0)
        {
            list.Children.Add(new TextBlock { Text = "— чисто —", Foreground = Res<Brush>("Green"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 4, 0, 4) });
        }
        else
        {
            var headGrid = DetailColumns();
            headGrid.Margin = new Thickness(12, 0, 12, 6);
            headGrid.Children.Add(new TextBlock { Text = leftHead, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Res<Brush>("Ash") });
            var rh = new TextBlock { Text = rightHead, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Res<Brush>("Ash") };
            Grid.SetColumn(rh, 1);
            headGrid.Children.Add(rh);
            list.Children.Add(headGrid);
            foreach (var (left, right, tone) in rows)
            {
                var g = DetailColumns();
                g.Children.Add(new TextBlock { Text = left, Style = Res<Style>("PathText"), Foreground = Res<Brush>(tone), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = left, Margin = new Thickness(0, 0, 12, 0) });
                var r = new TextBlock { Text = right, Foreground = Res<Brush>("Soft"), TextWrapping = TextWrapping.Wrap };
                Grid.SetColumn(r, 1);
                g.Children.Add(r);
                list.Children.Add(new Border { Background = Res<Brush>("Panel"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 4), Child = g });
            }
        }

        dock.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = list });
        card.Child = dock;
        _overlayCard.Content = card;
        _overlay.Visibility = Visibility.Visible;
        close.Focus();
    }

    private static Grid DetailColumns()
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        return g;
    }

    private void CloseOverlay()
    {
        _overlay.Visibility = Visibility.Collapsed;
        _overlayCard.Content = null;
    }

    // ───────────── автоподключение, отчёт, разведка ─────────────

    private async Task RefreshClientUpAsync()
    {
        bool on;
        try { on = await Task.Run(ClientUp.IsInstalled); }
        catch { on = false; }
        _clientUp.SetSilently(on);
        _clientUp.IsEnabled = !_busy;
        _clientUpText.Text = on
            ? $"Включено: задача «{ClientUp.TaskName}». Журнал на ПК: {ClientUp.LogPath}. Новые пакеты попадают в задачу при каждой проверке."
            : "Выключено. Задача и скрипт лягут в %ProgramData% на C: — после включения сохрани образ C:.";
    }

    private async void ToggleClientUp()
    {
        var installed = await Task.Run(ClientUp.IsInstalled);
        bool turnOff;
        if (installed)
        {
            var answer = PromptWindow.Ask(Window.GetWindow(this), new WizardPrompt("client-up", PromptKind.ConfirmVerdict, "Автоподключение при загрузке",
                "Автоподключение включено: при запуске ПК задача от SYSTEM подключает все пакеты. Можно обновить в ней список пакетов или выключить её совсем.",
                [new PromptAction("refresh", "Обновить список", true), new PromptAction("off", "Выключить", false), new PromptAction("cancel", "Отмена", false)]), cancel: "cancel");
            if (answer == "cancel") { await RefreshClientUpAsync(); return; }
            turnOff = answer == "off";
        }
        else
        {
            if (!Ask("При запуске ПК задача планировщика (от SYSTEM) подключит ссылки, реестр и службы всех пакетов — до входа юзера. Тогда лаунчер, запущенный с ярлыка игры, из автозапуска или по ссылке из браузера, находит свои данные, а Run.bat запускает его без запроса прав.\n\n"
                     + "Задача и скрипт лягут на C: в %ProgramData% — сохрани образ C: после включения.\n\nВключить?", "Автоподключение при загрузке"))
            {
                await RefreshClientUpAsync();
                return;
            }

            turnOff = false;
        }

        if (NeedAdmin(turnOff ? "Выключать автоподключение" : "Включать автоподключение")) { await RefreshClientUpAsync(); return; }
        var roots = PackageCatalog.OperatorRoots(_settings);
        var ok = await RunBusyAsync(turnOff ? "Выключаю автоподключение…" : "Включаю автоподключение…",
            () => turnOff ? ClientUp.Remove(Log) : ClientUp.Install(PackageCatalog.Find(roots), Log));
        if (!ok) Tell(turnOff ? "Выключить автоподключение не вышло — см. журнал." : "Автоподключение включено не полностью — см. журнал.");
        else Log(turnOff ? "✔ Автоподключение выключено." : "✔ Автоподключение включено.");
        await RefreshClientUpAsync();
    }

    private async void SendReport()
    {
        if (_lastReportText is null)
        {
            Tell("Сначала нажми «Проверить сервер» — отчёт собирается из её итогов.", warning: false);
            return;
        }

        var settings = LinkerSettings.Shared;
        settings.ReloadHandEdited();
        if (!ShiftReport.TelegramConfigured(settings))
        {
            Log("Telegram для отчёта не настроен — открываю файл. Бот: ReportTelegramToken и ReportTelegramChatId в linker.settings.json.");
            if (_lastReportFile is not null) OpenPath(_lastReportFile);
            else Tell("Файл отчёта не записался (папка Logs рядом с exe только для чтения?). Текст отчёта — в журнале.");
            if (_lastReportFile is null) Log(_lastReportText);
            return;
        }

        Log("⏳ Отправляю отчёт в Telegram…");
        var error = await ShiftReport.SendTelegramAsync(settings, _lastReportText);
        Log(error is null ? "✔ Отчёт отправлен в Telegram." : "✖ Отчёт не отправлен: " + error);
    }

    private async void ExploreProgram()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Папка установленной программы, которую линкер не знает" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var folder = dialog.FolderName;
        var report = await RunBusyAsync($"Разведка: {folder}…", () => ProgramFootprint.Analyze(folder, null));
        if (report is null) return;
        Log($"=== Разведка: {folder} ===");
        foreach (var line in ProgramFootprint.Describe(report)) Log(line);

        var mode = ModeDecider.Label(ModeDecider.ParseMode(report.ModeGuess) ?? LauncherMode.Full);
        if (!Ask($"{report.Product}: {mode}.\n{report.ModeWhy}\n\nПодробности с причинами — в журнале.\n\nЗаписать черновик рецепта (recipes\\<id>.json рядом с exe)? Следующая сборка этой программы возьмёт его, а режим останется гипотезой, пока не проверишь откатом.", "Разведка программы")) return;

        var recipe = ProgramFootprint.DraftRecipe(report);
        var errors = RecipeStore.Validate(recipe, recipe.Id);
        if (errors.Count > 0) { Tell("Черновик рецепта не годится: " + string.Join("; ", errors)); return; }
        if (RecipeStore.BuiltIn.Any(r => r.Id.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase)))
        {
            Tell($"Встроенный рецепт «{recipe.Id}» уже есть — черновик не пишу, чтобы не перекрыть проверенное знание.");
            return;
        }

        try { Log("✔ Черновик рецепта: " + ProgramFootprint.SaveDraft(recipe)); }
        catch (Exception ex) { Log("✖ Черновик рецепта не записан: " + ex.Message); }
    }

    private void ImportPortableApps()
    {
        var ini = new Microsoft.Win32.OpenFileDialog { Title = "launcher.ini из PortableApps (App\\AppInfo\\Launcher\\<Имя>Portable.ini)", Filter = "launcher.ini PortableApps|*.ini" };
        if (ini.ShowDialog(Window.GetWindow(this)) != true) return;
        var installed = new Microsoft.Win32.OpenFolderDialog { Title = "Где программа установлена на этом ПК (Отмена — без неё)" };
        var installedFolder = installed.ShowDialog(Window.GetWindow(this)) == true ? installed.FolderName : null;
        try
        {
            var import = PortableAppsImport.Convert(ini.FileName, installedFolder);
            Log($"=== Из PortableApps: {ini.FileName} ===");
            foreach (var folder in import.Profile.Folders) Log($"  + папка {folder}");
            foreach (var key in import.Profile.RegistryKeys) Log($"  + реестр {key}");
            foreach (var note in import.Notes) Log($"  - {note}");
            if (import.Profile.Folders.Count == 0 && import.Profile.RegistryKeys.Count == 0)
            {
                Tell("В этом ini нечего переносить — профиль не записан.");
                return;
            }

            var saved = ExternalProfileStore.Save(import.Profile);
            Log("✔ Профиль записан: " + saved);
            Tell($"Профиль записан:\n{saved}\n\nСледующая сборка этой программы возьмёт его папки и ветки реестра.", "Из PortableApps", warning: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            Log("✖ Не удалось прочитать ini: " + ex.Message);
            Tell("Не удалось прочитать ini: " + ex.Message);
        }
    }

    // ───────────── общее ─────────────

    private void Log(string line) => Logged?.Invoke(line);

    private void OpenFolder(string path)
    {
        if (!Directory.Exists(path))
        {
            Tell($"Папка пакета недоступна:\n{path}\n\nВозможно, не подключён диск или пакет переложили.");
            return;
        }

        OpenPath(path);
    }

    private void OpenPath(string path)
    {
        try
        {
            if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log($"✖ Не открылось {path}: {ex.Message}");
        }
    }

    // Одна операция за раз: кнопки гаснут, в карточке вердикта — что идёт. Исключение не роняет
    // окно, а уходит в журнал и в сообщение; результат при ошибке — failed.
    private async Task<T> RunBusyAsync<T>(string what, Func<T> work, T failed = default!)
    {
        if (_busy)
        {
            Tell("Операция уже выполняется. Дождись, пока она закончится, и повтори.", warning: false);
            return failed;
        }

        if (!OperationGate.TryEnter(what.TrimEnd('…')))
        {
            Tell($"Сейчас выполняется: {OperationGate.What}. Дождись конца и повтори.", warning: false);
            return failed;
        }

        SetBusy(what);
        try
        {
            return await Task.Run(work);
        }
        catch (Exception ex)
        {
            Log("✖ ОШИБКА: " + ex.Message);
            Program.AppendCrashLog("обслуживание (" + what + "): " + ex);
            Tell(ex.Message);
            return failed;
        }
        finally
        {
            OperationGate.Leave();
            SetBusy(null);
        }
    }

    private void SetBusy(string? what)
    {
        _busy = what is not null;
        _busyText.Text = what is null ? "" : "⏳ " + what;
        _busyText.Visibility = what is null ? Visibility.Collapsed : Visibility.Visible;
        _run.Content = what is null ? "Проверить сервер" : "Работаю…";
        foreach (var b in _actions) b.IsEnabled = !_busy;
        _clientUp.IsEnabled = !_busy;
        _watch.IsEnabled = !_busy;
        _harden.IsEnabled = !_busy;
    }

    private Button Tool(string text, string tip, Action click)
    {
        var b = new Button { Content = text, Style = Res<Style>("Ghost"), Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 8), ToolTip = tip };
        b.Click += (_, _) => click();
        if (text is "Разведать программу" or "Из PortableApps") _actions.Add(b);
        return b;
    }

    private static Border OptionCard(string title, string text, Switch toggle, TextBlock? status)
    {
        var body = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 15 });
        body.Children.Add(new TextBlock { Text = text, Style = Res<Style>("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
        if (status is not null)
        {
            status.Foreground = Res<Brush>("Soft");
            status.FontSize = 12.5;
            status.TextWrapping = TextWrapping.Wrap;
            status.Margin = new Thickness(0, 6, 0, 0);
            body.Children.Add(status);
        }

        System.Windows.Automation.AutomationProperties.SetName(toggle, title);
        var dock = new DockPanel();
        toggle.VerticalAlignment = VerticalAlignment.Top;
        toggle.Margin = new Thickness(0, 2, 0, 0);
        DockPanel.SetDock(toggle, Dock.Right);
        dock.Children.Add(toggle);
        dock.Children.Add(body);
        return new Border
        {
            Background = Res<Brush>("Panel"), BorderBrush = Res<Brush>("LineSoft"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(18, 14, 18, 14), Child = dock
        };
    }

    private static Button CounterCard(string title, string note, string tip, Action click, out TextBlock number, out TextBlock noteText)
    {
        number = new TextBlock { Text = "—", FontSize = 34, FontWeight = FontWeights.Bold, Foreground = Res<Brush>("Ash"), Margin = new Thickness(0, 4, 0, 0) };
        noteText = new TextBlock { Text = note, Style = Res<Style>("MutedText") };
        var more = new TextBlock { Text = "разбор →", Foreground = Res<Brush>("Ash"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        var head = new DockPanel();
        DockPanel.SetDock(more, Dock.Right);
        head.Children.Add(more);
        head.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14 });
        // Кнопка (а не просто рамка): нажимается с клавиатуры и видна автоматизации.
        var card = new Border
        {
            Background = Res<Brush>("Panel"), BorderBrush = Res<Brush>("LineSoft"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(18, 14, 18, 14),
            Child = new StackPanel { Children = { head, number, noteText } }
        };
        var button = new Button { Style = Res<Style>("Bare"), Content = card, ToolTip = tip, Cursor = Cursors.Hand, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        System.Windows.Automation.AutomationProperties.SetName(button, title);
        button.MouseEnter += (_, _) => { card.BorderBrush = Res<Brush>("Line"); more.Foreground = Res<Brush>("Text"); };
        button.MouseLeave += (_, _) => { card.BorderBrush = Res<Brush>("LineSoft"); more.Foreground = Res<Brush>("Ash"); };
        button.Click += (_, _) => click();
        return button;
    }

    private static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);

    // Переключатель «вкл/выкл» в стиле окна: пилюля с бегунком, вкл — закатный градиент.
    private sealed class Switch : Border
    {
        private readonly Border _knob = new() { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3) };

        public Switch(bool on)
        {
            Width = 46;
            Height = 26;
            CornerRadius = new CornerRadius(13);
            BorderThickness = new Thickness(1);
            Cursor = Cursors.Hand;
            Focusable = true;
            Child = _knob;
            IsOn = on;
            Paint();
            MouseLeftButtonUp += (_, _) => Flip();
            KeyDown += (_, e) => { if (e.Key is Key.Space or Key.Enter) { Flip(); e.Handled = true; } };
            IsEnabledChanged += (_, _) => Opacity = IsEnabled ? 1 : 0.45;
        }

        public bool IsOn { get; private set; }

        public event Action<bool>? Toggled;

        public void SetSilently(bool on)
        {
            IsOn = on;
            Paint();
        }

        // Переключатель виден автоматизации как «флажок»: экранный диктор и UI-тесты могут его нажать.
        protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new Peer(this);

        internal void Flip()
        {
            if (!IsEnabled) return;
            IsOn = !IsOn;
            Paint();
            Toggled?.Invoke(IsOn);
        }

        private void Paint()
        {
            Background = IsOn ? Res<Brush>("SunsetH") : Res<Brush>("Surface2");
            BorderBrush = IsOn ? Brushes.Transparent : Res<Brush>("Line");
            _knob.Background = IsOn ? new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x12)) : Res<Brush>("Muted");
            _knob.HorizontalAlignment = IsOn ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }

        private sealed class Peer(Switch owner) : System.Windows.Automation.Peers.FrameworkElementAutomationPeer(owner), System.Windows.Automation.Provider.IToggleProvider
        {
            public System.Windows.Automation.ToggleState ToggleState => owner.IsOn ? System.Windows.Automation.ToggleState.On : System.Windows.Automation.ToggleState.Off;

            public void Toggle() => owner.Flip();

            protected override System.Windows.Automation.Peers.AutomationControlType GetAutomationControlTypeCore() => System.Windows.Automation.Peers.AutomationControlType.CheckBox;

            public override object? GetPattern(System.Windows.Automation.Peers.PatternInterface pattern) =>
                pattern == System.Windows.Automation.Peers.PatternInterface.Toggle ? this : base.GetPattern(pattern);
        }
    }
}
