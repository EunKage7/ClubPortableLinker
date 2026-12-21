namespace ClubPortableLinker.Wpf;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

// Чёткий текст на всё приложение. Ставится на уровне Window и наследуется вниз, в том числе
// во всплывающие подсказки и меню (они берут свойства у своего владельца).
//   • Display — глифы ложатся на пиксельную сетку, как в обычных Windows-программах. В Ideal
//     (по умолчанию в WPF) мелкая кириллица 12–14 px выходит мыльной.
//   • ClearType + ClearTypeHint — WPF молча падает в серое сглаживание, если думает, что под
//     текстом может быть прозрачность; фон окна у нас сплошной чёрный, так что можно.
//   • Fixed — хинты шрифта всегда, даже в анимации (Animated давал «плавающие» буквы).
// Крупные заголовки (H1, «Z A K A T») сами переключаются на Ideal — см. Theme.xaml.
static class Crisp
{
    private static bool _applied;

    public static void Apply()
    {
        if (_applied) return;
        _applied = true;
        TextOptions.TextFormattingModeProperty.OverrideMetadata(typeof(Window), new FrameworkPropertyMetadata(TextFormattingMode.Display, FrameworkPropertyMetadataOptions.Inherits));
        TextOptions.TextRenderingModeProperty.OverrideMetadata(typeof(Window), new FrameworkPropertyMetadata(TextRenderingMode.ClearType, FrameworkPropertyMetadataOptions.Inherits));
        TextOptions.TextHintingModeProperty.OverrideMetadata(typeof(Window), new FrameworkPropertyMetadata(TextHintingMode.Fixed, FrameworkPropertyMetadataOptions.Inherits));
        RenderOptions.ClearTypeHintProperty.OverrideMetadata(typeof(Window), new FrameworkPropertyMetadata(ClearTypeHint.Enabled, FrameworkPropertyMetadataOptions.Inherits));
    }

    // Крупный текст (от ~20 px): в Display контур рубится по пикселям — переводим на Ideal.
    public static T Large<T>(T element) where T : DependencyObject
    {
        TextOptions.SetTextFormattingMode(element, TextFormattingMode.Ideal);
        return element;
    }
}

// Кометы: раз в несколько секунд по небу чиркает звезда — как в визитке прежнего окна.
// Одна комета = короткий хвост-градиент и яркая голова; летит наискосок вниз ~0,9 с, вспыхивает
// и гаснет. Живёт только пока хост на экране: свёрнутое окно и закрытая визитка не тратят кадры.
sealed class Comets
{
    private readonly Canvas _host;
    private readonly Func<Size> _area;
    private readonly double _minGap, _maxGap, _length;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private readonly Random _rnd;
    private bool _running;

    // area — где можно появляться (верх неба); gap — пауза между кометами в секундах.
    public Comets(Canvas host, Func<Size> area, double minGap = 5, double maxGap = 9, double length = 120, int seed = 7)
    {
        _host = host;
        _area = area;
        _minGap = minGap;
        _maxGap = maxGap;
        _length = length;
        _rnd = new Random(seed);
        _timer.Tick += (_, _) => { Launch(); Arm(); };
        _host.IsVisibleChanged += (_, _) => Sync();
    }

    public void Start()
    {
        _running = true;
        Sync();
    }

    public void Stop()
    {
        _running = false;
        Sync();
    }

    private void Sync()
    {
        if (_running && Motion.On && _host.IsVisible)
        {
            if (!_timer.IsEnabled) Arm(first: true);
        }
        else
        {
            _timer.Stop();
        }
    }

    private void Arm(bool first = false)
    {
        // Первая — быстро, чтобы эффект было видно сразу после открытия.
        var seconds = first ? 1.6 + _rnd.NextDouble() * 1.5 : _minGap + _rnd.NextDouble() * (_maxGap - _minGap);
        _timer.Interval = TimeSpan.FromSeconds(seconds);
        _timer.Start();
    }

    public void Launch()
    {
        var area = _area();
        if (area.Width < 80 || area.Height < 40) return;
        var silver = Color.FromRgb(0xE8, 0xE8, 0xEC);
        var warm = Color.FromRgb(0xFF, 0xE9, 0xBE);
        var length = _length * (0.7 + _rnd.NextDouble() * 0.6);
        var angle = 18 + _rnd.NextDouble() * 16;           // наискосок вниз вправо
        var flight = length * 1.6;                          // путь за полёт
        var startX = area.Width * 0.05 + _rnd.NextDouble() * area.Width * 0.7;
        var startY = _rnd.NextDouble() * area.Height;

        // Хвост слева направо: прозрачный → серебро → тёплая голова.
        var tail = new Rectangle
        {
            Width = length, Height = 1.6, RadiusX = 0.8, RadiusY = 0.8,
            Fill = new LinearGradientBrush([
                new GradientStop(Color.FromArgb(0, silver.R, silver.G, silver.B), 0),
                new GradientStop(Color.FromArgb(140, silver.R, silver.G, silver.B), 0.75),
                new GradientStop(warm, 1)], 0)
        };
        var head = new Ellipse
        {
            Width = 5, Height = 5,
            Fill = new RadialGradientBrush(Colors.White, Color.FromArgb(0, warm.R, warm.G, warm.B)),
            Margin = new Thickness(length - 3.5, -1.7, 0, 0)
        };
        var comet = new Canvas { IsHitTestVisible = false, Opacity = 0, Width = length, Height = 2 };
        comet.Children.Add(tail);
        comet.Children.Add(head);
        var move = new TranslateTransform();
        comet.RenderTransform = new TransformGroup { Children = { new RotateTransform(angle, length, 1), move } };
        Canvas.SetLeft(comet, startX - length);
        Canvas.SetTop(comet, startY);
        _host.Children.Add(comet);

        var duration = TimeSpan.FromMilliseconds(800 + _rnd.NextDouble() * 400);
        var rad = angle * Math.PI / 180;
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseIn };
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, flight * Math.Cos(rad), duration) { EasingFunction = ease });
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, flight * Math.Sin(rad), duration) { EasingFunction = ease });
        var fade = new DoubleAnimationUsingKeyFrames { Duration = duration };
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromPercent(0.35), new SineEase()));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1), new SineEase()));
        fade.Completed += (_, _) => _host.Children.Remove(comet);
        comet.BeginAnimation(UIElement.OpacityProperty, fade);
    }
}
