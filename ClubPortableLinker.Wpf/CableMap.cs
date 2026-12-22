namespace ClubPortableLinker.Wpf;

using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

internal enum CableState { Ok, Idle, Warn, Cut }

// Одна ссылка пакета: папка на C: и её данные в пакете.
internal sealed record Cable(string Source, string Target, CableState State, string Label)
{
    private const string Missing = "нет ссылки";

    // Пакет на этом ПК ещё не применяли: отсутствие ссылки — норма, а не обрыв.
    public Cable Settle(bool applied) => applied || Label != Missing ? this : this with { State = CableState.Idle, Label = "не применена" };

    // Только чтение.
    public static Cable Inspect(string source, string target)
    {
        Cable As(CableState state, string label) => new(source, target, state, label);
        try
        {
            var info = new DirectoryInfo(source);
            if (info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return As(CableState.Warn, "папка, не ссылка");
            if (info.Exists || info.LinkTarget is not null)
            {
                var now = PackageVerifier.ResolveLinkTarget(source) ?? info.LinkTarget;
                if (now is null) return As(CableState.Warn, "цель не видна");
                if (!PackageVerifier.SamePath(now, target)) return As(CableState.Cut, "ведёт не туда");
                return Directory.Exists(target) || File.Exists(target) ? As(CableState.Ok, "на месте") : As(CableState.Cut, "данных нет");
            }

            if (File.Exists(source)) return As(CableState.Idle, "файл");
            return As(CableState.Cut, Missing);
        }
        catch
        {
            return As(CableState.Idle, "нет доступа");
        }
    }
}

// Карта кабелей C: → пакет: слева папки на C:, справа пакет, между ними провода. Порванный провод —
// ссылка, которой нет или которая ведёт не туда. Состояние подписано словами рядом с папкой.
internal sealed class CableMap : Grid
{
    private const double Row = 50, Gap = 92, Hub = 184;
    private readonly Wires _wires;

