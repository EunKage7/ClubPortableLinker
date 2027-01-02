namespace ClubPortableLinker.Wpf;

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

// Карточка пакета: всё, что можно сделать с одним пакетом, без ухода из библиотеки.
// Три вкладки:
//   Обзор        — проверка, хватит ли пакету чистого ПК, ссылки на C:, репетиция, история;
//   Игры и reg   — игры платформы с галочками, поиск и захват reg игр, ручное добавление игры;
//   Все действия — безопасные (план, папки, ZIP, ярлык, Run/Stop) и меняющие этот ПК (применить,
//                  ссылки, реестр, Run.bat, правила профиля, вернуть на C:, починка).
// Логика — те же вызовы движка, что у CLI; здесь только кнопки, подтверждения
// и вывод. Одна операция за раз: вторая кнопка во время работы ничего не запускает.
public sealed class PackageCard : UserControl
{
    private readonly Library _lib;
    private readonly ObservableCollection<OutLine> _out = [];
    private readonly Grid _overlay = new() { Visibility = Visibility.Collapsed };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    // шапка и состояние
    private readonly Border _icon = new() { Width = 56, Height = 56, CornerRadius = new CornerRadius(16), BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1) };
    private readonly TextBlock _mono = new() { FontWeight = FontWeights.Bold, FontSize = 20, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _name = new() { FontSize = 22, FontWeight = FontWeights.Bold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _sub = new();
    private readonly Border _state = new() { CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 14, 16, 14), Margin = new Thickness(0, 18, 0, 0), BorderThickness = new Thickness(1) };
    private readonly TextBlock _status = new() { FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _explain = new() { FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _checked = new() { FontSize = 12, Margin = new Thickness(0, 6, 0, 0) };
    private readonly WrapPanel _variants = new() { Margin = new Thickness(0, 12, 0, 0) };
    private readonly StackPanel _fix = new() { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock _fixText = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap };

    private readonly StatusSun _sun = new() { Width = 36, Height = 16.5, Margin = new Thickness(0, 0, 10, 0) };

    // вкладки
    private readonly List<(string Key, Button Button)> _tabs = [];
    private readonly Dictionary<string, StackPanel> _pages = [];

    // ход операции
    private readonly Border _busyBox = new() { CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 16, 0, 0), BorderThickness = new Thickness(1), Visibility = Visibility.Collapsed };
    private readonly TextBlock _busyTitle = new() { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _busyNote = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly Button _busyCancel = new() { Content = "Отменить", Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, ToolTip = "Остановить и вернуть снятые ссылки и реестр на место" };
    private PackageItem? _busyItem;
    private readonly ProgressBar _busyBar = new() { Height = 4, Margin = new Thickness(0, 10, 0, 0), IsIndeterminate = true, BorderThickness = new Thickness(0) };
    private readonly ItemsControl _outList = new();
    private readonly Border _outBox = new() { CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 10, 0, 0), BorderThickness = new Thickness(1), Visibility = Visibility.Collapsed, MaxHeight = 300 };

    // Обзор
    private readonly Button _verify = new() { Content = "Проверить пакет", FontSize = 16, Padding = new Thickness(16), HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly StackPanel _issues = new();
    private readonly StackPanel _links = new();
    private bool _plugIn, _allLinks;
    private int _visit; // меняется при каждом открытии и закрытии карточки
    private (AppProfile Profile, object? Report)? _cablesOf;
    private List<Cable>? _cables;

    // Игры и reg
    private readonly StackPanel _games = new();
    private readonly Dictionary<string, (bool Ok, string Text)> _verdicts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _missing = []; // лаунчер эти игры знает, а в пакете их нет
    private readonly TextBox _gameName = new();
    private readonly TextBox _gameFolder = new();
    private readonly Button _step2 = new();
    private RegistryKeySnapshot? _snapshot;

    private readonly List<(Button Button, bool NeedsAdmin)> _actions = [];
    private PackageItem? _item;
    private PortableConfig? _config;
    private AppProfile? _profile;
    private string? _loadError;
    private bool _busy;
    // Галочки игр, которые поставили, но ещё не сохранили: (сборка, игра) → включена. Отдельно от
    // манифеста: перечитывание их не теряет, а захват reg не записывает раньше «Сохранить».
    private readonly Dictionary<(string Profile, string Game), bool> _checks = [];
    private Button? _save;
    private TaskCompletionSource<bool>? _answer;

    public PackageCard(Library lib)
    {
        _lib = lib;
        _sub.Style = Res<Style>("PathText");
        _explain.Foreground = Res<Brush>("Soft");
        _checked.Foreground = Res<Brush>("Ash");
        _busyNote.Foreground = Res<Brush>("Muted");
        _busyBar.Foreground = Res<Brush>("Violet");
        _busyBar.Background = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x26));
        _busyBox.Background = new SolidColorBrush(Color.FromArgb(0x12, 0xB4, 0x8C, 0xFF));
        _busyBox.BorderBrush = Res<Brush>("Violet");
        _outBox.Background = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x12));
        _outBox.BorderBrush = Res<Brush>("Line");
        _verify.Style = Res<Style>("Primary");
        _verify.Click += async (_, _) => await VerifyAsync();

        var page = new StackPanel { Margin = new Thickness(24) };

        // шапка
        _icon.Child = _mono;
        var close = new Button { Width = 40, Height = 40, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, ToolTip = "Закрыть (Esc)" };
        close.Content = new System.Windows.Shapes.Path { Data = Geometry.Parse("M6,6 L18,18 M18,6 L6,18"), Stroke = Res<Brush>("Text"), StrokeThickness = 2.2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Width = 14, Height = 14, Stretch = Stretch.Uniform };
        System.Windows.Automation.AutomationProperties.SetName(close, "Закрыть карточку");
        close.Click += (_, _) => CloseRequested?.Invoke();
        var head = new DockPanel();
        head.Children.Add(_icon);
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        head.Children.Add(new StackPanel { Margin = new Thickness(14, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center, Children = { _name, _sub } });
        page.Children.Add(head);

        // Готовая починка прямо под статусом: для поломок, у которых есть одна понятная кнопка.
        _fixText.Foreground = Res<Brush>("Soft");
        var fixButton = Act("Принять изменения", "Запомнить пакет таким, какой он сейчас.", ResealAsync, primary: true);
        fixButton.HorizontalAlignment = HorizontalAlignment.Left;
        fixButton.Margin = new Thickness(0, 8, 0, 0);
        _fix.Children.Add(_fixText);
        _fix.Children.Add(fixButton);
        _state.Child = new StackPanel { Children = { new StackPanel { Orientation = Orientation.Horizontal, Children = { _sun, _status } }, _explain, _checked, _fix } };
        page.Children.Add(_state);
        page.Children.Add(_variants);

        // вкладки
        var tabs = new Border { Background = Res<Brush>("Surface"), BorderBrush = Res<Brush>("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(4), Margin = new Thickness(0, 16, 0, 0) };
        var tabRow = new UniformGrid { Rows = 1 };
        foreach (var (key, label) in new[] { ("overview", "Обзор"), ("games", "Игры и reg"), ("actions", "Все действия") })
        {
            var b = new Button { Content = label, Style = Res<Style>("Ghost"), BorderThickness = new Thickness(0), Padding = new Thickness(10, 9, 10, 9), HorizontalContentAlignment = HorizontalAlignment.Center };
            var k = key;
            b.Click += (_, _) => ShowTab(k);
            tabRow.Children.Add(b);
            _tabs.Add((key, b));
        }

        tabs.Child = tabRow;
        page.Children.Add(tabs);

        // ход операции и её вывод — общие для всех вкладок, сразу под вкладками
        _busyCancel.Style = Res<Style>("Ghost");
        _busyCancel.Click += (_, _) => OperationGate.Cancel?.Invoke();
        DockPanel.SetDock(_busyCancel, Dock.Right);
        var busyHead = new DockPanel { Children = { _busyCancel, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _busyTitle, _busyNote } } } };
        _busyBox.Child = new StackPanel { Children = { busyHead, _busyBar } };
        page.Children.Add(_busyBox);
        _outList.ItemsSource = _out;
        _outList.ItemTemplate = OutTemplate();
        var outHead = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var clear = new Button { Content = "Скрыть", Style = Res<Style>("Ghost"), Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
        clear.Click += (_, _) => { _out.Clear(); _outBox.Visibility = Visibility.Collapsed; };
        DockPanel.SetDock(clear, Dock.Right);
        outHead.Children.Add(clear);
        outHead.Children.Add(new TextBlock { Text = "Вывод операции (полностью — в «Журнале»)", Foreground = Res<Brush>("Ash"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        _outBox.Child = new DockPanel { Children = { outHead, new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _outList } } };
        DockPanel.SetDock(outHead, Dock.Top);
        page.Children.Add(_outBox);

        _pages["overview"] = BuildOverview();
        _pages["games"] = BuildGames();
        _pages["actions"] = BuildActions();
        foreach (var p in _pages.Values) page.Children.Add(p);

        _scroll.Content = page;
        var root = new Grid();
        root.Children.Add(_scroll);
        root.Children.Add(_overlay);
        Content = root;
        ShowTab("overview");
    }

    public event Action? CloseRequested;

    public event Action<string>? Logged;


    internal static bool IsAdmin { get; } = DetectAdmin();


    // Галочки игр сняты или поставлены, но «Сохранить галочки» ещё не нажато.
    public bool HasUnsavedGames => _config?.Profiles.Any(HasUnsaved) == true;

    private bool HasUnsaved(AppProfile p) => p.Games.Any(g => IsOn(p, g) != g.Enabled);

    private bool IsOn(AppProfile p, GameModule g) => _checks.GetValueOrDefault((p.Name, g.Name), g.Enabled);

    // Закрыли карточку с «Не сохранять»: возвращаем то, что записано в пакете.
    public void DropUnsavedGames()
    {
        _checks.Clear();
        PaintSave();
    }

    private void PaintSave()
    {
        if (_save is null) return;
        ((TextBlock)_save.Content).Text = HasUnsavedGames ? "Сохранить галочки •" : "Сохранить галочки";
        _save.BorderBrush = HasUnsavedGames ? Res<Brush>("Amber") : new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x37));
    }

    // ───────────── открыть / обновить ─────────────

    public void Show(PackageItem item)
    {
        var same = ReferenceEquals(item, _item);
        _item = item;
        _lib.RefreshMarks();
        if (!same)
        {
            _profile = null;
            _out.Clear();
            _outBox.Visibility = Visibility.Collapsed;
            _verdicts.Clear();
            _missing.Clear();
            _checks.Clear();
            _snapshot = null;
            _gameName.Text = "";
            _gameFolder.Text = "";
            ShowTab("overview");
            _scroll.ScrollToTop();
            _allLinks = false;
        }

        _visit++;
        _plugIn = true;
        LoadConfig();
        Refresh();
    }

    // Карточку закрыли: вопрос снимается ответом «нет», а длинное действие, которое собиралось что-то
    // спросить, дальше не идёт. Иначе вопрос про один пакет всплыл бы на карточке другого.
    public void Leave()
    {
        _visit++;
        HandleEscape();
    }

    public void ShowTab(string key)
    {
        foreach (var (k, b) in _tabs)
        {
            var on = k == key;
            b.Background = on ? new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E)) : Brushes.Transparent;
            b.Foreground = on ? Brushes.White : Res<Brush>("Muted");
            b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }

        foreach (var (k, p) in _pages) p.Visibility = k == key ? Visibility.Visible : Visibility.Collapsed;
    }

    // Манифест читаем заново при каждом открытии: его меняют захват игр, правила профиля и
    // соседнее окно. Пакет без манифеста не роняет карточку — кнопки, которым нужна сборка,
    // скажут, что не так.
    private void LoadConfig()
    {
        // Выбранную сборку сохраняем, только если это тот же пакет (имя совпало в новом манифесте).
        var keep = _profile?.Name;
        _config = null;
        _profile = null;
        _loadError = null;
        if (_item is null) return;
        try
        {
            _config = ConfigStore.Load(_item.Path);
            _profile = (keep is null ? null : _config.Profiles.FirstOrDefault(p => p.Name.Equals(keep, StringComparison.OrdinalIgnoreCase)))
                ?? _config.Profiles.FirstOrDefault();
            if (_profile is null) _loadError = "в описании нет ни одной сборки";
        }
        catch (Exception ex)
        {
            _loadError = ex.Message;
        }

        PaintSave();
    }

    public void Refresh()
    {
        if (_item is not { } item) return;
        _icon.Background = item.IconBrush;
        _mono.Text = item.Mono;
        _name.Text = item.Name;
        _sub.Text = $"{item.ModeLabel}, {item.Path}";
        _status.Text = item.StatusLabel;
        _sun.Status = item.Status;
        _explain.Text = _loadError is not null ? "Описание пакета не читается: " + _loadError : item.Explain;
        _checked.Text = "Проверка: " + item.CheckedText;
        (_state.Background, _state.BorderBrush, _status.Foreground) = item.Status switch
        {
            TileStatus.Broken => ((Brush)new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0x6B, 0x81)), Res<Brush>("Rose"), Res<Brush>("Rose")),
            TileStatus.Check => (new SolidColorBrush(Color.FromArgb(0x0A, 0xFF, 0xB8, 0x6B)), Res<Brush>("Amber"), Res<Brush>("Amber")),
            TileStatus.Busy => (new SolidColorBrush(Color.FromArgb(0x12, 0xB4, 0x8C, 0xFF)), Res<Brush>("Violet"), Res<Brush>("Violet")),
            _ => (Res<Brush>("Surface2"), Res<Brush>("Line"), Res<Brush>("Text"))
        };

        // «Файл изменился» в контроле целостности: применение и пересборка это не снимают —
        // контроль хранит суммы, а не состояние ссылок. Говорим прямо и даём кнопку.
        var integrity = item.LastReport?.Issues.Any(i => i.Message.Contains("Целостность нарушена", StringComparison.OrdinalIgnoreCase)) == true;
        _fix.Visibility = integrity ? Visibility.Visible : Visibility.Collapsed;
        _fixText.Text = "Пакет менялся после сборки. Если менял ты сам (галочки игр, свой .reg, правка руками) — нажми «Принять изменения», и статус станет зелёным. Если не менял, сначала посмотри, что за файл: Run.bat запишет его в реестр с правами администратора.";

        _verify.IsEnabled = CanVerify(item);
        _verify.Content = item.Status == TileStatus.Busy ? "Проверяю…" : "Проверить пакет";
        FillVariants();
        FillIssues(item);
        FillLinks(item);
        FillGames();
        PaintActions();
    }

    // Несколько сборок в одном пакете (старые пакеты так умели): выбор — чипами, без него
    // необратимое действие ушло бы не в ту сборку.
    private void FillVariants()
    {
        _variants.Children.Clear();
        if (_config is not { Profiles.Count: > 1 } config)
        {
            _variants.Visibility = Visibility.Collapsed;
            return;
        }

        _variants.Visibility = Visibility.Visible;
        _variants.Children.Add(new TextBlock { Text = "Сборка:", Foreground = Res<Brush>("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 6) });
        foreach (var p in config.Profiles)
        {
            var on = ReferenceEquals(p, _profile);
            var chip = new Button { Content = p.Name, Style = Res<Style>("Ghost"), Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 6, 6) };
            Ui.PaintSegment(chip, on);
            var pick = p;
            chip.Click += (_, _) => { _profile = pick; _verdicts.Clear(); _missing.Clear(); Refresh(); };
            _variants.Children.Add(chip);
        }
    }

    // ───────────── Обзор ─────────────

    private StackPanel BuildOverview()
    {
        var p = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        p.Children.Add(_verify);
        p.Children.Add(Caption("Результат проверки"));
        p.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x12)), BorderBrush = Res<Brush>("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 8, 14, 8), Child = _issues });
        p.Children.Add(Grid2(
            Act("Хватит ли пакета чистому ПК", "Читает пакет и говорит, заведётся ли программа на ПК, где её никогда не ставили: службы, драйверы, redist, пути. Ничего не меняет.", ReadinessAsync),
            Act("История пакета", "Что и когда делали с пакетом: применения, переносы, импорт реестра, откаты. Последние 40 записей.", HistoryAsync)));

        p.Children.Add(Caption("Что пакет держит на C:"));
        p.Children.Add(_links);

        p.Children.Add(Caption("Репетиция чистого ПК"));
        p.Children.Add(Hint("Доказательство, что пакет работает после отката C:. Линкер снимает ссылки и ветки реестра пакета, запускает Run.bat, ждёт окно программы и проверяет, что всё вернулось. Программа откроется и закроется."));
        p.Children.Add(Grid2(
            Act("План репетиции", "Показать, что репетиция снимет и что проверит. Ничего не меняет.", () => DrillAsync(apply: false)),
            Act("Провести репетицию", "Снять ссылки и ветки пакета, запустить Run.bat и проверить, что он всё вернул. Нужны права администратора.", () => DrillAsync(apply: true), danger: true, admin: true)));
        return p;
    }

    private void FillIssues(PackageItem item)
    {
        _issues.Children.Clear();
        if (item.LastReport is null)
        {
            _issues.Children.Add(Issue("·", "В этой сессии пакет ещё не проверяли. Проверка только читает пакет и ничего не меняет.", Res<Brush>("Muted")));
            return;
        }

        if (item.LastReport.Issues.Count == 0)
        {
            _issues.Children.Add(Issue("✓", "Проблем нет: ссылки, реестр, Run.bat и Stop.bat на месте.", Res<Brush>("Text")));
            return;
        }

        foreach (var issue in item.LastReport.Issues.Take(40))
        {
            var (glyph, brush) = issue.Severity.ToLowerInvariant() switch
            {
                "error" => ("×", Res<Brush>("Rose")),
                "warning" => ("!", Res<Brush>("Amber")),
                "pending" => ("…", Res<Brush>("Violet")),
                _ => ("·", Res<Brush>("Muted"))
            };
            _issues.Children.Add(Issue(glyph, PlainText.Of(issue.Message), brush));
        }
    }

    // Состояние ссылок на этом ПК: только атрибуты, внутрь junction не заходим. Каждая
    // строка — кнопка: открывает папку в пакете, куда ведёт ссылка.
    private void FillLinks(PackageItem item)
    {
        _links.Children.Clear();
        if (_profile is null)
        {
            _links.Children.Add(Hint("Ссылки не показать: " + (_loadError ?? "описание ещё не прочитано") + "."));
            return;
        }

        var all = _profile.AllLinks().ToList();
        if (all.Count == 0)
        {
            _links.Children.Add(Hint("Ссылок на C: у пакета нет: он работает только через реестр и Run.bat."));
            return;
        }

        // Диск пакета может спать или отвалиться: состояние ссылок читаем в фоне и держим до следующей
        // проверки или перечитанного манифеста, а Refresh зовут на каждую смену статуса.
        (AppProfile, object?) of = (_profile, item.LastReport);
        if (_cablesOf != of)
        {
            _cablesOf = of;
            _cables = null;
            _ = InspectLinksAsync(item, all.Select(l => (Expand(l.Source), Expand(l.Target))).ToList(), of);
        }

        if (_cables is null)
        {
            _links.Children.Add(Hint("Смотрю, на месте ли ссылки…"));
            return;
        }

        // Ни одной ссылки — пакет просто не применён на этом ПК, это не поломка. Часть есть, а часть
        // пропала — уже обрыв. Порванные первыми: длинный список прячет хвост, а проблема должна быть на виду.
        var good = _cables.Count(c => c.State == CableState.Ok);
        var cables = _cables.Select(c => c.Settle(applied: good > 0 || item.Status == TileStatus.Broken)).OrderByDescending(c => c.State).ToList();
        const int limit = 12;
        var shown = _allLinks ? cables : cables.Take(limit).ToList();
        _links.Children.Add(new CableMap(shown, item.Path, $"на месте {good} из {cables.Count}", _plugIn, path => OpenInExplorer(Directory.Exists(path) ? path : _item?.Path ?? path)));
        _plugIn = false;
        if (cables.Count <= shown.Count) return;
        var more = new Button { Content = $"Показать все ссылки ({cables.Count})", Style = Res<Style>("Ghost"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        more.Click += (_, _) => { _allLinks = true; FillLinks(item); };
        _links.Children.Add(more);
    }

    private async Task InspectLinksAsync(PackageItem item, List<(string Source, string Target)> links, (AppProfile, object?) of)
    {
        var found = await Task.Run(() => links.Select(l => Cable.Inspect(l.Source, l.Target)).ToList());
        if (_cablesOf != of || !ReferenceEquals(_item, item)) return;
        _cables = found;
        FillLinks(item);
    }

    private string Expand(string path)
    {
        try { return PathTokens.Expand(path, _profile!); }
        catch { return path; }
    }

    // ───────────── командная строка ─────────────

    // Те же действия, что у кнопок карточки: вопросы перед опасными — внутри них.
    internal async Task RunCommandAsync(string command)
    {
        if (command is "apply" or "restore" or "drill" && !IsAdmin)
        {
            Say(NeedAdmin);
            return;
        }

        // Остальное закрыто замком операции внутри, а Run.bat и Stop.bat — отдельные процессы: пустить их
        // поверх переноса данных нельзя, как нельзя и кнопками карточки.
        if (command is "run" or "stop" && OperationGate.Busy)
        {
            Say($"⚠ Сейчас выполняется: {OperationGate.What}. Дождись конца и повтори.");
            return;
        }

        ShowTab(command == "games" ? "games" : command is "verify" or "repair" or "history" or "drill" ? "overview" : "actions");
        switch (command)
        {
            case "verify": await VerifyAsync(); break;
            case "repair": await RepairAsync(); break;
            case "history": await HistoryAsync(); break;
            case "drill": await DrillAsync(apply: true); break;
            case "zip": await ZipAsync(); break;
            case "shortcut": CreateShortcut(); break;
            case "run": RunBatch("Run.bat"); break;
            case "stop": RunBatch("Stop.bat"); break;
            case "apply": await ExecuteAsync(OperationMode.All); break;
            case "restore": await RestoreAsync(); break;
        }
    }

    private const string NeedAdmin = "Действию нужны права администратора: перезапусти линкер от администратора.";

    // «Починить»: проверить и предложить одну подходящую починку. Что меняет ПК — спрашивает как обычно.
    private async Task RepairAsync(bool healed = false)
    {
        if (_item is not { } item) return;
        if (_config is { Profiles.Count: > 1 })
        {
            Say("⚠ В пакете несколько сборок: выбери нужную сверху и почини её на вкладке «Все действия».");
            return;
        }

        var visit = _visit;
        var verified = await VerifyAsync();
        if (visit != _visit) return;
        if (!verified || item.LastReport is not { } report)
        {
            Say("⚠ Проверить пакет сейчас не вышло: он занят другой проверкой или операцией. Повтори чуть позже.");
            return;
        }

        switch (RepairFor(report.Issues, report.State))
        {
            case "reseal": await ResealAsync(); break;
            case "heal" when !IsAdmin: Say(NeedAdmin); break;
            case "heal" when !healed: await HealAsync(report.Issues); break;
            case "links" when !IsAdmin: Say(NeedAdmin); break;
            case "links": await ExecuteAsync(OperationMode.Links); break;
            case "batches": await ExecuteAsync(OperationMode.Batches); break;
            case "returned": Say("✔ Чинить нечего: данные вернули на C:, программа работает оттуда. Нужен пакет снова — нажми «Применить всё»."); break;
            case "none" when report.Issues.Any(i => i.Severity.Equals("warning", StringComparison.OrdinalIgnoreCase)):
                Say("⚠ Сам чинить нечего, но предупреждения остались: что с ними делать, написано в «Результате проверки»."); break;
            case "none": Say("✔ Чинить нечего: пакет исправен."); break;
            default: Say("⚠ Одной кнопкой это не чинится. Причины — в «Результате проверки», остальные починки — на вкладке «Все действия»."); break;
        }
    }

    // Находки, которые линкер умеет лечить сам (те же лечения, что у мастера), одним вопросом.
    private async Task HealAsync(IReadOnlyList<PackageVerificationIssue> issues)
    {
        if (!RequirePackage(out var root)) return;
        var found = issues.Where(i => PackageSelfFix.CanFix(i.Code)).Select(i => "• " + i.Message).Distinct().ToList();
        var more = found.Count > 6 ? $"\n…и ещё {found.Count - 6}" : "";
        var foreign = issues.Any(i => i.Code == "link_foreign_program");
        var back = foreign ? "\n\nПапка чужой программы вернётся из пакета на C:. Если C: у тебя откатывается, сначала сохрани её данные." : "";
        if (!await Ask("Починить пакет?", $"Линкер исправит сам:\n{string.Join("\n", found.Take(6))}{more}\n\nЧужие .reg не удаляются, а убираются в карантин внутри пакета.{back}", "Починить", danger: true)) return;
        var visit = _visit;
        var (ok, fixes) = await RunOp("Чиню пакет", log =>
            PackageSelfFix.FixVerify(new SelfFixContext(root, "", null), PackageVerifier.Verify(root), log, detachForeign: foreign));
        if (!ok) return;
        foreach (var fix in fixes) Say("✔ Починил: " + fix + ".");
        await AfterChangeAsync();
        // После чистки могло остаться то, что лечит обычная починка (ссылки, Run.bat).
        if (visit == _visit) await RepairAsync(healed: true);
    }

    // Какая починка подходит находкам. Одной кнопкой — только то, что она точно лечит: любая другая
    // ошибка (чужой reg, чужая программа, потерянные данные) — руками. Целостность раньше ссылок и
    // Run.bat: пересборка перепечатала бы контроль и спрятала чужую правку.
    internal static string RepairFor(IReadOnlyList<PackageVerificationIssue> issues, PackageState state)
    {
        bool Has(string code) => issues.Any(i => i.Code == code);
        var stubborn = issues.Any(i => i.Severity.Equals("error", StringComparison.OrdinalIgnoreCase) && i.Code is not ("integrity_mismatch" or "link_target_mismatch"));
        // Заготовку и пустой пакет подключать нечем: первую убирают, второй собирают заново.
        if (Has("package_returned") && !stubborn) return "returned";
        if (Has("package_superseded") || Has("package_empty")) return "manual";
        if (stubborn)
        {
            var known = issues.All(i => !i.Severity.Equals("error", StringComparison.OrdinalIgnoreCase) || i.Code == "link_target_mismatch" || PackageSelfFix.CanFix(i.Code));
            return known ? "heal" : "manual";
        }

        if (Has("integrity_mismatch")) return "reseal";
        if (Has("link_target_mismatch") || state == PackageState.NotApplied) return "links";
        // Лечение пересобирает и Run.bat, поэтому «batches» — только когда больше лечить нечего.
        var fixable = issues.Where(i => PackageSelfFix.CanFix(i.Code)).ToList();
        return fixable.Count == 0 ? "none" : fixable.All(i => i.Code.StartsWith("batch_", StringComparison.Ordinal)) ? "batches" : "heal";
    }

    // Проверка только читает: операция над одним пакетом не мешает проверить другой.
    private bool CanVerify(PackageItem item) => item.Status != TileStatus.Busy && !(_busy && ReferenceEquals(_busyItem, item));

    // false — проверки не было или она упала: решать по прошлому отчёту нельзя.
    private async Task<bool> VerifyAsync()
    {
        if (_item is not { } item || !CanVerify(item)) return false;
        _verify.IsEnabled = false;
        _verify.Content = "Проверяю…";
        var done = await _lib.VerifyAsync(item);
        if (!ReferenceEquals(_item, item)) return false;
        // Пакет могли поправить снаружи (руками, CLI, соседнее окно): ссылки и игры — по свежему манифесту.
        LoadConfig();
        Refresh();
        return done;
    }

    private async Task ReadinessAsync()
    {
        if (!RequirePackage(out var root)) return;
        var (ok, code) = await RunOp("Смотрю, хватит ли пакета чистому ПК", log => ReadinessAudit.Print(ReadinessAudit.Inspect(root, log), log));
        if (ok) Say(code == 0 ? "✔ Пакету хватает того, что в нём есть: на чистом ПК программа должна завестись." : "⚠ На чистом ПК чего-то не хватит — пункты выше. Их чинит пересборка пакета или правило профиля.");
    }

    private async Task HistoryAsync()
    {
        if (!RequirePackage(out var root)) return;
        var (ok, entries) = await RunOp("Читаю историю пакета", _ => PackageHistory.Read(root, 40));
        if (!ok) return;
        if (entries.Count == 0)
        {
            Say("История пустая: пакет собран до того, как линкер начал её вести, или его ещё не применяли.");
            return;
        }

        foreach (var e in entries)
        {
            var when = DateTime.TryParse(e.Timestamp, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToLocalTime().ToString("dd.MM HH:mm") : e.Timestamp;
            Say($"{when}  {HistoryText(e.Operation)}{(string.IsNullOrEmpty(e.Machine) ? "" : $" на {e.Machine}")}{(string.IsNullOrEmpty(e.Source) ? "" : $": {e.Source}")}{(string.IsNullOrEmpty(e.Note) ? "" : $" ({e.Note})")}");
        }
    }

    // Коды журнала пакета (history.jsonl) — человеческими словами; неизвестный код как есть.
    private static string HistoryText(string op) => op switch
    {
        HistoryOperations.ApplyStarted => "начато применение",
        HistoryOperations.ApplyFinished => "применение закончено",
        HistoryOperations.LinkCreated => "ссылка создана",
        HistoryOperations.LinkReplaced => "ссылка заменена",
        HistoryOperations.EmptySourceRemoved => "пустая папка убрана",
        HistoryOperations.SourceMoved => "данные перенесены в пакет",
        HistoryOperations.SourceMerged => "данные слиты с пакетом",
        HistoryOperations.SourceBackedUp => "старые данные отложены в резерв",
        HistoryOperations.RegistryImported => "реестр импортирован",
        HistoryOperations.DrillStarted => "начата репетиция",
        HistoryOperations.DrillFinished => "репетиция закончена",
        HistoryOperations.RestoreStarted => "начат возврат на C:",
        _ => op.Replace('_', ' ')
    };

    private async Task DrillAsync(bool apply)
    {
        if (!RequirePackage(out var root) || _item is not { } item) return;
        if (apply && !await Ask(
                "Провести репетицию чистого ПК?",
                "Линкер снимет junction-ссылки и ветки реестра этого пакета, как будто C: откатился, затем запустит Run.bat и дождётся окна программы.\n\n• программа откроется и закроется сама\n• остановить можно в любой момент кнопкой «Отменить»\n• при отмене и при неудаче линкер сам вернёт ссылки и реестр\n• закрой программу пакета перед началом",
                "Да, провести", danger: true)) return;

        using var stop = new CancellationTokenSource();
        var (ok, result) = await RunOp(apply ? "Репетиция чистого ПК" : "План репетиции", log =>
            RollbackDrill.Run(root, apply, stopAfter: true, log, new DrillOptions
            {
                CleanPc = apply,
                Cancel = stop.Token,
                Progress = text => Dispatcher.BeginInvoke(() => { if (!stop.IsCancellationRequested) _busyNote.Text = text; })
            }), apply ? stop : null);
        if (!ok) return;
        void Tell(string line)
        {
            if (ReferenceEquals(_item, item)) Say(line);
            else Logged?.Invoke($"{item.Name}: {line}");
        }

        if (result.Cancelled)
        {
            Tell(result.Checks.All(c => c.Ok)
                ? "✔ Репетиция отменена, ссылки и реестр на месте."
                : "✖ Репетиция отменена, но вернулось не всё: " + result.Checks.First(c => !c.Ok).Detail + ". Нажми «Применить всё».");
            await AfterChangeAsync(item);
            return;
        }

        foreach (var c in result.Checks) Tell($"{(c.Ok ? "✔" : "✖")} {c.Name} — {c.Detail}");
        Tell(result.Success
            ? apply ? "✔ Репетиция пройдена: Run.bat поднял пакет с нуля." : "План готов. Ничего не изменено."
            : result.Checks.Where(c => !c.Ok).All(c => c.Code == "launch")
                ? "⚠ Ссылки и реестр Run.bat вернул. Не подтверждён только запуск программы — причина в строке с ✖."
                : "✖ Репетиция не пройдена — пункты с ✖ выше. На чистом ПК пакет пока не заработает.");
        var shot = Path.Combine(root, ConfigStore.PortableDirectoryName, "Drill", "launch.png");
        if (apply && File.Exists(shot))
        {
            Tell("Снимок окна программы при репетиции: " + shot);
            OpenInExplorer(Path.GetDirectoryName(shot)!, select: shot);
        }

        if (apply) await AfterChangeAsync(item);
    }

    // ───────────── Игры и reg ─────────────

    private StackPanel BuildGames()
    {
        var p = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        p.Children.Add(Hint("Файлы игр лежат на игровом диске и не переносятся. Пакет хранит только регистрацию игры (reg), чтобы лаунчер на чистом ПК видел её установленной."));
        p.Children.Add(Grid2(
            Act("Найти игры платформы", "Спросить у лаунчера (Ubisoft, EA, Battle.net, Epic, GOG, Steam…), какие игры стоят, и сказать про каждую, увидит ли её чистый ПК.", ScanGamesAsync, primary: true),
            Act("Захватить reg игр", "Забрать в пакет ветки реестра игр, которых там ещё нет, и пересобрать Run.bat. Файлы игр не трогает.", SyncGamesAsync)));
        p.Children.Add(Caption("Игры в пакете"));
        p.Children.Add(_games);
        p.Children.Add(Grid2(
            _save = Act("Сохранить галочки", "Записать, какие игры включены в сборку, и пересобрать Run.bat: выключенная игра не импортирует свой reg.", SaveGamesAsync),
            Act("Папка reg игр", "Открыть папку с reg-файлами игр пакета. Туда можно положить свой .reg (только из своих пакетов).", OpenGameRegFolder)));

        p.Children.Add(Caption("Добавить игру вручную"));
        p.Children.Add(Hint("Если лаунчер не отдаёт список игр. Шаг 1 до установки игры, шаг 2 после: линкер сравнит реестр и сохранит новые ветки как reg этой игры. Игра уже стоит? Сразу шаг 2: линкер поищет её по названию и папке."));
        p.Children.Add(Field("Название игры", _gameName, null));
        var browse = new Button { Content = "Выбрать…", Padding = new Thickness(12, 6, 12, 6) };
        browse.Click += (_, _) => BrowseGameFolder();
        p.Children.Add(Field("Папка игры (на игровом диске)", _gameFolder, browse));
        _step2.Content = "Шаг 2 — сохранить reg игры";
        _step2.ToolTip = "После установки: найти новые ветки реестра, сохранить их как reg игры и пересобрать Run.bat.";
        _step2.Click += async (_, _) => await CaptureStep2Async();
        _actions.Add((_step2, false));
        p.Children.Add(Grid2(
            Act("Шаг 1 — снимок реестра", "Снимок реестра до установки. Нажми, затем поставь игру внутри лаунчера.", CaptureStep1Async),
            _step2));

        p.Children.Add(Caption("Реестр самой платформы"));
        p.Children.Add(Grid2(
            Act("Обновить reg платформы", "Перезахватить reg лаунчера (не игр) в его текущем состоянии: после обновления или смены настроек.", RefreshPlatformRegAsync),
            Act("Пересобрать Run.bat", "Перегенерировать Run.bat и Stop.bat. Программу не запускает.", () => ExecuteAsync(OperationMode.Batches))));
        return p;
    }

    private void FillGames()
    {
        _games.Children.Clear();
        var games = _profile?.Games ?? [];
        if (games.Count == 0 && _missing.Count == 0)
        {
            _games.Children.Add(Hint(_profile is null
                ? "Игр не показать: " + (_loadError ?? "описание не прочитано") + "."
                : "Игр в пакете нет. Поставь игру внутри лаунчера и нажми «Найти игры платформы»."));
            return;
        }

        foreach (var game in games)
        {
            var folder = game.Links.FirstOrDefault()?.Source ?? "";
            var reg = game.RegistryFiles.FirstOrDefault();
            var has = _verdicts.TryGetValue(game.Name, out var verdict);
            var box = new CheckBox { IsChecked = IsOn(_profile!, game), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 10, 0), ToolTip = "Включить игру в сборку (после — «Сохранить галочки»)" };
            System.Windows.Automation.AutomationProperties.SetName(box, "Включить " + game.Name);
            var key = (_profile!.Name, game.Name);
            box.Checked += (_, _) => { _checks[key] = true; PaintSave(); };
            box.Unchecked += (_, _) => { _checks[key] = false; PaintSave(); };
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = game.Name, FontWeight = FontWeights.SemiBold, Foreground = string.IsNullOrWhiteSpace(reg) ? Res<Brush>("Rose") : Res<Brush>("Text") });
            if (folder.Length > 0) text.Children.Add(new TextBlock { Text = folder, Style = Res<Style>("PathText") });
            text.Children.Add(new TextBlock
            {
                Text = (string.IsNullOrWhiteSpace(reg) ? "нет reg" : Path.GetFileName(reg)) + " · " + (has ? verdict.Text : "нажми «Найти игры платформы»"),
                FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Foreground = !has ? Res<Brush>("Ash") : verdict.Ok ? Res<Brush>("Green") : Res<Brush>("Rose")
            });
            var row = new DockPanel();
            row.Children.Add(box);
            row.Children.Add(text);
            _games.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x12)), BorderBrush = Res<Brush>("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 8), Child = row });
        }

        foreach (var name in _missing.Where(n => !games.Any(g => g.Name.Equals(n, StringComparison.OrdinalIgnoreCase))))
        {
            _games.Children.Add(Hint($"{name}: в пакете её нет. {(_verdicts.TryGetValue(name, out var v) ? v.Text : "")}".TrimEnd()));
        }
    }

    private async Task ScanGamesAsync()
    {
        if (!RequireProfile(out var profile)) return;
        var (ok, coverage) = await RunOp("Спрашиваю лаунчер, какие игры установлены", log => GameSync.Analyze(profile, log).ToList());
        if (!ok) return;
        _verdicts.Clear();
        if (coverage.Count == 0)
        {
            Say("Игр этой платформы на ПК не нашёл. Если игра точно стоит — проверь, что открыт пакет нужного лаунчера.");
            FillGames();
            return;
        }

        int blind = 0, unknown = 0;
        _missing.Clear();
        foreach (var c in coverage)
        {
            _verdicts[c.Game.Name] = (c.VisibleOnClient, c.Verdict);
            if (!c.VisibleOnClient) blind++;
            else if (!c.InstallDirKnown) unknown++;
            Say($"{(!c.VisibleOnClient ? "✖" : c.InstallDirKnown ? "✔" : "?")} {c.Game.Name} — {c.Verdict}");
            if (!profile.Games.Any(x => x.Name.Equals(c.Game.Name, StringComparison.OrdinalIgnoreCase)))
            {
                // Отдельным списком, а не в profile.Games: «Сохранить галочки» увозило бы пустую запись в пакет.
                _missing.Add(c.Game.Name);
            }
        }

        FillGames();
        Say(blind > 0
            ? $"⚠ Чистый ПК не увидит игр: {blind} из {coverage.Count}. Нажми «Захватить reg игр»."
            : unknown > 0
                ? $"Игры ({coverage.Count}) чистый ПК увидит, кроме {unknown}: у них не определена папка — проверь запуском."
                : $"✔ Все игры платформы ({coverage.Count}) чистый ПК увидит.");
    }

    private async Task SyncGamesAsync()
    {
        if (!RequireProfile(out var profile) || _config is not { } config) return;
        var root = PathTokens.Expand(profile.PortableRoot, profile);
        var (ok, added) = await RunOp("Забираю в пакет регистрацию игр", log =>
        {
            var n = GameSync.Sync(profile, root, log);
            if (n > 0)
            {
                ConfigStore.SavePackage(profile.ConfigDirectory, config);
                var res = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log);
                if (!res.Success) throw new InvalidOperationException($"Reg игр забран (игр: {n}), но Run.bat пересобрать не удалось — на другие ПК его пока не переноси. Смотри «ОШИБКА» выше.");
                PackageIntegrity.Write(root, log);
            }

            return n;
        });
        if (!ok) return;
        Say(added > 0 ? $"✔ Игр добавлено в пакет: {added}. Run.bat пересобран." : "Новых игр для захвата нет — пакет уже полный.");
        await AfterChangeAsync();
        if (added > 0) await ScanGamesAsync();
    }

    internal async Task SaveGamesAsync()
    {
        if (!RequireProfile(out var profile) || _config is not { } config) return;
        if (profile.Games.Count == 0)
        {
            Say("Нет игр для сохранения. Сначала «Найти игры платформы».");
            return;
        }

        // Галочки могли поменять в нескольких сборках пакета — сохраняем все разом.
        var changed = config.Profiles.Where(HasUnsaved).DefaultIfEmpty(profile).ToList();
        var states = config.Profiles.SelectMany(p => p.Games.Select(g => (Game: g, On: IsOn(p, g)))).ToList();
        var (ok, done) = await RunOp("Сохраняю игры и пересобираю Run.bat", log =>
        {
            foreach (var (g, on) in states) g.Enabled = on;
            ConfigStore.SavePackage(profile.ConfigDirectory, config);
            var success = true;
            foreach (var p in changed)
            {
                // Run.bat берёт все *.reg пакета глобом: у выключенной игры её reg уходят в *.reg.off.
                GameRegistryToggle.Apply(p, log);
                success &= PortableEngine.Execute(p, new ExecutionOptions(true, OperationMode.Batches), log).Success;
            }

            // Манифест и Run.bat поменяли мы сами — перепечатываем контроль, иначе проверка
            // справедливо скажет «целостность нарушена».
            if (success) PackageIntegrity.Write(PathTokens.Expand(profile.PortableRoot, profile), log);
            return (Enabled: profile.Games.Count(g => g.Enabled), Success: success);
        });
        if (!ok)
        {
            // Не записалось — в памяти снова то, что на диске, галочки остаются «несохранёнными».
            LoadConfig();
            Refresh();
            return;
        }

        Say(done.Success
            ? $"✔ Игры сохранены. Включено: {done.Enabled} из {profile.Games.Count}."
            : $"⚠ Галочки записаны (включено {done.Enabled} из {profile.Games.Count}), но Run.bat пересобрать не удалось — смотри «ОШИБКА» выше. На другие ПК его пока не переноси.");
        await AfterChangeAsync();
    }

    private void BrowseGameFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Папка игры, например D:\\Games\\<игра>" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        _gameFolder.Text = dialog.FolderName;
        if (string.IsNullOrWhiteSpace(_gameName.Text)) _gameName.Text = Path.GetFileName(dialog.FolderName.TrimEnd('\\'));
    }

    private async Task CaptureStep1Async()
    {
        if (!RequireProfile(out _)) return;
        if (string.IsNullOrWhiteSpace(_gameName.Text))
        {
            Say("Впиши «Название игры» — под этим именем сохранятся её reg-файлы.");
            _gameName.Focus();
            return;
        }

        var (ok, snap) = await RunOp("Снимок реестра до установки", log => RegistryGameCollector.Capture(log));
        if (!ok) return;
        _snapshot = snap;
        PaintActions();
        Say($"✔ Снимок сделан. Поставь «{_gameName.Text.Trim()}» внутри лаунчера, потом нажми «Шаг 2».");
    }

    private async Task CaptureStep2Async()
    {
        if (!RequireProfile(out var profile) || _item is not { } item) return;
        var name = _gameName.Text.Trim();
        var folder = _gameFolder.Text.Trim();
        if (name.Length == 0)
        {
            Say("Впиши «Название игры» — по нему называется папка reg-файлов в пакете.");
            return;
        }

        if (folder.Length > 0 && !Directory.Exists(folder))
        {
            Say($"Папки «{folder}» нет. Проверь путь или очисти поле: тогда линкер поищет игру по названию.");
            return;
        }

        var snap = _snapshot;
        if (snap is null) Say("⚠ Снимка до установки нет, ищу только по названию и папке игры.");
        var (ok, count) = await RunOp($"Сохраняю reg игры «{name}»", log =>
        {
            var n = RegistryGameCollector.CaptureGameRegistry(item.Path, profile.Name, name, folder, snap, log);
            var fresh = ConfigStore.Load(item.Path).FindProfile(profile.Name);
            // Захват в выключенную галочкой игру не должен тайком включить её reg.
            GameRegistryToggle.Apply(fresh, log);
            var res = PortableEngine.Execute(fresh, new ExecutionOptions(true, OperationMode.Batches), log);
            if (!res.Success) throw new InvalidOperationException($"Reg игры захвачен (файлов: {n}), но Run.bat пересобрать не удалось — на другие ПК его пока не переноси.");
            PackageIntegrity.Write(item.Path, log);
            return n;
        });
        if (!ok) return;
        // Снимок одноразовый: со старым снимком следующая игра утащила бы ключи этой.
        _snapshot = null;
        Say($"✔ Reg игры «{name}» сохранён, файлов: {count}. Run.bat пересобран.");
        await AfterChangeAsync();
    }

    private async Task RefreshPlatformRegAsync()
    {
        if (!RequireProfile(out var profile) || _config is not { } config) return;
        var (ok, count) = await RunOp("Обновляю reg платформы", log =>
        {
            var n = RegistryGameCollector.RefreshExistingRegistryFiles(profile, log);
            ConfigStore.SavePackage(profile.ConfigDirectory, config);
            PackageIntegrity.Write(PathTokens.Expand(profile.PortableRoot, profile), log);
            return n;
        });
        if (ok) Say($"✔ Reg платформы обновлён. Файлов: {count}.");
        if (ok) await AfterChangeAsync();
    }

    private void OpenGameRegFolder()
    {
        if (!RequirePackage(out var root)) return;
        var folder = Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry", "Games");
        var reg = Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry");
        OpenInExplorer(Directory.Exists(folder) ? folder : Directory.Exists(reg) ? reg : root);
    }

    // ───────────── Все действия ─────────────

    private StackPanel BuildActions()
    {
        var p = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        p.Children.Add(Caption("Безопасные", "ничего не меняют в системе"));
        p.Children.Add(Grid2(
            Act("План", "Показать, что сделает «Применить всё»: какие папки, ссылки, reg и Run.bat. Ничего не меняет.", () => ExecuteAsync(OperationMode.All, apply: false)),
            Act("Что изменилось на ПК", "Сравнить пакет с тем, что программа сейчас держит на C:: новые папки, которых в пакете нет. Ничего не меняет.", DiffAsync)));
        p.Children.Add(Grid2(
            Act("Открыть папку пакета", "Папка пакета в Проводнике: там Run.bat, Stop.bat и данные.", () => { if (RequirePackage(out var r)) OpenInExplorer(r); }),
            Act("Открыть папку реестра", "Папка с reg-файлами пакета.", OpenRegFolder)));
        p.Children.Add(Grid2(
            Act("Запаковать в ZIP", "Упаковать пакет в ZIP для переноса на другой ПК. Ссылки внутрь не обходятся.", ZipAsync),
            Act("Ярлык на рабочем столе", "Ярлык на Run.bat с иконкой программы.", CreateShortcut)));
        p.Children.Add(Grid2(
            Act("Запустить (Run.bat)", "Запустить программу так же, как с ярлыка: Run.bat восстановит ссылки и реестр и откроет её.", () => RunBatch("Run.bat")),
            Act("Закрыть программу (Stop.bat)", "Корректно закрыть программу пакета. Перед переносом и применением пакета — обязательно.", () => RunBatch("Stop.bat"))));

        p.Children.Add(Caption("Меняют этот ПК", "диск, ссылки и реестр"));
        var all = Act("Применить всё: ссылки + реестр + Run.bat", "Перенести данные в пакет, поставить на старые пути ссылки, записать реестр пакета, пересобрать Run.bat.", () => ExecuteAsync(OperationMode.All), danger: true, admin: true);
        all.Margin = new Thickness(0, 8, 0, 0);
        p.Children.Add(all);
        p.Children.Add(Grid2(
            Act("Только ссылки", "Перенести данные в пакет и поставить ссылки на старые пути. Этой же кнопкой чинят пропавшие ссылки.", () => ExecuteAsync(OperationMode.Links), danger: true, admin: true),
            Act("Только реестр", "Импортировать reg-файлы пакета в реестр этого ПК.", () => ExecuteAsync(OperationMode.Registry), danger: true, admin: true)));
        p.Children.Add(Grid2(
            Act("Пересобрать Run.bat", "Перегенерировать Run.bat и Stop.bat пакета. Программу не запускает.", () => ExecuteAsync(OperationMode.Batches), danger: true),
            Act("Обновить по новым правилам", "Линкер научился чему-то новому про этот лаунчер? Добавит в пакет новые папки, реестр и службы. Сначала покажет, что изменится.", RefreshProfileAsync, danger: true, admin: true)));
        var restore = Act("Вернуть программу на C:", "Снять ссылки и увезти данные обратно на C:. Сначала покажет план.", RestoreAsync, danger: true, admin: true);
        restore.Margin = new Thickness(0, 8, 0, 0);
        p.Children.Add(restore);
        var remove = Act("Отключить от этого ПК (Remove.bat)", "Снять ссылки, вернуть реестр, службы и папки программы, которая стояла тут до пакета. Сам пакет остаётся целым. Для ПК, на котором пакет собирали, есть «Вернуть программу на C:».", () => RunBatch(PackageUndo.RemoveBat), danger: true);
        remove.Margin = new Thickness(0, 8, 0, 0);
        p.Children.Add(remove);

        p.Children.Add(Caption("Починка пакета", "сначала показывают находки, меняют только после «Да»"));
        p.Children.Add(Grid2(
            Act("Убрать чужие программы", "Найти в пакете папки и ветки других программ, притянутые по общему слову, и убрать их.", () => FixAsync("Ищу чужие программы в пакете", (f, a, l) => PackageCleaner.Clean(f, a, l).Total, "Убрать найденное из пакета?")),
            Act("Починить запуск", "Программа обновилась, а Run.bat запускает её из старой папки. Переведёт на новую.", () => FixAsync("Ищу устаревшие пути запуска", PackageCleaner.RefreshLaunchers, "Перевести запуск на актуальную версию?"))));
        p.Children.Add(Grid2(
            Act("Подобрать потерянные ссылки", "Ссылки на C:, про которые пакет забыл: рабочие запишет в пакет, ведущие в никуда снимет.", () => FixAsync("Ищу забытые ссылки", (f, a, l) => OrphanLinks.Adopt(f, a, l) == 2 ? 1 : 0, "Записать рабочие ссылки в пакет и снять ведущие в никуда?"), admin: true),
            Act("Принять изменения", "Ты сам правил пакет, и проверка ругается «файл изменился». Линкер запомнит пакет таким, какой он сейчас.", ResealAsync)));
        return p;
    }

    private async Task ExecuteAsync(OperationMode mode, bool apply = true)
    {
        if (!RequireProfile(out var profile)) return;
        var title = (mode, apply) switch
        {
            (_, false) => "Считаю план",
            (OperationMode.Links, _) => "Переношу данные и ставлю ссылки",
            (OperationMode.Registry, _) => "Импортирую реестр",
            (OperationMode.Batches, _) => "Пересобираю Run.bat и Stop.bat",
            _ => "Применяю пакет"
        };
        if (apply && mode is OperationMode.All or OperationMode.Links && !await Ask(
                "Применить пакет к этому ПК?",
                $"Сборка «{profile.Name}».\n\n• данные программы будут перемещены (не скопированы) в пакет\n• на прежних путях останутся ссылки\n" + (mode == OperationMode.All ? "• reg пакета импортируется в реестр, Run.bat пересоберётся\n" : "") + "\nЗакрой программу (Stop.bat) перед применением. Вернуть данные назад — «Вернуть программу на C:».",
                "Применить", danger: true)) return;
        if (apply && mode == OperationMode.Registry && !await Ask(
                "Импортировать реестр пакета?",
                "Все .reg из пакета будут импортированы в реестр этого ПК под администратором.\n\nОтката нет. Импортируй только reg из пакетов, которые собрал сам.",
                "Импортировать", danger: true)) return;

        var (ok, result) = await RunOp(title, log =>
        {
            PortableEngine.ByteProgress = (done, total) => Dispatcher.BeginInvoke(() => _busyNote.Text = total > 0 ? $"перенесено {PackageItem.FormatSize(done)} из {PackageItem.FormatSize(total)}" : "");
            try { return PortableEngine.Execute(profile, new ExecutionOptions(apply, mode), log); }
            finally { PortableEngine.ByteProgress = null; }
        });
        if (!ok) return;
        Say(result.Success
            ? apply ? "✔ Готово." : "План готов. Ничего не изменено."
            : result.Holders.Count > 0
                ? $"✖ Не применено: файлы заняты ({string.Join(", ", result.Holders)}). Закрой программу («Закрыть программу (Stop.bat)») и повтори."
                : "✖ Завершено с ошибками — строки «ОШИБКА» выше.");
        if (apply) await AfterChangeAsync();
    }

    private async Task RestoreAsync()
    {
        if (!RequireProfile(out var profile)) return;
        var visit = _visit;
        var (ok, _) = await RunOp("План возврата на C:", log => PortableEngine.Restore(profile, apply: false, log));
        if (!ok || visit != _visit) return;
        if (!await Ask(
                $"Вернуть «{profile.Name}» на C:?",
                "План — в выводе под вкладками.\n\n• ссылки на C: будут сняты\n• данные из пакета переедут обратно на исходные пути\n• реестр не меняется (прежние значения ключей пакету неизвестны)\n\nЗакрой программу перед возвратом.",
                "Вернуть на C:", danger: true)) return;
        var (done, result) = await RunOp("Возвращаю данные на исходные пути", log => PortableEngine.Restore(profile, apply: true, log));
        if (!done) return;
        Say(result.Success ? "✔ Данные возвращены. Папку пакета можно удалить, если всё на месте." : "✖ Возврат завершён с ошибками — строки «ОШИБКА» выше.");
        await AfterChangeAsync();
    }

    private async Task RefreshProfileAsync()
    {
        if (!RequirePackage(out var root)) return;
        var visit = _visit;
        var (ok, found) = await RunOp("Сверяю пакет с правилами профиля", log => AutoPortableBuilder.RefreshProfileRules(root, apply: false, log));
        if (!ok || visit != _visit) return;
        if (found <= 0)
        {
            Say("✔ Пакет уже соответствует правилам профиля — обновлять нечего.");
            return;
        }

        if (!await Ask("Обновить пакет по правилам профиля?", "Что изменится — в выводе под вкладками. Run.bat пересоберётся.", "Обновить", danger: true)) return;
        var (done, code) = await RunOp("Обновляю пакет по правилам профиля", log => AutoPortableBuilder.RefreshProfileRules(root, apply: true, log));
        if (done) Say(code == 2 ? "⚠ Правила применены, но Run.bat пересобрать не удалось — смотри «ОШИБКА» выше." : "✔ Пакет обновлён по правилам профиля.");
        if (done) await AfterChangeAsync();
    }

    private async Task DiffAsync()
    {
        if (!RequireProfile(out var profile) || _item is not { } item) return;
        var (ok, fresh) = await RunOp("Сравниваю пакет с тем, что программа держит на C:", log => AutoPortableBuilder.DiffPackage(item.Path, profile.Name, log));
        if (ok) Say(fresh > 0 ? $"⚠ Новых папок вне пакета: {fresh}. Пакет устарел — пересобери его мастером или «Обновить по новым правилам»." : "✔ Новых папок вне пакета нет.");
    }

    private async Task FixAsync(string title, Func<string, bool, Action<string>, int> fix, string question)
    {
        if (!RequirePackage(out var root)) return;
        var visit = _visit;
        var (ok, found) = await RunOp(title, log => fix(root, false, log));
        if (!ok || visit != _visit) return;
        if (found <= 0)
        {
            Say("✔ Чинить нечего.");
            return;
        }

        if (!await Ask(question, "Находки — в выводе под вкладками. Изменения коснутся только этого пакета.", "Да, починить", danger: true)) return;
        var (done, _) = await RunOp(title.Replace("Ищу", "Чиню", StringComparison.Ordinal), log => fix(root, true, log));
        if (done) Say("✔ Готово.");
        if (done) await AfterChangeAsync();
    }

    private async Task ResealAsync()
    {
        if (!RequirePackage(out var root)) return;
        if (!await Ask(
                "Принять изменения в пакете?",
                "Линкер запомнит пакет таким, какой он сейчас, и перестанет ругаться. Делай это, только если сам его правил: чужую подмену .reg или Run.bat после этого уже не увидеть.",
                "Принять", danger: true)) return;
        var (ok, _) = await RunOp("Запоминаю пакет таким, какой он сейчас", log => PackageIntegrity.Write(root, log));
        if (ok) Say("✔ Изменения приняты.");
        if (ok) await AfterChangeAsync();
    }

    private async Task ZipAsync()
    {
        if (!RequirePackage(out var root)) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить пакет как ZIP",
            Filter = "ZIP-архив (*.zip)|*.zip",
            FileName = (Path.GetFileName(root.TrimEnd('\\')) is { Length: > 0 } n ? n : "package") + "_Portable.zip",
            InitialDirectory = Path.GetDirectoryName(root.TrimEnd('\\')) ?? root
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var zip = dialog.FileName;
        if (await Ui.AskZipWithoutLogin(this, root) is not { } withoutLogin) return;
        var (ok, result) = await RunOp("Пакую в ZIP", log => PackageArchiver.CreateZip(root, zip, log,
            (done, total) => Dispatcher.BeginInvoke(() => _busyNote.Text = total > 0 ? $"файлов {done} из {total}" : ""), withoutLogin));
        if (!ok) return;
        if (!result.Complete)
        {
            Say("⚠ ZIP создан, но неполный — раздавать нельзя. Смотри строки «НЕ ПРОЧИТАНО» / «пропущен файл» выше.");
            return;
        }

        Say("✔ ZIP готов: " + zip);
        OpenInExplorer(Path.GetDirectoryName(zip)!, select: zip);
    }

    private void CreateShortcut()
    {
        if (!RequireProfile(out var profile) || !RequirePackage(out var root)) return;
        var run = Path.Combine(root, "Run.bat");
        if (!File.Exists(run))
        {
            Say("Run.bat в пакете нет — сначала «Пересобрать Run.bat» или «Применить всё».");
            return;
        }

        var main = profile.AllBatches().FirstOrDefault(b => Path.GetFileName(PathTokens.Expand(b.Path, profile)).Equals("Run.bat", StringComparison.OrdinalIgnoreCase))
            ?? profile.AllBatches().FirstOrDefault();
        var iconExe = main is null ? "" : PathTokens.Expand(main.TargetExe, profile);
        var lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), SafeName(profile.Name) + ".lnk");
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            Say("Ярлык не создать: в системе отключён Windows Script Host. Запусти Run.bat из папки пакета или сделай ярлык вручную (правый клик по Run.bat → «Отправить» → «Рабочий стол»).");
            return;
        }

        object? shell = null, shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType)!;
            dynamic s = shell;
            shortcut = s.CreateShortcut(lnk);
            dynamic sc = shortcut;
            sc.TargetPath = run;
            sc.WorkingDirectory = root;
            if (!string.IsNullOrWhiteSpace(iconExe) && File.Exists(iconExe)) sc.IconLocation = iconExe + ",0";
            sc.Description = profile.Name + " (portable)";
            sc.Save();
            Say($"✔ Ярлык на рабочем столе: {lnk}" + (File.Exists(iconExe) ? $" (иконка из {Path.GetFileName(iconExe)})" : " (иконка по умолчанию)"));
            Say("Перенесёшь пакет в другое место — пересоздай ярлык: он хранит абсолютный путь.");
        }
        catch (Exception ex)
        {
            Say("✖ Ярлык не создан: " + ex.Message);
        }
        finally
        {
            if (shortcut is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
            if (shell is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }

        ShowOut();
    }

    // Run.bat и Stop.bat пакета — как двойной клик в Проводнике, в своём окне консоли.
    // Без прав администратора просим повышение: Run.bat ставит ссылки и импортирует reg.
    private void RunBatch(string file)
    {
        if (!RequirePackage(out var root)) return;
        if (OperationGate.Busy && file != "Stop.bat")
        {
            Say($"Сейчас выполняется: {OperationGate.What}. {file} меняет ссылки пакета, дождись конца и повтори.");
            return;
        }

        var path = file == "Run.bat" ? PackageLayout.RunScript(root) : Path.Combine(root, file);
        if (!File.Exists(path))
        {
            Say($"{file} в пакете нет — сначала «Пересобрать Run.bat» на этой вкладке.");
            return;
        }

        try
        {
            var info = new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = root };
            // Remove.bat просит права сам: реестр человека он чистит от его имени, а не от имени админа.
            if (!IsAdmin && file != PackageUndo.RemoveBat) info.Verb = "runas";
            Process.Start(info);
            Say(file == "Run.bat"
                ? "▶ Run.bat запущен в своём окне: восстановит ссылки и реестр и откроет программу."
                : file == PackageUndo.RemoveBat
                    ? "Remove.bat запущен в своём окне: спросит и отключит пакет от этого ПК."
                    : "■ Stop.bat запущен: закрывает программу пакета.");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Say($"{file} не запущен: запрос прав администратора отклонён.");
        }
        catch (Exception ex)
        {
            Say($"✖ {file} не запустился: {ex.Message}");
        }

        ShowOut();
    }

    private void OpenRegFolder()
    {
        if (!RequirePackage(out var root)) return;
        var reg = Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry");
        OpenInExplorer(Directory.Exists(reg) ? reg : root);
    }

    // ───────────── общий механизм операций ─────────────

    // Одна операция за раз. Работа — в фоне, вывод построчно в карточку и в журнал окна.
    // Ошибка не роняет окно: текст исключения уходит в вывод.
    private async Task<(bool Ok, T Value)> RunOp<T>(string title, Func<Action<string>, T> work, CancellationTokenSource? cancel = null)
    {
        if (_busy)
        {
            Say("Уже идёт другая операция — дождись её конца.");
            return (false, default!);
        }

        var name = _item?.Name ?? "";
        // Замок общий на окно: применение из карточки не должно идти поверх мастера или
        // обслуживания, а закрытие окна — обрывать перенос на середине.
        void Stop()
        {
            if (cancel is null || cancel.IsCancellationRequested) return;
            cancel.Cancel();
            _busyCancel.IsEnabled = false;
            _busyNote.Text = "Отменяю и возвращаю всё на место…";
            Logged?.Invoke($"{name}: отмена");
        }

        if (!OperationGate.TryEnter($"{title} ({name})", cancel is null ? null : Stop))
        {
            Say($"⚠ Сейчас выполняется: {OperationGate.What}. Дождись конца и повтори.");
            return (false, default!);
        }

        _busy = true;
        _busyItem = _item;
        _busyCancel.IsEnabled = true;
        _busyCancel.Visibility = cancel is null ? Visibility.Collapsed : Visibility.Visible;
        _out.Clear();
        ShowOut();
        _busyTitle.Text = $"{title}: {name}";
        _busyNote.Text = "";
        _busyBox.Visibility = Visibility.Visible;
        PaintActions();
        Logged?.Invoke($"{name}: {title}");
        // Вывод — только в карточку своего пакета; если открыли другую, строки всё равно идут в «Журнал».
        void Log(string line) => Dispatcher.BeginInvoke(() => { if (ReferenceEquals(_item, _busyItem)) AddOut(line); Logged?.Invoke($"{name}: {line}"); });
        try
        {
            var value = await Task.Run(() => work(Log));
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background); // строки лога доехали
            return (true, value);
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            var text = ex is UnauthorizedAccessException ? "нет прав. Запусти линкер от имени администратора." : ex.Message;
            Say("✖ " + text);
            return (false, default!);
        }
        finally
        {
            _busy = false;
            OperationGate.Leave();
            _busyBox.Visibility = Visibility.Collapsed;
            PaintActions();
            if (_item is not null) _verify.IsEnabled = CanVerify(_item);
        }
    }

    // После любого изменения: манифест заново, проверка заново — плитка и карточка не врут.
    // of — пакет операции: пока она шла, в карточке могли открыть другой.
    private async Task AfterChangeAsync(PackageItem? of = null)
    {
        if ((of ?? _item) is not { } item) return;
        if (ReferenceEquals(_item, item)) LoadConfig();
        await _lib.ReloadAsync(item);
        await _lib.VerifyAsync(item);
        if (ReferenceEquals(_item, item)) Refresh();
    }

    private bool RequirePackage(out string root)
    {
        root = _item?.Path ?? "";
        if (_item is null) return false;
        if (Directory.Exists(root)) return true;
        Say("Папки пакета нет: " + root + ". Диск отключён или пакет переместили — «Обновить список» в библиотеке.");
        return false;
    }

    private bool RequireProfile(out AppProfile profile)
    {
        profile = _profile!;
        if (_profile is not null) return true;
        Say("Действие недоступно: " + (_loadError is null ? "описание пакета ещё не прочитано." : "описание не читается — " + _loadError));
        return false;
    }

    private void Say(string line)
    {
        AddOut(line);
        Logged?.Invoke($"{_item?.Name}: {line}");
        ShowOut();
    }

    private void AddOut(string line)
    {
        var brush = line.StartsWith('✖') || line.Contains("ОШИБКА", StringComparison.Ordinal) ? Res<Brush>("Rose")
            : line.StartsWith('⚠') || line.StartsWith('!') ? Res<Brush>("Amber")
            : line.StartsWith('✔') ? Res<Brush>("Text")
            : Res<Brush>("Soft");
        _out.Add(new OutLine(PlainText.Of(line), brush));
        while (_out.Count > 400) _out.RemoveAt(0);
        if (_outList.Parent is ScrollViewer sv) sv.ScrollToEnd();
    }

    private void ShowOut() => _outBox.Visibility = _out.Count > 0 || _busy ? Visibility.Visible : Visibility.Collapsed;

    private void PaintActions()
    {
        foreach (var (button, admin) in _actions)
        {
            var allowed = !_busy && _item is not null && (!admin || IsAdmin);
            button.IsEnabled = allowed;
        }
    }

    internal void OpenInExplorer(string path, string? select = null)
    {
        try
        {
            var args = select is not null && File.Exists(select) ? $"/select,\"{select}\"" : $"\"{path}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Say($"✖ Не открылась папка {path}: {ex.Message}");
        }
    }

    // ───────────── подтверждение ─────────────

    // Вопрос поверх карточки, а не системным окном: тёмный, с явной кнопкой действия, Esc = нет.
    private Task<bool> Ask(string title, string body, string ok, bool danger)
    {
        _answer?.TrySetResult(false);
        var tcs = new TaskCompletionSource<bool>();
        _answer = tcs;
        _overlay.Children.Clear();
        _overlay.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0xC8, 0, 0, 0)) });
        var yes = new Button { Content = ok, Padding = new Thickness(18, 10, 18, 10), Margin = new Thickness(8, 0, 0, 0), IsDefault = false };
        if (danger)
        {
            yes.Background = Res<Brush>("Rose");
            yes.BorderBrush = Res<Brush>("Rose");
            yes.Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x12));
            yes.FontWeight = FontWeights.Bold;
        }
        else
        {
            yes.Style = Res<Style>("Primary");
        }

        var no = new Button { Content = "Отмена", Style = Res<Style>("Ghost"), Padding = new Thickness(18, 10, 18, 10) };
        void Done(bool v)
        {
            _overlay.Visibility = Visibility.Collapsed;
            _overlay.Children.Clear();
            tcs.TrySetResult(v);
        }

        yes.Click += (_, _) => Done(true);
        no.Click += (_, _) => Done(false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0), Children = { no, yes } };
        var box = new Border
        {
            Background = Res<Brush>("Surface"), BorderBrush = danger ? Res<Brush>("Rose") : Res<Brush>("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16), Padding = new Thickness(22), Margin = new Thickness(24), VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = body, Foreground = Res<Brush>("Soft"), FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) },
                    buttons
                }
            }
        };
        box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Done(false); e.Handled = true; } };
        _overlay.Children.Add(box);
        _overlay.Visibility = Visibility.Visible;
        no.Focus();
        return tcs.Task;
    }

    // Окно закрывает карточку по Esc: сначала закрываем вопрос, если он открыт.
    public bool HandleEscape()
    {
        if (_overlay.Visibility != Visibility.Visible) return false;
        _answer?.TrySetResult(false);
        _overlay.Visibility = Visibility.Collapsed;
        _overlay.Children.Clear();
        return true;
    }

    // ───────────── построители ─────────────

    private Button Act(string text, string tip, Func<Task> run, bool danger = false, bool admin = false, bool primary = false)
    {
        var b = MakeAction(text, tip, danger, admin, primary);
        b.Click += async (_, _) => await run();
        return b;
    }

    private Button Act(string text, string tip, Action run, bool danger = false, bool admin = false, bool primary = false)
    {
        var b = MakeAction(text, tip, danger, admin, primary);
        b.Click += (_, _) => run();
        return b;
    }

    private Button MakeAction(string text, string tip, bool danger, bool admin, bool primary)
    {
        var b = new Button
        {
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(12, 10, 12, 10),
            ToolTip = admin && !IsAdmin ? tip + "\n\nНужны права администратора: запусти линкер от имени администратора." : tip
        };
        ToolTipService.SetShowOnDisabled(b, true);
        System.Windows.Automation.AutomationProperties.SetName(b, text);
        if (primary) b.Style = Res<Style>("Primary");
        if (danger)
        {
            // Предупреждает рамка; сплошь красный текст на восьми кнопках уже ничего не выделял.
            b.BorderBrush = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0x6B, 0x81));
        }

        _actions.Add((b, admin));
        return b;
    }

    private static UniformGrid Grid2(UIElement a, UIElement b)
    {
        if (a is FrameworkElement fa) fa.Margin = new Thickness(0, 0, 4, 0);
        if (b is FrameworkElement fb) fb.Margin = new Thickness(4, 0, 0, 0);
        return new UniformGrid { Columns = 2, Children = { a, b }, Margin = new Thickness(0, 8, 0, 0) };
    }

    private static FrameworkElement Caption(string text, string? note = null, bool danger = false)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 22, 0, 4) };
        row.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Foreground = danger ? Res<Brush>("Rose") : Res<Brush>("Text"), Margin = new Thickness(0, 0, 10, 0) });
        if (note is not null) row.Children.Add(new TextBlock { Text = note, FontSize = 12, Foreground = danger ? Res<Brush>("Rose") : Res<Brush>("Ash"), Opacity = danger ? 0.8 : 1, VerticalAlignment = VerticalAlignment.Bottom });
        return row;
    }

    private static TextBlock Hint(string text) => new() { Text = text, Style = Res<Style>("MutedText"), Margin = new Thickness(0, 2, 0, 4) };

    private static DockPanel Issue(string glyph, string text, Brush brush)
    {
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
        row.Children.Add(new TextBlock { Text = glyph, FontWeight = FontWeights.Bold, Foreground = brush, Width = 22 });
        row.Children.Add(new TextBlock { Text = text, Foreground = Res<Brush>("Soft"), FontSize = 13, TextWrapping = TextWrapping.Wrap });
        return row;
    }

    private static FrameworkElement Field(string label, TextBox box, Button? extra)
    {
        var p = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Res<Brush>("Muted"), Margin = new Thickness(0, 0, 0, 4) });
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        var frame = new Border { Background = Res<Brush>("Surface2"), BorderBrush = Res<Brush>("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 0, 12, 0), Height = 38, Child = box };
        if (extra is null)
        {
            p.Children.Add(frame);
            return p;
        }

        var row = new DockPanel();
        extra.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(extra, Dock.Right);
        row.Children.Add(extra);
        row.Children.Add(frame);
        p.Children.Add(row);
        return p;
    }

    private static DataTemplate OutTemplate()
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(OutLine.Text)));
        text.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(OutLine.Brush)));
        text.SetValue(TextBlock.FontFamilyProperty, Res<FontFamily>("Mono"));
        text.SetValue(TextBlock.FontSizeProperty, 12.0);
        text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        text.SetValue(MarginProperty, new Thickness(0, 1, 0, 1));
        return new DataTemplate { VisualTree = text };
    }

    private static string SafeName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length == 0 ? "Portable" : clean;
    }

    private static bool DetectAdmin()
    {
        try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
        catch { return false; }
    }

    private static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);

    public sealed record OutLine(string Text, Brush Brush);
}
