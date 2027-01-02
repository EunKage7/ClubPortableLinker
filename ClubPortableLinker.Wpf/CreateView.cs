namespace ClubPortableLinker.Wpf;

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

// «Создать пакет»: мастер, сборка уже установленной программы и сборка через установщик.
//  • Мастер — «нажал и забыл» (WizardView).
//  • Уже установлено — программа стоит на C:, линкер сам находит её папки и реестр (--auto-folder).
//  • Через установщик — снимок до, установка, снимок после, сборка из разницы. Без установщика —
//    «снимок и ставлю сам» (архивы, портабл-сборки, игра, скачанная внутри лаунчера).
// Название и «Куда собрать» общие для всех трёх способов.
public sealed class CreateView : UserControl
{
    private readonly WizardView _wizard;
    private readonly TextBox _name = new();
    private readonly TextBox _dest = new();
    private TextBlock _destHint = null!;
    private readonly TextBox _mainFolder = new();
    private readonly TextBox _installer = new();
    private readonly Button _build = Ui.Btn("Собрать портабл", "Primary");
    private readonly Button _step1 = Ui.Btn("Шаг 1 — снимок и установщик");
    private readonly Button _step2 = Ui.Btn("Шаг 2 — собрать портабл", "Primary");
    private readonly TextBlock _snapshotState = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 4, 0, 0) };
    private readonly LogPane _log = new();
    private readonly BusyBar _busy = new();
    private readonly Border _result = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _resultText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 14.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<(string Key, Button Button)> _modes = [];
    private readonly Grid _manual = new();
    private string _mode = "wizard";
    private string? _gamesDisk;
    private string _lastAutoName = "";
    private string? _lastPackage;
    private InstallSnapshot? _snapshot;
    private bool _snapshotWithoutInstaller;

    // Пакет собран — окно обновляет библиотеку и открывает его в «Применить / Проверить».
    public event Action<string>? PackageBuilt;

    // Открыть пакет в «Применить / Проверить» (кнопка в итоге).
    public event Action<string>? OpenInApply;

    public event Action<string>? Logged;


    public CreateView(WizardView wizard)
    {
        _wizard = wizard;
        _wizard.NameText = () => _name.Text;
        _wizard.DestinationText = () => _dest.Text;
        _wizard.FillTarget = (name, dest) => { _name.Text = name; _dest.Text = dest; };
        _log.Logged += line => Logged?.Invoke(line);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var root = new DockPanel { Margin = new Thickness(28, 24, 28, 24) };

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        header.Children.Add(new TextBlock { Text = "Создать пакет", Style = Ui.Res<Style>("H1") });
        header.Children.Add(new TextBlock
        {
            Text = "Программа переезжает в папку на игровом диске, на старых путях остаются ссылки, реестр ложится в пакет. Run.bat поднимает всё на чистом ПК.",
            Style = Ui.Res<Style>("MutedText"), FontSize = 14, Margin = new Thickness(0, 8, 0, 0)
        });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // ── способ ──
        var segs = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
        foreach (var (key, label, tip) in new[]
                 {
                     ("wizard", "Мастер · рекомендуется", "Выбрал exe, установщик или папку — линкер сам решит, нужен ли пакет, поставит, запустит, соберёт, проверит и отрепетирует чистый ПК."),
                     ("folder", "Уже установлено", "Программа уже стоит на этом ПК. Линкер найдёт её папки и ветки реестра, перенесёт в пакет и поставит ссылки."),
                     ("installer", "Через установщик", "Снимок системы до установки и после: в пакет попадёт всё, что поставил установщик. Без установщика — снимок, а ставишь сам.")
                 })
        {
            var button = new Button { Content = label, Style = Ui.Res<Style>("Ghost"), Margin = new Thickness(0, 0, 8, 0), ToolTip = tip, Padding = new Thickness(16, 9, 16, 9) };
            System.Windows.Automation.AutomationProperties.SetName(button, label);
            var k = key;
            button.Click += (_, _) => ShowMode(k);
            segs.Children.Add(button);
            _modes.Add((key, button));
        }

        DockPanel.SetDock(segs, Dock.Top);
        root.Children.Add(segs);

        DockPanel.SetDock(_wizard.SourceCard, Dock.Top);
        root.Children.Add(_wizard.SourceCard);

        // ── что и куда ──
        var target = new Grid();
        target.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        target.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        target.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var nameRow = Ui.LabeledRow("Название пакета", Ui.Field(_name, "например, Steam", "Название пакета"));
        var pickDest = Ui.Btn("Выбрать…", tip: "Базовая папка на игровом диске. Линкер добавит подпапку с названием программы.");
        var openDest = Ui.Btn("Открыть", tip: "Открыть в Проводнике папку пакета (или ближайшую существующую, если пакета ещё нет).");
        pickDest.Click += (_, _) => PickDestination();
        openDest.Click += (_, _) => Ui.Open(string.IsNullOrWhiteSpace(_dest.Text) ? AutoDestination() : _dest.Text, _log.Append);
        var destRow = Ui.LabeledRow("Куда собрать — папка на игровом диске", Ui.Field(_dest, "", "Куда собрать пакет", out _destHint), pickDest, openDest);
        Grid.SetColumn(destRow, 2);
        target.Children.Add(nameRow);
        target.Children.Add(destRow);
        var targetCard = Ui.Card(new StackPanel { Children = { Ui.Caption("Название и папка"), target } });
        DockPanel.SetDock(targetCard, Dock.Top);
        root.Children.Add(targetCard);
        _name.TextChanged += (_, _) => OnNameChanged();
        _dest.TextChanged += (_, _) => UpdateGates();

        // ── страницы способов ──
        var pages = new Grid();
        pages.Children.Add(_wizard);
        pages.Children.Add(BuildManual());
        root.Children.Add(pages);

        scroll.Content = root;
        Content = scroll;

        AllowDrop = true;
        DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) { e.Handled = true; AcceptDropped(files[0]); } };

        OperationGate.Changed += UpdateGates;
        Loaded += (_, _) =>
        {
            _gamesDisk ??= SafeGamesDisk();
            UpdateDestHint();
            UpdateGates();
        };
        ShowMode("wizard");
    }

    // Вход из шапки («Портировать программу») или из «Лаунчеров на ПК» (готовая папка).
    public void Prepare(string? source = null, string mode = "wizard")
    {
        ShowMode(mode);
        if (mode == "wizard") _wizard.Prepare(source);
        else if (source is not null) Accept(source);
    }


    private FrameworkElement BuildManual()
    {
        _manual.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _manual.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _manual.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _manual.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 160 });

        // Уже установлено
        var pickMain = Ui.Btn("Выбрать…", tip: "Главная папка установленной программы, например C:\\Program Files (x86)\\Steam");
        var openMain = Ui.Btn("Открыть", tip: "Открыть эту папку в Проводнике");
        pickMain.Click += (_, _) =>
        {
            if (Ui.PickFolder(this, "Главная папка установленной программы", _mainFolder.Text) is { } folder) Accept(folder);
        };
        openMain.Click += (_, _) => Ui.Open(_mainFolder.Text, _log.Append);
        _build.Click += (_, _) => BuildFromFolder();
        _build.ToolTip = "Линкер найдёт папки программы на C:, её ветки реестра и службы, перенесёт данные в пакет и поставит ссылки. Перед этим спросит подтверждение.";
        var folderPage = Ui.Card(new StackPanel
        {
            Children =
            {
                Ui.Caption("Уже установлено", "программа стоит на этом ПК"),
                Ui.LabeledRow("Главная папка программы", Ui.Field(_mainFolder, "C:\\Program Files\\…", "Главная папка программы"), pickMain, openMain),
                Ui.Buttons(_build),
                new TextBlock { Text = "Частый случай. Нужен полный захват любого реестра — способ «Через установщик».", Style = Ui.Res<Style>("MutedText") }
            }
        });
        folderPage.Tag = "folder";
        _mainFolder.TextChanged += (_, _) => UpdateGates();

        // Через установщик
        var pickInstaller = Ui.Btn("Выбрать…", tip: "Exe или msi установщика. Можно вставить ссылку на установщик — линкер скачает его сам.");
        pickInstaller.Click += (_, _) => PickInstaller();
        _step1.ToolTip = "Снимок папок и реестра. С установщиком — запустит его. Без установщика — только снимок, а программу ставишь сам.";
        _step2.ToolTip = "Сравнит систему со снимком шага 1, найдёт новые папки и ветки реестра и соберёт пакет.";
        _step1.Click += (_, _) => StartSnapshot();
        _step2.Click += (_, _) => BuildFromSnapshot();
        _snapshotState.Foreground = Ui.Brush("Muted");
        var installerPage = Ui.Card(new StackPanel
        {
            Children =
            {
                Ui.Caption("Через установщик", "снимок до и после установки"),
                Ui.LabeledRow("Файл установщика или ссылка на него (пусто — «снимок и ставлю сам»)", Ui.Field(_installer, "setup.exe, .msi или https://…", "Файл установщика"), pickInstaller),
                Ui.Buttons(_step1, _step2),
                _snapshotState
            }
        });
        installerPage.Tag = "installer";
        _installer.TextChanged += (_, _) => UpdateGates();

        Grid.SetRow(folderPage, 0);
        Grid.SetRow(installerPage, 0);
        _manual.Children.Add(folderPage);
        _manual.Children.Add(installerPage);

        // итог сборки
        var openPkg = Ui.Btn("Открыть папку пакета", margin: new Thickness(8, 0, 0, 0));
        var toApply = Ui.Btn("Проверить и применить →", "Primary", margin: new Thickness(8, 0, 0, 0));
        openPkg.Click += (_, _) => Ui.Open(_lastPackage, _log.Append);
        toApply.Click += (_, _) => { if (_lastPackage is not null) OpenInApply?.Invoke(_lastPackage); };
        var resultRow = new DockPanel();
        DockPanel.SetDock(toApply, Dock.Right);
        DockPanel.SetDock(openPkg, Dock.Right);
        resultRow.Children.Add(toApply);
        resultRow.Children.Add(openPkg);
        resultRow.Children.Add(_resultText);
        _result.Child = resultRow;
        _result.Margin = new Thickness(0, 0, 0, 12);
        Grid.SetRow(_result, 1);
        Grid.SetRow(_busy, 2);
        _manual.Children.Add(_result);
        _manual.Children.Add(_busy);
        Grid.SetRow(_log, 3);
        _manual.Children.Add(_log);
        return _manual;
    }

    private void ShowMode(string mode)
    {
        _mode = mode;
        foreach (var (key, button) in _modes)
        {
            Ui.PaintSegment(button, key == mode);
        }

        _wizard.SourceCard.Visibility = mode == "wizard" ? Visibility.Visible : Visibility.Collapsed;
        _wizard.Visibility = mode == "wizard" ? Visibility.Visible : Visibility.Collapsed;
        _manual.Visibility = mode == "wizard" ? Visibility.Collapsed : Visibility.Visible;
        foreach (var card in _manual.Children.OfType<Border>().Where(b => b.Tag is string))
        {
            card.Visibility = (string)card.Tag == mode ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateDestHint();
    }

    // ───────────── поля ─────────────

    private string? SafeGamesDisk()
    {
        try { return PackageOps.PreferredGameDisk(() => new WizardBackend().FindGamesDisk()); }
        catch { return null; }
    }

    private string AutoDestination() =>
        PackageOps.DefaultDestination(string.IsNullOrWhiteSpace(_name.Text) ? "Программа" : _name.Text, _gamesDisk ?? SafeGamesDisk() ?? PackageOps.SystemRoot);

    private void UpdateDestHint()
    {
        if (_destHint is null) return;
        var auto = AutoDestination();
        _destHint.Text = _mode == "wizard"
            ? "авто — мастер сам найдёт игровой диск"
            : "авто: " + auto + (PackageOps.IsOnSystemDisk(auto) ? "  (игрового диска нет!)" : "");
    }

    // Если «Куда собрать» оканчивается прежним именем — переименовать
    // подпапку вслед за названием. Своё назначение оператора не трогаем.
    private void OnNameChanged()
    {
        var next = PackageOps.SafeFolderName(_name.Text);
        var current = _dest.Text.Trim().TrimEnd('\\', '/');
        if (current.Length > 0 && _lastAutoName.Length > 0 && Path.GetFileName(current).Equals(_lastAutoName, StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(current) is { Length: > 0 } parent)
        {
            _dest.Text = Path.Combine(parent, next);
        }

        _lastAutoName = next;
        UpdateDestHint();
    }

    private void PickDestination()
    {
        var picked = Ui.PickFolder(this, "Базовая папка на игровом диске — линкер добавит подпапку с названием", string.IsNullOrWhiteSpace(_dest.Text) ? AutoDestination() : _dest.Text);
        if (picked is null) return;
        try
        {
            _dest.Text = PackageOps.BuildPackageDestination(picked, _name.Text);
            _lastAutoName = PackageOps.SafeFolderName(_name.Text);
        }
        catch (Exception ex)
        {
            _log.Append("ОШИБКА: некорректный путь — " + ex.Message);
        }
    }

    private void PickInstaller()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Установщики|*.exe;*.msi|Все файлы|*.*", Title = "Установщик программы" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) Accept(dialog.FileName);
    }

    // Перетащили: ярлык разворачиваем, а установщик это или готовая программа, решает мастер.
    internal void AcceptDropped(string path)
    {
        if (Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            if (PackageOps.ShortcutTarget(path) is not { } target)
            {
                Ui.Tell(this, "Ярлык никуда не ведёт", $"{Path.GetFileName(path)}\n\nПеретащи саму программу: её папку или exe.");
                return;
            }

            path = target;
        }

        var ext = Path.GetExtension(path);
        var program = File.Exists(path) && (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) || ext.Equals(".msi", StringComparison.OrdinalIgnoreCase));
        if (program || (Directory.Exists(path) && !ConfigStore.HasHiddenManifest(path)))
        {
            if (_wizard.IsBusy)
            {
                Ui.Tell(this, "Мастер ещё работает", "Дождись, пока он закончит, и перетащи ещё раз.");
                return;
            }

            Prepare(path);
            return;
        }

        Accept(path);
    }

    // Ручные способы и выбор в диалоге: папка → «Уже установлено», exe/msi → установщик.
    internal void Accept(string path)
    {
        if (Directory.Exists(path))
        {
            if (ConfigStore.HasHiddenManifest(path))
            {
                // Перетащили готовый пакет — его место в «Применить / Проверить».
                OpenInApply?.Invoke(path);
                return;
            }

            _mainFolder.Text = path;
            if (string.IsNullOrWhiteSpace(_name.Text)) _name.Text = new DirectoryInfo(path).Name;
            ShowMode("folder");
        }
        else if (File.Exists(path) && Path.GetExtension(path) is { } ext && (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) || ext.Equals(".msi", StringComparison.OrdinalIgnoreCase)))
        {
            _installer.Text = path;
            if (string.IsNullOrWhiteSpace(_name.Text)) _name.Text = Path.GetFileNameWithoutExtension(path);
            ShowMode("installer");
        }
        else
        {
            Ui.Tell(this, "Это не подойдёт", $"{Path.GetFileName(path)}\n\nПеретащи папку программы, её ярлык, установщик (.exe или .msi) или готовый пакет.");
        }
    }

    private void UpdateGates()
    {
        var free = !OperationGate.Busy && !_wizard.IsBusy;
        _build.IsEnabled = free && Directory.Exists(_mainFolder.Text.Trim().Trim('"'));
        _step1.IsEnabled = free;
        _step2.IsEnabled = free && _snapshot is not null;
        _snapshotState.Text = _snapshot is null
            ? "Снимка нет. Шаг 1 сделает его и запустит установщик."
            : _snapshotWithoutInstaller
                ? "Снимок сделан. Поставь программу, распакуй архив или скачай игру в лаунчере — потом «Шаг 2»."
                : "Снимок сделан, установщик запущен. Когда установка закончится — «Шаг 2».";
        _snapshotState.Foreground = _snapshot is null ? Ui.Brush("Muted") : Ui.Brush("Amber");
    }

    // ───────────── проверки перед сборкой ─────────────

    // Название и назначение заданы, назначение не на системном диске без согласия.
    private bool EnsureTarget()
    {
        if (string.IsNullOrWhiteSpace(_name.Text))
        {
            Ui.Tell(this, "Нужно название", "Впиши «Название пакета» — по нему называется папка пакета.");
            _name.Focus();
            return false;
        }

        if (string.IsNullOrWhiteSpace(_dest.Text))
        {
            _gamesDisk = SafeGamesDisk();
            _dest.Text = AutoDestination();
            _lastAutoName = PackageOps.SafeFolderName(_name.Text);
            _log.Append("«Куда собрать» не было указано — подставил: " + _dest.Text);
        }

        if (PackageOps.IsOnSystemDisk(_dest.Text) && !Ui.Confirm(this, "Пакет на системном диске",
                $"Пакет будет собран на системном диске:\n{_dest.Text}\n\nЕсли Windows откатывается при перезагрузке, пакет и данные программы пропадут. Для постоянной работы выбери игровой диск.\n\nСобрать на системном диске?",
                "Собрать на C:", "Отмена"))
        {
            _log.Append("Сборка отменена: укажи папку на игровом диске в «Куда собрать».");
            return false;
        }

        return true;
    }

    private bool ConfirmDestinationState(string dest)
    {
        PackageOps.DestinationState state;
        try { state = PackageOps.InspectDestination(dest); }
        catch (Exception ex)
        {
            _log.Append("ОШИБКА: нет доступа к папке назначения — " + ex.Message);
            return false;
        }

        return state switch
        {
            PackageOps.DestinationState.ForeignData => Ui.Confirm(this, "Папка не пуста",
                $"В папке «{dest}» уже есть файлы, и это не пакет линкера.\nСборка добавит данные сюда, вперемешку с чужими. Продолжить?", "Продолжить", "Отмена"),
            PackageOps.DestinationState.OwnPackage => Ui.Confirm(this, "Пакет уже собран",
                $"В папке «{dest}» уже есть пакет.\n\nПересборка перезапишет его описание: правила прошлой сборки, чьи данные лежат в пакете, сохранятся, но сборки и Run.bat будут созданы заново.\n\nПересобрать?", "Пересобрать", "Отмена"),
            _ => true
        };
    }

    private bool ConfirmMove() => Ui.Confirm(this, "Перенос данных",
        "Данные программы будут ПЕРЕМЕЩЕНЫ (не скопированы) в папку пакета, а на прежних путях останутся ссылки.\n\nВернуть как было можно потом из «Применить / Проверить» → «Вернуть как было».\n\nПеред этим закрой программу.\n\nПродолжить?",
        "Перенести", "Отмена");

    private AutoBuildRequest Request() => new()
    {
        AppName = _name.Text.Trim(),
        PortableRoot = _dest.Text.Trim().Trim('"'),
        MainFolder = _mainFolder.Text.Trim().Trim('"'),
        ApplyAfterBuild = true
    };

    // ───────────── Уже установлено ─────────────

    private void BuildFromFolder()
    {
        var main = _mainFolder.Text.Trim().Trim('"');
        if (!Directory.Exists(main))
        {
            _log.Append($"ОШИБКА: папка не найдена — {main}. Проверь, подключён ли диск, и выбери папку заново.");
            return;
        }

        if (!EnsureTarget()) return;
        string dest;
        try
        {
            dest = Path.GetFullPath(_dest.Text.Trim().Trim('"')).TrimEnd('\\');
            if (PackageOps.IsSameOrInside(dest, main))
            {
                Ui.Tell(this, "Не туда", "«Куда собрать» не может быть внутри папки программы — перенос пошёл бы сам в себя. Выбери папку на игровом диске.");
                return;
            }
        }
        catch (Exception ex)
        {
            _log.Append("ОШИБКА: некорректный путь — " + ex.Message);
            return;
        }

        if (!ConfirmDestinationState(dest) || !ConfirmMove())
        {
            _log.Append("Отменено.");
            return;
        }

        var request = Request();
        _ = RunAsync("Собираю портабл из установленной программы…", () => AutoPortableBuilder.BuildFromInstalledFolder(request, _log.Append), OnBuilt);
    }

    // ───────────── Через установщик ─────────────

    private void StartSnapshot()
    {
        var watchOnly = string.IsNullOrWhiteSpace(_installer.Text);
        if (watchOnly && !Ui.Confirm(this, "Снимок без установщика",
                "Файл установщика не указан.\n\nСделать снимок системы и дать тебе поставить программу самому? Подходит для программ из архива, портабл-сборок и игры, которую скачаешь внутри уже собранного лаунчера.\n\nПорядок: снимок сейчас → ставишь или качаешь → «Шаг 2 — собрать портабл».",
                "Сделать снимок", "Отмена", defaultYes: true))
        {
            return;
        }

        if (_snapshot is not null && !Ui.Confirm(this, "Снимок уже есть",
                "Снимок «до установки» уже сделан.\n\nПовторный шаг 1 сотрёт его — собрать пакет по старому снимку будет нельзя. Если программа уже установлена, жми «Шаг 2 — собрать портабл».\n\nВсё равно начать заново?",
                "Начать заново", "Отмена"))
        {
            _log.Append("Шаг 1 отменён: прежний снимок сохранён.");
            return;
        }

        if (!EnsureTarget()) return;
        var input = _installer.Text.Trim().Trim('"');
        var name = _name.Text.Trim();
        _ = RunAsync<(string Installer, InstallSnapshot Snapshot)>(
            watchOnly ? "Снимаю состояние папок и реестра…" : "Готовлю установщик и снимок…",
            () =>
            {
                var installer = watchOnly ? "" : PackageOps.ResolveInstallerPath(input, name, _log.Append);
                if (!watchOnly && !File.Exists(installer)) throw new FileNotFoundException("Установщик не найден: " + installer, installer);
                return (installer, AutoPortableBuilder.CaptureSnapshot(_log.Append));
            },
            result =>
            {
                _snapshot = result.Snapshot;
                _snapshotWithoutInstaller = watchOnly;
                if (watchOnly)
                {
                    _log.Append("✔ Снимок сделан. Теперь поставь программу или скачай игру — потом «Шаг 2 — собрать портабл». Имя папки знать не нужно.");
                }
                else
                {
                    _installer.Text = result.Installer;
                    try
                    {
                        Process.Start(new ProcessStartInfo { FileName = result.Installer, UseShellExecute = true })?.Dispose();
                        _log.Append("✔ Установщик запущен. Установи программу как обычно, потом «Шаг 2 — собрать портабл».");
                    }
                    catch (Exception ex)
                    {
                        _log.Append("ОШИБКА: установщик не запустился — " + ex.Message + ". Снимок сохранён: запусти установщик сам и жми «Шаг 2».");
                    }
                }

                UpdateGates();
            });
    }

    private void BuildFromSnapshot()
    {
        if (_snapshot is not { } snapshot)
        {
            _log.Append("ОШИБКА: сначала «Шаг 1 — снимок и установщик».");
            return;
        }

        if (!EnsureTarget() || !ConfirmDestinationState(_dest.Text.Trim().Trim('"')) || !ConfirmMove())
        {
            _log.Append("Отменено.");
            return;
        }

        var request = Request();
        // «Ставлю сам»: отбор по имени отменяется, берём всё новое (инди, архивы, игра в лаунчере).
        request.TakeAllNewFolders = _snapshotWithoutInstaller;
        _ = RunAsync("Собираю портабл из разницы снимков…", () => AutoPortableBuilder.BuildFromSnapshot(snapshot, request, _log.Append), result =>
        {
            // Снимок одноразовый: повторный шаг 2 посчитал бы разницу поверх уже собранного пакета.
            _snapshot = null;
            OnBuilt(result);
        });
    }

    private void OnBuilt(PackageBuildResult result)
    {
        _lastPackage = result.PackageFolder;
        _log.Append("✔ Пакет собран: " + result.PackageFolder);
        _resultText.Text = "Готово: " + result.PackageFolder;
        _resultText.Foreground = Ui.Brush("Green");
        _result.Visibility = Visibility.Visible;
        PackageBuilt?.Invoke(result.PackageFolder);
    }

    // Тяжёлая работа в фоне, одна на окно. Ошибка — в журнал и итогом, без падения окна.
    private async Task RunAsync<T>(string what, Func<T> work, Action<T> onSuccess)
    {
        if (!OperationGate.TryEnter(what))
        {
            Ui.Tell(this, "Идёт другая операция", $"Сейчас выполняется: {OperationGate.What}. Дождись конца и повтори.");
            return;
        }

        _result.Visibility = Visibility.Collapsed;
        _busy.Start(what);
        _log.Append("⏳ " + what);
        PortableEngine.ByteProgress = OnBytes;
        try
        {
            var result = await Task.Run(work);
            onSuccess(result);
        }
        catch (OperationCanceledException ex)
        {
            _log.Append(ex.Message);
        }
        catch (Exception ex)
        {
            _log.Append("ОШИБКА: " + ex.Message);
            Program.AppendCrashLog("создать пакет (WPF): " + ex);
            _resultText.Text = "Не получилось: " + ex.Message;
            _resultText.Foreground = Ui.Brush("Rose");
            _result.Visibility = Visibility.Visible;
        }
        finally
        {
            PortableEngine.ByteProgress = null;
            _busy.Stop();
            OperationGate.Leave();
            UpdateGates();
        }
    }

    private void OnBytes(long done, long total)
    {
        if (total <= 0) return;
        Dispatcher.BeginInvoke(() => _busy.Progress((double)done / total, $"Переношу: {PackageItem.FormatSize(done)} из {PackageItem.FormatSize(total)}"));
    }
}
