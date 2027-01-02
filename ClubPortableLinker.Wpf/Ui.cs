namespace ClubPortableLinker.Wpf;

using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Shapes = System.Windows.Shapes;

// Одна тяжёлая операция на всё окно: сборка, применение, откат, ZIP и мастер не должны
// идти одновременно — два robocopy по одним путям или откат посреди переноса ломают данные.
public static class OperationGate
{
    private static string? _what;
    private static IDisposable? _hold;

    public static bool Busy => _what is not null;

    public static string? What => _what ?? (MachineGate.WatchRunning ? "фоновый обход пакетов" : null);

    // Отмена идущей операции. null — прервать её безопасно нельзя.
    public static Action? Cancel { get; private set; }

    // Чем кончится отмена: этой фразой окно предупреждает перед закрытием.
    public static string CancelNote { get; private set; } = "";

    // Что делается прямо сейчас («5 из 22: Epic»). null — окно показывает последнюю строку журнала.
    public static string? Step { get; private set; }

    private const string PutsBack = "Линкер остановит её, вернёт снятые ссылки и реестр на место и закроется сам.";

    // Меняется только в UI-потоке.
    public static event Action? Changed;

    public static event Action? Stepped;

    // Зовут из UI-потока.
    public static void Report(string step)
    {
        if (_what is null) return;
        Step = step;
        Stepped?.Invoke();
    }

    public static bool TryEnter(string what, Action? cancel = null, string? cancelNote = null)
    {
        if (_what is not null || MachineGate.WatchRunning) return false;
        _hold = MachineGate.HoldWork();   // фоновый обход увидит отметку и подождёт следующего часа
        _what = what;
        Cancel = cancel;
        CancelNote = cancelNote ?? PutsBack;
        Step = null;
        Changed?.Invoke();
        return true;
    }

    public static void Leave()
    {
        _what = null;
        Cancel = null;
        Step = null;
        _hold?.Dispose();
        _hold = null;
        Changed?.Invoke();
    }
}

