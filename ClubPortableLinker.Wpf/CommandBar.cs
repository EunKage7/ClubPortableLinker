namespace ClubPortableLinker.Wpf;

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

// Строка результата. Subject — имя пакета у действий над пакетом. Quiet — показывать, только если
// пакет назван: «почин» не должен предлагать чинить два десятка исправных.
internal sealed record CommandEntry(string Title, string Hint, string Keywords, Action Run, string? Subject = null, int Weight = 0, bool Quiet = false);

internal static class CommandSearch
{
    private const string Latin = "qwertyuiop[]asdfghjkl;'zxcvbnm,.`";
    private const string Russian = "йцукенгшщзхъфывапролджэячсмитьбюё";

    // Каждое слово запроса должно найтись в названии или ключевых словах: «zip epic», «epic почин».
    // Ничего не нашлось — пробуем те же клавиши в другой раскладке («gjxby» → «почин»).
    public static List<CommandEntry> Find(IReadOnlyList<CommandEntry> all, string query, int max = 8)
    {
        var found = Match(all, query);
        if (found.Count == 0) found = Match(all, Swap(query));
        return found.Take(max).ToList();
    }

    private static List<CommandEntry> Match(IReadOnlyList<CommandEntry> all, string query)
    {
        var tokens = Words(query);
        if (tokens.Length == 0) return [];
        return all.Select(e => (Entry: e, Score: Score(e, tokens))).Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).Select(x => x.Entry).ToList();
    }

    private static int Score(CommandEntry entry, string[] tokens)
    {
        var title = Words(entry.Title);
        var keys = Words(entry.Keywords);
        var subject = Words(entry.Subject ?? "");
        var sum = entry.Weight;
        var named = false;
        foreach (var token in tokens)
        {
            if (title.Length > 0 && title[0].StartsWith(token, StringComparison.Ordinal)) sum += 8;
            else if (title.Any(w => w.StartsWith(token, StringComparison.Ordinal))) sum += 6;
            else if (keys.Any(w => w.StartsWith(token, StringComparison.Ordinal))) sum += 4;
            else if (token.Length >= 3 && title.Any(w => w.Contains(token, StringComparison.Ordinal))) sum += 2;
            else return 0;
            named |= subject.Any(w => w.Contains(token, StringComparison.Ordinal));
        }

        return entry.Quiet && !named ? 0 : sum;
    }

    private static string[] Words(string text) =>
        text.ToLowerInvariant().Replace('ё', 'е').Split([' ', ':', '-', '_', '.', ',', '(', ')', '«', '»', '/', '\\'], StringSplitOptions.RemoveEmptyEntries);

    internal static string Swap(string text) => string.Concat(text.ToLowerInvariant().Select(c =>
        Latin.IndexOf(c) is >= 0 and var l ? Russian[l] : Russian.IndexOf(c) is >= 0 and var r ? Latin[r] : c));
}

// Командная строка в шапке: пакет, раздел или действие с клавиатуры. Enter — выбранная строка,
// стрелки — выбор, Esc — очистить. Опасные действия всё так же спрашивают подтверждение в карточке.
internal sealed class CommandBar : Border
{
    private readonly TextBox _box = new();
    private readonly StackPanel _rows = new();
    private readonly Func<IReadOnlyList<CommandEntry>> _source;
    private List<CommandEntry> _found = [];
    private int _index;

    // Список под строкой. Окно кладёт его поверх разделов: Popup жил бы отдельным окном Windows.
    public Border Results { get; }

    internal TextBox Box => _box;

    public event Action? Opened;

    public CommandBar(Func<IReadOnlyList<CommandEntry>> source)
    {
        _source = source;
        MaxWidth = 460;
        var field = Ui.Field(_box, "Пакет или действие: починить, zip…", "Командная строка: пакет или действие", out var hint);
        hint.Margin = new Thickness(0, 0, 54, 0);
        var keys = new TextBlock { Text = "Ctrl+K", Foreground = Ui.Brush("Ash"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        ((Grid)field.Child).Children.Add(keys);
        Child = field;
        Results = new Border
        {
            Visibility = Visibility.Collapsed, Background = Ui.Brush("Surface"), BorderBrush = Ui.Brush("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(6), Child = _rows
        };
        _box.TextChanged += (_, _) =>
        {
            keys.Visibility = _box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Search();
        };
        _box.PreviewKeyDown += OnKey;
        _box.GotKeyboardFocus += (_, _) => Search();
        _box.LostKeyboardFocus += (_, _) => Results.Visibility = Visibility.Collapsed;
    }

    public void FocusBox()
    {
        _box.Focus();
        _box.SelectAll();
    }

    internal void SetText(string text) => _box.Text = text;

    private void Search()
    {
        var query = _box.Text.Trim();
        _found = query.Length == 0 ? [] : CommandSearch.Find(_source(), query);
        _index = 0;
        Render();
    }

    private void Render()
    {
        _rows.Children.Clear();
        if (_box.Text.Trim().Length == 0)
        {
            Results.Visibility = Visibility.Collapsed;
            return;
        }

        if (_found.Count == 0)
        {
            _rows.Children.Add(new TextBlock { Text = "Ничего не нашёл. Попробуй имя пакета, «проверить», «zip» или «журнал».", Style = Ui.Res<Style>("MutedText"), Margin = new Thickness(10, 8, 10, 8) });
        }

        for (var i = 0; i < _found.Count; i++) _rows.Children.Add(Row(_found[i], i == _index));
        Results.Visibility = Visibility.Visible;
        Opened?.Invoke();
    }

    private Button Row(CommandEntry entry, bool on)
    {
        var hint = new TextBlock { Text = entry.Hint, Foreground = Ui.Brush("Muted"), FontSize = 12.5, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(hint, Dock.Right);
        var title = new TextBlock { Text = entry.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        // Фокус остаётся в строке ввода: иначе список закрылся бы раньше щелчка.
        var row = new Button
        {
            Style = Ui.Res<Style>("Bare"), Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new Border
            {
                Height = 38, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(8),
                Background = on ? new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E)) : Brushes.Transparent,
                Child = new DockPanel { Children = { hint, title } }
            }
        };
        AutomationProperties.SetName(row, entry.Title);
        row.Click += (_, _) => Execute(entry);
        return row;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Up && _found.Count > 0)
        {
            _index = (_index + (e.Key == Key.Down ? 1 : _found.Count - 1)) % _found.Count;
            Render();
        }
        else if (e.Key == Key.Enter && _found.Count > 0) Execute(_found[_index]);
        else if (e.Key == Key.Escape && _box.Text.Length > 0) _box.Clear();
        else return;
        e.Handled = true;
    }

    private void Execute(CommandEntry entry)
    {
        _box.Clear();
        // Фокус — окну, а не в никуда: Esc, F5 и Ctrl+K должны работать сразу после команды.
        Window.GetWindow(this)?.Focus();
        entry.Run();
    }
}
