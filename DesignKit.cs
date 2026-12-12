using System.Drawing.Drawing2D;

namespace ClubPortableLinker;

// Примитивы макета: скруглённая карточка с цветной рамкой, плитка с иконкой, векторные
// глифы и текст с жирными вставками.
//
// Зачем: экраны состояний в макете нарисованы CSS — там скругления, градиенты, SVG-иконки
// и **жирные** куски внутри абзаца. У WinForms из коробки нет ничего из этого: Panel
// прямоугольная, Label умеет ровно один шрифт на всю строку. Чтобы «1 в 1» не превратилось
// в «похоже», рисуем это сами один раз и переиспользуем.
public static class DesignKit
{
    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        if (d <= 0)
        {
            path.AddRectangle(r);
            return path;
        }

        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // Цвет поверх фона с прозрачностью — в макете это rgba(241,101,101,0.14) и подобные.
    // WinForms не умеет альфа-фон у контролов, поэтому смешиваем заранее.
    public static Color Blend(Color over, Color under, double alpha)
    {
        return Color.FromArgb(
            (int)Math.Round(over.R * alpha + under.R * (1 - alpha)),
            (int)Math.Round(over.G * alpha + under.G * (1 - alpha)),
            (int)Math.Round(over.B * alpha + under.B * (1 - alpha)));
    }

