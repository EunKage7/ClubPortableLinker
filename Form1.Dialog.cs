using System.Runtime.InteropServices;

namespace ClubPortableLinker;

// Тёмный диалог вместо системного MessageBox (2026-12-13).
//
// Белое окно Windows посреди тёмного интерфейса било по глазам сильнее любой ошибки, о
// которой сообщало, — а спрашивает программа часто: перенос данных, импорт реестра, удаление
// заготовки. Сигнатура повторяет MessageBox.Show, поэтому вызовы заменены один к одному.
public partial class Form1
{
    private sealed class DarkDialog : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        private readonly Color _accent;
        private readonly string _glyph;

        public static DialogResult Show(IWin32Window? owner, string text) =>
            Show(owner, text, "Club Portable Linker", MessageBoxButtons.OK, MessageBoxIcon.None);

        public static DialogResult Show(IWin32Window? owner, string text, string caption,
            MessageBoxButtons buttons, MessageBoxIcon icon) =>
            Show(owner, text, caption, buttons, icon, MessageBoxDefaultButton.Button1);

        public static DialogResult Show(IWin32Window? owner, string text, string caption,
            MessageBoxButtons buttons, MessageBoxIcon icon, MessageBoxDefaultButton defaultButton)
        {
            try
            {
                using var dialog = new DarkDialog(text, caption, buttons, icon, defaultButton);
                return owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
            }
            catch
            {
                // Своё окно не построилось — вопрос всё равно должен дойти до оператора.
                return MessageBox.Show(owner, text, caption, buttons, icon, defaultButton);
            }
        }

        private DarkDialog(string text, string caption, MessageBoxButtons buttons,
            MessageBoxIcon icon, MessageBoxDefaultButton defaultButton)
        {
            Text = caption;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Surface;
            ForeColor = TextPrimary;
            Font = new Font("Segoe UI", 9.5F);
            KeyPreview = true;
            AutoScaleMode = AutoScaleMode.Dpi;

            (_accent, _glyph) = icon switch
            {
                MessageBoxIcon.Warning => (Warning, "!"),
                MessageBoxIcon.Error => (Danger, "×"),
                MessageBoxIcon.Question => (Accent, "?"),
                MessageBoxIcon.Information => (Accent, "i"),
                _ => (Color.Empty, "")
            };

            var textLeft = _glyph.Length > 0 ? 76 : 26;
            var maxText = 520;
            var measured = TextRenderer.MeasureText(text, Font, new Size(maxText, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            var body = new Label
            {
                Text = text,
                AutoSize = false,
                Location = new Point(textLeft, 24),
                Size = new Size(Math.Max(260, measured.Width + 4), measured.Height + 4),
                ForeColor = TextPrimary,
                BackColor = Color.Transparent,
                UseMnemonic = false
            };
            Controls.Add(body);

            var footerTop = Math.Max(body.Bottom, 24 + 44) + 22;
            var specs = Buttons(buttons);
            var defaultIndex = Math.Clamp(defaultButton switch
            {
                MessageBoxDefaultButton.Button2 => 1,
                MessageBoxDefaultButton.Button3 => 2,
                _ => 0
            }, 0, specs.Count - 1);

            var width = Math.Max(body.Right + 26, 120 * specs.Count + 60);
            var x = width - 18;
            for (var i = specs.Count - 1; i >= 0; i--)
            {
                var (label, result) = specs[i];
                var primary = i == defaultIndex;
                var button = primary ? MainButton(label) : SecondaryButton(label);
                button.Width = Math.Max(104, TextRenderer.MeasureText(label, button.Font).Width + 36);
                button.Height = 34;
                x -= button.Width;
                button.Location = new Point(x, footerTop + 14);
                x -= 10;
                button.DialogResult = result;
                Controls.Add(button);
                if (primary)
                {
                    AcceptButton = button;
                    ActiveControl = button;
                }

                if (result is DialogResult.Cancel or DialogResult.No ||
                    (specs.Count == 1 && result == DialogResult.OK))
                {
                    CancelButton = button;
                }
            }

            ClientSize = new Size(width, footerTop + 14 + 34 + 16);
            _footerTop = footerTop;
        }

        private readonly int _footerTop;

        private static List<(string Label, DialogResult Result)> Buttons(MessageBoxButtons buttons) => buttons switch
        {
            MessageBoxButtons.OKCancel => [("OK", DialogResult.OK), ("Отмена", DialogResult.Cancel)],
            MessageBoxButtons.YesNo => [("Да", DialogResult.Yes), ("Нет", DialogResult.No)],
            MessageBoxButtons.YesNoCancel => [("Да", DialogResult.Yes), ("Нет", DialogResult.No), ("Отмена", DialogResult.Cancel)],
            MessageBoxButtons.RetryCancel => [("Повторить", DialogResult.Retry), ("Отмена", DialogResult.Cancel)],
            _ => [("OK", DialogResult.OK)]
        };

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                var dark = 1;
                DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));   // тёмный заголовок
            }
            catch
            {
                // старая Windows — заголовок останется светлым, не страшно
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

            // Полоса кнопок — чуть темнее тела, как подвал карточки.
            using (var footer = new SolidBrush(Bg))
            {
                g.FillRectangle(footer, new Rectangle(0, _footerTop, ClientSize.Width, ClientSize.Height - _footerTop));
            }

            using (var line = new Pen(Border))
            {
                g.DrawLine(line, 0, _footerTop, ClientSize.Width, _footerTop);
            }

            if (_glyph.Length == 0)
            {
                return;
            }

            // Значок — кружок цвета важности с символом, без системных иконок.
            var circle = new Rectangle(24, 24, 36, 36);
            using (var fill = new SolidBrush(Color.FromArgb(40, _accent)))
            {
                g.FillEllipse(fill, circle);
            }

            using (var ring = new Pen(_accent, 1.6f))
            {
                g.DrawEllipse(ring, circle);
            }

            using var glyphFont = new Font("Segoe UI Semibold", 13F);
            TextRenderer.DrawText(g, _glyph, glyphFont, circle, _accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            // Ctrl+C копирует текст вопроса — как в системном окне, удобно для журнала/поддержки.
            if (e.Control && e.KeyCode == Keys.C)
            {
                try
                {
                    Clipboard.SetText(Text + Environment.NewLine + Environment.NewLine +
                                      string.Join(Environment.NewLine, Controls.OfType<Label>().Select(l => l.Text)));
                }
                catch
                {
                    // буфер занят другой программой
                }

                e.Handled = true;
            }

            base.OnKeyDown(e);
        }
    }
}
