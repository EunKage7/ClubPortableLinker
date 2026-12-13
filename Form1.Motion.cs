using System.Drawing.Drawing2D;
using System.Runtime.CompilerServices;

namespace ClubPortableLinker;

// Движение (2026-12-12): выделение, которое «едет» за нажатой кнопкой (меню слева и
// фильтры журнала), и плавная смена вкладок. Всё рисуется поверх существующей раскладки —
// ни один контрол не двигается, поэтому ui-shots и геометрия не меняются.
public partial class Form1
{
    /// <summary>
    /// Скользящая подложка под активной кнопкой группы. Хост (панель с кнопками) рисует её
    /// в промежутках, а каждая RoundedButton — у себя внутри (см. PaintBackdrop), поэтому
    /// подложка непрерывно проезжает и под кнопками, и между ними.
    /// </summary>
    internal sealed class SlideHighlight
    {
        private static readonly ConditionalWeakTable<Control, SlideHighlight> Hosts = new();
        private static readonly System.Windows.Forms.Timer Clock = new() { Interval = 15 };
        private static readonly HashSet<SlideHighlight> Moving = [];

        private readonly Control _host;
        private Control? _target;
        private RectangleF _from;
        private Color _fromColor, _toColor = Color.Empty;
        private long _start;
        private bool _animating;
        // Прогресс, замороженный на кадр. Подложку рисуют хост и КАЖДАЯ кнопка своим куском;
        // когда каждый брал время сам, куски одного кадра оказывались в разных местах, и
        // подложка на ходу рвалась на полосы (покадровая съёмка 13.12, кадры 0463–0514).
        private float _frameP = 1f;

        public int Radius { get; init; } = 8;
        public bool Indicator { get; init; }
        public bool Glow { get; init; }
        public Color Track { get; init; } = Color.Empty;
        public Color TrackBorder { get; init; } = Color.Empty;
        public int TrackRadius { get; init; } = 10;
        public bool Outline { get; init; }
        public int DurationMs { get; init; } = 260;

        static SlideHighlight()
        {
            Clock.Tick += (_, _) =>
            {
                foreach (var slide in Moving.ToArray())
                {
                    slide.Step();
                }

                if (Moving.Count == 0)
                {
                    Clock.Stop();
                }
            };
        }

