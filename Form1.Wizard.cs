using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace ClubPortableLinker;

// Окно мастера «портировать программу» (2026-12-20). Это тонкая обёртка над PortWizard:
// полоса этапов, журнал, вопросы оператору и итог. Логики здесь нет — тред редизайна может
// перерисовать окно целиком, подписавшись на те же WizardEvent/WizardPrompt/WizardReport.
public partial class Form1
{
    // Вопрос мастера отдельным окном: из CLI (owner = null) и из окна мастера. Таймаут —
    // обратный отсчёт на главной кнопке: «нажал и забыл» не должен висеть из-за одного окна.
    internal static string ShowWizardPrompt(IWin32Window? owner, WizardPrompt prompt)
    {
        try
        {
            using var dialog = new WizardPromptDialog(prompt);
            var result = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
            return dialog.Answer ?? prompt.DefaultAction;
        }
        catch
        {
            return prompt.DefaultAction;
        }
    }

    private const int WizardHeroHeight = 76;

    // Вход в мастер на странице «Создать пакет»: одна большая кнопка над ручными способами.
    private Control BuildWizardHero()
    {
        var hero = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Surface,
            Margin = new Padding(0, 0, 10, 12),
            Padding = new Padding(16, 8, 12, 8)
        };
        hero.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        hero.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 260));
        hero.Controls.Add(new Label
        {
            Text = "Мастер «нажал и забыл» — выбери exe, установщик или папку: линкер сам решит, нужен ли пакет, " +
                   "поставит, соберёт, проверит и отрепетирует чистый ПК.",
            Dock = DockStyle.Fill,
            ForeColor = TextMuted,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        }, 0, 0);
        var go = MainButton("Портировать программу");
        go.Dock = DockStyle.Fill;
        go.Click += (_, _) => OpenPortWizard();
        _tips.SetToolTip(go, "Мастер: распознать → решить → установить → первый запуск → собрать → проверить → репетиция.");
        hero.Controls.Add(go, 1, 0);
        return hero;
    }

    private void OpenPortWizard()
    {
        using var window = new PortWizardWindow();
        window.ShowDialog(this);
        if (window.Report?.PackageFolder is { } package && Directory.Exists(package))
        {
            Append($"Мастер: {window.Report.Summary}");
        }
    }

    private sealed class WizardPromptDialog : Form
    {
        private readonly WizardPrompt _prompt;
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
        private RoundedButton? _defaultButton;
        private int _left;

        public string? Answer { get; private set; }

        public WizardPromptDialog(WizardPrompt prompt)
        {
            _prompt = prompt;
            Text = prompt.Title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowIcon = false;
            TopMost = true;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Surface;
            ForeColor = TextPrimary;
            Font = new Font(UiFonts.Text, 10F);
            AutoScaleMode = AutoScaleMode.Dpi;

            var measured = TextRenderer.MeasureText(prompt.Text, Font, new Size(520, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            var title = new Label
            {
                Text = prompt.Title,
                Font = new Font(UiFonts.Display, 13F),
                ForeColor = TextPrimary,
                AutoSize = true,
                Location = new Point(24, 20)
            };
            var body = new Label
            {
                Text = prompt.Text,
                AutoSize = false,
                Location = new Point(24, 58),
                Size = new Size(Math.Max(420, measured.Width + 4), measured.Height + 6),
                ForeColor = TextMuted,
                UseMnemonic = false
            };
            Controls.Add(title);
            Controls.Add(body);

            var top = body.Bottom + 22;
            var width = Math.Max(body.Right + 24, 150 * prompt.Actions.Count + 48);
            var x = width - 24;
            foreach (var action in prompt.Actions.Reverse())
            {
                var primary = action.Id == prompt.DefaultAction;
                var button = primary ? MainButton(action.Label) : SecondaryButton(action.Label);
                button.Width = Math.Max(120, TextRenderer.MeasureText(action.Label + " (000)", button.Font).Width + 36);
                button.Height = 36;
                x -= button.Width;
                button.Location = new Point(x, top);
                x -= 10;
                button.Tag = action.Label;
                var id = action.Id;
                button.Click += (_, _) => { Answer = id; Close(); };
                Controls.Add(button);
                if (primary)
                {
                    _defaultButton = button;
                    AcceptButton = button;
                    ActiveControl = button;
                }
            }

            ClientSize = new Size(width, top + 36 + 22);
            if (prompt.TimeoutSeconds is { } timeout)
            {
                _left = timeout;
                Tick();
                _timer.Tick += (_, _) => Tick();
                _timer.Start();
            }
        }

        private void Tick()
        {
            if (_defaultButton is null)
            {
                return;
            }

            if (_left <= 0)
            {
                _timer.Stop();
                Answer = _prompt.DefaultAction;
                Close();
                return;
            }

            _defaultButton.Text = $"{_defaultButton.Tag} ({_left})";
            _left--;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Dispose();
            base.OnFormClosed(e);
        }
    }

    private sealed class PortWizardWindow : Form, IWizardHost
    {
        private static readonly WizardStage[] Stages =
        [
            WizardStage.Preflight, WizardStage.Identify, WizardStage.Decide, WizardStage.Install,
            WizardStage.FirstRun, WizardStage.Build, WizardStage.Verify, WizardStage.Drill
        ];

        private readonly TextBox _source = new();
        private readonly TextBox _name = new();
        private readonly CheckBox _silent = new() { Text = "Тихая установка (если установщик умеет)", AutoSize = true };
        private readonly StageStrip _strip = new();
        private readonly RichTextBox _log = new();
        private readonly Label _summary = new();
        private readonly RoundedButton _go = MainButton("Портировать");
        private readonly RoundedButton _resume = SecondaryButton("Продолжить прерванное");
        private readonly RoundedButton _openPackage = SecondaryButton("Открыть пакет");
        private readonly RoundedButton _openShot = SecondaryButton("Снимок окна");
        private CancellationTokenSource? _cts;
        private Thread? _worker;

        public WizardReport? Report { get; private set; }

        public PortWizardWindow()
        {
            Text = "Мастер — портировать программу";
            BackColor = Bg;
            ForeColor = TextPrimary;
            Font = new Font(UiFonts.Text, 9.75F);
            StartPosition = FormStartPosition.CenterParent;
            MinimumSize = new Size(900, 640);
            Size = new Size(1040, 720);
            ShowIcon = false;
            AutoScaleMode = AutoScaleMode.Dpi;

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(20), BackColor = Bg };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));   // заголовок
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 96));   // что портируем
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 92));   // полоса этапов
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // журнал
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));   // итог

            var header = new Label
            {
                Text = "Нажал и забыл: выбери exe, установщик или папку — дальше линкер сам",
                Font = new Font(UiFonts.Display, 14F),
                ForeColor = TextPrimary,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft
            };
            root.Controls.Add(header, 0, 0);

            var input = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 2, BackColor = Bg };
            input.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            input.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            input.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
            input.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
            input.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            StyleBox(_source, "exe программы, установщик, папка или ссылка на установщик");
            StyleBox(_name, "имя (необязательно)");
            var pickFile = SecondaryButton("Файл…");
            pickFile.Click += (_, _) => PickFile();
            var pickFolder = SecondaryButton("Папка…");
            pickFolder.Click += (_, _) => PickFolder();
            _go.Height = 40;
            _go.Dock = DockStyle.Fill;
            _go.Click += (_, _) => Start(null, null);
            input.Controls.Add(_source, 0, 0);
            input.Controls.Add(pickFile, 1, 0);
            input.Controls.Add(pickFolder, 2, 0);
            input.Controls.Add(_name, 3, 0);
            input.Controls.Add(_go, 4, 0);
            input.Controls.Add(_silent, 0, 1);
            _resume.Width = 200;
            _resume.Click += (_, _) => ResumeLast();
            input.Controls.Add(_resume, 3, 1);
            input.SetColumnSpan(_resume, 2);
            root.Controls.Add(input, 0, 1);

            _strip.Dock = DockStyle.Fill;
            root.Controls.Add(_strip, 0, 2);

            _log.Dock = DockStyle.Fill;
            _log.ReadOnly = true;
            _log.BorderStyle = BorderStyle.None;
            _log.BackColor = Surface2;
            _log.ForeColor = TextMuted;
            _log.Font = new Font(UiFonts.Mono, 9F);
            root.Controls.Add(_log, 0, 3);

            var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Bg };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            _summary.Dock = DockStyle.Fill;
            _summary.ForeColor = TextPrimary;
            _summary.Font = new Font(UiFonts.Text, 10.5F, FontStyle.Bold);
            _summary.TextAlign = ContentAlignment.MiddleLeft;
            _summary.Text = "Мастер сам решит, нужен ли пакет, поставит, запустит, соберёт, проверит и отрепетирует чистый ПК.";
            _openPackage.Visible = false;
            _openShot.Visible = false;
            _openPackage.Click += (_, _) => OpenPath(Report?.PackageFolder);
            _openShot.Click += (_, _) => OpenPath(Report?.DrillScreenshotPath);
            footer.Controls.Add(_summary, 0, 0);
            footer.Controls.Add(_openPackage, 1, 0);
            footer.Controls.Add(_openShot, 2, 0);
            root.Controls.Add(footer, 0, 4);

            Controls.Add(root);
            _strip.Reset(Stages);
            _resume.Visible = WizardBackend.FindUnfinished().Count > 0;
        }

        private static void StyleBox(TextBox box, string placeholder)
        {
            box.Dock = DockStyle.Fill;
            box.BackColor = Surface2;
            box.ForeColor = TextPrimary;
            box.BorderStyle = BorderStyle.FixedSingle;
            box.PlaceholderText = placeholder;
            box.Margin = new Padding(0, 8, 8, 0);
        }

        private void PickFile()
        {
            using var dialog = new OpenFileDialog
            {
                Filter = "Программы и установщики|*.exe;*.msi|Все файлы|*.*",
                Title = "Exe программы или её установщик"
            };
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                _source.Text = dialog.FileName;
            }
        }

        private void PickFolder()
        {
            using var dialog = new FolderBrowserDialog { Description = "Папка установленной программы" };
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                _source.Text = dialog.SelectedPath;
            }
        }

        private void ResumeLast()
        {
            var unfinished = WizardBackend.FindUnfinished();
            if (unfinished.Count == 0)
            {
                _resume.Visible = false;
                return;
            }

            var (folder, state) = unfinished[0];
            _source.Text = state.Source;
            _name.Text = state.Name;
            Start(state, folder);
        }

        private void Start(WizardState? resume, string? resumeFolder)
        {
            if (_worker is { IsAlive: true })
            {
                return;
            }

            if (resume is null && string.IsNullOrWhiteSpace(_source.Text))
            {
                _summary.Text = "Сначала выбери, что портировать: exe, установщик или папку.";
                _summary.ForeColor = Warning;
                return;
            }

            var request = new WizardRequest
            {
                Source = resume?.Source ?? _source.Text.Trim().Trim('"'),
                Name = string.IsNullOrWhiteSpace(_name.Text) ? null : _name.Text.Trim(),
                Silent = _silent.Checked,
                InImage = ModeDecider.ParseInImage(LinkerSettings.Load().LaunchersInImage)
            };

            _go.Enabled = false;
            _resume.Visible = false;
            _openPackage.Visible = false;
            _openShot.Visible = false;
            _log.Clear();
            _strip.Reset(Stages);
            _summary.ForeColor = TextPrimary;
            _summary.Text = "Работаю…";
            _cts = new CancellationTokenSource();
            var wizard = new PortWizard(this, new WizardBackend()) { Cancellation = _cts.Token };
            _worker = new Thread(() =>
            {
                var report = wizard.Run(request, resume, resumeFolder);
                BeginInvokeSafe(() => Finished(report));
            })
            {
                IsBackground = true,
                Name = "PortWizard"
            };
            // STA: внутри этапов есть COM (ярлыки) и WinForms-диалоги.
            _worker.SetApartmentState(ApartmentState.STA);
            _worker.Start();
        }

        private void Finished(WizardReport report)
        {
            Report = report;
            _go.Enabled = true;
            _summary.Text = report.Summary;
            _summary.ForeColor = report.Success ? Success : report.Stages.Any(s => s.State == StageState.Failed) ? Danger : Warning;
            _openPackage.Visible = report.PackageFolder is not null && Directory.Exists(report.PackageFolder);
            _openShot.Visible = report.DrillScreenshotPath is not null && File.Exists(report.DrillScreenshotPath);
            foreach (var todo in report.OperatorTodo.Distinct())
            {
                AppendLog("Сделать: " + todo, Warning);
            }
        }

        private static void OpenPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
            {
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true })?.Dispose();
            }
            catch
            {
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_worker is { IsAlive: true })
            {
                var answer = DarkDialog.Show(this,
                    "Мастер ещё работает. Остановить? Сделанное сохранится, продолжить можно кнопкой «Продолжить прерванное».",
                    "Остановить мастер", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }

                // Отмена срабатывает между этапами: перенос посреди robocopy не обрываем.
                _cts?.Cancel();
            }

            base.OnFormClosing(e);
        }

        // ---------- IWizardHost ----------

        void IWizardHost.Report(WizardEvent e) => BeginInvokeSafe(() =>
        {
            if (e.Stage == WizardStage.Done)
            {
                return;
            }

            _strip.Set(e.Stage, e.State, e.Text);
        });

        void IWizardHost.Log(string line) => BeginInvokeSafe(() => AppendLog(line, null));

        string IWizardHost.Ask(WizardPrompt prompt)
        {
            if (IsDisposed)
            {
                return prompt.DefaultAction;
            }

            return (string)Invoke(() => ShowWizardPrompt(this, prompt));
        }

        private void AppendLog(string line, Color? color)
        {
            _log.SelectionStart = _log.TextLength;
            _log.SelectionColor = color ?? (line.Contains("ОШИБКА", StringComparison.OrdinalIgnoreCase) ? Danger : TextMuted);
            _log.AppendText(line + Environment.NewLine);
            _log.ScrollToCaret();
        }

        private void BeginInvokeSafe(Action action)
        {
            try
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(action);
                }
            }
            catch
            {
                // окно закрылось — показывать уже некому
            }
        }
    }

    // Полоса этапов: кружок состояния, название, строка статуса. Идущий этап пульсирует.
    private sealed class StageStrip : Control
    {
        private readonly List<(WizardStage Stage, StageState State, string Text)> _items = [];
        private readonly System.Windows.Forms.Timer _pulse = new() { Interval = 60 };
        private float _phase;

        public StageStrip()
        {
            DoubleBuffered = true;
            BackColor = Bg;
            _pulse.Tick += (_, _) =>
            {
                _phase = (_phase + 0.06f) % 1f;
                if (_items.Any(i => i.State is StageState.Running or StageState.WaitingOperator))
                {
                    Invalidate();
                }
            };
            _pulse.Start();
        }

        public void Reset(IEnumerable<WizardStage> stages)
        {
            _items.Clear();
            _items.AddRange(stages.Select(s => (s, StageState.Pending, "")));
            Invalidate();
        }

        public void Set(WizardStage stage, StageState state, string text)
        {
            var index = _items.FindIndex(i => i.Stage == stage);
            if (index >= 0)
            {
                _items[index] = (stage, state, text);
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (_items.Count == 0)
            {
                return;
            }

            var cell = Width / (float)_items.Count;
            using var titleFont = new Font(UiFonts.Text, 9F, FontStyle.Bold);
            using var textFont = new Font(UiFonts.Text, 8F);
            for (var i = 0; i < _items.Count; i++)
            {
                var (stage, state, text) = _items[i];
                var color = state switch
                {
                    StageState.Done => Success,
                    StageState.Warning => Warning,
                    StageState.Failed => Danger,
                    StageState.Running or StageState.WaitingOperator => Accent,
                    StageState.Skipped => Border,
                    _ => TextDim
                };
                var cx = cell * i + cell / 2;
                const float r = 11;
                if (i > 0)
                {
                    using var line = new Pen(state is StageState.Pending ? Border : color, 2);
                    g.DrawLine(line, cell * (i - 1) + cell / 2 + r + 4, 18, cx - r - 4, 18);
                }

                if (state is StageState.Running or StageState.WaitingOperator)
                {
                    var glow = r + 4 + 6 * _phase;
                    using var halo = new SolidBrush(Color.FromArgb((int)(90 * (1 - _phase)), color));
                    g.FillEllipse(halo, cx - glow, 18 - glow, glow * 2, glow * 2);
                }

                using (var fill = new SolidBrush(state is StageState.Pending or StageState.Skipped ? Surface : color))
                {
                    g.FillEllipse(fill, cx - r, 18 - r, r * 2, r * 2);
                }

                using (var ring = new Pen(color, 1.6f))
                {
                    g.DrawEllipse(ring, cx - r, 18 - r, r * 2, r * 2);
                }

                var glyph = state switch
                {
                    StageState.Done => "✓",
                    StageState.Warning => "!",
                    StageState.Failed => "×",
                    StageState.Skipped => "–",
                    StageState.WaitingOperator => "⏸",
                    _ => (i + 1).ToString()
                };
                TextRenderer.DrawText(g, glyph, textFont, new Rectangle((int)(cx - r), (int)(18 - r), (int)(r * 2), (int)(r * 2)),
                    state is StageState.Pending or StageState.Skipped ? TextMuted : Bg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

                var titleBox = new Rectangle((int)(cell * i), 34, (int)cell, 18);
                TextRenderer.DrawText(g, PortWizard.StageTitle(stage), titleFont, titleBox,
                    state == StageState.Pending ? TextDim : TextPrimary, TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
                var textBox = new Rectangle((int)(cell * i) + 4, 54, (int)cell - 8, Height - 54);
                TextRenderer.DrawText(g, text, textFont, textBox, TextMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _pulse.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
