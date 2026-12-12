using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace ClubPortableLinker;

// Оболочка окна по макету «Клубный оранж 2.0» (Claude Design, 2026-12-11): аварийные
// баннеры под шапкой, подвал с последней строкой журнала, тосты, окно «О программе» и
// горячие клавиши разделов. Логика движка здесь не живёт — только то, как окно сообщает
// оператору о происходящем.
public partial class Form1
{
    private Control? _adminBanner;
    private Control? _diskBanner;
    private Label? _footerLine;
    private Panel? _footerDot;
    private RoundedButton? _footerJournal;
    private Color _footerColor = TextFaint;

    // ---------- Баннеры: нет прав администратора / нет игрового диска ----------

    private TableLayoutPanel? _rootLayout;

    private Control BuildBanners(TableLayoutPanel root)
    {
        // Обычная панель с баннерами Dock=Top, высоту строки корня считаем сами. Раньше тут
        // был FlowLayoutPanel с AutoSize: он запоминал ширину развёрнутого окна и распирал
        // корень — на минимальном окне шапка, журнал и подвал уезжали за правый край.
        _rootLayout = root;
        var host = new Panel
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Bg
        };

        _adminBanner = Banner(
            "shield-alert", Warning,
            "Линкер запущен без прав администратора.",
            "mklink /J и импорт .reg не сработают — смотреть и проверять можно, применять нельзя.",
            "Перезапустить от админа", RelaunchAsAdmin, warnButton: true);
        _diskBanner = Banner(
            "drive", Danger,
            "Игровой диск не найден.",
            "Пакеты живут на D:/E:. Проверьте, что игровой диск подключён в CCBoot, — пока его нет, собирать некуда.",
            "Искать снова", () => { UpdateDiskPill(); Append("Игровой диск: проверено заново."); }, warnButton: false);