    // Линейные иконки макета. Рисуем path'ами: растровые PNG на разных DPI мылятся.
    public static void Glyph(Graphics g, string kind, RectangleF box, Color color, float weight = 2f)
    {
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(color, weight) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

        // Работаем в координатах 24×24 из макета и масштабируем под фактический размер.
        var s = Math.Min(box.Width, box.Height) / 24f;
        float X(float v) => box.Left + v * s;
        float Y(float v) => box.Top + v * s;

        switch (kind)
        {
            case "disk-off": // диск не подключён: прямоугольник, перечёркнутый по диагонали
                g.DrawPath(pen, RoundedRect(new RectangleF(X(2), Y(5), 20 * s, 14 * s), 2 * s));
                g.DrawLine(pen, X(2), Y(5), X(22), Y(19));
                break;

            case "shield-check": // «данные целы»
                using (var path = new GraphicsPath())
                {
                    path.AddLine(X(12), Y(3), X(20), Y(7));
                    path.AddLine(X(20), Y(7), X(20), Y(13));
                    path.AddBezier(X(20), Y(13), X(20), Y(17), X(16.6f), Y(20.4f), X(12), Y(21));
                    path.AddBezier(X(12), Y(21), X(7.4f), Y(20.4f), X(4), Y(17), X(4), Y(13));
                    path.AddLine(X(4), Y(13), X(4), Y(7));
                    path.CloseFigure();
                    g.DrawPath(pen, path);
                }

                g.DrawLines(pen, [new PointF(X(9), Y(12)), new PointF(X(11), Y(14)), new PointF(X(15), Y(10))]);
                break;

            case "link-broken":
                g.DrawArc(pen, X(9.5f), Y(3.5f), 11 * s, 11 * s, 200, 200);
                g.DrawArc(pen, X(3.5f), Y(9.5f), 11 * s, 11 * s, 20, 200);
                g.DrawLine(pen, X(3), Y(3), X(21), Y(21));
                break;

            case "arrow-right":
                g.DrawLine(pen, X(5), Y(12), X(19), Y(12));
                g.DrawLines(pen, [new PointF(X(13), Y(6)), new PointF(X(19), Y(12)), new PointF(X(13), Y(18))]);
                break;

            case "refresh":
                g.DrawArc(pen, X(4), Y(3), 16 * s, 16 * s, 30, 300);
                g.DrawLines(pen, [new PointF(X(20), Y(5)), new PointF(X(20), Y(11)), new PointF(X(14), Y(11))]);
                break;

            case "warn-triangle":
                g.DrawPolygon(pen, [new PointF(X(12), Y(3)), new PointF(X(21), Y(19)), new PointF(X(3), Y(19))]);
                g.DrawLine(pen, X(12), Y(9), X(12), Y(14));
                g.DrawLine(pen, X(12), Y(16.6f), X(12), Y(17.1f));
                break;

            case "alert-circle":
                g.DrawEllipse(pen, X(3), Y(3), 18 * s, 18 * s);
                g.DrawLine(pen, X(12), Y(8), X(12), Y(13));
                g.DrawLine(pen, X(12), Y(15.9f), X(12), Y(16.4f));
                break;

            case "package": // коробка из пустого состояния каталога
                g.DrawLines(pen, [new PointF(X(21), Y(16)), new PointF(X(21), Y(8)), new PointF(X(12), Y(3)),
                    new PointF(X(3), Y(8)), new PointF(X(3), Y(16)), new PointF(X(12), Y(21)), new PointF(X(21), Y(16))]);
                g.DrawLines(pen, [new PointF(X(3.5f), Y(7.5f)), new PointF(X(12), Y(12)), new PointF(X(20.5f), Y(7.5f))]);
                g.DrawLine(pen, X(12), Y(12), X(12), Y(21));
                break;

            case "gamepad": // «игр пока нет»
                g.DrawPath(pen, RoundedRect(new RectangleF(X(2), Y(7), 20 * s, 11 * s), 4 * s));
                g.DrawLine(pen, X(7), Y(12), X(10), Y(12));
                g.DrawLine(pen, X(8.5f), Y(10.5f), X(8.5f), Y(13.5f));
                g.DrawLine(pen, X(16), Y(12), X(16.5f), Y(12));
                g.DrawLine(pen, X(14), Y(14), X(14.5f), Y(14));
                break;

            case "folder-plus": // «добавить папку поиска»
                g.DrawPath(pen, RoundedRect(new RectangleF(X(3), Y(5), 18 * s, 12 * s), 2 * s));
                g.DrawLine(pen, X(3), Y(9), X(21), Y(9));
                g.DrawLine(pen, X(12), Y(11), X(12), Y(15));
                g.DrawLine(pen, X(10), Y(13), X(14), Y(13));
                break;

            case "stop-square": // «остановить» — как в макете экрана ошибки
                g.DrawPath(pen, RoundedRect(new RectangleF(X(6), Y(6), 12 * s, 12 * s), 2 * s));
                break;

            case "error-circle":
                g.DrawEllipse(pen, X(3), Y(3), 18 * s, 18 * s);
                g.DrawLine(pen, X(15), Y(9), X(9), Y(15));
                g.DrawLine(pen, X(9), Y(9), X(15), Y(15));
                break;

            case "info-circle":
                g.DrawEllipse(pen, X(3), Y(3), 18 * s, 18 * s);
                g.DrawLine(pen, X(12), Y(11), X(12), Y(16));
                g.DrawLine(pen, X(12), Y(7.7f), X(12), Y(8.2f));
                break;

            case "link": // два звена цепи — знак линкера в шапке (макет «Клубный оранж 2.0»)
            {
                var state = g.Save();
                g.TranslateTransform(X(12), Y(12));
                g.RotateTransform(-45f);
                using (var a = RoundedRect(new RectangleF(-9.5f * s, -3.2f * s, 11f * s, 6.4f * s), 3.2f * s))
                {
                    g.DrawPath(pen, a);
                }

                using (var b = RoundedRect(new RectangleF(-1.5f * s, -3.2f * s, 11f * s, 6.4f * s), 3.2f * s))
                {
                    g.DrawPath(pen, b);
                }

                g.Restore(state);
                break;
            }

            case "layers": // «Библиотека»
                g.DrawPolygon(pen, [new PointF(X(3), Y(7)), new PointF(X(12), Y(3)), new PointF(X(21), Y(7)), new PointF(X(12), Y(11))]);
                g.DrawLines(pen, [new PointF(X(3), Y(12)), new PointF(X(12), Y(16)), new PointF(X(21), Y(12))]);
                g.DrawLines(pen, [new PointF(X(3), Y(17)), new PointF(X(12), Y(21)), new PointF(X(21), Y(17))]);
                break;

            case "plus-square": // «Создать пакет»
                g.DrawPath(pen, RoundedRect(new RectangleF(X(3), Y(3), 18 * s, 18 * s), 3 * s));
                g.DrawLine(pen, X(12), Y(8), X(12), Y(16));
                g.DrawLine(pen, X(8), Y(12), X(16), Y(12));
                break;

            case "check-circle": // «Применить / Проверить», тост «успех»
                g.DrawEllipse(pen, X(3), Y(3), 18 * s, 18 * s);
                g.DrawLines(pen, [new PointF(X(8), Y(12.2f)), new PointF(X(11), Y(15)), new PointF(X(16.5f), Y(9.5f))]);
                break;

            case "wrench": // «Обслуживание»
                g.DrawEllipse(pen, X(13), Y(3), 8 * s, 8 * s);
                g.DrawLine(pen, X(14.2f), Y(9.8f), X(4.5f), Y(19.5f));
                break;

            case "x":
                g.DrawLine(pen, X(6), Y(6), X(18), Y(18));
                g.DrawLine(pen, X(18), Y(6), X(6), Y(18));
                break;

            case "help-circle":
                g.DrawEllipse(pen, X(3), Y(3), 18 * s, 18 * s);
                g.DrawArc(pen, X(9.2f), Y(6.6f), 5.6f * s, 5.6f * s, 180, 225);
                g.DrawLine(pen, X(12), Y(12.8f), X(12), Y(13.6f));
                g.DrawLine(pen, X(12), Y(16.8f), X(12), Y(17.2f));
                break;

            case "shield-alert": // баннер «нет прав администратора»
                using (var shield = new GraphicsPath())
                {
                    shield.AddLine(X(12), Y(2.5f), X(20), Y(5.5f));
                    shield.AddLine(X(20), Y(5.5f), X(20), Y(12));
                    shield.AddBezier(X(20), Y(12), X(20), Y(17.5f), X(14), Y(21), X(12), Y(21.5f));
                    shield.AddBezier(X(12), Y(21.5f), X(10), Y(21), X(4), Y(17.5f), X(4), Y(12));
                    shield.AddLine(X(4), Y(12), X(4), Y(5.5f));
                    shield.CloseFigure();
                    g.DrawPath(pen, shield);
                }

                g.DrawLine(pen, X(12), Y(8), X(12), Y(12.5f));
                g.DrawLine(pen, X(12), Y(15.6f), X(12), Y(16.1f));
                break;

            case "drive": // баннер «нет игрового диска»
                g.DrawPath(pen, RoundedRect(new RectangleF(X(2.5f), Y(12), 19 * s, 8 * s), 2 * s));
                g.DrawLines(pen, [new PointF(X(2.5f), Y(13)), new PointF(X(6), Y(5)), new PointF(X(18), Y(5)), new PointF(X(21.5f), Y(13))]);
                g.DrawLine(pen, X(6.5f), Y(16), X(7), Y(16));
                g.DrawLine(pen, X(10), Y(16), X(10.5f), Y(16));
                break;

            case "terminal": // кнопка журнала в подвале
                g.DrawPath(pen, RoundedRect(new RectangleF(X(3), Y(4), 18 * s, 16 * s), 2.5f * s));
                g.DrawLines(pen, [new PointF(X(7), Y(9)), new PointF(X(10), Y(12)), new PointF(X(7), Y(15))]);
                g.DrawLine(pen, X(12), Y(15), X(17), Y(15));
                break;

            case "zakat": // знак автора «Z + закат»: половинка солнца над верхней чертой Z
                g.DrawArc(pen, X(8.5f), Y(5.5f), 7 * s, 7 * s, 180, 180);
                g.DrawLines(pen, [new PointF(X(5.5f), Y(9)), new PointF(X(18.5f), Y(9)),
                    new PointF(X(6), Y(19.5f)), new PointF(X(19), Y(19.5f))]);
                break;

            case "trash":
                g.DrawLine(pen, X(4), Y(7), X(20), Y(7));
                g.DrawLines(pen, [new PointF(X(9), Y(7)), new PointF(X(9), Y(5)), new PointF(X(15), Y(5)), new PointF(X(15), Y(7))]);
                g.DrawLines(pen, [new PointF(X(7), Y(7)), new PointF(X(8), Y(20)), new PointF(X(16), Y(20)), new PointF(X(17), Y(7))]);
                break;
        }

        g.SmoothingMode = old;
    }

