namespace ClubPortableLinker.Wpf;

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

// «Журнал»: всё, что делали окно, мастер, лаунчеры и обслуживание в этой сессии.
// Время мелким моно, значок по смыслу в цвете типа, текст обычным шрифтом, вложенные шаги
// с отступом, заголовки «=== … ===» секцией, под ошибкой — «→ Что делать» со ссылкой на
// раздел справки. Фильтры, поиск, копирование, сохранение в файл и папка журналов —
// всё, что нужно, чтобы разобрать сбой без файла.
public sealed class JournalView : UserControl
{
    private readonly Journal _journal;
    private readonly ListBox _list = new();
    private readonly ICollectionView _view;
    private readonly TextBox _search = new();
    private readonly TextBlock _summary = new();
    private readonly List<(JournalKind? Kind, Button Button, TextBlock Count)> _chips = [];
    private JournalKind? _filter;
    private bool _follow = true;

    // Ссылка «Подробнее» под ошибкой открывает этот раздел справки.
    public event Action<string>? GuideRequested;

    public JournalView(Journal journal)
    {
        _journal = journal;
        _view = new CollectionViewSource { Source = journal.Entries }.View;
        _view.Filter = o => o is JournalEntry e && Passes(e);

        var root = new DockPanel { Margin = new Thickness(28, 24, 28, 28) };

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        actions.Children.Add(Action("Копировать всё", "Весь журнал сессии в буфер обмена (Ctrl+C — только выделенные строки)", (_, _) => CopyAll()));
        actions.Children.Add(Action("Сохранить в файл", "Сохранить журнал сессии в .log или .txt", (_, _) => SaveToFile()));
        actions.Children.Add(Action("Папка журналов", "Logs рядом с exe: журнал каждой сессии и отчёты проверки", (_, _) => OpenFolder()));
        DockPanel.SetDock(actions, Dock.Right);
        head.Children.Add(actions);
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = "Журнал", Style = Res<Style>("H1") });
        _summary.Style = Res<Style>("MutedText");
        _summary.Margin = new Thickness(0, 6, 0, 0);
        _summary.TextWrapping = TextWrapping.Wrap;
        titles.Children.Add(_summary);
        head.Children.Add(titles);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var chips = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (kind, label) in new (JournalKind?, string)[] { (null, "Все"), (JournalKind.Error, "Ошибки"), (JournalKind.Warning, "Внимание"), (JournalKind.Success, "Успех") })
        {
            var count = new TextBlock { Foreground = Res<Brush>("Muted"), Margin = new Thickness(8, 0, 0, 0) };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            if (kind is { } k) row.Children.Add(new TextBlock { Text = IconFor(k), FontFamily = new FontFamily("Segoe UI Symbol"), Foreground = BrushFor(k), Margin = new Thickness(0, 0, 7, 0) });
            row.Children.Add(new TextBlock { Text = label });
            row.Children.Add(count);
            var chip = new Button { Style = Res<Style>("Ghost"), Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 8, 0), Content = row };
            var kk = kind;
            chip.Click += (_, _) => { _filter = kk; PaintChips(); _view.Refresh(); ScrollToEnd(); };
            System.Windows.Automation.AutomationProperties.SetName(chip, label);
            chips.Children.Add(chip);
            _chips.Add((kind, chip, count));
        }

        var searchBox = new Border
        {
            Background = Res<Brush>("Surface2"), BorderBrush = Res<Brush>("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 0, 12, 0), Height = 38, Width = 300
        };
        var hint = new TextBlock { Text = "Поиск по журналу", Foreground = Res<Brush>("Ash"), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        _search.TextChanged += (_, _) => { hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; _view.Refresh(); };
        System.Windows.Automation.AutomationProperties.SetName(_search, "Поиск по журналу");
        searchBox.Child = new Grid { Children = { hint, _search } };
        DockPanel.SetDock(searchBox, Dock.Right);
        bar.Children.Add(searchBox);
        bar.Children.Add(chips);
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);

        _list.ItemsSource = _view;
        _list.ItemTemplate = BuildTemplate();
        _list.SelectionMode = SelectionMode.Extended;
        _list.Background = Brushes.Transparent;
        _list.BorderThickness = new Thickness(0);
        _list.Foreground = Res<Brush>("Text");
        _list.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _list.ItemContainerStyle = RowStyle();
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(_list, ScrollUnit.Pixel);
        _list.KeyDown += (_, e) =>
        {
            if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { CopySelected(); e.Handled = true; }
        };
        // Юзер ушёл листать вверх — не дёргаем его к концу на каждой новой строке.
        _list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.ExtentHeightChange == 0) _follow = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 4;
        }));
        var frame = new Border
        {
            Background = Res<Brush>("Panel"), BorderBrush = Res<Brush>("LineSoft"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(8, 10, 8, 10), Child = _list
        };
        root.Children.Add(frame);
        Content = root;

        journal.Added += _ => { Refresh(); if (_follow) ScrollToEnd(); };
        PaintChips();
        Refresh();
    }

    // Окно показало раздел: прокрутить к свежему.
    public void FocusSearch() => _search.Focus();

    public void OnShown()
    {
        _follow = true;
        ScrollToEnd();
    }

    private bool Passes(JournalEntry e)
    {
        if (_filter is { } f && e.Kind != f) return false;
        var q = _search.Text.Trim();
        return q.Length == 0 || e.Text.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
               (e.Hint?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
               (e.Context?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false);
    }

    private void Refresh()
    {
        foreach (var (kind, _, count) in _chips)
        {
            count.Text = (kind switch
            {
                JournalKind.Error => _journal.Errors,
                JournalKind.Warning => _journal.Warnings,
                JournalKind.Success => _journal.Successes,
                _ => _journal.Entries.Count
            }).ToString();
        }

        _summary.Text = _journal.Entries.Count == 0
            ? "Пока пусто. Здесь появится всё, что делают окно, мастер, лаунчеры и обслуживание."
            : $"Записей в этой сессии: {_journal.Entries.Count}" + (_journal.FilePath.Length > 0 ? $". Копия на диске: {Path.GetFileName(_journal.FilePath)}" : "");
    }

    private void PaintChips()
    {
        foreach (var (kind, button, _) in _chips)
        {
            var on = kind == _filter;
            button.Background = on ? new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E)) : Brushes.Transparent;
            button.BorderBrush = on ? new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x60)) : Res<Brush>("Line");
        }
    }

    private void ScrollToEnd()
    {
        if (_list.Items.Count == 0) return;
        Dispatcher.BeginInvoke(() => { if (_list.Items.Count > 0) _list.ScrollIntoView(_list.Items[^1]); }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private DataTemplate BuildTemplate()
    {
        // Шаблон строится в коде, потому что вид строки зависит от типа (секция, шаг, запись):
        // проще и быстрее отдать готовый элемент через конвертер, чем городить триггеры.
        var factory = new FrameworkElementFactory(typeof(ContentPresenter));
        factory.SetBinding(ContentPresenter.ContentProperty, new Binding { Converter = new EntryVisual(this) });
        return new DataTemplate { VisualTree = factory };
    }

    private UIElement Render(JournalEntry e)
    {
        if (e.Kind == JournalKind.Section)
        {
            return new TextBlock
            {
                Text = e.Text, FontSize = 12.5, FontWeight = FontWeights.Bold, Foreground = Res<Brush>("Amber"),
                Margin = new Thickness(86, 12, 0, 4), TextWrapping = TextWrapping.Wrap
            };
        }

        var grid = new Grid { Margin = new Thickness(0, e.Depth == 0 ? 5 : 0, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22 + Math.Max(0, e.Depth - 1) * 16 + (e.Depth > 0 ? 6 : 0)) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var time = new TextBlock { Text = e.Time, FontFamily = Res<FontFamily>("Mono"), FontSize = 11.5, Foreground = Res<Brush>("Ash"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        grid.Children.Add(time);
        var color = e.Kind is JournalKind.Info or JournalKind.Busy ? null : BrushFor(e.Kind);
        if (e.Icon.Length > 0)
        {
            var icon = new TextBlock { Text = e.Icon, FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 12, Foreground = color ?? Res<Brush>("Ash"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 1, 8, 0) };
            Grid.SetColumn(icon, 1);
            grid.Children.Add(icon);
        }

        var body = new StackPanel();
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = e.Depth == 0 ? 13.5 : 12.5 };
        // Под фильтром заголовки секций скрыты — пишем пакет прямо в строке.
        if ((_filter is not null || _search.Text.Trim().Length > 0) && e.Context is { } context)
        {
            text.Inlines.Add(new Run(context + "  ·  ") { Foreground = Res<Brush>("Ash") });
        }

        text.Inlines.Add(new Run(e.Text) { Foreground = color ?? Res<Brush>(e.Depth == 0 && e.Kind == JournalKind.Info ? "Text" : "Muted") });
        body.Children.Add(text);
        if (e.Hint is { } hint)
        {
            var line = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Margin = new Thickness(0, 3, 0, 2) };
            line.Inlines.Add(new Run("→ Что делать: ") { Foreground = Res<Brush>("Amber"), FontWeight = FontWeights.SemiBold });
            line.Inlines.Add(new Run(hint) { Foreground = Res<Brush>("Soft") });
            if (e.HintSection is { Length: > 0 } section)
            {
                line.Inlines.Add(new Run("   "));
                var more = new Hyperlink(new Run("Подробнее в справке")) { Foreground = Res<Brush>("Violet"), TextDecorations = null, Cursor = Cursors.Hand };
                more.Click += (_, _) => GuideRequested?.Invoke(section);
                line.Inlines.Add(more);
            }

            body.Children.Add(line);
        }

        Grid.SetColumn(body, 2);
        grid.Children.Add(body);
        return grid;
    }

    private static Style RowStyle()
    {
        // Строка без системной синей подсветки: выделение — тёмная подложка, как в библиотеке.
        var template = new ControlTemplate(typeof(ListBoxItem));
        var bd = new FrameworkElementFactory(typeof(Border), "Bd");
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bd.SetValue(Border.PaddingProperty, new Thickness(8, 0, 8, 0));
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bd.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        template.VisualTree = bd;
        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x22)), "Bd"));
        template.Triggers.Add(selected);
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(Control.FocusVisualStyleProperty, null));
        return style;
    }

    private Button Action(string text, string tip, RoutedEventHandler click)
    {
        var b = new Button { Content = text, Style = Res<Style>("Ghost"), Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 8, 14, 8), ToolTip = tip };
        b.Click += click;
        return b;
    }

    private void CopyAll() => SetClipboard(_journal.AllText());

    private void CopySelected()
    {
        var lines = _list.SelectedItems.OfType<JournalEntry>().OrderBy(e => _journal.Entries.IndexOf(e)).Select(e => e.Line).ToList();
        if (lines.Count > 0) SetClipboard(string.Join(Environment.NewLine, lines));
    }

    private void SetClipboard(string text)
    {
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); }
        catch (Exception ex) { _journal.Add("⚠ Буфер обмена занят другой программой: " + ex.Message); }
    }

    private void SaveToFile()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "Журнал (*.log;*.txt)|*.log;*.txt", FileName = $"ClubPortableLinker-{DateTime.Now:yyyyMMdd-HHmm}.log" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, _journal.AllText(), new System.Text.UTF8Encoding(true));
            _journal.Add("✔ Журнал сохранён: " + dialog.FileName);
        }
        catch (Exception ex)
        {
            _journal.Add("✖ Журнал не сохранён: " + ex.Message);
        }
    }

    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(Journal.Folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Journal.Folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _journal.Add($"✖ Не открылась папка {Journal.Folder}: {ex.Message}");
        }
    }

    internal static string IconFor(JournalKind kind) => kind switch { JournalKind.Error => "✖", JournalKind.Warning => "⚠", JournalKind.Success => "✔", _ => "•" };

    internal static Brush BrushFor(JournalKind kind) => Res<Brush>(kind switch
    {
        JournalKind.Error => "Rose",
        JournalKind.Warning => "Amber",
        JournalKind.Success => "Green",
        JournalKind.Section => "Amber",
        _ => "Muted"
    });

    private static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);

    private sealed class EntryVisual(JournalView owner) : IValueConverter
    {
        public object? Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            value is JournalEntry e ? owner.Render(e) : null;

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }
}
