namespace ClubPortableLinker.Wpf;

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Shapes = System.Windows.Shapes;

// Мастер «портировать программу»: только оболочка над PortWizard — полоса этапов, журнал,
// вопросы оператору и итог. Шаги идут в отдельном STA-потоке (внутри COM-ярлыки), окно получает
// WizardEvent/строки журнала через Dispatcher, а на WizardPrompt отвечает модальным окном.
public sealed class WizardView : UserControl, IWizardHost
{
    private static readonly WizardStage[] Stages =
    [
        WizardStage.Preflight, WizardStage.Identify, WizardStage.Decide, WizardStage.Install,
        WizardStage.FirstRun, WizardStage.Build, WizardStage.Verify, WizardStage.Drill
    ];

    private readonly TextBox _source = new();
    private readonly CheckBox _silent = new() { Content = "Тихая установка (если установщик умеет)" };
    private readonly CheckBox _planOnly = new() { Content = "Только решить — ничего не ставить и не переносить", ToolTip = "Мастер распознает программу и скажет, нужен ли пакет и какой. На диске ничего не меняется." };
    private readonly CheckBox _skipFirstRun = new() { Content = "Без первого запуска", ToolTip = "Не запускать программу перед сборкой. Настройки и вход, которые создаются при первом старте, в пакет не попадут." };
    private readonly CheckBox _skipDrill = new() { Content = "Без репетиции чистого ПК", ToolTip = "Не прогонять откат и запуск Run.bat после сборки. Быстрее, но без доказательства, что пакет поднимется." };
    private readonly CheckBox _forceFull = new() { Content = "Полный пакет, даже если линкер не нужен", ToolTip = "Вердикт «не нужен» или «только reg» не спрашивать — сразу собрать полный пакет." };
    private readonly Button _go = new() { Content = "Портировать" };
    private readonly Button _resume = new() { Content = "Продолжить прерванное" };
    private readonly Button _openPackage = new() { Content = "Открыть пакет" };
    private readonly Button _openShot = new() { Content = "Снимок окна репетиции" };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly ObservableCollection<LogLine> _log = [];
    private readonly ScrollViewer _logScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly Dictionary<WizardStage, StageCell> _cells = [];
    private CancellationTokenSource? _cts;
    private Thread? _worker;

    public WizardReport? Report { get; private set; }

    // Карточка «Что портируем»: живёт в CreateView над названием и папкой пакета.
    public Border SourceCard { get; }

    // До OnFinished, а не до смерти потока: иначе кнопки соседей обновлялись раньше, чем поток
    // успевал умереть, и оставались серыми.
    public bool IsBusy => _worker is not null;

    // Название и «Куда собрать» живут в общей карточке раздела «Создать пакет».
    public Func<string>? NameText { get; set; }
    public Func<string>? DestinationText { get; set; }
    public Action<string, string>? FillTarget { get; set; }

    // Мастер закончил: окно обновляет библиотеку и пишет итог в свой журнал.
    public event Action<WizardReport>? Finished;

    // Строки журнала мастера дублируются в общий журнал сессии.
    public event Action<string>? Logged;