        public SlideHighlight(Control host)
        {
            _host = host;
            host.Paint += (_, e) => PaintHost(e.Graphics);
            Hosts.AddOrUpdate(host, this);
            // WS_EX_COMPOSITED: Windows собирает хост со всеми кнопками в одном буфере и выводит
            // разом. Без него на экран успевал попасть кадр, где фон хоста уже с подложкой на
            // новом месте, а кнопка — ещё со старой: тонкая оранжевая черта между пунктами.
            if (host.IsHandleCreated) { MakeComposited(host); }
            host.HandleCreated += (_, _) => MakeComposited(host);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

        private static void MakeComposited(Control host)
        {
            const int GWL_EXSTYLE = -20;
            const long WS_EX_COMPOSITED = 0x02000000;
            var style = GetWindowLongPtr(host.Handle, GWL_EXSTYLE).ToInt64();
            if ((style & WS_EX_COMPOSITED) == 0)
            {
                SetWindowLongPtr(host.Handle, GWL_EXSTYLE, new IntPtr(style | WS_EX_COMPOSITED));
            }
        }

        public static bool TryGet(Control? host, out SlideHighlight slide)
        {
            slide = null!;
            return host is not null && Hosts.TryGetValue(host, out slide!);
        }

        public void MoveTo(Control target, Color color, bool animate)
        {
            if (_target == target && _toColor == color)
            {
                return;
            }

            var canAnimate = animate && _target is not null && _host.IsHandleCreated && _host.Visible && !UiSelfTest.Running;
            _from = canAnimate ? CurrentRect() : target.Bounds;
            _fromColor = canAnimate ? CurrentColor() : color;
            _frameP = 0f;
            _target = target;
            _toColor = color;
            _start = Environment.TickCount64;
            _animating = canAnimate;
            if (canAnimate)
            {
                Moving.Add(this);
                Clock.Start();
            }

            _host.Invalidate(true);
        }

        private float Progress() => _animating ? _frameP : 1f;

        private float ClockProgress()
        {
            var t = Math.Clamp((Environment.TickCount64 - _start) / (float)DurationMs, 0f, 1f);
            return 1f - (float)Math.Pow(1f - t, 3);   // easeOutCubic
        }

        private RectangleF CurrentRect()
        {
            if (_target is null)
            {
                return RectangleF.Empty;
            }

            var to = (RectangleF)_target.Bounds;
            var p = Progress();
            return new RectangleF(
                _from.X + (to.X - _from.X) * p,
                _from.Y + (to.Y - _from.Y) * p,
                _from.Width + (to.Width - _from.Width) * p,
                _from.Height + (to.Height - _from.Height) * p);
        }

        private Color CurrentColor()
        {
            var p = Progress();
            if (_fromColor == Color.Empty) { return _toColor; }
            return Color.FromArgb(
                (int)(_fromColor.A + (_toColor.A - _fromColor.A) * p),
                (int)(_fromColor.R + (_toColor.R - _fromColor.R) * p),
                (int)(_fromColor.G + (_toColor.G - _fromColor.G) * p),
                (int)(_fromColor.B + (_toColor.B - _fromColor.B) * p));
        }

        private void Step()
        {
            if (_host.IsDisposed)
            {
                Moving.Remove(this);
                return;
            }

            _frameP = ClockProgress();
            if (_frameP >= 1f)
            {
                _animating = false;
                Moving.Remove(this);
            }

            // Весь кадр подложки — за один проход: хост и все кнопки с одним и тем же _frameP.
            _host.Invalidate(true);
            _host.Update();
        }

        private void PaintHost(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (Track != Color.Empty)
            {
                var track = new Rectangle(0, 0, _host.ClientSize.Width - 1, _host.ClientSize.Height - 1);
                track = new Rectangle(track.X, track.Y, track.Width, Math.Max(1, track.Height));
                using var path = RoundedRect(track, TrackRadius);
                using var fill = new SolidBrush(Track);
                g.FillPath(fill, path);
                if (TrackBorder != Color.Empty)
                {
                    using var pen = new Pen(TrackBorder);
                    g.DrawPath(pen, path);
                }
            }

            PaintPill(g, Point.Empty);
        }

        /// <summary>Фон кнопки-ребёнка: обычный фон (или дорожка) + кусок подложки под ней.</summary>
        public void PaintChildBackdrop(Graphics g, Control child, Action<Graphics> basePaint)
        {
            if (Track != Color.Empty)
            {
                using var fill = new SolidBrush(Track);
                g.FillRectangle(fill, child.ClientRectangle);
            }
            else
            {
                basePaint(g);
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            PaintPill(g, child.Location);
        }

        private void PaintPill(Graphics g, Point origin)
        {
            if (_target is null || _toColor == Color.Empty)
            {
                return;
            }

            var r = CurrentRect();
            if (r.Width < 2 || r.Height < 2)
            {
                return;
            }

            r.Offset(-origin.X, -origin.Y);
            var rect = Rectangle.Round(new RectangleF(r.X, r.Y, r.Width - 1, r.Height - 1));
            var color = CurrentColor();
            using var path = RoundedRect(rect, Radius);
            using (var fill = new SolidBrush(color))
            {
                g.FillPath(fill, path);
            }

            if (Glow)
            {
                var old = g.Clip;
                g.SetClip(path, CombineMode.Intersect);
                RadialGlow(g, new RectangleF(rect.X - rect.Height, rect.Y - rect.Height * 0.6f,
                    rect.Height * 2.6f, rect.Height * 2.2f), Accent, 70);
                g.Clip = old;
            }

            if (Outline)
            {
                using var pen = new Pen(Color.FromArgb(150, Lift(color, 0.45f)), 1f);
                g.DrawPath(pen, path);
            }

            if (Indicator)
            {
                using var bar = new SolidBrush(Accent);
                using var barPath = RoundedRect(new Rectangle(rect.X, rect.Y + (rect.Height - 18) / 2, 3, 18), 1);
                g.FillPath(bar, barPath);
            }
        }
    }

    // ---------- плавная смена вкладок ----------

    /// <summary>
    /// Старая страница снимается с экрана и растворяется поверх новой (прозрачное окно без
    /// фокуса и без кликов). Новая страница под ней уже настоящая — со всеми списками,
    /// полями и своей отрисовкой, поэтому никаких «картинок вместо контролов».
    /// </summary>
    private void CrossfadeTo(Control host, Action change)
    {
        if (UiSelfTest.Running || !Visible || WindowState == FormWindowState.Minimized || !host.IsHandleCreated)
        {
            change();
            return;
        }

        Bitmap? shot = null;
        Rectangle area;
        try
        {
            area = host.RectangleToScreen(host.ClientRectangle);
            shot = new Bitmap(Math.Max(1, area.Width), Math.Max(1, area.Height));
            using (var g = Graphics.FromImage(shot))
            {
                g.CopyFromScreen(area.Location, Point.Empty, area.Size);
            }
        }
        catch
        {
            shot?.Dispose();
            change();
            return;
        }

        var fade = new FadeOverlay(shot) { Bounds = area };
        try
        {
            fade.Show(this);
            fade.Update();
            // Слоистое окно DWM выводит на экран со следующим кадром композиции, а страница
            // под ним перерисовывается сразу. Без ожидания на экране мелькала НОВАЯ страница,
            // потом снова старая (это уже оверлей) и только потом растворение — ровно тот
            // «проблеск», который видно на покадровой съёмке. Ждём, пока снимок реально
            // окажется на экране, и только потом меняем страницу под ним.
            DwmFlush();
            DwmFlush();
        }
        catch
        {
            fade.Dispose();
            change();
            return;
        }

        change();
        host.Update();
        fade.Run();
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    private sealed class FadeOverlay : Form
    {
        private readonly Bitmap _image;
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
        private long _start;
        private float _p;
        private const int DurationMs = 240;

        public FadeOverlay(Bitmap image)
        {
            _image = image;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Bg;
            DoubleBuffered = true;
            Opacity = 0.99;   // сразу слоистое окно: без смены стиля посреди анимации
            _timer.Tick += (_, _) => Step();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // NOACTIVATE | TOOLWINDOW | TRANSPARENT (клики проходят насквозь).
                // LAYERED ставит сам WinForms через Opacity < 1.
                cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020;
                return cp;
            }
        }

        public void Run()
        {
            _start = Environment.TickCount64;
            _timer.Start();
        }

        // Две фазы вместо одного растворения. Одновременное растворение двух насыщенных
        // страниц давало кашу из двойного текста (кадры 1081–1164 съёмки 13.12). Теперь:
        //   0 … 45 %  — старая страница уплывает вверх и гаснет в цвет фона (окно непрозрачно);
        //   45 … 100 % — окно-фон само растворяется, и новая страница проступает из фона.
        private const float Split = 0.45f;

        private void Step()
        {
            var t = Math.Clamp((Environment.TickCount64 - _start) / (float)DurationMs, 0f, 1f);
            if (t >= 1f)
            {
                _timer.Stop();
                Close();
                return;
            }

            if (t < Split)
            {
                var k = t / Split;
                _p = 1f - (1f - k) * (1f - k);          // ease-out: старая уходит быстро
                Invalidate();
            }
            else
            {
                _p = 1f;
                var k = (t - Split) / (1f - Split);
                var eased = k * k * (3f - 2f * k);      // smoothstep: проявление без рывка
                Opacity = Math.Min(0.99, 1f - eased);
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Bg);
            if (_p >= 1f)
            {
                return;   // фаза проявления: окно — чистый фон, его растворяет Opacity
            }

            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            var scale = 1f - 0.012f * _p;
            var w = Width * scale;
            var h = Height * scale;
            var attrs = new System.Drawing.Imaging.ImageAttributes();
            attrs.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = 1f - _p });
            g.DrawImage(_image,
                Rectangle.Round(new RectangleF((Width - w) / 2f, (Height - h) / 2f - 8f * _p, w, h)),
                0, 0, _image.Width, _image.Height, GraphicsUnit.Pixel, attrs);
            attrs.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
                _image.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
