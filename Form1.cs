using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Security.Principal;

namespace ClubPortableLinker;

public partial class Form1 : Form
{
    // Палитра «Клубный оранж 2.0» (Claude Design, 2026-12-11, доска «Палитры для C#»).
    // Эволюция прежней графитово-оранжевой темы: база нейтральнее и плотнее, карточки
    // плоские (без градиентов), поля ввода ТЕМНЕЕ карточки — как в макете, акцент чище
    // (#FF783A), текст на нём тёмный. Все пары текст/фон в макете проверены на 4.5:1.
    private static readonly Color Bg = Color.FromArgb(18, 19, 22);            // #121316 фон окна
    private static readonly Color BgTop = Color.FromArgb(18, 19, 22);
    private static readonly Color BgBottom = Color.FromArgb(18, 19, 22);
    private static readonly Color HeaderBg = Color.FromArgb(24, 25, 29);      // #18191d шапка, сайдбар, подвал
    private static readonly Color HeaderTop = HeaderBg;
    private static readonly Color HeaderBottom = HeaderBg;
    private static readonly Color Surface = Color.FromArgb(30, 32, 36);       // #1e2024 карточки
    private static readonly Color SurfaceTop = Surface;
    private static readonly Color SurfaceBottom = Surface;
    private static readonly Color Surface2 = Color.FromArgb(22, 23, 27);      // #16171b поля, вторичные кнопки
    private static readonly Color Border = Color.FromArgb(52, 55, 63);        // #34373f
    private static readonly Color TextPrimary = Color.FromArgb(240, 241, 244);// #f0f1f4
    private static readonly Color TextMuted = Color.FromArgb(162, 166, 176);  // #a2a6b0
    private static readonly Color Accent = Color.FromArgb(255, 120, 58);      // #ff783a
    private static readonly Color Accent2 = Color.FromArgb(255, 150, 98);     // #ff9662 hover акцента
    private static readonly Color Success = Color.FromArgb(74, 200, 150);     // #4ac896
    private static readonly Color Warning = Color.FromArgb(238, 178, 70);     // #eeb246

    // Новое из макета: приглушённый текст второго уровня и подписи-подсказки. Раньше для них
    // брали TextMuted, из-за чего подпись и значение сливались в одну серую массу.
    private static readonly Color TextDim = Color.FromArgb(138, 142, 152);    // #8a8e98
    private static readonly Color TextFaint = Color.FromArgb(112, 116, 126);  // #70747e
    private static readonly Color Info = Color.FromArgb(255, 170, 92);        // #ffaa5c «к сведению»
    // «soft»-подложки макета (rgba 0.14 поверх карточки) — смешаны заранее: альфы у
    // контролов WinForms нет.
    private static readonly Color AccentSoft = DesignKit.Blend(Color.FromArgb(255, 120, 58), Color.FromArgb(24, 25, 29), 0.14);
    private static readonly Color OnAccent = Color.FromArgb(28, 15, 7);       // #1c0f07 текст на оранжевом

    // Ниже — цвета, которые раньше были рассыпаны по коду сырыми Color.FromArgb (одно и то же
    // значение в 2-3 местах). Из-за этого смена темы требовала правок в десятке точек, а часть
    // мест неизбежно забывалась и оставалась от старой темы. Теперь любой редизайн — правка
    // только этого блока.
    private static readonly Color Danger = Color.FromArgb(255, 128, 140);   // #ff808c
    private static readonly Color LogBg = Color.FromArgb(14, 15, 17);       // #0e0f11 глубже фона окна
    private static readonly Color LogFg = Color.FromArgb(226, 228, 233);    // #e2e4e9
    // Выбранная строка таблицы: тёплая подложка в тон акценту. Нейтральный серый на тёмном
    // фоне не читался — оператор не видел, что именно выбрал.
    private static readonly Color RowSelected = Color.FromArgb(52, 34, 27);   // #34221b — accsoft поверх фона

    // Чётные строки чуть светлее фона: в таблице на полтора десятка пакетов взгляд иначе
    // соскальзывает со строки на соседнюю, и оператор открывает не тот пакет. Разница
    // намеренно маленькая — полосы не должны спорить с выделением и цветом состояния.
    private static readonly Color RowAlternate = Color.FromArgb(21, 22, 26);  // #15161a

    // Строка под курсором. Таблицы кликают мышью, и без отклика непонятно, по какой строке
    // ты сейчас попадёшь — особенно когда строки длинные, а взгляд в колонке «СОСТОЯНИЕ».
    private static readonly Color RowHover = Color.FromArgb(38, 40, 45);      // #26282d hover макета
    private readonly Dictionary<ListView, int> _hoverRows = [];
    private string? _lastPlatformSummary;

    /// <summary>Фон строки таблицы: выделение · курсор · чередование · обычный фон.</summary>
    private Color RowBackColor(ListView list, bool selected, int index)
    {
        if (selected)
        {
            return RowSelected;
        }

        return _hoverRows.TryGetValue(list, out var hover) && hover == index
            ? RowHover
            : index % 2 == 1 ? RowAlternate : Bg;
    }

    /// <summary>Подсвечивать строку под курсором. Перерисовываем только две строки, не таблицу.</summary>
    private void WireRowHover(ListView list)
    {
        _hoverRows[list] = -1;

        list.MouseMove += (_, e) =>
        {
            var item = list.GetItemAt(e.X, e.Y);
            var index = item?.Index ?? -1;
            if (!_hoverRows.TryGetValue(list, out var previous) || previous == index)
            {
                return;
            }

            _hoverRows[list] = index;
            InvalidateRow(list, previous);
            InvalidateRow(list, index);
        };

        list.MouseLeave += (_, _) =>
        {
            if (_hoverRows.TryGetValue(list, out var previous) && previous >= 0)
            {
                _hoverRows[list] = -1;
                InvalidateRow(list, previous);
            }
        };
    }

    private static void InvalidateRow(ListView list, int index)
    {
        if (index >= 0 && index < list.Items.Count)
        {
            list.Invalidate(list.Items[index].Bounds);
        }
    }

    // Подложка сайдбара: темнее плиток меню (#25252d) на всей высоте, иначе между плитками
    // видна светлая полоса.
    private static readonly Color SidebarTop = HeaderBg;
    private static readonly Color SidebarBottom = HeaderBg;

    // Выключенная кнопка: чуть СВЕТЛЕЕ карточки (#25252d), а не темнее её. Тёмная заливка
    // читалась как дыра в карточке — особенно рядом, когда неактивны сразу несколько кнопок.
    private static readonly Color DisabledFill = Color.FromArgb(27, 28, 32);  // #1b1c20 ≈ card2 с прозрачностью .42
    private static readonly Color DisabledEdge = Color.FromArgb(42, 44, 51);  // #2a2c33

    private static readonly Color CardGradTop = Surface;
    private static readonly Color CardGradBottom = Surface;
    // Кнопки с ПРЕДУСЛОВИЕМ: пока условие не выполнено, кнопка выключена.
    //
    // Раньше все 49 кнопок окна были активны всегда, а нажатие на ту, что не может
    // сработать, отвечало технической ошибкой в журнале на другом краю экрана. Условие
    // живёт рядом с кнопкой, одним списком на всё окно — иначе следующая вкладка снова
    // обзаведётся собственным механизмом и своей же дырой.
    private readonly List<(RoundedButton Button, Func<bool> CanRun)> _gated = [];
    private Control? _packageHint;

    private RoundedButton Gate(RoundedButton button, Func<bool> canRun)
    {
        _gated.Add((button, canRun));
        return button;
    }

    // Предусловия, общие для нескольких вкладок.
    private bool PackageOpen => _config is not null && !string.IsNullOrWhiteSpace(_packageFolder.Text);

    private bool CatalogRowSelected => _packageCatalog.SelectedItems.Count > 0;
    private static readonly Color DisabledText = Color.FromArgb(96, 100, 110); // #60646e текст выключенной кнопки
    private static readonly Color ControlBg = HeaderBg;                     // пункт меню в покое — фон сайдбара
    private static readonly Color ControlHover = Color.FromArgb(38, 40, 45); // #26282d

    private readonly TextBox _appName = new();
    private readonly TextBox _portableRoot = new();
    private readonly TextBox _installerPath = new();
    private readonly TextBox _mainFolder = new();
    private readonly TextBox _packageFolder = new();
    private readonly TextBox _gameName = new();
    private readonly TextBox _gameFolder = new();
    private readonly DarkComboBox _builds = new();
    // Каталог пакетов таблицей (макет v3): «Пакет · Путь · Размер · Проверен · Состояние».
    private readonly ListView _packageCatalog = new DarkListView();
    private Control? _catalogEmpty;
    // Размеры считаются в фоне и кэшируются на сессию: пересчитывать 400 ГБ при каждом
    // применении фильтра нельзя.
    private readonly Dictionary<string, long> _catalogSizes = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _catalogSizeScan;
    // Таблица вместо ListBox (макет v3): колонки «Лаунчер | Путь на этом ПК | Состояние»
    // с цветным маркером. Моноширинная строка «✓  Steam  —  C:\...» читалась плохо: имя,
    // путь и состояние сливались, а длинные пути уезжали за горизонтальный скролл.
    private readonly ListView _platformList = new DarkListView();
    private List<LauncherStatus> _platformsBound = new();
    // Вердикт режима по каждому лаунчеру (ключ — Name), считается вместе со сканом платформ.
    private Dictionary<string, LauncherVerdict> _platformVerdicts = new(StringComparer.OrdinalIgnoreCase);
    private Button? _inImageBtnRef;
    private bool _inImageAsked;
    private readonly LinkerSettings _settings = LinkerSettings.Load();
    private Label? _statusLabel;
    // Таблица игр пакета (макет v3): «Вкл · Игра · Папка · Reg-файл».
    private readonly ListView _games = new DarkListView();
    private Control? _gamesEmpty;
    // Итоги последнего «Найти игры платформы»: имя игры → увидит ли её клиент.
    private readonly Dictionary<string, (bool Ok, string Text)> _gameVerdicts = new(StringComparer.OrdinalIgnoreCase);
    // Карточка «Результат проверки» на вкладке ②: вердикт и пять метрик.
    private readonly Label[] _verifyValues = new Label[5];
    private readonly Control?[] _verifyDots = new Control[5];
    private Label? _verifyBadge;
    private Label? _verifySubtitle;
    private Label? _verifyReadyText;
    private DesignKit.IconTile? _verifyTile;
    private DesignKit.StateCard? _verifyReady;
    private Label? _verifyDetails;
    private List<GameModule> _gamesBound = new();
    // RichTextBox: журнал подсвечивает строки по смыслу (ошибки/успех/предупреждения) —
    // в простом TextBox это невозможно.
    private readonly RichTextBox _log = new();
    private readonly string _logFile = BuildLogFilePath();
    // Живые пилюли шапки: статус игрового диска (его физически переключают!) и
    // индикатор «операция выполняется».
    private PillChip? _diskPill;
    private PillChip? _busyPill;
    private System.Windows.Forms.Timer? _diskTimer;
    private string _baseTitle = "";
    // Каталог пакетов: полный список (для строки-фильтра).
    private readonly List<string> _catalogAll = [];
    private readonly TextBox _catalogFilter = new();
    private readonly List<Button> _navButtons = [];
    private TabControl? _tabs;
    private string _lastAppNameForDestination = "Epic";
    private bool _updatingDestination;
    private PortableConfig? _config;
    private InstallSnapshot? _snapshot;

    // Снимок сделан без установщика («я поставлю сам»). В этом режиме имя пакета не должно
    // отбрасывать находки: оператор ставил программу сам и знает, что появилось.
    private bool _snapshotWithoutInstaller;
    private RegistryKeySnapshot? _regSnapshot;
    private bool _busy;

    // Счётчики для карточки «Состояние» в сайдбаре (как в макете v2).
    private int _platformsKnown;
    private int _platformsFoundHere;

    // Журнал: накопитель строк + фильтр «Всё / Ошибки / Успех» (макет v3). Строки храним
    // отдельно от RichTextBox — там хвост обрезается по лимиту и классификация теряется.
    private readonly List<string> _logLines = [];
    private LogKind _logFilter = LogKind.Any;
    private int _logErrors;
    private int _logSuccess;
    // Свёрнутый журнал (макет v3): панель уходит в полоску 40px, место достаётся работе.
    private TableLayoutPanel? _workspace;
    private Control? _logPanel;
    private Control? _logStrip;
    private Label? _stripBadge;
    private RoundedButton? _filterAll;
    private RoundedButton? _filterErrors;
    private RoundedButton? _filterSuccess;

    // Фильтр по списку лаунчеров (макет v3): 18 платформ, нужную искать глазами долго.
    private readonly TextBox _platformFilter = new();

    // Карточка выполнения (макет v3): цифры прогресса переноса.
    private Label? _zipStatsLabel;
    private Label? _zipEtaLabel;
    private ProgressBar? _zipBar;
    private DateTime _progressStartedUtc;

    // Единственное окно полного журнала (см. OpenFullLog): раньше плодились и не диспозились.
    private Form? _fullLogWindow;
    private RichTextBox? _fullLogBox;
    private bool _loadingPackage;
    private Panel? _zipOverlay;
    private Label? _zipBarLabel;
    private readonly ToolTip _tips = new() { AutoPopDelay = 12000, InitialDelay = 350, ReshowDelay = 120 };

    public Form1()
    {
        InitializeComponent();
        DoubleBuffered = true;
        BuildUi();

        // Поля по умолчанию пустые — без примеров-заглушек. Подсказки — в PlaceholderText.
        _appName.Text = "";
        _portableRoot.Text = "";
        _packageFolder.Text = "";
        _gameName.Text = "";
        _lastAppNameForDestination = "";

        _appName.PlaceholderText = "напр. Steam";
        _portableRoot.PlaceholderText = @"D:\Programs\Steam";
        _packageFolder.PlaceholderText = @"D:\Programs\Ubisoft";
        _gameName.PlaceholderText = "напр. Rayman Origins";
        _gameFolder.PlaceholderText = @"D:\OnlineGames\<игра>";
        // Два ГЛАВНЫХ поля первого экрана оставались без подсказок, хотя все остальные их имели:
        // оператор видел два одинаковых пустых поля в «Способ А» и «Способ В» и не понимал, что
        // в одно кладут .exe установщика, а в другое — папку уже установленной программы.
        _installerPath.PlaceholderText = @"D:\Distr\Setup.exe";
        _mainFolder.PlaceholderText = @"C:\Program Files\Steam";
        // Имя игры авто-подставляется из имени папки установки — и идёт в токены reg-поиска.
        _gameFolder.TextChanged += (_, _) =>
        {
            var leaf = Path.GetFileName(_gameFolder.Text.Trim().TrimEnd('\\', '/'));
            if (!string.IsNullOrWhiteSpace(leaf))
            {
                _gameName.Text = leaf;
            }
        };
        _appName.TextChanged += (_, _) => UpdatePortableDestinationName();
        _builds.SelectedIndexChanged += (_, _) =>
        {
            // Отметки игр живут в таблице и попадают в манифест только по кнопке «Сохранить».
            // Переключение сборки перерисовывает таблицу — молча теряя проставленные галочки.
            // Автосохранять нельзя (это запись манифеста и пересборка Run.bat), но и молчать
            // неправильно: оператор был уверен, что отметил игры.
            if (!_loadingPackage && HasUnsavedGameChanges())
            {
                Warn("Отметки игр не были сохранены и сброшены при переключении сборки. Отмечайте игры и нажимайте «Сохранить» до смены сборки.");
            }

            RefreshGamesList();
        };
        // Ручная смена пути пакета сбрасывает загруженный конфиг — иначе кнопки
        // «Пакета» работали бы по СТАРОМУ пакету (stale _config). Сама загрузка
        // (LoadPackage) ставит текст под guard'ом и не сбрасывает.
        _packageFolder.TextChanged += (_, _) =>
        {
            if (!_loadingPackage) { _config = null; }

            UpdateActionStates();
        };

        // Поля, от которых зависит доступность кнопок на вкладке ①.
        _installerPath.TextChanged += (_, _) => UpdateActionStates();
        _mainFolder.TextChanged += (_, _) => UpdateActionStates();
    }

