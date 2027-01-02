namespace ClubPortableLinker.Wpf;

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

// Тёмная системная рамка (Windows 10 2004+ / 11) для любого окна программы. Своя рамка не
// рисуется: снап, доступность и масштаб остаются системными.
internal static class DarkFrame
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void Attach(Window window) => window.SourceInitialized += (_, _) =>
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            var on = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
        }
        catch
        {
            // старая Windows — останется светлая рамка, не страшно
        }
    };
}

// Размер и место окна между запусками. Монитор могли отключить, а разрешение сменить, поэтому
// сохранённое место берётся, только если окно на нём реально видно.
internal static class WindowPlace
{
    public static void Restore(Window window, LinkerSettings settings)
    {
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var work = SystemParameters.WorkArea;
        // Первый запуск на маленьком экране: окно не должно вылезать за рабочую область.
        window.Width = Math.Max(window.MinWidth, Math.Min(window.Width, work.Width));
        window.Height = Math.Max(window.MinHeight, Math.Min(window.Height, work.Height));
        if (Fit(settings, screen, window.MinWidth, window.MinHeight) is { } place)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            (window.Left, window.Top, window.Width, window.Height) = (place.X, place.Y, place.Width, place.Height);
        }

        if (settings.WindowMaximized) window.WindowState = WindowState.Maximized;
    }

    // null — сохранённого места нет или окно оказалось бы за экраном.
    internal static Rect? Fit(LinkerSettings s, Rect screen, double minWidth, double minHeight)
    {
        if (s.WindowWidth <= 0 || s.WindowHeight <= 0) return null;
        var place = new Rect(s.WindowX, s.WindowY,
            Math.Max(minWidth, Math.Min(s.WindowWidth, screen.Width)), Math.Max(minHeight, Math.Min(s.WindowHeight, screen.Height)));
        // За заголовок окна должно быть можно взяться: полоска 120×20 сверху обязана быть на экране.
        var seen = Rect.Intersect(new Rect(place.X, place.Y, place.Width, 30), screen);
        return seen.IsEmpty || seen.Width < 120 || seen.Height < 20 ? null : place;
    }

    public static void Save(Window window, LinkerSettings settings)
    {
        var bounds = window.WindowState == WindowState.Normal ? new Rect(window.Left, window.Top, window.Width, window.Height) : window.RestoreBounds;
        if (bounds.IsEmpty || double.IsNaN(bounds.X) || double.IsNaN(bounds.Width)) return;
        settings.WindowMaximized = window.WindowState == WindowState.Maximized;
        (settings.WindowX, settings.WindowY) = ((int)bounds.X, (int)bounds.Y);
        (settings.WindowWidth, settings.WindowHeight) = ((int)bounds.Width, (int)bounds.Height);
        settings.Save();
    }
}

// Уведомления в правом нижнем углу: ошибка видна из любого раздела, с первым шагом «что делать».
// Кнопка на карточке открывает справку или журнал. Больше трёх разом не показываем.
public sealed class Toasts : StackPanel
{
    private const int Limit = 3;
    private readonly Dictionary<string, DateTime> _recent = new(StringComparer.Ordinal);

    public Toasts()
    {
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(0, 0, 24, 20);
        Width = 400;
    }

    public void Show(string title, string? text, string brush, string actionText, Action action, double seconds = 9)
    {
        // Десяток одинаковых ошибок подряд — одно уведомление, остальное в журнале.
        if (_recent.TryGetValue(title, out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(20)) return;
        _recent[title] = DateTime.UtcNow;
        while (Children.Count >= Limit) Children.RemoveAt(0);

        var heading = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxHeight = 60, TextTrimming = TextTrimming.CharacterEllipsis };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(heading, System.Windows.Automation.AutomationLiveSetting.Polite);
        var body = new StackPanel { Children = { heading } };
        if (!string.IsNullOrWhiteSpace(text)) body.Children.Add(new TextBlock { Text = text, Style = Ui.Res<Style>("MutedText"), Margin = new Thickness(0, 4, 0, 0) });
        var open = new Button { Content = actionText, Style = Ui.Res<Style>("Ghost"), Padding = new Thickness(12, 5, 12, 5), FontSize = 13, Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        body.Children.Add(open);
        var close = new Button
        {
            Style = Ui.Res<Style>("Bare"), Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Top, ToolTip = "Скрыть",
            Content = new TextBlock { Text = "✕", Foreground = Ui.Brush("Muted"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        System.Windows.Automation.AutomationProperties.SetName(close, "Скрыть уведомление");
        var row = new DockPanel();
        DockPanel.SetDock(close, Dock.Right);
        row.Children.Add(close);
        row.Children.Add(body);
        var card = new Border
        {
            Background = Ui.Brush("Surface2"), BorderBrush = Ui.Brush(brush), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 13, 12, 14), Margin = new Thickness(0, 10, 0, 0), Child = row
        };

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        void Hide()
        {
            timer.Stop();
            Children.Remove(card);
        }

        // Читают — не прячем: таймер сработает ещё раз.
        timer.Tick += (_, _) => { if (!card.IsMouseOver) Hide(); };
        close.Click += (_, _) => Hide();
        open.Click += (_, _) => { Hide(); action(); };
        Children.Add(card);
        timer.Start();
        if (!Motion.On) return;
        var shift = new TranslateTransform();
        card.RenderTransform = shift;
        card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(40, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }
}

// Сетка плиток: сколько влезло колонок, столько и есть, и вместе они занимают всю ширину.
// Обычный WrapPanel с фиксированной плиткой оставлял справа пустую полосу почти в целую плитку.
public sealed class TilePanel : Panel
{
    private const double MinTile = 264, Gap = 14;

    private static (int Columns, double Tile) Split(double width)
    {
        if (double.IsInfinity(width) || width <= 0) return (1, MinTile);
        var columns = Math.Max(1, (int)Math.Floor((width + Gap) / (MinTile + Gap)));
        return (columns, Math.Max(0, (width - Gap * (columns - 1)) / columns));
    }

    protected override Size MeasureOverride(Size available)
    {
        var (columns, tile) = Split(available.Width);
        double height = 0;
        for (var start = 0; start < InternalChildren.Count; start += columns)
        {
            double row = 0;
            for (var i = start; i < Math.Min(start + columns, InternalChildren.Count); i++)
            {
                InternalChildren[i].Measure(new Size(tile, double.PositiveInfinity));
                row = Math.Max(row, InternalChildren[i].DesiredSize.Height);
            }

            height += row + (start > 0 ? Gap : 0);
        }

        return new Size(double.IsInfinity(available.Width) ? tile : available.Width, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var (columns, tile) = Split(final.Width);
        double y = 0;
        for (var start = 0; start < InternalChildren.Count; start += columns)
        {
            var end = Math.Min(start + columns, InternalChildren.Count);
            double row = 0;
            for (var i = start; i < end; i++) row = Math.Max(row, InternalChildren[i].DesiredSize.Height);
            for (var i = start; i < end; i++) InternalChildren[i].Arrange(new Rect((i - start) * (tile + Gap), y, tile, row));
            y += row + Gap;
        }

        return final;
    }
}
