namespace ClubPortableLinker.Wpf;

using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

// Визитка автора в стиле Steam-профиля «銀の影 · silver shadow». Открывается кнопкой ZAKAT
// внизу меню. Собрана кодом: это одна статичная карточка, отдельный XAML ей ни к чему.
public sealed class ZakatCard : UserControl
{
    public event EventHandler? CloseRequested;

    private readonly StripedSun _sun = new() { Width = 300, Height = 130, Lift = 0 };
    private readonly TextBlock _title;
    private readonly List<UIElement> _fades = [];

    public ZakatCard()
    {
        Width = 460;
        var silver = (Brush)Application.Current.FindResource("Silver");
        var mist = (Brush)Application.Current.FindResource("Mist");
        var display = (FontFamily)Application.Current.FindResource("Display");
        var kana = (FontFamily)Application.Current.FindResource("Kana");

        var root = new Grid { ClipToBounds = true, MinHeight = 640 };
        root.Children.Add(new Border
        {
            Background = Brushes.Black, BorderBrush = new SolidColorBrush(Color.FromRgb(0x2C, 0x2D, 0x32)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Effect = new DropShadowEffect { Color = Color.FromRgb(0xFF, 0x7A, 0x8A), BlurRadius = 60, ShadowDepth = 0, Opacity = 0.25 }
        });
        var stars = new Canvas { IsHitTestVisible = false };
        Starfield.Fill(stars, 34, 460, 640, seed: 11);
        root.Children.Add(stars);
        foreach (var (h, v, data) in new[] { (HorizontalAlignment.Left, VerticalAlignment.Top, "M0,14 L0,0 L14,0"), (HorizontalAlignment.Right, VerticalAlignment.Top, "M0,0 L14,0 L14,14"), (HorizontalAlignment.Left, VerticalAlignment.Bottom, "M0,0 L0,14 L14,14"), (HorizontalAlignment.Right, VerticalAlignment.Bottom, "M14,0 L14,14 L0,14") })
        {
            root.Children.Add(new Path { Data = Geometry.Parse(data), Stroke = mist, StrokeThickness = 1, Width = 14, Height = 14, HorizontalAlignment = h, VerticalAlignment = v, Margin = new Thickness(12) });
        }

        root.Children.Add(Vertical("夜月静夢影", kana, 13, mist, HorizontalAlignment.Right, 26));
        root.Children.Add(Vertical("夕焼け 静寂", kana, 11, new SolidColorBrush(Color.FromRgb(0x56, 0x58, 0x5F)), HorizontalAlignment.Left, 26));

        var col = new StackPanel { Margin = new Thickness(30, 34, 30, 26), HorizontalAlignment = HorizontalAlignment.Center };
        col.Children.Add(Fade(new TextBlock { Text = "ꜱᴛᴇᴀᴍ · ꜱᴀɪ_ᴇᴜɴ", Foreground = mist, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center }));
        col.Children.Add(new Border { Margin = new Thickness(0, 26, 0, 0), Child = _sun, HorizontalAlignment = HorizontalAlignment.Center });
        col.Children.Add(new Rectangle { Height = 1, Width = 300, Fill = new SolidColorBrush(Color.FromArgb(0xB3, 0xE8, 0xE8, 0xEC)) });
        var refl = new StackPanel { Margin = new Thickness(0, 7, 0, 0) };
        foreach (var (w, o) in new[] { (110.0, .6), (76.0, .45), (48.0, .35), (24.0, .25) })
        {
            refl.Children.Add(new Rectangle { Width = w, Height = 2, Margin = new Thickness(0, 0, 0, 7), Fill = (Brush)Application.Current.FindResource("SunsetH"), Opacity = o });
        }

        col.Children.Add(refl);
        _title = new TextBlock { Text = "Z  A  K  A  T", FontFamily = display, FontSize = 46, Foreground = silver, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
        col.Children.Add(_title);
        col.Children.Add(Fade(new TextBlock { Text = "銀の影 · ꜱɪʟᴠᴇʀ ꜱʜᴀᴅᴏᴡ", FontFamily = kana, FontSize = 13, Foreground = mist, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) }));
        col.Children.Add(Fade(new TextBlock { Text = "shadows remember what light forgets", FontFamily = display, FontSize = 17, Foreground = silver, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 26, 0, 0) }));
        col.Children.Add(Fade(new TextBlock { Text = "серебряная тень — не отсутствие света, а его память", FontSize = 13.5, Foreground = (Brush)Application.Current.FindResource("Muted"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 320, Margin = new Thickness(0, 8, 0, 0) }));
        col.Children.Add(Fade(new TextBlock { Text = "《hot chocolate sushi ice-cream that loves ᴀᴇsᴛʜᴇᴛɪᴄs and ɪɴᴅɪᴇ ɢᴀᴍᴇs》", FontSize = 12.5, Foreground = (Brush)Application.Current.FindResource("Ash"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 340, Margin = new Thickness(0, 18, 0, 0) }));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 30, 0, 0) };
        var steam = new Button { Content = "Профиль Steam", Style = (Style)Application.Current.FindResource("Primary"), Padding = new Thickness(20, 11, 20, 11), Margin = new Thickness(0, 0, 10, 0) };
        steam.Click += (_, _) => Process.Start(new ProcessStartInfo("https://steamcommunity.com/id/sai_eun") { UseShellExecute = true });
        var close = new Button { Content = "Закрыть", Padding = new Thickness(20, 11, 20, 11) };
        close.Click += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);
        buttons.Children.Add(steam);
        buttons.Children.Add(close);
        col.Children.Add(Fade(buttons));
        col.Children.Add(Fade(new TextBlock { Text = "Club Portable Linker, сборщик портабл-пакетов", FontSize = 11.5, Foreground = (Brush)Application.Current.FindResource("Ash"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) }));
        root.Children.Add(col);
        Content = root;
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = new TranslateTransform();
    }

    // Показ: карточка всплывает, солнце встаёт, буквы ZAKAT сходятся, текст проявляется по очереди.
    public void Play()
    {
        if (!Motion.On) { _sun.Lift = 1; return; }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ((TranslateTransform)RenderTransform).BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease });
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300)));
        _sun.Rise(0, 1, 2200);
        _title.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(1200)) { BeginTime = TimeSpan.FromMilliseconds(250) });
        _title.RenderTransform = new ScaleTransform(1.25, 1, 0, 0);
        _title.RenderTransformOrigin = new Point(0.5, 0.5);
        _title.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.25, 1, TimeSpan.FromMilliseconds(1400)) { BeginTime = TimeSpan.FromMilliseconds(250), EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut } });
        for (var i = 0; i < _fades.Count; i++)
        {
            _fades[i].BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(700)) { BeginTime = TimeSpan.FromMilliseconds(400 + i * 110) });
        }
    }

    private T Fade<T>(T element) where T : UIElement
    {
        _fades.Add(element);
        return element;
    }

    // Вертикальная кана: WPF не умеет writing-mode, поэтому столбик из символов.
    private static UIElement Vertical(string text, FontFamily font, double size, Brush brush, HorizontalAlignment side, double inset)
    {
        var panel = new StackPanel { HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(inset, 60, inset, 0), IsHitTestVisible = false };
        foreach (var ch in text)
        {
            panel.Children.Add(new TextBlock { Text = ch == ' ' ? "" : ch.ToString(), FontFamily = font, FontSize = size, Foreground = brush, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, size * 0.6), Height = ch == ' ' ? size : double.NaN });
        }

        return panel;
    }
}

// Звёзды: детерминированная раскладка (одинакова между запусками), мерцание — у каждой своё.
static class Starfield
{
    public static void Fill(Canvas canvas, int count, double width, double height, int seed)
    {
        var rnd = new Random(seed);
        var star = (Brush)Application.Current.FindResource("Silver");
        for (var i = 0; i < count; i++)
        {
            var size = rnd.NextDouble() < 0.15 ? 2 : 1;
            var dot = new Ellipse { Width = size, Height = size, Fill = star, Opacity = 0.15 + rnd.NextDouble() * 0.5 };
            Canvas.SetLeft(dot, rnd.NextDouble() * width);
            Canvas.SetTop(dot, rnd.NextDouble() * height);
            canvas.Children.Add(dot);
            if (Motion.On)
            {
                dot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(dot.Opacity, 0.08, TimeSpan.FromSeconds(1.5 + rnd.NextDouble() * 2))
                {
                    AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromSeconds(rnd.NextDouble() * 4)
                });
            }
        }
    }
}