// Общая разметка разделов «Создать пакет» и «Применить / Проверить».
internal static class Ui
{
    public static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);

    public static Brush Brush(string key) => Res<Brush>(key);

    public static Button Btn(string text, string style = "Ghost", string? tip = null, Thickness? margin = null)
    {
        var button = new Button
        {
            Content = text,
            Style = Res<Style>(style),
            Margin = margin ?? new Thickness(0, 0, 8, 8),
            Padding = style == "Primary" ? new Thickness(20, 11, 20, 11) : new Thickness(14, 9, 14, 9)
        };
        if (tip is not null) button.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(button, text);
        return button;
    }

    // Поле ввода в стиле поиска библиотеки: рамка и подсказка, пока пусто.
    public static Border Field(TextBox box, string hint, string automationName, Thickness? margin = null) =>
        Field(box, hint, automationName, out _, margin);

    public static Border Field(TextBox box, string hint, string automationName, out TextBlock hintText, Thickness? margin = null)
    {
        hintText = new TextBlock
        {
            Text = hint, Foreground = Brush("Ash"), VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false, TextTrimming = TextTrimming.CharacterEllipsis
        };
        var shown = hintText;
        box.TextChanged += (_, _) => shown.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(box, automationName);
        // Подпись над полем совпадает с именем — по AutomationId поле находится однозначно.
        System.Windows.Automation.AutomationProperties.SetAutomationId(box, "field:" + automationName);
        return new Border
        {
            Background = Brush("Surface2"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 0, 12, 0), Height = 42,
            Margin = margin ?? new Thickness(0),
            Child = new Grid { Children = { hintText, box } }
        };
    }

    // Подпись над полем + строка «поле · кнопки».
    public static FrameworkElement LabeledRow(string label, FrameworkElement field, params Button[] buttons)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        stack.Children.Add(new TextBlock { Text = label, Foreground = Brush("Muted"), FontSize = 12.5, Margin = new Thickness(2, 0, 0, 6) });
        var row = new DockPanel();
        for (var i = buttons.Length - 1; i >= 0; i--)
        {
            buttons[i].Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(buttons[i], Dock.Right);
            row.Children.Add(buttons[i]);
        }

        row.Children.Add(field);
        stack.Children.Add(row);
        return stack;
    }

    public static Border Card(UIElement child, Thickness? margin = null) => new()
    {
        Background = Brush("Panel"), BorderBrush = Brush("LineSoft"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(14), Padding = new Thickness(20, 16, 20, 16),
        Margin = margin ?? new Thickness(0, 0, 0, 14), Child = child
    };

    public static TextBlock Caption(string text, string? sub = null)
    {
        var block = new TextBlock { FontSize = 15.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12), TextWrapping = TextWrapping.Wrap };
        block.Inlines.Add(new System.Windows.Documents.Run(text));
        if (sub is not null)
        {
            block.Inlines.Add(new System.Windows.Documents.Run("   " + sub) { Foreground = Brush("Ash"), FontWeight = FontWeights.Normal, FontSize = 12.5 });
        }

        return block;
    }

    // Переключатель «одно из нескольких» (способ сборки, пакет, фильтр): выбранный светлее, но
    // не белый — белая кнопка в разделе одна, главное действие.
    public static void PaintSegment(Button button, bool on)
    {
        button.Background = on ? new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E)) : Brushes.Transparent;
        button.BorderBrush = on ? new SolidColorBrush(Color.FromRgb(0x6A, 0x6A, 0x72)) : Brush("Line");
        button.Foreground = on ? Brushes.White : Brush("Soft");
    }

    public static WrapPanel Buttons(params Button[] buttons)
    {
        var wrap = new WrapPanel();
        foreach (var b in buttons) wrap.Children.Add(b);
        return wrap;
    }

    // Вопрос «да/нет» в тёмном окне мастера. Кнопка по умолчанию — безопасная (обычно «Нет»).
    public static bool Confirm(DependencyObject owner, string title, string text, string yes = "Да", string no = "Отмена", bool defaultYes = false)
    {
        var prompt = new WizardPrompt("confirm", PromptKind.ConfirmVerdict, title, text,
            [new PromptAction("yes", yes, defaultYes), new PromptAction("no", no, !defaultYes)]);
        // Крестик и Esc — всегда «нет», даже если по умолчанию предлагается «да».
        return PromptWindow.Ask(Window.GetWindow(owner), prompt, cancel: "no") == "yes";
    }

    // Пакет часто отдают другому человеку, а вместе с ним уехал бы и вход в аккаунт. null — не паковать.
    public static async Task<bool?> AskZipWithoutLogin(DependencyObject owner, string packageRoot)
    {
        var login = await Task.Run(() => PackageLogin.Find(packageRoot));
        if (!login.Any) return false;
        var answer = PromptWindow.Ask(Window.GetWindow(owner), new WizardPrompt("zip-login", PromptKind.ConfirmVerdict, "В пакете твой вход в аккаунт",
            $"{login.Describe()}\n\nКто получит такой ZIP, тот может зайти под тобой. «Без входа» оставит эти места дома вместе с настройками, которые лежат там же. Вход, спрятанный в другом месте, линкер мог не узнать.",
            [new PromptAction("without", "Без входа", true), new PromptAction("with", "Со входом"), new PromptAction("no", "Отмена")]), cancel: "no");
        return answer switch { "without" => true, "with" => false, _ => null };
    }

    public static void Tell(DependencyObject owner, string title, string text) =>
        PromptWindow.Ask(Window.GetWindow(owner), new WizardPrompt("info", PromptKind.ConfirmVerdict, title, text, [new PromptAction("ok", "Понятно", true)]), cancel: "ok");

    // Копирование с ответом прямо на кнопке: молчащая кнопка выглядит сломанной, а буфер бывает занят.
    public static async void Copy(Button button, string text)
    {
        var was = button.Content;
        try
        {
            Clipboard.SetDataObject(text, true);
            button.Content = "Скопировано";
        }
        catch
        {
            button.Content = "Буфер занят, повтори";
        }

        button.IsEnabled = false;
        await Task.Delay(1500);
        button.Content = was;
        button.IsEnabled = true;
    }

    public static void Open(string? path, Action<string> log)
    {
        var target = PackageOps.NearestExisting(path);
        if (target is null)
        {
            log("Папки ещё нет и открыть нечего: " + path);
            return;
        }

        try { PackageOps.Reveal(target); }
        catch (Exception ex) { log($"✖ Не открылась папка {target}: {ex.Message}"); }
    }

    public static string? PickFolder(DependencyObject owner, string title, string? start)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title };
        if (PackageOps.NearestExisting(start) is { } initial) dialog.InitialDirectory = initial;
        return dialog.ShowDialog(Window.GetWindow(owner)) == true ? dialog.FolderName : null;
    }
}

