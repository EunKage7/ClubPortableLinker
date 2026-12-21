namespace ClubPortableLinker.Wpf;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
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
    private Form1? _legacy;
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
        _create.PackageBuilt += async folder => { await RescanAsync(); OpenInApply(folder); };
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
        GamesHost.Content = _games;
        Closing += OnClosingWindow;

        BuildNav();
        BuildChips();
        ShowAdminState();
        PortButton.BorderBrush = BeamBrush(3.2);
        ZakatBeam.Background = BeamBrush(7);
        SourceInitialized += (_, _) => UseDarkTitleBar();
        Loaded += async (_, _) =>
        {
            Starfield.Fill(Stars, 70, Math.Max(ActualWidth, 1440), Math.Max(ActualHeight, 920), seed: 4);
            NavSun.Rise(0, 1, 1400, 300);
            await RescanAsync();
            _firstScan.TrySetResult();
        };
        KeyDown += OnKeyDown;
        ZakatButton.MouseEnter += (_, _) => { NavSun.Rise(NavSun.Lift, 1.18, 500); ZakatHint.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD3, 0xA1)); };
        ZakatButton.MouseLeave += (_, _) => { NavSun.Rise(NavSun.Lift, 1, 500); ZakatHint.Foreground = (Brush)FindResource("Mist"); };
    }

    // ───────────── оболочка ─────────────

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
        LegacyView.Visibility = Visibility.Collapsed;
        if (key == "launchers") _ = _launchers.EnsureScannedAsync();
        else if (key == "games") _games.RefreshPackages();
        else if (key == "health") _maintenance.OnShown();
        else if (key == "journal") _journal.OnShown();

        var shown = key switch { "library" => (FrameworkElement)LibraryView, "journal" => JournalHost, "health" => MaintenanceHost, "create" => CreateHost, "apply" => ApplyHost, "launchers" => LaunchersHost, "games" => GamesHost, "guide" => GuideHost, _ => LegacyView };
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
            rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(seconds)) { RepeatBehavior = RepeatBehavior.Forever });
        }

        return brush;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // Тёмная системная рамка окна (Windows 10 2004+ / 11). Своя рамка не рисуется: снап,
    // доступность и масштаб остаются системными.
    private void UseDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var on = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
        }
        catch
        {
            // старая Windows — останется светлая рамка, не страшно
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (AboutHost.Visibility == Visibility.Visible) { AboutHost.Visibility = Visibility.Collapsed; e.Handled = true; }
            else if (DrawerHost.Visibility == Visibility.Visible) { CloseDrawer(); e.Handled = true; }
        }
        else if (e.Key == Key.F1)
        {
            Help_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    // ───────────── прежнее окно ─────────────

    private Form1 Legacy()
    {
        if (_legacy is null || _legacy.IsDisposed)
        {
            _legacy = new Form1();
        }

        _legacy.Show();
        if (_legacy.WindowState == System.Windows.Forms.FormWindowState.Minimized)
        {
            _legacy.WindowState = System.Windows.Forms.FormWindowState.Normal;
        }

        _legacy.Activate();
        return _legacy;
    }

    private void Legacy_Click(object sender, RoutedEventArgs e) => Legacy();

    // Справка — раздел нового окна (GUIDE.md + «Если что-то пошло не так»), а не окно старого.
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
        CloseDrawer();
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
            if (report.PackageFolder is not null) await RescanAsync();
        };
        return wizard;
    }

    // Закрытие окна посреди мастера: спросить, остановить между этапами.
    private void OnClosingWindow(object? sender, CancelEventArgs e)
    {
        if (!_wizard.ConfirmStop())
        {
            e.Cancel = true;
            return;
        }

        // Сборка, применение, откат или ZIP идут в фоне: закрытие оборвало бы перенос на
        // середине (данные между старым путём и пакетом, ссылки ещё нет). Мастер уже спрошен выше.
        if (OperationGate.Busy && !_wizard.IsBusy)
        {
            e.Cancel = true;
            Ui.Tell(this, "Идёт работа — закрывать нельзя",
                $"Сейчас выполняется: {OperationGate.What}\n\nЗакрытие окна прервёт операцию на середине — данные могут остаться между старым путём и пакетом. Дождись строки «Готово» в журнале.");
        }
    }

    // Для снимка окна: открыть карточку первого пакета или визитку без мыши.
    internal void ShowForShot(string what)
    {
        if (what == "drawer" && _lib.Items.FirstOrDefault() is { } first) OpenDrawer(first);
        else if (what == "about") Zakat_Click(this, new RoutedEventArgs());
        else if (what is "health" or "launchers" or "journal" or "wizard" or "games" or "create" or "apply") ShowSection(what);
        else if (what.StartsWith("games:", StringComparison.Ordinal)) { ShowSection("games"); _ = _games.SelectAsync(what["games:".Length..]); }
        else if (what.StartsWith("launchers-open:", StringComparison.Ordinal)) { ShowSection("launchers"); _launchers.ExpandForShot(what["launchers-open:".Length..]); }
        else if (what == "guide") OpenGuide();
        else if (what is "folder" or "installer") { ShowSection("create"); _create.Prepare(null, what); }
        else if (what == "apply-first" && _lib.Items.FirstOrDefault() is { } pkg) OpenInApply(pkg.Path);    }

    private void Zakat_Click(object sender, RoutedEventArgs e)
    {
        AboutHost.Visibility = Visibility.Visible;
        About.Play();
    }

    private void About_CloseRequested(object? sender, EventArgs e) => AboutHost.Visibility = Visibility.Collapsed;

    private void AboutBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => AboutHost.Visibility = Visibility.Collapsed;

    // ───────────── библиотека ─────────────

    private async Task RescanAsync()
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

        VerifyAllButton.IsEnabled = true;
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
            "check" => p.Status is TileStatus.Check or TileStatus.Busy,
            "broken" => p.Status == TileStatus.Broken,
            _ => true
        };
    }

    private void BuildChips()
    {
        foreach (var (key, label) in new[] { ("all", "Все"), ("ok", "Готовы"), ("check", "Нужна проверка"), ("broken", "Сломаны") })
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

    private FrameworkElement? ChipLed(string key)
    {
        var m = new Thickness(0, 0, 8, 0);
        return key switch
        {
            "ok" => new Shapes.Ellipse { Width = 8, Height = 8, Fill = (Brush)FindResource("Text"), Margin = m, VerticalAlignment = VerticalAlignment.Center },
            "check" => new Shapes.Ellipse { Width = 8, Height = 8, Stroke = (Brush)FindResource("Amber"), StrokeThickness = 1.5, Margin = m, VerticalAlignment = VerticalAlignment.Center },
            "broken" => new Shapes.Rectangle { Width = 7, Height = 7, Fill = (Brush)FindResource("Rose"), Margin = m, VerticalAlignment = VerticalAlignment.Center, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(45) },
            _ => null
        };
    }

    private void PaintChips()
    {
        foreach (var (key, button, _) in _chips)
        {
            var on = key == _filter;
            button.Background = on ? new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E)) : Brushes.Transparent;
            button.BorderBrush = on ? new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x60)) : (Brush)FindResource("Line");
        }
    }

    private void RefreshSummary()
    {
        var items = _lib.Items;
        int ok = items.Count(i => i.Status == TileStatus.Ok), broken = items.Count(i => i.Status == TileStatus.Broken), check = items.Count - ok - broken;
        foreach (var (key, _, count) in _chips)
        {
            count.Text = (key switch { "ok" => ok, "check" => check, "broken" => broken, _ => items.Count }).ToString();
        }

        var library = _nav.First(n => n.Key == "library");
        library.Badge.Visibility = Visibility.Visible;
        library.Badge.Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E));
        library.BadgeText.Foreground = (Brush)FindResource("Soft");
        library.BadgeText.Text = items.Count.ToString();

        // Здоровье
        if (broken > 0)
        {
            Health.Background = new LinearGradientBrush(Color.FromArgb(0x14, 0xFF, 0x6B, 0x81), Color.FromArgb(0x08, 0xFF, 0xB8, 0x6B), 0);
            Health.BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0x6B, 0x81));
            HealthLed.Background = (Brush)FindResource("Rose");
            HealthLed.CornerRadius = new CornerRadius(2);
            HealthLed.RenderTransform = new RotateTransform(45);
            HealthTitle.Text = $"{Plural(broken, "пакет сломан", "пакета сломаны", "пакетов сломаны")}" + (check > 0 ? $", {Plural(check, "ждёт", "ждут", "ждут", withNumber: true)} проверки" : "");
            HealthText.Text = "Открой сломанный пакет: в карточке написано, что с ним и как починить.";
        }
        else
        {
            Health.Background = (Brush)FindResource("Surface2");
            Health.BorderBrush = (Brush)FindResource("Line");
            HealthLed.Background = check > 0 ? Brushes.Transparent : (Brush)FindResource("Text");
            HealthLed.BorderBrush = (Brush)FindResource("Amber");
            HealthLed.BorderThickness = new Thickness(check > 0 ? 1.5 : 0);
            HealthLed.CornerRadius = new CornerRadius(5);
            HealthLed.RenderTransform = null;
            HealthTitle.Text = items.Count == 0 ? "Пакетов пока нет" : check > 0 ? $"Сломанных нет, {Plural(check, "пакет ждёт", "пакета ждут", "пакетов ждут")} проверки" : "Все пакеты исправны";
            HealthText.Text = check > 0 ? "Проверка только читает пакет и ничего не меняет. Можно запускать в любой момент." : "Проверка ссылок, реестра и Run.bat прошла у всех пакетов.";
        }

        RefreshDisk();
        if (_filter != "all") _view.Refresh();
        UpdateEmpty();
    }

    private void UpdateEmpty()
    {
        if (_lib.Items.Count == 0)
        {
            EmptyText.Text = "Пакетов не нашёл. Нажми «Добавить папку» и укажи, где лежат пакеты, например D:\\Programs.";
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
        var sub = $"занимают {Plural(_lib.Items.Count, "пакет", "пакета", "пакетов")}";
        try
        {
            if (drive is not null)
            {
                var info = new DriveInfo(drive);
                if (info.IsReady) sub += $" на диске {drive.TrimEnd('\\')}, свободно {PackageItem.FormatSize(info.AvailableFreeSpace)} из {PackageItem.FormatSize(info.TotalSize)}";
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

    private async void VerifyAll_Click(object sender, RoutedEventArgs e)
    {
        var all = _lib.Items.ToList();
        VerifyAllButton.IsEnabled = false;
        try
        {
            for (var i = 0; i < all.Count; i++)
            {
                VerifyAllButton.Content = $"Проверяю {i + 1} из {all.Count}…";
                await _lib.VerifyAsync(all[i]);
                if (_selected == all[i]) FillDrawer(all[i]);
            }
        }
        finally
        {
            VerifyAllButton.Content = "Проверить все пакеты";
            VerifyAllButton.IsEnabled = true;
        }
    }

    // ───────────── плитки ─────────────

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PackageItem item }) OpenDrawer(item);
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
        FillDrawer(item);
        DrawerHost.Visibility = Visibility.Visible;
        if (!Motion.On) return;
        DrawerBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        DrawerShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(70, 0, TimeSpan.FromMilliseconds(380)) { EasingFunction = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut } });
        Drawer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
    }

    private void CloseDrawer()
    {
        DrawerHost.Visibility = Visibility.Collapsed;
        if (_selected is not null) _selected.PropertyChanged -= SelectedChanged;
        _selected = null;
    }

    // Манифест и размер дочитываются в фоне: карточка обновляется, пока открыта.
    private void SelectedChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is PackageItem item && item == _selected) FillDrawer(item);
    }

    private void CloseDrawer_Click(object sender, RoutedEventArgs e) => CloseDrawer();

    private void DrawerBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => CloseDrawer();

    private void FillDrawer(PackageItem item)
    {
        DIcon.Background = item.IconBrush;
        DMono.Text = item.Mono;
        DName.Text = item.Name;
        DSub.Text = $"{item.ModeLabel}, {item.Path}";
        DStatus.Text = item.StatusLabel;
        DExplain.Text = item.LoadError is null ? item.Explain : "Манифест пакета не читается: " + item.LoadError;
        DChecked.Text = "Проверка: " + item.CheckedText;
        (DState.Background, DState.BorderBrush, DStatus.Foreground) = item.Status switch
        {
            TileStatus.Broken => ((Brush)new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0x6B, 0x81)), (Brush)FindResource("Rose"), (Brush)FindResource("Rose")),
            TileStatus.Check => (new SolidColorBrush(Color.FromArgb(0x0A, 0xFF, 0xB8, 0x6B)), (Brush)FindResource("Amber"), (Brush)FindResource("Amber")),
            TileStatus.Busy => (new SolidColorBrush(Color.FromArgb(0x12, 0xB4, 0x8C, 0xFF)), (Brush)FindResource("Violet"), (Brush)FindResource("Violet")),
            _ => ((Brush)FindResource("Surface2"), (Brush)FindResource("Line"), (Brush)FindResource("Text"))
        };
        DVerify.IsEnabled = item.Status != TileStatus.Busy;
        DVerify.Content = item.Status == TileStatus.Busy ? "Проверяю…" : "Проверить пакет";

        var issues = new List<Tuple<string, string, Brush>>();
        if (item.LastReport is null)
        {
            issues.Add(Tuple.Create("·", "В этой сессии пакет ещё не проверяли. Проверка только читает пакет и ничего не меняет.", (Brush)FindResource("Muted")));
        }
        else if (item.LastReport.Issues.Count == 0)
        {
            issues.Add(Tuple.Create("✓", "Проблем нет: ссылки, реестр, Run.bat и Stop.bat на месте.", (Brush)FindResource("Text")));
        }
        else
        {
            foreach (var issue in item.LastReport.Issues.Take(30))
            {
                var (glyph, brush) = issue.Severity.ToLowerInvariant() switch
                {
                    "error" => ("×", (Brush)FindResource("Rose")),
                    "warning" => ("!", (Brush)FindResource("Amber")),
                    "pending" => ("…", (Brush)FindResource("Violet")),
                    _ => ("·", (Brush)FindResource("Muted"))
                };
                issues.Add(Tuple.Create(glyph, issue.Message, brush));
            }
        }

        DIssues.ItemsSource = issues;
        DLinks.ItemsSource = DescribeLinks(item);
    }

    // Состояние ссылок на этом ПК: только чтение атрибутов, внутрь junction не заходим.
    private List<Tuple<string, string, string, Brush>> DescribeLinks(PackageItem item)
    {
        var list = new List<Tuple<string, string, string, Brush>>();
        if (item.Profile is null) return list;
        foreach (var link in item.Profile.AllLinks().Take(20))
        {
            string source, target;
            try
            {
                source = PathTokens.Expand(link.Source, item.Profile);
                target = PathTokens.Expand(link.Target, item.Profile);
            }
            catch
            {
                source = link.Source;
                target = link.Target;
            }

            string state; Brush brush;
            try
            {
                var info = new DirectoryInfo(source);
                if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)) { state = "на месте"; brush = (Brush)FindResource("Text"); }
                else if (info.Exists) { state = "папка, не ссылка"; brush = (Brush)FindResource("Amber"); }
                else if (File.Exists(source)) { state = "файл"; brush = (Brush)FindResource("Muted"); }
                else { state = item.Status == TileStatus.Check ? "не применена" : "нет ссылки"; brush = item.Status == TileStatus.Check ? (Brush)FindResource("Ash") : (Brush)FindResource("Rose"); }
            }
            catch
            {
                state = "нет доступа"; brush = (Brush)FindResource("Ash");
            }

            list.Add(Tuple.Create(source, target, state, brush));
        }

        return list;
    }

    private async void DVerify_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } item) return;
        FillDrawer(item);
        DVerify.IsEnabled = false;
        DVerify.Content = "Проверяю…";
        await _lib.VerifyAsync(item);
        if (_selected == item) FillDrawer(item);
    }

    private void DOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is { } item) OpenInExplorer(item.Path);
    }

    private void DOpenReg_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } item) return;
        var reg = Path.Combine(item.Path, ConfigStore.PortableDirectoryName, "Registry");
        OpenInExplorer(Directory.Exists(reg) ? reg : item.Path);
    }

    // Все действия с пакетом (применить, ссылки, реестр, ZIP, ярлык, вернуть как было) — в
    // «Применить / Проверить» нового окна, а не в прежнем.
    private void DLegacy_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is { } item) OpenInApply(item.Path);
    }

    // «Игры и reg» пакета: раздел нового окна с уже выбранным пакетом.
    private async void DGames_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } item) return;
        CloseDrawer();
        ShowSection("games");
        await _games.SelectAsync(item.Path);
    }

    private void OpenInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Add($"[{DateTime.Now:HH:mm:ss}] ✖ Не открылась папка {path}: {ex.Message}");
        }
    }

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
