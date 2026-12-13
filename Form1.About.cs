using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace ClubPortableLinker;

// Визитка автора (2026-12-12) в стиле Steam-профиля «銀の影 · silver shadow»: чистый чёрный,
// белое полосатое солнце над горизонтом с отражением, уголки-рамки, катакана, small caps.
// Открывается кликом по «Закат» в подвале. Без внешних картинок — всё рисуется кодом.
public partial class Form1
{
    private void ShowAbout()
    {
        using var card = new ZakatCard(typeof(Form1).Assembly.GetName().Version?.ToString(3) ?? "");
        card.ShowDialog(this);
    }

    private sealed class ZakatCard : Form
    {
        private static readonly Color Ink = Color.FromArgb(0, 0, 0);
        private static readonly Color Silver = Color.FromArgb(232, 232, 236);
        private static readonly Color Mist = Color.FromArgb(150, 152, 160);
        private static readonly Color Ash = Color.FromArgb(86, 88, 96);
        private static readonly Color Line = Color.FromArgb(44, 45, 50);

        private readonly string _version;
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };
        private readonly long _born = Environment.TickCount64;
        private readonly (float X, float Y, float Phase, float Size)[] _stars;
        private readonly List<(Rectangle Box, string Url)> _links = [];
        private Rectangle _closeBox;
        private int _hotLink = -1;
        private bool _hotClose;

        private static readonly string Latin = PickFont("Century Gothic", "Segoe UI Light");
        private static readonly string Kana = PickFont("Yu Gothic Light", "Yu Gothic UI Light", "Yu Gothic", "Segoe UI");
        private static readonly string Body = PickFont("Segoe UI Variable Text", "Segoe UI");
        private static readonly string Mono = PickFont("Cascadia Mono Light", "Cascadia Mono", "Consolas");

        private static string PickFont(params string[] names)
        {
            using var installed = new InstalledFontCollection();
            var set = installed.Families.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return names.FirstOrDefault(set.Contains) ?? names[^1];
        }

