namespace ClubPortableLinker.Wpf;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Shapes = System.Windows.Shapes;

public partial class MainWindow : Window
{
    private readonly Library _lib;
    private readonly ICollectionView _view;
    private readonly Journal _log;
    private readonly List<(string Key, Button Button, TextBlock Label, Shapes.Path Icon, Border Badge, TextBlock BadgeText)> _nav = [];
    private readonly List<(string Key, Button Button, TextBlock Count)> _chips = [];
    private string _section = "library";
    private string _filter = "all";
    private PackageItem? _selected;
    private int _tileSeq;
    private bool _segsGrown;
    private double _diskShown;
    private DispatcherTimer? _countUp;
    private readonly TaskCompletionSource _firstScan = new();
    private readonly WizardView _wizard;
    private readonly CreateView _create;
    private readonly ApplyView _apply;
    private readonly LaunchersView _launchers;
    private readonly JournalView _journal;
    private readonly MaintenanceView _maintenance;
    private readonly GamesView _games;
    private readonly PackageCard _card;
    private readonly CommandBar _commands;
    private readonly Comets _comets;
    private readonly DispatcherTimer _diskTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool _diskChecking, _keepPlace;
    private string _drives = DriveLetters();
    private DateTime _operationStarted, _operationEnded;
    private JournalEntry? _operationError;
    private string? _operation;
    private readonly DispatcherTimer _busyTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private string _lastLine = "";
    private CancellationTokenSource? _verifyStop;

    // Завершается после первого скана библиотеки (нужен снимку окна --wpf-shot).
    public Task FirstScan => _firstScan.Task;

    internal Library Lib => _lib;

    private static readonly (string Key, string Label, string Icon)[] NavDefs =
    [
        ("library", "Пакеты", "M12,3 L3,7.5 L12,12 L21,7.5 Z M3,12 L12,16.5 L21,12 M3,16.5 L12,21 L21,16.5"),
        ("create", "Создать пакет", "M5,3 H19 A2,2 0 0 1 21,5 V19 A2,2 0 0 1 19,21 H5 A2,2 0 0 1 3,19 V5 A2,2 0 0 1 5,3 Z M12,8 V16 M8,12 H16"),
        ("apply", "Применить", "M12,3 A9,9 0 1 1 11.99,3 Z M8,12.5 L11,15.5 L16.5,9.5"),
        ("health", "Обслуживание", "M12,3 L20,6 L20,12 C20,16.5 16.6,20.2 12,21 C7.4,20.2 4,16.5 4,12 L4,6 Z M8.5,12 L11,14.5 L15.5,9.5"),
        ("launchers", "Лаунчеры на ПК", "M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z"),
        ("games", "Игры и reg", "M7,8 H17 A4,4 0 0 1 21,12 V14 A4,4 0 0 1 17,18 H7 A4,4 0 0 1 3,14 V12 A4,4 0 0 1 7,8 Z M8,11 V15 M6,13 H10 M15,12 H15.01 M17,14 H17.01"),
        ("journal", "Журнал", "M8,6 H20 M8,12 H20 M8,18 H20 M4,6 H4.01 M4,12 H4.01 M4,18 H4.01")
    ];

