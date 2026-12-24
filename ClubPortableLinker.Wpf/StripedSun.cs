namespace ClubPortableLinker.Wpf;

using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

// Полосатое полусолнце на горизонте из Steam-профиля: сверху диск сплошной, ниже его режут
// просветы, которые к горизонту всё шире и медленно ползут вниз — солнце «дышит» полосами.
// Lift (0..1) — насколько солнце поднялось из-за горизонта;
// анимируется при показе и наведении. Drift — включить движение просветов.
public sealed class StripedSun : FrameworkElement
{
    public static readonly DependencyProperty LiftProperty = DependencyProperty.Register(
        nameof(Lift), typeof(double), typeof(StripedSun), new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));

    // Фаза движения просветов 0..1 (один период полосы).
    public static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
        nameof(Phase), typeof(double), typeof(StripedSun), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Lift { get => (double)GetValue(LiftProperty); set => SetValue(LiftProperty, value); }

    public double Phase { get => (double)GetValue(PhaseProperty); set => SetValue(PhaseProperty, value); }

    private bool _drift;

    // Движение просветов. Пока элемент не на экране, анимация снята — кадры не тратятся.
    public bool Drift
    {
        get => _drift;
        set
        {
            _drift = value;
            SyncDrift();
        }
    }

    public StripedSun()
    {
        IsVisibleChanged += (_, _) => SyncDrift();
    }

    public void SyncDrift()
    {
        if (_drift && Motion.On && IsVisible)
        {
            BeginAnimation(PhaseProperty, Motion.Ambient(new DoubleAnimation(0, 1, TimeSpan.FromSeconds(2.4)) { RepeatBehavior = RepeatBehavior.Forever }));
        }
        else
        {
            BeginAnimation(PhaseProperty, null);
        }
    }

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
        // Градиент один на весь диск (абсолютные координаты), иначе каждая полоса начинала бы его заново.
        var fill = new LinearGradientBrush(
            [new GradientStop(Color.FromRgb(0xFF, 0xE9, 0xBE), 0), new GradientStop(Color.FromRgb(0xFF, 0x9A, 0x8A), 0.55), new GradientStop(Color.FromRgb(0xB4, 0x8C, 0xFF), 1)],
            new Point(0, cy - r), new Point(0, cy)) { MappingMode = BrushMappingMode.Absolute };
        fill.Freeze();

        // Просветы с шагом period: начинаются у верхней четверти диска и к горизонту растут от
        // волоска до ~60 % шага. Phase сдвигает всю решётку вниз на долю шага.
        var period = Math.Max(4, r * 0.16);
        var top = cy - r;
        var from = cy - r * 0.75;
        var y = top;
        for (var g = from - period + Phase * period; g < cy + period; g += period)
        {
            var k = Math.Clamp((g - from) / (r * 0.75), 0, 1);
            var gap = period * (0.07 + 0.55 * k);
            if (g + gap <= top) continue;
            if (g > y) dc.DrawRectangle(fill, null, new Rect(0, y, w, g - y));
            y = Math.Max(y, g + gap);
        }

        if (y < h) dc.DrawRectangle(fill, null, new Rect(0, y, w, h - y));
        dc.Pop();
        dc.Pop();
    }
}

static class Motion
{
    // Эффекты окна: звёзды, кометы, всплытия, пружины. Раньше брались из системной «Показывать
    // анимацию в Windows» (SystemParameters.ClientAreaAnimation) — на серверных и «под
    // быстродействие» образах она выключена, и все эффекты молча пропадали. Теперь свой переключатель: визитка ZAKAT → «Эффекты», настройка Effects
    // в linker.settings.json. По умолчанию включены. Ставится до создания окна (WpfProgram).
    public static bool On { get; set; } = true;

    // Бесконечный фон (звёзды, солнце, лучи). Без предела WPF рисует его с частотой монитора: на
    // 144 Гц окно круглосуточно ело больше половины ядра и туго отзывалось на клики.
    public static T Ambient<T>(T animation) where T : Timeline
    {
        Timeline.SetDesiredFrameRate(animation, 15);
        return animation;
    }
}