    public WizardView()
    {
        // Заголовок раздела рисует CreateView, здесь только сам мастер. Поле «что портируем»
        // отдаётся отдельной карточкой: CreateView ставит её первой, над названием и папкой.
        var root = new DockPanel();

        var pickFile = Ui.Btn("Файл…", tip: "Exe программы или её установщик.");
        var pickFolder = Ui.Btn("Папка…", tip: "Папка уже установленной программы.");
        pickFile.Click += (_, _) => PickFile();
        pickFolder.Click += (_, _) => PickFolder();
        _source.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) Start(null, null); };
        var checks = new WrapPanel();
        foreach (var box in new[] { _silent, _planOnly, _skipFirstRun, _skipDrill, _forceFull })
        {
            box.Margin = new Thickness(0, 4, 24, 4);
            checks.Children.Add(box);
        }

        SourceCard = Ui.Card(new StackPanel
        {
            Children =
            {
                Ui.Caption("Что портируем"),
                Ui.LabeledRow("Exe программы, её установщик, папка или ссылка на установщик", Ui.Field(_source, "C:\\Program Files\\…, setup.exe или https://…", "Что портировать: exe, установщик, папка или ссылка"), pickFile, pickFolder),
                checks
            }
        });

        // ── запуск, состояние и итог в одной строке ──
        var run = new DockPanel { Margin = new Thickness(0, 4, 0, 22) };
        _go.Style = Res<Style>("Primary");
        _go.Padding = new Thickness(26, 11, 26, 11);
        _go.Click += (_, _) => Start(null, null);
        run.Children.Add(_go);
        foreach (var (button, dock, margin) in new[] { (_resume, Dock.Left, new Thickness(10, 0, 0, 0)), (_openPackage, Dock.Right, new Thickness(8, 0, 0, 0)), (_openShot, Dock.Right, new Thickness(8, 0, 0, 0)) })
        {
            button.Style = Res<Style>("Ghost");
            button.Margin = margin;
            button.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(button, dock);
            run.Children.Add(button);
        }

        _resume.Click += (_, _) => ResumeLast();
        _openPackage.Click += (_, _) => OpenPath(Report?.PackageFolder);
        _openShot.Click += (_, _) => OpenPath(Report?.DrillScreenshotPath);
        _summary.Margin = new Thickness(18, 0, 12, 0);
        run.Children.Add(_summary);
        DockPanel.SetDock(run, Dock.Top);
        root.Children.Add(run);

        // ── полоса этапов ──
        var strip = new UniformGrid { Rows = 1, Columns = Stages.Length, Margin = new Thickness(0, 0, 0, 20) };
        for (var i = 0; i < Stages.Length; i++)
        {
            var cell = new StageCell(Stages[i], i + 1, i > 0);
            _cells[Stages[i]] = cell;
            strip.Children.Add(cell);
        }

        DockPanel.SetDock(strip, Dock.Top);
        root.Children.Add(strip);

        // ── журнал ──
        var lines = new ItemsControl { ItemsSource = _log, ItemTemplate = LogTemplate() };
        _logScroll.Content = lines;
        var empty = new TextBlock { Text = "Здесь появится ход работы: что нашёл мастер, что перенёс и чем кончилась проверка.", FontSize = 13, Foreground = Res<Brush>("Ash"), TextWrapping = TextWrapping.Wrap, IsHitTestVisible = false };
        _log.CollectionChanged += (_, _) => empty.Visibility = _log.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        root.Children.Add(new Border
        {
            Background = Res<Brush>("Panel"), BorderBrush = Res<Brush>("LineSoft"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(16), Child = new Grid { Children = { empty, _logScroll } },
            // Мастер живёт в прокручиваемом разделе: без потолка журнал рос бы бесконечно.
            MinHeight = 200, MaxHeight = 420
        });

        Content = root;
        ResetView();
        Loaded += (_, _) => _resume.Visibility = SafeHasUnfinished() ? Visibility.Visible : Visibility.Collapsed;
    }

    // Вход из библиотеки/меню: сразу открыть выбор файла, если поле пустое и мастер не идёт.
    public void Prepare(string? source = null)
    {
        if (!string.IsNullOrWhiteSpace(source) && !IsBusy) _source.Text = source;
        _source.Focus();
    }

    // Остановить при закрытии окна. true — остановка запрошена: окно закроется после Finished.
    // Закрыть его сразу нельзя — процесс умер бы вместе с потоком мастера посреди переноса.
    public bool ConfirmStop() => AskStop(closing: true);

    public bool IsStopping => _cts is { IsCancellationRequested: true };

    private bool AskStop(bool closing)
    {
        if (_cts is { IsCancellationRequested: true }) return true;
        if (!Ui.Confirm(this, "Остановить мастер?",
                "Мастер ещё работает. Сделанное сохранится, продолжить можно кнопкой «Продолжить прерванное».",
                closing ? "Остановить и закрыть" : "Остановить", "Не останавливать")) return false;
        // Отмена срабатывает между этапами: перенос посреди robocopy не обрываем.
        if (!IsBusy) return true; // закончил, пока висел вопрос
        _cts?.Cancel();
        SetSummary(closing ? "Доделываю текущий этап, потом окно закроется само…" : "Доделываю текущий этап и останавливаюсь…", "Amber");
        OperationGate.Report("Останавливаюсь: доделываю текущий этап");
        return true;
    }

    // ───────────── запуск ─────────────

    private void PickFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Программы и установщики|*.exe;*.msi|Все файлы|*.*",
            Title = "Exe программы или её установщик"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) _source.Text = dialog.FileName;
    }

    private void PickFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Папка установленной программы" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) _source.Text = dialog.FolderName;
    }

    private static bool SafeHasUnfinished()
    {
        try { return WizardBackend.FindUnfinished().Count > 0; }
        catch { return false; }
    }

    // Название и папка, которые подставило «Продолжить прерванное»: для другой программы они не годятся.
    private (string Source, string Name, string Destination)? _filled;

    private void ResumeLast()
    {
        if (IsBusy) return;
        var unfinished = WizardBackend.FindUnfinished();
        if (unfinished.Count == 0)
        {
            _resume.Visibility = Visibility.Collapsed;
            return;
        }

        var (folder, state) = unfinished[0];
        _source.Text = state.Source;
        FillTarget?.Invoke(state.Name, state.Destination);
        _filled = (state.Source, state.Name, state.Destination);
        Start(state, folder);
    }

    private void Start(WizardState? resume, string? resumeFolder)
    {
        if (IsBusy) return;
        if (resume is null && string.IsNullOrWhiteSpace(_source.Text))
        {
            SetSummary("Сначала выбери, что портировать: exe, установщик или папку.", "Amber");
            return;
        }

        if (resume is null && _filled is { } old && _source.Text.Trim().Trim('"') != old.Source)
        {
            if (NameText?.Invoke() == old.Name && DestinationText?.Invoke() == old.Destination) FillTarget?.Invoke("", "");
            _filled = null;
        }

        var name = NameText?.Invoke();
        var destination = DestinationText?.Invoke()?.Trim().Trim('"');
        var request = new WizardRequest
        {
            Source = resume?.Source ?? _source.Text.Trim().Trim('"'),
            Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
            Destination = string.IsNullOrWhiteSpace(destination) ? null : destination,
            Silent = _silent.IsChecked == true,
            PlanOnly = _planOnly.IsChecked == true,
            SkipFirstRun = _skipFirstRun.IsChecked == true,
            SkipDrill = _skipDrill.IsChecked == true,
            ForceFull = _forceFull.IsChecked == true,
            FirstRunSeconds = null,
            InImage = ModeDecider.ParseInImage(LinkerSettings.Shared.LaunchersInImage)
        };

        // Одна тяжёлая операция на окно: мастер не стартует поверх сборки/применения.
        if (!OperationGate.TryEnter("мастер «Портировать программу»", () => AskStop(closing: false)))
        {
            SetSummary($"Сейчас выполняется: {OperationGate.What}. Дождись конца и повтори.", "Amber");
            return;
        }

        _go.IsEnabled = false;
        _resume.Visibility = Visibility.Collapsed;
        _log.Clear();
        ResetView();
        SetSummary("Работаю…", "Text");
        _cts = new CancellationTokenSource();
        var wizard = new PortWizard(this, new WizardBackend { Cancellation = _cts.Token }) { Cancellation = _cts.Token };
        _worker = new Thread(() =>
        {
            WizardReport report;
            try
            {
                report = wizard.Run(request, resume, resumeFolder);
            }
            catch (Exception ex)
            {
                // PortWizard сам ловит поломки этапов; сюда долетает только совсем неожиданное.
                Program.AppendCrashLog("мастер (WPF): " + ex);
                report = new WizardReport { Name = request.Name ?? "", Source = request.Source, Summary = "Мастер упал: " + ex.Message };
            }

            Post(() => OnFinished(report));
        })
        {
            IsBackground = true,
            Name = "PortWizard"
        };
        _worker.SetApartmentState(ApartmentState.STA);
        _worker.Start();
    }

    private void OnFinished(WizardReport report)
    {
        _worker = null;
        OperationGate.Leave();
        Report = report;
        _go.IsEnabled = true;
        var failed = report.Stages.Any(s => s.State == StageState.Failed);
        SetSummary(report.Summary, report.Success ? "Green" : failed && !IsStopping ? "Rose" : "Amber");
        _openPackage.Visibility = report.PackageFolder is not null && Directory.Exists(report.PackageFolder) ? Visibility.Visible : Visibility.Collapsed;
        _openShot.Visibility = report.DrillScreenshotPath is not null && File.Exists(report.DrillScreenshotPath) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var todo in report.OperatorTodo.Distinct())
        {
            AddLine("Сделать: " + todo, "Amber");
        }

        _resume.Visibility = SafeHasUnfinished() ? Visibility.Visible : Visibility.Collapsed;
        Finished?.Invoke(report);
    }

    private void ResetView()
    {
        foreach (var cell in _cells.Values) cell.Set(StageState.Pending, "");
        _openPackage.Visibility = Visibility.Collapsed;
        _openShot.Visibility = Visibility.Collapsed;
        if (!IsBusy && _log.Count == 0)
        {
            SetSummary("Мастер сам решит, нужен ли пакет, поставит, запустит, соберёт, проверит и отрепетирует чистый ПК.", "Soft");
        }
    }

    private void SetSummary(string text, string brush)
    {
        _summary.Text = text;
        _summary.Foreground = Res<Brush>(brush);
    }

    private static void OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path))) return;
        try { Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true })?.Dispose(); }
        catch { /* нет ассоциации — не страшно */ }
    }

    // ───────────── IWizardHost ─────────────

    void IWizardHost.Report(WizardEvent e) => Post(() =>
    {
        if (e.Stage != WizardStage.Done && _cells.TryGetValue(e.Stage, out var cell)) cell.Set(e.State, e.Text);
        if (IsBusy && !IsStopping && e.State is StageState.Running or StageState.WaitingOperator) OperationGate.Report($"{PortWizard.StageTitle(e.Stage)}: {e.Text}");
    });

    void IWizardHost.Log(string line) => Post(() => AddLine(line, null));

    string IWizardHost.Ask(WizardPrompt prompt)
    {
        try
        {
            return Dispatcher.Invoke(() => PromptWindow.Ask(Window.GetWindow(this), prompt));
        }
        catch
        {
            // окно закрылось или диспетчер остановлен — отвечать некому
            return prompt.DismissAction;
        }
    }

    private void Post(Action action)
    {
        try
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(action);
        }
        catch
        {
            // окно закрылось — показывать уже некому
        }
    }

    private void AddLine(string line, string? brush)
    {
        brush ??= line.Contains("ОШИБКА", StringComparison.OrdinalIgnoreCase) || line.StartsWith('✖') ? "Rose" : "Soft";
        _log.Add(new LogLine(PlainText.Of(line), Res<Brush>(brush)));
        _logScroll.ScrollToEnd();
        Logged?.Invoke(line);
    }

    // ───────────── разметка ─────────────

    private static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);

    private static DataTemplate LogTemplate()
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(LogLine.Text)));
        text.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(LogLine.Brush)));
        text.SetValue(TextBlock.FontFamilyProperty, Res<FontFamily>("Mono"));
        text.SetValue(TextBlock.FontSizeProperty, 12.5);
        text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        text.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 0, 2));
        return new DataTemplate { VisualTree = text };
    }

    private sealed record LogLine(string Text, Brush Brush);

    // Этап на полосе: кружок с номером/значком, линия к предыдущему, название и статус.
    // Идущий этап и этап, ждущий оператора, пульсируют ореолом.
    private sealed class StageCell : Grid
    {
        private readonly Shapes.Ellipse _halo = new() { Width = 34, Height = 34, IsHitTestVisible = false, Opacity = 0 };
        private readonly Shapes.Ellipse _dot = new() { Width = 24, Height = 24, StrokeThickness = 1.6 };
        private readonly TextBlock _glyph = new() { FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private readonly Shapes.Rectangle? _line;
        private readonly TextBlock _title = new() { FontWeight = FontWeights.SemiBold, FontSize = 12.5, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 8, 3, 0) };
        private readonly TextBlock _text = new() { FontSize = 11.5, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 4, 4, 0), MaxHeight = 48, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly int _number;

        public StageCell(WizardStage stage, int number, bool withLine)
        {
            _number = number;
            _title.Text = PortWizard.StageTitle(stage);
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(34) });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (withLine)
            {
                // Линия от центра предыдущей ячейки до своего кружка: левая половина ячейки.
                _line = new Shapes.Rectangle { Height = 2, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
                _line.SetBinding(WidthProperty, new System.Windows.Data.Binding(nameof(ActualWidth)) { Source = this, Converter = HalfMinus.Instance });
                Children.Add(_line);
            }

            var badge = new Grid { Width = 34, Height = 34, HorizontalAlignment = HorizontalAlignment.Center };
            badge.Children.Add(_halo);
            badge.Children.Add(_dot);
            badge.Children.Add(_glyph);
            Children.Add(badge);
            SetRow(_title, 1);
            SetRow(_text, 2);
            Children.Add(_title);
            Children.Add(_text);
        }

        public void Set(StageState state, string text)
        {
            var color = state switch
            {
                StageState.Done => Res<Brush>("Green"),
                StageState.Warning => Res<Brush>("Amber"),
                StageState.Failed => Res<Brush>("Rose"),
                StageState.Running or StageState.WaitingOperator => Res<Brush>("Violet"),
                StageState.Skipped => Res<Brush>("Line"),
                _ => Res<Brush>("Ash")
            };
            var quiet = state is StageState.Pending or StageState.Skipped;
            _dot.Fill = quiet ? Res<Brush>("Surface") : color;
            _dot.Stroke = color;
            _glyph.Text = state switch
            {
                StageState.Done => "✓",
                StageState.Warning => "!",
                StageState.Failed => "×",
                StageState.Skipped => "–",
                StageState.WaitingOperator => "⏸",
                _ => _number.ToString()
            };
            _glyph.Foreground = quiet ? Res<Brush>("Muted") : Brushes.Black;
            if (_line is not null) _line.Fill = state == StageState.Pending ? Res<Brush>("LineSoft") : color;
            _title.Foreground = state == StageState.Pending ? Res<Brush>("Ash") : Res<Brush>("Text");
            _text.Text = text;
            _text.Foreground = Res<Brush>("Muted");
            _halo.Fill = color;

            if (state is StageState.Running or StageState.WaitingOperator && Motion.On)
            {
                _halo.BeginAnimation(OpacityProperty, Motion.Ambient(new DoubleAnimation(0.35, 0, TimeSpan.FromMilliseconds(1100)) { RepeatBehavior = RepeatBehavior.Forever }));
            }
            else
            {
                _halo.BeginAnimation(OpacityProperty, null);
                _halo.Opacity = 0;
            }
        }
    }

    private sealed class HalfMinus : System.Windows.Data.IValueConverter
    {
        public static readonly HalfMinus Instance = new();

        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            value is double w ? Math.Max(0, w / 2 - 20) : 0.0;

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

// Вопрос мастера: заголовок, текст и кнопки действий. Таймаут — обратный отсчёт на главной
// кнопке: «нажал и забыл» не должен висеть сутки из-за одного окна.
public sealed class PromptWindow : Window
{
    private readonly WizardPrompt _prompt;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Button? _defaultButton;
    private string _defaultLabel = "";
    private int _left;

    public string? Answer { get; private set; }

    // cancel — ответ на крестик и Esc.
    private PromptWindow(WizardPrompt prompt, string cancel)
    {
        _prompt = prompt;
        DarkFrame.Attach(this);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Escape) return;
            e.Handled = true;
            Answer = cancel;
            Close();
        };

        Title = prompt.Title;
        Background = Res("Panel");
        Foreground = Res("Text");
        FontFamily = (FontFamily)Application.Current.FindResource("Body");
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Topmost = true;

        var stack = new StackPanel { Margin = new Thickness(26, 22, 26, 22), MaxWidth = 560 };
        stack.Children.Add(new TextBlock { Text = prompt.Title, FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock { Text = prompt.Text, Foreground = Res("Soft"), FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 20) });
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var action in prompt.Actions)
        {
            var primary = action.Id == prompt.DefaultAction;
            var button = new Button
            {
                Content = action.Label,
                Style = (Style)Application.Current.FindResource(primary ? "Primary" : "Ghost"),
                Margin = new Thickness(10, 8, 0, 0),
                Padding = new Thickness(18, 10, 18, 10),
                IsDefault = primary
            };
            var id = action.Id;
            button.Click += (_, _) => { Answer = id; Close(); };
            buttons.Children.Add(button);
            if (primary)
            {
                _defaultButton = button;
                _defaultLabel = action.Label;
            }
        }

        stack.Children.Add(buttons);
        Content = stack;
        Loaded += (_, _) => _defaultButton?.Focus();

        if (prompt.TimeoutSeconds is { } timeout)
        {
            _left = timeout;
            Tick();
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        }

        Closed += (_, _) => _timer.Stop();
    }

    public static string Ask(Window? owner, WizardPrompt prompt, string? cancel = null)
    {
        cancel ??= prompt.DismissAction;
        try
        {
            var window = new PromptWindow(prompt, cancel);
            if (owner is { IsLoaded: true }) window.Owner = owner;
            else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.ShowDialog();
            return window.Answer ?? cancel;
        }
        catch (Exception ex)
        {
            Program.AppendCrashLog("окно вопроса не открылось: " + ex);
            return cancel;
        }
    }

    private void Tick()
    {
        if (_defaultButton is null) return;
        if (_left <= 0)
        {
            _timer.Stop();
            Answer = _prompt.DefaultAction;
            Close();
            return;
        }

        _defaultButton.Content = $"{_defaultLabel} ({_left})";
        _left--;
    }

    private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);
}