    public CableMap(IReadOnlyList<Cable> cables, string package, string summary, bool intro, Action<string> open)
    {
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Gap) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Hub) });
        _wires = new Wires(cables, Row);
        SetColumn(_wires, 1);

        var list = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < cables.Count; i++) list.Children.Add(Socket(cables[i], i, open));
        Children.Add(list);
        Children.Add(_wires);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 10, 12, 10) };
        text.Children.Add(new TextBlock { Text = Path.GetPathRoot(package)?.TrimEnd('\\') ?? "", FontSize = 22, FontWeight = FontWeights.SemiBold });
        text.Children.Add(new TextBlock { Text = Path.GetFileName(package.TrimEnd('\\')), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = summary, Foreground = Ui.Brush("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap });
        var hub = new Button
        {
            Style = Ui.Res<Style>("Bare"), VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ToolTip = "Открыть папку пакета: " + package,
            Content = new Border
            {
                Background = Ui.Brush("Surface2"), BorderBrush = Ui.Brush("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
                MinHeight = Wires.HubHeight(cables.Count), Child = text
            }
        };
        AutomationProperties.SetName(hub, $"Папка пакета {package}, {summary}");
        hub.Click += (_, _) => open(package);
        SetColumn(hub, 2);
        Children.Add(hub);
        if (intro) _wires.Plug();
    }

    private Button Socket(Cable cable, int index, Action<string> open)
    {
        var name = Path.GetFileName(cable.Source.TrimEnd('\\'));
        var state = new TextBlock { Text = cable.Label, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Wires.Ink(cable.State), Margin = new Thickness(8, 1, 0, 0) };
        DockPanel.SetDock(state, Dock.Right);
        var head = new DockPanel { Children = { state, new TextBlock { Text = name.Length > 0 ? name : cable.Source, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis } } };
        var parent = new TextBlock { Text = Short(Path.GetDirectoryName(cable.Source) ?? ""), Style = Ui.Res<Style>("PathText"), TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
        var frame = new Border
        {
            Height = Row - 6, Margin = new Thickness(0, 3, 0, 3), Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1), BorderBrush = Ui.Brush("Line"), Background = Ui.Brush("Surface"),
            Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { head, parent } }
        };
        var button = new Button { Style = Ui.Res<Style>("Bare"), HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = frame, ToolTip = $"{cable.Source}\n→ {cable.Target}\n\nНажми, чтобы открыть папку в пакете" };
        AutomationProperties.SetName(button, $"{cable.Source}: {cable.Label}");
        void Light(bool on)
        {
            frame.BorderBrush = on ? Wires.Ink(cable.State) : Ui.Brush("Line");
            _wires.Highlight(on ? index : -1);
        }

        button.MouseEnter += (_, _) => Light(true);
        button.MouseLeave += (_, _) => Light(false);
        button.GotKeyboardFocus += (_, _) => Light(true);
        button.LostKeyboardFocus += (_, _) => Light(false);
        button.Click += (_, _) => open(cable.Target);
        return button;
    }

    // «C:\Users\имя\AppData\Local» длиннее колонки, а важен в нём только хвост. Полный путь — в подсказке.
    internal static string Short(string path)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return profile.Length > 0 && path.StartsWith(profile, StringComparison.OrdinalIgnoreCase) ? "Профиль" + path[profile.Length..] : path;
    }

    private sealed class Wires(IReadOnlyList<Cable> cables, double row) : FrameworkElement
    {
        private const double Step = 15;

        private static readonly DependencyProperty PluggedProperty = DependencyProperty.Register(
            "Plugged", typeof(double), typeof(Wires), new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));

        private static readonly DependencyProperty FlowProperty = DependencyProperty.Register(
            "Flow", typeof(double), typeof(Wires), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

        private int _lit = -1;

        public static double HubHeight(int count) => Math.Max(92, count * Step + 20);

        public static Brush Ink(CableState state) => Ui.Brush(state switch
        {
            CableState.Ok => "Soft",
            CableState.Warn => "Amber",
            CableState.Cut => "Rose",
            _ => "Ash"
        });

        // Провода втыкаются при открытии карточки.
        public void Plug()
        {
            if (Motion.On) BeginAnimation(PluggedProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(700)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        // Ток бежит только по проводу под курсором: постоянная анимация зря грузила бы ПК.
        public void Highlight(int index)
        {
            _lit = index;
            var run = index >= 0 && cables[index].State == CableState.Ok && Motion.On;
            BeginAnimation(FlowProperty, run ? new DoubleAnimation(0, -12, TimeSpan.FromMilliseconds(700)) { RepeatBehavior = RepeatBehavior.Forever } : null);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) return;
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w * (double)GetValue(PluggedProperty), h)));
            // Список и пакет выровнены по центру: если пакет выше списка, строки начинаются ниже края.
            var top = (h - cables.Count * row) / 2;
            var first = h / 2 - (cables.Count - 1) * Step / 2;
            for (var i = 0; i < cables.Count; i++)
            {
                double from = top + (i + 0.5) * row, to = first + i * Step;
                var state = cables[i].State;
                var ink = Ink(state);
                var pen = new Pen(ink, i == _lit ? 3.5 : 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                if (state == CableState.Cut)
                {
                    // Два обвисших конца: провод оборван, а не просто другого цвета.
                    dc.DrawGeometry(null, pen, Curve(new(0, from), new(w * 0.22, from), new(w * 0.30, from + 3), new(w * 0.34, from + 15)));
                    dc.DrawGeometry(null, pen, Curve(new(w, to), new(w * 0.80, to), new(w * 0.72, to + 2), new(w * 0.68, to + 11)));
                }
                else
                {
                    if (state == CableState.Idle) pen.DashStyle = new DashStyle([1, 3], 0);
                    var line = Curve(new(0, from), new(w * 0.5, from), new(w * 0.5, to), new(w, to));
                    dc.DrawGeometry(null, pen, line);
                    if (i == _lit && state == CableState.Ok && Motion.On)
                    {
                        dc.DrawGeometry(null, new Pen(Ui.Brush("Amber"), 2) { DashStyle = new DashStyle([1, 5], (double)GetValue(FlowProperty)), DashCap = PenLineCap.Round }, line);
                    }
                }

                dc.DrawEllipse(ink, null, new Point(3, from), 3, 3);
                dc.DrawEllipse(ink, null, new Point(w - 3, to), 3, 3);
            }

            dc.Pop();
        }

        private static StreamGeometry Curve(Point a, Point b, Point c, Point d)
        {
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                g.BeginFigure(a, false, false);
                g.BezierTo(b, c, d, true, true);
            }

            geometry.Freeze();
            return geometry;
        }
    }
}
