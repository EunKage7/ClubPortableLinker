namespace ClubPortableLinker.Wpf;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

// «Лаунчеры на ПК» в новом окне: какие известные лаунчеры стоят на этом ПК, какой режим им
// нужен (не нужен / только reg / полный) и почему, плюс вопрос «стоят ли лаунчеры в образе C:»,
// от которого режим зависит. Портирование найденного лаунчера уходит в мастер: он сам ещё раз
// решает режим, спрашивает подтверждение на непроверенном «не нужен» и собирает пакет.
public sealed class LaunchersView : UserControl
{
    private readonly LinkerSettings _settings = LinkerSettings.Load();
    private readonly StackPanel _rows = new();
    private readonly TextBox _filter = new();
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _scan = new() { Content = "Сканировать ПК" };
    private readonly List<(InImageAnswer Value, Button Button)> _inImage = [];
    private List<LauncherStatus> _statuses = [];
    private Dictionary<string, LauncherVerdict> _verdicts = new(StringComparer.OrdinalIgnoreCase);
    private bool _scanned;

    // Портировать папку лаунчера мастером (окно открывает раздел мастера с готовым путём).
    public event Action<string>? PortRequested;

    public event Action<string>? Logged;

    public LaunchersView()
    {
        var root = new DockPanel { Margin = new Thickness(28, 24, 28, 24) };

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = "Лаунчеры на ПК", Style = Res<Style>("H1") });
        titles.Children.Add(_summary);
        _summary.Style = Res<Style>("MutedText");
        _scan.Style = Res<Style>("Primary");
        _scan.Padding = new Thickness(20, 10, 20, 10);
        _scan.VerticalAlignment = VerticalAlignment.Top;
        _scan.Click += async (_, _) => await ScanAsync();
        DockPanel.SetDock(_scan, Dock.Right);
        head.Children.Add(_scan);
        head.Children.Add(titles);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        // Вопрос про образ: один на клуб, ответ живёт в linker.settings.json.
        var image = new Border
        {
            Background = Res<Brush>("Panel"), BorderBrush = Res<Brush>("LineSoft"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 0, 0, 16)
        };
        var imageRow = new DockPanel();
        var choices = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (value, label) in new[] { (InImageAnswer.Yes, "Да, в образе"), (InImageAnswer.No, "Нет, ставятся отдельно"), (InImageAnswer.Unknown, "Не знаю") })
        {
            var button = new Button { Content = label, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 8, 14, 8) };
            var v = value;
            button.Click += (_, _) => SetInImage(v);
            choices.Children.Add(button);
            _inImage.Add((value, button));
        }

        DockPanel.SetDock(choices, Dock.Right);
        imageRow.Children.Add(choices);
        var question = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        question.Children.Add(new TextBlock { Text = "Лаунчеры стоят в образе C:?", FontWeight = FontWeights.SemiBold, FontSize = 15 });
        question.Children.Add(new TextBlock
        {
            Text = "В образе — Ubisoft, EA, Battle.net хватит reg игр, Wargaming — ярлыка. Не в образе — нужен полный портабл. Не знаю — соберу полный, он работает в обоих случаях.",
            Style = Res<Style>("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 16, 0)
        });
        imageRow.Children.Add(question);
        image.Child = imageRow;
        DockPanel.SetDock(image, Dock.Top);
        root.Children.Add(image);

        var filterBox = new Border
        {
            Background = Res<Brush>("Surface2"), BorderBrush = Res<Brush>("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 0, 12, 0), Height = 40, Width = 300,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12)
        };
        var hint = new TextBlock { Text = "Фильтр: имя лаунчера или путь", Foreground = Res<Brush>("Ash"), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        _filter.TextChanged += (_, _) => { hint.Visibility = _filter.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; Render(); };
        System.Windows.Automation.AutomationProperties.SetName(_filter, "Фильтр лаунчеров");
        filterBox.Child = new Grid { Children = { hint, _filter } };
        DockPanel.SetDock(filterBox, Dock.Top);
        root.Children.Add(filterBox);

        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _rows });
        Content = root;
        PaintInImage();
        _summary.Text = "Нажми «Сканировать ПК»: линкер проверит типовые папки известных лаунчеров и скажет, какой режим нужен каждому.";
    }

    // Первый показ раздела — скан сам, без лишнего клика.
    public async Task EnsureScannedAsync()
    {
        if (!_scanned) await ScanAsync();
    }

    private InImageAnswer InImage => ModeDecider.ParseInImage(_settings.LaunchersInImage);

    private async Task ScanAsync()
    {
        _scan.IsEnabled = false;
        _summary.Text = "Ищу лаунчеры…";
        var inImage = InImage;
        try
        {
            var (statuses, verdicts) = await Task.Run(() =>
            {
                var found = LauncherCatalog.DetectAll();
                return (found, Compute(found, inImage));
            });
            _statuses = statuses.ToList();
            _verdicts = verdicts;
            _scanned = true;
            var here = _statuses.Count(s => s.Installed);
            _summary.Text = $"Известно лаунчеров: {_statuses.Count}, на этом ПК: {here}. Наведи на строку — почему такой режим.";
            Logged?.Invoke($"Лаунчеры: известно {_statuses.Count}, найдено {here}.");
        }
        catch (Exception ex)
        {
            _summary.Text = "Скан лаунчеров не удался: " + ex.Message;
            Logged?.Invoke("✖ Скан лаунчеров: " + ex.Message);
        }
        finally
        {
            _scan.IsEnabled = true;
        }

        Render();
    }

    private static Dictionary<string, LauncherVerdict> Compute(IEnumerable<LauncherStatus> statuses, InImageAnswer inImage)
    {
        var result = new Dictionary<string, LauncherVerdict>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var recipes = ModeDecider.LoadRecipes();
            foreach (var s in statuses)
            {
                result[s.Launcher.Name] = ModeDecider.Decide(s.Launcher, inImage, recipes, s.Folder);
            }
        }
        catch
        {
            // Вердикт — подсказка: его поломка не должна прятать таблицу лаунчеров.
        }

        return result;
    }

    private void SetInImage(InImageAnswer value)
    {
        _settings.LaunchersInImage = ModeDecider.InImageText(value);
        _settings.Save();
        if (_settings.LastSaveError is not null)
        {
            Logged?.Invoke("✖ Ответ про образ не сохранён: " + _settings.LastSaveError);
        }

        PaintInImage();
        // Вердикты по уже найденным папкам — без повторного скана диска.
        _verdicts = Compute(_statuses, value);
        Render();
    }

    private void PaintInImage()
    {
        var current = InImage;
        foreach (var (value, button) in _inImage)
        {
            button.Style = Res<Style>(value == current ? "Primary" : "Ghost");
        }
    }

    private void Render()
    {
        _rows.Children.Clear();
        if (!_scanned) return;
        var q = _filter.Text.Trim();
        _rows.Children.Add(HeaderRow());
        foreach (var s in _statuses.OrderByDescending(s => s.Installed).ThenBy(s => s.Launcher.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (q.Length > 0 && s.Launcher.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                (s.Folder ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            _rows.Children.Add(Row(s, _verdicts.GetValueOrDefault(s.Launcher.Name)));
        }
    }

    private static Grid Columns()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        return grid;
    }

    private static UIElement HeaderRow()
    {
        var grid = Columns();
        grid.Margin = new Thickness(14, 0, 14, 6);
        string[] heads = ["ЛАУНЧЕР", "ПУТЬ НА ЭТОМ ПК", "РЕЖИМ", ""];
        for (var i = 0; i < heads.Length; i++)
        {
            var t = new TextBlock { Text = heads[i], FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Res<Brush>("Ash") };
            Grid.SetColumn(t, i);
            grid.Children.Add(t);
        }

        return grid;
    }

    private UIElement Row(LauncherStatus s, LauncherVerdict? verdict)
    {
        var grid = Columns();
        var name = new TextBlock { Text = s.Launcher.Name, FontWeight = FontWeights.SemiBold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var path = new TextBlock
        {
            Text = s.Installed ? s.Folder : "не найден",
            Style = Res<Style>("PathText"),
            Foreground = Res<Brush>(s.Installed ? "Soft" : "Ash"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 12, 0)
        };
        Grid.SetColumn(path, 1);
        grid.Children.Add(name);
        grid.Children.Add(path);

        if (verdict is not null)
        {
            var pill = new Border
            {
                CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 3, 10, 3), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                BorderBrush = Res<Brush>(verdict.Effective switch { LauncherMode.Full => "Silver", LauncherMode.Reg => "Amber", _ => "Line" }),
                Child = new TextBlock { Text = verdict.Pill, FontSize = 12, Foreground = Res<Brush>(verdict.Effective == LauncherMode.None ? "Muted" : "Text") }
            };
            if (!verdict.Verified && verdict.Recommended != LauncherMode.Full)
            {
                // Непроверенный на откате режим — пунктиром, как «нужна проверка» в библиотеке.
                pill.BorderBrush = Res<Brush>("Amber");
            }

            Grid.SetColumn(pill, 2);
            grid.Children.Add(pill);
        }

        if (s.Installed)
        {
            // Уже в пакете — мастер не пересобирает, а проверяет и репетирует этот пакет.
            var portable = verdict?.IsPortableNow == true;
            var port = new Button
            {
                Content = portable ? "Проверить пакет" : "Портировать", Style = Res<Style>("Ghost"),
                Padding = new Thickness(14, 7, 14, 7), HorizontalAlignment = HorizontalAlignment.Right,
                ToolTip = portable ? "Мастер найдёт пакет этого лаунчера, проверит его и отрепетирует чистый ПК" : "Мастер решит режим, соберёт пакет, проверит и отрепетирует чистый ПК"
            };
            var folder = s.Folder!;
            port.Click += (_, _) => PortRequested?.Invoke(folder);
            Grid.SetColumn(port, 3);
            grid.Children.Add(port);
        }

        var row = new Border
        {
            Background = Res<Brush>(s.Installed ? "Panel" : "Bg"), BorderBrush = Res<Brush>("LineSoft"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 6),
            Child = grid, ToolTip = Tip(s, verdict), Opacity = s.Installed ? 1 : 0.7
        };
        ToolTipService.SetShowDuration(row, 60000);
        return row;
    }

    // Почему такой режим и оба варианта «в образе / не в образе» — до сборки, а не после.
    private static string Tip(LauncherStatus s, LauncherVerdict? verdict)
    {
        var tip = string.IsNullOrWhiteSpace(s.Launcher.Notes) ? s.Launcher.Hint : s.Launcher.Hint + Environment.NewLine + s.Launcher.Notes;
        if (verdict is null) return tip;
        tip += Environment.NewLine + Environment.NewLine + "Режим: " + verdict.Pill + " — " + verdict.Reason;
        if (verdict.Recommended != LauncherMode.Full)
        {
            tip += Environment.NewLine + verdict.IfInImage + Environment.NewLine + verdict.IfNotInImage;
        }

        if (!verdict.Verified && verdict.Recommended != LauncherMode.Full)
        {
            tip += Environment.NewLine + "Режим не проверен на откате — гипотеза.";
        }

        foreach (var w in verdict.Warnings) tip += Environment.NewLine + "⚠ " + w;
        return tip;
    }

    private static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);
}
