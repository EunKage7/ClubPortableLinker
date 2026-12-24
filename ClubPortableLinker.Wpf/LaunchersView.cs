namespace ClubPortableLinker.Wpf;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

// «Лаунчеры на ПК»: какие известные лаунчеры стоят на этом ПК, какой режим им
// нужен (не нужен / только reg / полный) и почему, плюс вопрос «стоят ли лаунчеры в образе C:»,
// от которого режим зависит. Портирование найденного лаунчера уходит в мастер: он сам ещё раз
// решает режим, спрашивает подтверждение на непроверенном «не нужен» и собирает пакет.
public sealed class LaunchersView : UserControl
{
    private readonly LinkerSettings _settings = LinkerSettings.Shared;
    private readonly StackPanel _rows = CreateRows();
    private readonly TextBox _filter = new();
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _scan = new() { Content = "Сканировать ПК" };
    private readonly List<(InImageAnswer Value, Button Button)> _inImage = [];
    private List<LauncherStatus> _statuses = [];
    private Dictionary<string, LauncherVerdict> _verdicts = new(StringComparer.OrdinalIgnoreCase);
    private bool _scanned;
    private readonly HashSet<string> _open = new(StringComparer.OrdinalIgnoreCase);

    private static StackPanel CreateRows()
    {
        var rows = new StackPanel();
        Grid.SetIsSharedSizeScope(rows, true);
        return rows;
    }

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
        foreach (var (value, label) in new[] { (InImageAnswer.Yes, "Да, остаются"), (InImageAnswer.No, "Нет, пропадают"), (InImageAnswer.Unknown, "Не знаю") })
        {
            var button = new Button { Content = label, Style = Res<Style>("Ghost"), Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 8, 14, 8) };
            var v = value;
            button.Click += (_, _) => SetInImage(v);
            choices.Children.Add(button);
            _inImage.Add((value, button));
        }

        DockPanel.SetDock(choices, Dock.Right);
        imageRow.Children.Add(choices);
        var question = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        question.Children.Add(new TextBlock { Text = "Лаунчеры остаются на C: после перезагрузки?", FontWeight = FontWeights.SemiBold, FontSize = 15 });
        question.Children.Add(new TextBlock
        {
            Text = "Важно, если Windows при перезагрузке откатывается. Остаются: большинству хватит лёгкого пакета или вовсе ярлыка. Пропадают: нужен полный пакет. Не знаешь: линкер соберёт полный, он работает в обоих случаях.",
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
        var filterRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        filterBox.Margin = new Thickness(0);
        filterRow.Children.Add(filterBox);
        DockPanel.SetDock(filterRow, Dock.Top);
        root.Children.Add(filterRow);

        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _rows });
        Content = root;
        // Лаунчера нет в списке (новый Epic, что-то местное) — проверяем по папке.
        var other = Small("Проверить другой лаунчер…", "Лаунчера нет в списке? Укажи его папку: линкер сам разберётся, что он хранит на C:, и проверит его откатом.", () =>
        {
            if (Ui.PickFolder(this, "Папка, где стоит лаунчер", null) is { } picked) _ = CheckAsync(null, picked);
        });
        other.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(other, Dock.Right);
        filterRow.Children.Insert(0, other);
        PaintInImage();
        _summary.Text = "Нажми «Сканировать ПК»: линкер проверит типовые папки известных лаунчеров и скажет, какой режим нужен каждому.";
    }

    // Первый показ раздела — скан сам, без лишнего клика.
    public async Task EnsureScannedAsync()
    {
        if (!_scanned) await ScanAsync();
    }

    // Диск отключили или вернули: прежний список уже неправда.
    public Task DrivesChangedAsync() => _scanned ? ScanAsync() : Task.CompletedTask;

    public void FocusSearch() => _filter.Focus();

    // Для снимка окна: раскрыть подробности лаунчера без мыши.
    internal void ExpandForShot(string name)
    {
        _open.Add(name);
        _filter.Text = name;   // иначе лаунчер из конца списка в снимок не попадает
        Render();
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
            var portable = _verdicts.Values.Count(v => v.IsPortableNow);
            var needless = _statuses.Count(st => st.Installed && _verdicts.GetValueOrDefault(st.Launcher.Name) is { Effective: LauncherMode.None, IsPortableNow: false });
            _summary.Text = $"Известно лаунчеров: {_statuses.Count}, на этом ПК: {here}, из них уже в пакете: {portable}, пакет не нужен: {needless}. Щёлкни строку — почему такой режим.";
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

    // Свет погас посреди проверки: данные лаунчера лежат в стороне, и человек об этом не знает.
    public async Task OfferUndoAsync()
    {
        string? name;
        try
        {
            name = await Task.Run(() => CheckRollback.Interrupted(CheckRollback.DefaultRoot));
        }
        catch (Exception ex)
        {
            Logged?.Invoke("✖ Журнал оборванной проверки лаунчера не читается: " + ex.Message);
            return;
        }

        if (name is null || !Ui.Confirm(this, "Проверка лаунчера оборвалась",
                $"Данные «{name}» временно убраны с C:. Вернуть их на место? Лаунчер закроется, а то, что появилось в нём после обрыва, останется рядом в папке с датой.",
                "Вернуть", "Позже", true))
        {
            return;
        }

        if (!OperationGate.TryEnter($"возврат данных «{name}»")) return;
        void Log(string line) => Dispatcher.BeginInvoke(() => Logged?.Invoke(line));
        try
        {
            var back = await Task.Run(() => LauncherCheck.Undo(new LauncherRunner(), Log));
            Ui.Tell(this, back == false ? "Вернулось не всё" : "Готово", back == false ? "Подробности в журнале. Закрой лаунчер и перезапусти линкер." : $"Данные «{name}» на месте.");
        }
        catch (Exception ex)
        {
            Ui.Tell(this, "Вернуть не удалось", ex.Message);
        }
        finally
        {
            OperationGate.Leave();
        }
    }

    // Проверка живым откатом. Вопросы («войди», «видит ли игру?») — окнами поверх, ход — в подписи
    // раздела и в журнале, итог — окном и сразу в таблице.
    private async Task CheckAsync(string? name, string folder)
    {
        var title = name ?? System.IO.Path.GetFileName(folder.TrimEnd('\\'));
        if (!OperationGate.TryEnter($"проверка лаунчера «{title}»"))
        {
            Ui.Tell(this, "Идёт другая операция", $"Сейчас выполняется: {OperationGate.What}. Дождись конца и повтори.");
            return;
        }

        void Log(string line) => Dispatcher.BeginInvoke(() =>
        {
            _summary.Text = $"Проверяю «{title}»: {line.Trim()}";
            Logged?.Invoke(line);
        });
        string Ask(WizardPrompt prompt) => Dispatcher.Invoke(() => PromptWindow.Ask(Window.GetWindow(this), prompt));

        CheckResult result;
        try
        {
            result = await Task.Run(() => new LauncherCheck(new LauncherRunner(), Ask, Log).Run(new CheckRequest { Folder = folder, Name = name }));
        }
        catch (Exception ex)
        {
            result = new CheckResult(CheckOutcome.Inconclusive, null, "Проверка не удалась: " + ex.Message, CheckRollback.IsClean());
        }
        finally
        {
            OperationGate.Leave();
        }

        var lines = LauncherCheck.Describe(result).ToList();
        lines.ForEach(l => Logged?.Invoke(l));
        await ScanAsync();
        if (result.Record is not null) _open.Add(result.Record.Name);
        Render();
        Ui.Tell(this, result.Record is null ? $"«{title}»: режим не записан" : $"«{title}»: проверено", string.Join("\n", lines));
    }

    private async Task LightPackageAsync(LauncherRecipe recipe, string folder)
    {
        if (new WizardBackend().FindGamesDisk() is not { } disk)
        {
            Ui.Tell(this, "Игровой диск не найден", "Подключи игровой диск и повтори.");
            return;
        }

        var destination = System.IO.Path.Combine(disk, "Programs", recipe.Name);
        if (!Ui.Confirm(this, $"Лёгкий пакет «{recipe.Name}»",
                $"Соберу в {destination}. Лаунчер останется в {folder}, ничего не переедет. Run.bat пакета при каждом запуске впишет лаунчеру игры с игрового диска.",
                "Собрать", "Отмена", false))
        {
            return;
        }

        if (!OperationGate.TryEnter($"лёгкий пакет «{recipe.Name}»"))
        {
            Ui.Tell(this, "Идёт другая операция", $"Сейчас выполняется: {OperationGate.What}. Дождись конца и повтори.");
            return;
        }

        void Log(string line) => Dispatcher.BeginInvoke(() => Logged?.Invoke(line));
        try
        {
            await Task.Run(() => GameFileWriter.BuildLightPackage(recipe, destination, folder, apply: true, Log));
            Ui.Tell(this, "Готово", $"Пакет: {destination}\nЗапускай лаунчер через его Run.bat.");
        }
        catch (Exception ex)
        {
            Logged?.Invoke("✖ Лёгкий пакет: " + ex.Message);
            Ui.Tell(this, "Пакет не собран", ex.Message);
        }
        finally
        {
            OperationGate.Leave();
        }
    }

    private void SetInImage(InImageAnswer value)
    {
        _settings.LaunchersInImage = ModeDecider.InImageText(value);
        _settings.Save();
        if (_settings.LastSaveError is not null)
        {
            Logged?.Invoke("✖ Ответ про лаунчеры не сохранён: " + _settings.LastSaveError);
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
            Ui.PaintSegment(button, value == current);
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
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(212) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 90 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
        // Кнопки у строк разные (у портабельных их три), а колонки должны стоять ровно:
        // общая ширина по самой широкой строке через SharedSizeGroup.
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "LauncherActions" });
        return grid;
    }

    private static UIElement HeaderRow()
    {
        var grid = Columns();
        grid.Margin = new Thickness(14, 0, 14, 6);
        string[] heads = ["ЛАУНЧЕР", "ПУТЬ НА ЭТОМ ПК", "РЕЖИМ", "ДЕЙСТВИЯ"];
        for (var i = 0; i < heads.Length; i++)
        {
            var t = new TextBlock { Text = heads[i], FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Res<Brush>("Ash") };
            if (i == 3) t.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(t, i);
            grid.Children.Add(t);
        }

        return grid;
    }

    private UIElement Row(LauncherStatus s, LauncherVerdict? verdict)
    {
        var grid = Columns();
        var nameBox = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var open = _open.Contains(s.Launcher.Name);
        var name = s.Launcher.Name;
        var toggle = new Button { Style = Res<Style>("Bare"), Width = 18, Content = new TextBlock { Text = open ? "▾" : "▸", Foreground = Res<Brush>("Ash") }, ToolTip = "Почему такой режим и что делать" };
        System.Windows.Automation.AutomationProperties.SetName(toggle, "Подробнее: " + name);
        toggle.Click += (_, _) => { if (!_open.Add(name)) _open.Remove(name); Render(); };
        nameBox.Children.Add(toggle);
        nameBox.Children.Add(new TextBlock { Text = s.Launcher.Name, FontWeight = FontWeights.SemiBold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 184, ToolTip = s.Launcher.Name });
        var path = new TextBlock
        {
            Text = s.Installed ? s.Folder : "не найден в типовых папках",
            Style = Res<Style>("PathText"),
            Foreground = Res<Brush>(s.Installed ? "Soft" : "Ash"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 12, 0),
            ToolTip = s.Installed ? s.Folder : s.Launcher.Hint
        };
        Grid.SetColumn(path, 1);
        grid.Children.Add(nameBox);
        grid.Children.Add(path);

        if (verdict is not null)
        {
            var pill = new Border
            {
                CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 3, 10, 3), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                BorderBrush = Res<Brush>(verdict.Effective switch { LauncherMode.Full => "Silver", LauncherMode.Reg => "Amber", _ => "Line" }),
                Child = new TextBlock { Text = verdict.Pill, FontSize = 12, Foreground = Res<Brush>(verdict.Effective == LauncherMode.None ? "Muted" : "Text"), TextTrimming = TextTrimming.CharacterEllipsis },
                Margin = new Thickness(0, 0, 10, 0)
            };
            if (!verdict.Verified && verdict.Recommended != LauncherMode.Full)
            {
                // Непроверенный на откате режим — янтарём, как «нужна проверка» в библиотеке.
                pill.BorderBrush = Res<Brush>("Amber");
            }

            Grid.SetColumn(pill, 2);
            grid.Children.Add(pill);
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        if (s.Installed)
        {
            var folder = s.Folder!;
            actions.Children.Add(Small("Папка", "Открыть папку лаунчера в Проводнике: " + folder, () => OpenFolder(folder)));
            // Уже в пакете — мастер не пересобирает, а проверяет и репетирует этот пакет.
            var portable = verdict?.IsPortableNow == true;
            if (portable)
            {
                actions.Children.Add(Small("Пакет", "Открыть папку пакета, в котором живёт лаунчер (куда ведёт ссылка с C:)", () => OpenPackage(s.Launcher.Name, folder)));
            }

            actions.Children.Add(Small(portable ? "Проверить" : "Собрать",
                portable ? "Проверить пакет: мастер найдёт пакет этого лаунчера, проверит его и отрепетирует чистый ПК" : "Найти и собрать: мастер решит режим, соберёт пакет, проверит и отрепетирует чистый ПК",
                () => PortRequested?.Invoke(folder)));
            // Лаунчер в образе и помнит игры в своём файле: хватит пакета без ссылок.
            if (verdict is { Effective: LauncherMode.Reg } && RecipeStore.Get(s.Launcher.Id ?? "") is { } writable && GameFileWriter.Supports(writable))
            {
                actions.Children.Add(Small("Лёгкий пакет", "Для лаунчера, который остаётся на C: после перезагрузки. Run.bat покажет ему игры с игрового диска и запустит. Сам лаунчер никуда не переедет.",
                    async () => await LightPackageAsync(writable, folder)));
            }

            if (!portable)
            {
                actions.Children.Add(Small("Проверить лаунчер", "Живой откат: линкер на время уберёт данные лаунчера с C:, посмотрит, что он забыл, и запишет режим. Всё вернёт на место.",
                    async () => await CheckAsync(s.Launcher.Name, folder)));
            }
        }
        else
        {
            // Стоит не в типовой папке — даём указать её руками, дальше тот же мастер.
            actions.Children.Add(Small("Указать…", "Лаунчер стоит в другом месте? Укажи его папку — мастер соберёт пакет", () => PickFolder(s.Launcher.Name)));
        }

        Grid.SetColumn(actions, 3);
        grid.Children.Add(actions);

        var body = new StackPanel();
        body.Children.Add(grid);
        if (open) body.Children.Add(Details(s, verdict));

        var row = new Border
        {
            Background = Res<Brush>(s.Installed ? "Panel" : "Bg"), BorderBrush = Res<Brush>(open ? "Line" : "LineSoft"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 6),
            Child = body, Opacity = s.Installed ? 1 : 0.75, Cursor = Cursors.Hand,
            ToolTip = open ? null : "Щёлкни — почему такой режим и что делать"
        };
        System.Windows.Automation.AutomationProperties.SetName(row, s.Launcher.Name);
        // Клик по строке (не по кнопке) раскрывает подробности: подсказка-тултип не годится для
        // главного — почему такой режим и что будет, если лаунчер в образе / не в образе.
        row.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindButton(d)) return;
            if (!_open.Add(name)) _open.Remove(name);
            Render();
        };
        return row;
    }

    private static bool FindButton(DependencyObject d)
    {
        for (var x = d; x is not null; x = VisualTreeHelper.GetParent(x) ?? LogicalTreeHelper.GetParent(x))
        {
            if (x is Button) return true;
            if (x is Border { Child: StackPanel }) return false;
        }

        return false;
    }

    private UIElement Details(LauncherStatus s, LauncherVerdict? verdict)
    {
        var box = new StackPanel { Margin = new Thickness(16, 12, 0, 2) };
        void Line(string text, string brush = "Soft", bool bold = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            box.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Res<Brush>(brush), FontSize = 13, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0, 0, 0, 5) });
        }

        if (verdict is not null)
        {
            Line("Режим: " + verdict.Pill + " — " + verdict.Reason, "Text", bold: true);
            if (verdict.Recommended != LauncherMode.Full)
            {
                Line("• Остаётся на C: после перезагрузки" + verdict.IfInImage["в образе".Length..]);
                Line("• Пропадает после перезагрузки" + verdict.IfNotInImage["не в образе".Length..]);
            }

            // Предупреждение «не проверен» вердикт уже кладёт в Warnings — второй строкой не дублируем.
            if (!verdict.Verified && verdict.Recommended != LauncherMode.Full && !verdict.Warnings.Any(w => w.Contains("не проверен", StringComparison.OrdinalIgnoreCase)))
            {
                Line("Режим не проверен на откате — гипотеза." + (string.IsNullOrWhiteSpace(verdict.ToVerify) ? "" : " Проверить: " + verdict.ToVerify), "Amber");
            }

            foreach (var a in verdict.Advice) Line("→ " + a);
            foreach (var w in verdict.Warnings) Line("⚠ " + w, "Amber");
            Line("Откуда знание: " + verdict.Source + (verdict.VariantLabel is null ? "" : " · версия: " + verdict.VariantLabel), "Ash");
        }

        Line(s.Launcher.Hint, "Muted");
        Line(s.Launcher.Notes, "Muted");
        if (s.Installed)
        {
            var copy = Small("Копировать путь", "Скопировать путь лаунчера в буфер", () => { });
            copy.Click += (_, _) => Ui.Copy(copy, s.Folder!);
            copy.HorizontalAlignment = HorizontalAlignment.Left;
            copy.Margin = new Thickness(0, 4, 0, 0);
            box.Children.Add(copy);
        }

        return box;
    }

    private static Button Small(string text, string tip, Action click)
    {
        var b = new Button { Content = text, Style = Res<Style>("Ghost"), Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(6, 0, 0, 0), ToolTip = tip };
        b.Click += (_, _) => click();
        return b;
    }

    private void OpenFolder(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logged?.Invoke($"✖ Не открылась папка {path}: {ex.Message}");
        }
    }

    // Лаунчер живёт ссылкой в пакете: открываем корень пакета (где Run.bat), а не Data\…\.
    private void OpenPackage(string name, string folder)
    {
        var package = new WizardBackend().ExistingPackageFor(folder);
        if (package is null)
        {
            Logged?.Invoke($"«{name}»: ссылка с C: есть, но описания пакета по ней не нашёл — открываю, куда она ведёт.");
            try
            {
                for (var dir = new System.IO.DirectoryInfo(folder); dir is not null; dir = dir.Parent)
                {
                    if (dir.Exists && dir.Attributes.HasFlag(System.IO.FileAttributes.ReparsePoint))
                    {
                        var target = dir.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                        if (target is not null) { OpenFolder(target); return; }
                    }
                }
            }
            catch (Exception ex)
            {
                Logged?.Invoke($"✖ Не разобрал ссылку {folder}: {ex.Message}");
            }

            OpenFolder(folder);
            return;
        }

        OpenFolder(package);
    }

    private void PickFolder(string name)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = $"Папка, где стоит {name}" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            Logged?.Invoke($"«{name}»: папка указана вручную — {dialog.FolderName}");
            PortRequested?.Invoke(dialog.FolderName);
        }
    }

    private static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);
}