    // Тёмная рамка заголовка окна (вместо светлой системной) — под общую тему.
    private static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            var useDark = 1;
            // DWMWA_USE_IMMERSIVE_DARK_MODE = 20 (Win10 2004+); 19 — ранние сборки.
            if (DwmSetWindowAttribute(Handle, 20, ref useDark, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(Handle, 19, ref useDark, sizeof(int));
            }

            // Win11 (макет 2.0): заголовок окна того же цвета, что шапка, рамка — цвета линий,
            // углы скруглены. Окно читается одним цельным блоком, без светло-серой полосы
            // системного заголовка над тёмной шапкой. На Win10 вызовы просто не срабатывают.
            var caption = ToColorRef(HeaderBg);
            DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int));   // DWMWA_CAPTION_COLOR
            var edge = ToColorRef(Border);
            DwmSetWindowAttribute(Handle, 34, ref edge, sizeof(int));      // DWMWA_BORDER_COLOR
            var round = 2;                                                 // DWMWCP_ROUND
            DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));     // DWMWA_WINDOW_CORNER_PREFERENCE
        }
        catch
        {
            // DWM недоступен (старая ОС) — не критично.
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void BuildUi()
    {
        Font = new Font("Segoe UI", 10F);
        Padding = Padding.Empty;
        AutoScroll = false;
        BackColor = Bg;
        StartPosition = FormStartPosition.CenterScreen;
        RestoreWindowGeometry();
        try
        {
            Icon = CreateAppIcon();
        }
        catch
        {
            // Иконка не должна блокировать запуск рабочего инструмента.
        }

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = Padding.Empty,
            BackColor = Bg
        };
        // 86px: на 78 подзаголовок («Portable-пакеты, junction…») срезался по
        // нижней кромке шапки. Теперь обе строки + квадрат-лого помещаются с запасом.
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));    // аварийные баннеры (высоту считает UpdateBannerRow)
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));

        var workspace = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Bg
        };
        // Сайдбар — фикс (кнопки навигации фикс-ширины), а центр и журнал РЕЗИНОВЫЕ
        // (Percent): на любом мониторе/DPI пропорция держится, а не фиксированные
        // пиксели журнала съедают рабочий центр. Раньше центр ужимался до ~590px и
        // кнопки/карточки резались.
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 252));
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 74));
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 26));

        _tabs = BuildTabs();
        _workspace = workspace;
        workspace.Controls.Add(BuildSidebar(), 0, 0);
        workspace.Controls.Add(BuildTabHost(_tabs), 1, 0);

        // Журнал и его свёрнутая полоска живут в одной ячейке: переключаем видимость
        // и ширину колонки, а не пересобираем раскладку.
        var logHost = new Panel { Dock = DockStyle.Fill, BackColor = Bg };
        _logPanel = BuildLogPanel();
        _logStrip = BuildLogStrip();
        logHost.Controls.Add(_logPanel);
        logHost.Controls.Add(_logStrip);
        _logStrip.Visible = false;
        workspace.Controls.Add(logHost, 2, 0);

        root.Controls.Add(BuildHeader(), 0, 0);
        root.Controls.Add(BuildBanners(root), 0, 1);
        root.Controls.Add(workspace, 0, 2);
        root.Controls.Add(BuildFooter(), 0, 3);

        Controls.Add(root);
        // Журнал-шторка: по умолчанию свёрнут (макет 2.0), последняя строка — в подвале.
        // Самотест держит его открытым: по нему сверяется палитра.
        ToggleJournal(_settings.JournalOpen || UiSelfTest.Running, remember: false);
        UpdateDiskPill();
        WireDropTarget(this);
        WireDropTarget(root);
        SelectTab(0);
    }

    // Размер/позиция окна между запусками: админ настраивает окно под свой монитор
    // один раз. Восстанавливаем только если окно попадает на видимый экран.
    private void RestoreWindowGeometry()
    {
        if (_settings.WindowWidth < 400 || _settings.WindowHeight < 300)
        {
            return;
        }

        var bounds = new Rectangle(_settings.WindowX, _settings.WindowY, _settings.WindowWidth, _settings.WindowHeight);
        var visible = Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds));
        if (!visible)
        {
            return; // монитор отключили — не открываемся за пределами экрана
        }

        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        if (_settings.WindowMaximized)
        {
            WindowState = FormWindowState.Maximized;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Операция идёт в фоновом потоке пула: закрытие окна завершает процесс и УБИВАЕТ её
        // на середине. Самое опасное место — перенос данных (robocopy /MOVE): на старом пути
        // папка уже пуста, junction ещё не создан → лаунчер сломан, в журнале ни строки.
        // Поэтому пока идёт работа — закрыться не даём (кроме выключения Windows, где
        // отменять бесполезно и вредно).
        if (_busy && e.CloseReason is not (CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing))
        {
            e.Cancel = true;
            Append("Дождитесь окончания операции — закрывать окно сейчас нельзя (данные переносятся).");
            try
            {
                DarkDialog.Show(
                    this,
                    "Операция ещё выполняется (может идти перенос данных).\n\n" +
                    "Закрытие окна прервёт её на середине: данные могут остаться между старым путём и пакетом.\n" +
                    "Дождитесь строки «Готово» в журнале.",
                    "Идёт работа — закрывать нельзя",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
            catch
            {
                // окно уже могло уйти — молчим, главное что закрытие отменено
            }

            return;
        }

        try
        {
            var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            _settings.WindowX = b.X;
            _settings.WindowY = b.Y;
            _settings.WindowWidth = b.Width;
            _settings.WindowHeight = b.Height;
            _settings.WindowMaximized = WindowState == FormWindowState.Maximized;
            _settings.Save();
        }
        catch
        {
            // сохранение геометрии не должно мешать закрытию
        }

        // Ручные таймер/тултип не в components — гасим явно, чтобы не текли хэндлы.
        try
        {
            _diskTimer?.Stop();
            _diskTimer?.Dispose();
            _tips.Dispose();
        }
        catch
        {
            // освобождение ресурсов не должно мешать закрытию
        }

        base.OnFormClosing(e);
    }

    // Стартовые сканы — в OnShown, а не в конструкторе:
    //  • ScanPlatforms раньше не вызывался вовсе (вкладка 0 уже выбрана —
    //    SelectedIndexChanged не срабатывает) — список платформ был пуст до ручного
    //    скана или ухода-возврата на вкладку;
    //  • ScanPackageCatalog из конструктора гонялся с созданием ручки окна — если
    //    фоновый скан успевал раньше, результат молча выбрасывался (каталог «0 пакетов»).
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ApplyDarkScrollbars(this);
        UpdateActionStates();   // на старте пакет не открыт, строка не выбрана, снимка нет
        ScanPlatforms();
        ScanPackageCatalog(false);
    }

    // Скроллбары ListView/RichTextBox/панелей рисует Windows, и по умолчанию они СВЕТЛЫЕ:
    // на тёмной теме справа у каждого списка торчала белая полоса. Тема «DarkMode_Explorer»
    // (Win10 1809+) переключает их на тёмные. На старых сборках вызов просто ничего не
    // делает — поэтому всё в try и без проверок версии.
    private static void ApplyDarkScrollbars(Control root)
    {
        try
        {
            SetPreferredAppMode(ForceDarkAppMode);
            FlushMenuThemes();
        }
        catch
        {
            // uxtheme без этих ординалов (до 1809) — просто останутся светлые скроллбары
        }

        foreach (var control in Walk(root))
        {
            try
            {
                if (control is ListView or RichTextBox or ListBox or TreeView or ScrollableControl)
                {
                    SetWindowTheme(control.Handle, "DarkMode_Explorer", null);
                }
                else if (control is ComboBox or TextBox)
                {
                    SetWindowTheme(control.Handle, "DarkMode_CFD", null);
                }
            }
            catch
            {
                // отдельный контрол без хэндла/темы не должен ронять запуск
            }
        }
    }

    private static IEnumerable<Control> Walk(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var inner in Walk(child))
            {
                yield return inner;
            }
        }
    }

    private const int ForceDarkAppMode = 2;

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true)]
    private static extern int SetPreferredAppMode(int mode);

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#136")]
    private static extern void FlushMenuThemes();

    private TabControl BuildTabs()
    {
        var tabs = new TabControl
        {
            Dock = DockStyle.Fill,
            Appearance = TabAppearance.FlatButtons,
            SizeMode = TabSizeMode.Fixed,
            ItemSize = new Size(1, 1),
            Padding = Point.Empty,
            Font = new Font("Segoe UI", 9F)
        };
        // 4 вкладки: ① Создать (внутри — пикер «Платформы») · ② Применить/Проверить ·
        // ③ Игры и reg · ④ Библиотека (Каталог пакетов).
        tabs.TabPages.Add(NewTab("① Создать пакет", BuildAutoPanel()));
        tabs.TabPages.Add(NewTab("② Применить / Проверить", BuildApplyPanel()));
        tabs.TabPages.Add(NewTab("③ Игры и reg", BuildGameRegistryPanel()));
        tabs.TabPages.Add(NewTab("④ Библиотека", BuildLibraryPanel()));
        tabs.TabPages.Add(NewTab("⑤ Обслуживание", BuildMaintenancePanel()));
        tabs.SelectedIndexChanged += (_, _) =>
        {
            UpdateNavigation();
            if (tabs.SelectedIndex == 0)
            {
                ScanPlatforms();              // пикер платформ на вкладке «Создать»
            }
            else if (tabs.SelectedIndex == 3 && _catalogAll.Count == 0)
            {
                // Только если каталог ещё не собран. Раньше скан запускался при КАЖДОМ входе
                // на вкладку, а он заново обходит все диски и, главное, перезапускает подсчёт
                // размеров с начала списка (StartCatalogSizeScan сперва отменяет прежний).
                // Клубный пакет — сотни гигабайт, первый считается минутами: оператор, ходящий
                // между вкладками, никогда не видел размеров у последних пакетов. Для явного
                // обновления есть кнопка «Сканировать».
                ScanPackageCatalog(false);    // Библиотека: каталог пакетов
            }
        };
        return tabs;
    }

    // TabControl рисует системную (светлую) рамку вокруг страниц. Прячем её:
    // кладём в тёмную панель и растягиваем TabControl чуть БОЛЬШЕ панели, чтобы
    // его рамка ушла за пределы видимой области и обрезалась.
    private static Control BuildTabHost(TabControl tabs)
    {
        var host = new Panel { Dock = DockStyle.Fill, BackColor = Bg };
        tabs.Dock = DockStyle.None;
        host.Controls.Add(tabs);
        // Сдвигаем рамку TabControl за пределы видимой области (её page-border
        // вкладок имеет внутренний отступ ~3px, поэтому запас берём с избытком).
        void Reflow() => tabs.Bounds = new Rectangle(-8, -8, host.ClientSize.Width + 16, host.ClientSize.Height + 16);
        host.SizeChanged += (_, _) => Reflow();
        Reflow();
        return host;
    }

    private Control BuildHeader()
    {
        // Шапка макета «Клубный оранж 2.0»: 64 px, плоский фон панели и линия снизу. Слева
        // плитка-знак и название, справа однострочные пилюли состояния и кнопка гайда.
        var header = new GradientGrid
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            GradTop = HeaderTop,
            GradBottom = HeaderBottom,
            Padding = new Padding(18, 0, 18, 1)
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        // AutoSize: колонка сама подгоняется под суммарную ширину пилюль.
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        header.Paint += (_, e) =>
        {
            using var line = new Pen(Border);
            e.Graphics.DrawLine(line, 0, header.Height - 1, header.Width, header.Height - 1);
            // Отсвет акцента по нижней линии: ярко под логотипом, к правому краю гаснет.
            if (header.Width > 40)
            {
                using var glow = new LinearGradientBrush(new Rectangle(0, 0, header.Width, 1),
                    Color.FromArgb(200, Accent), Color.FromArgb(0, Accent), LinearGradientMode.Horizontal)
                {
                    Blend = new Blend { Factors = [0f, 0.15f, 1f], Positions = [0f, 0.12f, 1f] }
                };
                using var glowPen = new Pen(glow, 1f);
                e.Graphics.DrawLine(glowPen, 0, header.Height - 1, header.Width * 0.6f, header.Height - 1);
            }
        };

        var logo = new LogoMark { Size = new Size(38, 38), Anchor = AnchorStyles.Left, Margin = Padding.Empty, Cursor = Cursors.Hand };
        logo.Click += (_, _) => ShowAbout();
        _tips.SetToolTip(logo, "О программе");
        header.Controls.Add(logo, 0, 0);

        var title = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Color.Transparent,
            Padding = new Padding(2, 0, 0, 0)
        };
        // 50/50 + заголовок прижат к низу своей строки, подзаголовок к верху своей:
        // пара текста центрируется ровно по середине шапки, на одном уровне с плиткой.
        title.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        title.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        title.Controls.Add(new Label
        {
            Text = "Club Portable Linker",
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 12.5F, FontStyle.Bold),
            ForeColor = TextPrimary,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.BottomLeft
        }, 0, 0);
        title.Controls.Add(new Label
        {
            Text = "Portable-пакеты, junction и реестр для бездисковых клубов",
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 8.5F),
            ForeColor = TextMuted,
            // На узком окне подзаголовок не переносится, а ужимается в «…».
            AutoEllipsis = true,
            TextAlign = ContentAlignment.TopLeft
        }, 0, 1);
        header.Controls.Add(title, 1, 0);

        var pills = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Right,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Margin = Padding.Empty,
            BackColor = Color.Transparent
        };
        var admin = IsCurrentProcessAdministrator();

        // Кнопка гайда — иконка-квадрат 34 px у правого края (макет 2.0).
        var help = SecondaryButton("");
        help.Glyph = "help-circle";
        help.GlyphSize = 17f;
        help.GlyphLeft = 8.5f;
        help.GlyphWeight = 1.9f;
        help.Size = new Size(34, 34);
        help.Margin = new Padding(8, 0, 0, 0);
        help.Click += (_, _) => OpenGuide();
        _tips.SetToolTip(help, "Справка (F1): сборка, применение, игры и reg, что делать при ошибках");
        pills.Controls.Add(help);

        // Игровой диск — ЖИВАЯ пилюля: в клубе D:/E: физически переключают, и пропавший
        // диск — главная причина «всё сломалось». Обновляется таймером.
        _diskPill = new PillChip("проверяю…", TextMuted) { Title = "Игровой диск", AutoFit = true };
        _diskPill.FitWidth();
        _tips.SetToolTip(_diskPill, "Игровой диск (несистемный, с макс. свободным местом). Сюда собираются пакеты и ставятся игры.");
        pills.Controls.Add(_diskPill);

        var adminPill = (PillChip)StatusPill("Права", admin ? "admin" : "без admin", admin ? Success : Warning);
        _tips.SetToolTip(adminPill, admin
            ? "Линкер запущен от имени администратора: ссылки и импорт .reg доступны."
            : "Без прав администратора mklink /J и импорт .reg не сработают.");
        pills.Controls.Add(adminPill);

        var pcPill = (PillChip)StatusPill("Этот ПК", Environment.MachineName, Info);
        _tips.SetToolTip(pcPill, "Имя этого компьютера — по нему видно, на какой машине собран пакет.");
        pills.Controls.Add(pcPill);

        // Индикатор «операция выполняется» — со спиннером, виден из любой вкладки.
        _busyPill = new PillChip("работаю…", Accent) { Title = "Операция", AutoFit = true, Accented = true, Visible = false };
        _busyPill.FitWidth();
        pills.Controls.Add(_busyPill);

        UpdateDiskPill();
        _diskTimer = new System.Windows.Forms.Timer { Interval = 15000 };
        _diskTimer.Tick += (_, _) => UpdateDiskPill();
        _diskTimer.Start();

        header.Controls.Add(pills, 2, 0);
        return header;
    }


    private void UpdateDiskPill()
    {
        if (_diskPill is null)
        {
            return;
        }

        try
        {
            var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var best = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .Where(d => !string.Equals(d.Name, sysRoot, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => d.AvailableFreeSpace)
                .FirstOrDefault();
            if (best is null)
            {
                _diskPill.Text = "игрового диска НЕТ";
                _diskPill.Marker = Danger;
            }
            else
            {
                _diskPill.Text = $"{best.Name.TrimEnd('\\')} {best.AvailableFreeSpace / (1024L * 1024 * 1024)} ГБ свободно";
                _diskPill.Marker = Success;
            }

            UpdateDiskBanner(best is not null);
        }
        catch
        {
            // статусная пилюля не должна ничего ронять
        }
    }

    private Control BuildSidebar()
    {
        var sidebar = new GradientGrid
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            // Подложка сайдбара должна быть ТЕМНЕЕ плиток меню. С градиентом карточек
            // (#2c2c35 → #1b1b21) верх подложки оказывался светлее кнопок (#25252d): между
            // плитками читалась светлая полоса, и меню выглядело «в полосочку».
            GradTop = SidebarTop,
            GradBottom = SidebarBottom,
            Padding = new Padding(12, 14, 12, 14)
        };
        // Макет 2.0: меню сверху, свободное место посередине, внизу — карточка состояния и
        // подсказка. Справа тонкая линия отделяет сайдбар от рабочей области.
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));   // заголовок
        sidebar.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // меню — по числу кнопок
        sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // свободное место
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 112));  // карточка состояния
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 104));  // подсказка
        sidebar.RowCount = 5;
        sidebar.Paint += (_, e) =>
        {
            using var line = new Pen(Border);
            e.Graphics.DrawLine(line, sidebar.Width - 1, 0, sidebar.Width - 1, sidebar.Height);
        };

        sidebar.Controls.Add(new Label
        {
            Text = "РАБОЧИЕ РЕЖИМЫ",
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI Semibold", 8F),
            ForeColor = TextMuted,
            Padding = new Padding(10, 0, 0, 0),
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);

        var nav = new FlowLayoutPanel
        {
            // Dock.Top + AutoSize: панель занимает ровно столько, сколько нужно кнопкам,
            // чтобы строка сетки (AutoSize) не растягивала её на весь сайдбар.
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            BackColor = Color.Transparent
        };
        _navSlide = new SlideHighlight(nav) { Indicator = true, Glow = true, Radius = 8 };
        nav.Controls.Add(NavButton("Создать пакет", 0, "plus-square", "1"));
        nav.Controls.Add(NavButton("Применить / Проверить", 1, "check-circle", "2"));
        nav.Controls.Add(NavButton("Игры и reg", 2, "gamepad", "3"));
        nav.Controls.Add(NavButton("Библиотека", 3, "layers", "4"));
        nav.Controls.Add(NavButton("Обслуживание", 4, "wrench", "5"));
        // Кнопка «Журнал» убрана: она не переключала вкладку, а лишь ставила фокус в панель
        // журнала, которая и так ВСЕГДА видна справа. В списке «рабочих режимов» она читалась
        // как пятый режим — и сбивала: оператор жал её, ожидая экран, и ничего не менялось.
        // Свернуть/развернуть/скопировать журнал — кнопками в шапке самой панели.
        sidebar.Controls.Add(nav, 0, 1);

        sidebar.Controls.Add(BuildStatusCard(), 0, 3);
        sidebar.Controls.Add(BuildHintCard(), 0, 4);
        return sidebar;
    }

    // Подсказка внизу сайдбара (макет 2.0). Раньше этот текст жил в подвале окна, где
    // его вытеснила последняя строка журнала.
    private static Control BuildHintCard()
    {
        var card = new CardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14, 10, 10, 10),
            Margin = new Padding(0, 8, 4, 0)
        };
        // MarkupLabel переносит по словам сам: обычный Label с AutoEllipsis резал текст в «…».
        card.Controls.Add(new DesignKit.MarkupLabel
        {
            Dock = DockStyle.Fill,
            ForeColor = TextMuted,
            AccentColor = TextPrimary,
            Font = new Font("Segoe UI", 8.5F),
            LineSpacing = 1.25f,
            Markup = "Запуск для клиентов — **Run.bat** в корне пакета. Перед переносом пакета — **Stop.bat**."
        });
        card.Controls.Add(new Label
        {
            Dock = DockStyle.Top,
            Height = 22,
            BackColor = Color.Transparent,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI Semibold", 9F),
            Text = "Подсказка"
        });
        return card;
    }

    private static TabPage NewTab(string title, Control content)
    {
        content.Dock = DockStyle.Fill;
        var page = new TabPage(title)
        {
            BackColor = Bg,
            Padding = new Padding(16)
        };
        page.Controls.Add(content);
        return page;
    }

    private Panel BuildLogPanel()
    {
        var panel = new GradientPanel
        {
            Dock = DockStyle.Fill,
            GradTop = CardGradTop,
            GradBottom = CardGradBottom,
            Padding = new Padding(16, 14, 16, 16)
        };

        // Консольная подложка с тёмно-фиолетовым тоном (а не чёрным).
        var console = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = LogBg,
            // Симметричные горизонтальные поля: раньше справа было 6 против 10 слева,
            // и текст неровно жался к скроллбару.
            Padding = new Padding(10, 8, 10, 8)
        };

        _log.Dock = DockStyle.Fill;
        _log.Multiline = true;
        _log.ScrollBars = RichTextBoxScrollBars.Vertical;
        _log.ReadOnly = true;
        _log.WordWrap = true;
        _log.Font = new Font(UiFonts.Text, 9.5F);
        _log.BackColor = LogBg;
        _log.ForeColor = LogFg;
        _log.BorderStyle = BorderStyle.None;

        console.Controls.Add(_log);

        // Полоса фильтров под шапкой журнала (макет v3). Счётчики на кнопках показывают,
        // сколько ошибок/успехов накопилось — оператору не надо вычитывать весь журнал,
        // чтобы понять, было ли что-то плохое.
        var filters = new Panel
        {
            Dock = DockStyle.Top,
            Height = 38,
            BackColor = Color.Transparent,
            Padding = new Padding(0, 4, 0, 6)
        };
        _filterAll = SecondaryButton("Всё");
        _filterAll.Height = 28;
        _filterAll.Click += (_, _) => SetLogFilter(LogKind.Any);
        _tips.SetToolTip(_filterAll, "Показывать все строки журнала.");
        _filterErrors = SecondaryButton("Ошибки");
        _filterErrors.Height = 28;
        _filterErrors.Click += (_, _) => SetLogFilter(LogKind.Error);
        _tips.SetToolTip(_filterErrors, "Только строки с ошибками и отказами.");
        _filterSuccess = SecondaryButton("Успех");
        _filterSuccess.Height = 28;
        _filterSuccess.Click += (_, _) => SetLogFilter(LogKind.Success);
        _tips.SetToolTip(_filterSuccess, "Только успешно завершённые шаги.");
        // Сегментный переключатель: общая «дорожка» и подложка, которая едет к выбранному
        // фильтру и перекрашивается в его цвет (как вкладки на макете с плитками игр).
        var filterGrid = (TableLayoutPanel)ButtonGrid(_filterAll, _filterErrors, _filterSuccess);
        filterGrid.Padding = new Padding(3);
        foreach (var segment in new[] { _filterAll, _filterErrors, _filterSuccess })
        {
            segment.Margin = new Padding(1, 0, 1, 0);
            segment.BorderThickness = 0;
            segment.Radius = 7;
            segment.Height = 22;
        }

        _filterSlide = new SlideHighlight(filterGrid)
        {
            Track = Surface2,
            TrackBorder = Border,
            TrackRadius = 10,
            Radius = 7,
            Outline = true
        };
        filters.Controls.Add(filterGrid);

        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 40,
            BackColor = Color.Transparent
        };
        var headerLabel = new Label
        {
            Text = "Журнал",
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI Semibold", 10.5F),
            ForeColor = TextPrimary,
            BackColor = Color.Transparent,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft
        };

        // Компактные кнопки-иконки: место в шапке журнала ограничено (правая колонка 320px).
        var collapseButton = SecondaryButton("›");
        collapseButton.Dock = DockStyle.Right;
        collapseButton.Width = 30;
        collapseButton.Click += (_, _) => ToggleJournal(false);
        _tips.SetToolTip(collapseButton, "Свернуть журнал в полоску (место уйдёт рабочей области)");
        var fullLogButton = SecondaryButton("⤢");
        fullLogButton.Dock = DockStyle.Right;
        fullLogButton.Width = 30;
        fullLogButton.Click += (_, _) => OpenFullLog();
        _tips.SetToolTip(fullLogButton, "Открыть журнал в большом окне");
        var copyLogButton = SecondaryButton("⧉");
        copyLogButton.Dock = DockStyle.Right;
        copyLogButton.Width = 30;
        copyLogButton.Click += (_, _) =>
        {
            try
            {
                if (_log.TextLength > 0) { Clipboard.SetText(_log.Text); Append("Журнал скопирован в буфер."); }
            }
            catch { /* буфер занят другим приложением — не критично */ }
        };
        _tips.SetToolTip(copyLogButton, "Скопировать весь журнал в буфер обмена");
        var clearLogButton = SecondaryButton("✕");
        clearLogButton.Dock = DockStyle.Right;
        clearLogButton.Width = 30;
        // Чистим и накопитель, и счётчики, а не только текст на экране. Раньше `_log.Clear()`
        // прятал текст, но `_logLines` оставался: счётчики «Ошибки N / Успех M» продолжали
        // висеть, красный бейдж не гас, а первый же клик по фильтру перерисовывал журнал из
        // накопителя — «удалённые» строки возвращались целиком.
        clearLogButton.Click += (_, _) =>
        {
            _logLines.Clear();
            _logErrors = 0;
            _logSuccess = 0;
            _log.Clear();
            UpdateLogFilterCounters();
            FillFullLogBox(); // если открыто окно полного журнала — оно тоже пустеет
        };
        _tips.SetToolTip(clearLogButton, "Очистить журнал на экране (файл лога сохраняется)");
        // Fill добавляем первым (докуется последним и занимает остаток); правые кнопки —
        // в порядке clear, copy, full: докуются с конца списка, поэтому справа налево
        // получится [⤢][⧉][✕].
        header.Controls.Add(headerLabel);
        header.Controls.Add(clearLogButton);
        header.Controls.Add(copyLogButton);
        header.Controls.Add(fullLogButton);
        header.Controls.Add(collapseButton);

        // Порядок важен: при Dock=Top контролы ложатся в обратном порядке добавления,
        // поэтому фильтры добавляем ПОСЛЕ console, но ДО header — иначе полоса фильтров
        // окажется над заголовком.
        panel.Controls.Add(console);
        panel.Controls.Add(filters);
        panel.Controls.Add(header);
        UpdateLogFilterCounters();
        return panel;
    }

    // Свёрнутый журнал: вертикальная полоска с бейджем ошибок. Клик — развернуть обратно.
    private Control BuildLogStrip()
    {
        var strip = new GradientPanel
        {
            Dock = DockStyle.Fill,
            GradTop = CardGradTop,
            GradBottom = CardGradBottom,
            Padding = new Padding(2, 10, 2, 10),
            Cursor = Cursors.Hand
        };

        var open = new Label
        {
            Text = "‹",
            Dock = DockStyle.Top,
            Height = 26,
            Font = new Font("Segoe UI", 12F),
            ForeColor = TextMuted,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleCenter
        };
        var title = new Label
        {
            // Вертикально написать текст в WinForms без своей отрисовки нельзя, поэтому
            // просто раскладываем буквы по одной в столбик — читается так же.
            Text = string.Join(Environment.NewLine, "ЖУРНАЛ".ToCharArray()),
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 8F),
            ForeColor = TextMuted,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.TopCenter
        };
        _stripBadge = new Label
        {
            Text = "",
            Dock = DockStyle.Bottom,
            Height = 24,
            Font = new Font("Consolas", 9F, FontStyle.Bold),
            ForeColor = Danger,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleCenter
        };

        strip.Controls.Add(title);
        strip.Controls.Add(open);
        strip.Controls.Add(_stripBadge);
        foreach (Control c in new Control[] { strip, open, title, _stripBadge })
        {
            c.Click += (_, _) => ToggleJournal(true);
            _tips.SetToolTip(c, "Развернуть журнал");
        }

        return strip;
    }

    private void ToggleJournal(bool open, bool remember = true)
    {
        if (_workspace is null || _logPanel is null || _logStrip is null)
        {
            return;
        }

        // Свёрнутый журнал уходит целиком: о нём напоминает кнопка в подвале со счётчиком
        // ошибок и последняя строка рядом с ней. Вертикальная полоска «Ж-У-Р-Н-А-Л» больше
        // не нужна и съедала 40 px рабочей области.
        _workspace.SuspendLayout();
        _logPanel.Visible = open;
        _logStrip.Visible = false;
        _workspace.ColumnStyles[2] = open
            ? new ColumnStyle(SizeType.Percent, 26)
            : new ColumnStyle(SizeType.Absolute, 0);
        _workspace.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, open ? 74 : 100);
        _workspace.ResumeLayout(true);
        UpdateFooterJournalButton();

        if (remember && _settings.JournalOpen != open)
        {
            _settings.JournalOpen = open;
            try { _settings.Save(); } catch { /* настройка — не повод ронять окно */ }
        }
    }

    private Control BuildAutoPanel()
    {
        // Фиксированная высота контента + хост с авто-прокруткой: на низких экранах
        // (ноутбуки 1366×768) появляется вертикальный скролл, а не прячутся кнопки.
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = WizardHeroHeight + 146 + 236 + 288,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Bg
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, WizardHeroHeight));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 146));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 236));
        // Карточка лаунчеров забирает ОСТАТОК высоты, а не фиксированные 288: при
        // Height=670 остаток ровно 288 (низкий экран ничего не теряет), а на развёрнутом
        // окне таблица растёт и показывает все платформы разом — см. Reflow ниже.
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // --- Общие поля: что собираем и куда. Подписи НАД полями и оба поля в одну строку
        //     (макет v3): подписи слева забирали 150px ширины у каждого поля, из-за чего
        //     placeholder'ы обрезались (замер этапа 1).
        var common = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Surface
        };
        common.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 300));
        common.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        common.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var browsePortable = SecondaryButton("Выбрать");
        browsePortable.Width = 88;
        browsePortable.Height = 30;
        browsePortable.Click += (_, _) => BrowsePortableDestination();
        _tips.SetToolTip(browsePortable, "Выбрать папку на игровом диске, куда соберётся пакет.");

        common.Controls.Add(FieldColumn("Название пакета", Fill(_appName)), 0, 0);
        common.Controls.Add(FieldColumn("Куда собрать — папка на игровом диске", Fill(_portableRoot), browsePortable), 1, 0);
        root.Controls.Add(BuildWizardHero(), 0, 0);
        root.Controls.Add(Card("Что и куда собираем", common), 0, 1);

        // --- Два варианта «магической» сборки ---
        var variants = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Bg
        };
        variants.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        variants.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        variants.Controls.Add(BuildInstallerVariant(), 0, 0);
        variants.Controls.Add(BuildFolderVariant(), 1, 0);
        root.Controls.Add(variants, 0, 2);

        // Пикер известных платформ прямо здесь: выбрал лаунчер → подставит источник.
        root.Controls.Add(BuildPlatformsPanel(), 0, 3);

        // На развёрнутом окне контент держал свои 670 px и под ним оставалась треть экрана
        // пустоты, а таблица лаунчеров показывала 6 строк из 18 — оператор крутил её колесом
        // при куче свободного места ниже. Отдаём лишнюю высоту хоста последней карточке;
        // минимум сохраняем, чтобы на 1366×768 по-прежнему включалась прокрутка, а не
        // прятались кнопки.
        var host = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Bg };
        host.Controls.Add(root);
        void Reflow() => root.Height = Math.Max(WizardHeroHeight + 146 + 236 + 288, host.ClientSize.Height);
        host.SizeChanged += (_, _) => Reflow();
        Reflow();
        return host;
    }

    private Control BuildInstallerVariant()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Surface
        };
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));   // поле с подписью
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));   // два шага рядом
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // короткая подпись

        var browseInstaller = SecondaryButton("Выбрать");
        browseInstaller.Width = 84;
        browseInstaller.Height = 30;
        browseInstaller.Click += (_, _) => BrowseInstaller();
        _tips.SetToolTip(browseInstaller, "Выбрать .exe установщика программы.");

        // Шаг 1 контурный, Шаг 2 залитый и рядом — как в макете: видно, что это одна
        // последовательность, а не две равнозначные кнопки в столбик.
        var step1 = SecondaryButton("Шаг 1 — снимок и установщик");
        step1.Height = 40;
        step1.Multiline = true;
        step1.Click += (_, _) => StartInstallerWorkflow();
        _tips.SetToolTip(step1, "Снимок системы (папки+реестр). С установщиком — запустит его; без установщика — просто снимет состояние, а вы поставите программу сами или скачаете игру в лаунчере.");
        // Гейта по установщику здесь БОЛЬШЕ НЕТ. Пустое поле — законный сценарий «снимок и
        // ставлю сам»: он покрывает инди из архива, портабл-сборки и игру, которую качают
        // внутри уже собранного лаунчера, то есть всё, чего не знают спец-профили.
        // Шаг 2 по-прежнему бессмыслен без снимка.
        var step2 = MainButton("Шаг 2 — собрать портабл");
        step2.Height = 40;
        step2.Multiline = true;
        step2.Click += (_, _) => FinishInstallerWorkflow();
        _tips.SetToolTip(step2, "Сравнивает со снимком из Шага 1, находит новые папки и ветки реестра и собирает портабл.");
        Gate(step2, () => _snapshot is not null);

        grid.Controls.Add(FieldColumn("Файл установщика", Fill(_installerPath), browseInstaller), 0, 0);
        grid.Controls.Add(ButtonGrid(step1, step2), 0, 1);
        grid.Controls.Add(new Label
        {
            // Строго ОДНА строка: карточка даёт под подпись 34 px, второй строке нужно 45
            // (замер визуального теста). Про «снимок без установщика» рассказывает подсказка
            // самой кнопки Шаг 1 — там место не ограничено.
            Text = "Снимок до установки и сравнение после — папки и реестр найдутся сами.",
            Dock = DockStyle.Fill,
            ForeColor = TextFaint,
            Font = new Font("Segoe UI", 8.5F),
            TextAlign = ContentAlignment.TopLeft
        }, 0, 2);

        return Card("А  ·  Поставить с нуля", grid);
    }

    private Control BuildFolderVariant()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Surface
        };
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var browseMain = SecondaryButton("Выбрать");
        browseMain.Width = 84;
        browseMain.Height = 30;
        browseMain.Click += (_, _) => BrowseFolder(_mainFolder);
        _tips.SetToolTip(browseMain, "Выбрать главную папку уже установленной программы.");

        var magic = MainButton("Собрать портабл автоматически");
        magic.Height = 40;
        magic.Multiline = true;
        magic.Click += (_, _) => BuildFromInstalledFolder();
        _tips.SetToolTip(magic, "Программа уже стоит на C:. Линкер сам найдёт данные, layout и ветки реестра, перенесёт в пакет и поставит junction. НЕОБРАТИМО.");
        // Папка должна СУЩЕСТВОВАТЬ: непустое поле с опечаткой ловилось уже внутри сборки.
        Gate(magic, () => Directory.Exists(_mainFolder.Text.Trim()));

        grid.Controls.Add(FieldColumn("Главная папка программы", Fill(_mainFolder), browseMain), 0, 0);
        grid.Controls.Add(ButtonGrid(magic), 0, 1);
        grid.Controls.Add(new Label
        {
            Text = "Частый случай. Полный захват произвольного реестра — через способ А.",
            Dock = DockStyle.Fill,
            ForeColor = TextFaint,
            Font = new Font("Segoe UI", 8.5F),
            TextAlign = ContentAlignment.TopLeft
        }, 0, 2);

        return Card("Б  ·  Уже установлено", grid);
    }

    // ② «Применить / Проверить» по макету v3: слева — пакет и два блока действий
    // (безопасные / необратимые), справа — карточка результата проверки.
    //
    // Было: одна сетка 4×5, где кнопки лежали в потоке, а итог проверки уходил строками
    // в журнал — оператор прокручивал его и терял вердикт. Теперь вердикт виден постоянно.
    private Control BuildApplyPanel()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Bg
        };
        // 150 хватало на одну строку полей; под ней теперь полоса «пакет не открыт»,
        // и без этих 38 px поля схлопывались в подчёркивания (поймано на снимке).
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 188));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // --- верх: какой пакет открыт ---
        var head = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Surface
        };
        head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        head.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
        head.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 166));
        head.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var browsePackage = SecondaryButton("Выбрать");
        browsePackage.Width = 88;
        browsePackage.Height = 30;
        browsePackage.Click += (_, _) => BrowseFolder(_packageFolder);
        _tips.SetToolTip(browsePackage, "Выбрать папку готового пакета (внутри лежит .portable\\manifest.json).");

        // Список сборок рисуем САМИ. Замер пикселей показал у него #0B0B0E — почти чёрный
        // провал рядом с полем «Папка пакета» (#2C2C35): WinForms игнорирует BackColor у
        // ComboBox со стилем DropDownList и красит его системным рендером, а FlatStyle.Flat
        // этого не меняет. Owner-draw возвращает поле в палитру окна вместе со стрелкой.
        _builds.DropDownStyle = ComboBoxStyle.DropDownList;
        _builds.Dock = DockStyle.Fill;
        _builds.FlatStyle = FlatStyle.Flat;
        _builds.BackColor = Surface2;
        _builds.ForeColor = TextPrimary;
        _builds.DrawMode = DrawMode.OwnerDrawFixed;
        _builds.ItemHeight = 20;
        _builds.DrawItem += DrawBuildsItem;

        var openPackage = MainButton("Открыть пакет");
        openPackage.Width = 146;
        openPackage.Anchor = AnchorStyles.Left;
        openPackage.Click += (_, _) => LoadPackage();
        _tips.SetToolTip(openPackage, "Прочитать манифест пакета и заполнить список сборок.");

        head.Controls.Add(FieldColumn("Папка пакета", Fill(_packageFolder), browsePackage), 0, 0);
        head.Controls.Add(FieldColumn("Сборка внутри пакета", _builds), 1, 0);
        head.Controls.Add(FieldColumn(" ", openPackage), 2, 0);

        // Полоса-объяснение под полем: почему действия ниже недоступны. Ответ должен быть
        // там, куда оператор смотрит, — а не строкой в журнале у правого края окна.
        var packageCard = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Surface
        };
        packageCard.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        packageCard.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        packageCard.Controls.Add(head, 0, 0);
        packageCard.Controls.Add(BuildPackageHint(), 0, 1);
        root.Controls.Add(Card("Пакет", packageCard), 0, 0);

        // --- низ: действия слева, результат проверки справа ---
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Bg
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var actions = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Bg
        };
        // Обе карточки резиновые: на минимальном окне фиксированные высоты в сумме
        // превышали доступное место и нижняя карточка вылезала за край вкладки.
        actions.RowStyles.Add(new RowStyle(SizeType.Percent, 48));
        actions.RowStyles.Add(new RowStyle(SizeType.Percent, 52));
        actions.Controls.Add(BuildSafeActionsCard(), 0, 0);
        actions.Controls.Add(BuildDangerActionsCard(), 0, 1);

        body.Controls.Add(actions, 0, 0);
        body.Controls.Add(BuildVerifyCard(), 1, 0);
        root.Controls.Add(body, 0, 1);
        return root;
    }

    private Control BuildSafeActionsCard()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Surface
        };
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        // Ряд утилит забирает ОСТАТОК карточки, а не фиксированную высоту: сумма
        // фиксированных строк больше карточки срезает последнюю строку, и на минимальном
        // окне кнопки вылезали наружу. Высоту кнопок задаёт сетка (Dock.Fill), поэтому
        // своих Height у них нет — иначе они не сжимаются вместе с окном.
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        grid.Controls.Add(new Label
        {
            Text = "ничего не меняют на диске",
            Dock = DockStyle.Fill,
            ForeColor = TextFaint,
            Font = new Font("Segoe UI", 8.5F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);

        // Высоту задаёт строка сетки, а не кнопка: со своими 38 px кнопка при системном
        // шрифте 125 % вырастала до 58 и вылезала за карточку (замер визуального теста).
        // Dock.Fill внутри ButtonGrid растянет её ровно по строке на любом масштабе.
        var check = MainButton("Проверить пакет");
        check.Click += (_, _) => InspectPackage();
        _tips.SetToolTip(check, "Проверить целостность пакета. Ничего не меняет. Итог — в карточке справа.");
        var plan = SecondaryButton("План");
        plan.Click += (_, _) => Run(false, OperationMode.All);
        _tips.SetToolTip(plan, "Показать, что будет сделано, НИЧЕГО не меняя на диске.");

        grid.Controls.Add(ButtonGrid(check, plan), 0, 1);
        Gate(check, () => PackageOpen);
        Gate(plan, () => PackageOpen);

        var openFolder = SecondaryButton("Открыть папку");
        openFolder.Width = 136;
        openFolder.Click += (_, _) => OpenPackageFolder();
        _tips.SetToolTip(openFolder, "Открыть папку пакета в Проводнике (там лежат Run.bat и Stop.bat).");
        var regFolder = SecondaryButton("Открыть reg");
        regFolder.Width = 126;
        regFolder.Click += (_, _) => OpenRegistryFolder();
        _tips.SetToolTip(regFolder, "Открыть папку с reg-файлами пакета (можно положить свой .reg).");
        var zipBtn = SecondaryButton("Запаковать в ZIP");
        zipBtn.Width = 156;
        zipBtn.Click += (_, _) => ExportZipFromUi();
        _tips.SetToolTip(zipBtn, "Упаковать готовый пакет в ZIP для переноса на другой ПК.");
        var shortcutBtn = SecondaryButton("Создать ярлык");
        shortcutBtn.Width = 146;
        shortcutBtn.Click += (_, _) => CreateLauncherShortcut();
        _tips.SetToolTip(shortcutBtn, "Ярлык на Run.bat на рабочем столе, с иконкой программы.");

        // Сеткой 2×2, а не потоком: в потоке на минимальном окне (1280) четыре кнопки
        // переносились на вторую строку и вылезали за карточку. Сетка сжимает их вместе
        // с окном — тот же приём, что уже применён к «Проверить пакет»/«План».
        var utilities = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.Transparent
        };
        // Ряды — той же фиксированной высоты, что и строка главных кнопок выше (42), а
        // ИЗЛИШЕК карточки забирает распорка снизу. Пока ряды делили остаток поровну
        // (Percent 50/50), на развёрнутом окне они вытягивались до ~62 px рядом с 36-пиксельной
        // «Проверить пакет» — одна карточка выглядела собранной из разных наборов.
        utilities.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        utilities.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        utilities.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        utilities.Controls.Add(ButtonGrid(openFolder, regFolder), 0, 0);
        utilities.Controls.Add(ButtonGrid(zipBtn, shortcutBtn), 0, 1);
        grid.Controls.Add(utilities, 0, 2);
        foreach (var button in new[] { openFolder, regFolder, zipBtn, shortcutBtn })
        {
            Gate(button, () => PackageOpen);
        }
        return Card("Безопасные действия", grid);
    }

    private Control BuildPackageHint()
    {
        var hint = new DesignKit.StateCard
        {
            Dock = DockStyle.Fill,
            Radius = 8,
            BackColor = DesignKit.Blend(Warning, Surface, 0.10),
            BorderColor = DesignKit.Blend(Warning, Surface, 0.35),
            Padding = new Padding(13, 6, 13, 6),
            Margin = new Padding(3, 2, 3, 3)
        };
        hint.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            Text = "Пакет не открыт — действия ниже недоступны. Укажите папку и нажмите «Открыть пакет».",
            ForeColor = TextPrimary,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 8.5F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(24, 0, 0, 0)
        });
        hint.Paint += (_, e) => DesignKit.Glyph(e.Graphics, "info-circle",
            new RectangleF(13, (hint.Height - 15) / 2f, 15, 15), Warning, 1.9f);

        _packageHint = hint;
        return hint;
    }

    // Пересчитать доступность всех кнопок с предусловием. Дёшево (десятки проверок),
    // поэтому вызывается щедро: после любой операции, правки поля и смены выделения.
    private void UpdateActionStates()
    {
        foreach (var (button, canRun) in _gated)
        {
            bool allowed;
            try { allowed = canRun(); }
            catch { allowed = false; }   // предусловие не должно ронять перерисовку окна

            if (button.Enabled != allowed)
            {
                button.Enabled = allowed;
                button.Invalidate();
            }
        }

        if (_packageHint is not null)
        {
            _packageHint.Visible = !PackageOpen;
        }
    }

    private Control BuildDangerActionsCard()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Surface
        };
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        grid.Controls.Add(new Label
        {
            Text = "меняют диск и реестр · спросят подтверждение",
            Dock = DockStyle.Fill,
            ForeColor = Danger,
            Font = new Font("Segoe UI", 8.5F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);

        // Главная необратимая кнопка — красная и во всю ширину: перепутать её с «Планом»
        // нельзя даже боковым зрением.
        // Высоту задаёт строка сетки: со своими 42 px кнопка при системном шрифте 150 %
        // вырастала до 78 и вылезала за карточку (замер визуального теста).
        var all = MainButton("Сделать всё  ·  ссылки + реестр + Run.bat");
        all.BackColor = Danger;
        all.HoverBackColor = Color.FromArgb(255, 152, 162); // #ff98a2 hover «опасной» кнопки
        all.ForeColor = OnAccent;
        all.Click += (_, _) => Run(true, OperationMode.All);
        _tips.SetToolTip(all, "Применить пакет полностью: перенести данные, поставить junction, импортировать reg, пересобрать Run.bat. НЕОБРАТИМО.");
        grid.Controls.Add(ButtonGrid(all), 0, 1);

        var links = SecondaryButton("Ссылки");
        links.Width = 110;
        links.Height = 34;
        links.Click += (_, _) => Run(true, OperationMode.Links);
        // Это же кнопка ПОЧИНКИ ссылок — оператор про это не догадывался и спрашивал, что
        // делать, если junction сломался или пропал.
        _tips.SetToolTip(links, "Перенос данных и junction-ссылки на старые пути. Этой же кнопкой чинят пропавшие "
            + "или битые ссылки — например после отката образа, переименования папки или отвала диска. НЕОБРАТИМО.");
        var regs = SecondaryButton("Реестр");
        regs.Width = 110;
        regs.Height = 34;
        regs.Click += (_, _) => Run(true, OperationMode.Registry);
        _tips.SetToolTip(regs, "Только импортировать reg-файлы пакета в реестр.");
        var rebuild = SecondaryButton("Пересобрать Run.bat");
        rebuild.Width = 176;
        rebuild.Height = 34;
        rebuild.Click += (_, _) => Run(true, OperationMode.Batches);
        _tips.SetToolTip(rebuild, "Перегенерировать Run.bat/Stop.bat пакета. НЕ запускает программу.");
        var restore = SecondaryButton("Вернуть как было");
        restore.Width = 166;
        restore.Height = 34;
        restore.Click += (_, _) => RestorePackage();
        _tips.SetToolTip(restore, "Откат: снять junction и увезти данные обратно на исходные пути. Реестр не меняется.");

        foreach (var b in new[] { links, regs, rebuild, restore })
        {
            b.BorderColor = Danger;
            b.ForeColor = Danger;
        }

        foreach (var button in new[] { all, links, regs, rebuild, restore })
        {
            Gate(button, () => PackageOpen);
        }

        var dangerRows = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.Transparent
        };
        // Высота ряда — как у строки «Сделать всё» (46), излишек уходит в распорку снизу.
        dangerRows.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        dangerRows.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        dangerRows.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        dangerRows.Controls.Add(ButtonGrid(links, regs), 0, 0);
        dangerRows.Controls.Add(ButtonGrid(rebuild, restore), 0, 1);
        grid.Controls.Add(dangerRows, 0, 2);

        var card = Card("Необратимые действия", grid);
        if (card is CardPanel panel)
        {
            panel.AccentTop = Danger;
            panel.AccentBottom = Danger;
        }

        return card;
    }

    // Карточка результата проверки (макет v3): вердикт и метрики видны постоянно,
    // а не тонут в журнале.
    private Control BuildVerifyCard()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 7,
            BackColor = Surface
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));   // шапка: вердикт и бейдж
        for (var i = 0; i < 5; i++)
        {
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30)); // метрики
        }

        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // подробности

        // Шапка карточки из макета (CheckResult.dc.html): плитка с иконкой, вердикт,
        // строка «<пакет> · проверен HH:mm» и бейдж готовности справа. Раньше здесь была
        // одна строка «исправен», по которой нельзя было понять ни какой пакет проверен,
        // ни когда, ни можно ли его раздавать.
        _verifyBadge = new Label
        {
            Text = "пакет ещё не проверяли",
            Dock = DockStyle.Top,
            Height = 20,
            ForeColor = TextFaint,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI Semibold", 10F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft
        };
        _verifySubtitle = new Label
        {
            // Строка узкая (92 px на минимальном окне): длинная подсказка обрезалась.
            Text = "не выбран",
            Dock = DockStyle.Fill,
            ForeColor = TextDim,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 8F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.TopLeft
        };
        _verifyTile = new DesignKit.IconTile
        {
            Dock = DockStyle.Left,
            Width = 40,
            Kind = "info-circle",
            Tint = TextFaint,
            TileColor = CardGradBottom,
            Radius = 11,
            Weight = 2.2f
        };
        _verifyReady = new DesignKit.StateCard
        {
            Radius = 7,
            BackColor = CardGradBottom,
            BorderColor = Border
        };
        _verifyReadyText = new Label
        {
            Dock = DockStyle.Fill,
            Text = "не проверен",
            ForeColor = TextFaint,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI Semibold", 8F),
            TextAlign = ContentAlignment.MiddleCenter,
            AutoEllipsis = true
        };
        _verifyReady.Controls.Add(_verifyReadyText);

        // Колонка карточки узкая (~340 px), а в макете она 620: бейдж в одной строке с
        // заголовком съедал его до «пакет ещё не про…». Кладём бейдж во вторую строку,
        // рядом с подписью — тексты влезают целиком на любой ширине панели.
        var subtitleRow = new Panel { Dock = DockStyle.Fill, BackColor = Surface };
        subtitleRow.Controls.Add(_verifySubtitle);
        subtitleRow.Controls.Add(WrapRight(_verifyReady, 116, 20));

        var headText = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Padding = new Padding(14, 2, 4, 0) };
        headText.Controls.Add(subtitleRow);
        headText.Controls.Add(_verifyBadge);

        var head = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Margin = new Padding(0, 0, 0, 8) };
        head.Controls.Add(headText);
        head.Controls.Add(_verifyTile);

        grid.Controls.Add(head, 0, 0);
        grid.SetColumnSpan(head, 2);

        string[] names = ["Junction-ссылки", "Файлы реестра (.reg)", "Run.bat и Stop.bat", "Игры без reg-файла", "Размер пакета"];
        for (var i = 0; i < names.Length; i++)
        {
            // Строка метрики: точка нужного цвета + название. Точка и подпись — два контрола,
            // поэтому кладём их в контейнер: две штуки в одну ячейку TableLayoutPanel
            // схлопывают строку (ловили это на таблице платформ).
            var line = new Panel { Dock = DockStyle.Fill, BackColor = Surface };
            line.Controls.Add(new Label
            {
                Text = names[i],
                Dock = DockStyle.Fill,
                ForeColor = TextMuted,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 8.5F),
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(6, 0, 0, 0)
            });
            line.Controls.Add(VerifyDot(i));
            grid.Controls.Add(line, 0, i + 1);

            _verifyValues[i] = new Label
            {
                Text = "—",
                Dock = DockStyle.Fill,
                ForeColor = TextFaint,
                Font = new Font("Consolas", 9F),
                TextAlign = ContentAlignment.MiddleRight
            };
            grid.Controls.Add(_verifyValues[i], 1, i + 1);
        }

        _verifyDetails = new Label
        {
            Text = "Нажмите «Проверить пакет» — здесь появятся итог и подробности.",
            Dock = DockStyle.Fill,
            ForeColor = TextFaint,
            Font = new Font("Consolas", 8.5F),
            Margin = new Padding(3, 12, 3, 3),
            TextAlign = ContentAlignment.TopLeft
        };
        grid.Controls.Add(_verifyDetails, 0, 6);
        grid.SetColumnSpan(_verifyDetails, 2);

        return Card("Результат проверки", grid);
    }

    // Заполнить карточку итогами проверки. Вызывается из InspectPackage в UI-потоке.
    /// <summary>
    /// Пометить вердикт проверки устаревшим после операции, изменившей пакет или машину.
    /// </summary>
    /// <remarks>
    /// Карточка держала результат последней проверки и после применения продолжала уверять
    /// «Цел, но не применён на этом ПК» — на уже применённом пакете. Перепроверять
    /// автоматически нельзя: проверка обходит диски и занимает минуты. Поэтому честно
    /// говорим, что вердикт устарел, и зовём нажать «Проверить пакет».
    /// </remarks>
    private void MarkVerifyCardStale()
    {
        if (_verifyBadge is null)
        {
            return;
        }

        _verifyBadge.Text = "Состояние изменилось — проверьте заново";
        _verifyBadge.ForeColor = TextPrimary;

        if (_verifySubtitle is not null)
        {
            _verifySubtitle.Text = "нажмите «Проверить пакет»";
        }

        if (_verifyReadyText is not null)
        {
            _verifyReadyText.Text = "устарел";
            _verifyReadyText.ForeColor = TextFaint;
        }

        if (_verifyTile is not null)
        {
            _verifyTile.Kind = "info-circle";
            _verifyTile.Tint = TextFaint;
        }
    }

    private void UpdateVerifyCard(VerifySummary summary)
    {
        if (_verifyBadge is null || _verifyDetails is null)
        {
            return;
        }

        _verifyBadge.Text = summary.State switch
        {
            PackageState.Ok => "Пакет исправен",
            PackageState.NotApplied => "Цел, но не применён на этом ПК",
            _ => $"Проблем: {summary.Problems}"
        };
        var tone = summary.State switch
        {
            PackageState.Ok => Success,
            PackageState.NotApplied => Accent,
            _ => Danger
        };
        _verifyBadge.ForeColor = TextPrimary;

        if (_verifySubtitle is not null)
        {
            // Рядом стоит бейдж, места мало: слово «проверен» съедало имя пакета до
            // «Ubisoft Connect · пров…». Время и так читается как время проверки.
            var name = string.IsNullOrWhiteSpace(summary.ProfileName) ? "пакет" : summary.ProfileName;
            _verifySubtitle.Text = $"{name} · {summary.When:HH:mm}";
        }

        if (_verifyTile is not null)
        {
            _verifyTile.Kind = summary.State switch
            {
                PackageState.Ok => "shield-check",
                PackageState.NotApplied => "info-circle",
                _ => "error-circle"
            };
            _verifyTile.Tint = tone;
            _verifyTile.TileColor = DesignKit.Blend(tone, Surface, 0.14);
            _verifyTile.Invalidate();
        }

        if (_verifyReady is not null && _verifyReadyText is not null)
        {
            // Главный вопрос оператора к проверке — «можно раздавать?». Отвечаем словами,
            // а не оттенком: «готов к раздаче» / «раздавать нельзя».
            _verifyReadyText.Text = summary.State switch
            {
                PackageState.Ok => "готов к раздаче",
                PackageState.NotApplied => "готов, не применён",
                _ => "раздавать нельзя"
            };
            _verifyReadyText.ForeColor = tone;
            _verifyReady.BackColor = DesignKit.Blend(tone, Surface, 0.12);
            _verifyReady.BorderColor = DesignKit.Blend(tone, Surface, 0.4);
            _verifyReady.Invalidate();
        }

        // Непоставленные ссылки у непримененного пакета — не «плохо», а «ещё не сделано»:
        // красный тут пугал бы там, где всё в порядке.
        SetVerifyValue(0, $"{summary.LinksOk} / {summary.LinksTotal}",
            summary.LinksOk == summary.LinksTotal || summary.State == PackageState.NotApplied);
        SetVerifyValue(1, summary.RegFiles.ToString(), summary.RegFiles > 0);
        SetVerifyValue(2, summary.BatchesOk ? "актуальны" : "проблема", summary.BatchesOk);
        SetVerifyValue(3, summary.GamesTotal == 0 ? "игр нет" : $"{summary.GamesNoReg} из {summary.GamesTotal}", summary.GamesNoReg == 0);
        SetVerifyValue(4, summary.SizeBytes > 0 ? FormatSize(summary.SizeBytes) : "—", true, neutral: true);

        _verifyDetails.Text = $"последняя проверка {summary.When:dd.MM.yyyy HH:mm}" + Environment.NewLine + summary.Details;
        _verifyDetails.ForeColor = TextMuted;
    }

    // Точка-маркер слева от метрики: её цвет всегда совпадает с цветом значения справа.
    private Control VerifyDot(int index)
    {
        var host = new Panel { Dock = DockStyle.Left, Width = 14, BackColor = Surface };
        host.Paint += (_, e) =>
        {
            var color = _verifyValues[index]?.ForeColor ?? TextFaint;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(color);
            e.Graphics.FillEllipse(brush, (host.Width - 7) / 2f, (host.Height - 7) / 2f, 7, 7);
        };
        _verifyDots[index] = host;
        return host;
    }

    private void SetVerifyValue(int index, string text, bool good)
    {
        if (_verifyValues[index] is not { } label)
        {
            return;
        }

        label.Text = text;
        label.ForeColor = good ? Success : Danger;
        _verifyDots[index]?.Invalidate();
    }

    private void SetVerifyValue(int index, string text, bool good, bool neutral)
    {
        if (_verifyValues[index] is not { } label)
        {
            return;
        }

        label.Text = text;
        label.ForeColor = neutral ? TextMuted : good ? Success : Danger;
        _verifyDots[index]?.Invalidate();
    }

    // Итог проверки для карточки: то же, что уходит в журнал, но в цифрах.
    private sealed record VerifySummary(
        int LinksOk,
        int LinksTotal,
        int RegFiles,
        bool BatchesOk,
        int GamesNoReg,
        int GamesTotal,
        int Problems,
        PackageState State,
        long SizeBytes,
        string Details,
        DateTime When,
        // Имя пакета в шапке карточки: без него не видно, ЧТО именно проверено.
        string ProfileName = "");

    // ③ «Игры и reg» по макету v3: сверху карточка захвата (поля в ряд, подписи над полями,
    // Шаг 1 контурный / Шаг 2 акцентный), снизу — таблица игр пакета.
    //
    // Было: GroupBox с сеткой 4×4, где подписи и кнопки съедали 580px из 800, полю оставалось
    // ~290, а подсказке — 294px при нужных 1438 (замер этапа 1). Оператор не видел ни что
    // вводить, ни что делают шесть одинаково-оранжевых кнопок.
    private Control BuildGameRegistryPanel()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Bg
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 242));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        root.Controls.Add(Card("Добавить игру в пакет", BuildGameCaptureCard()), 0, 0);
        root.Controls.Add(Card("Игры в пакете", BuildGamesListSection()), 0, 1);
        return root;
    }

    private Control BuildGameCaptureCard()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 3,
            BackColor = Surface
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));   // поля с подписями сверху
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));   // шаги 1-2
        // Остаток — резиновый: сумма фиксированных строк, превышающая высоту карточки,
        // урезает последнюю строку, а контрол в ней сохраняет свою высоту и вылезает наружу.
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // второстепенные действия

        var browseGameFolder = SecondaryButton("Выбрать");
        browseGameFolder.Width = 88;
        browseGameFolder.Height = 30;
        browseGameFolder.Click += (_, _) => BrowseGameFolder();
        _tips.SetToolTip(browseGameFolder, "Папка, куда платформа ставит игру (напр. D:\\OnlineGames\\<игра>). Имя игры подставится само.");

        grid.Controls.Add(FieldColumn("Папка игры", Fill(_gameFolder), browseGameFolder), 0, 0);
        grid.Controls.Add(FieldColumn("Название игры", Fill(_gameName)), 1, 0);

        // Шаг 1 контурный, Шаг 2 залитый: по макету главное действие ряда — одно.
        var snapshot = SecondaryButton("Шаг 1 — снимок reg");
        snapshot.Width = 210;
        snapshot.Click += (_, _) => StartGameRegistryCapture();
        _tips.SetToolTip(snapshot, "Снимок реестра ДО установки игры. Нажми это перед тем, как ставить игру внутри платформы.");
        var finish = MainButton("Шаг 2 — сохранить reg игры");
        finish.Width = 250;
        finish.Click += (_, _) => FinishGameRegistryCapture();
        _tips.SetToolTip(finish, "После установки игры: найти НОВЫЕ ветки реестра и сохранить их как reg этой игры.");

        var steps = ButtonRow(snapshot, finish);
        grid.Controls.Add(steps, 0, 1);
        grid.SetColumnSpan(steps, 2);

        // Второстепенные действия — контурные: они ничего не ломают, но выглядели так же,
        // как «Сохранить reg», и оператор жал их наугад.
        var refresh = SecondaryButton("Обновить reg платформы");
        refresh.Width = 210;
        refresh.Click += (_, _) => RefreshPlatformRegistry();
        _tips.SetToolTip(refresh, "Перезахватить reg самой платформы (не игры) в её текущем состоянии.");
        var openReg = SecondaryButton("Папка reg игр");
        openReg.Width = 160;
        openReg.Click += (_, _) => OpenGameRegistryFolder();
        _tips.SetToolTip(openReg, "Открыть папку с reg-файлами игр пакета (можно положить свой .reg вручную).");
        var rebuildRun = SecondaryButton("Пересобрать Run.bat");
        rebuildRun.Width = 190;
        rebuildRun.Click += (_, _) => Run(true, OperationMode.Batches);
        _tips.SetToolTip(rebuildRun, "Перегенерировать Run.bat/Stop.bat пакета. НЕ запускает программу.");

        // Вся вкладка работает ВНУТРИ открытого пакета платформы: без него любая её кнопка
        // отвечала «сначала откройте портабл-платформу» уже после нажатия. «Шаг 2» ждёт
        // ещё и снимка из «Шага 1» — без него он не с чем сравнивать.
        foreach (var button in new[] { snapshot, refresh, openReg, rebuildRun })
        {
            Gate(button, () => PackageOpen);
        }

        Gate(finish, () => PackageOpen && _regSnapshot is not null);

        var extra = ButtonRow(refresh, openReg, rebuildRun);
        extra.Margin = new Padding(0, 8, 0, 0);
        grid.Controls.Add(extra, 0, 2);
        grid.SetColumnSpan(extra, 2);

        return grid;
    }

    // Список игр платформы: таблица «Вкл · Игра · Папка · Reg-файл» вместо строки текста.
    // Без колонки Reg-файла не было видно главного: у игры без .reg лаунчер на клубном ПК
    // её не увидит — а раньше это выяснялось уже в клубе.
    private Control BuildGamesListSection()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 2,
            BackColor = Surface
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));


        // Кнопки того, ради чего всё и делается: узнать, какие игры платформа помнит, и
        // затащить их регистрацию в пакет. Без этого на клубном ПК библиотека будет пустой.
        var scanGames = SecondaryButton("Найти игры платформы");
        scanGames.Width = 190;
        scanGames.Height = 30;
        scanGames.Click += (_, _) => ScanPlatformGames();
        _tips.SetToolTip(scanGames, "Спросить у платформы (Ubisoft/EA/Battle.net/Epic/GOG), какие игры установлены, и сказать, увидит ли их клубный ПК.");

        var syncGames = MainButton("Захватить reg игр");
        syncGames.Width = 170;
        syncGames.Height = 30;
        syncGames.Click += (_, _) => SyncPlatformGames();
        _tips.SetToolTip(syncGames, "Забрать в пакет ветки реестра игр, которых там ещё нет. Файлы игр не трогает — они остаются на игровом диске.");

        var save = SecondaryButton("Сохранить галочки");
        save.Width = 160;
        save.Height = 30;
        save.Click += (_, _) => SaveGamesState();
        _tips.SetToolTip(save, "Сохранить, какие игры включены в сборку, и пересобрать Run.bat.");

        // Все три спрашивают у ПЛАТФОРМЫ, то есть у открытого пакета: без него отвечали
        // «сначала откройте портабл-платформу» уже после нажатия.
        foreach (var button in new[] { scanGames, syncGames, save })
        {
            Gate(button, () => PackageOpen);
        }

        var gameActions = ButtonRow(scanGames, syncGames, save);
        gameActions.WrapContents = false;
        gameActions.AutoSize = true;
        gameActions.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        gameActions.Dock = DockStyle.Right;
        grid.Controls.Add(gameActions, 1, 0);

        _games.Dock = DockStyle.Fill;
        _games.View = View.Details;
        _games.CheckBoxes = true;
        _games.FullRowSelect = true;
        _games.MultiSelect = false;
        _games.HideSelection = false;
        _games.BackColor = Bg;
        _games.ForeColor = TextPrimary;
        _games.BorderStyle = BorderStyle.None;
        _games.Font = new Font("Segoe UI", 9.5F);
        _games.Columns.Add("ИГРА", 220);
        _games.Columns.Add("ПАПКА", 360);
        _games.Columns.Add("REG-ФАЙЛ", 170);
        _games.Columns.Add("НА КЛИЕНТЕ", 190);
        StretchColumn(_games, 1, 120);
        // OwnerDraw только для шапки: строки рисует система, иначе пришлось бы самому
        // рисовать чекбоксы — а они тут главный орган управления.
        _games.OwnerDraw = true;
        _games.DrawColumnHeader += DrawDarkHeader;
        _games.DrawItem += (_, e) => e.DrawDefault = true;
        _games.DrawSubItem += (_, e) => e.DrawDefault = true;

        var host = new Panel { Dock = DockStyle.Fill, BackColor = Bg };
        _gamesEmpty = EmptyState(
            "Игр в пакете нет",
            "Поставьте игру внутрь платформы, затем нажмите «Найти игры» — линкер сам спросит у лаунчера его список.",
            glyph: "gamepad",
            actionText: "Найти игры",
            actionGlyph: "refresh",
            action: () => ScanPlatformGames(),
            canRun: () => PackageOpen);
        host.Controls.Add(_gamesEmpty);
        host.Controls.Add(_games);
        _gamesEmpty.BringToFront();

        grid.Controls.Add(host, 0, 1);
        grid.SetColumnSpan(host, 2);
        return grid;
    }

    // «Найти игры платформы»: спрашиваем у самой платформы её список установленных игр
    // и говорим по каждой, доедет ли она до клубного ПК.
    private void ScanPlatformGames()
    {
        try
        {
            var profile = RequireSelectedProfile();
            Append("⏳ Спрашиваю платформу, какие игры установлены…");
            RunBusy(
                () => GameSync.Analyze(profile, Append).ToList(),
                coverage =>
                {
                    _gameVerdicts.Clear();
                    if (coverage.Count == 0)
                    {
                        Append("Игр этой платформы на ПК не найдено. Если игра точно стоит — проверьте, что открыт пакет нужной платформы.");
                        RefreshGamesList();
                        return;
                    }

                    var blind = 0;
                    var unknownFolder = 0;
                    foreach (var item in coverage)
                    {
                        _gameVerdicts[item.Game.Name] = (item.VisibleOnClient, item.Verdict);
                        if (!item.VisibleOnClient)
                        {
                            blind++;
                        }
                        else if (!item.InstallDirKnown)
                        {
                            unknownFolder++;
                        }

                        // Значок обязан совпадать с вердиктом: игра с неопределённой папкой
                        // получала «✔» рядом с текстом «папка игры не определена».
                        var mark = !item.VisibleOnClient ? "✖" : item.InstallDirKnown ? "✔" : "?";
                        Append($"  {mark} {item.Game.Name} — {item.Verdict}");
                        Append($"      {item.Game.InstallDir ?? "папка неизвестна"} · {item.Game.Source}");

                        // Игра, найденная у платформы, но отсутствующая в манифесте, всё
                        // равно должна быть видна в таблице — иначе оператор её не заметит.
                        if (!_gamesBound.Any(g => g.Name.Equals(item.Game.Name, StringComparison.OrdinalIgnoreCase)))
                        {
                            _gamesBound.Add(new GameModule { Name = item.Game.Name, Enabled = false });
                        }
                    }

                    RefreshGamesListKeepingVerdicts();
                    Append(blind > 0
                        ? $"⚠ Не увидит игр: {blind} из {coverage.Count}. Нажмите «Захватить reg игр»."
                        : unknownFolder > 0
                            ? $"Игры платформы ({coverage.Count}) клубный ПК увидит, кроме {unknownFolder}: у них не определена папка — проверьте запуском."
                            : $"✅ Все игры платформы ({coverage.Count}) клубный ПК увидит.");
                });
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    // «Захватить reg игр»: забираем в пакет ветки реестра тех игр, которых там ещё нет.
    private void SyncPlatformGames()
    {
        try
        {
            var profile = RequireSelectedProfile();
            var config = _config;
            if (config is null)
            {
                Append("Сначала откройте пакет платформы на вкладке «Применить / Проверить».");
                return;
            }

            var portableRoot = PathTokens.Expand(profile.PortableRoot, profile);
            Append("⏳ Забираю в пакет регистрацию игр…");
            RunBusy(
                () =>
                {
                    var added = GameSync.Sync(profile, portableRoot, Append);
                    if (added > 0)
                    {
                        ConfigStore.SavePackage(profile.ConfigDirectory, config);
                        // Run.bat импортирует reg игр при запуске — без пересборки новые
                        // игры не поедут на клиент, даже когда файлы уже в пакете.
                        PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), Append);
                        PackageIntegrity.Write(portableRoot, Append);
                    }

                    return added;
                },
                added =>
                {
                    Append(added > 0
                        ? $"✅ Игр добавлено в пакет: {added}. Run.bat пересобран."
                        : "Новых игр для захвата нет — пакет уже полный.");
                    RefreshGamesList();
                    ScanPlatformGames();
                });
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    // Перерисовать таблицу, не потеряв вердикты последнего скана.
    private void RefreshGamesListKeepingVerdicts()
    {
        var saved = new Dictionary<string, (bool Ok, string Text)>(_gameVerdicts, StringComparer.OrdinalIgnoreCase);
        RefreshGamesList();
        foreach (var pair in saved)
        {
            _gameVerdicts[pair.Key] = pair.Value;
        }

        for (var i = 0; i < _games.Items.Count; i++)
        {
            var row = _games.Items[i];
            if (saved.TryGetValue(row.Text, out var verdict) && row.SubItems.Count > 3)
            {
                row.SubItems[3].Text = verdict.Text;
                row.SubItems[3].ForeColor = verdict.Ok ? Success : Danger;
            }
        }
    }

    // Перечитать список игр выбранной платформы в таблицу.
    private void RefreshGamesList()
    {
        _games.Items.Clear();
        _gamesBound = new List<GameModule>();
        var profileName = _builds.SelectedItem?.ToString();

        if (_config is not null && !string.IsNullOrWhiteSpace(profileName))
        {
            try
            {
                _gamesBound = _config.FindProfile(profileName).Games;
            }
            catch
            {
                _gamesBound = new List<GameModule>();
            }
        }

        foreach (var game in _gamesBound)
        {
            var folder = game.Links.FirstOrDefault()?.Source ?? "";
            var reg = game.RegistryFiles.FirstOrDefault();
            var item = new ListViewItem(game.Name) { Checked = game.Enabled };
            item.SubItems.Add(folder);
            item.SubItems.Add(string.IsNullOrWhiteSpace(reg) ? "нет reg" : Path.GetFileName(reg));

            // Вердикт последнего скана платформы: увидит ли эту игру клубный ПК.
            var hasVerdict = _gameVerdicts.TryGetValue(game.Name, out var verdict);
            var cell = item.SubItems.Add(hasVerdict ? verdict.Text : "нажмите «Найти игры»");
            item.UseItemStyleForSubItems = false;
            cell.ForeColor = !hasVerdict ? TextFaint : verdict.Ok ? Success : Danger;
            item.ForeColor = string.IsNullOrWhiteSpace(reg) ? Danger : TextPrimary;
            _games.Items.Add(item);
        }

        UpdateGamesEmptyState();
    }

    private void UpdateGamesEmptyState()
    {
        if (_gamesEmpty is not null)
        {
            // BringToFront обязателен КАЖДЫЙ раз: ListView в том же контейнере перекрывает
            // оверлей, и z-order, выставленный при сборке окна, до показа не доживает.
            // Из-за этого пустое состояние не видел никто — экран просто оставался пустым.
            _gamesEmpty.Visible = _games.Items.Count == 0;
            if (_gamesEmpty.Visible) { _gamesEmpty.BringToFront(); }
        }
    }

    private void SaveGamesState()
    {
        try
        {
            if (_config is null || _gamesBound.Count == 0)
            {
                Append("Нет игр для сохранения. Откройте платформу с вложенными играми.");
                return;
            }

            for (var i = 0; i < _gamesBound.Count && i < _games.Items.Count; i++)
            {
                _gamesBound[i].Enabled = _games.Items[i].Checked;
            }

            var name = _builds.SelectedItem?.ToString();
            var profile = _config.FindProfile(name!);
            var config = _config;
            Append("⏳ Сохраняю состояние игр и пересобираю Run.bat…");
            RunBusy(
                () =>
                {
                    ConfigStore.SavePackage(profile.ConfigDirectory, config);
                    // Раньше результат игнорировался: при провале пересборки Run.bat (диск с
                    // пакетом отвалился, батник залочен запущенным лаунчером) в журнал летели
                    // «ОШИБКА», а итог печатался зелёным «сохранено» — оператор увозил пакет
                    // на клубные ПК со СТАРЫМ Run.bat, который не импортирует reg новой игры.
                    var res = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), Append);
                    return (Enabled: profile.Games.Count(g => g.Enabled), Ok: res.Success);
                },
                done =>
                {
                    if (!done.Ok)
                    {
                        Append($"⚠ Состояние игр записано в манифест (включено: {done.Enabled} из {_gamesBound.Count}), но ПЕРЕСОБРАТЬ Run.bat не удалось — смотрите «ОШИБКА» выше. Пакет раздавать нельзя.");
                        return;
                    }

                    Append($"Состояние игр сохранено. Включено: {done.Enabled} из {_gamesBound.Count}.");
                });
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    // ④ «Библиотека» = каталог найденных пакетов.
    private Control BuildLibraryPanel()
    {
        // Макет 2.0: над таблицей четыре плитки-счётчика. Сводка «сколько битых» видна
        // сразу, а клик по плитке оставляет в таблице только эти пакеты.
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Bg,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 96));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(BuildCatalogStats(), 0, 0);
        layout.Controls.Add(BuildPackageCatalogPanel(), 0, 1);
        return layout;
    }

    // Каталог пакетов таблицей (макет v3): «Пакет · Путь · Размер · Проверен · Состояние».
    // Был моноширинный список путей: ни размера, ни состояния, ни даты проверки — оператор
    // видел только строку пути и не мог понять, какой пакет битый, а какой раздавать можно.
    private Control BuildPackageCatalogPanel()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Surface
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));  // фильтр + главные действия
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));  // таблица
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));  // подсказка + действия над строкой

        // --- строка действий: фильтр слева, кнопки справа (как в шапке карточки макета) ---
        var top = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Surface
        };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _catalogFilter.Dock = DockStyle.Fill;
        _catalogFilter.BackColor = Surface2;
        _catalogFilter.ForeColor = TextPrimary;
        // Системная рамка FixedSingle — светло-серая, чужая в палитре: рамку рисуем сами.
        _catalogFilter.BorderStyle = BorderStyle.None;
        _catalogFilter.Font = new Font("Segoe UI", 9.5F);
        _catalogFilter.HandleCreated += (_, _) => SetTextBoxMargins(_catalogFilter, 7, 7);
        DecorateField(_catalogFilter);
        _catalogFilter.PlaceholderText = "Фильтр по названию или пути";
        _catalogFilter.Margin = new Padding(0, 4, 16, 4);
        _catalogFilter.TextChanged += (_, _) => ApplyCatalogFilter();
        top.Controls.Add(_catalogFilter, 0, 0);

        var addFolder = SecondaryButton("Добавить папку");
        addFolder.Width = 150;
        addFolder.Click += (_, _) => AddCatalogFolder();
        _tips.SetToolTip(addFolder, "Указать папку, где искать пакеты на ЭТОМ сервере. Запоминается; папки сборок запоминаются и сами.");
        var scan = SecondaryButton("Сканировать");
        scan.Width = 120;
        scan.Height = 30;
        scan.Click += (_, _) => ScanPackageCatalog(true);
        _tips.SetToolTip(scan, "Пересканировать папки поиска и обновить список пакетов сейчас.");
        var open = SecondaryButton("Открыть");
        open.Width = 100;
        open.Height = 30;
        open.Click += (_, _) => OpenSelectedCatalogPackage();
        _tips.SetToolTip(open, "Открыть выбранный пакет на вкладке «Применить/Проверить» (или двойной клик по строке).");
        var verify = SecondaryButton("Проверить");
        verify.Width = 110;
        verify.Height = 30;
        verify.Click += (_, _) =>
        {
            if (OpenSelectedCatalogPackage())
            {
                InspectPackage();
            }
        };
        _tips.SetToolTip(verify, "Открыть выбранный пакет и сразу проверить его целостность.");

        // Обе кнопки работают только с выбранной строкой. Приглушение говорит это ДО
        // нажатия — раньше ответ «сначала выберите пакет» уходил в журнал после.
        Gate(open, () => CatalogRowSelected);
        Gate(verify, () => CatalogRowSelected);
        _packageCatalog.SelectedIndexChanged += (_, _) => UpdateActionStates();
        // Единственная залитая кнопка ряда: главное действие библиотеки — узнать, все ли
        // пакеты целы. Раньше все пять были одинаково оранжевыми, а пятая на узком окне
        // уезжала за край панели (замер этапа 1).
        var verifyAll = MainButton("Проверить все");
        verifyAll.Width = 140;
        verifyAll.Click += (_, _) => VerifyAllCatalogPackages();
        _tips.SetToolTip(verifyAll, "Проверить целостность ВСЕХ пакетов списка (junction/reg/манифест). Только чтение.");

        var actions = ButtonRow(addFolder, verifyAll);
        actions.WrapContents = false;
        actions.AutoSize = true;
        actions.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        actions.Dock = DockStyle.Right;
        top.Controls.Add(actions, 1, 0);
        layout.Controls.Add(top, 0, 0);

        // --- таблица ---
        _packageCatalog.Dock = DockStyle.Fill;
        _packageCatalog.View = View.Details;
        _packageCatalog.FullRowSelect = true;
        _packageCatalog.MultiSelect = false;
        _packageCatalog.HideSelection = false;
        _packageCatalog.BackColor = Bg;
        _packageCatalog.ForeColor = TextPrimary;
        _packageCatalog.BorderStyle = BorderStyle.None;
        _packageCatalog.Font = new Font("Segoe UI", 9.5F);
        _packageCatalog.Columns.Add("ПАКЕТ", 190);
        _packageCatalog.Columns.Add("ПУТЬ", 520);
        _packageCatalog.Columns.Add("РАЗМЕР", 100, HorizontalAlignment.Right);
        _packageCatalog.Columns.Add("ПРОВЕРЕН", 120, HorizontalAlignment.Right);
        _packageCatalog.Columns.Add("СОСТОЯНИЕ", 140, HorizontalAlignment.Right);
        StretchColumn(_packageCatalog, 1, 160);
        _packageCatalog.OwnerDraw = true;
        _packageCatalog.DrawColumnHeader += DrawDarkHeader;
        // Рисуем строки сами: при системной отрисовке выбранная строка подсвечивается
        // системным синим, который на тёмной таблице почти не виден — оператор не понимал,
        // какой пакет выбран, и жал «Открыть»/«Проверить» вслепую.
        _packageCatalog.DrawItem += (_, _) => { };
        _packageCatalog.DrawSubItem += DrawCatalogSubItem;
        WireRowHover(_packageCatalog);
        _packageCatalog.DoubleClick += (_, _) => OpenSelectedCatalogPackage();

        var host = new Panel { Dock = DockStyle.Fill, BackColor = Bg };
        _catalogEmpty = EmptyState(
            "Пакетов не найдено",
            "Добавьте папку с готовыми пакетами — например D:\\Programs. Папки собранных пакетов запоминаются сами.",
            glyph: "package",
            actionText: "Добавить папку поиска",
            actionGlyph: "folder-plus",
            // Кнопка обещает добавить папку — значит должна открывать выбор папки, а не
            // повторять скан по тем же корням (на чистом ПК он снова давал ноль, и кнопка
            // выглядела нерабочей). AddCatalogFolder в конце сам вызывает пересканирование.
            action: AddCatalogFolder);
        host.Controls.Add(_catalogEmpty);
        host.Controls.Add(_packageCatalog);
        _catalogEmpty.BringToFront();
        layout.Controls.Add(host, 0, 1);

        // --- нижняя строка: подсказка слева, действия над выбранным пакетом справа ---
        var bottom = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Surface
        };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(new Label
        {
            Text = "двойной клик по строке — открыть пакет",
            Dock = DockStyle.Fill,
            ForeColor = TextFaint,
            Font = new Font("Segoe UI", 8.5F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);

        var rowActions = ButtonRow(scan, open, verify);
        rowActions.WrapContents = false;
        rowActions.AutoSize = true;
        rowActions.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        rowActions.Dock = DockStyle.Right;
        bottom.Controls.Add(rowActions, 1, 0);
        layout.Controls.Add(bottom, 0, 2);

        return Card("Каталог пакетов", layout);
    }

    // Перезаполняет таблицу из полного списка (_catalogAll) с учётом строки-фильтра.
    private void ApplyCatalogFilter()
    {
        var filter = _catalogFilter.Text.Trim();
        _packageCatalog.BeginUpdate();
        try
        {
            _packageCatalog.Items.Clear();
            foreach (var path in _catalogAll)
            {
                if (filter.Length > 0 && !path.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (_catalogStateFilter != CatalogBucket.All && BucketOf(path) != _catalogStateFilter)
                {
                    continue;
                }

                _packageCatalog.Items.Add(BuildCatalogRow(path));
            }
        }
        finally
        {
            _packageCatalog.EndUpdate();
        }

        UpdateCatalogStats();

        if (_catalogEmpty is not null)
        {
            // См. UpdateGamesEmptyState: без BringToFront оверлей остаётся под таблицей.
            _catalogEmpty.Visible = _packageCatalog.Items.Count == 0;
            if (_catalogEmpty.Visible) { _catalogEmpty.BringToFront(); }
        }
    }

    // Строка каталога: имя · путь · размер · дата проверки · состояние.
    // Размер приходит позже (считается в фоне) — до этого стоит «…».
    // Строка каталога пакетов. Цвет состояния берём из самого подэлемента — он уже выставлен
    // при заполнении (красный «проблемы», оранжевый «не применён», зелёный «исправен»).
    private void DrawCatalogSubItem(object? sender, DrawListViewSubItemEventArgs e)
    {
        var selected = e.Item?.Selected == true;

        using (var back = new SolidBrush(RowBackColor(_packageCatalog, selected, e.ItemIndex)))
        {
            e.Graphics.FillRectangle(back, e.Bounds);
        }

        if (selected && e.ColumnIndex == 0)
        {
            using var marker = new SolidBrush(Accent);
            e.Graphics.FillRectangle(marker, new Rectangle(e.Bounds.Left, e.Bounds.Top, 3, e.Bounds.Height));
        }

        var color = e.SubItem?.ForeColor ?? TextPrimary;
        if (color == Color.Empty || color == SystemColors.WindowText)
        {
            color = e.ColumnIndex == 0 ? TextPrimary : TextMuted;
        }

        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix
            | (e.Header?.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left);

        TextRenderer.DrawText(e.Graphics, e.SubItem?.Text ?? "", _packageCatalog.Font,
            Rectangle.Inflate(e.Bounds, -8, 0), color, flags);
    }

    private ListViewItem BuildCatalogRow(string path)
    {
        var item = new ListViewItem(Path.GetFileName(path.TrimEnd('\\'))) { Tag = path };
        item.SubItems.Add(path);
        item.SubItems.Add(_catalogSizes.TryGetValue(path, out var size) ? (size > 0 ? FormatSize(size) : "—") : "…");

        if (_settings.CatalogMarks.TryGetValue(path, out var mark) &&
            DateTime.TryParse(mark.CheckedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var when))
        {
            item.SubItems.Add(when.ToLocalTime().ToString("dd.MM.yyyy"));
            var state = item.SubItems.Add(mark.State);
            state.ForeColor = mark.State.StartsWith("проблем", StringComparison.OrdinalIgnoreCase) ? Danger
                // «Не применён» — нормальное состояние на машине сборки: спокойный
                // цвет, а не оранжевый, который на тёмном читался как ошибка.
                : mark.State.StartsWith("не применён", StringComparison.OrdinalIgnoreCase) ? TextMuted
                : Success;
            item.UseItemStyleForSubItems = false;
        }
        else
        {
            item.SubItems.Add("—");
            var state = item.SubItems.Add("не проверялся");
            state.ForeColor = TextFaint;
            item.UseItemStyleForSubItems = false;
        }

        return item;
    }

    // Итог проверки пакета — в настройки и в таблицу. Без этого «Проверить все» писала
    // вердикт только в журнал: прокрутил — и уже не помнишь, какой из одиннадцати битый.
    private void MarkCatalogPackage(string path, PackageState state, int errors)
    {
        _settings.CatalogMarks[Path.GetFullPath(path).TrimEnd('\\')] = new CatalogMark
        {
            CheckedUtc = DateTime.UtcNow.ToString("O"),
            State = state switch
            {
                PackageState.Ok => "исправен",
                PackageState.NotApplied => "не применён",
                _ => $"проблем {errors}"
            },
            Errors = errors
        };
    }

    // Размеры пакетов считаем в фоне и по одному: пакет на 400 ГБ — это сотни тысяч файлов,
    // и синхронный подсчёт заморозил бы окно на минуты. Внутрь junction не заходим: в цели
    // ссылки лежат те же данные, они посчитались бы дважды.
    private void StartCatalogSizeScan(List<string> paths)
    {
        _catalogSizeScan?.Cancel();
        var cts = new CancellationTokenSource();
        _catalogSizeScan = cts;

        Task.Run(() =>
        {
            foreach (var path in paths)
            {
                if (cts.IsCancellationRequested)
                {
                    return;
                }

                var size = MeasureFolder(path, cts.Token);
                if (cts.IsCancellationRequested || IsDisposed || !IsHandleCreated)
                {
                    return;
                }

                try
                {
                    BeginInvoke(() =>
                    {
                        _catalogSizes[path] = size;
                        foreach (ListViewItem row in _packageCatalog.Items)
                        {
                            if (row.Tag as string == path && row.SubItems.Count > 2)
                            {
                                row.SubItems[2].Text = size > 0 ? FormatSize(size) : "—";
                            }
                        }
                    });
                }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { return; }
            }
        }, cts.Token);
    }

    private static long MeasureFolder(string path, CancellationToken token)
    {
        long total = 0;
        var stack = new Stack<string>();
        stack.Push(path);

        while (stack.Count > 0 && !token.IsCancellationRequested)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    try { total += new FileInfo(file).Length; } catch { /* файл исчез/занят */ }
                }

                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (new DirectoryInfo(sub).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }

                    stack.Push(sub);
                }
            }
            catch
            {
                // нет доступа к папке — просто не считаем её
            }
        }

        return total;
    }


    // Отличаются ли галочки в таблице игр от того, что уже записано в профиле.
    private bool HasUnsavedGameChanges()
    {
        if (_games.Items.Count == 0 || _games.Items.Count != _gamesBound.Count)
        {
            return false; // таблица ещё строится — сравнивать нечего
        }

        for (var i = 0; i < _gamesBound.Count; i++)
        {
            if (_gamesBound[i].Enabled != _games.Items[i].Checked)
            {
                return true;
            }
        }

        return false;
    }

    private void AddCatalogFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Папка, где искать готовые пакеты на этом сервере (например корень с вашими сборками)"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var added = AddCatalogRoot(dlg.SelectedPath);
        // Если файл настроек записать не удалось (read-only образ, запуск из Program Files) —
        // говорим об этом: раньше UI писал «добавлена», а после перезапуска папка исчезала.
        if (added && !string.IsNullOrEmpty(_settings.LastSaveError))
        {
            Append("⚠ Папка добавлена только на этот запуск — настройки не сохранились: " + _settings.LastSaveError);
        }
        else if (added)
        {
            Append("Папка поиска добавлена: " + dlg.SelectedPath);
        }
        else
        {
            // Раньше рапортовали «добавлена» и на повторный выбор той же папки — оператор
            // думал, что расширил поиск, хотя список не менялся.
            Append("Эта папка уже в списке поиска: " + dlg.SelectedPath + ". Обновляю каталог.");
        }

        ScanPackageCatalog(true);
    }

    // Добавить папку в список поиска каталога (без шума). Вызывается кнопкой и
    // автоматически при сборке/открытии пакета — линкер «запоминает» расположения.
    // true — папка действительно добавлена; false — она уже была в списке (или путь пуст).
    private bool AddCatalogRoot(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return false;
        }

        folder = folder.TrimEnd('\\');
        if (_settings.CatalogRoots.Any(r => string.Equals(r.TrimEnd('\\'), folder, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        _settings.CatalogRoots.Add(folder);
        _settings.Save();
        return true;
    }

    private Control BuildPlatformsPanel()
    {

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Surface
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));

        _platformList.Dock = DockStyle.Fill;
        _platformList.View = View.Details;
        _platformList.FullRowSelect = true;
        _platformList.ShowItemToolTips = true;  // наведение на строку — что это и в чём подвох
        _platformList.MultiSelect = false;
        _platformList.HideSelection = false;
        _platformList.GridLines = false;
        _platformList.BackColor = Bg;
        _platformList.ForeColor = TextPrimary;
        _platformList.BorderStyle = BorderStyle.None;
        _platformList.Font = new Font("Segoe UI", 9.5F);
        // Колонки как в макете. «Путь» моноширинным делаем через OwnerDraw ниже.
        _platformList.Columns.Add("ЛАУНЧЕР", 170);
        _platformList.Columns.Add("ПУТЬ НА ЭТОМ ПК", 520);
        // Вердикт режима: не нужен / только reg / полный — ДО сборки, причина в подсказке строки.
        _platformList.Columns.Add("РЕЖИМ", 130);
        _platformList.Columns.Add("СОСТОЯНИЕ", 95, HorizontalAlignment.Right);
        // Средняя колонка тянется на всю свободную ширину: при фиксированной третья колонка
        // уезжала за правый край и «состояние» не было видно вовсе.
        StretchColumn(_platformList, 1, 120);
        // OwnerDraw: WinForms не умеет красить строки ListView штатно, а нам нужны тёмный фон,
        // цветной маркер слева и приглушённый путь у ненайденных.
        _platformList.OwnerDraw = true;
        // Высоту строки ListView задаёт только SmallImageList: пустой список картинок 1×30
        // даёт строкам воздух — при 21px таблица читалась сплошной стеной текста.
        _platformList.SmallImageList = new ImageList { ImageSize = new Size(1, 30) };
        _platformList.DrawColumnHeader += DrawPlatformHeader;
        _platformList.DrawSubItem += DrawPlatformSubItem;
        WireRowHover(_platformList);
        _platformList.DoubleClick += (_, _) => PlatformFindAndBuild();
        layout.Controls.Add(_platformList, 0, 1);

        // Строка действий по макету v3: она СВЕРХУ, справа от заголовка — поле фильтра,
        // «Сканировать ПК» и «Найти и собрать». Раньше кнопки жили под таблицей и на первом
        // экране уезжали под сгиб: главное действие требовало прокрутки.
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = false,
            Width = 640,
            BackColor = Surface
        };
        // 640 — чтобы влезть в минимальное окно (панель 660px): ui-selftest ловил вылет при 790.
        _platformFilter.Width = 170;
        _platformFilter.Height = 30;
        _platformFilter.PlaceholderText = "Фильтр: имя лаунчера…";
        _platformFilter.BackColor = Surface2;
        _platformFilter.ForeColor = TextPrimary;
        // Системная рамка FixedSingle — светло-серая, чужая в палитре: рамку рисуем сами.
        _platformFilter.BorderStyle = BorderStyle.None;
        _platformFilter.Font = new Font("Segoe UI", 9.5F);
        _platformFilter.HandleCreated += (_, _) => SetTextBoxMargins(_platformFilter, 7, 7);
        DecorateField(_platformFilter);
        _platformFilter.Margin = new Padding(0, 3, 10, 0);
        _platformFilter.TextChanged += (_, _) => ApplyPlatformFilter();
        // Главная в карточке одна — «Найти и собрать». Две одинаково оранжевые кнопки рядом
        // спорили, и глаз не понимал, что жать.
        var scanBtn = SecondaryButton("Сканировать ПК");
        scanBtn.Width = 150;
        scanBtn.Height = 32;
        scanBtn.Click += (_, _) => ScanPlatforms();
        _tips.SetToolTip(scanBtn, "Проверить, какие из известных лаунчеров установлены на этом ПК (по типовым папкам).");
        var buildBtn = MainButton("Найти и собрать");
        buildBtn.Width = 160;
        buildBtn.Height = 32;
        buildBtn.Click += (_, _) => PlatformFindAndBuild();
        // Вкладки «Сборка» в окне нет — есть «① Создать пакет» с карточками «Что и куда
        // собираем» и «Б · Уже установлено». Оператор искал обещанную вкладку и не находил.
        _tips.SetToolTip(buildBtn, "Подставить найденную папку выбранного лаунчера в карточку «Б · Уже установлено» — там укажи «Куда собрать» и нажми сборку.");
        // Стоят ли лаунчеры в образе C: — от ответа зависит режим (в образе — reg/none, нет — полный).
        // Окно спрашивает само при первой сборке, кнопка — чтобы поменять ответ.
        var inImage = SecondaryButton(InImageCaption());
        inImage.Width = 120;
        inImage.Height = 32;
        inImage.Click += (_, _) => AskLaunchersInImage();
        _tips.SetToolTip(inImage, "Стоят ли лаунчеры в образе C: клуба. В образе — Ubisoft/EA/Battle.net хватит reg, Wargaming — ярлыка; не в образе — нужен полный портабл.");
        _inImageBtnRef = inImage;
        actions.Controls.AddRange(new Control[] { _platformFilter, inImage, scanBtn, buildBtn });

        // Действия и описание — в ОДНОЙ ячейке через контейнер. Класть два контрола прямо
        // в одну ячейку TableLayoutPanel нельзя: он схлопывает строку и таблица платформ
        // пропадает с экрана (поймано скриншотом сразу после правки).
        // Подпись «папки и ветки реестра линкер знает сам» убрана: рядом с фильтром и двумя
        // кнопками ей оставалось 32px ширины, и она расползалась на пять строк. То же самое
        // говорит заголовок карточки, а детали — в подсказках кнопок.
        var topRow = new Panel { Dock = DockStyle.Fill, BackColor = Surface };
        topRow.Controls.Add(actions);
        layout.Controls.Add(topRow, 0, 0);

        return Card("Известные лаунчеры", layout);
    }


    // Перерисовать таблицу платформ по тексту фильтра. Список короткий (18), поэтому
    // фильтруем в памяти по имени и пути — без задержек и фоновых потоков.
    private void ApplyPlatformFilter()
    {
        var query = _platformFilter.Text.Trim();
        _platformList.BeginUpdate();
        _platformList.Items.Clear();
        foreach (var status in _platformsBound.OrderByDescending(p => p.Installed))
        {
            if (query.Length > 0 &&
                status.Launcher.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 &&
                (status.Folder ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            _platformList.Items.Add(BuildPlatformRow(status, _platformVerdicts.GetValueOrDefault(status.Launcher.Name)));
        }

        _platformList.EndUpdate();
    }

    // Строка таблицы платформ: имя · путь (или подсказка, где искать) · состояние.
    // В Tag кладём сам статус, а не флаг «найден». По одному флагу выбранную строку нельзя
    // сопоставить с элементом списка, и SelectedPlatform брал элемент по НОМЕРУ строки — при
    // включённом фильтре таблица показывает подмножество, номера разъезжаются, и «Найти и
    // собрать» молча подставляло чужой лаунчер (выбрал Ubisoft — собирается Steam).
    private static ListViewItem BuildPlatformRow(LauncherStatus s, LauncherVerdict? verdict)
    {
        var tip = string.IsNullOrWhiteSpace(s.Launcher.Notes)
            ? s.Launcher.Hint
            : s.Launcher.Hint + Environment.NewLine + s.Launcher.Notes;
        if (verdict is not null)
        {
            // Почему такой режим и оба варианта «в образе / не в образе» — до сборки, а не после.
            tip += Environment.NewLine + Environment.NewLine + "Режим: " + verdict.Pill + " — " + verdict.Reason;
            if (verdict.Recommended != LauncherMode.Full)
            {
                tip += Environment.NewLine + verdict.IfInImage + Environment.NewLine + verdict.IfNotInImage;
            }

            if (!verdict.Verified && verdict.Recommended != LauncherMode.Full)
            {
                tip += Environment.NewLine + "Режим не проверен на откате — гипотеза.";
            }
        }

        var item = new ListViewItem(s.Launcher.Name) { Tag = s, ToolTipText = tip };
        item.SubItems.Add(s.Installed ? s.Folder : "—");
        item.SubItems.Add(verdict?.Pill ?? "—");
        item.SubItems.Add(s.Installed ? "найден" : "нет");
        return item;
    }

    private void DrawPlatformHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
    {
        using var back = new SolidBrush(Bg);
        e.Graphics.FillRectangle(back, e.Bounds);
        using var fore = new SolidBrush(TextFaint);
        using var font = new Font("Segoe UI", 8F, FontStyle.Bold);
        var align = e.Header?.TextAlign == HorizontalAlignment.Right
            ? new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center }
            : new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
        var text = e.Header?.Text ?? "";
        var box = Rectangle.Inflate(e.Bounds, -8, 0);
        e.Graphics.DrawString(text, font, fore, box, align);
        align.Dispose();
    }

    private void DrawPlatformSubItem(object? sender, DrawListViewSubItemEventArgs e)
    {
        var installed = e.Item?.Tag is LauncherStatus status && status.Installed;
        var selected = e.Item?.Selected == true;

        // Выбранная строка должна быть ВИДНА. Прежняя подсветка (Surface2 на фоне Bg) на
        // тёмной таблице почти не читалась: оператор не понимал, какой лаунчер выбран, и жал
        // «Найти и собрать» вслепую. Теперь тёплая подложка + акцентная полоска слева.
        using (var back = new SolidBrush(RowBackColor(_platformList, selected, e.ItemIndex)))
        {
            e.Graphics.FillRectangle(back, e.Bounds);
        }

        if (selected && e.ColumnIndex == 0)
        {
            using var marker = new SolidBrush(Accent);
            e.Graphics.FillRectangle(marker, new Rectangle(e.Bounds.Left, e.Bounds.Top, 3, e.Bounds.Height));
        }

        var box = Rectangle.Inflate(e.Bounds, -8, 0);
        using var format = new StringFormat
        {
            LineAlignment = StringAlignment.Center,
            Alignment = e.ColumnIndex == 3 ? StringAlignment.Far : StringAlignment.Near,
            Trimming = StringTrimming.EllipsisPath,
            FormatFlags = StringFormatFlags.NoWrap
        };

        switch (e.ColumnIndex)
        {
            case 0:
            {
                // Маркер-точка: зелёная — найден, серая — нет. Именно её ищут глазами.
                var dot = new Rectangle(e.Bounds.Left + 10, e.Bounds.Top + (e.Bounds.Height / 2) - 3, 7, 7);
                using (var marker = new SolidBrush(installed ? Success : TextFaint))
                {
                    e.Graphics.FillEllipse(marker, dot);
                }

                using var name = new SolidBrush(installed ? TextPrimary : TextMuted);
                e.Graphics.DrawString(e.Item?.Text, _platformList.Font!, name,
                    new RectangleF(dot.Right + 10, box.Top, box.Width - 28, box.Height), format);
                break;
            }

            case 1:
            {
                using var path = new SolidBrush(installed ? TextMuted : TextFaint);
                using var mono = new Font("Consolas", 9F);
                e.Graphics.DrawString(e.SubItem?.Text, mono, path, box, format);
                break;
            }

            case 2:
            {
                // Режим: серый «не нужен», синий «только reg», акцентный «полный», жёлтый «сейчас портабл».
                // «?» в конце — режим не проверен на откате. У ненайденных — тихим текстом.
                var text = e.SubItem?.Text ?? "";
                var verdict = e.Item?.Tag is LauncherStatus ls ? _platformVerdicts.GetValueOrDefault(ls.Launcher.Name) : null;
                using var bold = new Font("Segoe UI Semibold", 8.5F);
                if (verdict is null || !installed)
                {
                    using var faint = new SolidBrush(TextFaint);
                    e.Graphics.DrawString(text, bold, faint, box, format);
                    break;
                }

                var color = verdict.IsPortableNow ? Warning : verdict.Effective switch
                {
                    LauncherMode.None => TextMuted,
                    LauncherMode.Reg => Color.FromArgb(110, 168, 255),
                    _ => Accent
                };
                var size = e.Graphics.MeasureString(text, bold);
                var pill = new RectangleF(box.Left, e.Bounds.Top + (e.Bounds.Height - 20) / 2f, size.Width + 14, 20);
                var smooth = e.Graphics.SmoothingMode;
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var shape = DesignKit.RoundedRect(pill, 10))
                using (var fill = new SolidBrush(DesignKit.Blend(color, RowBackColor(_platformList, selected, e.ItemIndex), 0.16)))
                {
                    e.Graphics.FillPath(fill, shape);
                }

                e.Graphics.SmoothingMode = smooth;
                using var fore = new SolidBrush(color);
                using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                e.Graphics.DrawString(text, bold, fore, pill, center);
                break;
            }

            default:
            {
                // «найден» — зелёная пилюля, «нет» — тихий серый текст: взгляд цепляется
                // только за то, что есть на ПК.
                using var bold = new Font("Segoe UI Semibold", 8.5F);
                var text = e.SubItem?.Text ?? "";
                if (!installed)
                {
                    using var faint = new SolidBrush(TextFaint);
                    e.Graphics.DrawString(text, bold, faint, box, format);
                    break;
                }

                var size = e.Graphics.MeasureString(text, bold);
                var pill = new RectangleF(box.Right - size.Width - 14, e.Bounds.Top + (e.Bounds.Height - 20) / 2f, size.Width + 14, 20);
                var smooth = e.Graphics.SmoothingMode;
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var shape = DesignKit.RoundedRect(pill, 10))
                using (var fill = new SolidBrush(DesignKit.Blend(Success, RowBackColor(_platformList, selected, e.ItemIndex), 0.16)))
                {
                    e.Graphics.FillPath(fill, shape);
                }

                e.Graphics.SmoothingMode = smooth;
                using var ok = new SolidBrush(Success);
                using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                e.Graphics.DrawString(text, bold, ok, pill, center);
                break;
            }
        }
    }

    private InImageAnswer LaunchersInImage => ModeDecider.ParseInImage(_settings.LaunchersInImage);

    private string InImageCaption() => LaunchersInImage switch
    {
        InImageAnswer.Yes => "Образ C: да",
        InImageAnswer.No => "Образ C: нет",
        _ => "Образ C: ?"
    };

    // Один вопрос на клуб, ответ живёт в linker.settings.json. Отмена = «не знаю»:
    // тогда вердикт берёт полный — он работает и в образе, и без него.
    private bool AskLaunchersInImage()
    {
        var answer = DarkDialog.Show(this,
            "Лаунчеры (Ubisoft, EA, Battle.net, Wargaming…) у вас стоят в образе C: клуба?\n\n" +
            "Да — в образе: им хватит reg игр или ярлыка, пакет не нужен.\n" +
            "Нет — ставятся отдельно: нужен полный портабл, иначе гибнут при откате.\n" +
            "Отмена — не знаю: соберу полный, он работает в обоих случаях.",
            "Лаунчеры в образе?", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        var value = answer switch
        {
            DialogResult.Yes => InImageAnswer.Yes,
            DialogResult.No => InImageAnswer.No,
            _ => InImageAnswer.Unknown
        };
        _settings.LaunchersInImage = ModeDecider.InImageText(value);
        _settings.Save();
        if (_settings.LastSaveError is not null)
        {
            Append("Ответ про образ не сохранён: " + _settings.LastSaveError);
        }

        if (_inImageBtnRef is not null)
        {
            _inImageBtnRef.Text = InImageCaption();
        }

        RecomputeVerdicts();
        return value != InImageAnswer.Unknown;
    }

    // Вердикты по уже найденным папкам — без повторного скана диска.
    private void RecomputeVerdicts()
    {
        _platformVerdicts = ComputeVerdicts(_platformsBound, LaunchersInImage);
        var selectedName = SelectedPlatform()?.Launcher.Name;
        ApplyPlatformFilter();
        ReselectPlatform(selectedName);
    }

    private static Dictionary<string, LauncherVerdict> ComputeVerdicts(IEnumerable<LauncherStatus> statuses, InImageAnswer inImage)
    {
        var result = new Dictionary<string, LauncherVerdict>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var recipes = ModeDecider.LoadRecipes();
            foreach (var s in statuses)
            {
                result[s.Launcher.Name] = ModeDecider.Decide(s.Launcher, inImage, recipes, s.Folder);
            }
        }
        catch
        {
            // Вердикт — подсказка: его поломка не должна прятать таблицу лаунчеров.
        }

        return result;
    }

    private void ReselectPlatform(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        foreach (ListViewItem row in _platformList.Items)
        {
            if (row.Tag is LauncherStatus s && string.Equals(s.Launcher.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                row.Selected = true;
                break;
            }
        }
    }

    private void ScanPlatforms()
    {
        var inImage = LaunchersInImage;
        Task.Run(() =>
        {
            var statuses = LauncherCatalog.DetectAll();
            return (statuses, verdicts: ComputeVerdicts(statuses, inImage));
        }).ContinueWith(task =>
        {
            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }

            try
            {
                if (task.IsFaulted)
                {
                    Append("ОШИБКА скана платформ: " + task.Exception?.GetBaseException().Message);
                    return;
                }

                BeginInvoke(() =>
                {
                    _platformsBound = task.Result.statuses.ToList();
                    _platformVerdicts = task.Result.verdicts;

                    // Запоминаем ИМЯ выбранного лаунчера, а не номер строки: после
                    // пересборки списка номер указывает на другой лаунчер. И перестраиваем
                    // через ApplyPlatformFilter — иначе скан возвращал в таблицу все 18
                    // лаунчеров при непустом поле фильтра, и окно противоречило само себе.
                    var selectedName = SelectedPlatform()?.Launcher.Name;
                    ApplyPlatformFilter();

                    if (!string.IsNullOrEmpty(selectedName))
                    {
                        foreach (ListViewItem row in _platformList.Items)
                        {
                            if (row.Tag is LauncherStatus s &&
                                string.Equals(s.Launcher.Name, selectedName, StringComparison.OrdinalIgnoreCase))
                            {
                                row.Selected = true;
                                break;
                            }
                        }
                    }

                    var found = _platformsBound.Count(s => s.Installed);
                    // Те же цифры показываем в карточке «Состояние» — раньше они жили только
                    // одной строкой в журнале и через минуту уезжали вверх за экран.
                    _platformsKnown = _platformsBound.Count;
                    _platformsFoundHere = found;
                    UpdateStatusCard();
                    // Пишем в журнал только ПЕРЕМЕНУ. Скан идёт при каждом входе на вкладку
                    // «Создать», и реальный журнал смены на треть состоял из одной и той же
                    // строки «всего 18, найдено 6» — нужные строки тонули в повторах.
                    var summary = $"Платформы: всего {_platformsBound.Count}, найдено на этом ПК — {found}.";
                    if (summary != _lastPlatformSummary)
                    {
                        _lastPlatformSummary = summary;
                        Append(summary);
                    }
                });
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        });
    }

    private LauncherStatus? SelectedPlatform()
    {
        // Берём элемент из самой строки: при активном фильтре номер строки НЕ равен номеру
        // в полном списке, и выбор «съезжал» на соседний лаунчер.
        return _platformList.SelectedItems.Count > 0
            ? _platformList.SelectedItems[0].Tag as LauncherStatus
            : null;
    }

    private void PlatformFindAndBuild()
    {
        var status = SelectedPlatform();
        if (status is null)
        {
            Warn("Выберите платформу в списке.");
            return;
        }

        // Вердикт режима ДО сборки. Пакет не нужен (none) — в сборку не подставляем, а говорим,
        // что делать: ярлык и путь библиотеки. Режим зависит от того, стоят ли лаунчеры в образе,
        // поэтому, если ответа ещё нет и от него что-то меняется, спрашиваем один раз.
        var verdict = _platformVerdicts.GetValueOrDefault(status.Launcher.Name);
        if (verdict is not null && verdict.Recommended != LauncherMode.Full && !verdict.IsPortableNow &&
            verdict.Placement != LauncherPlacement.GameDisk && LaunchersInImage == InImageAnswer.Unknown &&
            !_inImageAsked)
        {
            // «Не знаю» не переспрашиваем на каждый клик: один раз за запуск, дальше — кнопка «Образ C:».
            _inImageAsked = true;
            AskLaunchersInImage();
            verdict = _platformVerdicts.GetValueOrDefault(status.Launcher.Name) ?? verdict;
        }

        if (verdict is not null && (verdict.Recommended != LauncherMode.Full || verdict.IsPortableNow))
        {
            foreach (var line in ModeDecider.Describe(verdict))
            {
                Append(line);
            }
        }

        if (verdict is { Effective: LauncherMode.None })
        {
            var skip = true;
            if (verdict.NeedsConfirm)
            {
                // Правило «сначала проверь откат»: непроверенный none молча не принимаем —
                // первый же клиент может увидеть пустую библиотеку.
                skip = DarkDialog.Show(this,
                    $"«{status.Launcher.Name}»: режим «пакет не нужен» не проверен на откате — это гипотеза.\n\n" +
                    verdict.Reason + "\n\n" +
                    "Да — пакет не собирать, сделать ярлык (проверьте откат на одном ПК).\n" +
                    "Нет — собрать полный портабл, как раньше.",
                    "Пакет не нужен?", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
            }

            if (skip)
            {
                _mainFolder.Clear();
                Append($"«{status.Launcher.Name}»: пакет не собираем. " + string.Join(" ", verdict.Advice));
                Toast(ToastKind.Info, $"{status.Launcher.Name}: пакет не нужен", "Ярлык и путь библиотеки — в журнале.");
                return;
            }

            Append($"«{status.Launcher.Name}»: оператор выбрал полный портабл вместо непроверенного режима без пакета.");
        }

        if (status.Installed)
        {
            _appName.Text = status.Launcher.Name;
            _mainFolder.Text = status.Folder!;
            SelectTab(0);
            Append($"Подставлено: «{status.Launcher.Name}», источник {status.Folder}. Укажите «Куда собрать» и нажмите сборку из готовой папки.");
        }
        else
        {
            // Имя раньше подставлялось ДО проверки, а путь оставался от прошлого лаунчера:
            // получалась смесь «имя нового + папка старого», кнопка сборки оставалась активной
            // (её гейт смотрит только на существование папки), и пакет собирался из чужой
            // папки под чужим именем. Поэтому здесь поля не трогаем вовсе, а старый путь чистим.
            _mainFolder.Clear();
            SelectTab(0);
            Append($"«{status.Launcher.Name}» не найден в типовых папках. Укажите папку программы вручную в карточке «Б · Уже установлено» и впишите название пакета.");
        }

        // Особенности лаунчера (аккаунт, службы, античит, самообновление) — до сборки, а не
        // после того, как пакет не взлетел на клиенте.
        if (!string.IsNullOrWhiteSpace(status.Launcher.Notes))
        {
            Append($"Важно про «{status.Launcher.Name}»: {status.Launcher.Notes}");
        }
    }

    private static TableLayoutPanel NewGrid(int columns, int rows)
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = columns,
            RowCount = rows,
            BackColor = Surface,
            Padding = new Padding(2)
        };

        for (var i = 0; i < rows; i++)
        {
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, i == rows - 1 ? 72 : 44));
        }

        return grid;
    }

    private static Control Card(string title, Control content)
    {
        var card = new CardPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Surface,
            Padding = new Padding(16),
            Margin = new Padding(0, 0, 10, 12)
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Surface
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(new Label
        {
            Text = title,
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI Semibold", 11.5F),
            ForeColor = TextPrimary,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);
        content.Dock = DockStyle.Fill;
        layout.Controls.Add(content, 0, 1);
        card.Controls.Add(layout);
        return card;
    }


    // Подпись группы действий (макет v3): название + пояснение под ним, цветная точка слева.
    // Оператор должен видеть «безопасно/необратимо» ДО того, как потянулся к кнопке.
    private static Control SafetyLabel(string title, string subtitle, Color marker)
    {
        var host = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = new Padding(0, 6, 0, 0) };
        host.Controls.Add(new Label
        {
            Text = subtitle,
            Dock = DockStyle.Top,
            Height = 16,
            ForeColor = TextFaint,
            Font = new Font("Segoe UI", 7.5F),
            TextAlign = ContentAlignment.TopLeft
        });
        host.Controls.Add(new Label
        {
            Text = "●  " + title,
            Dock = DockStyle.Top,
            Height = 20,
            ForeColor = marker,
            Font = new Font("Segoe UI Semibold", 9F),
            TextAlign = ContentAlignment.TopLeft
        });
        return host;
    }

    // Поле с подписью НАД ним (макет v3). Раньше подписи стояли слева и съедали 120–150px
    // ширины у самого поля — из-за этого placeholder'ы обрезались на всех вкладках сразу
    // (замер этапа 1: «Главная папка программы…» просила 400px при 289 доступных).
    private static Control FieldColumn(string caption, Control field, Control? trailing = null)
    {
        var host = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 12, 0)
        };
        host.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
        host.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        host.Controls.Add(new Label
        {
            Text = caption,
            Dock = DockStyle.Fill,
            ForeColor = TextMuted,
            Font = new Font("Segoe UI", 9F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);

        if (trailing is null)
        {
            field.Dock = DockStyle.Fill;
            field.Margin = new Padding(0, 0, 0, 4);
            host.Controls.Add(field, 0, 1);
            return host;
        }

        // Поле + кнопка «Выбрать» в один ряд: кнопка фиксированная, поле резиновое.
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, trailing.Width + 8));
        field.Dock = DockStyle.Fill;
        field.Margin = new Padding(0, 0, 8, 0);
        trailing.Dock = DockStyle.Fill;
        trailing.Margin = new Padding(0);
        row.Controls.Add(field, 0, 1 - 1);
        row.Controls.Add(trailing, 1, 0);
        host.Controls.Add(row, 0, 1);
        return host;
    }

    // Ряд кнопок слева направо с одинаковыми отступами. Кнопки сохраняют свою ширину:
    // FlowLayoutPanel не растягивает их до одинаковых, а именно ширина по тексту и нужна.
    private static FlowLayoutPanel ButtonRow(params Control[] buttons)
    {
        var row = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,   // на узком окне ряд переносится, а не уезжает за край
            AutoSize = false,
            BackColor = Color.Transparent
        };
        foreach (var b in buttons)
        {
            b.Margin = new Padding(0, 0, 8, 6);
            row.Controls.Add(b);
        }

        return row;
    }

    // Кнопки равной ширины в одну строку. В отличие от ButtonRow (поток) сетка СЖИМАЕТ
    // кнопки вместе с карточкой, поэтому на узком окне ряд не переносится и не вылезает.
    private static Control ButtonGrid(params Control[] buttons)
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = buttons.Length,
            RowCount = 1,
            BackColor = Color.Transparent
        };
        for (var i = 0; i < buttons.Length; i++)
        {
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / buttons.Length));
            buttons[i].Dock = DockStyle.Fill;
            buttons[i].Margin = new Padding(i == 0 ? 0 : 4, 0, i == buttons.Length - 1 ? 0 : 4, 6);
            grid.Controls.Add(buttons[i], i, 0);
        }

        return grid;
    }

    // Пустое состояние (макет v3): вместо пустой чёрной дыры — что это и что сделать.
    // Пустое состояние по макету (ops\design-canvas\Empty.dc.html): иконка в плитке,
    // заголовок, объяснение и — главное — кнопка следующего шага. Без неё пустой экран
    // сообщает о проблеме, но не говорит, что нажать.
    private Control EmptyState(string title, string hint, string glyph = "package",
        string? actionText = null, string? actionGlyph = null, Action? action = null,
        Func<bool>? canRun = null)
    {
        var host = new Panel { Dock = DockStyle.Fill, BackColor = Bg, Padding = new Padding(28) };
        var box = new DashedPanel { Dock = DockStyle.Fill, BackColor = Bg };

        var text = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            BackColor = Color.Transparent
        };
        text.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        text.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));  // плитка с иконкой
        text.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));  // заголовок
        text.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));  // пояснение
        text.RowStyles.Add(new RowStyle(SizeType.Percent, 50));   // кнопка + воздух

        var tileHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };
        var tile = new DesignKit.IconTile
        {
            Kind = glyph,
            Tint = DisabledText,
            TileColor = CardGradBottom,
            Radius = 15,
            Weight = 1.7f,
            Size = new Size(56, 56)
        };
        tileHost.Resize += (_, _) => tile.Left = Math.Max(0, (tileHost.Width - tile.Width) / 2);
        tileHost.Controls.Add(tile);
        text.Controls.Add(tileHost, 0, 1);

        text.Controls.Add(new Label
        {
            Text = title,
            Dock = DockStyle.Fill,
            ForeColor = TextPrimary,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI Semibold", 11F),
            TextAlign = ContentAlignment.MiddleCenter
        }, 0, 2);

        text.Controls.Add(new Label
        {
            Text = hint,
            Dock = DockStyle.Fill,
            ForeColor = TextDim,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 9F),
            TextAlign = ContentAlignment.TopCenter
        }, 0, 3);

        if (actionText is not null && action is not null)
        {
            var buttonHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };
            var button = MainButton(actionGlyph is null ? actionText : "      " + actionText);
            button.Height = 38;
            button.Radius = 10;
            button.Width = TextRenderer.MeasureText(button.Text, button.Font).Width + 30;
            button.Top = 6;
            if (actionGlyph is not null)
            {
                button.Glyph = actionGlyph;
                button.GlyphColor = OnAccent;
            }

            button.Click += (_, _) => action();
            // Кнопка пустого состояния подчиняется тому же предусловию, что и её двойник
            // в шапке карточки: иначе единственная активная кнопка на пустом экране
            // отвечала бы отказом.
            if (canRun is not null) { Gate(button, canRun); }

            buttonHost.Resize += (_, _) => button.Left = Math.Max(0, (buttonHost.Width - button.Width) / 2);
            buttonHost.Controls.Add(button);
            text.Controls.Add(buttonHost, 0, 4);
        }

        box.Controls.Add(text);
        host.Controls.Add(box);
        return host;
    }

    // Пунктирная рамка пустого состояния: сплошная читалась как «тут таблица, но пустая»,
    // пунктир сразу говорит «сюда ещё ничего не добавили».
    private sealed class DashedPanel : Panel
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(Border, 1.2f) { DashStyle = DashStyle.Dash };
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    // Тёмная шапка таблицы: системная рисуется светлой и рвёт тёмную тему.
    private void DrawDarkHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
    {
        using var back = new SolidBrush(Bg);
        e.Graphics.FillRectangle(back, e.Bounds);
        using var fore = new SolidBrush(TextFaint);
        using var font = new Font("Segoe UI", 8F, FontStyle.Bold);
        using var align = e.Header?.TextAlign == HorizontalAlignment.Right
            ? new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center }
            : new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
        e.Graphics.DrawString(e.Header?.Text ?? "", font, fore, Rectangle.Inflate(e.Bounds, -8, 0), align);
    }

    private static Label Label(string text)
    {
        return new Label
        {
            Text = text,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI Semibold", 9.5F),
            ForeColor = TextMuted
        };
    }

    private static RoundedButton SmallButton(string text)
    {
        return new RoundedButton
        {
            Text = text,
            Width = 42,
            Height = 30,
            Dock = DockStyle.Fill,
            Radius = 7,
            BackColor = Surface2,
            HoverBackColor = Border,
            ForeColor = TextPrimary,
            BorderColor = Border,
            HoverBorderColor = Accent,
            BorderThickness = 1f,
            Font = new Font("Segoe UI", 10F)
        };
    }

    // Спокойный терракот вместо неонового Accent: рядовые действия («Проверить
    // пакет», «Открыть папку» и т.п.) не должны кричать. Яркий Accent оставлен
    // главной CTA (MagicButton) и активной вкладке.
    private static readonly Color MainBtn = Accent;                           // в 2.0 главная кнопка — чистый акцент
    // Ховер главной кнопки — на полшага светлее, а не до бледного #ff9662: в паре с бликом
    // кнопка под курсором выцветала почти в бежевый и читалась как «вспышка».
    private static readonly Color MainBtnHover = Color.FromArgb(255, 136, 76);

    private static RoundedButton MainButton(string text)
    {
        return new RoundedButton
        {
            Text = text,
            Width = 112,
            Height = 34,
            Radius = 8,
            Margin = new Padding(4, 3, 4, 3),
            BackColor = MainBtn,
            HoverBackColor = MainBtnHover,
            ForeColor = OnAccent,
            Shine = true,
            Font = new Font("Segoe UI Semibold", 9.5F)
        };
    }

    private static RoundedButton SecondaryButton(string text)
    {
        return new RoundedButton
        {
            Text = text,
            Width = 112,
            Height = 34,
            Radius = 8,
            Margin = new Padding(4, 3, 4, 3),
            // Макет 2.0: вторичная кнопка тёмная (card2) с рамкой; под курсором рамка и
            // текст окрашиваются акцентом, а фон почти не меняется — так не спорит с главной.
            BackColor = Surface2,
            HoverBackColor = DesignKit.Blend(Accent, Surface2, 0.07),
            ForeColor = TextPrimary,
            HoverForeColor = Accent,
            BorderColor = Border,
            HoverBorderColor = Accent,
            BorderThickness = 1f,
            Font = new Font("Segoe UI Semibold", 9.5F)
        };
    }

    private static RoundedButton MagicButton(string text)
    {
        return new RoundedButton
        {
            Text = text,
            // 60px + шрифт 11pt: длинные тексты («Шаг 1 — снимок и запустить
            // установщик») влезают в строку без обрезки в «…» на узком окне.
            Height = 60,
            Dock = DockStyle.Fill,
            Radius = 10,
            Margin = new Padding(2, 6, 2, 4),
            BackColor = Accent,
            HoverBackColor = Accent2,
            ForeColor = OnAccent,
            Shine = true,
            Multiline = true,
            Font = new Font("Segoe UI Semibold", 11F)
        };
    }

    // Отрисовка строки списка сборок: и в закрытом поле, и в выпадающем списке.
    private void DrawBuildsItem(object? sender, DrawItemEventArgs e)
    {
        if (sender is not ComboBox box)
        {
            return;
        }

        var selected = (e.State & DrawItemState.Selected) != 0;
        using (var back = new SolidBrush(selected ? Surface : Surface2))
        {
            e.Graphics.FillRectangle(back, e.Bounds);
        }

        var text = e.Index >= 0 && e.Index < box.Items.Count ? box.Items[e.Index]?.ToString() ?? "" : "";
        var textRect = Rectangle.Inflate(e.Bounds, -6, 0);
        TextRenderer.DrawText(e.Graphics, text, box.Font, textRect, TextPrimary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private static Control Fill(TextBox box)
    {
        // Своя рамка вместо системной. BorderStyle.FixedSingle WinForms рисует серым #646464 —
        // замер показал его на всех полях: на фоне карточки (#25252d) это выглядело светлой
        // окантовкой, чужой в палитре (наш Border — #4a4952). Цвет системной рамки не
        // настраивается, поэтому поле кладём в панель-рамку и красим её сами.
        // Панель-рамку вокруг поля пробовал — она ломает раскладку (визуальный тест дал
        // 51 расхождение), поэтому контрол остаётся тем же, просто без системной рамки:
        // поле и так видно, оно светлее карточки (#2c2c35 против #25252d).
        box.Dock = DockStyle.Fill;
        box.BorderStyle = BorderStyle.None;
        box.Font = new Font("Segoe UI", 10F);
        box.BackColor = Surface2;
        box.ForeColor = TextPrimary;

        // Внутренние отступы текста: без системной рамки буквы прилипают к краю поля.
        // Padding у TextBox не работает — это делается сообщением EM_SETMARGINS.
        box.HandleCreated += (_, _) => SetTextBoxMargins(box, 7, 7);
        // WM_SETFONT сбрасывает поля обратно в «по шрифту» (≈1 px): масштабирование формы
        // под DPI и любая смена шрифта после создания ручки стирали отступ, и текст —
        // включая подсказку «напр. Steam» — прилипал к левой кромке рамки (снимок 2026-12-12).
        box.FontChanged += (_, _) => { if (box.IsHandleCreated) { SetTextBoxMargins(box, 7, 7); } };
        box.SizeChanged += (_, _) => { if (box.IsHandleCreated) { SetTextBoxMargins(box, 7, 7); } };
        if (box.IsHandleCreated)
        {
            SetTextBoxMargins(box, 7, 7);
        }

        DecorateField(box);
        return box;
    }

    private const int EmSetMargins = 0xD3;
    private const int EcLeftMargin = 0x1;
    private const int EcRightMargin = 0x2;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private static void SetTextBoxMargins(TextBox box, int left, int right)
    {
        try
        {
            SendMessage(box.Handle, EmSetMargins, EcLeftMargin | EcRightMargin,
                (IntPtr)((right << 16) | (left & 0xFFFF)));
        }
        catch
        {
            // не критично: без отступов текст просто прижмётся к краю поля
        }
    }

    private Button NavButton(string text, int tabIndex, string glyph, string hotkey)
    {
        // Пункт меню макета 2.0: иконка + название, в покое без подложки. Номер режима
        // убран из кнопки в подсказку вместе с горячей клавишей — в макете меню чистое.
        var button = new RoundedButton
        {
            Text = text,
            Glyph = glyph,
            GlyphLeft = 14f,
            GlyphSize = 18f,
            GlyphWeight = 2f,
            Width = 214,
            Height = 42,
            Tag = tabIndex,
            Radius = 8,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(42, 0, 2, 0),
            Margin = new Padding(0, 0, 0, 4),
            BackColor = ControlBg,
            HoverBackColor = ControlHover,
            EraseColor = HeaderBg,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI Semibold", 9.5F)
        };
        _tips.SetToolTip(button, $"{text} — Ctrl+{hotkey}");
        button.Click += (_, _) => SelectTab(tabIndex);
        _navButtons.Add(button);
        return button;
    }

    private static Control StatusPill(string title, string text, Color marker)
    {
        // Ширину считаем по РЕАЛЬНОМУ измерению текста текущим шрифтом, а не по
        // «len*8» — та формула не знала про DPI и резала текст на 125/150%.
        var pill = new PillChip(text, marker)
        {
            Title = title,
            AutoFit = true
        };
        pill.FitWidth();
        return pill;
    }

    // Пилюля состояния макета 2.0: одна строка — цветная точка и значение. Подпись
    // («Игровой диск», «Права») ушла в подсказку: значения в шапке и так говорящие
    // («admin», «D: 812 ГБ свободно»), а двухэтажные пилюли съедали высоту шапки.
    private sealed class PillChip : Control
    {
        private Color _marker;
        private float _spin;
        private System.Windows.Forms.Timer? _spinTimer;

        public Color Marker
        {
            get => _marker;
            set { _marker = value; Invalidate(); }
        }

        public bool AutoFit { get; set; }

        // Подпись состояния — для подсказок и доступности; на самой пилюле не рисуется.
        public string Title { get; set; } = "";

        // Акцентная пилюля («работаю…»): рамка и текст цвета маркера, вместо точки спиннер.
        public bool Accented { get; set; }

        public void FitWidth()
        {
            var value = TextRenderer.MeasureText(Text, Font).Width;
            Width = Math.Max(60, value + 36);
            Parent?.PerformLayout();
        }

        public PillChip(string text, Color marker)
        {
            _marker = marker;
            Text = text;
            Height = 30;
            Margin = new Padding(8, 0, 0, 0);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Font = new Font("Segoe UI Semibold", 8.5F);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Accented) { return; }

            if (Visible)
            {
                _spinTimer ??= new System.Windows.Forms.Timer { Interval = 40 };
                _spinTimer.Tick -= SpinTick;
                _spinTimer.Tick += SpinTick;
                _spinTimer.Start();
            }
            else
            {
                _spinTimer?.Stop();
            }
        }

        private void SpinTick(object? sender, EventArgs e)
        {
            _spin = (_spin + 18f) % 360f;
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _spinTimer?.Dispose(); }
            base.Dispose(disposing);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            if (AutoFit)
            {
                FitWidth();
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Фон под скруглением — цвет шапки (пилюли живут только в ней).
            using (var erase = new SolidBrush(HeaderBg))
            {
                g.FillRectangle(erase, ClientRectangle);
            }

            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using var path = RoundedRect(rect, Height / 2);
            var baseFill = Accented ? DesignKit.Blend(_marker, Surface2, 0.14) : Surface2;
            using (var fill = SmoothGradient(rect, Lift(baseFill, 0.05f), Sink(baseFill, 0.06f)))
            {
                g.FillPath(fill, path);
            }

            BevelEdge(g, path, rect, Accented ? _marker : Border);

            if (Accented)
            {
                using var arc = new Pen(_marker, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(arc, 11, (Height - 12) / 2f, 12, 12, _spin, 270);
            }
            else
            {
                const int dot = 8;
                var cy = (Height - dot) / 2f;
                // Светодиод: ореол + шарик с бликом.
                RadialGlow(g, new RectangleF(12 - 5, cy - 5, dot + 10, dot + 10), _marker, 90);
                using (var brush = new SolidBrush(_marker))
                {
                    g.FillEllipse(brush, 12, cy, dot, dot);
                }

                using var spec = new SolidBrush(Color.FromArgb(150, 255, 255, 255));
                g.FillEllipse(spec, 12 + 1.6f, cy + 1.2f, 3f, 2.4f);
            }

            var textRect = new Rectangle(Accented ? 28 : 26, 0, Width - 30, Height);
            TextRenderer.DrawText(g, Text, Font, textRect, Accented ? _marker : TextPrimary,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    private Control BuildStatusCard()
    {
        var card = new CardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14, 10, 10, 8),
            // Правый отступ 4px: без него карточка на пиксели шире колонки сайдбара и
            // её правая кромка срезается рамкой панели.
            Margin = new Padding(0, 8, 4, 0),
            AutoSize = false
        };
        _statusLabel = new StatsLabel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            ForeColor = TextMuted,
            Font = new Font("Segoe UI", 9F),
            // TopLeft + AutoEllipsis: длинный текст при MiddleLeft переносился
            // на несколько строк и центрирование резало его сверху И снизу.
            AutoEllipsis = true,
            TextAlign = ContentAlignment.TopLeft
        };
        UpdateStatusCard();
        card.Controls.Add(_statusLabel);
        return card;
    }

    private void UpdateStatusCard()
    {
        if (_statusLabel is null)
        {
            return;
        }

        // Карточка «Состояние» как в макете: заголовок + счётчики. Раньше было две строки и
        // огромная пустота под ними — сайдбар выглядел недоделанным. «Рецептов» из макета
        // сознательно НЕ добавлен: подсистема рецептов вырезана, счётчик показывал бы ноль
        // от несуществующей функции.
        _statusLabel.Text =
            "Состояние: " + (IsCurrentProcessAdministrator() ? "готово" : "нужен admin") + Environment.NewLine +
            Environment.NewLine +
            "Пакетов в каталоге       " + _catalogAll.Count + Environment.NewLine +
            "Платформ известно        " + _platformsKnown + Environment.NewLine +
            "Найдено на этом ПК       " + _platformsFoundHere;
    }

    // «Состояние» в сайдбаре: строки «ключ — число». Раньше числа выравнивались пробелами,
    // а в пропорциональном шрифте 6 / 37 / 13 вставали лесенкой. Теперь ключ слева, число
    // справа светлее — колонка цифр ровная при любом DPI. Text остаётся тем же (его читают
    // самотест и подсказки), меняется только отрисовка.
    private sealed class StatsLabel : Label
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            var lines = Text.Split(Environment.NewLine);
            var y = Padding.Top;
            var lineHeight = Font.Height + 4;
            using var strong = new Font(Font, FontStyle.Bold);
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd();
                var row = new Rectangle(0, y, Width - 4, lineHeight);
                var split = line.LastIndexOf("  ", StringComparison.Ordinal);
                if (split > 0)
                {
                    TextRenderer.DrawText(e.Graphics, line[..split].TrimEnd(), Font, row, ForeColor,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                    TextRenderer.DrawText(e.Graphics, line[split..].Trim(), strong, row, TextPrimary,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                }
                else if (line.Length > 0)
                {
                    TextRenderer.DrawText(e.Graphics, line, Font, row, TextPrimary,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                }

                y += line.Length == 0 ? lineHeight / 2 : lineHeight;
            }
        }
    }

    private SlideHighlight? _navSlide;
    private SlideHighlight? _filterSlide;

    private void SelectTab(int index)
    {
        if (_tabs is null || index < 0 || index >= _tabs.TabPages.Count)
        {
            return;
        }

        if (_tabs.SelectedIndex == index)
        {
            UpdateNavigation();
            return;
        }

        // Старая страница растворяется поверх новой (Form1.Motion.cs).
        var tabs = _tabs;
        CrossfadeTo(tabs.Parent ?? tabs, () => tabs.SelectedIndex = index);
        UpdateNavigation();
    }

    private void UpdateNavigation()
    {
        if (_tabs is null)
        {
            return;
        }

        foreach (var button in _navButtons)
        {
            var index = button.Tag is int value ? value : -1;
            var active = index == _tabs.SelectedIndex;
            // Активный пункт: мягкая оранжевая подложка (accsoft), акцентный текст и
            // полоска слева. Прежняя сплошная оранжевая плитка с бликом была самым ярким
            // пятном окна и спорила с главными кнопками действий.
            button.ForeColor = active ? Accent : TextPrimary;
            if (button is RoundedButton rounded)
            {
                // Подложку активного пункта рисует скользящее выделение (_navSlide), сама
                // кнопка прозрачна: под курсором у неактивной проступает лёгкий ховер.
                rounded.BackColor = Color.FromArgb(0, ControlHover);
                rounded.HoverBackColor = active ? Color.FromArgb(0, ControlHover) : ControlHover;
                rounded.Indicator = Color.Empty;
                rounded.Invalidate();
                if (active)
                {
                    _navSlide?.MoveTo(rounded, AccentSoft, animate: true);
                }
            }
        }
    }

    private void ScanPackageCatalog(bool verbose)
    {
        // Папки поиска — добавленные админом + разумные дефолты. Скан внутри них в фоне.
        var roots = BuildCatalogRoots();
        Task.Run(() => PackageCatalog.FindDetailed(roots)).ContinueWith(task =>
        {
            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }

            try
            {
                if (task.IsFaulted)
                {
                    Append("ОШИБКА сканирования каталога: " + task.Exception?.GetBaseException().Message);
                    return;
                }

                BeginInvoke(() =>
                {
                    _catalogAll.Clear();
                    _catalogAll.AddRange(task.Result.Found);
                    ApplyCatalogFilter();
                    StartCatalogSizeScan(new List<string>(_catalogAll));

                    UpdateStatusCard();
                    if (verbose)
                    {
                        Append($"Каталог обновлён. Найдено пакетов: {_catalogAll.Count}." +
                            (_packageCatalog.Items.Count != _catalogAll.Count
                                ? $" Показано по фильтру: {_packageCatalog.Items.Count}."
                                : ""));
                    }

                    // Об обрыве говорим всегда, даже в тихом режиме: молчаливо урезанный
                    // список читается как «это всё, что есть».
                    if (task.Result.Truncated)
                    {
                        Warn("Скан прерван по лимиту просмотренных папок — показаны НЕ все пакеты. " +
                             "Уберите слишком большую папку поиска или добавляйте папки поточнее (например D:\\Programs, а не весь диск).");
                    }
                });
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { } // окно закрылось между проверкой и Invoke
        });
    }

    private List<string> BuildCatalogRoots() => PackageCatalog.OperatorRoots(_settings);

    // Health-check всех пакетов каталога разом (read-only). Тяжёлую проверку
    // (обход дисков) делаем в фоне, в UI — только сводка.
    private void VerifyAllCatalogPackages()
    {
        // Берём ВЕСЬ каталог, а не видимые строки. Раньше при активном фильтре проверялись
        // только совпавшие пакеты, а итог рапортовал «Все пакеты целы» — оператор считал
        // библиотеку здоровой, хотя большинство пакетов никто не смотрел.
        var paths = _catalogAll
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
        {
            Warn("Каталог пуст — сначала «Сканировать» или «Добавить папку».");
            return;
        }

        Append($"⏳ Проверяю все пакеты каталога: {paths.Count}…");
        var marks = new Dictionary<string, (PackageState State, int Errors)>(StringComparer.OrdinalIgnoreCase);
        RunBusy<(int Ok, int Bad)>(
            () =>
            {
                var ok = 0; var bad = 0;
                foreach (var p in paths)
                {
                    var name = Path.GetFileName(p.TrimEnd('\\'));
                    try
                    {
                        var report = PackageVerifier.Verify(p);
                        marks[p] = (report.State, report.ErrorCount);
                        switch (report.State)
                        {
                            case PackageState.Broken:
                                bad++;
                                Append($"  ✖ {name}: ПРОБЛЕМЫ ({report.ErrorCount})");
                                foreach (var i in report.Issues.Where(i => i.Severity.Equals("error", StringComparison.OrdinalIgnoreCase)).Take(4))
                                {
                                    Append($"      {i.Code}: {i.Message}");
                                }

                                break;
                            case PackageState.NotApplied:
                                ok++;
                                Append($"  … {name}: цел, но на этом ПК не применён");
                                break;
                            default:
                                ok++;
                                Append($"  ✔ {name}: OK");
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        bad++;
                        marks[p] = (PackageState.Broken, 1);
                        Append($"  ✖ {name}: {ex.Message}");
                    }
                }

                return (ok, bad);
            },
            res =>
            {
                foreach (var (path, mark) in marks)
                {
                    MarkCatalogPackage(path, mark.State, mark.Errors);
                }

                _settings.Save();
                ApplyCatalogFilter();   // перерисовать колонки «Проверен» и «Состояние»
                Append(res.Bad == 0
                    ? $"✅ Все пакеты целы: {res.Ok}/{paths.Count} (непримененные тоже считаются целыми)."
                    : $"⚠️ Итог: целых {res.Ok}, с настоящими проблемами {res.Bad} из {paths.Count}.");
            });
    }

    private bool OpenSelectedCatalogPackage()
    {
        if (_packageCatalog.SelectedItems.Count == 0 ||
            _packageCatalog.SelectedItems[0].Tag is not string packagePath)
        {
            Append("Каталог: сначала выберите пакет.");
            return false;
        }

        _packageFolder.Text = packagePath;
        LoadPackage();
        SelectTab(1);
        // Открытие удалось только если конфиг реально загрузился: иначе «Проверить»
        // отработал бы по ПРЕДЫДУЩЕМУ открытому пакету и дал вердикт не о том.
        return _config is not null;
    }

    private void WireDropTarget(Control control)
    {
        control.AllowDrop = true;
        control.DragEnter += (_, args) =>
        {
            if (args.Data?.GetDataPresent(DataFormats.FileDrop) == true)
            {
                args.Effect = DragDropEffects.Copy;
            }
        };
        control.DragDrop += (_, args) =>
        {
            if (args.Data?.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                HandleDroppedPath(files[0]);
            }
        };
    }

    private void HandleDroppedPath(string path)
    {
        if (Directory.Exists(path))
        {
            if (ConfigStore.HasHiddenManifest(path) || File.Exists(Path.Combine(path, "profiles.json")))
            {
                _packageFolder.Text = path;
                LoadPackage();
                SelectTab(1);
                return;
            }

            _mainFolder.Text = path;
            if (string.IsNullOrWhiteSpace(_appName.Text))
            {
                _appName.Text = new DirectoryInfo(path).Name;
            }

            Append("Папка добавлена как источник: " + path);
            SelectTab(0);
            return;
        }

        if (!File.Exists(path))
        {
            return;
        }

        var extension = Path.GetExtension(path);
        if (!extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".msi", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _installerPath.Text = path;
        if (string.IsNullOrWhiteSpace(_appName.Text))
        {
            _appName.Text = Path.GetFileNameWithoutExtension(path);
        }

        Append("Установщик добавлен: " + path);
        SelectTab(0);
    }

    private static bool IsCurrentProcessAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static readonly int[] IconSizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };

    private static Icon CreateAppIcon()
    {
        using var stream = new MemoryStream();
        WriteIco(stream, IconSizes);
        stream.Position = 0;
        return new Icon(stream);
    }

    // Сборка многоразмерного ICO: каждый размер рисуется отдельно (16×16 остаётся
    // чётким, а не мутным даунскейлом). Формат кадра ГИБРИДНЫЙ:
    //   • <256 — классический 32bpp BMP/DIB. Его корректно рисуют ВСЕ контексты
    //     Windows: проводник (мелкие/крупные), диалог «Свойства», панель задач,
    //     Alt-Tab. Раньше эти кадры были PNG-in-ICO — часть декодеров шелла рисовала
    //     их мусором, отсюда «битый» лого в Свойствах и мелких видах.
    //   • 256 — PNG (стандарт для крупного размера, компактно, поддержан везде).
    private static void WriteIco(Stream output, int[] sizes)
    {
        var frames = new List<byte[]>(sizes.Length);
        foreach (var size in sizes)
        {
            using var bitmap = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                DrawLogo(graphics, new Rectangle(0, 0, size, size));
            }

            if (size >= 256)
            {
                using var ms = new MemoryStream();
                bitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                frames.Add(ms.ToArray());
            }
            else
            {
                frames.Add(BuildDibFrame(bitmap));
            }
        }

        using var writer = new BinaryWriter(output, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write((ushort)0);            // reserved
        writer.Write((ushort)1);            // type = icon
        writer.Write((ushort)sizes.Length); // image count

        var offset = 6 + 16 * sizes.Length; // после ICONDIR + всех ICONDIRENTRY
        for (var i = 0; i < sizes.Length; i++)
        {
            var size = sizes[i];
            writer.Write((byte)(size >= 256 ? 0 : size)); // width (0 = 256)
            writer.Write((byte)(size >= 256 ? 0 : size)); // height
            writer.Write((byte)0);   // palette
            writer.Write((byte)0);   // reserved
            writer.Write((ushort)1); // color planes
            writer.Write((ushort)32);// bits per pixel
            writer.Write(frames[i].Length);
            writer.Write(offset);
            offset += frames[i].Length;
        }

        foreach (var frame in frames)
        {
            writer.Write(frame);
        }
    }

    // 32bpp BMP/DIB-кадр иконки: BITMAPINFOHEADER (biHeight = 2×size под XOR+AND),
    // далее пиксели BGRA СНИЗУ-ВВЕРХ, далее 1bpp AND-маска (нули = «брать пиксель»,
    // прозрачность углов берётся из альфа-канала). Это формат, который понимают все
    // контексты Windows без исключений.
    private static byte[] BuildDibFrame(Bitmap bitmap)
    {
        var size = bitmap.Width;
        var stride = size * 4;
        var xor = new byte[stride * size];

        var data = bitmap.LockBits(
            new Rectangle(0, 0, size, size),
            System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var rowBuf = new byte[Math.Abs(data.Stride)];
            for (var y = 0; y < size; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(
                    data.Scan0 + y * data.Stride, rowBuf, 0, stride);
                // Bitmap идёт сверху-вниз, DIB — снизу-вверх: строка y -> (size-1-y).
                Buffer.BlockCopy(rowBuf, 0, xor, (size - 1 - y) * stride, stride);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        var maskRowBytes = ((size + 31) / 32) * 4; // 1bpp, выравнивание строки на 4 байта
        var andSize = maskRowBytes * size;

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(40);                    // biSize (BITMAPINFOHEADER)
        w.Write(size);                  // biWidth
        w.Write(size * 2);              // biHeight = XOR + AND
        w.Write((ushort)1);             // biPlanes
        w.Write((ushort)32);            // biBitCount
        w.Write(0);                     // biCompression = BI_RGB
        w.Write(xor.Length + andSize);  // biSizeImage
        w.Write(0); w.Write(0);         // biXPelsPerMeter / biYPelsPerMeter
        w.Write(0); w.Write(0);         // biClrUsed / biClrImportant
        w.Write(xor);                   // BGRA, снизу-вверх
        w.Write(new byte[andSize]);     // AND-маска = все нули
        w.Flush();
        return ms.ToArray();
    }

    private static void DrawLogo(Graphics graphics, Rectangle bounds)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var radius = Math.Max(6, (int)(bounds.Width * 0.22f));
        using var clip = RoundedRect(bounds, radius);

        // Тёплая плитка: насыщенный оранжево-янтарный градиент сверху-вниз.
        using (var tile = new LinearGradientBrush(
                   new Rectangle(bounds.X, bounds.Y, bounds.Width, Math.Max(1, bounds.Height)),
                   Accent2,
                   Color.FromArgb(200, 95, 34),
                   LinearGradientMode.Vertical))
        {
            graphics.FillPath(tile, clip);
        }

        var oldClip = graphics.Clip;
        graphics.SetClip(clip);

        // Мягкий диагональный блик сверху для объёма.
        var glowRect = new Rectangle(bounds.X, bounds.Y, bounds.Width, (int)(bounds.Height * 0.62f));
        using (var glow = new LinearGradientBrush(
                   new Rectangle(glowRect.X, glowRect.Y, glowRect.Width, Math.Max(1, glowRect.Height)),
                   Color.FromArgb(85, 255, 255, 255),
                   Color.FromArgb(0, 255, 255, 255),
                   LinearGradientMode.Vertical))
        {
            graphics.FillRectangle(glow, glowRect);
        }

        // Глиф «портабл-хаб со связями»: центральный узел (portable-пакет)
        // и три отвода-ссылки к внешним узлам — на разные пути Windows и вложенные игры.
        DrawLinkGraph(graphics, bounds);

        graphics.Clip = oldClip;

        // Тонкая светлая окантовка плитки.
        using var borderPen = new Pen(Color.FromArgb(95, 255, 255, 255), Math.Max(1f, bounds.Width / 48f));
        graphics.DrawPath(borderPen, clip);
    }

    private static void DrawLinkGraph(Graphics graphics, Rectangle bounds)
    {
        // Два чётких взаимосвязанных звена цепи — однозначный символ «линкера».
        using var pen = new Pen(Color.White, Math.Max(2.5f, bounds.Width * 0.092f))
        {
            LineJoin = LineJoin.Round,
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        // Чуть больше разнесены, чтобы читались как ДВА взаимосвязанных звена,
        // а не сливались в один «магнифаер»-блоб на мелких размерах.
        DrawChainLink(graphics, bounds, pen, -0.135f, -0.135f);
        DrawChainLink(graphics, bounds, pen, 0.135f, 0.135f);
    }

    private static void DrawChainLink(Graphics graphics, Rectangle bounds, Pen pen, float offsetX, float offsetY)
    {
        var state = graphics.Save();
        graphics.TranslateTransform(
            bounds.X + bounds.Width * (0.5f + offsetX),
            bounds.Y + bounds.Height * (0.5f + offsetY));
        graphics.RotateTransform(-40f);

        var w = bounds.Width * 0.5f;
        var h = bounds.Height * 0.24f;
        using var linkPath = RoundedRect(
            Rectangle.Round(new RectangleF(-w / 2f, -h / 2f, w, h)),
            Math.Max(4, (int)(h / 2f)));
        graphics.DrawPath(pen, linkPath);
        graphics.Restore(state);
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var diameter = radius * 2;
        var arc = new Rectangle(bounds.Location, new Size(diameter, diameter));
        path.AddArc(arc, 180, 90);
        arc.X = bounds.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = bounds.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = bounds.Left;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    // Знак в шапке (макет 2.0): плитка 38 px — мягкая оранжевая подложка, рамка акцента и
    // два звена цепи. Прежняя глянцевая плитка с ореолом осталась только иконкой окна.
    private sealed class LogoMark : Control
    {
        public LogoMark()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            BackColor = HeaderBg;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(HeaderBg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Глянцевая «фишка» (2026-12-12): тень, выпуклое тело с градиентом акцента,
            // блик сверху и тиснёный знак — единственный по-настоящему объёмный элемент
            // шапки, на нём держится узнаваемость.
            var body = new Rectangle(1, 0, Width - 3, Height - 3);
            SoftShadow(g, body, 9, 2, 90);
            using var path = RoundedRect(body, 9);
            using (var fill = new LinearGradientBrush(new Rectangle(body.X, body.Y - 1, body.Width, body.Height + 2),
                       Lift(Accent, 0.18f), Sink(Accent, 0.30f), LinearGradientMode.ForwardDiagonal))
            {
                g.FillPath(fill, path);
            }

            // Блик: светлая «линза» в верхней половине.
            var oldClip = g.Clip;
            g.SetClip(path);
            using (var glossPath = new GraphicsPath())
            {
                glossPath.AddEllipse(body.X - body.Width * 0.25f, body.Y - body.Height * 0.62f, body.Width * 1.5f, body.Height * 1.05f);
                using var gloss = new LinearGradientBrush(new RectangleF(body.X, body.Y - 1, body.Width, body.Height * 0.5f + 2),
                    Color.FromArgb(95, 255, 255, 255), Color.FromArgb(8, 255, 255, 255), LinearGradientMode.Vertical);
                g.FillPath(gloss, glossPath);
            }

            g.Clip = oldClip;
            BevelEdge(g, path, body, Lift(Accent, 0.1f));

            var size = Math.Min(body.Width, body.Height) * 0.56f;
            var glyph = new RectangleF(body.X + (body.Width - size) / 2f, body.Y + (body.Height - size) / 2f, size, size);
            // Тиснение: светлая тень на пиксель ниже, тёмный знак поверх.
            DesignKit.Glyph(g, "link", new RectangleF(glyph.X, glyph.Y + 1, glyph.Width, glyph.Height), Color.FromArgb(90, 255, 220, 190), 2.3f);
            DesignKit.Glyph(g, "link", glyph, OnAccent, 2.3f);
        }
    }

    // Панель/таблица с вертикальным градиентом, заметным сквозь прозрачные подписи.
    private sealed class GradientPanel : Panel
    {
        public Color GradTop { get; set; } = Color.Black;
        public Color GradBottom { get; set; } = Color.Black;

        public GradientPanel()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (Width < 1 || Height < 1) { base.OnPaintBackground(e); return; }
            using var brush = new LinearGradientBrush(new Rectangle(0, 0, Width, Height), GradTop, GradBottom, LinearGradientMode.Vertical);
            e.Graphics.FillRectangle(brush, ClientRectangle);
        }
    }

    /// <summary>
    /// Вертикальный градиент без светлой полосы на краю.
    /// </summary>
    /// <remarks>
    /// GDI+ на границе прямоугольника кисти повторяет НАЧАЛЬНЫЙ цвет градиента — из-за этого
    /// поперёк активной кнопки меню шла светлая палочка ровно в одну строку пикселей (замер:
    /// яркость 168 против 155 вокруг), а по краям карточек появлялись лишние светлые линии.
    /// Лечится тем, что кисть строится на прямоугольнике на пиксель больше заливаемого, а
    /// повтор отражается (TileFlipXY), — артефактная строка уходит за пределы видимого.
    /// </remarks>
    private static LinearGradientBrush SmoothGradient(Rectangle area, Color from, Color to,
        LinearGradientMode mode = LinearGradientMode.Vertical)
    {
        var safe = new Rectangle(area.X - 1, area.Y - 1, Math.Max(1, area.Width + 2), Math.Max(1, area.Height + 2));
        return new LinearGradientBrush(safe, from, to, mode) { WrapMode = WrapMode.TileFlipXY };
    }

    private sealed class GradientGrid : TableLayoutPanel
    {
        public Color GradTop { get; set; } = Color.Black;
        public Color GradBottom { get; set; } = Color.Black;

        public GradientGrid()
        {
            DoubleBuffered = true;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (Width < 1 || Height < 1) { base.OnPaintBackground(e); return; }
            using var brush = new LinearGradientBrush(new Rectangle(0, 0, Width, Height), GradTop, GradBottom, LinearGradientMode.Vertical);
            e.Graphics.FillRectangle(brush, ClientRectangle);
        }
    }

    // Карточка: мягкая тень, скруглённые углы, лёгкий градиент тела и акцентная полоса слева.
    /// <summary>Список сборок в палитре окна.</summary>
    /// <remarks>
    /// Обычному ComboBox со стилем DropDownList WinForms не даёт покрасить поле: BackColor
    /// игнорируется, FlatStyle.Flat не спасает, а owner-draw не вызывается вовсе, пока список
    /// пуст — именно так поле и оставалось почти чёрным (#0B0B0E) рядом с полем ввода
    /// (#2C2C35). Поэтому рисуем поле целиком сами, а системе оставляем только выпадание.
    /// </remarks>
    private sealed class DarkComboBox : ComboBox
    {
        public DarkComboBox()
        {
            DropDownStyle = ComboBoxStyle.DropDownList;
            FlatStyle = FlatStyle.Flat;
            DrawMode = DrawMode.OwnerDrawFixed;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }

        // Пустой список открывать незачем: Windows рисует пустой выпадающий блок системными
        // (светлыми) цветами — на скриншотах это выглядело как белый прямоугольник посреди
        // тёмного окна. Пока пакет не открыт, выбирать всё равно нечего.
        protected override void OnDropDown(EventArgs e)
        {
            if (Items.Count == 0)
            {
                BeginInvoke(() => DroppedDown = false);
                return;
            }

            base.OnDropDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using (var back = new SolidBrush(BackColor))
            {
                g.FillRectangle(back, ClientRectangle);
            }

            using (var pen = new Pen(Border))
            {
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            }

            var text = SelectedItem?.ToString() ?? "";
            var textRect = new Rectangle(7, 0, Math.Max(1, Width - 30), Height);
            TextRenderer.DrawText(g, text, Font, textRect, ForeColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left
                | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            // Стрелка — та же приглушённая, что у остальных подписей: системная белая
            // «галка» была единственным светлым пятном в тёмной карточке.
            var cx = Width - 15f;
            var cy = Height / 2f - 1f;
            using var arrow = new SolidBrush(Enabled ? TextMuted : TextFaint);
            g.FillPolygon(arrow, new[]
            {
                new PointF(cx - 4f, cy - 2f),
                new PointF(cx + 4f, cy - 2f),
                new PointF(cx, cy + 3f)
            });
        }
    }

    private sealed class CardPanel : Panel
    {
        public Color AccentTop { get; set; } = Accent;
        public Color AccentBottom { get; set; } = Accent2;

        public CardPanel()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Фон под скруглением просим нарисовать РОДИТЕЛЯ, а не заливаем его BackColor.
            // У градиентных панелей (сайдбар) BackColor остаётся цветом окна и на экране не
            // появляется никогда — карточка закрашивала им свои углы, и на градиенте
            // #1F1F26 торчал чёрный уголок #111115. Это и есть «чёрные боксы» на скриншотах.
            var backdropDrawn = false;
            if (Parent is not null)
            {
                var state = g.Save();
                try
                {
                    g.TranslateTransform(-Left, -Top);
                    using var parentArgs = new PaintEventArgs(g, new Rectangle(Left, Top, Width, Height));
                    InvokePaintBackground(Parent, parentArgs);
                    backdropDrawn = true;
                }
                catch
                {
                    // родитель не умеет рисовать себя — останется заливка ниже
                }
                finally
                {
                    g.Restore(state);
                }
            }

            if (!backdropDrawn)
            {
                using var fill = new SolidBrush(Parent?.BackColor ?? Bg);
                g.FillRectangle(fill, ClientRectangle);
            }

            // «Клубный оранж 2.0»: карточка плоская — сплошная заливка, скругление 12 и
            // тонкая рамка цвета линий. Градиент тела, тень и оранжевая полоска слева из
            // прошлой темы убраны: на каждой карточке полоска перетягивала взгляд с
            // содержимого, а в макете акцент живёт только там, где надо нажать.
            var body = new Rectangle(1, 1, Math.Max(1, Width - 4), Math.Max(1, Height - 4));

            // Объём (2026-12-12): мягкая тень в 3-пиксельном поле справа-снизу, которое
            // карточка и так оставляла пустым, + кромка «свет сверху» и блик по верху.
            // Тело остаётся сплошным — на нём лежат непрозрачные панели цвета Surface.
            SoftShadow(g, body, 12);
            using var path = RoundedRect(body, 12);
            using (var bodyBrush = new SolidBrush(Surface))
            {
                g.FillPath(bodyBrush, path);
            }

            // Особая карточка (необратимые действия, состояние) окрашивает рамку своим цветом.
            var edge = AccentTop == Accent ? Border : DesignKit.Blend(AccentTop, Surface, 0.55);
            BevelEdge(g, path, body, edge);
            TopGleam(g, body, 12, AccentTop == Accent ? 34 : 52);
        }
    }

    private sealed class RoundedButton : Button
    {
        private const int ShineMs = 650;
        private long _hoverSince;
        private bool _hover;
        private bool _pressed;

        // Плавный hover (макет 2.0: transition .2s). Раньше цвет менялся скачком, и на
        // ряду кнопок курсор «мигал» по ним. Одна общая анимация на всё окно: тикает только
        // пока есть кнопки в движении, остальное время таймер стоит.
        private float _t;
        private static readonly HashSet<RoundedButton> Animating = [];
        private static System.Windows.Forms.Timer? _animTimer;

        /// <summary>Цвет текста под курсором (вторичные кнопки краснеют акцентом).</summary>
        public Color HoverForeColor { get; set; } = Color.Empty;

        /// <summary>Блик-«пробег» по главной кнопке под курсором, как в макете.</summary>
        public bool Shine { get; set; }

        /// <summary>Полоска-индикатор слева (активный пункт меню).</summary>
        public Color Indicator { get; set; } = Color.Empty;

        private void Animate()
        {
            Animating.Add(this);
            if (_animTimer is null)
            {
                _animTimer = new System.Windows.Forms.Timer { Interval = 15 };
                _animTimer.Tick += (_, _) => TickAll();
            }

            _animTimer.Start();
        }

        private static void TickAll()
        {
            foreach (var button in Animating.ToArray())
            {
                if (button.IsDisposed || !button.IsHandleCreated)
                {
                    Animating.Remove(button);
                    continue;
                }

                var target = button._hover ? 1f : 0f;
                button._t = button._t < target ? Math.Min(target, button._t + 0.12f) : Math.Max(target, button._t - 0.12f);
                button.Invalidate();

                // Пока на главной кнопке висит курсор, блик бежит — кнопку не отпускаем.
                var shining = button.Shine && button._hover && button.Enabled
                              && Environment.TickCount64 - button._hoverSince < ShineMs;
                if (Math.Abs(button._t - target) < 0.001f && !shining)
                {
                    Animating.Remove(button);
                }
            }

            if (Animating.Count == 0)
            {
                _animTimer?.Stop();
            }
        }

        private static Color Lerp(Color a, Color b, float t)
        {
            if (a == Color.Empty) { return b; }
            if (b == Color.Empty) { return a; }
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        protected override void OnMouseDown(MouseEventArgs mevent)
        {
            _pressed = mevent.Button == MouseButtons.Left;
            Invalidate();
            base.OnMouseDown(mevent);
        }

        protected override void OnMouseUp(MouseEventArgs mevent)
        {
            _pressed = false;
            Invalidate();
            base.OnMouseUp(mevent);
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }

        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        public int Radius { get; set; } = 8;

        /// <summary>Имя глифа из <see cref="DesignKit"/> — иконка слева внутри кнопки.</summary>
        public string? Glyph { get; set; }

        public Color GlyphColor { get; set; } = Color.Empty;
        public float GlyphLeft { get; set; } = 18f;
        public float GlyphSize { get; set; } = 16f;
        public float GlyphWeight { get; set; } = 2.2f;

        public Color HoverBackColor { get; set; } = Color.Empty;
        public Color BorderColor { get; set; } = Color.Empty;
        public Color HoverBorderColor { get; set; } = Color.Empty;
        public float BorderThickness { get; set; }
        public Color GradientEnd { get; set; } = Color.Empty;
        public Color EraseColor { get; set; } = Color.Empty;
        public bool Glow { get; set; }
        public Color GlowColor { get; set; } = Accent;
        // Перенос на 2 строки вместо обрезки в «…» (для крупных кнопок-действий
        // с длинным текстом на узком окне).
        public bool Multiline { get; set; }

        // Номер режима справа в кнопке сайдбара (макет v3). Раньше номер стоял в тексте
        // («① Создать пакет») и на узкой кнопке обрезался вместе с названием.
        public string Badge { get; set; } = "";

        public RoundedButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            FlatAppearance.MouseOverBackColor = Color.Transparent;
            FlatAppearance.MouseDownBackColor = Color.Transparent;
            Cursor = Cursors.Hand; // кликабельность видна сразу
            SetStyle(
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.ResizeRedraw,
                true);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hover = true;
            _hoverSince = Environment.TickCount64;
            Animate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = false;
            _pressed = false;
            Animate();
            base.OnMouseLeave(e);
        }

        // Углы скруглённой кнопки больше НЕ вырезаем через Region — он давал
        // «лесенку» по краю и тёмные квадраты в углах при наведении (частичная
        // перерисовка кнопки поверх прозрачного родителя оставляла мусор). Вместо
        // этого кнопка при каждой отрисовке сама дорисовывает ТОЧНЫЙ фон под собой:
        // если она лежит на градиентной шапке/сайдбаре — берём тот же градиент
        // срезом по своей позиции, и углы сливаются с фоном пиксель-в-пиксель при
        // любых цветах. Иначе — сплошной фон родителя.
        private void PaintBackdrop(Graphics g)
        {
            // Кнопка в группе со скользящей подложкой (меню, фильтры журнала): фон и кусок
            // подложки рисует группа — так подложка непрерывно «едет» под кнопками.
            if (SlideHighlight.TryGet(Parent, out var slide))
            {
                slide.PaintChildBackdrop(g, this, PaintBackdropCore);
                return;
            }

            PaintBackdropCore(g);
        }

        private void PaintBackdropCore(Graphics g)
        {
            Color top = Color.Empty, bottom = Color.Empty;
            var ancHeight = 0;
            Control? anc = null;
            for (var c = Parent; c != null; c = c.Parent)
            {
                if (c is GradientGrid gg) { top = gg.GradTop; bottom = gg.GradBottom; ancHeight = gg.Height; anc = gg; break; }
                if (c is GradientPanel gp) { top = gp.GradTop; bottom = gp.GradBottom; ancHeight = gp.Height; anc = gp; break; }
            }

            if (anc != null && ancHeight > 0 && IsHandleCreated && anc.IsHandleCreated)
            {
                // Y кнопки в координатах градиентного предка — чтобы взять ровно
                // тот кусок вертикального градиента, что проходит под кнопкой.
                var originY = anc.PointToClient(PointToScreen(Point.Empty)).Y;
                using var brush = new LinearGradientBrush(
                    new Rectangle(0, -originY, Math.Max(1, Width), ancHeight),
                    top, bottom, LinearGradientMode.Vertical);
                g.FillRectangle(brush, ClientRectangle);
                return;
            }

            // Настоящий фон родителя — тот же, что он нарисовал бы сам (градиент карточки,
            // её рамка). Подбор «ближайшего сплошного цвета» на градиентной карточке давал
            // полоску другого оттенка: она открывалась сверху, когда нажатая кнопка опускается
            // на уступ, и выглядела как не вставшая на место граница (съёмка 13.12).
            if (Parent is { } host && host.IsHandleCreated && EraseColor == Color.Empty)
            {
                var state = g.Save();
                try
                {
                    g.TranslateTransform(-Left, -Top);
                    var clip = new Rectangle(Left, Top, Width, Height);
                    using var pe = new PaintEventArgs(g, clip);
                    InvokePaintBackground(host, pe);
                    InvokePaint(host, pe);
                    return;
                }
                catch
                {
                    // родитель не умеет рисоваться в чужой Graphics — падаем на сплошной цвет
                }
                finally
                {
                    g.Restore(state);
                }
            }

            // Ищем ближайшего родителя с непрозрачным фоном. Раньше брали фон прямого
            // родителя: у контейнеров кнопочных рядов он Transparent, подстановка падала
            // на цвет окна — и углы кнопок на карточке рисовались тёмными квадратами.
            // Именно это выглядело как «чёрные боксы по краям кнопок».
            var flat = EraseColor;
            if (flat == Color.Empty || flat.A == 0)
            {
                flat = Color.Empty;
                for (var c = Parent; c != null; c = c.Parent)
                {
                    if (c.BackColor.A != 0)
                    {
                        flat = c.BackColor;
                        break;
                    }
                }
            }

            if (flat == Color.Empty || flat.A == 0) { flat = BackColor.A != 0 ? BackColor : Bg; }
            using var solid = new SolidBrush(flat);
            g.FillRectangle(solid, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            PaintBackdrop(g);

            var rect = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));

            // «Клавиша» (2026-12-12): у настоящих кнопок (с рамкой или главных) под телом
            // лежит тёмный уступ в 2 px — кнопка выглядит приподнятой, а при нажатии тело
            // опускается на уступ, как физическая клавиша. Пункты меню и «ссылки» без
            // рамки остаются плоскими: им объём ни к чему.
            var depth = Enabled && Indicator == Color.Empty && Height >= 24
                && (BorderThickness > 0 || Shine || Glow || GradientEnd != Color.Empty);
            var ledge = Rectangle.Empty;
            if (depth)
            {
                ledge = new Rectangle(rect.X, rect.Y + 2, rect.Width, rect.Height - 2);
                rect = new Rectangle(rect.X, rect.Y + (_pressed ? 2 : 0), rect.Width, rect.Height - 2);
            }
            else if (_pressed && Enabled)
            {
                // Нажатие — кнопка чуть «проседает» (scale .965 в макете): на пиксель-два внутрь.
                rect.Inflate(-Math.Max(1, Width / 60), -Math.Max(1, Height / 30));
            }

            var radius = Math.Min(Radius, Math.Max(1, Math.Min(rect.Width, rect.Height) / 2));
            using var path = RoundedRect(rect, radius);

            // Выключенная кнопка должна ВЫГЛЯДЕТЬ выключенной. Своя отрисовка не знала про
            // Enabled: залитая оранжевым кнопка оставалась залитой и звала нажать, а нажатие
            // молча игнорировалось — хуже, чем ошибка в журнале.
            if (!Enabled)
            {
                // Выключенная кнопка должна быть ПЛОСКОЙ, а не тёмной дырой в карточке.
                // Замер пикселей: заливка была #1B1B21 при фоне карточки #25252D — то есть
                // темнее окружения, и ряд неактивных кнопок читался как чёрные провалы.
                // Теперь она чуть светлее карточки: видно, что это кнопка, но не зовёт нажать.
                using var offFill = new SolidBrush(DisabledFill);
                g.FillPath(offFill, path);
                using var offPen = new Pen(DisabledEdge, 1f);
                g.DrawPath(offPen, path);
                var offRect = new Rectangle(rect.X + Padding.Left, rect.Y,
                    Math.Max(1, rect.Width - Padding.Left - Padding.Right), rect.Height);
                // Те же правила переноса, что и у включённой кнопки: без WordBreak
                // двухстрочные подписи обрезались в «Шаг 1 — снимок и уста…».
                var offFlags = TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter
                    | TextFormatFlags.NoPrefix;
                offFlags |= Multiline
                    ? TextFormatFlags.WordBreak
                    : TextFormatFlags.EndEllipsis | TextFormatFlags.WordEllipsis;
                TextRenderer.DrawText(g, Text, Font, offRect, DisabledText, offFlags);
                if (!string.IsNullOrEmpty(Glyph))
                {
                    DesignKit.Glyph(g, Glyph,
                        new RectangleF(GlyphLeft, (Height - GlyphSize) / 2f, GlyphSize, GlyphSize),
                        DisabledText, GlyphWeight);
                }

                return;
            }

            var fillColor = HoverBackColor != Color.Empty ? Lerp(BackColor, HoverBackColor, _t) : BackColor;
            var edgeColor = HoverBorderColor != Color.Empty ? Lerp(BorderColor, HoverBorderColor, _t) : BorderColor;
            if (depth)
            {
                var ledgeColor = edgeColor != Color.Empty && BorderThickness > 0
                    ? Sink(edgeColor, 0.30f)
                    : Sink(fillColor, 0.45f);
                using var ledgePath = RoundedRect(ledge, radius);
                using var ledgeBrush = new SolidBrush(ledgeColor);
                g.FillPath(ledgeBrush, ledgePath);
            }

            if (depth && GradientEnd == Color.Empty)
            {
                // Свет сверху: верх тела светлее, низ темнее — выпуклая поверхность.
                using var fill = SmoothGradient(rect, Lift(fillColor, 0.10f), Sink(fillColor, 0.08f));
                g.FillPath(fill, path);
            }
            else if (GradientEnd != Color.Empty)
            {
                using var fill = SmoothGradient(rect, fillColor, GradientEnd, LinearGradientMode.ForwardDiagonal);
                g.FillPath(fill, path);
            }
            else
            {
                using var fill = new SolidBrush(fillColor);
                g.FillPath(fill, path);
            }

            // Глянцевый верхний блик для «живой» подсветки.
            if (Glow)
            {
                var glossRect = new Rectangle(rect.X, rect.Y, rect.Width, Math.Max(1, rect.Height / 2));
                using var clip = RoundedRect(rect, radius);
                var oldClip = g.Clip;
                g.SetClip(clip);
                using (var gloss = SmoothGradient(glossRect,
                           Color.FromArgb(70, 255, 255, 255), Color.FromArgb(0, 255, 255, 255)))
                {
                    g.FillRectangle(gloss, glossRect);
                }
                g.Clip = oldClip;
            }

            // Блик: светлая диагональная полоса пробегает по главной кнопке под курсором.
            var shineAge = Environment.TickCount64 - _hoverSince;
            if (Shine && _hover && shineAge < ShineMs)
            {
                // ОДИН пробег при наведении. Бесконечный блик под курсором выглядел как
                // мигание кнопки, пока оператор читает подсказку или целится.
                var phase = shineAge / (float)ShineMs;
                var bandX = rect.Right + rect.Width * 0.3f - phase * rect.Width * 1.6f;
                var band = new RectangleF(bandX - rect.Height, rect.Y, rect.Height * 2.2f, rect.Height);
                var oldClip = g.Clip;
                g.SetClip(path);
                using (var shine = new LinearGradientBrush(new RectangleF(band.X - 1, band.Y, band.Width + 2, band.Height),
                           Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 20f))
                {
                    shine.InterpolationColors = new ColorBlend
                    {
                        Colors = [Color.FromArgb(0, 255, 255, 255), Color.FromArgb((int)(80 * _t), 255, 255, 255), Color.FromArgb(0, 255, 255, 255)],
                        Positions = [0f, 0.5f, 1f]
                    };
                    g.FillRectangle(shine, band);
                }

                g.Clip = oldClip;
            }

            var borderColor = edgeColor;
            if (borderColor != Color.Empty && BorderThickness > 0)
            {
                if (depth)
                {
                    BevelEdge(g, path, rect, borderColor, BorderThickness);
                }
                else
                {
                    using var pen = new Pen(borderColor, BorderThickness);
                    g.DrawPath(pen, path);
                }
            }

            if (depth)
            {
                // Блик по верхней кромке: на оранжевой кнопке ярче, на тёмной — еле заметно.
                TopGleam(g, rect, radius, BorderThickness > 0 ? 40 : 110);
            }

            // Индикатор активного пункта меню: полоска 3×18 у левого края (макет 2.0).
            if (Indicator != Color.Empty)
            {
                // Свечение от полоски внутрь кнопки — «подсвеченный» активный режим.
                var oldGlowClip = g.Clip;
                g.SetClip(path);
                RadialGlow(g, new RectangleF(rect.X - rect.Height, rect.Y - rect.Height * 0.6f,
                    rect.Height * 2.6f, rect.Height * 2.2f), Indicator, 70);
                g.Clip = oldGlowClip;

                using var bar = new SolidBrush(Indicator);
                using var barPath = RoundedRect(new Rectangle(rect.X, rect.Y + (rect.Height - 18) / 2, 3, 18), 1);
                g.FillPath(bar, barPath);
            }

            // Фокус с клавиатуры — кольцо акцента. Раньше Tab по кнопкам был невидим совсем:
            // своя отрисовка не показывала фокус, и оператор без мыши не знал, что нажмёт Enter.
            if (Focused && ShowFocusCues)
            {
                using var ringPath = RoundedRect(Rectangle.Inflate(rect, -2, -2), Math.Max(1, radius - 2));
                using var ring = new Pen(Accent, 1.6f);
                g.DrawPath(ring, ringPath);
            }

            var textColor = HoverForeColor != Color.Empty ? Lerp(ForeColor, HoverForeColor, _t) : ForeColor;

            var flags = TextFormatFlags.VerticalCenter;
            if (Multiline)
            {
                flags |= TextFormatFlags.WordBreak | TextFormatFlags.HorizontalCenter;
            }
            else
            {
                flags |= TextFormatFlags.EndEllipsis | TextFormatFlags.WordEllipsis;
                flags |= TextAlign == ContentAlignment.MiddleLeft
                    ? TextFormatFlags.Left
                    : TextFormatFlags.HorizontalCenter;
            }

            var badgeWidth = 0;
            if (!string.IsNullOrEmpty(Badge))
            {
                badgeWidth = 22;
                using var badgeFont = new Font("Consolas", 9F, FontStyle.Bold);
                var badgeRect = new Rectangle(rect.Right - Padding.Right - badgeWidth, rect.Y, badgeWidth, rect.Height);
                TextRenderer.DrawText(g, Badge, badgeFont, badgeRect,
                    Color.FromArgb(150, ForeColor.R, ForeColor.G, ForeColor.B),
                    TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            }

            var textRect = new Rectangle(
                rect.X + Padding.Left,
                rect.Y,
                Math.Max(1, rect.Width - Padding.Left - Padding.Right - badgeWidth),
                rect.Height);
            TextRenderer.DrawText(g, Text, Font, textRect, textColor, flags);

            // Иконка внутри кнопки (как в макете состояний). Рисуем здесь, а не через
            // событие Paint: OnPaint кнопки не вызывает base.OnPaint, поэтому подписка
            // на Paint снаружи не срабатывала вовсе — иконки просто не появлялись.
            if (!string.IsNullOrEmpty(Glyph))
            {
                DesignKit.Glyph(g, Glyph,
                    new RectangleF(GlyphLeft, (Height - GlyphSize) / 2f, GlyphSize, GlyphSize),
                    GlyphColor == Color.Empty ? textColor : GlyphColor,
                    GlyphWeight);
            }
        }
    }

    private void BrowseInstaller()
    {
        using var dialog = new OpenFileDialog
        {
            Filter = "Установщики (*.exe;*.msi)|*.exe;*.msi|Все файлы (*.*)|*.*",
            FileName = _installerPath.Text
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _installerPath.Text = dialog.FileName;
        }
    }

    // Лучший «игровой» диск для портабла: фиксированный НЕ системный том с макс.
    // свободным местом (обычно D:/E:). Нет такого — системный. Чтобы по умолчанию
    // пакеты собирались на отдельный диск, а не на C:.
    private static string PreferredGameDisk()
    {
        try
        {
            var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var best = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .Where(d => !string.Equals(d.Name, sysRoot, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => d.AvailableFreeSpace)
                .FirstOrDefault();
            return best?.Name ?? sysRoot;
        }
        catch
        {
            return @"C:\";
        }
    }

    // Проверяет, что заданы Название и «Куда собрать», ДО запуска установщика/снимка
    // и ДО необратимого подтверждения (раньше пустое назначение всплывало ошибкой
    // только в конце — после установки/подтверждения). Если назначение пустое, но имя
    // есть — подставляет дефолт на игровом диске.
    private bool EnsureBuildTargetReady()
    {
        if (string.IsNullOrWhiteSpace(_appName.Text))
        {
            Warn("Впишите «Название» программы — по нему называется папка пакета.");
            _appName.Focus();
            return false;
        }

        if (string.IsNullOrWhiteSpace(_portableRoot.Text))
        {
            var disk = PreferredGameDisk();
            var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var onSystemDisk = string.Equals(
                Path.GetPathRoot(disk)?.TrimEnd('\\'),
                systemRoot.TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);

            _updatingDestination = true;
            _portableRoot.Text = Path.Combine(disk, "Programs", SafeFolderName(_appName.Text));
            _updatingDestination = false;

            // Отдельного игрового диска нет — PreferredGameDisk() отдаёт системный том. Молча
            // собирать туда нельзя: на бездисковом ПК C: откатывается при перезагрузке, и вся
            // миграция обнуляется, а данные лаунчера исчезают. Спрашиваем явно.
            if (onSystemDisk)
            {
                Append("Внимание: отдельного игрового диска не найдено — предложен системный " + _portableRoot.Text);
                var answer = DarkDialog.Show(
                    this,
                    $"Игровой диск не найден, поэтому пакет будет собран на системном диске:\n{_portableRoot.Text}\n\n" +
                    "На бездисковых клиентах системный диск откатывается при перезагрузке — " +
                    "пакет и данные пропадут. Так можно собирать только для теста на этой машине.\n\n" +
                    "Собрать на системном диске?",
                    "Игрового диска нет",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);
                if (answer != DialogResult.Yes)
                {
                    Append("Сборка отменена: укажите папку на постоянном (игровом) диске в поле «Куда собрать».");
                    _portableRoot.Focus();
                    return false;
                }
            }
            else
            {
                Append("«Куда собрать» не было указано — подставил игровой диск: " + _portableRoot.Text);
            }
        }

        return true;
    }

    private void BrowsePortableDestination()
    {
        var current = _portableRoot.Text.Trim();
        var selectedPath = Directory.Exists(current)
            ? current
            : Directory.Exists(Path.GetDirectoryName(current))
                ? Path.GetDirectoryName(current)!
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        using var dialog = new FolderBrowserDialog
        {
            Description = "Выберите базовую папку. Линкер добавит подпапку с названием программы.",
            SelectedPath = selectedPath
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        _updatingDestination = true;
        _portableRoot.Text = BuildPackageDestination(dialog.SelectedPath, _appName.Text);
        _lastAppNameForDestination = SafeFolderName(_appName.Text);
        _updatingDestination = false;
    }

    private void BrowseFolder(TextBox target)
    {
        using var dialog = new FolderBrowserDialog
        {
            SelectedPath = Directory.Exists(target.Text)
                ? target.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            target.Text = dialog.SelectedPath;
        }
    }

    // Выбор папки игры: имя игры подставится из имени папки (через TextChanged).
    private void BrowseGameFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Папка, куда платформа ставит игру — имя подставится из названия папки",
            SelectedPath = Directory.Exists(_gameFolder.Text.Trim()) ? _gameFolder.Text.Trim() : ""
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _gameFolder.Text = dialog.SelectedPath;
        }
    }

    private void UpdatePortableDestinationName()
    {
        if (_updatingDestination)
        {
            return;
        }

        var raw = _appName.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var nextName = SafeFolderName(raw);
        var current = _portableRoot.Text.Trim();

        // Назначение пустое → подставляем игровой диск (D:/E:), чтобы по умолчанию
        // всё собиралось НЕ на системный C:, а на отдельный том.
        if (string.IsNullOrWhiteSpace(current))
        {
            _updatingDestination = true;
            _portableRoot.Text = Path.Combine(PreferredGameDisk(), "Programs", nextName);
            _updatingDestination = false;
            _lastAppNameForDestination = nextName;
            return;
        }

        var trimmed = current.TrimEnd('\\', '/');
        var last = Path.GetFileName(trimmed);
        if (!last.Equals(_lastAppNameForDestination, StringComparison.OrdinalIgnoreCase))
        {
            _lastAppNameForDestination = nextName;
            return;
        }

        var parent = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrWhiteSpace(parent))
        {
            return;
        }

        _updatingDestination = true;
        _portableRoot.Text = Path.Combine(parent, nextName);
        _updatingDestination = false;
        _lastAppNameForDestination = nextName;
    }

    private static string BuildPackageDestination(string selectedPath, string appName)
    {
        var fullPath = Path.GetFullPath(selectedPath);
        if (ConfigStore.HasHiddenManifest(fullPath))
        {
            return fullPath;
        }

        var safeName = SafeFolderName(appName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            return fullPath;
        }

        var last = Path.GetFileName(fullPath.TrimEnd('\\', '/'));
        return last.Equals(safeName, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : Path.Combine(fullPath, safeName);
    }

    private static string SafeFolderName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(value.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "PortableApp" : safe;
    }

    private void StartInstallerWorkflow()
    {
        // Раннее: проверяем назначение/имя ДО снимка и запуска установщика,
        // чтобы пользователь не установил программу впустую (раньше ошибка вылезала
        // только на Шаге 2).
        // Пустое поле установщика — это НЕ ошибка, а второй законный сценарий, и он покрывает
        // всё, чего не умеют спец-профили: инди из zip, портабл-сборки, игру, которую качают
        // ВНУТРИ уже собранного лаунчера. Снимок «до» → оператор делает что угодно руками →
        // «Шаг 2» забирает всё, что появилось. Имени папки при этом знать не надо, поэтому
        // способ работает с программами, о которых линкер никогда не слышал.
        var watchOnly = string.IsNullOrWhiteSpace(_installerPath.Text);
        if (watchOnly)
        {
            var answer = DarkDialog.Show(
                this,
                "Файл установщика не указан.\n\n" +
                "Сделать снимок системы и дать вам поставить программу самому? Подойдёт для " +
                "программ из архива, портабл-сборок и для игры, которую вы скачаете внутри " +
                "уже собранного лаунчера.\n\n" +
                "Порядок: снимок сейчас → вы ставите или качаете → «Шаг 2 — собрать портабл».\n\n" +
                "Сделать снимок?",
                "Снимок без установщика",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (answer != DialogResult.Yes)
            {
                // Кнопки «...» на экране нет — она называется «Выбрать» (поймано проверкой
                // текстов визуального теста).
                Warn("Укажите файл установщика — кнопка «Выбрать» рядом с полем — или вставьте ссылку.");
                return;
            }
        }

        // Снимок «до установки» живёт только в памяти и восстановлению не подлежит. Кнопка
        // «Шаг 1» остаётся активной и после установки (это нужно для честного рестарта), но
        // раньше повторное нажатие МОЛЧА затирало снимок уже установленной системой — и
        // «Шаг 2» падал с «новых папок не найдено», уводя оператора в неверную диагностику.
        // Тот же гард стоит в StartGameRegistryCapture, здесь его просто забыли.
        if (_snapshot is not null)
        {
            var again = DarkDialog.Show(
                this,
                "Снимок «до установки» уже сделан.\n\n" +
                "Повторный «Шаг 1» сотрёт его и снова запустит установщик — поверх уже установленной " +
                "программы. Собрать пакет по старому снимку после этого будет нельзя.\n\n" +
                "Если программа уже установлена — нажмите «Шаг 2 — собрать портабл».\n\n" +
                "Всё равно начать заново?",
                "Снимок уже есть",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);

            if (again != DialogResult.Yes)
            {
                Append("Шаг 1 отменён: прежний снимок сохранён, нажмите «Шаг 2 — собрать портабл».");
                return;
            }

            // Без кавычек: закавыченный текст проверка сообщений считает ссылкой на элемент окна.
            Append("Внимание: прежний снимок системы заменён новым — старый потерян.");
        }

        if (!EnsureBuildTargetReady())
        {
            return;
        }

        var input = _installerPath.Text.Trim();
        var appName = _appName.Text.Trim();
        Append(watchOnly
            ? "⏳ Снимаю состояние папок (установщик не нужен)…"
            : "⏳ Готовлю установщик и снимок папок…");

        // Скачивание установщика и снимок ФС — в фоне, чтобы окно не зависало.
        RunBusy<(string Installer, InstallSnapshot Snapshot)>(
            () =>
            {
                var installer = watchOnly ? "" : ResolveInstallerPath(input, appName);
                if (!watchOnly && !File.Exists(installer))
                {
                    throw new FileNotFoundException("Установщик не найден.", installer);
                }

                var snapshot = AutoPortableBuilder.CaptureSnapshot(Append);
                return (installer, snapshot);
            },
            result =>
            {
                _snapshot = result.Snapshot;
                _snapshotWithoutInstaller = watchOnly;

                if (watchOnly)
                {
                    // Кнопка называется «Шаг 2 — собрать портабл», а не «2. Собрать после
                    // установки»: оператор искал бы на экране то, чего там нет.
                    Append("Снимок сделан. Теперь поставьте программу, распакуйте архив или скачайте игру в лаунчере — потом нажмите «Шаг 2 — собрать портабл».");
                    Append("Линкер заберёт всё, что появится: имя папки знать не нужно.");
                    UpdateActionStates();
                    return;
                }

                _installerPath.Text = result.Installer;
                Process.Start(new ProcessStartInfo
                {
                    FileName = result.Installer,
                    UseShellExecute = true
                });
                Append("Установщик запущен. Установите программу как обычно, потом нажмите «Шаг 2 — собрать портабл».");
            });
    }

    // Без обращения к контролам (вызывается из фонового потока): имя берётся
    // параметром, скачанный путь возвращается, а _installerPath.Text ставится
    // вызывающим в onSuccess (UI-поток).
    private string ResolveInstallerPath(string input, string appName)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return input;
        }

        var downloads = Path.Combine(Path.GetTempPath(), "ClubPortableLinker", "Downloads");
        Directory.CreateDirectory(downloads);

        var fileName = Path.GetFileName(uri.LocalPath);
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(Path.GetExtension(fileName)))
        {
            fileName = SafeFileName(string.IsNullOrWhiteSpace(appName) ? "installer" : appName) + "-installer.exe";
        }

        var target = Path.Combine(downloads, fileName);
        Append("Скачиваю установщик: " + uri);

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        using var response = http.GetAsync(uri).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();

        using (var inputStream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
        using (var outputStream = File.Create(target))
        {
            inputStream.CopyTo(outputStream);
        }

        Append("Установщик скачан: " + target);
        return target;
    }

    private static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var safe = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "installer" : safe;
    }

    private void FinishInstallerWorkflow()
    {
        try
        {
            if (_snapshot is null)
            {
                Append("ОШИБКА: Сначала нажмите «Шаг 1 — снимок и установщик».");
                return;
            }

            if (!EnsureBuildTargetReady())
            {
                return;
            }

            if (!TryConfirmAutoApply())
            {
                return;
            }

            var snapshot = _snapshot;
            var request = BuildRequest();
            // См. TakeAllNewFolders: в режиме «ставлю сам» отбор по имени пакета отменяется,
            // иначе способ не работает там, ради чего сделан (инди, архивы, игра в лаунчере).
            request.TakeAllNewFolders = _snapshotWithoutInstaller;
            Append("⏳ Собираю портабл из установленной программы…");
            RunBusy(
                () => AutoPortableBuilder.BuildFromSnapshot(snapshot, request, Append),
                result =>
                {
                    // Снимок одноразовый (как _regSnapshot): повторный «Шаг 2» без нового
                    // Шага 1 посчитал бы diff против устаревшего снимка поверх уже
                    // собранного пакета с junction'ами.
                    _snapshot = null;
                    OpenResult(result);
                });
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    private void BuildFromInstalledFolder()
    {
        var main = _mainFolder.Text.Trim();
        if (string.IsNullOrWhiteSpace(main))
        {
            Append("ОШИБКА: Укажите главную папку уже установленной программы.");
            return;
        }

        // Поле заполнено, а папки нет — типично для отвалившегося игрового диска. Прежний
        // текст «Укажите главную папку» в этом случае врал: путь-то указан, оператор смотрел
        // на заполненное поле и не понимал, чего от него хотят.
        if (!Directory.Exists(main))
        {
            Append($"ОШИБКА: папка не найдена — {main}. Проверьте, подключён ли диск, и укажите папку заново.");
            return;
        }

        if (!EnsureBuildTargetReady())
        {
            return;
        }

        // Назначение не должно быть внутри исходной папки — иначе копирование/перенос
        // пошёл бы сам в себя.
        string dest;
        string srcFull;
        try
        {
            // GetFullPath кидает на вводе вида "\\SERVER" (неполный UNC) — без catch
            // исключение в click-handler валит приложение в стандартный диалог WinForms.
            dest = Path.GetFullPath(_portableRoot.Text.Trim()).TrimEnd('\\');
            srcFull = Path.GetFullPath(main).TrimEnd('\\');
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: некорректный путь — " + ex.Message);
            return;
        }
        if (dest.Equals(srcFull, StringComparison.OrdinalIgnoreCase) ||
            dest.StartsWith(srcFull + "\\", StringComparison.OrdinalIgnoreCase))
        {
            Warn("«Куда собрать» не должно быть внутри исходной папки. Выберите папку вне неё (лучше на игровом диске D:).");
            return;
        }

        // Папка назначения уже занята чужими данными (не наш пакет)? Предупреждаем —
        // чтобы не смешать сборку с посторонним содержимым.
        bool destHasForeignData;
        try
        {
            destHasForeignData = Directory.Exists(dest) && !ConfigStore.HasHiddenManifest(dest) &&
                Directory.EnumerateFileSystemEntries(dest).Any();
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: нет доступа к папке назначения — " + ex.Message);
            return;
        }

        if (destHasForeignData)
        {
            var ans = DarkDialog.Show(this,
                $"Папка «{dest}» уже содержит файлы и это не готовый пакет.\nСборка добавит данные сюда. Продолжить?",
                "Папка не пуста", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (ans != DialogResult.Yes)
            {
                Append("Отменено: выберите пустую папку для сборки.");
                return;
            }
        }
        else if (Directory.Exists(dest) && ConfigStore.HasHiddenManifest(dest))
        {
            // Пересборка поверх СВОЕГО пакета проверкой выше не ловится (там речь о чужих
            // данных), а последствие серьёзное: манифест переписывается заново. Правила
            // прошлой сборки теперь переносятся (CarryOverPreviousLinks), но оператор всё
            // равно должен понимать, что пересобирает существующий пакет, а не создаёт новый.
            var rebuild = DarkDialog.Show(this,
                $"В папке «{dest}» уже есть собранный пакет.\n\n" +
                "Пересборка перезапишет его манифест: правила прошлой сборки, чьи данные лежат в пакете, " +
                "сохранятся, но список сборок и запуск будут пересозданы.\n\nПересобрать?",
                "Пакет уже собран", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (rebuild != DialogResult.Yes)
            {
                Append("Отменено: существующий пакет не тронут.");
                return;
            }
        }

        if (!TryConfirmAutoApply())
        {
            return;
        }

        var request = BuildRequest();
        Append("⏳ Собираю портабл из готовой папки…");
        RunBusy(() => AutoPortableBuilder.BuildFromInstalledFolder(request, Append), OpenResult);
    }

    // Запускает тяжёлую операцию в фоне, чтобы окно не зависало, и показывает курсор ожидания.
    private async void RunBusy<T>(Func<T> work, Action<T>? onSuccess = null, Action? onFinally = null)
    {
        if (_busy)
        {
            Append("Подождите — предыдущая операция ещё выполняется.");
            // Вызывающий мог уже показать оверлей прогресса ДО RunBusy — без onFinally
            // он остался бы на экране навсегда (закрыть его некому).
            onFinally?.Invoke();
            return;
        }

        _busy = true;
        Cursor = Cursors.WaitCursor;
        SetBusyIndicator(true);
        Exception? failure = null;
        try
        {
            var result = await Task.Run(work);
            onSuccess?.Invoke(result);
        }
        catch (OperationCanceledException ex)
        {
            Append(ex.Message);
        }
        catch (Exception ex)
        {
            // В журнал оператора — только сообщение. Полный стек .NET занимал весь экран
            // и прятал строки о том, что реально произошло (живой прогон 2026-08-29);
            // для разбора он всё равно пишется в чёрный ящик.
            Append("ОШИБКА: " + ex.Message);
            Program.AppendCrashLog("операция завершилась ошибкой: " + ex);
            failure = ex;
        }
        finally
        {
            _busy = false;
            Cursor = Cursors.Default;
            SetBusyIndicator(false);
            onFinally?.Invoke();
            // Операция могла изменить предусловия: снимок сделан, пакет собран, откат снял
            // ссылки. Пересчитываем здесь, чтобы каждая новая кнопка не заводила свой вызов.
            UpdateActionStates();
        }

        // Экран ошибки показываем ПОСЛЕ finally: он модальный, а до его закрытия должны
        // сняться занятость и оверлей прогресса — иначе «Повторить» упрётся в «операция уже
        // выполняется», а прогресс останется висеть поверх окна.
        if (failure is not null)
        {
            ShowOperationError(failure, () => RunBusy(work, onSuccess, onFinally));
        }
    }

    // Видимый признак фоновой операции: пилюля в шапке + суффикс в заголовке окна
    // (виден в панели задач даже из другого приложения).
    private void SetBusyIndicator(bool busy)
    {
        if (string.IsNullOrEmpty(_baseTitle))
        {
            _baseTitle = Text;
        }

        if (_busyPill is not null)
        {
            _busyPill.Visible = busy;
        }

        Text = busy ? _baseTitle + " — выполняется…" : _baseTitle;
    }

    private bool TryConfirmAutoApply()
    {
        // Гард «уже идёт операция» ДО показа диалога. Раньше он стоял внутри RunBusy, то есть
        // ПОСЛЕ подтверждения: оператор жал «Сделать всё» второй раз, видел вопрос про
        // необратимость, отвечал «Да», получал в журнал «Подождите…», при этом оверлей ПЕРВОЙ
        // операции гасился, а её финальное «Готово» читалось как результат своего клика.
        if (_busy)
        {
            Warn("Операция уже выполняется. Дождитесь строки «Готово» в журнале и повторите.");
            return false;
        }

        var result = DarkDialog.Show(
            this,
            "Данные будут ПЕРЕМЕЩЕНЫ (не скопированы) в portable-папку, а на прежних путях останутся junction-ссылки.\n\n" +
            "Это делается один раз при сборке/применении. Откат вручную нетривиален.\n\n" +
            "Продолжить?",
            "Подтверждение — необратимое действие",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        return result == DialogResult.Yes;
    }

    private AutoBuildRequest BuildRequest()
    {
        return new AutoBuildRequest
        {
            AppName = _appName.Text.Trim(),
            PortableRoot = _portableRoot.Text.Trim(),
            MainFolder = _mainFolder.Text.Trim(),
            ApplyAfterBuild = true
        };
    }

    private void OpenResult(PackageBuildResult result)
    {
        _packageFolder.Text = result.PackageFolder;
        LoadPackage();

        // Сразу переводим на вкладку, где с пакетом работают дальше. Иначе оператор остаётся
        // на «Создать пакет», видит, что на других вкладках «ничего не появилось», и не
        // понимает, что пакет уже открыт: связи между вкладками на экране не видно.
        SelectTab(1);
        Append($"Portable-папка готова: {result.PackageFolder}");
        Append("Пакет открыт на вкладке «② Применить / Проверить» — там проверка, применение и откат.");
    }

    private void LoadPackage()
    {
        _loadingPackage = true;
        try
        {
            var packageInput = _packageFolder.Text.Trim();
            _config = null; // при неудачной загрузке не должен остаться СТАРЫЙ пакет
            // Список сборок чистим здесь же, а не после успешной загрузки: иначе на битом
            // пакете оставался список ПРЕДЫДУЩЕГО — путь в поле новый, сборки чужие, и
            // оператор считал пакет открытым, не понимая, почему кнопки серые.
            _builds.Items.Clear();
            _config = ConfigStore.Load(packageInput);
            var packageRoot = ConfigStore.ResolvePortableRoot(packageInput);
            _packageFolder.Text = packageRoot;

            // Запоминаем папку, где лежит пакет — каталог потом найдёт его и соседей.
            AddCatalogRoot(Path.GetDirectoryName(packageRoot.TrimEnd('\\')));

            if (!ConfigStore.HasHiddenManifest(packageRoot))
            {
                var manifestPath = ConfigStore.SavePackage(packageRoot, _config);
                Append($"Legacy profiles.json перенесен в скрытый manifest: {manifestPath}");
            }

            foreach (var build in _config.Profiles)
            {
                _builds.Items.Add(build.Name);
            }

            if (_builds.Items.Count > 0)
            {
                _builds.SelectedIndex = 0;
            }

            Append($"Открыто сборок: {_config.Profiles.Count}.");
        }
        catch (Exception ex)
        {
            // Пустое поле — не ошибка, а «вы ещё ничего не выбрали»: техническое
            // «Путь к настройкам пустой» здесь ничего не объясняло.
            Append(string.IsNullOrWhiteSpace(_packageFolder.Text)
                ? "Пакет не открыт: укажите папку пакета и нажмите «Открыть пакет»."
                : "ОШИБКА: " + ex.Message);
        }
        finally
        {
            _loadingPackage = false;
            UpdateActionStates();
        }
    }

    private void Run(bool apply, OperationMode mode)
    {
        try
        {
            // Занятость проверяем ДО показа оверлея. Раньше «План» и «Пересобрать Run.bat»
            // гарда не имели: они успевали вызвать ShowZipProgress (он сбрасывает проценты,
            // объём и время старта), а RunBusy, увидев _busy, звал onFinally = HideZipProgress
            // и гасил карточку прогресса ЧУЖОЙ, ещё работающей операции. Оператор посреди
            // переноса 60 ГБ видел, как прогресс и ETA исчезли, и решал, что всё зависло.
            if (_busy)
            {
                Warn("Операция уже выполняется. Дождитесь «Готово» в журнале и повторите.");
                return;
            }

            if (string.IsNullOrWhiteSpace(_packageFolder.Text))
            {
                Warn("Сначала укажите папку пакета в поле «Папка пакета» — или выберите пакет в «Библиотеке».");
                return;
            }

            _config ??= ConfigStore.Load(_packageFolder.Text.Trim());
            var name = _builds.SelectedItem?.ToString();
            if (string.IsNullOrWhiteSpace(name))
            {
                if (_config.Profiles.Count == 0)
                {
                    Warn("В этой папке нет собранных пакетов. Откройте корректную portable-папку.");
                    return;
                }

                // Раньше молча брали Profiles[0]: в пакете с несколькими сборками необратимое
                // действие применялось к ПЕРВОЙ, и нигде не было видно к какой именно
                // (read-only кнопки в том же состоянии требуют выбрать сборку, а CLI от этого
                // защищается явно). Если сборка одна — берём её, иначе просим выбрать.
                if (_config.Profiles.Count > 1)
                {
                    Warn("В пакете несколько сборок. Нажмите «Открыть папку» и выберите нужную в списке «Сборка» — иначе неясно, к какой применять.");
                    return;
                }

                name = _config.Profiles[0].Name;
                Append($"Сборка не выбрана — в пакете она одна: «{name}».");
            }

            var build = _config.FindProfile(name);

            // Необратимые действия (перенос данных + junction) — спрашиваем подтверждение.
            if (apply && mode is OperationMode.All or OperationMode.Links)
            {
                if (!TryConfirmAutoApply())
                {
                    Append("Отменено пользователем.");
                    return;
                }
            }
            else if (apply && mode is OperationMode.Registry)
            {
                // Импорт reg меняет ЖИВОЙ реестр под админом и отката не имеет, а рядом есть
                // кнопка «Открыть reg», которая предлагает оператору класть туда свои файлы.
                // Раньше это делалось одним кликом без вопроса.
                // (Проверка занятости не дублируется — она стоит в начале Run.)
                var answer = DarkDialog.Show(
                    this,
                    "Все .reg из пакета будут импортированы в реестр ЭТОЙ машины (под администратором).\n\n" +
                    "Отката нет. Импортируйте только reg из пакетов, которые собрали сами.\n\n" +
                    "Продолжить?",
                    "Подтверждение — импорт реестра",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);
                if (answer != DialogResult.Yes)
                {
                    Append("Отменено пользователем.");
                    return;
                }
            }

            var options = new ExecutionOptions(apply, mode);
            ShowZipProgress(apply ? "Выполняется — применение пакета" : "Считаю план…");
            // Подписка на байтовый прогресс только на время операции (см. ByteProgress).
            PortableEngine.ByteProgress = UpdateByteProgress;
            RunBusy(
                () =>
                {
                    try { return PortableEngine.Execute(build, options, Append); }
                    finally { PortableEngine.ByteProgress = null; }
                },
                // Итог не должен врать. При занятых исходных папках движок возвращает
                // Success=false и список держателей, но НЕ пишет ни одной строки со словом
                // «ОШИБКА» — оператор искал их в журнале, не находил и не понимал, что надо
                // просто закрыть Steam и повторить. Теперь держатели названы прямо в итоге.
                result =>
                {
                    Append(
                        result.Success ? "✔ Готово."
                        : result.BusyHolders is { Count: > 0 }
                            ? $"✖ Не применено: файлы заняты ({string.Join(", ", result.BusyHolders)}). Закройте программы (или Stop.bat пакета) и повторите."
                            : "✖ Завершено с ошибками — смотрите журнал (строки «ОШИБКА»).");

                    // Применение меняет ссылки и реестр — прежний вердикт проверки больше
                    // не описывает реальность (в том числе при частичном успехе).
                    if (apply)
                    {
                        MarkVerifyCardStale();
                    }
                },
                HideZipProgress);
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    // Откат пакета: снять junction и вернуть данные на исходные пути. Показываем сначала
    // ПЛАН (ничего не меняя), и только после подтверждения — реальный возврат.
    private void RestorePackage()
    {
        try
        {
            if (_busy)
            {
                Warn("Операция уже выполняется. Дождитесь «Готово» и повторите.");
                return;
            }

            if (string.IsNullOrWhiteSpace(_packageFolder.Text))
            {
                Warn("Сначала укажите папку пакета в поле «Папка пакета» — или выберите пакет в «Библиотеке».");
                return;
            }

            _config ??= ConfigStore.Load(_packageFolder.Text.Trim());
            var name = _builds.SelectedItem?.ToString();
            if (string.IsNullOrWhiteSpace(name))
            {
                if (_config.Profiles.Count == 0)
                {
                    Warn("В этой папке нет собранных пакетов.");
                    return;
                }

                if (_config.Profiles.Count > 1)
                {
                    Warn("В пакете несколько сборок — нажмите «Открыть папку» и выберите нужную в списке «Сборка».");
                    return;
                }

                name = _config.Profiles[0].Name;
            }

            var build = _config.FindProfile(name);

            // Сначала план в журнал — оператор видит, что именно вернётся.
            PortableEngine.Restore(build, apply: false, Append);

            var answer = DarkDialog.Show(
                this,
                $"Вернуть сборку «{name}» как было?\n\n" +
                "• junction на путях Windows будут сняты\n" +
                "• данные из пакета переедут обратно на исходные пути\n" +
                "• реестр НЕ меняется (прежние значения ключей пакету неизвестны)\n\n" +
                "План уже выведен в журнал. Продолжить?",
                "Подтверждение — вернуть как было",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (answer != DialogResult.Yes)
            {
                Append("Откат отменён пользователем.");
                return;
            }

            Append("⏳ Возвращаю данные на исходные пути…");
            ShowZipProgress("Откат пакета…");
            RunBusy(
                () => PortableEngine.Restore(build, apply: true, Append),
                result =>
                {
                    Append(result.Success
                        ? "✔ Готово: данные возвращены. Папку пакета можно удалить, если всё на месте."
                        : "✖ Откат завершён с ошибками — смотрите журнал (строки «ОШИБКА»).");

                    // Откат снял junction и увёз данные — прежний вердикт устарел так же,
                    // как после применения.
                    MarkVerifyCardStale();
                },
                HideZipProgress);
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    private void StartGameRegistryCapture()
    {
        // Мастер «добавить игру»: проверки + понятная пошаговая инструкция, затем снимок.
        // Гард до показа модального окна: иначе двойной клик открывал два диалога,
        // и второй снимок мог наполовину перезаписать _regSnapshot.
        if (_busy)
        {
            Append("Подождите — операция уже выполняется.");
            return;
        }

        if (_config is null || string.IsNullOrWhiteSpace(_packageFolder.Text))
        {
            // Вкладки «Пакет» на экране нет — так называется КАРТОЧКА внутри вкладки ②.
            // Тот же рассинхрон, что был с несуществующим полем «Portable-папка».
            Warn("Сначала откройте пакет платформы на вкладке «② Применить / Проверить» "
                 + "(кнопка «Открыть пакет») — или выберите его в «Библиотеке».");
            return;
        }

        if (string.IsNullOrWhiteSpace(_gameName.Text))
        {
            Warn("Впишите «Название игры» — под этим именем сохранятся её reg-файлы.");
            _gameName.Focus();
            return;
        }

        var step = DarkDialog.Show(
            this,
            $"Мастер добавления игры «{_gameName.Text.Trim()}» в платформу.\n\n" +
            "1. Сейчас сделаю СНИМОК реестра (до установки).\n" +
            "2. Затем установите игру внутри платформы (Epic/Steam/EA…).\n" +
            "3. После установки нажмите «Шаг 2 — сохранить reg игры» — линкер найдёт новые ветки реестра, " +
            "сохранит их и пропишет в Run.bat (импорт при каждом старте).\n\n" +
            "Файлы игры: если ставите В папку лаунчера — едут сами; на отдельный диск — добавьте ссылку кнопкой «Ссылки».\n\n" +
            "Сделать снимок сейчас?",
            "Мастер: добавить игру",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Information);
        if (step != DialogResult.OK)
        {
            return;
        }

        Append("⏳ Снимок реестра до установки…");
        RunBusy(
            () => RegistryGameCollector.Capture(Append),
            snapshot =>
            {
                _regSnapshot = snapshot;
                Append("✔ Снимок сделан. Установите игру внутри платформы, затем нажмите «Шаг 2 — сохранить reg игры».");
            });
    }

    private void FinishGameRegistryCapture()
    {
        var packageInput = _packageFolder.Text.Trim();
        var profileName = _builds.SelectedItem?.ToString() ?? "";
        var gameName = _gameName.Text.Trim();
        var gameFolder = _gameFolder.Text.Trim();
        var snapshot = _regSnapshot;

        // Валидация ДО тяжёлой фоновой работы — как в Шаге 1. Раньше Шаг 2 не проверял
        // ничего: при пустом «Название игры» оператор видел «⏳ Сохраняю reg игры…», а затем
        // сырую ошибку из коллектора; при пустом манифесте — англоязычный
        // ArgumentOutOfRangeException (гард ниже был недостижим, т.к. config.Profiles[0]
        // обращался раньше).
        if (_busy)
        {
            Warn("Операция уже выполняется. Дождитесь «Готово» и повторите.");
            return;
        }

        if (string.IsNullOrWhiteSpace(packageInput))
        {
            Warn("Сначала укажите папку пакета платформы в поле «Папка пакета».");
            return;
        }

        if (string.IsNullOrWhiteSpace(gameName))
        {
            Warn("Впишите «Название игры» — по нему называется папка reg-файлов в пакете.");
            _gameName.Focus();
            return;
        }

        if (_config is not null && _config.Profiles.Count == 0)
        {
            Warn("В пакете нет собранных сборок — откройте корректную portable-папку.");
            return;
        }

        if (snapshot is null)
        {
            // Без снимка захват идёт только по токенам имени/папки — это рабочий режим
            // для УЖЕ установленной игры, но пользователь должен понимать, что diff
            // «до/после установки» не используется (мог просто забыть Шаг 1).
            Append("Внимание: снимок reg (Шаг 1) не делался — ищу только по имени/папке игры, без сравнения «до/после».");
        }

        Append("⏳ Сохраняю reg игры и пересобираю Run.bat…");

        // Тяжёлый reg-экспорт + пересборку Run.bat делаем в одном фоновом проходе
        // (без вложенного RunBusy), а обновление UI — в onSuccess.
        RunBusy(
            () =>
            {
                var count = RegistryGameCollector.CaptureGameRegistry(
                    packageInput, profileName, gameName, gameFolder, snapshot, Append);

                var config = ConfigStore.Load(packageInput);
                if (string.IsNullOrWhiteSpace(profileName) && config.Profiles.Count == 0)
                {
                    throw new InvalidOperationException("В пакете нет собранных сборок — откройте корректную portable-папку.");
                }

                var profile = string.IsNullOrWhiteSpace(profileName)
                    ? config.Profiles[0]
                    : config.FindProfile(profileName);
                // Результат больше не игнорируем: провал пересборки Run.bat означает, что на
                // клиенте reg новой игры не импортируется (см. тот же фикс в SaveGamesState).
                var res = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), Append);
                if (!res.Success)
                {
                    throw new InvalidOperationException(
                        $"Reg игры захвачен (файлов: {count}), но пересобрать Run.bat не удалось — пакет раздавать нельзя. Смотрите «ОШИБКА» выше.");
                }

                return count;
            },
            count =>
            {
                // Снимок одноразовый: если оставить, захват СЛЕДУЮЩЕЙ игры посчитает
                // diff против старого снимка и утащит ключи прошлой игры в новую.
                _regSnapshot = null;
                LoadPackage();
                Append($"Reg-захват игры завершен. Файлов: {count}.");
            });
    }

    private void RefreshPlatformRegistry()
    {
        try
        {
            _config ??= ConfigStore.Load(_packageFolder.Text.Trim());
            var name = _builds.SelectedItem?.ToString();
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidOperationException("Сначала откройте portable-папку и выберите сборку.");
            }

            var profile = _config.FindProfile(name);
            var config = _config;
            Append("⏳ Обновляю reg платформы…");
            RunBusy(
                () =>
                {
                    var count = RegistryGameCollector.RefreshExistingRegistryFiles(profile, Append);
                    ConfigStore.SavePackage(profile.ConfigDirectory, config);
                    return count;
                },
                count => Append($"Обновление reg платформы завершено. Файлов: {count}."));
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    private void InspectPackage()
    {
        try
        {
            // См. Run: гард обязан стоять до ShowZipProgress, иначе гасит прогресс чужой операции.
            if (_busy)
            {
                Warn("Операция уже выполняется. Дождитесь «Готово» в журнале и повторите.");
                return;
            }

            var packageInput = _packageFolder.Text.Trim();
            var selected = _builds.SelectedItem?.ToString();
            var profile = RequireSelectedProfile();
            Append("⏳ Проверяю пакет…");
            ShowZipProgress("Проверка пакета…");

            // Проверка делает рекурсивный обход дисков — выполняем в фоне.
            // profile/selected/packageInput захвачены заранее; в фоне только
            // Append (маршалится) и файловые операции, без доступа к контролам.
            var details = new List<string>();
            RunBusy<VerifySummary>(
                () =>
                {
                    var linksOk = 0;
                    var report = PackageVerifier.Verify(packageInput, selected);
                    // Вердикт — от верификатора: он один знает разницу между «сломано» и
                    // «ещё не применено». Раньше UI считал проблемы сам и записывал в них
                    // каждую непоставленную ссылку — здоровый непримененный пакет получал
                    // «проблем: 2».
                    var problems = report.ErrorCount;
                    var state = report.State;

                    // Замечания в карточке — это РЕАЛЬНЫЕ ошибки верификатора, а не только
                    // непоставленные ссылки. Раньше список набирался исключительно из обхода
                    // ссылок: если ссылки в порядке (3/3), а ошибки были в другом месте, карточка
                    // показывала «Проблем: 2 · раздавать нельзя» и тут же «замечаний нет».
                    // Оператор видел приговор без причины и не знал, что чинить.
                    foreach (var issue in report.Issues
                                 .Where(i => i.Severity.Equals("error", StringComparison.OrdinalIgnoreCase))
                                 .Take(6))
                    {
                        details.Add($"ERR  {issue.Message}");
                    }

                    using (var writer = new StringWriter())
                    {
                        PackageVerifier.WriteText(report, writer);
                        foreach (var line in writer.ToString()
                                     .Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries))
                        {
                            Append(line);
                        }
                    }

                    var portableRoot = PathTokens.Expand(profile.PortableRoot, profile);
                    Append($"Проверка пакета: {portableRoot}");
                    Append($"  ссылок: {profile.AllLinks().Count()}, reg в manifest: {profile.AllRegistryFiles().Count()}, батников: {profile.AllBatches().Count()}");

                    foreach (var link in profile.AllLinks())
                    {
                        var source = PathTokens.Expand(link.Source, profile);
                        var target = PathTokens.Expand(link.Target, profile);
                        var exists = Directory.Exists(source) || File.Exists(source);
                        var isLink = exists && File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint);
                        // «OK» — только если ссылка ведёт В ЭТОТ пакет. Раньше любая ссылка
                        // считалась своей: строка «link OK» стояла под ошибкой «ведёт не туда»,
                        // и журнал противоречил сам себе.
                        var actual = isLink ? ResolveJunction(source) : null;
                        var ours = isLink && (actual is null || string.Equals(
                            Path.GetFullPath(actual).TrimEnd('\\'), Path.GetFullPath(target).TrimEnd('\\'),
                            StringComparison.OrdinalIgnoreCase));
                        if (ours)
                        {
                            linksOk++;
                        }
                        else if (details.Count < 3)
                        {
                            details.Add(isLink
                                ? $"ERR  {source} — ссылка ведёт в другое место: {actual}"
                                : exists
                                    ? $"…  {source} — ещё не ссылка, данные на месте"
                                    : $"ERR  {source} — нет на диске");
                        }

                        Append(ours
                            ? $"  link OK: {source} -> {target}"
                            : isLink
                                ? $"  link ЧУЖАЯ: {source} -> {actual} (ожидалось {target})"
                                : $"  link {(exists ? "НЕ ссылка" : "нет")}: {source} -> {target}");
                    }

                    var regCount = new[] { ".portable\\Registry", "Registry", "Reg" }
                        .Select(folder => Path.Combine(portableRoot, folder))
                        .Where(Directory.Exists)
                        .Sum(folder => Directory.GetFiles(folder, "*.reg", SearchOption.AllDirectories).Length);
                    Append($"  reg-файлов на диске: {regCount}");

                    var batchesOk = true;
                    foreach (var batch in profile.AllBatches())
                    {
                        var path = PathTokens.Expand(batch.Path, profile);
                        if (!File.Exists(path))
                        {
                            batchesOk = false;
                            Append($"  batch нет: {path}");
                            continue;
                        }

                        var text = File.ReadAllText(path);
                        var regImport = text.Contains("reg import", StringComparison.OrdinalIgnoreCase) ? "reg OK" : "reg НЕТ";
                        // Новый Run.bat ставит ссылки через `call :relink`, старый — через mklink.
                        var hasLinks = text.Contains("mklink", StringComparison.OrdinalIgnoreCase)
                            || text.Contains(":relink", StringComparison.OrdinalIgnoreCase)
                            || text.Contains("call :link", StringComparison.OrdinalIgnoreCase);
                        var links = hasLinks ? "links OK" : "links НЕТ";
                        Append($"  batch OK: {path} ({regImport}, {links})");
                    }

                    // Игры без reg-файла — самая частая причина «в клубе игра не видна».
                    var games = profile.Games;
                    var gamesNoReg = games.Count(g => g.RegistryFiles.Count == 0);

                    // Переносимость печатаем здесь же, а не отдельной кнопкой: оператор
                    // спрашивает «пакет цел?» и «его можно увозить в клуб?» одновременно, а
                    // ответы разные — целый пакет вполне может не завестись на чужом ПК.
                    // Отдельная кнопка не влезла в карточку (визуальный тест показал обрезку),
                    // да и лишний клик тут ни к чему.
                    try
                    {
                        var readiness = ReadinessAudit.Inspect(packageInput, _ => { });
                        ReadinessAudit.Print(readiness, Append);
                    }
                    catch (Exception ex)
                    {
                        Append("Проверка переносимости пропущена: " + ex.Message);
                    }

                    return new VerifySummary(
                        linksOk,
                        profile.AllLinks().Count(),
                        regCount,
                        batchesOk,
                        gamesNoReg,
                        games.Count,
                        problems,
                        state,
                        MeasureFolder(portableRoot, CancellationToken.None),
                        details.Count > 0 ? string.Join(Environment.NewLine, details) : "замечаний нет",
                        DateTime.Now,
                        profile.Name);
                },
                summary =>
                {
                    UpdateVerifyCard(summary);
                    MarkCatalogPackage(packageInput, summary.State, summary.Problems);
                    _settings.Save();
                    ApplyCatalogFilter();
                    Append(summary.State switch
                    {
                        PackageState.Ok => "✔ Итог: пакет исправен, проблем не найдено.",
                        PackageState.NotApplied => "✔ Итог: пакет цел, но на этом ПК ещё НЕ применён — нажмите «Сделать всё» (или запустите Run.bat в клубе).",
                        _ => $"✖ Итог: настоящих проблем — {summary.Problems}. Пакет раздавать нельзя, смотрите строки выше."
                    });
                },
                HideZipProgress);
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    private void OpenRegistryFolder()
    {
        try
        {
            var profile = RequireSelectedProfile();
            var folder = Path.Combine(PathTokens.Expand(profile.PortableRoot, profile), ConfigStore.PortableDirectoryName, "Registry");
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    private void OpenGameRegistryFolder()
    {
        try
        {
            var profile = RequireSelectedProfile();
            var folder = Path.Combine(PathTokens.Expand(profile.PortableRoot, profile), ConfigStore.PortableDirectoryName, "Registry", "Games");
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    private void OpenPackageFolder()
    {
        try
        {
            var profile = RequireSelectedProfile();
            var folder = PathTokens.Expand(profile.PortableRoot, profile);
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    private void ExportZipFromUi()
    {
        try
        {
            var profile = RequireSelectedProfile();
            var root = PathTokens.Expand(profile.PortableRoot, profile);
            if (!Directory.Exists(root))
            {
                Append("Пакет не найден: " + root);
                return;
            }

            var defaultName = (Path.GetFileName(root.TrimEnd('\\')) is { Length: > 0 } n ? n : "package") + "_Portable.zip";
            using var dlg = new SaveFileDialog
            {
                Title = "Сохранить portable-пакет как ZIP",
                Filter = "ZIP-архив (*.zip)|*.zip",
                FileName = defaultName,
                InitialDirectory = Path.GetDirectoryName(root.TrimEnd('\\')) ?? root
            };
            if (dlg.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            var outZip = dlg.FileName;
            Append("⏳ Пакую в ZIP… (большой пакет займёт время, окно не виснет)");
            ShowZipProgress("Упаковка в ZIP…");
            RunBusy<(string Zip, ZipResult Result)>(
                () =>
                {
                    var result = PackageArchiver.CreateZip(root, outZip, Append, UpdateZipProgress);
                    return (outZip, result);
                },
                done =>
                {
                    var zip = done.Zip;
                    // Неполный архив НЕ выдаём за готовый: раздача такого пакета ломает клиентов.
                    if (!done.Result.Complete)
                    {
                        Append("⚠ ZIP создан, но НЕПОЛНЫЙ — раздавать нельзя. Смотрите строки «НЕ ПРОЧИТАНО»/«пропущен файл» выше.");
                    }
                    else
                    {
                        Append("✔ ZIP готов: " + zip);
                    }
                    try
                    {
                        Process.Start(new ProcessStartInfo { FileName = Path.GetDirectoryName(zip)!, UseShellExecute = true });
                    }
                    catch
                    {
                        // открыть папку не критично
                    }
                },
                HideZipProgress);
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    private void CreateLauncherShortcut()
    {
        try
        {
            var profile = RequireSelectedProfile();
            var root = PathTokens.Expand(profile.PortableRoot, profile);
            var runCmd = Path.Combine(root, "Run.bat");
            if (!File.Exists(runCmd))
            {
                Warn("Run.bat не найден в пакете — сначала соберите/примените пакет.");
                return;
            }

            // Иконку берём из exe лаунчера (она в нём зашита). Нет exe — Windows даст дефолтную.
            var mainBatch = profile.AllBatches().FirstOrDefault(b =>
                    Path.GetFileName(PathTokens.Expand(b.Path, profile)).Equals("Run.bat", StringComparison.OrdinalIgnoreCase))
                ?? profile.AllBatches().FirstOrDefault();
            var iconExe = mainBatch is null ? "" : PathTokens.Expand(mainBatch.TargetExe, profile);

            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var lnkPath = Path.Combine(desktop, SafeFolderName(profile.Name) + ".lnk");

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                // «WScript.Shell» — внутреннее имя COM-объекта, оператору оно ничего не
                // говорит. Называем то, что реально выключено, и что с этим делать.
                Warn("Не удалось создать ярлык: в системе отключён Windows Script Host.\n\n"
                     + "Запустите Run.bat из папки пакета напрямую или создайте ярлык вручную "
                     + "(правый клик по Run.bat → «Отправить» → «Рабочий стол»).");
                return;
            }

            // COM-объекты WScript.Shell освобождаем явно в finally — иначе на каждое
            // «Создать ярлык» оставались два неосвобождённых RCW (утечка до GC).
            object? shell = null;
            object? shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType)!;
                dynamic dShell = shell;
                shortcut = dShell.CreateShortcut(lnkPath);
                dynamic dShortcut = shortcut;
                dShortcut.TargetPath = runCmd;
                dShortcut.WorkingDirectory = root;
                if (!string.IsNullOrWhiteSpace(iconExe) && File.Exists(iconExe))
                {
                    dShortcut.IconLocation = iconExe + ",0";
                }

                dShortcut.Description = profile.Name + " (portable)";
                dShortcut.Save();
            }
            finally
            {
                if (shortcut is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
                if (shell is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
            }

            Append($"✔ Ярлык на рабочем столе: {lnkPath}"
                + (File.Exists(iconExe) ? $" (иконка из {Path.GetFileName(iconExe)})" : " (иконка по умолчанию)"));
            Append("  Если перенесёшь пакет в другое место — пересоздай ярлык (он хранит абсолютный путь).");
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: не удалось создать ярлык — " + ex.Message);
        }
    }

    private AppProfile RequireSelectedProfile()
    {
        _config ??= ConfigStore.Load(_packageFolder.Text.Trim());
        var name = _builds.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(name))
        {
            if (_config.Profiles.Count == 1)
            {
                name = _config.Profiles[0].Name;
            }
            else
            {
                throw new InvalidOperationException("Сначала откройте portable-папку и выберите сборку.");
            }
        }

        return _config.FindProfile(name);
    }

    private void Warn(string message)
    {
        Append(message);
        DarkDialog.Show(this, message, "Внимание", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void Append(string message)
    {
        // Колбэк приходит из ФОНОВЫХ операций (сборка/zip/проверка): если окно уже
        // закрыли, Invoke на убитой ручке кидает ObjectDisposedException (краш при
        // выходе), а при уничтоженной ручке InvokeRequired=false и AppendText
        // выполнился бы прямо из фонового потока. Просто молчим.
        if (IsDisposed || Disposing || !IsHandleCreated)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                Invoke(new Action<string>(Append), message);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // окно закрылось между проверкой и Invoke — терять строку лога не страшно
            }

            return;
        }

        var line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";

        // Копим ВСЕ строки отдельно от RichTextBox: фильтр «Ошибки/Успех» перерисовывает
        // журнал из этого списка. Брать текст обратно из RichTextBox нельзя — там уже
        // обрезанный хвост и потеряна классификация.
        _logLines.Add(line);
        if (_logLines.Count > 4000)
        {
            _logLines.RemoveRange(0, 1500);
        }

        // Открытое окно полного журнала держим живым: раньше оно было снимком на момент
        // открытия и не менялось до закрытия — оператор смотрел на утренний журнал весь день.
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        AppendToFullLog(stamp, message);

        var kind = ClassifyLogKind(message);
        if (kind == LogKind.Error) { _logErrors++; }
        else if (kind == LogKind.Success) { _logSuccess++; }

        // Подвал и тосты (макет 2.0): последняя строка видна всегда, итоги всплывают.
        UpdateFooter(message, ClassifyLogColor(message));
        ToastFromLog(message);

        UpdateLogFilterCounters();

        // Строка не проходит текущий фильтр — в файл пишем, на экран нет.
        if (_logFilter != LogKind.Any && kind != _logFilter)
        {
            if (!string.IsNullOrEmpty(_logFile))
            {
                try { File.AppendAllText(_logFile, line); } catch { /* не критично */ }
            }

            return;
        }

        // Мягкий лимит экранного журнала: за длинную смену (планы пакетов, «Проверить
        // все») RichTextBox накапливал мегабайты RTF и каждый Append подлагивал.
        // Режем чанком до 2500, а не по строке за раз — чтобы не платить за трим на
        // каждом вызове. Полная история остаётся в файле лога (_logFile).
        // Строк в RichTextBox теперь больше записей (воздух между записями, подсказки).
        if (_log.Lines.Length > 6000)
        {
            var cut = _log.GetFirstCharIndexFromLine(_log.Lines.Length - 5000);
            _log.Select(0, cut);
            _log.SelectedText = string.Empty;
        }

        // Запись журнала: время, значок, текст, подсказка под ошибкой (Form1.Journal.cs).
        WriteLogEntry(_log, stamp, message, hints: true);
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();

        if (!string.IsNullOrEmpty(_logFile))
        {
            try
            {
                File.AppendAllText(_logFile, line);
            }
            catch
            {
                // запись в файл лога не критична
            }
        }
    }

    // Тип строки журнала. На нём держатся и подсветка, и фильтр «Всё / Ошибки / Успех»:
    // раньше в журнал сыпались десятки строк подряд и найти ошибку глазами было тяжело.
    private enum LogKind { Any, Error, Success, Other }

    private LogKind ClassifyLogKind(string message)
    {
        var color = ClassifyLogColor(message);
        if (color == Danger) { return LogKind.Error; }
        return color == Success ? LogKind.Success : LogKind.Other;
    }

    // Перерисовать журнал под текущий фильтр из накопленных строк.
    private void RebuildLogView()
    {
        _log.SuspendLayout();
        _log.Clear();
        _hintShownAt.Clear();
        _logEntryNo = 0;
        foreach (var line in _logLines)
        {
            var (time, body) = ParseLogLine(line);
            var kind = ClassifyLogKind(body);
            if (_logFilter != LogKind.Any && kind != _logFilter)
            {
                continue;
            }

            WriteLogEntry(_log, time, body, hints: true);
        }

        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
        _log.ResumeLayout();
    }

    private void SetLogFilter(LogKind kind)
    {
        _logFilter = kind;
        UpdateLogFilterCounters();
        RebuildLogView();
    }

    // Счётчики на кнопках фильтра + подсветка активной.
    private void UpdateLogFilterCounters()
    {
        if (_filterAll is null || _filterErrors is null || _filterSuccess is null)
        {
            return;
        }

        _filterErrors.Text = _logErrors > 0 ? $"Ошибки {_logErrors}" : "Ошибки";
        _filterSuccess.Text = _logSuccess > 0 ? $"Успех {_logSuccess}" : "Успех";

        if (_stripBadge is not null)
        {
            _stripBadge.Text = _logErrors > 0 ? _logErrors.ToString() : "";
        }

        foreach (var (button, kind, active) in new[]
                 {
                     (_filterAll, LogKind.Any, Accent),
                     (_filterErrors, LogKind.Error, Danger),
                     (_filterSuccess, LogKind.Success, Success)
                 })
        {
            var on = _logFilter == kind;
            button.BackColor = Color.FromArgb(0, Surface2);
            button.HoverBackColor = on ? Color.FromArgb(0, Surface2) : DesignKit.Blend(TextPrimary, Surface2, 0.06);
            button.ForeColor = on ? active : TextMuted;
            button.HoverForeColor = on ? active : TextPrimary;
            button.Invalidate();
            if (on)
            {
                _filterSlide?.MoveTo(button, DesignKit.Blend(active, Surface2, 0.24), animate: true);
            }
        }
    }

    private Color ClassifyLogColor(string message)
    {
        // «✖ …» — итог с настоящими проблемами («✖ Итог: настоящих проблем — 2», «✖ Игровой
        // диск не подключён», «  ✖ Steam: ПРОБЛЕМЫ (3)»). До 2026-12-12 такие строки шли
        // обычным цветом и мимо фильтра «Ошибки»: в журнале сессии 25.09 три таких итога
        // подряд выглядели как рядовые строки.
        if (message.TrimStart().StartsWith('✖') ||
            message.Contains("ОШИБКА", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("FAIL", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Отказ", StringComparison.OrdinalIgnoreCase))
        {
            return Danger; // мягкий красный — читаем на тёмном
        }

        if (message.StartsWith("✔", StringComparison.Ordinal) ||
            message.StartsWith("☑", StringComparison.Ordinal) ||
            message.Contains("VERIFY OK", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("успеш", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Готово", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("готов:", StringComparison.OrdinalIgnoreCase))
        {
            return Success;
        }

        if (message.Contains("Внимание", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("⚠", StringComparison.Ordinal) ||
            message.Contains("ПРОПУСК", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Пропущен", StringComparison.OrdinalIgnoreCase))
        {
            return Accent2;
        }

        if (message.StartsWith("⏳", StringComparison.Ordinal))
        {
            return TextMuted;
        }

        return _log.ForeColor;
    }

    private static string BuildLogFilePath()
    {
        try
        {
            var baseDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            var dir = Path.Combine(baseDir, "Logs");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, $"session-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        }
        catch
        {
            return "";
        }
    }

    private void ShowZipProgress(string text)
    {
        if (_zipOverlay == null)
        {
            // Карточка выполнения по макету v3: заголовок операции, крупный процент,
            // объём «сделано из всего», справа — скорость и остаток времени, снизу полоса.
            // Раньше был безликий marquee «выполняется…»: на переносе 60 ГБ оператор не знал,
            // идёт ли дело вообще и сколько ждать — и закрывал окно посреди robocopy.
            var overlay = new Panel
            {
                Size = new Size(560, 126),
                BackColor = Surface2,
                Padding = new Padding(18, 14, 18, 16),
                Visible = false
            };
            var label = new Label
            {
                Dock = DockStyle.Top,
                Height = 26,
                ForeColor = TextPrimary,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI Semibold", 10.5F),
                TextAlign = ContentAlignment.MiddleLeft,
                Text = text
            };
            // Строка цифр: слева «43 %  26,1 ГБ из 60,4 ГБ», справа «~7 мин · 74 МБ/с».
            var stats = new Label
            {
                Dock = DockStyle.Top,
                Height = 34,
                ForeColor = TextMuted,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 9F),
                TextAlign = ContentAlignment.MiddleLeft,
                Text = ""
            };
            var eta = new Label
            {
                Dock = DockStyle.Right,
                Width = 210,
                ForeColor = TextDim,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 8.5F),
                TextAlign = ContentAlignment.MiddleRight,
                Text = ""
            };
            stats.Controls.Add(eta);
            var bar = new ProgressBar
            {
                Dock = DockStyle.Bottom,
                Height = 10,
                Style = ProgressBarStyle.Marquee,
                MarqueeAnimationSpeed = 22
            };
            var note = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 22,
                ForeColor = TextFaint,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 8F),
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "Окно можно свернуть — операция продолжится. Повторный запуск заблокирован до конца."
            };
            var spacer = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };
            // Fill добавляем первым (докуется последним), затем bottom-ы и top-ы.
            overlay.Controls.Add(spacer);
            overlay.Controls.Add(note);
            overlay.Controls.Add(bar);
            overlay.Controls.Add(stats);
            overlay.Controls.Add(label);

            _zipOverlay = overlay;
            _zipBarLabel = label;
            _zipStatsLabel = stats;
            _zipEtaLabel = eta;
            _zipBar = bar;
            Controls.Add(overlay);
            Resize += (_, _) => { if (_zipOverlay is { Visible: true }) PositionZipOverlay(); };
        }

        _zipBarLabel!.Text = text;
        // Новая операция — сбрасываем цифры и возвращаем «бегущую» полосу до первых данных.
        _progressStartedUtc = DateTime.UtcNow;
        if (_zipStatsLabel is not null) { _zipStatsLabel.Text = "подготовка…"; }
        if (_zipEtaLabel is not null) { _zipEtaLabel.Text = ""; }
        if (_zipBar is not null)
        {
            _zipBar.Style = ProgressBarStyle.Marquee;
            _zipBar.MarqueeAnimationSpeed = 22;
        }

        PositionZipOverlay();
        _zipOverlay!.Visible = true;
        _zipOverlay.BringToFront();
    }

    // Прогресс переноса по ОБЪЁМУ (макет v3): проценты, «сделано из всего», скорость и
    // остаток времени. Движок уже считает эти байты для robocopy — раньше они уходили
    // только строкой в журнал и уезжали вверх через пару секунд.
    private void UpdateByteProgress(long done, long total)
    {
        if (IsDisposed || Disposing || !IsHandleCreated)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                Invoke(new Action<long, long>(UpdateByteProgress), done, total);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
            }

            return;
        }

        if (_zipStatsLabel is null || _zipBar is null || total <= 0)
        {
            return;
        }

        var percent = (int)Math.Clamp(done * 100 / total, 0, 100);
        if (_zipBar.Style != ProgressBarStyle.Continuous)
        {
            _zipBar.Style = ProgressBarStyle.Continuous;
            _zipBar.Maximum = 100;
        }

        _zipBar.Value = percent;
        _zipStatsLabel.Text = $"{percent} %     {FormatSize(done)} из {FormatSize(total)}";

        // Скорость и остаток считаем от начала операции: мгновенная скорость на копировании
        // прыгает так, что «осталось» скачет от секунд до часов и доверия не вызывает.
        var elapsed = DateTime.UtcNow - _progressStartedUtc;
        if (_zipEtaLabel is not null && elapsed.TotalSeconds > 3 && done > 0)
        {
            var speed = done / elapsed.TotalSeconds;
            var left = total - done;
            var etaText = speed > 1 ? FormatDuration(TimeSpan.FromSeconds(left / speed)) : "—";
            _zipEtaLabel.Text = $"осталось ~ {etaText} · {FormatSize((long)speed)}/с";
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30) { return $"{bytes / (double)(1L << 30):0.#} ГБ"; }
        if (bytes >= 1L << 20) { return $"{bytes / (double)(1L << 20):0.#} МБ"; }
        if (bytes >= 1L << 10) { return $"{bytes / (double)(1L << 10):0.#} КБ"; }
        return $"{bytes} Б";
    }

    private static string FormatDuration(TimeSpan span)
    {
        if (span.TotalHours >= 1) { return $"{(int)span.TotalHours} ч {span.Minutes} мин"; }
        if (span.TotalMinutes >= 1) { return $"{(int)span.TotalMinutes} мин"; }
        return $"{Math.Max(1, (int)span.TotalSeconds)} с";
    }

    private void PositionZipOverlay()
    {
        if (_zipOverlay == null)
        {
            return;
        }

        _zipOverlay.Location = new Point(
            Math.Max(0, (ClientSize.Width - _zipOverlay.Width) / 2),
            Math.Max(0, ClientSize.Height - _zipOverlay.Height - 48));
    }

    private void UpdateZipProgress(int done, int total)
    {
        if (IsDisposed || Disposing || !IsHandleCreated)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                Invoke(new Action<int, int>(UpdateZipProgress), done, total);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
            }

            return;
        }

        if (_zipBarLabel != null)
        {
            _zipBarLabel.Text = total > 0
                ? $"Упаковка в ZIP… файл {done} из {total}"
                : "Упаковка в ZIP…";
        }
    }

    private void HideZipProgress()
    {
        if (_zipOverlay != null)
        {
            _zipOverlay.Visible = false;
        }
    }

    /// <summary>
    /// Заполнить окно полного журнала ВСЕЙ накопленной историей, без учёта экранного фильтра.
    /// </summary>
    /// <remarks>
    /// Раньше окно копировало экранный RichTextBox (`box.Rtf = _log.Rtf`), а в нём нет строк,
    /// отсечённых фильтром, и хвост подрезан до 2500 строк. Худший случай: оператор с фильтром
    /// «Успех» жмёт в карточке ошибки «Открыть журнал» — и не видит ни одной строки об ошибке,
    /// за которой пришёл. Кнопка «Копировать всё» копировала то же урезанное.
    /// </remarks>
    private void FillFullLogBox()
    {
        if (_fullLogBox is not { IsDisposed: false } box)
        {
            return;
        }

        box.SuspendLayout();
        box.Clear();
        foreach (var line in _logLines)
        {
            var (time, body) = ParseLogLine(line);
            WriteLogEntry(box, time, body, hints: false);
        }

        box.SelectionStart = box.TextLength;
        box.ScrollToCaret();
        box.ResumeLayout();
    }

    // Дописать свежую строку в открытое окно полного журнала (если оно открыто).
    private void AppendToFullLog(string time, string message)
    {
        if (_fullLogBox is not { IsDisposed: false } box)
        {
            return;
        }

        try
        {
            WriteLogEntry(box, time, message, hints: false);
        }
        catch (ObjectDisposedException)
        {
            _fullLogBox = null;
        }
    }

    private void OpenFullLog()
    {
        // Одно окно на всё приложение: каждый клик «⤢» создавал новую немодальную форму с
        // полной RTF-копией журнала, и они не диспозились — за смену накапливались окна.
        if (_fullLogWindow is { IsDisposed: false })
        {
            FillFullLogBox(); // окно могло быть открыто давно — перечитываем историю
            _fullLogWindow.BringToFront();
            _fullLogWindow.Activate();
            return;
        }

        var win = new Form
        {
            Text = "Журнал — полный",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(960, 640),
            MinimumSize = new Size(480, 320),
            BackColor = Bg
        };
        _fullLogWindow = win;
        win.FormClosed += (_, _) =>
        {
            _fullLogWindow = null;
            _fullLogBox = null;
            win.Dispose();
        };

        // RichTextBox (не TextBox): сохраняем цветовую подсветку строк через Rtf —
        // раньше полный журнал был монохромным, ошибки в нём не выделялись.
        var box = new RichTextBox
        {
            ReadOnly = true,
            Dock = DockStyle.Fill,
            ScrollBars = RichTextBoxScrollBars.Both,
            WordWrap = true,
            Font = new Font(UiFonts.Text, 10F),
            BackColor = LogBg,
            ForeColor = LogFg,
            BorderStyle = BorderStyle.None
        };
        _fullLogBox = box;
        FillFullLogBox();

        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 52,
            FlowDirection = FlowDirection.RightToLeft,
            BackColor = Surface,
            Padding = new Padding(8)
        };
        var copy = MainButton("Копировать всё");
        copy.Width = 150;
        copy.Click += (_, _) =>
        {
            try { if (box.Text.Length > 0) { Clipboard.SetText(box.Text); } } catch { }
        };
        var save = MainButton("Сохранить в файл");
        save.Width = 170;
        save.Click += (_, _) =>
        {
            using var d = new SaveFileDialog { Filter = "Журнал (*.log;*.txt)|*.log;*.txt", FileName = "ClubPortableLinker.log" };
            if (d.ShowDialog(win) == DialogResult.OK)
            {
                try { File.WriteAllText(d.FileName, box.Text); }
                catch (Exception ex) { DarkDialog.Show(win, ex.Message); }
            }
        };
        var openDir = MainButton("Папка лога");
        openDir.Width = 130;
        openDir.Click += (_, _) =>
        {
            try
            {
                if (!string.IsNullOrEmpty(_logFile))
                {
                    Process.Start(new ProcessStartInfo { FileName = Path.GetDirectoryName(_logFile)!, UseShellExecute = true });
                }
            }
            catch { }
        };
        bar.Controls.AddRange(new Control[] { copy, save, openDir });

        win.Controls.Add(box);
        win.Controls.Add(bar);
        box.SelectionStart = box.TextLength;
        box.ScrollToCaret();
        win.Show(this);
    }

    // Куда на самом деле ведёт junction/symlink. null — прочитать не удалось.
    private static string? ResolveJunction(string path) => PackageVerifier.ResolveLinkTarget(path);
}