    public MainWindow()
    {
        InitializeComponent();
        _lib = new Library(Dispatcher);
        _view = CollectionViewSource.GetDefaultView(_lib.Items);
        _view.Filter = o => o is PackageItem p && PassesFilter(p);
        Tiles.ItemsSource = _view;
        _log = new Journal(Dispatcher);
        _lib.Log += line => _log.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
        _lib.Changed += RefreshSummary;

        _wizard = CreateWizard();
        _create = new CreateView(_wizard);
        _create.Logged += line => _log.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
        _create.OpenInApply += OpenInApply;
        _create.PackageBuilt += async folder => { _lib.Settings.RememberPackage(folder); await RescanAsync(); OpenInApply(folder); };
        CreateHost.Content = _create;
        _apply = new ApplyView();
        _apply.Logged += line => _log.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
        _apply.PackageChanged += async _ => await RescanAsync();
        ApplyHost.Content = _apply;
        _launchers = new LaunchersView();
        _launchers.Logged += line => _log.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
        _launchers.PortRequested += folder => { ShowSection("create"); _create.Prepare(folder); };
        LaunchersHost.Content = _launchers;
        _journal = new JournalView(_log);
        _journal.GuideRequested += section => OpenGuide(section);
        JournalHost.Content = _journal;
        _log.Added += _ => PaintJournalBadge();
        _maintenance = new MaintenanceView(_lib.Settings);
        _maintenance.Logged += line => _log.Add(line);
        _maintenance.JournalRequested += () => ShowSection("journal");
        _maintenance.PackagesChanged += async () => await RescanAsync();
        MaintenanceHost.Content = _maintenance;
        _games = new GamesView(_lib, Dispatcher);
        _games.Logged += line => _log.Add($"[{DateTime.Now:HH:mm:ss}] игры: {line}");
        _games.ManualRequested += path =>
        {
            if (_lib.Items.FirstOrDefault(i => i.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) is not { } item) return;
            OpenDrawer(item);
            _card!.ShowTab("games");
        };
        GamesHost.Content = _games;
        _card = new PackageCard(_lib);
        _card.Logged += line => _log.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
        _card.CloseRequested += () => CloseDrawer();
        DrawerContent.Content = _card;
        _commands = new CommandBar(Commands);
        CommandHost.Content = _commands;
        CommandLayer.Children.Add(_commands.Results);
        _commands.Opened += PlaceCommandResults;
        SizeChanged += (_, _) => PlaceCommandResults();
        Closing += OnClosingWindow;

        BuildNav();
        BuildChips();
        ShowAdminState();
        PortButton.BorderBrush = BeamBrush(3.2);
        ZakatBeam.Background = BeamBrush(7);
        DarkFrame.Attach(this);
        // Кометы — в верхней половине неба, за содержимым (Stars лежит под всеми панелями).
        _comets = new Comets(Stars, () => new Size(Math.Max(ActualWidth, 800), Math.Max(ActualHeight * 0.5, 300)));
        About.EffectsToggled += (_, on) => SetEffects(on);
        Loaded += async (_, _) =>
        {
            Starfield.Fill(Stars, 70, Math.Max(ActualWidth, 1440), Math.Max(ActualHeight, 920), seed: 4);
            _comets.Start();
            NavSun.Rise(0, 1, 1400, 300);
            await RescanAsync();
            _firstScan.TrySetResult();
            await CheckDiskAsync();
            // _keepPlace — настоящее окно, а не снимок.
            if (_keepPlace) await _launchers.OfferUndoAsync();
            _diskTimer.Start();
        };
        KeyDown += OnKeyDown;
        Activated += (_, _) =>
        {
            if (OperationGate.Busy) return;
            _lib.RefreshMarks();
            if (DrawerHost.Visibility == Visibility.Visible) _card.Refresh();
        };
        _log.Added += OnJournalAdded;
        OperationGate.Changed += OnOperationChanged;
        OperationGate.Changed += PaintBusy;
        OperationGate.Stepped += PaintBusy;
        _busyTimer.Tick += (_, _) => PaintBusy();
        _log.Added += entry => { if (entry.Kind != JournalKind.Section) _lastLine = entry.Text; };
        _diskTimer.Tick += async (_, _) => await CheckDiskAsync();
        ZakatButton.MouseEnter += (_, _) => { NavSun.Rise(NavSun.Lift, 1.18, 500); ZakatHint.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD3, 0xA1)); };
        ZakatButton.MouseLeave += (_, _) => { NavSun.Rise(NavSun.Lift, 1, 500); ZakatHint.Foreground = (Brush)FindResource("Mist"); };
    }

    private async Task ShowBannerForShotAsync()
    {
        await Task.Delay(1500);
        DiskBanner.Visibility = Visibility.Visible;
    }

    // ───────────── оболочка ─────────────

    // Место окна между запусками. Снимок окна (--wpf-shot) сюда не заходит и ничего не пишет.
    internal void UseSavedPlace()
    {
        _keepPlace = true;
        WindowPlace.Restore(this, _lib.Settings);
    }

    // Ошибка из любого раздела видна сразу, а не только в «Журнале»: с первым шагом, что делать.
    // Во время операции ошибки копятся и дают одно уведомление в конце: провал сборки пишет в
    // журнал несколько строк подряд, и три карточки об одном и том же только мешали.
    private void OnJournalAdded(JournalEntry entry)
    {
        if (entry.Kind != JournalKind.Error || entry.Depth > 0) return;
        if (OperationGate.Busy) _operationError ??= entry;
        else if (_section != "journal" && DateTime.UtcNow - _operationEnded > TimeSpan.FromSeconds(3)) ShowErrorToast(entry);
    }

    private void ShowErrorToast(JournalEntry entry)
    {
        var guide = entry.HintSection;
        if (guide is not null) Toast.Show(entry.Text, entry.Hint, "Rose", "Что делать", () => { if (CloseDrawer()) OpenGuide(guide); }, 14);
        else Toast.Show(entry.Text, null, "Rose", "Открыть журнал", () => { if (CloseDrawer()) ShowSection("journal"); }, 14);
    }

    // Операция закончилась: ошибка — сразу, успех — только у долгих (их бросают и уходят в другой раздел).
    private void OnOperationChanged()
    {
        if (OperationGate.Busy)
        {
            (_operation, _operationStarted, _operationError) = (OperationGate.What, DateTime.UtcNow, null);
            _lastLine = "";
            BusyStop.IsEnabled = true;
            _busyTimer.Start();
            return;
        }

        if (_operation is null) return;
        var (what, error) = (_operation, _operationError);
        var isLong = DateTime.UtcNow - _operationStarted > TimeSpan.FromSeconds(10);
        (_operation, _operationError, _operationEnded) = (null, null, DateTime.UtcNow);
        if (_section == "journal") return;
        if (error is not null) ShowErrorToast(error);
        else if (isLong) Toast.Show("Завершено: " + what, "Итог записан в журнал.", "Line", "Открыть журнал", () => { if (CloseDrawer()) ShowSection("journal"); });
    }

    // Полоса «что сейчас идёт». Короткие операции её не показывают: мелькала бы на каждое нажатие.
    private void PaintBusy()
    {
        if (!OperationGate.Busy)
        {
            _busyTimer.Stop();
            BusyStrip.Visibility = Visibility.Collapsed;
            return;
        }

        var passed = DateTime.UtcNow - _operationStarted;
        if (passed < TimeSpan.FromMilliseconds(450)) return;
        BusyStrip.Visibility = Visibility.Visible;
        var what = OperationGate.What ?? "";
        BusyTitle.Text = $"{(what.Length > 0 ? char.ToUpper(what[0]) + what[1..].TrimEnd('…') : "Работаю")} · {(int)passed.TotalMinutes}:{passed.Seconds:00}";
        BusyStep.Text = OperationGate.Step ?? (_lastLine.Length > 0 ? _lastLine : "Работаю…");
        BusyStop.Visibility = OperationGate.Cancel is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BusyStop_Click(object sender, RoutedEventArgs e)
    {
        var what = OperationGate.What;
        OperationGate.Cancel?.Invoke();
        // Мастер переспрашивает: после «Не останавливать» кнопка должна остаться живой.
        if (OperationGate.What == what && !(_wizard.IsBusy && !_wizard.IsStopping)) BusyStop.IsEnabled = false;
    }

    private void BusyJournal_Click(object sender, RoutedEventArgs e)
    {
        if (CloseDrawer()) ShowSection("journal");
    }

    private static string DriveLetters()
    {
        try { return string.Concat(Environment.GetLogicalDrives()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    private async Task CheckDiskAsync()
    {
        if (_diskChecking) return;
        _diskChecking = true;
        try
        {
            var missing = await Task.Run(() =>
            {
                try { return new WizardBackend().FindGamesDisk() is null; }
                catch { return false; } // не смогли узнать — не пугаем
            });
            DiskBanner.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
            // Любой диск пропал или вернулся: плитки его пакетов иначе висели бы до перезапуска окна.
            // Идёт операция — запомним позже, на следующей проверке.
            var drives = DriveLetters();
            if (drives == _drives || OperationGate.Busy) return;
            _drives = drives;
            await RescanAsync();
            await _launchers.DrivesChangedAsync();
        }
        finally
        {
            _diskChecking = false;
        }
    }

    private async void DiskRetry_Click(object sender, RoutedEventArgs e)
    {
        DiskRetry.IsEnabled = false;
        await CheckDiskAsync();
        DiskRetry.IsEnabled = true;
    }

    // Перетащить можно на любое место окна: готовый пакет открывается в «Применить», папка
    // программы или установщик — в «Создать пакет».
    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        e.Handled = true;
        if (!CloseDrawer()) return;
        if (Directory.Exists(files[0]) && ConfigStore.HasHiddenManifest(files[0]))
        {
            OpenInApply(files[0]);
            return;
        }

        ShowSection("create");
        _create.AcceptDropped(files[0]);
    }

    private void BuildNav()
    {
        foreach (var (key, label, icon) in NavDefs)
        {
            var path = new Shapes.Path { Data = Geometry.Parse(icon), Width = 18, Height = 18, Stretch = Stretch.Uniform, StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, Margin = new Thickness(0, 0, 11, 0) };
            var text = new TextBlock { Text = label, Style = (Style)FindResource("NavText") };
            var badgeText = new TextBlock { FontSize = 12, FontWeight = FontWeights.Bold };
            var badge = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 1), Child = badgeText, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
            var dock = new DockPanel { Margin = new Thickness(12, 0, 12, 0), LastChildFill = true };
            DockPanel.SetDock(badge, Dock.Right);
            dock.Children.Add(badge);
            dock.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { path, text } });
            var button = new Button { Style = (Style)FindResource("Bare"), Height = 43, Margin = new Thickness(0, 0, 0, 4), Content = dock, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationPropertiesHelper.SetName(button, label);
            button.ToolTip = $"Ctrl+{_nav.Count + 1}";
            var k = key;
            button.Click += (_, _) => ShowSection(k);
            NavList.Children.Add(button);
            _nav.Add((key, button, text, path, badge, badgeText));
        }

        PaintNav(animate: false);
    }

    private void PaintNav(bool animate)
    {
        var idx = 0;
        for (var i = 0; i < _nav.Count; i++)
        {
            var on = _nav[i].Key == _section;
            if (on) idx = i;
            var brush = on ? Brushes.White : (Brush)FindResource("Mist");
            _nav[i].Label.Foreground = brush;
            _nav[i].Icon.Stroke = brush;
        }

        // Мастер не пункт меню: пилюля гаснет, чтобы не врать, где ты.
        NavPill.Opacity = _nav.Any(n => n.Key == _section) ? 1 : 0;
        var y = idx * 47.0;
        if (animate && Motion.On)
        {
            NavPillShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, TimeSpan.FromMilliseconds(520)) { EasingFunction = new BackEase { Amplitude = 0.45, EasingMode = EasingMode.EaseOut } });
        }
        else
        {
            NavPillShift.BeginAnimation(TranslateTransform.YProperty, null);
            NavPillShift.Y = y;
        }
    }

    private void ShowSection(string key)
    {
        if (key == "wizard") key = "create"; // мастер живёт внутри «Создать пакет»
        _section = key;
        PaintNav(animate: true);
        LibraryView.Visibility = key == "library" ? Visibility.Visible : Visibility.Collapsed;
        JournalHost.Visibility = key == "journal" ? Visibility.Visible : Visibility.Collapsed;
        MaintenanceHost.Visibility = key == "health" ? Visibility.Visible : Visibility.Collapsed;
        CreateHost.Visibility = key == "create" ? Visibility.Visible : Visibility.Collapsed;
        ApplyHost.Visibility = key == "apply" ? Visibility.Visible : Visibility.Collapsed;
        LaunchersHost.Visibility = key == "launchers" ? Visibility.Visible : Visibility.Collapsed;
        GamesHost.Visibility = key == "games" ? Visibility.Visible : Visibility.Collapsed;
        GuideHost.Visibility = key == "guide" ? Visibility.Visible : Visibility.Collapsed;
        if (key == "launchers") _ = _launchers.EnsureScannedAsync();
        else if (key == "games") _games.RefreshPackages();
        else if (key == "health") _maintenance.OnShown();
        else if (key == "journal") _journal.OnShown();

        var shown = key switch { "library" => (FrameworkElement)LibraryView, "journal" => JournalHost, "health" => MaintenanceHost, "create" => CreateHost, "apply" => ApplyHost, "launchers" => LaunchersHost, "games" => GamesHost, "guide" => GuideHost, _ => LibraryView };
        if (Motion.On)
        {
            shown.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
        }
    }

    private void ShowAdminState()
    {
        bool admin;
        try { admin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
        catch { admin = false; }
        if (admin) return;
        AdminDot.Fill = (Brush)FindResource("Rose");
        AdminText.Text = "Без прав администратора";
        AdminText.Foreground = (Brush)FindResource("Rose");
        AdminChip.ToolTip = "Проверять пакеты можно и так. Применять, собирать и переносить — только из окна, запущенного от имени администратора.";
    }

    // Бегущий по рамке закатный луч: градиент с вращающимся RelativeTransform.
    private static Brush BeamBrush(double seconds)
    {
        var rotate = new RotateTransform(0, 0.5, 0.5);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5), RelativeTransform = rotate,
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x30, 0xFF, 0xC6, 0x7A), 0), new GradientStop(Color.FromRgb(0xFF, 0xC6, 0x7A), 0.35),
                new GradientStop(Color.FromRgb(0xFF, 0x7A, 0x8A), 0.6), new GradientStop(Color.FromRgb(0xB4, 0x8C, 0xFF), 0.8), new GradientStop(Color.FromArgb(0x30, 0xB4, 0x8C, 0xFF), 1)
            }
        };
        if (Motion.On)
        {
            rotate.BeginAnimation(RotateTransform.AngleProperty, Motion.Ambient(new DoubleAnimation(0, 360, TimeSpan.FromSeconds(seconds)) { RepeatBehavior = RepeatBehavior.Forever }));
        }

        return brush;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (AboutHost.Visibility == Visibility.Visible) { AboutHost.Visibility = Visibility.Collapsed; e.Handled = true; }
            else if (DrawerHost.Visibility == Visibility.Visible) { if (!_card.HandleEscape()) CloseDrawer(); e.Handled = true; }
        }
        else if (e.Key == Key.F1)
        {
            if (CloseDrawer()) Help_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.F5 && _section == "library" && !_scanning)
        {
            _ = RescanAsync();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (Shortcut(e.Key) is not { } target) return;
            if (target == "search") FocusSearch();
            else if (target == "command") { if (CloseDrawer()) _commands.FocusBox(); }
            else Go(target);
            e.Handled = true;
        }
    }

    // Ctrl+клавиша → раздел или «search». Key — физическая клавиша, раскладка (рус/англ) не важна.
    internal static string? Shortcut(Key key)
    {
        var number = key is >= Key.D1 and <= Key.D9 ? key - Key.D1 : key is >= Key.NumPad1 and <= Key.NumPad9 ? key - Key.NumPad1 : -1;
        if (number >= 0 && number < NavDefs.Length) return NavDefs[number].Key;
        return key switch { Key.J => "journal", Key.F => "search", Key.K => "command", _ => null };
    }

    private void Go(string section)
    {
        AboutHost.Visibility = Visibility.Collapsed;
        if (CloseDrawer()) ShowSection(section);
    }

    private void PlaceCommandResults()
    {
        if (_commands.Results.Visibility != Visibility.Visible) return;
        var at = _commands.TranslatePoint(new Point(0, _commands.ActualHeight + 6), CommandLayer);
        Canvas.SetLeft(_commands.Results, at.X);
        Canvas.SetTop(_commands.Results, at.Y);
        // На узком окне строка короче, чем нужно подсказкам: список шире неё.
        _commands.Results.Width = Math.Max(460, _commands.ActualWidth);
    }

    // Действия над пакетом: ключ для PackageCard.RunCommandAsync, название, пояснение, синонимы.
    private static readonly (string Key, string Label, string Hint, string Words)[] PackageCommands =
    [
        ("repair", "Починить", "ссылки, Run.bat, целостность", "починка исправить fix сломан ссылки целостность"),
        ("verify", "Проверить", "ничего не меняет", "проверка verify"),
        ("run", "Запустить", "Run.bat", "run старт открыть программу"),
        ("stop", "Закрыть программу", "Stop.bat", "stop остановить"),
        ("folder", "Открыть папку", "в Проводнике", "папка путь проводник folder"),
        ("zip", "Запаковать в ZIP", "для другого ПК", "архив"),
        ("shortcut", "Ярлык на рабочем столе", "на Run.bat", "значок"),
        ("drill", "Репетиция чистого ПК", "спросит подтверждение", "drill откат чистый"),
        ("games", "Игры и reg", "галочки игр", "игра"),
        ("history", "История", "что делали с пакетом", "журнал"),
        ("apply", "Применить всё", "спросит подтверждение", "ссылки реестр junction подключить"),
        ("restore", "Вернуть на C:", "спросит подтверждение", "откатить restore")
    ];

    // Всё, что умеет командная строка. Собирается на каждый ввод: пакеты и статусы всегда свежие.
    private IReadOnlyList<CommandEntry> Commands()
    {
        var all = new List<CommandEntry>();
        foreach (var item in _lib.Items)
        {
            var p = item;
            all.Add(new CommandEntry(p.Name, p.StatusLabel, "пакет карточка", () => _ = RunPackageCommandAsync(p, null), p.Name, 1));
            foreach (var (key, label, hint, words) in PackageCommands)
            {
                var k = key;
                var broken = k == "repair" && p.Status == TileStatus.Broken;
                all.Add(new CommandEntry($"{label}: {p.Name}", hint, words, () => _ = RunPackageCommandAsync(p, k), p.Name, broken ? 2 : 0, k == "repair" && !broken));
            }
        }

        foreach (var (key, label, _) in NavDefs)
        {
            var k = key;
            all.Add(new CommandEntry(label, "раздел", "", () => Go(k), null, 1));
        }

        all.Add(new CommandEntry("Портировать программу", "мастер", "создать пакет сборка", () => { if (CloseDrawer()) Port_Click(this, new RoutedEventArgs()); }, null, 1));
        all.Add(new CommandEntry("Проверить все пакеты", "ничего не меняет", "проверка verify", () => { Go("library"); if (VerifyAllButton.IsEnabled && _verifyStop is null) VerifyAll_Click(this, new RoutedEventArgs()); }, null, 1));
        all.Add(new CommandEntry("Починить сломанные пакеты", $"сломано: {_lib.Items.Count(i => i.Status == TileStatus.Broken)}", "починка исправить", ShowBroken, null, 1));
        all.Add(new CommandEntry("Обновить список пакетов", "F5", "скан rescan", () => { Go("library"); _ = RescanAsync(); }));
        all.Add(new CommandEntry("Справка", "F1", "помощь help", () => { if (CloseDrawer()) OpenGuide(); }, null, 1));
        all.Add(new CommandEntry("Визитка ZAKAT", "эффекты окна", "о программе", () => Zakat_Click(this, new RoutedEventArgs())));
        return all;
    }

    private async Task RunPackageCommandAsync(PackageItem item, string? command)
    {
        if (command == "folder")
        {
            _card.OpenInExplorer(item.Path);
            return;
        }

        if (!CloseDrawer()) return;
        AboutHost.Visibility = Visibility.Collapsed;
        OpenDrawer(item);
        if (command is not null) await _card.RunCommandAsync(command);
    }

    // Один сломанный — сразу его починка, несколько — список только сломанных: чинить их вслепую нельзя.
    private void ShowBroken()
    {
        var broken = _lib.Items.Where(i => i.Status == TileStatus.Broken).ToList();
        if (broken.Count == 1)
        {
            _ = RunPackageCommandAsync(broken[0], "repair");
            return;
        }

        Go("library");
        _filter = broken.Count == 0 ? "all" : "broken";
        PaintChips();
        _tileSeq = 0;
        _view.Refresh();
        UpdateEmpty();
        if (broken.Count == 0) Toast.Show("Сломанных пакетов нет", "Непроверенные посмотрит «Проверить все пакеты».", "Line", "Хорошо", () => { }, 5);
    }

    // Ctrl+F: поиск того раздела, где стоишь; в разделах без поиска — по пакетам.
    private void FocusSearch()
    {
        if (_section == "journal") _journal.FocusSearch();
        else if (_section == "launchers") _launchers.FocusSearch();
        else if (_section == "guide" && GuideHost.Content is GuideView guide) guide.FocusSearch();
        else
        {
            Go("library");
            Search.Focus();
            Search.SelectAll();
        }
    }

    // Справка — раздел окна: GUIDE.md + «Если что-то пошло не так».
    private void Help_Click(object sender, RoutedEventArgs e) => OpenGuide();

    internal void OpenGuide(string? section = null)
    {
        GuideHost.Content ??= new GuideView();
        ShowSection("guide");
        var guide = (GuideView)GuideHost.Content;
        guide.GoTo(section);
        guide.FocusSearch();
    }

    // Главная кнопка шапки: «Создать пакет» на мастере «нажал и забыл».
    private void Port_Click(object sender, RoutedEventArgs e)
    {
        ShowSection("create");
        _create.Prepare();
    }

    // Пакет из сборки, перетаскивания или карточки — в «Применить / Проверить».
    internal void OpenInApply(string folder)
    {
        if (!CloseDrawer()) return;
        ShowSection("apply");
        _apply.Open(folder);
    }

    private WizardView CreateWizard()
    {
        var wizard = new WizardView();
        wizard.Logged += line => _log.Add($"[{DateTime.Now:HH:mm:ss}] мастер: {line}");
        wizard.Finished += async report =>
        {
            _log.Add($"[{DateTime.Now:HH:mm:ss}] Мастер: {report.Summary}");
            // Новый пакет должен сразу появиться плиткой в библиотеке.
            if (report.PackageFolder is not null) _lib.Settings.RememberPackage(report.PackageFolder);
            if (_closeAfterWizard)
            {
                Close();
                return;
            }

            if (report.PackageFolder is null) return;
            await RescanAsync();
        };
        return wizard;
    }

    // Ждём конца этапа мастера, чтобы закрыться (см. OnClosingWindow).
    private bool _closeAfterWizard;

    // Порядок важен: сначала всё, на что можно ответить «Вернуться», и только потом остановка
    // мастера — её уже не отменить.
    private void OnClosingWindow(object? sender, CancelEventArgs e)
    {
        // Сборка, применение, откат или ZIP идут в фоне: закрытие оборвало бы перенос на
        // середине (данные между старым путём и пакетом, ссылки ещё нет).
        if (OperationGate.Busy && !_wizard.IsBusy)
        {
            e.Cancel = true;
            if (OperationGate.Cancel is not null)
            {
                if (!Ui.Confirm(this, "Отменить и закрыть?",
                        $"Сейчас выполняется: {OperationGate.What}\n\n{OperationGate.CancelNote}", "Отменить и закрыть", "Вернуться")) return;
                // Операция могла закончиться, пока висел вопрос.
                if (!OperationGate.Busy) { _ = Dispatcher.BeginInvoke(Close); return; }
                void CloseWhenFree()
                {
                    if (OperationGate.Busy) return;
                    OperationGate.Changed -= CloseWhenFree;
                    _ = Dispatcher.BeginInvoke(Close);
                }

                OperationGate.Changed -= CloseWhenFree;
                OperationGate.Changed += CloseWhenFree;
                OperationGate.Cancel?.Invoke();
                return;
            }

            Ui.Tell(this, "Идёт работа — закрывать нельзя",
                $"Сейчас выполняется: {OperationGate.What}\n\nЗакрытие окна прервёт операцию на середине — данные могут остаться между старым путём и пакетом. Дождись строки «Готово» в журнале.");
            return;
        }

        if (!_closeAfterWizard && (_games.HasUnsavedChecks || _card.HasUnsavedGames) && !Ui.Confirm(this, "Галочки игр не сохранены",
                "Ты поменял, какие игры включены в пакет, но не нажал «Сохранить галочки». Закрыть без сохранения?", "Закрыть", "Вернуться"))
        {
            e.Cancel = true;
            return;
        }

        if (_wizard.IsBusy)
        {
            e.Cancel = true;
            // Мастер мог закончить, пока висел вопрос: тогда Finished уже прошёл, закрываемся сами.
            if (_wizard.ConfirmStop())
            {
                _closeAfterWizard = true;
                if (!_wizard.IsBusy) _ = Dispatcher.BeginInvoke(Close);
            }

            return;
        }

        if (_keepPlace) WindowPlace.Save(this, _lib.Settings);
    }

    // Для снимка окна: открыть карточку первого пакета или визитку без мыши.
    internal void ShowForShot(string what)
    {
        if (what.StartsWith("drawer", StringComparison.Ordinal) && !what.Contains('=') && _lib.Items.FirstOrDefault() is { } first)
        {
            // drawer, drawer-games, drawer-actions — карточка первого пакета на нужной вкладке
            OpenDrawer(first);
            _card.ShowTab(what switch { "drawer-games" => "games", "drawer-actions" => "actions", _ => "overview" });
        }
        else if (what == "about") Zakat_Click(this, new RoutedEventArgs());
        else if (what is "health" or "launchers" or "journal" or "wizard" or "games" or "create" or "apply") ShowSection(what);
        else if (what.StartsWith("games:", StringComparison.Ordinal)) { ShowSection("games"); _ = _games.SelectAsync(what["games:".Length..]); }
        else if (what.StartsWith("launchers-open:", StringComparison.Ordinal)) { ShowSection("launchers"); _launchers.ExpandForShot(what["launchers-open:".Length..]); }
        else if (what == "guide") OpenGuide();
        else if (what.StartsWith("command:", StringComparison.Ordinal)) _commands.SetText(what["command:".Length..]);
        else if (what.StartsWith("drawer=", StringComparison.Ordinal) && _lib.Items.FirstOrDefault(i => i.Name == what["drawer=".Length..]) is { } named) OpenDrawer(named);
        else if (what is "folder" or "installer") { ShowSection("create"); _create.Prepare(null, what); }
        else if (what == "apply-first" && _lib.Items.FirstOrDefault() is { } pkg) OpenInApply(pkg.Path);
        else if (what == "toast") { ShowSection("library"); _log.Add("✖ ОШИБКА: Access is denied (проверка уведомления)"); _ = ShowBannerForShotAsync(); }
    }

    private void Zakat_Click(object sender, RoutedEventArgs e)
    {
        AboutHost.Visibility = Visibility.Visible;
        About.Play();
    }

    private void About_CloseRequested(object? sender, EventArgs e) => AboutHost.Visibility = Visibility.Collapsed;

    // «Эффекты» из визитки: запомнить выбор и сразу перерисовать декор. Анимации, которые уже
    // доиграли (появление плиток и т.п.), не трогаем — следующие просто идут без движения.
    private void SetEffects(bool on)
    {
        Motion.On = on;
        _lib.Settings.Effects = on;
        _lib.Settings.Save();
        if (_lib.Settings.LastSaveError is not null)
        {
            _log.Add($"[{DateTime.Now:HH:mm:ss}] ✖ Выбор «Эффекты» не сохранён: {_lib.Settings.LastSaveError}");
        }
        else
        {
            _log.Add($"[{DateTime.Now:HH:mm:ss}] Эффекты окна {(on ? "включены" : "выключены")}.");
        }

        Stars.Children.Clear();
        Starfield.Fill(Stars, 70, Math.Max(ActualWidth, 1440), Math.Max(ActualHeight, 920), seed: 4);
        _comets.Start();
        PortButton.BorderBrush = BeamBrush(3.2);
        ZakatBeam.Background = BeamBrush(7);
        NavSun.Rise(NavSun.Lift, 1, 1);
        About.RefreshEffects();
    }

    private void AboutBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => AboutHost.Visibility = Visibility.Collapsed;

    // ───────────── библиотека ─────────────

    private bool _scanning, _scanAgain;

    // Скан просят и сборка, и мастер, и обслуживание: два разом перемешали бы список. Просьба
    // во время скана — ещё один проход после него.
    private async Task RescanAsync()
    {
        if (_scanning)
        {
            _scanAgain = true;
            return;
        }

        _scanning = true;
        try
        {
            do
            {
                _scanAgain = false;
                await ScanOnceAsync();
            }
            while (_scanAgain);
        }
        finally
        {
            _scanning = false;
        }
    }

    private async Task ScanOnceAsync()
    {
        EmptyText.Visibility = Visibility.Collapsed;
        LibTitle.Text = "Пакеты";
        _tileSeq = 0;
        // Скан папок может идти долго (большие диски, медленный USB): говорим, что работаем.
        HealthTitle.Text = "Ищу пакеты…";
        HealthText.Text = "Смотрю папки из настроек и стандартные места на игровых дисках. Ничего не меняю.";
        DiskSub.Text = "ищу пакеты…";
        VerifyAllButton.IsEnabled = false;
        try
        {
            await _lib.ScanAsync();
        }
        catch (Exception ex)
        {
            _log.Add($"[{DateTime.Now:HH:mm:ss}] ✖ Скан не удался: {ex.Message}");
            EmptyText.Text = "Не получилось просмотреть папки с пакетами: " + ex.Message;
            EmptyText.Visibility = Visibility.Visible;
        }

        VerifyAllButton.IsEnabled = _verifyStop is not { IsCancellationRequested: true };
        RefreshSummary();
    }

    private bool PassesFilter(PackageItem p)
    {
        var q = Search.Text.Trim();
        if (q.Length > 0 && p.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0 && p.Path.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        return _filter switch
        {
            "ok" => p.Status == TileStatus.Ok,
            "check" => p.Status == TileStatus.Busy || p.Status == TileStatus.Check && p.NotReady is null,
            "off" => p.Status == TileStatus.Check && p.NotReady is not null,
            "broken" => p.Status == TileStatus.Broken,
            _ => true
        };
    }

    private void BuildChips()
    {
        foreach (var (key, label) in new[] { ("all", "Все"), ("ok", "Готовы"), ("check", "Нужна проверка"), ("off", "Не готовы"), ("broken", "Сломаны") })
        {
            var count = new TextBlock { Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(8, 0, 0, 0) };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var led = ChipLed(key);
            if (led is not null) row.Children.Add(led);
            row.Children.Add(new TextBlock { Text = label });
            row.Children.Add(count);
            var chip = new Button { Style = (Style)FindResource("Chip"), Content = row };
            var k = key;
            chip.Click += (_, _) => { _filter = k; PaintChips(); _tileSeq = 0; _view.Refresh(); UpdateEmpty(); };
            Chips.Children.Add(chip);
            _chips.Add((key, chip, count));
        }

        PaintChips();
    }

    private static FrameworkElement? ChipLed(string key) => key switch
    {
        "ok" => new StatusSun { Status = TileStatus.Ok, Margin = new Thickness(0, 0, 8, 0) },
        "check" or "off" => new StatusSun { Status = TileStatus.Check, Margin = new Thickness(0, 0, 8, 0) },
        "broken" => new StatusSun { Status = TileStatus.Broken, Margin = new Thickness(0, 0, 8, 0) },
        _ => null
    };

    private void PaintChips()
    {
        foreach (var (key, button, _) in _chips)
        {
            var on = key == _filter;
            Ui.PaintSegment(button, on);
        }
    }

    private void RefreshSummary()
    {
        var items = _lib.Items;
        int ok = items.Count(i => i.Status == TileStatus.Ok), broken = items.Count(i => i.Status == TileStatus.Broken), off = items.Count(i => i.Status == TileStatus.Check && i.NotReady is not null), check = items.Count - ok - broken - off;
        foreach (var (key, _, count) in _chips)
        {
            count.Text = (key switch { "ok" => ok, "check" => check, "off" => off, "broken" => broken, _ => items.Count }).ToString();
        }

        var library = _nav.First(n => n.Key == "library");
        library.Badge.Visibility = Visibility.Visible;
        library.Badge.Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E));
        library.BadgeText.Foreground = (Brush)FindResource("Soft");
        library.BadgeText.Text = items.Count.ToString();

        // Здоровье
        HealthSun.Status = broken > 0 ? TileStatus.Broken : check + off > 0 || items.Count == 0 ? TileStatus.Check : TileStatus.Ok;
        if (broken > 0)
        {
            Health.Background = new LinearGradientBrush(Color.FromArgb(0x14, 0xFF, 0x6B, 0x81), Color.FromArgb(0x08, 0xFF, 0xB8, 0x6B), 0);
            Health.BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0x6B, 0x81));
            HealthTitle.Text = $"{Plural(broken, "пакет сломан", "пакета сломаны", "пакетов сломаны")}" + (check > 0 ? $", {Plural(check, "ждёт", "ждут", "ждут", withNumber: true)} проверки" : "");
            HealthText.Text = "Открой сломанный пакет: в карточке написано, что с ним и как починить.";
        }
        else
        {
            Health.Background = (Brush)FindResource("Surface2");
            Health.BorderBrush = (Brush)FindResource("Line");
            HealthTitle.Text = items.Count == 0 ? "Пакетов пока нет" : check > 0 ? $"Сломанных нет, {Plural(check, "пакет ждёт", "пакета ждут", "пакетов ждут")} проверки"
                : off > 0 ? $"Сломанных нет, {Plural(off, "пакет не готов", "пакета не готовы", "пакетов не готовы")} к работе" : "Все пакеты исправны";
            HealthText.Text = check > 0 ? "Проверка только читает пакет и ничего не меняет. Можно запускать в любой момент."
                : off > 0 ? "Открой такой пакет: в карточке написано, подключить его, собрать заново или убрать." : "Проверка ссылок, реестра и Run.bat прошла у всех пакетов.";
        }

        RefreshDisk();
        if (_filter != "all") _view.Refresh();
        UpdateEmpty();
    }

    private void UpdateEmpty()
    {
        if (_lib.Items.Count == 0)
        {
            EmptyText.Text = "Пакетов не нашёл. Первый пакет: перетащи сюда программу, её ярлык или установщик, либо нажми «Портировать программу». Пакеты уже есть — «Добавить папку», где они лежат.";
            EmptyText.Visibility = Visibility.Visible;
        }
        else if (_view.IsEmpty)
        {
            EmptyText.Text = "Под этот фильтр ничего не попало.";
            EmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyText.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshDisk()
    {
        var sized = _lib.Items.Where(i => i.SizeBytes > 0).OrderByDescending(i => i.SizeBytes).ToList();
        var total = sized.Sum(i => i.SizeBytes);
        CountUpTo(total / 1024.0 / 1024 / 1024);

        var drive = _lib.Items.Select(i => Path.GetPathRoot(i.Path)).Where(r => !string.IsNullOrEmpty(r))
            .GroupBy(r => r!, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
        var pending = _lib.Items.Count(i => i.SizeBytes < 0);
        var roots = _lib.Items.Select(i => Path.GetPathRoot(i.Path)?.TrimEnd('\\')).Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList();
        var sub = $"в {Plural(_lib.Items.Count, "пакете", "пакетах", "пакетах")}" + (roots.Count > 1 ? $" на дисках {string.Join(", ", roots)}" : roots.Count == 1 ? $" на диске {roots[0]}" : "");
        try
        {
            if (drive is not null)
            {
                var info = new DriveInfo(drive);
                if (info.IsReady) sub += $", свободно на {drive.TrimEnd('\\')} {PackageItem.FormatSize(info.AvailableFreeSpace)} из {PackageItem.FormatSize(info.TotalSize)}";
            }
        }
        catch
        {
            // диск отвалился посреди работы — просто без цифр свободного места
        }

        DiskSub.Text = pending > 0 ? sub + $" (ещё считаю: {pending})" : sub;

        Segs.Children.Clear();
        Segs.ColumnDefinitions.Clear();
        if (total <= 0) return;
        Color[] ramp = [Color.FromRgb(0xFF, 0xC6, 0x7A), Color.FromRgb(0xFF, 0x9A, 0x84), Color.FromRgb(0xFF, 0x7A, 0x8A), Color.FromRgb(0xE0, 0x7A, 0xB8), Color.FromRgb(0xB4, 0x8C, 0xFF), Color.FromRgb(0x8E, 0x8C, 0xE8)];
        for (var i = 0; i < sized.Count; i++)
        {
            var item = sized[i];
            Segs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(item.SizeBytes, GridUnitType.Star), MinWidth = 18 });
            Brush fill = item.Status == TileStatus.Broken
                ? new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(4, 4), SpreadMethod = GradientSpreadMethod.Repeat, GradientStops = { new GradientStop(Color.FromRgb(0xFF, 0x6B, 0x81), 0), new GradientStop(Color.FromRgb(0xFF, 0x6B, 0x81), 0.5), new GradientStop(Color.FromRgb(0x3A, 0x1A, 0x22), 0.5), new GradientStop(Color.FromRgb(0x3A, 0x1A, 0x22), 1) } }
                : new SolidColorBrush(ramp[i % ramp.Length]);
            var seg = new Border { CornerRadius = new CornerRadius(5), Background = fill, Margin = new Thickness(0, 0, 3, 0), RenderTransformOrigin = new Point(0, 0.5), RenderTransform = new ScaleTransform(1, 1) };
            var button = new Button { Style = (Style)FindResource("Bare"), Content = seg, ToolTip = $"{item.Name}, {item.SizeText}" };
            var it = item;
            button.MouseEnter += (_, _) => { SegLabel.Text = $"{it.Name}, {it.SizeText}"; ((ScaleTransform)seg.RenderTransform).ScaleY = 1.12; seg.Opacity = 0.85; };
            button.MouseLeave += (_, _) => { SegLabel.Text = ""; ((ScaleTransform)seg.RenderTransform).ScaleY = 1; seg.Opacity = 1; };
            button.Click += (_, _) => OpenDrawer(it);
            Grid.SetColumn(button, i);
            Segs.Children.Add(button);
            if (!_segsGrown && Motion.On && pending == 0)
            {
                seg.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(900)) { BeginTime = TimeSpan.FromMilliseconds(i * 45), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
        }

        if (pending == 0) _segsGrown = true;
    }

    // Счётчик ГБ докручивается до нового значения, а не прыгает.
    private void CountUpTo(double target)
    {
        _countUp?.Stop();
        var from = _diskShown;
        if (!Motion.On || Math.Abs(target - from) < 0.05)
        {
            _diskShown = target;
            DiskBig.Text = FormatGb(target);
            return;
        }

        var started = DateTime.UtcNow;
        _countUp = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _countUp.Tick += (_, _) =>
        {
            var k = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / 900);
            _diskShown = from + (target - from) * (1 - Math.Pow(1 - k, 4));
            DiskBig.Text = FormatGb(_diskShown);
            if (k >= 1) _countUp?.Stop();
        };
        _countUp.Start();
    }

    private static string FormatGb(double gb) => gb >= 10 ? $"{gb:0} ГБ" : $"{gb:0.0} ГБ";

    private static string Plural(int n, string one, string few, string many, bool withNumber = true)
    {
        var m10 = n % 10; var m100 = n % 100;
        var word = m10 == 1 && m100 != 11 ? one : m10 is >= 2 and <= 4 && (m100 < 12 || m100 > 14) ? few : many;
        return withNumber ? $"{n} {word}" : word;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _tileSeq = 0;
        _view.Refresh();
        UpdateEmpty();
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await RescanAsync();

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Где лежат пакеты? Например D:\\Programs" };
        if (dialog.ShowDialog(this) != true) return;
        var folder = dialog.FolderName;
        if (!_lib.Settings.CatalogRoots.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            _lib.Settings.CatalogRoots.Add(folder);
            _lib.Settings.Save();
            if (_lib.Settings.LastSaveError is { } err) _log.Add($"[{DateTime.Now:HH:mm:ss}] ⚠ Папку не удалось запомнить: {err}");
        }

        await RescanAsync();
    }

    // Пока проверка идёт, эта же кнопка её останавливает.
    private async void VerifyAll_Click(object sender, RoutedEventArgs e)
    {
        if (_verifyStop is { } running)
        {
            StopVerify(running);
            return;
        }

        using var stop = new CancellationTokenSource();
        if (!OperationGate.TryEnter("проверяю пакеты", () => StopVerify(stop), "Линкер допроверит текущий пакет и закроется сам. Проверка ничего не меняет."))
        {
            Ui.Tell(this, "Идёт другая операция", $"Сейчас выполняется: {OperationGate.What}. Дождись конца и повтори.");
            return;
        }

        _verifyStop = stop;
        VerifyAllButton.Content = "Остановить";
        var all = _lib.Items.ToList();
        var done = 0;
        try
        {
            foreach (var item in all)
            {
                if (stop.IsCancellationRequested) break;
                OperationGate.Report($"{done + 1} из {all.Count}: {item.Name}");
                HealthTitle.Text = $"Проверяю {done + 1} из {all.Count}: {item.Name}";
                await _lib.VerifyAsync(item);
                if (_selected == item) _card.Refresh();
                done++;
            }
        }
        finally
        {
            _verifyStop = null;
            OperationGate.Leave();
            VerifyAllButton.Content = "Проверить все пакеты";
            VerifyAllButton.IsEnabled = true;
            RefreshSummary();
        }

        if (done < all.Count) Toast.Show("Проверка остановлена", $"Проверено {done} из {all.Count}.", "Line", "Хорошо", () => { }, 6);
    }

    private void StopVerify(CancellationTokenSource stop)
    {
        stop.Cancel();
        VerifyAllButton.IsEnabled = false;
        VerifyAllButton.Content = "Останавливаюсь…";
    }

    // ───────────── плитки ─────────────

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PackageItem item }) OpenDrawer(item);
    }

    // Иконка папки на плитке: Проводник сразу, карточку не открываем.
    private void TileFolder_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: PackageItem item }) _card.OpenInExplorer(item.Path);
    }

    // Плитки появляются лесенкой: каждая следующая на 40 мс позже, с подъёмом и проявлением.
    private void Card_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Grid card || !Motion.On) return;
        var delay = TimeSpan.FromMilliseconds(Math.Min(_tileSeq++, 24) * 40);
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        card.Opacity = 0;
        card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(500)) { BeginTime = delay });
        Shift(card).BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(600)) { BeginTime = delay, EasingFunction = ease });
    }

    private void Card_MouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Grid card || card.Children[1] is not Border spot) return;
        var p = e.GetPosition(card);
        if (spot.Background is RadialGradientBrush { IsFrozen: true } shared)
        {
            spot.Background = shared.Clone();
        }

        if (spot.Background is RadialGradientBrush brush)
        {
            var c = new Point(p.X / Math.Max(1, card.ActualWidth), p.Y / Math.Max(1, card.ActualHeight));
            brush.Center = c;
            brush.GradientOrigin = c;
        }

        if (spot.Opacity < 1)
        {
            spot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(250)));
            Shift(card).BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-2, TimeSpan.FromMilliseconds(200)));
        }
    }

    private void Card_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Grid card || card.Children[1] is not Border spot) return;
        spot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(300)));
        Shift(card).BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(250)));
    }

    // Трансформ и кисти из шаблона общие и заморожены: анимировать можно только свою копию.
    private static TranslateTransform Shift(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform { IsFrozen: false } own) return own;
        var fresh = new TranslateTransform();
        element.RenderTransform = fresh;
        return fresh;
    }

    // ───────────── карточка пакета ─────────────

    private void OpenDrawer(PackageItem item)
    {
        if (_selected is not null) _selected.PropertyChanged -= SelectedChanged;
        _selected = item;
        item.PropertyChanged += SelectedChanged;
        _card.Show(item);
        DrawerHost.Visibility = Visibility.Visible;
        if (!Motion.On) return;
        DrawerBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        DrawerShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(70, 0, TimeSpan.FromMilliseconds(380)) { EasingFunction = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut } });
        Drawer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
    }

    // false — карточка осталась открытой: сохраняет галочки или оператор передумал.
    private bool CloseDrawer()
    {
        if (DrawerHost.Visibility != Visibility.Visible) return true;
        if (_card.HasUnsavedGames && OperationGate.Busy)
        {
            // Сохранить поверх идущей операции нельзя, а молча выбросить галочки — тем более.
            if (!Ui.Confirm(this, "Галочки не сохранены",
                    "Ты поменял, какие игры включены в пакет, а сейчас идёт другая операция — сохранить можно после неё. Закрыть карточку без сохранения?", "Закрыть", "Вернуться")) return false;
        }
        else if (_card.HasUnsavedGames && Ui.Confirm(this, "Галочки не сохранены",
                "Ты поменял, какие игры включены в пакет. Сохранить?", "Сохранить", "Не сохранять", defaultYes: true))
        {
            // Карточка остаётся открытой: видно, чем кончилось сохранение.
            _ = _card.SaveGamesAsync();
            return false;
        }

        _card.DropUnsavedGames();
        // Операция в карточке идёт в фоне и закончится сама; карточку можно закрыть,
        // вывод останется в «Журнале».
        _card.Leave();
        DrawerHost.Visibility = Visibility.Collapsed;
        if (_selected is not null) _selected.PropertyChanged -= SelectedChanged;
        _selected = null;
        return true;
    }

    // Манифест и размер дочитываются в фоне: карточка обновляется, пока открыта.
    private void SelectedChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is PackageItem item && item == _selected) _card.Refresh();
    }

    private void DrawerBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => CloseDrawer();

    // Бейдж «Журнал» в меню: сколько ошибок за сессию (розовым), чтобы их было видно из любого раздела.
    private void PaintJournalBadge()
    {
        var journal = _nav.FirstOrDefault(n => n.Key == "journal");
        if (journal.Badge is null) return;
        journal.Badge.Visibility = _log.Errors > 0 ? Visibility.Visible : Visibility.Collapsed;
        journal.Badge.Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0x6B, 0x81));
        journal.BadgeText.Foreground = (Brush)FindResource("Rose");
        journal.BadgeText.Text = _log.Errors.ToString();
        journal.Badge.ToolTip = $"Ошибок в журнале этой сессии: {_log.Errors}";
    }
}

static class AutomationPropertiesHelper
{
    public static void SetName(DependencyObject element, string name) => System.Windows.Automation.AutomationProperties.SetName(element, name);
}