        public ZakatCard(string version)
        {
            _version = version;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(440, 600);
            BackColor = Ink;
            ShowInTaskbar = false;
            KeyPreview = true;
            DoubleBuffered = true;
            Opacity = 0;
            Text = "ᴢᴀᴋᴀᴛ";

            var rnd = new Random(4);   // «4 ᴀᴍ» — звёзды всегда на тех же местах
            _stars = Enumerable.Range(0, 46)
                .Select(_ => ((float)rnd.NextDouble() * 440, (float)rnd.NextDouble() * 300 + 20,
                    (float)(rnd.NextDouble() * Math.PI * 2), rnd.NextDouble() < 0.18 ? 1.6f : 1f))
                .ToArray();

            _timer.Tick += (_, _) =>
            {
                var t = (Environment.TickCount64 - _born) / 1000.0;
                if (Opacity < 1) { Opacity = Math.Min(1, t / 0.35); }
                Invalidate();
            };
            _timer.Start();
            Deactivate += (_, _) => { if (Opacity >= 1) { Close(); } };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                var round = 2;   // скруглённые углы и тонкая рамка Windows 11
                DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
                var edge = ToColorRef(Line);
                DwmSetWindowAttribute(Handle, 34, ref edge, sizeof(int));
            }
            catch
            {
                // Win10 — прямоугольная карточка
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData is Keys.Escape or Keys.Enter) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _hotLink = _links.FindIndex(l => l.Box.Contains(e.Location));
            _hotClose = _closeBox.Contains(e.Location);
            Cursor = _hotLink >= 0 || _hotClose ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_closeBox.Contains(e.Location)) { Close(); return; }
            var link = _links.FindIndex(l => l.Box.Contains(e.Location));
            if (link >= 0)
            {
                try { Process.Start(new ProcessStartInfo(_links[link].Url) { UseShellExecute = true }); } catch { }
                return;
            }

            // Перетаскивание карточки за любое место.
            ReleaseCapture();
            SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Ink);
            var t = (float)((Environment.TickCount64 - _born) / 1000.0);
            var w = ClientSize.Width;

            // ---- звёзды: мерцают каждая в своём ритме ----
            foreach (var (sx, sy, phase, size) in _stars)
            {
                var a = (int)(40 + 110 * (0.5 + 0.5 * Math.Sin(t * 1.3 + phase)));
                using var star = new SolidBrush(Color.FromArgb(a, Silver));
                g.FillEllipse(star, sx, sy, size, size);
            }

            // ---- уголки-рамки ----
            using (var corner = new Pen(Color.FromArgb(120, Mist), 1f))
            {
                const int m = 16, len = 18;
                var b = new Rectangle(m, m + 14, w - m * 2 - 1, 302);
                g.DrawLines(corner, new Point[] {new Point(b.Left, b.Top + len), new Point(b.Left, b.Top), new Point(b.Left + len, b.Top)});
                g.DrawLines(corner, new Point[] {new Point(b.Right - len, b.Top), new Point(b.Right, b.Top), new Point(b.Right, b.Top + len)});
                g.DrawLines(corner, new Point[] {new Point(b.Left, b.Bottom - len), new Point(b.Left, b.Bottom), new Point(b.Left + len, b.Bottom)});
                g.DrawLines(corner, new Point[] {new Point(b.Right - len, b.Bottom), new Point(b.Right, b.Bottom), new Point(b.Right, b.Bottom - len)});
            }

            // ---- катакана сверху: 夜 月 静 夢 影 ----
            using (var kana = new Font(Kana, 8.5F))
            {
                DrawSpaced(g, "夜月静夢影", kana, Color.FromArgb(150, Mist), w / 2f, 34, 14);
            }

            // ---- полосатое солнце: всходит при открытии и медленно «дышит» полосами ----
            var rise = 1f - (float)Math.Pow(1 - Math.Min(1, t / 0.9), 3);
            var horizon = 236f;
            var r = 74f;
            var cx = w / 2f;
            var cy = horizon - 8 + (1 - rise) * 40;
            DrawGlow(g, cx, cy, r, horizon);
            DrawStripedSun(g, cx, cy, r, horizon, t);
            DrawRidges(g, w, horizon);
            DrawShootingStar(g, w, t);

            // ---- 夕焼け («закат») вертикально по краям рамки ----
            using (var side = new Font(Kana, 8F))
            {
                DrawVertical(g, "夕焼け", side, Color.FromArgb(110, Mist), 26, 150);
                DrawVertical(g, "静寂", side, Color.FromArgb(110, Mist), w - 38, 150);
            }

            // горизонт
            using (var hz = new LinearGradientBrush(new PointF(30, 0), new PointF(w - 30, 0), Color.Transparent, Color.Transparent))
            {
                hz.InterpolationColors = new ColorBlend
                {
                    Colors = [Color.FromArgb(0, Silver), Color.FromArgb(150, Silver), Color.FromArgb(0, Silver)],
                    Positions = [0f, 0.5f, 1f]
                };
                g.FillRectangle(hz, 30, horizon, w - 60, 1.2f);
            }

            // ---- имя ----
            using (var name = new Font(Latin, 26F))
            {
                DrawSpaced(g, "ZAKAT", name, Silver, cx, 278, 16);
            }

            using (var sub = new Font(Kana, 7.5F))
            {
                DrawSpaced(g, "銀の影 · SILVER SHADOW", sub, Mist, cx, 318, 3);
            }

            // ---- «о себе» ----
            using var body = new Font(Body, 9.5F);
            using var small = new Font(Body, 8.5F);
            Center(g, "《  hot chocolate sushi ice-cream  》", body, Silver, 352);
            Center(g, "that loves ᴀᴇsᴛʜᴇᴛɪᴄs and ɪɴᴅɪᴇ ɢᴀᴍᴇs", small, Mist, 374);

            using (var div = new Pen(Line))
            {
                g.DrawLine(div, 60, 404, w - 60, 404);
            }

            // ---- мини-инфа: ключ слева, значение справа, волосяные разделители ----
            var astana = DateTime.UtcNow.AddHours(5);
            var mood = astana.Hour switch
            {
                < 6 => "still awake",
                < 12 => "morning",
                < 18 => "daylight",
                _ => "sunset hours"
            };
            var rows = new (string Key, string Value)[]
            {
                ("ʟᴏᴄᴀᴛɪᴏɴ", "Astana, KZ · UTC+5"),
                ("ɴᴏᴡ", $"{astana:HH:mm} · {mood}"),
                ("ʙᴜɪʟᴅ", "Club Portable Linker" + (_version.Length > 0 ? " " + _version : ""))
            };
            using var key = new Font(Body, 9F);
            using var val = new Font(Mono, 8.5F);
            const int left = 68;
            var right = w - 68;
            var y = 418;
            using (var hair = new Pen(Color.FromArgb(28, 29, 33)))
            {
                foreach (var (k, v) in rows)
                {
                    TextRenderer.DrawText(g, k, key, new Rectangle(left, y, 120, 24), Mist, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    TextRenderer.DrawText(g, v, val, new Rectangle(left + 90, y, right - left - 90, 24), Silver, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                    y += 26;
                    g.DrawLine(hair, left, y - 1, right, y - 1);
                }
            }

            // ---- ссылки-чипы ----
            _links.Clear();
            var chips = new (string Label, string Url)[]
            {
                ("steam · sai_eun", "https://steamcommunity.com/id/sai_eun")
            };
            using var chipFont = new Font(Mono, 8.5F);
            var widths = chips.Select(c => TextRenderer.MeasureText(c.Label, chipFont).Width + 26).ToArray();
            var x = (w - widths.Sum() - 10 * (chips.Length - 1)) / 2;
            for (var i = 0; i < chips.Length; i++)
            {
                var box = new Rectangle(x, 518, widths[i], 28);
                _links.Add((box, chips[i].Url));
                var hot = _hotLink == i;
                using (var path = RoundedRect(box, 14))
                using (var pen = new Pen(hot ? Silver : Line))
                using (var fill = new SolidBrush(hot ? Color.FromArgb(22, Silver) : Ink))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(pen, path);
                }

                TextRenderer.DrawText(g, chips[i].Label, chipFont, box, hot ? Silver : Mist,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                x += widths[i] + 10;
            }

            // подпись и крестик
            using (var sign = new Font(Body, 7.5F))
            {
                Center(g, "мур  ·  ᴇsᴄ — закрыть", sign, Ash, 572);
            }

            _closeBox = new Rectangle(w - 30, 2, 26, 26);
            using (var x1 = new Pen(_hotClose ? Silver : Ash, 1.4f))
            {
                var c = _closeBox;
                g.DrawLine(x1, c.X + 9, c.Y + 9, c.Right - 9, c.Bottom - 9);
                g.DrawLine(x1, c.Right - 9, c.Y + 9, c.X + 9, c.Bottom - 9);
            }
        }

        // Солнце как на баннере профиля: сверху сплошное, к горизонту полосы шире, а просветы
        // между ними медленно ползут вниз. Под горизонтом — отражение тающими полосками.
        private static void DrawStripedSun(Graphics g, float cx, float cy, float r, float horizon, float t)
        {
            var disc = new RectangleF(cx - r, cy - r, r * 2, r * 2);
            var oldClip = g.Clip;
            using (var above = new Region(new RectangleF(0, 0, 2000, horizon)))
            {
                g.Clip = above;
                using var sunPath = new GraphicsPath();
                sunPath.AddEllipse(disc);
                using var sunRegion = new Region(sunPath);
                // Просветы: начинаются от середины диска и растут к низу.
                var drift = t * 6 % 14;
                for (var y = cy - r * 0.05f + drift; y < cy + r; y += 14)
                {
                    var k = Math.Clamp((y - (cy - r * 0.1f)) / (r * 1.1f), 0f, 1f);
                    var gap = 1f + k * 7f;
                    sunRegion.Exclude(new RectangleF(cx - r - 2, y, r * 2 + 4, gap));
                }

                using var sun = new LinearGradientBrush(disc, Color.FromArgb(255, 250, 250, 252), Color.FromArgb(255, 170, 172, 180), 90f);
                g.FillRegion(sun, sunRegion);
            }

            // отражение
            using (var below = new Region(new RectangleF(0, horizon + 3, 2000, 70)))
            {
                g.Clip = below;
                for (var i = 0; i < 7; i++)
                {
                    var y = horizon + 6 + i * 7 + (float)Math.Sin(t * 1.6 + i) * 0.8f;
                    var half = r * (0.92f - i * 0.11f) + (float)Math.Sin(t * 2 + i * 1.7) * 3;
                    if (half <= 4) { break; }
                    using var stripe = new SolidBrush(Color.FromArgb(Math.Max(10, 120 - i * 17), Silver));
                    g.FillRectangle(stripe, cx - half, y, half * 2, 1.6f);
                }
            }

            g.Clip = oldClip;
        }

        // Мягкий ореол за солнцем — только над горизонтом.
        private static void DrawGlow(Graphics g, float cx, float cy, float r, float horizon)
        {
            var old = g.Clip;
            using var above = new Region(new RectangleF(0, 0, 2000, horizon));
            g.Clip = above;
            using var path = new GraphicsPath();
            var R = r * 2.1f;
            path.AddEllipse(cx - R, cy - R, R * 2, R * 2);
            using var glow = new PathGradientBrush(path)
            {
                CenterColor = Color.FromArgb(46, Silver),
                SurroundColors = [Color.FromArgb(0, Silver)]
            };
            g.FillPath(glow, path);
            g.Clip = old;
        }

        // Два слоя гор у горизонта: солнце садится за них — «закат» в прямом смысле.
        private static void DrawRidges(Graphics g, int w, float horizon)
        {
            DrawRidge(g, w, horizon, 16f, 0.9f, Color.FromArgb(20, 20, 24));
            DrawRidge(g, w, horizon, 9f, 2.3f, Color.FromArgb(9, 9, 11));
        }

        private static void DrawRidge(Graphics g, int w, float horizon, float height, float seed, Color color)
        {
            var points = new List<PointF> { new(30, horizon) };
            for (var x = 30; x <= w - 30; x += 6)
            {
                var k = (x - 30f) / (w - 60f);
                var envelope = (float)Math.Sin(k * Math.PI);   // к краям горы сходят на нет
                var h = (float)(Math.Sin(x * 0.021 + seed) * 0.55 + Math.Sin(x * 0.057 + seed * 3) * 0.3 + Math.Sin(x * 0.13 + seed * 7) * 0.15);
                points.Add(new PointF(x, horizon - envelope * height * (0.55f + 0.45f * h)));
            }

            points.Add(new PointF(w - 30, horizon));
            using var brush = new SolidBrush(color);
            g.FillPolygon(brush, points.ToArray());
        }

        // Раз в ~7 секунд по небу чиркает звезда.
        private static void DrawShootingStar(Graphics g, int w, float t)
        {
            const float period = 7f, flight = 0.9f;
            var cycle = (int)(t / period);
            var local = t - cycle * period - 2f;
            if (local < 0 || local > flight)
            {
                return;
            }

            var rnd = new Random(cycle * 31 + 7);
            var sx = 60 + (float)rnd.NextDouble() * (w - 160);
            var sy = 40 + (float)rnd.NextDouble() * 70;
            var p = local / flight;
            var head = new PointF(sx + p * 110, sy + p * 46);
            var tail = new PointF(head.X - 38, head.Y - 16);
            var alpha = (int)(200 * Math.Sin(p * Math.PI));
            using var brush = new LinearGradientBrush(tail, head, Color.FromArgb(0, Silver), Color.FromArgb(alpha, Silver));
            using var pen = new Pen(brush, 1.2f);
            g.DrawLine(pen, tail, head);
        }

        private static void DrawVertical(Graphics g, string text, Font font, Color color, float x, float y)
        {
            foreach (var ch in text)
            {
                TextRenderer.DrawText(g, ch.ToString(), font, new Point((int)x, (int)y), color, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                y += font.Height + 3;
            }
        }

        private static void DrawSpaced(Graphics g, string text, Font font, Color color, float centerX, float y, float spacing)
        {
            var sizes = text.Select(ch => TextRenderer.MeasureText(g, ch.ToString(), font, Size.Empty, TextFormatFlags.NoPadding).Width).ToArray();
            var total = sizes.Sum() + spacing * (text.Length - 1);
            var x = centerX - total / 2f;
            for (var i = 0; i < text.Length; i++)
            {
                TextRenderer.DrawText(g, text[i].ToString(), font, new Point((int)Math.Round(x), (int)y), color, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                x += sizes[i] + spacing;
            }
        }

        private void Center(Graphics g, string text, Font font, Color color, int y)
        {
            TextRenderer.DrawText(g, text, font, new Rectangle(0, y, ClientSize.Width, 22), color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPrefix);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _timer.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
