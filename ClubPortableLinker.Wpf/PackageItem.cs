namespace ClubPortableLinker.Wpf;

using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;

// Состояния плитки. Совпадают с концептом: Готов / Нужна проверка / Сломан / Работаю.
// «Линкер не нужен» появится вместе с вердиктом мастера (решение хранится в пакете).
public enum TileStatus { Ok, Check, Broken, Busy }

public sealed class PackageItem : INotifyPropertyChanged
{
    public PackageItem(string path)
    {
        Path = path;
        Name = System.IO.Path.GetFileName(path.TrimEnd('\\'));
        Mono = MakeMono(Name);
        var hue = HueOf(Name);
        IconBrush = new LinearGradientBrush(
            [new GradientStop(Hsl(hue, .55, .40), 0), new GradientStop(Hsl(hue, .30, .16), .7), new GradientStop(Color.FromRgb(0x14, 0x14, 0x16), 1)],
            new System.Windows.Point(0, 0), new System.Windows.Point(1, 1));
        IconBrush.Freeze();
    }

    public string Path { get; }
    public string Name { get; }
    public string Mono { get; }
    public LinearGradientBrush IconBrush { get; }

    // Из манифеста (читается в фоне, поэтому со значениями по умолчанию до загрузки).
    public string ModeLabel { get => _mode; set { Set(ref _mode, value); Raise(nameof(SubLine)); } }
    public int LinkCount { get => _links; set { Set(ref _links, value); Raise(nameof(Ticks)); } }
    public int GameCount { get => _games; set { Set(ref _games, value); Raise(nameof(SubLine)); } }

    public long SizeBytes { get => _size; set { Set(ref _size, value); Raise(nameof(SizeText)); } }
    public string SizeText => _size < 0 ? "считаю…" : FormatSize(_size);
    public string SubLine => GameCount > 0 ? $"{ModeLabel}, игр: {GameCount}" : ModeLabel;

    public TileStatus Status { get => _status; set { Set(ref _status, value); Raise(nameof(StatusLabel)); Raise(nameof(Ticks)); } }
    // Проверен, но работать на этом ПК пока не может: не подключён, пустой или старая заготовка.
    // Без отдельной подписи такой пакет вечно «ждал проверки», сколько его ни проверяй.
    public string? NotReady { get => _notReady; set { Set(ref _notReady, value); Raise(nameof(StatusLabel)); } }

    public string StatusLabel => Status switch
    {
        TileStatus.Ok => "Готов",
        TileStatus.Broken => "Сломан",
        TileStatus.Busy => "Проверяю…",
        _ when NotReady is not null => NotReady,
        _ => "Нужна проверка"
    };

    // Пояснение под статусом в карточке: что случилось и что делать.
    public string Explain { get => _explain; set => Set(ref _explain, value); }
    public string CheckedText { get => _checked; set => Set(ref _checked, value); }
    public PackageVerificationReport? LastReport { get; set; }

    // Какую отметку проверки показывает плитка: по ней видно, что пакет перепроверили снаружи.
    public string MarkUtc { get; set; } = "";

    // Риски на плитке: по одной на ссылку (до 6), у сломанного пакета часть «пунктиром».
    public IReadOnlyList<bool> Ticks
    {
        get
        {
            var n = Math.Clamp(LinkCount, 1, 6);
            var bad = Status == TileStatus.Broken ? Math.Max(1, Math.Min(n - 1, LastReport?.ErrorCount ?? 1)) : 0;
            return Enumerable.Range(0, n).Select(i => i >= bad).ToList();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private string _mode = "читаю описание…", _explain = "", _checked = "не проверялся";
    private string? _notReady;
    private int _links, _games;
    private long _size = -1;
    private TileStatus _status = TileStatus.Check;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Raise(name!);
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    internal static string FormatSize(long bytes) => bytes switch
    {
        <= 0 => "—",
        < 1024L * 1024 => $"{bytes / 1024.0:0} КБ",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0} МБ",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.#} ГБ"
    };

    private static string MakeMono(string name)
    {
        var words = name.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2) return (char.ToUpperInvariant(words[0][0]).ToString() + char.ToUpperInvariant(words[1][0])).Trim();
        return name.Length >= 2 ? char.ToUpperInvariant(name[0]) + name[1..2].ToLowerInvariant() : name.ToUpperInvariant();
    }

    // Оттенок иконки — от имени, стабильно между запусками. Только закатные тона.
    internal static double HueOf(string s)
    {
        var h = 0;
        foreach (var c in s) h = (h * 31 + c) % 360;
        double[] hues = [18, 350, 330, 280, 260, 30, 8, 300];
        return hues[h % hues.Length];
    }

    internal static Color Hsl(double h, double s, double l)
    {
        var c = (1 - Math.Abs(2 * l - 1)) * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = l - c / 2;
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0d), < 120 => (x, c, 0d), < 180 => (0d, c, x),
            < 240 => (0d, x, c), < 300 => (x, 0d, c), _ => (c, 0d, x)
        };
        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }
}
