namespace ClubPortableLinker.Wpf;

using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

// Полосатое полусолнце на горизонте из Steam-профиля: полосы к низу всё тоньше.
// Lift (0..1) — насколько солнце поднялось из-за горизонта; анимируется при показе и наведении.
public sealed class StripedSun : FrameworkElement
{
    public static readonly DependencyProperty LiftProperty = DependencyProperty.Register(
        nameof(Lift), typeof(double), typeof(StripedSun), new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Lift { get => (double)GetValue(LiftProperty); set => SetValue(LiftProperty, value); }

    public void Rise(double from, double to, int ms, int delayMs = 0)
    {
        if (!Motion.On) { Lift = to; return; }
        BeginAnimation(LiftProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth; var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var r = Math.Min(w / 2, h);
        var cy = h + (1 - Lift) * r * 0.9;          // центр под горизонтом, опущен на (1-Lift)
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
        dc.PushClip(new EllipseGeometry(new Point(w / 2, cy), r, r));
        // Полосы считаем от верха диска: толщина убывает, зазор постоянный.
        // Градиент один на весь диск (абсолютные координаты), иначе каждая полоса начинала бы его заново.
        var fill = new LinearGradientBrush(
            [new GradientStop(Color.FromRgb(0xFF, 0xE9, 0xBE), 0), new GradientStop(Color.FromRgb(0xFF, 0x9A, 0x8A), 0.55), new GradientStop(Color.FromRgb(0xB4, 0x8C, 0xFF), 1)],
            new Point(0, cy - r), new Point(0, cy)) { MappingMode = BrushMappingMode.Absolute };
        fill.Freeze();
        double[] bands = [0.20, 0.17, 0.14, 0.11, 0.085, 0.06, 0.035];
        var gap = r * 0.06;
        var y = cy - r;
        foreach (var k in bands)
        {
            var bh = r * k;
            dc.DrawRectangle(fill, null, new Rect(0, y, w, bh));
            y += bh + gap;
        }

        dc.Pop();
        dc.Pop();
    }
}

static class Motion
{
    // Системная настройка «Показывать анимацию в Windows». Выключена — никаких движений.
    public static bool On => SystemParameters.ClientAreaAnimation;
}