// Журнал раздела: моноширинные строки, ошибки — розовым, успех — зелёным. Строки приходят из
// фонового потока — Append сам маршалит в UI.
internal sealed class LogPane : Border
{
    private readonly ObservableCollection<(string Text, Brush Brush)> _lines = [];
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly StackPanel _stack = new();
    private readonly TextBlock _placeholder = new() { Text = "Здесь появится журнал операции.", FontSize = 12.5 };

    public event Action<string>? Logged;

    public LogPane()
    {
        Background = Ui.Brush("Panel");
        BorderBrush = Ui.Brush("LineSoft");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(14);
        Padding = new Thickness(16, 12, 16, 12);
        // Своя прокрутка: раздел сам в ScrollViewer, и без потолка журнал рос бы вниз
        // бесконечно, а свежие строки уезжали за край окна.
        MinHeight = 160;
        MaxHeight = 380;
        _stack.Children.Add(_placeholder);
        _scroll.Content = _stack;
        Child = _scroll;
        _placeholder.Foreground = Ui.Brush("Ash");
    }



    // Из любого потока.
    public void Append(string line)
    {
        if (Dispatcher.CheckAccess()) Add(line);
        else
        {
            try { if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => Add(line)); }
            catch { /* окно закрылось */ }
        }
    }

    private void Add(string line)
    {
        _stack.Children.Remove(_placeholder);
        var brush = line.Contains("ОШИБКА", StringComparison.OrdinalIgnoreCase) || line.StartsWith('✖') || line.StartsWith("ERR")
            ? Ui.Brush("Rose")
            : line.StartsWith('✔') ? Ui.Brush("Green")
            : line.StartsWith('⚠') || line.StartsWith("Внимание") || line.StartsWith("WARNING") ? Ui.Brush("Amber")
            : Ui.Brush("Soft");
        // Длинный перенос (robocopy) не должен съесть память окна.
        if (_stack.Children.Count > 4000) _stack.Children.RemoveRange(0, 500);
        _stack.Children.Add(new TextBlock
        {
            Text = $"[{DateTime.Now:HH:mm:ss}] {PlainText.Of(line)}", Foreground = brush, FontFamily = Ui.Res<FontFamily>("Mono"),
            FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1)
        });
        _scroll.ScrollToEnd();
        Logged?.Invoke(line);
    }

}

// Полоса занятости: бегущий отрезок, пока объём неизвестен, и заполнение, когда движок
// сообщает байты/файлы.
internal sealed class BusyBar : Grid
{
    private readonly Border _fill = new() { HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3), Width = 0 };
    private readonly Shapes.Rectangle _runner = new() { Width = 140, RadiusX = 3, RadiusY = 3, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _text = new() { FontSize = 12.5, Margin = new Thickness(0, 8, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TranslateTransform _shift = new();
    private double? _fraction;

    public BusyBar()
    {
        Visibility = Visibility.Collapsed;
        Margin = new Thickness(0, 0, 0, 12);
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var track = new Border { Background = Ui.Brush("Surface2"), CornerRadius = new CornerRadius(3), ClipToBounds = true };
        _fill.Background = Ui.Brush("SunsetH");
        _runner.Fill = Ui.Brush("SunsetH");
        _runner.RenderTransform = _shift;
        track.Child = new Grid { Children = { _fill, _runner } };
        Children.Add(track);
        SetRow(_text, 1);
        _text.Foreground = Ui.Brush("Soft");
        Children.Add(_text);
        SizeChanged += (_, _) => Layout();
    }

    public void Start(string text)
    {
        _fraction = null;
        _text.Text = text;
        Visibility = Visibility.Visible;
        Layout();
    }

    public void Progress(double fraction, string? text = null)
    {
        _fraction = Math.Clamp(fraction, 0, 1);
        if (text is not null) _text.Text = text;
        Layout();
    }

    public void Stop()
    {
        Visibility = Visibility.Collapsed;
        _shift.BeginAnimation(TranslateTransform.XProperty, null);
    }

    private void Layout()
    {
        var width = Math.Max(ActualWidth, 1);
        if (_fraction is { } f)
        {
            _runner.Visibility = Visibility.Collapsed;
            _shift.BeginAnimation(TranslateTransform.XProperty, null);
            _fill.Width = width * f;
            return;
        }

        _fill.Width = 0;
        _runner.Visibility = Visibility.Visible;
        _shift.BeginAnimation(TranslateTransform.XProperty, Motion.Ambient(new DoubleAnimation(-140, width, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = RepeatBehavior.Forever }));
    }
}
