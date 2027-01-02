namespace ClubPortableLinker.Wpf;

using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

// Состояние пакета маленьким солнцем, всегда рядом с подписью: взошло — готов, у горизонта —
// нужна проверка, полосы разъехались — сломан, мигает — идёт работа. Форма разная, а не только
// цвет: статус читается и без различения оттенков.
public sealed class StatusSun : FrameworkElement
{
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
        nameof(Status), typeof(TileStatus), typeof(StatusSun),
        new FrameworkPropertyMetadata(TileStatus.Check, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((StatusSun)d).SyncPulse()));

    // Свой цвет вместо цвета статуса: на залитой розовой плашке «Сломан» солнце тёмное.
    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(
        nameof(Ink), typeof(Brush), typeof(StatusSun), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush Risen = Frozen(new LinearGradientBrush(Color.FromRgb(0xFF, 0xE9, 0xBE), Color.FromRgb(0xFF, 0x9A, 0x8A), 90));

    // Полосы в сетке 24×11: верх и толщина. Просветы ровно в пиксель, иначе в этом размере каша.
    private static readonly (double Y, double H)[] Bars = [(1, 2), (4, 2), (7, 2), (10, 1)];

    public TileStatus Status { get => (TileStatus)GetValue(StatusProperty); set => SetValue(StatusProperty, value); }

    public Brush? Ink { get => (Brush?)GetValue(InkProperty); set => SetValue(InkProperty, value); }

    public StatusSun()
    {
        Width = 24;
        Height = 11;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        IsVisibleChanged += (_, _) => SyncPulse();
    }

    private void SyncPulse() => BeginAnimation(OpacityProperty, Status == TileStatus.Busy && IsVisible && Motion.On
        ? Motion.Ambient(new DoubleAnimation(1, 0.35, TimeSpan.FromMilliseconds(650)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever })
        : null);

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualHeight <= 0 || ActualWidth <= 0) return;
        var fill = Ink ?? Status switch
        {
            TileStatus.Ok => Risen,
            TileStatus.Broken => Ui.Brush("Rose"),
            TileStatus.Busy => Ui.Brush("Violet"),
            _ => Ui.Brush("Amber")
        };
        dc.PushTransform(new ScaleTransform(ActualWidth / 24, ActualHeight / 11));
        // Низкое солнце — тот же диск, опущенный за линию горизонта.
        var low = Status == TileStatus.Check ? 3 : 0;
        for (var i = 0; i < Bars.Length; i++)
        {
            var (y, h) = Bars[i];
            if (low > 0 && y + low + h > 9) break;
            var up = 11 - (y + h / 2);
            var half = Math.Sqrt(Math.Max(0, 100 - up * up));
            var shift = Status != TileStatus.Broken ? 0 : i % 2 == 0 ? 2 : -2;
            dc.DrawRectangle(fill, null, new Rect(12 - half + shift, y + low, half * 2, h));
        }

        if (low > 0) dc.DrawRectangle(fill, null, new Rect(1, 10, 22, 1));
        dc.Pop();
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