        _adminBanner.Dock = DockStyle.Top;
        _diskBanner.Dock = DockStyle.Top;
        ShowBanner(_adminBanner, !IsCurrentProcessAdministrator());
        ShowBanner(_diskBanner, false);
        // Dock=Top складывает снизу вверх по порядку добавления: админ — верхний.
        host.Controls.Add(_diskBanner);
        host.Controls.Add(_adminBanner);
        return host;
    }

    private void UpdateBannerRow()
    {
        if (_rootLayout is null || _rootLayout.RowStyles.Count < 2)
        {
            return;
        }

        // Visible у ребёнка скрытой формы всегда false — смотрим на собственный флаг.
        var height = 0;
        foreach (var banner in new[] { _adminBanner, _diskBanner })
        {
            if (banner is not null && BannerShown(banner))
            {
                height += banner.Height;
            }
        }

        var style = _rootLayout.RowStyles[1];
        if (style.SizeType != SizeType.Absolute || Math.Abs(style.Height - height) > 0.5f)
        {
            _rootLayout.RowStyles[1] = new RowStyle(SizeType.Absolute, height);
        }
    }

    private readonly HashSet<Control> _shownBanners = [];

    private bool BannerShown(Control banner) => _shownBanners.Contains(banner);

    private void ShowBanner(Control? banner, bool show)
    {
        if (banner is null)
        {
            return;
        }

        if (show) { _shownBanners.Add(banner); } else { _shownBanners.Remove(banner); }
        banner.Visible = show;
        UpdateBannerRow();
    }

    // Полоса-баннер: мягкая подложка цвета состояния, линия снизу, иконка, жирная суть,
    // приглушённое объяснение и кнопка «что сделать». Ответ — там, куда смотрит оператор.
    private Control Banner(string glyph, Color tone, string title, string text, string action, Action onAction, bool warnButton)
    {
        var bar = new Panel
        {
            Height = 46,
            Margin = Padding.Empty,
            BackColor = DesignKit.Blend(tone, Bg, 0.14),
            Padding = new Padding(48, 0, 14, 0)
        };
        bar.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var line = new Pen(tone))
            {
                e.Graphics.DrawLine(line, 0, bar.Height - 1, bar.Width, bar.Height - 1);
            }

            DesignKit.Glyph(e.Graphics, glyph, new RectangleF(18, (bar.Height - 18) / 2f, 18, 18), tone, 2f);
        };

        var button = warnButton ? MainButton(action) : SecondaryButton(action);
        if (warnButton)
        {
            button.BackColor = tone;
            button.HoverBackColor = DesignKit.Blend(Color.White, tone, 0.12);
            button.ForeColor = Color.FromArgb(28, 20, 5);   // WarningText из макета
        }

        button.AutoSize = false;
        button.Width = TextRenderer.MeasureText(action, button.Font).Width + 34;
        button.Height = 32;
        button.Dock = DockStyle.Right;
        button.Margin = Padding.Empty;
        button.Click += (_, _) => onAction();

        var label = new DesignKit.MarkupLabel
        {
            Dock = DockStyle.Fill,
            Markup = "**" + title + "**  " + text,
            ForeColor = TextMuted,
            AccentColor = TextPrimary,
            Font = new Font("Segoe UI", 9F),
            BackColor = Color.Transparent
        };

        var buttonHost = new Panel { Dock = DockStyle.Right, Width = button.Width + 8, Padding = new Padding(8, 7, 0, 7), BackColor = Color.Transparent };
        buttonHost.Controls.Add(button);
        button.Dock = DockStyle.Fill;

        var textHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 14, 10, 0), BackColor = Color.Transparent };
        textHost.Controls.Add(label);

        bar.Controls.Add(textHost);
        bar.Controls.Add(buttonHost);
        return bar;
    }

    private void UpdateDiskBanner(bool diskFound)
    {
        if (_diskBanner is not null && BannerShown(_diskBanner) == diskFound)
        {
            ShowBanner(_diskBanner, !diskFound);
        }
    }

    private void RelaunchAsAdmin()
    {
        if (_busy)
        {
            Warn("Идёт операция — перезапуск сейчас прервёт её. Дождитесь строки «Готово».");
            return;
        }

        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                return;
            }

            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
            Close();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Оператор нажал «Нет» в окне UAC — остаёмся как есть.
            Append("Перезапуск от имени администратора отменён.");
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: не удалось перезапуститься от имени администратора — " + ex.Message);
        }
    }

    // ---------- Подвал: последняя строка журнала + кнопка шторки ----------

    private Control BuildFooter()
    {
        var footer = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = HeaderBg,
            Padding = new Padding(18, 0, 10, 0)
        };
        footer.Paint += (_, e) =>
        {
            using var line = new Pen(Border);
            e.Graphics.DrawLine(line, 0, 0, footer.Width, 0);
        };

        // Последняя строка журнала: что сейчас произошло, видно всегда — даже когда
        // сам журнал свёрнут. Точка слева красится по смыслу строки.
        _footerDot = new Panel { Dock = DockStyle.Left, Width = 18, BackColor = Color.Transparent };
        _footerDot.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(_footerColor);
            e.Graphics.FillEllipse(brush, 2, (_footerDot.Height - 8) / 2f, 8, 8);
        };

        _footerLine = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = TextMuted,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 9F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = "Готов к работе. Сначала план/проверка, потом применение."
        };

        _footerJournal = SecondaryButton("Журнал");
        _footerJournal.Glyph = "terminal";
        _footerJournal.GlyphLeft = 10f;
        _footerJournal.GlyphSize = 15f;
        _footerJournal.GlyphWeight = 1.8f;
        _footerJournal.Padding = new Padding(26, 0, 6, 0);
        _footerJournal.Font = new Font("Segoe UI Semibold", 8.5F);
        _footerJournal.Size = new Size(140, 26);
        _footerJournal.Click += (_, _) => ToggleJournal(_logPanel is { Visible: false });
        _tips.SetToolTip(_footerJournal, "Открыть или свернуть журнал (Ctrl+J)");

        var right = new Panel { Dock = DockStyle.Right, Width = 150, BackColor = Color.Transparent, Padding = new Padding(8, 5, 0, 5) };
        _footerJournal.Dock = DockStyle.Fill;
        right.Controls.Add(_footerJournal);

        var zakat = new Label
        {
            Dock = DockStyle.Right,
            Width = 78,
            Text = "Закат",
            ForeColor = TextFaint,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI Semibold", 8.5F),
            TextAlign = ContentAlignment.MiddleRight,
            Padding = new Padding(0, 0, 4, 0),
            Cursor = Cursors.Hand
        };
        zakat.Paint += (_, e) =>
        {
            var w = TextRenderer.MeasureText("Закат", zakat.Font).Width;
            DesignKit.Glyph(e.Graphics, "zakat", new RectangleF(zakat.Width - w - 26, (zakat.Height - 16) / 2f, 16, 16), TextFaint, 2f);
        };
        zakat.Click += (_, _) => ShowAbout();
        _tips.SetToolTip(zakat, "О программе");

        footer.Controls.Add(_footerLine);
        footer.Controls.Add(_footerDot);
        footer.Controls.Add(zakat);
        footer.Controls.Add(right);
        UpdateFooterJournalButton();
        return footer;
    }

    // Зовётся из Append для каждой строки журнала.
    private void UpdateFooter(string message, Color tone)
    {
        if (_footerLine is null || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        _footerLine.Text = message.Trim();
        _footerColor = tone == LogFg ? TextFaint : tone;
        _footerDot?.Invalidate();
        UpdateFooterJournalButton();
    }

    private void UpdateFooterJournalButton()
    {
        if (_footerJournal is null)
        {
            return;
        }

        var open = _logPanel is { Visible: true };
        var text = open ? "Скрыть журнал" : "Журнал";
        if (!open && _logErrors > 0)
        {
            text += $"  · {_logErrors}";
        }

        _footerJournal.Text = text;
        _footerJournal.ForeColor = !open && _logErrors > 0 ? Danger : TextPrimary;
        _footerJournal.Invalidate();
    }

    // ---------- Тосты ----------

    private enum ToastKind { Success, Warning, Error, Info }

    private readonly List<ToastForm> _toasts = [];

    // Итог операции всплывает справа внизу: оператор видит результат там, где работает,
    // а не ищет строку в журнале. Вызывается из Append по итоговым строкам (✔ / ✖ / ⚠️),
    // поэтому каждая операция получает тост без правки её кода.
    private void Toast(ToastKind kind, string title, string text = "", Action? onClick = null)
    {
        if (IsDisposed || !IsHandleCreated || !Visible || WindowState == FormWindowState.Minimized || UiSelfTest.Running)
        {
            return;
        }

        try
        {
            while (_toasts.Count >= 4)
            {
                _toasts[0].Dismiss();
                _toasts.RemoveAt(0);
            }

            var toast = new ToastForm(kind, title, text) { ClickAction = onClick };
            toast.FormClosed += (_, _) =>
            {
                _toasts.Remove(toast);
                LayoutToasts(animate: true);
            };
            _toasts.Add(toast);
            toast.Show(this);
            LayoutToasts(animate: false);
        }
        catch
        {
            // тост — подсказка, а не часть операции: ни при каких условиях не роняем окно
        }
    }

    private void LayoutToasts(bool animate)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        var area = RectangleToScreen(ClientRectangle);
        var bottom = area.Bottom - 48;   // над подвалом
        for (var i = _toasts.Count - 1; i >= 0; i--)
        {
            var t = _toasts[i];
            if (t.IsDisposed) { continue; }

            bottom -= t.Height;
            t.SetHome(new Point(area.Right - t.Width - 18, bottom), animate);
            bottom -= 10;
        }
    }

    protected override void OnMove(EventArgs e)
    {
        base.OnMove(e);
        LayoutToasts(animate: false);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutToasts(animate: false);
    }

    // Итоговая строка журнала → тост. Только строки верхнего уровня с маркером итога:
    // вложенные «  ✔ BlueStacks: OK» остаются в журнале, иначе «Проверить все» засыпало
    // бы экран десятком тостов.
    private void ToastFromLog(string message)
    {
        if (string.IsNullOrEmpty(message) || char.IsWhiteSpace(message[0]))
        {
            return;
        }

        static (string Title, string Text) Split(string body)
        {
            body = body.Trim();
            var cut = body.IndexOfAny([':', '—', '.']);
            if (cut > 8 && cut < body.Length - 2 && cut < 60)
            {
                return (body[..cut].Trim(), body[(cut + 1)..].Trim(' ', '—', ':'));
            }

            return (body, "");
        }

        if (message.StartsWith('✔') || message.StartsWith('☑'))
        {
            var (title, text) = Split(message.TrimStart('✔', '☑', ' '));
            Toast(ToastKind.Success, title, text);
        }
        else if (message.StartsWith('✖'))
        {
            var (title, text) = Split(message.TrimStart('✖', ' '));
            ErrorToast(message, title, text);
        }
        else if (message.StartsWith("⚠"))
        {
            var (title, text) = Split(message.TrimStart('⚠', '\uFE0F', ' '));
            Toast(ToastKind.Warning, title, text);
        }
        else if (message.StartsWith("ОШИБКА:", StringComparison.Ordinal))
        {
            ErrorToast(message, "Ошибка", message["ОШИБКА:".Length..].Trim());
        }
    }

    // Тост ошибки несёт первый шаг решения; клик по нему открывает раздел справки.
    private void ErrorToast(string message, string title, string text)
    {
        var help = ErrorHelp.Find(message, isError: true);
        if (help is null)
        {
            Toast(ToastKind.Error, title, text);
            return;
        }

        var body = string.IsNullOrWhiteSpace(text) ? "→ " + help.Steps[0] : text + "\n→ " + help.Steps[0];
        Toast(ToastKind.Error, title, body, () => OpenGuide(help.GuideSection));
    }

    private sealed class ToastForm : Form
    {
        private readonly ToastKind _kind;
        private readonly string _title;
        private readonly string _text;
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
        private readonly int _lifeMs;
        private readonly long _born = Environment.TickCount64;
        private Point _home;
        private float _slide = 1f;   // 1 — за правым краем, 0 — на месте
        private bool _closing;
        private bool _hover;
        private long _pausedAt;
        private long _pausedTotal;

        private static readonly Color ToastBg = Color.FromArgb(35, 37, 42);   // #23252a

        public ToastForm(ToastKind kind, string title, string text)
        {
            _kind = kind;
            _title = title;
            _text = text;
            // Ошибки висят дольше: их надо успеть прочитать (макет: 7 с против 4.6).
            _lifeMs = kind == ToastKind.Error ? 7000 : 4600;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = ToastBg;
            DoubleBuffered = true;
            Font = new Font("Segoe UI", 9F);
            Width = 360;
            Height = MeasureHeight();
            Opacity = 0;
            Cursor = Cursors.Hand;
            _timer.Tick += (_, _) => Step();
        }

        // Не забираем фокус у главного окна: оператор мог печатать в поле.
        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080;   // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                var round = 2;
                DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
                var edge = ToColorRef(Border);
                DwmSetWindowAttribute(Handle, 34, ref edge, sizeof(int));
            }
            catch
            {
                // Win10 — прямоугольный тост, не страшно
            }
        }

        private int MeasureHeight()
        {
            using var bold = new Font("Segoe UI Semibold", 9.5F);
            var textW = Width - 58 - 34;
            var h = 14 + TextRenderer.MeasureText(_title, bold, new Size(textW, 999), TextFormatFlags.WordBreak).Height;
            if (!string.IsNullOrEmpty(_text))
            {
                h += 2 + Math.Min(96, TextRenderer.MeasureText(_text, Font, new Size(textW, 999), TextFormatFlags.WordBreak).Height);
            }

            return Math.Max(62, h + 18);
        }

        public void SetHome(Point home, bool animate)
        {
            _home = home;
            if (!animate || !_timer.Enabled)
            {
                Location = new Point(home.X + (int)(_slide * (Width + 24)), home.Y);
            }

            _timer.Start();
        }

        public void Dismiss()
        {
            _closing = true;
            _timer.Start();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _timer.Start();
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; _pausedAt = Environment.TickCount64; base.OnMouseEnter(e); }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hover) { _pausedTotal += Environment.TickCount64 - _pausedAt; }
            _hover = false;
            base.OnMouseLeave(e);
        }

        /// <summary>Что сделать по клику (кроме закрытия) — например, открыть справку.</summary>
        public Action? ClickAction { get; init; }

        protected override void OnClick(EventArgs e)
        {
            try { ClickAction?.Invoke(); } catch { /* тост не роняет окно */ }
            Dismiss();
            base.OnClick(e);
        }

        private long _closingAt;

        // Анимация по РЕАЛЬНОМУ времени, а не «шаг на тик». Живой прогон 2026-12-12: после
        // «Проверить все» окно занято перерисовкой, тики таймера WinForms (низкоприоритетные
        // WM_TIMER) пропускаются, и тост через 3 с всё ещё висел полупрозрачным и наполовину
        // за краем окна. Теперь сколько бы тиков ни пропало, через 280 мс он на месте.
        private void Step()
        {
            if (IsDisposed) { return; }

            var now = Environment.TickCount64;
            if (_closing)
            {
                if (_closingAt == 0) { _closingAt = now; }
                var t = Math.Clamp((now - _closingAt) / 180f, 0f, 1f);
                Opacity = 1 - t;
                Location = new Point(_home.X + (int)(t * 40), _home.Y);
                if (t >= 1f)
                {
                    _timer.Stop();
                    Close();
                }

                return;
            }

            // Выезд справа с лёгким «перелётом» (cubic-bezier .2,.9,.3,1.25 в макете):
            // easeOutBack по доле прошедших 280 мс.
            var p = Math.Clamp((now - _born) / 280f, 0f, 1f);
            const float c1 = 1.2f, c3 = c1 + 1f;
            var eased = 1f + c3 * MathF.Pow(p - 1f, 3) + c1 * MathF.Pow(p - 1f, 2);
            _slide = 1f - eased;
            Opacity = Math.Min(1.0, (now - _born) / 160.0);
            var target = new Point(_home.X + (int)(_slide * (Width + 24)), _home.Y);
            // Вертикаль (сдвиг очереди, когда соседний тост ушёл) — плавно к цели.
            var dy = target.Y - Location.Y;
            Location = new Point(target.X, Math.Abs(dy) <= 2 ? target.Y : Location.Y + (int)(dy * 0.4f));

            var lived = now - _born - _pausedTotal - (_hover ? now - _pausedAt : 0);
            if (lived >= _lifeMs)
            {
                Dismiss();
            }

            Invalidate(new Rectangle(0, Height - 4, Width, 4));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var tone = _kind switch
            {
                ToastKind.Success => Success,
                ToastKind.Warning => Warning,
                ToastKind.Error => Danger,
                _ => Info
            };

            using (var edge = new Pen(Border))
            {
                g.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);
            }

            // Иконка в мягком круге цвета состояния.
            using (var soft = new SolidBrush(DesignKit.Blend(tone, ToastBg, 0.16)))
            {
                g.FillEllipse(soft, 14, 14, 32, 32);
            }

            var glyph = _kind switch
            {
                ToastKind.Success => "check-circle",
                ToastKind.Warning => "warn-triangle",
                ToastKind.Error => "error-circle",
                _ => "info-circle"
            };
            DesignKit.Glyph(g, glyph, new RectangleF(20, 20, 20, 20), tone, 2f);

            var textW = Width - 58 - 34;
            using var bold = new Font("Segoe UI Semibold", 9.5F);
            var titleH = TextRenderer.MeasureText(_title, bold, new Size(textW, 999), TextFormatFlags.WordBreak).Height;
            TextRenderer.DrawText(g, _title, bold, new Rectangle(58, 13, textW, titleH), TextPrimary,
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            if (!string.IsNullOrEmpty(_text))
            {
                TextRenderer.DrawText(g, _text, Font, new Rectangle(58, 15 + titleH, textW, Height - titleH - 26), TextMuted,
                    TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }

            // Крестик закрытия.
            DesignKit.Glyph(g, "x", new RectangleF(Width - 28, 14, 14, 14), TextFaint, 1.8f);

            // Полоска-таймер снизу: сколько тосту осталось жить.
            var lived = Environment.TickCount64 - _born - _pausedTotal - (_hover ? Environment.TickCount64 - _pausedAt : 0);
            var left = Math.Clamp(1f - lived / (float)_lifeMs, 0f, 1f);
            using var bar = new SolidBrush(tone);
            g.FillRectangle(bar, 1, Height - 4, (Width - 2) * left, 3);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _timer.Dispose(); }
            base.Dispose(disposing);
        }
    }

    // ---------- «О программе» со знаком автора ----------

    private void ShowAbout()
    {
        using var dialog = new Form
        {
            Text = "О программе",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(420, 300),
            BackColor = Surface,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9.5F)
        };
        dialog.HandleCreated += (_, _) =>
        {
            try
            {
                var dark = 1;
                DwmSetWindowAttribute(dialog.Handle, 20, ref dark, sizeof(int));
                var caption = ToColorRef(Surface);
                DwmSetWindowAttribute(dialog.Handle, 35, ref caption, sizeof(int));
            }
            catch
            {
                // без тёмного заголовка — не критично
            }
        };

        var version = typeof(Form1).Assembly.GetName().Version?.ToString(3) ?? "";
        dialog.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var tile = new SolidBrush(AccentSoft))
            using (var tilePath = DesignKit.RoundedRect(new RectangleF(170, 28, 80, 80), 18))
            using (var pen = new Pen(Accent))
            {
                g.FillPath(tile, tilePath);
                g.DrawPath(pen, tilePath);
            }

            DesignKit.Glyph(g, "zakat", new RectangleF(186, 44, 48, 48), Accent, 2.2f);

            void Center(string text, Font font, Color color, int y)
            {
                TextRenderer.DrawText(g, text, font, new Rectangle(0, y, dialog.ClientSize.Width, 30), color,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPrefix);
            }

            using var big = new Font("Segoe UI", 14F, FontStyle.Bold);
            Center("Club Portable Linker" + (string.IsNullOrEmpty(version) ? "" : " " + version), big, TextPrimary, 124);
            Center("Автор — Закат", dialog.Font, Accent, 158);
            Center("Portable-пакеты, junction и реестр для CCBoot-клубов.", dialog.Font, TextMuted, 192);
            Center(".NET 8 · WinForms · один exe без зависимостей", dialog.Font, TextFaint, 214);
        };

        var ok = MainButton("Закрыть");
        ok.Size = new Size(120, 34);
        ok.Location = new Point((dialog.ClientSize.Width - 120) / 2, 248);
        ok.Click += (_, _) => dialog.Close();
        dialog.Controls.Add(ok);
        dialog.AcceptButton = ok;
        dialog.CancelButton = ok;
        dialog.ShowDialog(this);
    }

    // ---------- Горячие клавиши ----------

    // Ctrl+1…5 — разделы, Ctrl+J — журнал. Админ клуба часто работает с клавиатуры по RDP,
    // где мышь лагает; раньше без мыши переключиться между вкладками было нельзя.
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // F1 — справка; если в журнале недавно была ошибка — сразу на разделе с её решением.
        if (keyData == Keys.F1)
        {
            OpenGuide(_lastErrorHelp?.GuideSection);
            return true;
        }

        if ((keyData & Keys.Control) == Keys.Control && (keyData & (Keys.Alt | Keys.Shift)) == 0)
        {
            var key = keyData & Keys.KeyCode;
            if (key >= Keys.D1 && key <= Keys.D5)
            {
                SelectTab(key - Keys.D1);
                return true;
            }

            if (key == Keys.J)
            {
                ToggleJournal(_logPanel is { Visible: false });
                return true;
            }
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ---------- Библиотека: плитки-счётчики ----------

    private enum CatalogBucket { All, Ok, Problems, Unchecked }

    private CatalogBucket _catalogStateFilter = CatalogBucket.All;
    private readonly Dictionary<CatalogBucket, StatTile> _statTiles = [];

    private CatalogBucket BucketOf(string path)
    {
        if (!_settings.CatalogMarks.TryGetValue(path, out var mark) || string.IsNullOrEmpty(mark.CheckedUtc))
        {
            return CatalogBucket.Unchecked;
        }

        // «Не применён» — НЕ проблема: на машине сборки пакеты и не должны быть применены,
        // а «Проверить все» сама пишет «неприменённые тоже считаются целыми». Раньше плитка
        // показывала «С проблемами: 3» рядом с итогом «Все пакеты целы: 4/4».
        return mark.State.StartsWith("проблем", StringComparison.OrdinalIgnoreCase) ? CatalogBucket.Problems : CatalogBucket.Ok;
    }

    private Control BuildCatalogStats()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 1,
            BackColor = Bg,
            Margin = Padding.Empty,
            // Справа 12: карточка каталога под плитками имеет Margin 10 и рисует рамку на
            // 3 px внутрь — без этого ряд плиток торчал правее неё.
            Padding = new Padding(0, 0, 12, 12)
        };
        for (var i = 0; i < 4; i++)
        {
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        }

        (CatalogBucket Bucket, string Title, Color Tone, string Tip)[] tiles =
        [
            (CatalogBucket.All, "Пакетов", TextPrimary, "Все пакеты каталога"),
            (CatalogBucket.Ok, "Целые", Success, "Показать целые пакеты: исправные и ещё не применённые на этом ПК"),
            (CatalogBucket.Problems, "С проблемами", Danger, "Показать только пакеты с настоящими проблемами"),
            (CatalogBucket.Unchecked, "Не проверены", Warning, "Показать пакеты, которые ещё ни разу не проверялись")
        ];
        for (var i = 0; i < tiles.Length; i++)
        {
            var (bucket, title, tone, tip) = tiles[i];
            var tile = new StatTile(title, tone)
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(i == 0 ? 0 : 6, 0, i == tiles.Length - 1 ? 0 : 6, 0)
            };
            tile.Click += (_, _) =>
            {
                // Повторный клик по активной плитке снимает фильтр.
                _catalogStateFilter = _catalogStateFilter == bucket ? CatalogBucket.All : bucket;
                ApplyCatalogFilter();
            };
            _tips.SetToolTip(tile, tip + (bucket == CatalogBucket.All ? "" : " (повторный клик — показать все)"));
            _statTiles[bucket] = tile;
            grid.Controls.Add(tile, i, 0);
        }

        return grid;
    }

    private void UpdateCatalogStats()
    {
        if (_statTiles.Count == 0)
        {
            return;
        }

        var counts = new Dictionary<CatalogBucket, int>
        {
            [CatalogBucket.All] = _catalogAll.Count,
            [CatalogBucket.Ok] = 0,
            [CatalogBucket.Problems] = 0,
            [CatalogBucket.Unchecked] = 0
        };
        foreach (var path in _catalogAll)
        {
            counts[BucketOf(path)]++;
        }

        foreach (var (bucket, tile) in _statTiles)
        {
            tile.Value = counts[bucket];
            tile.Active = _catalogStateFilter == bucket && bucket != CatalogBucket.All;
        }
    }

    // Плитка: подпись мелким приглушённым, под ней крупная цифра цветом состояния.
    // Активная (выбранный фильтр) — рамка акцента, как у фокуса.
    private sealed class StatTile : Control
    {
        private readonly string _title;
        private readonly Color _tone;
        private int _value;
        private bool _active;
        private bool _hover;

        public StatTile(string title, Color tone)
        {
            _title = title;
            _tone = tone;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Font = new Font("Segoe UI", 9F);
        }

        // Число «досчитывает» до нового значения (easeOut, ~450 мс) — плитка оживает при
        // проверке пакетов, а не перескакивает цифрой.
        private float _shown;
        private float _countFrom;
        private long _countStart;
        private System.Windows.Forms.Timer? _countTimer;

        public int Value
        {
            get => _value;
            set
            {
                if (_value == value) { return; }
                _value = value;
                if (UiSelfTest.Running || !IsHandleCreated)
                {
                    _shown = value;
                    Invalidate();
                    return;
                }

                _countFrom = _shown;
                _countStart = Environment.TickCount64;
                if (_countTimer is null)
                {
                    _countTimer = new System.Windows.Forms.Timer { Interval = 16 };
                    _countTimer.Tick += (_, _) =>
                    {
                        var t = Math.Clamp((Environment.TickCount64 - _countStart) / 450f, 0f, 1f);
                        var p = 1f - (float)Math.Pow(1f - t, 3);
                        _shown = _countFrom + (_value - _countFrom) * p;
                        if (t >= 1f) { _shown = _value; _countTimer!.Stop(); }
                        Invalidate();
                    };
                }

                _countTimer.Start();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _countTimer?.Dispose(); }
            base.Dispose(disposing);
        }

        public bool Active
        {
            get => _active;
            set { if (_active != value) { _active = value; Invalidate(); } }
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }

        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Объёмная плитка (2026-12-12): тень, свечение цвета плитки из правого угла,
            // кромка «свет сверху», число с тенью. Под курсором плитка «приподнимается»
            // (на пиксель выше, тень глубже), активная — светится сильнее.
            var lift = _hover || _active ? 1 : 0;
            var body = new Rectangle(1, 1 - lift + 1, Math.Max(1, Width - 4), Math.Max(1, Height - 5));
            SoftShadow(g, body, 12, 3, _hover ? 110 : 75);
            using var path = RoundedRect(body, 12);
            using (var fill = new SolidBrush(_hover ? DesignKit.Blend(TextPrimary, Surface, 0.03) : Surface))
            {
                g.FillPath(fill, path);
            }

            var oldClip = g.Clip;
            g.SetClip(path);
            RadialGlow(g, new RectangleF(body.Right - body.Height * 1.3f, body.Y - body.Height * 0.7f,
                body.Height * 2f, body.Height * 1.8f), _tone, _active ? 85 : _hover ? 70 : 45);
            // Цветная полоска снизу — «подсветка» цифры.
            using (var bar = new LinearGradientBrush(new Rectangle(body.X, body.Bottom - 3, body.Width, 3),
                       Color.FromArgb(_active ? 230 : 150, _tone), Color.FromArgb(0, _tone), LinearGradientMode.Horizontal))
            {
                g.FillRectangle(bar, body.X, body.Bottom - 2, body.Width, 3);
            }

            g.Clip = oldClip;

            var edge = _active ? Accent : _hover ? DesignKit.Blend(Accent, Border, 0.45) : Border;
            BevelEdge(g, path, body, edge, _active ? 1.6f : 1f);
            TopGleam(g, body, 12, 40);

            TextRenderer.DrawText(g, _title, Font, new Rectangle(16, body.Y + 9, Width - 24, 20), TextMuted,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            using var big = new Font("Segoe UI", 18F, FontStyle.Bold);
            var number = ((int)Math.Round(_shown)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var numberRect = new Rectangle(14, body.Y + 27, Width - 24, Height - 33);
            const TextFormatFlags numberFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
            TextRenderer.DrawText(g, number, big, new Rectangle(numberRect.X + 1, numberRect.Y + 2, numberRect.Width, numberRect.Height),
                Color.FromArgb(10, 10, 12), numberFlags);
            TextRenderer.DrawText(g, number, big, numberRect, _tone, numberFlags);
        }
    }

    // ---------- --shell-demo: живая проверка оболочки ----------

    internal static int ShellDemo(string outDir)
    {
        Directory.CreateDirectory(outDir);
        ApplicationConfiguration.Initialize();
        using var form = new Form1();
        form.StartPosition = FormStartPosition.Manual;
        form.WindowState = FormWindowState.Normal;
        form.Bounds = new Rectangle(40, 40, 1400, 900);
        form.Show();
        form.Activate();
        Wait(1500);

        void Shot(string name)
        {
            Wait(700);
            var area = form.Bounds;
            using var bmp = new Bitmap(area.Width, area.Height);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(area.Location, Point.Empty, area.Size);
            }

            bmp.Save(Path.Combine(outDir, name), System.Drawing.Imaging.ImageFormat.Png);
            Console.WriteLine("снимок: " + name);
        }

        // 1. Журнал свёрнут, итоги операций → тосты (через обычный Append, как в работе).
        form.ToggleJournal(false, remember: false);
        form.Append("✔ Пакет собран: D:\\Programs\\Steam — 3 ссылки, 2 .reg");
        form.Append("⚠️ Проверка: 1 junction указывает на отсутствующую папку");
        form.Append("✖ Применение остановлено: путь занят другим пакетом");
        form.Append("ОШИБКА: нет доступа к C:\\ProgramData\\Battle.net");
        Shot("1-toasts.png");

        // 2. Ctrl+4 → Библиотека; клик по плитке «С проблемами» эмулируем фильтром.
        form.ProcessCmdKey(Keys.Control | Keys.D4);
        form._catalogStateFilter = CatalogBucket.Problems;
        form.ApplyCatalogFilter();
        Shot("2-library-ctrl4-problems.png");

        // 3. Ctrl+J → журнал открыт.
        form.ProcessCmdKey(Keys.Control | Keys.J);
        Shot("3-journal-open.png");
        Console.WriteLine($"журнал открыт: {form._logPanel?.Visible}, вкладка: {form._tabs?.SelectedIndex}");
        var cat = form._packageCatalog;
        var sum = cat.Columns.Cast<ColumnHeader>().Sum(c => c.Width);
        var style = GetWindowLong(cat.Handle, -16);
        Console.WriteLine($"каталог: client {cat.ClientSize.Width}, size {cat.Width}, колонки {sum} [{string.Join(",", cat.Columns.Cast<ColumnHeader>().Select(c => c.Width))}], HSCROLL={(style & 0x00100000) != 0}");
        form.Close();
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowScrollBar(IntPtr hWnd, int bar, bool show);

    private bool ProcessCmdKey(Keys keys)
    {
        var msg = new Message();
        return ProcessCmdKey(ref msg, keys);
    }

    private static void Wait(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    // Резиновая колонка таблицы: занимает всё, что не съели остальные. Раньше каждая таблица
    // пересчитывала её в Resize по зашитым ширинам соседей, и после сужения (открыли журнал)
    // ListView оставлял висеть горизонтальную полосу прокрутки — светлую, поверх строк: он
    // обновляет её лениво и не убирает, пока сумма колонок хоть на пиксель шире окна в момент
    // пересчёта. Второй проход после раскладки добивает остаток.
    private static void StretchColumn(ListView list, int index, int minWidth)
    {
        void Fit()
        {
            if (list.IsDisposed || list.Columns.Count <= index)
            {
                return;
            }

            var others = 0;
            for (var i = 0; i < list.Columns.Count; i++)
            {
                if (i != index) { others += list.Columns[i].Width; }
            }

            var width = Math.Max(minWidth, list.ClientSize.Width - others);
            if (list.Columns[index].Width != width)
            {
                list.Columns[index].Width = width;
            }

            // Колонки влезают, а полоса осталась (замер: колонки 745 при ширине 749,
            // WS_HSCROLL всё ещё стоит) — снимаем её сами. Если она реально нужна,
            // ListView вернёт её при следующей раскладке.
            if (list.IsHandleCreated && others + width <= list.ClientSize.Width &&
                (GetWindowLong(list.Handle, -16) & 0x00100000) != 0)
            {
                ShowScrollBar(list.Handle, 0, false);   // SB_HORZ
            }
        }

        list.Resize += (_, _) =>
        {
            Fit();
            if (list.IsHandleCreated)
            {
                list.BeginInvoke(Fit);
            }
        };
    }

    // ---------- Поля ввода макета 2.0 ----------

    // Поле — тёмная подложка card2, рамка line, r8; под курсором рамка светлее, в фокусе —
    // акцент. Рисует РОДИТЕЛЬ под полем: оборачивать TextBox в панель-рамку уже пробовали —
    // ломало раскладку (51 расхождение в визуальном тесте), а так контрол и его место в
    // таблице не меняются. Без этого поле было полоской 17 px без рамки, почти невидимой.
    private static void DecorateField(TextBox box)
    {
        var hover = false;
        Control? hooked = null;

        void Paint(object? sender, PaintEventArgs e)
        {
            if (!box.Visible || box.Parent is null)
            {
                return;
            }

            var r = Rectangle.Inflate(box.Bounds, 3, 4);
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var path = DesignKit.RoundedRect(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), 7);
            using (var fill = new SolidBrush(box.BackColor))
            {
                g.FillPath(fill, path);
            }

            var edge = box.Focused ? Accent : hover ? DesignKit.Blend(TextPrimary, Border, 0.18) : Border;
            using var pen = new Pen(edge, box.Focused ? 1.4f : 1f);
            g.DrawPath(pen, path);
        }

        void Hook()
        {
            if (hooked == box.Parent) { return; }
            if (hooked is not null) { hooked.Paint -= Paint; }
            hooked = box.Parent;
            if (hooked is not null)
            {
                hooked.Paint += Paint;
                hooked.Invalidate();
            }
        }

        void Redraw()
        {
            box.Parent?.Invalidate(Rectangle.Inflate(box.Bounds, 5, 6));
        }

        // Подсказку (PlaceholderText) WinForms рисует САМ — от x=0, мимо EM_SETMARGINS, и
        // системным серым. Перекрашиваем её поверх с тем же отступом, что у набранного текста.
        var cue = new CueFix(box);
        box.HandleCreated += (_, _) => cue.Attach();
        box.HandleDestroyed += (_, _) => cue.ReleaseHandle();
        if (box.IsHandleCreated)
        {
            cue.Attach();
        }

        box.ParentChanged += (_, _) => Hook();
        box.GotFocus += (_, _) => Redraw();
        box.LostFocus += (_, _) => Redraw();
        box.MouseEnter += (_, _) => { hover = true; Redraw(); };
        box.MouseLeave += (_, _) => { hover = false; Redraw(); };
        box.LocationChanged += (_, _) => box.Parent?.Invalidate();
        box.SizeChanged += (_, _) => box.Parent?.Invalidate();
        box.VisibleChanged += (_, _) => box.Parent?.Invalidate();
        Hook();
    }

    private sealed class CueFix(TextBox box) : NativeWindow
    {
        private const int WmPaint = 0x000F;

        public void Attach()
        {
            if (Handle == IntPtr.Zero && box.IsHandleCreated)
            {
                AssignHandle(box.Handle);
            }
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != WmPaint || box.TextLength > 0 || box.Focused || string.IsNullOrEmpty(box.PlaceholderText))
            {
                return;
            }

            try
            {
                using var g = Graphics.FromHwnd(box.Handle);
                using (var back = new SolidBrush(box.BackColor))
                {
                    g.FillRectangle(back, box.ClientRectangle);
                }

                TextRenderer.DrawText(g, box.PlaceholderText, box.Font,
                    new Rectangle(7, 0, Math.Max(1, box.ClientSize.Width - 14), box.ClientSize.Height),
                    TextFaint, TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPadding
                        | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
            catch
            {
                // не критично: останется системная подсказка
            }
        }
    }

    // ListView в режиме таблицы на Win11 расчерчивает ПУСТУЮ часть под последней строкой:
    // серые разделители колонок и синеватые полосы (замер снимка 2026-12-12: #353639 и
    // #111b27 на фоне #121316). Ни GridLines, ни смена темы их не убирают — comctl рисует
    // это сам. Поэтому после его WM_PAINT просто закрашиваем пустую зону фоном списка.
    private sealed class DarkListView : ListView
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x000F && View == View.Details && IsHandleCreated)   // WM_PAINT
            {
                PaintEmptyArea();
            }
        }

        private void PaintEmptyArea()
        {
            try
            {
                int top;
                if (Items.Count > 0)
                {
                    top = GetItemRect(Items.Count - 1).Bottom;
                }
                else
                {
                    var header = SendMessage(Handle, 0x101F, IntPtr.Zero, IntPtr.Zero);   // LVM_GETHEADER
                    top = header != IntPtr.Zero && GetWindowRect(header, out var r) ? r.Bottom - r.Top : 0;
                }

                var area = new Rectangle(0, Math.Max(0, top), ClientSize.Width, ClientSize.Height - Math.Max(0, top));
                if (area.Height <= 0 || area.Width <= 0)
                {
                    return;
                }

                using var g = CreateGraphics();
                using var brush = new SolidBrush(BackColor);
                g.FillRectangle(brush, area);
            }
            catch
            {
                // косметика: не мешаем списку жить
            }
        }
    }
}
