using System.Drawing.Drawing2D;

namespace ClubPortableLinker;

// «Объём» для owner-draw контролов: свет сверху, тень снизу. Всё рисуется ВНУТРИ
// собственных границ контрола — раскладка не меняется ни на пиксель (ui-shots сверяет её).
//
// Почему не градиент тела карточки: внутри карточек десятки непрозрачных панелей цвета
// Surface, и на градиенте они проступили бы прямоугольниками. Поэтому объём дают кромки:
// светлый ободок сверху, тёмный край снизу и мягкая тень в 3-пиксельном поле карточки.
public partial class Form1
{
    /// <summary>Осветлить цвет: k = доля белого.</summary>
    internal static Color Lift(Color c, float k) => Mix(Color.White, c, k);

    /// <summary>Затемнить цвет: k = доля чёрного.</summary>
    internal static Color Sink(Color c, float k) => Mix(Color.Black, c, k);

    private static Color Mix(Color over, Color under, float k)
    {
        k = Math.Clamp(k, 0f, 1f);
        return Color.FromArgb(under.A,
            (int)(under.R + (over.R - under.R) * k),
            (int)(under.G + (over.G - under.G) * k),
            (int)(under.B + (over.B - under.B) * k));
    }

    /// <summary>Мягкая тень под скруглённым телом: несколько полупрозрачных слоёв со сдвигом вниз.</summary>
    private static void SoftShadow(Graphics g, Rectangle body, int radius, int depth = 3, int strength = 70)
    {
        for (var i = depth; i >= 1; i--)
        {
            var alpha = strength * (depth - i + 1) / (depth * 2 + 1);
            var r = new Rectangle(body.X + (i > 1 ? 1 : 0), body.Y + i, body.Width, body.Height);
            using var path = RoundedRect(r, radius);
            using var brush = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0));
            g.FillPath(brush, path);
        }
    }

    /// <summary>
    /// Кромка «свет сверху»: обводка, которая у верхнего края светлее, а к низу уходит
    /// в тёмный край. Даёт ощущение приподнятой пластины без градиента тела.
    /// </summary>
    private static void BevelEdge(Graphics g, GraphicsPath path, Rectangle body, Color edge, float width = 1f)
    {
        var area = new Rectangle(body.X, body.Y - 1, Math.Max(1, body.Width), Math.Max(2, body.Height + 2));
        using var brush = new LinearGradientBrush(area, Lift(edge, 0.22f), Sink(edge, 0.28f), LinearGradientMode.Vertical)
        {
            Blend = new Blend
            {
                Factors = [0f, 0.55f, 1f],
                Positions = [0f, 0.35f, 1f]
            }
        };
        using var pen = new Pen(brush, width);
        g.DrawPath(pen, path);
    }

    /// <summary>Тонкий светлый блик вдоль верхней кромки, затухающий к углам.</summary>
    private static void TopGleam(Graphics g, Rectangle body, int radius, int alpha)
    {
        var y = body.Y + 1;
        var x1 = body.X + radius;
        var x2 = body.Right - radius;
        if (x2 - x1 < 8)
        {
            return;
        }

        using var brush = new LinearGradientBrush(new Rectangle(x1 - 1, y, x2 - x1 + 2, 1),
            Color.Transparent, Color.Transparent, LinearGradientMode.Horizontal)
        {
            InterpolationColors = new ColorBlend
            {
                Colors = [Color.FromArgb(0, 255, 255, 255), Color.FromArgb(alpha, 255, 255, 255), Color.FromArgb(0, 255, 255, 255)],
                Positions = [0f, 0.5f, 1f]
            }
        };
        using var pen = new Pen(brush, 1f);
        g.DrawLine(pen, x1, y, x2, y);
    }

    /// <summary>Круглое свечение (радиальный градиент от цвета к прозрачному).</summary>
    private static void RadialGlow(Graphics g, RectangleF area, Color color, int alpha)
    {
        if (area.Width < 2 || area.Height < 2)
        {
            return;
        }

        using var path = new GraphicsPath();
        path.AddEllipse(area);
        using var brush = new PathGradientBrush(path)
        {
            CenterColor = Color.FromArgb(alpha, color),
            SurroundColors = [Color.FromArgb(0, color)]
        };
        g.FillPath(brush, path);
    }
}