    // Абзац с **жирными** вставками. Готового контрола в WinForms нет: Label — один шрифт на всю
    // строку, RichTextBox тащит каретку и полосы прокрутки. Здесь просто раскладываем слова
    // сами, поэтому перенос и выделение работают как в макете.
    public sealed class MarkupLabel : Control
    {
        private readonly List<(string Text, bool Bold)> _runs = [];
        private Color _accentColor = Color.White;

        public MarkupLabel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        // Цвет жирных кусков: в макете они светлее остального текста.
        public Color AccentColor
        {
            get => _accentColor;
            set { _accentColor = value; Invalidate(); }
        }

        public float LineSpacing { get; set; } = 1.35f;

        public string Markup
        {
            get => string.Concat(_runs.Select(r => r.Bold ? "**" + r.Text + "**" : r.Text));
            set
            {
                _runs.Clear();
                var parts = (value ?? string.Empty).Split("**");
                for (var i = 0; i < parts.Length; i++)
                {
                    if (parts[i].Length > 0)
                    {
                        _runs.Add((parts[i], i % 2 == 1));
                    }
                }

                Invalidate();
            }
        }

        // NoPadding обязателен: иначе GDI добавляет поля вокруг каждого куска и слова
        // расползаются. SingleLine — переносим мы сами, по словам.
        private const TextFormatFlags TextFlags =
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using var bold = new Font(Font, FontStyle.Bold);

            var lineHeight = Font.GetHeight(e.Graphics) * LineSpacing;
            float x = 0, y = 0;

            foreach (var (text, isBold) in _runs)
            {
                var font = isBold ? bold : Font;

                // Режем на слова, чтобы перенос шёл по пробелам, а не по символам.
                foreach (var word in SplitKeepingSpaces(text))
                {
                    if (word == "\n")
                    {
                        x = 0;
                        y += lineHeight;
                        continue;
                    }

                    // Меряем и рисуем через TextRenderer (GDI): у GraphicsMeasureString
                    // одиночный пробел получал нулевую ширину даже с MeasureTrailingSpaces,
                    // и слова слипались на стыках («Run.batимпортирует»). Заодно текст
                    // выглядит ровно как в остальных контролах — они тоже рисуются GDI.
                    var width = TextRenderer.MeasureText(e.Graphics, word, font,
                        new Size(int.MaxValue, int.MaxValue), TextFlags).Width;

                    if (x > 0 && x + width > Width)
                    {
                        x = 0;
                        y += lineHeight;
                        if (word == " ") { continue; }
                    }

                    TextRenderer.DrawText(e.Graphics, word, font,
                        new Point((int)Math.Round(x), (int)Math.Round(y)),
                        isBold ? AccentColor : ForeColor, TextFlags);
                    x += width;
                }
            }
        }

        private static IEnumerable<string> SplitKeepingSpaces(string text)
        {
            var current = string.Empty;
            foreach (var ch in text)
            {
                if (ch == '\n')
                {
                    if (current.Length > 0) { yield return current; current = string.Empty; }
                    yield return "\n";
                }
                else if (ch == ' ')
                {
                    if (current.Length > 0) { yield return current; current = string.Empty; }
                    yield return " ";
                }
                else
                {
                    current += ch;
                }
            }

            if (current.Length > 0) { yield return current; }
        }
    }

    // Карточка макета: скругление, цветная рамка, при желании — диагональный градиент шапки.
    public sealed class StateCard : Panel
    {
        public int Radius { get; set; } = 14;
        public Color BorderColor { get; set; } = Color.Empty;
        public Color GradientFrom { get; set; } = Color.Empty;
        public Color GradientTo { get; set; } = Color.Empty;

        public StateCard()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using var path = RoundedRect(r, Radius);

            if (GradientFrom != Color.Empty && GradientTo != Color.Empty)
            {
                using var fill = new LinearGradientBrush(
                    new RectangleF(0, 0, Math.Max(Width, 1), Math.Max(Height, 1)),
                    GradientFrom, GradientTo, 135f);
                e.Graphics.FillPath(fill, path);
            }
            else
            {
                using var fill = new SolidBrush(BackColor);
                e.Graphics.FillPath(fill, path);
            }

            if (BorderColor != Color.Empty)
            {
                using var pen = new Pen(BorderColor, 1f);
                e.Graphics.DrawPath(pen, path);
            }
        }
    }

    // Плитка 44×44 с иконкой из шапки карточки.
    public sealed class IconTile : Control
    {
        public string Kind { get; set; } = "info-circle";
        public Color Tint { get; set; } = Color.White;
        public Color TileColor { get; set; } = Color.Empty;
        public int Radius { get; set; } = 12;
        public float Weight { get; set; } = 2f;

        public IconTile()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (TileColor != Color.Empty)
            {
                using var path = RoundedRect(new RectangleF(0, 0, Width, Height), Radius);
                using var fill = new SolidBrush(TileColor);
                e.Graphics.FillPath(fill, path);
            }

            var size = Math.Min(Width, Height) * 0.52f;
            var box = new RectangleF((Width - size) / 2f, (Height - size) / 2f, size, size);
            Glyph(e.Graphics, Kind, box, Tint, Weight);
        }
    }
}
