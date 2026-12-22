namespace ClubPortableLinker.Wpf;

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

// «Игры и reg»: какие игры видит лаунчер, какие из них увидит чистый ПК и захват их reg в пакет.
// Пакет выбирается прямо здесь. Файлы игр не трогаем никогда — только их регистрацию (.reg) и манифест.
//
// Что тут есть:
//  • игры платформы: «Найти игры» (спросить лаунчер, увидит ли их чистый ПК), «Захватить reg
//    игр» (забрать недостающие ветки), галочки «какие игры включены» + «Сохранить»;
//  • игра по снимку: Шаг 1 — снимок реестра до установки, Шаг 2 — новые ветки в reg игры;
//  • пакет: обновить reg платформы, папка reg игр, пересобрать Run.bat, открыть папку.
// Любая запись в пакет заканчивается пересборкой Run.bat, и её провал говорится прямо:
// пакет со старым Run.bat не импортирует reg новой игры.
public sealed class GamesView : UserControl
{
    private readonly Library _lib;
    private readonly Dispatcher _ui;
    private readonly WrapPanel _packages = new() { Margin = new Thickness(0, 0, 0, 14) };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _packageLine = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _gameRows = new();
    private readonly TextBlock _gamesHint = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBox _gameFolder = new();
    private readonly TextBox _gameName = new();
    private readonly TextBlock _snapshotState = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly ObservableCollection<string> _out = [];
    private readonly ListBox _outList = new();
    private readonly List<Button> _needPackage = [];
    private readonly Button _finish = new() { Content = "Шаг 2 — сохранить reg игры" };
    private readonly TextBlock _busyText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };

    private string? _path;
    private PortableConfig? _config;
    private AppProfile? _profile;
    private readonly Dictionary<string, GameCoverage> _coverage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _checks = new(StringComparer.OrdinalIgnoreCase);
    private RegistryKeySnapshot? _snapshot;
    private string? _autoName;
    private bool _busy;
    private UIElement? _gameHead;
    private Button? _save;
    private int _lastAdded;
    private readonly ScrollViewer _scroll;

    public event Action<string>? Logged;

    public GamesView(Library lib, Dispatcher ui)
    {
        _lib = lib;
        _ui = ui;
        var stack = new StackPanel { Margin = new Thickness(28, 24, 28, 40) };

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var busy = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        _busyText.Style = Res<Style>("MutedText");
        busy.Children.Add(_busyText);
        DockPanel.SetDock(busy, Dock.Right);
        head.Children.Add(busy);
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = "Игры и reg", Style = Res<Style>("H1") });
        _summary.Style = Res<Style>("MutedText");
        _summary.Text = "Выбери пакет лаунчера. Линкер спросит у лаунчера его игры и скажет, увидит ли их чистый ПК. Файлы игр не трогаются — только их регистрация.";
        titles.Children.Add(_summary);
        head.Children.Add(titles);
        stack.Children.Add(head);

        stack.Children.Add(new TextBlock { Text = "ПАКЕТ", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Res<Brush>("Ash"), Margin = new Thickness(0, 0, 0, 8) });
        stack.Children.Add(_packages);
        _packageLine.Style = Res<Style>("PathText");
        _packageLine.Margin = new Thickness(0, 0, 0, 16);
        stack.Children.Add(_packageLine);

        stack.Children.Add(GamesCard());
        stack.Children.Add(CaptureCard());
        stack.Children.Add(PackageCard());
        stack.Children.Add(OutputCard());
        Content = _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = stack, Focusable = false };
        RenderGames();
        UpdateGates();
    }

    // ───────────── выбор пакета ─────────────

    // Показ раздела: перечитать список пакетов библиотеки (он мог смениться после скана).
    public void RefreshPackages()
    {
        _packages.Children.Clear();
        var items = _lib.Items
            .OrderByDescending(i => i.GameCount)
            .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (items.Count == 0)
        {
            _packages.Children.Add(new TextBlock { Text = "Пакетов не найдено. Добавь папку с пакетами в «Пакеты» или собери пакет мастером.", Style = Res<Style>("MutedText") });
            return;
        }

        foreach (var item in items)
        {
            var on = _path is not null && string.Equals(item.Path, _path, StringComparison.OrdinalIgnoreCase);
            // Число игр приходит из манифеста в фоне — подпись живая, а не снимок на момент показа.
            var text = new ChipLabel(item);
            // Подписка слабая: чипы пересоздаются на каждый показ раздела, и обычные обработчики копились.
            System.ComponentModel.PropertyChangedEventManager.AddHandler(item, text.OnGameCount, nameof(PackageItem.GameCount));
            var chip = new Button { Content = text, Style = Res<Style>("Ghost"), Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(14, 7, 14, 7), ToolTip = item.Path };
            Ui.PaintSegment(chip, on);
            var path = item.Path;
            chip.Click += async (_, _) => await SelectAsync(path);
            _packages.Children.Add(chip);
        }
    }

    private sealed class ChipLabel : TextBlock
    {
        private readonly PackageItem _item;

        public ChipLabel(PackageItem item)
        {
            _item = item;
            Text = ChipText(item);
        }

        public void OnGameCount(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Text = ChipText(_item);
    }

    private static string ChipText(PackageItem item) => item.GameCount > 0 ? $"{item.Name} · игр: {item.GameCount}" : item.Name;

    // Открыть пакет: из чипа или из карточки пакета в библиотеке.
    public async Task SelectAsync(string path)
    {
        if (_busy)
        {
            Say("Подожди — операция ещё идёт.");
            return;
        }

        if (HasUnsavedChecks && !string.Equals(_path, path, StringComparison.OrdinalIgnoreCase)
            && Ui.Confirm(this, "Галочки не сохранены", $"В пакете «{_profile!.Name}» ты поменял галочки игр, но не сохранил. Сохранить перед открытием другого пакета?", "Сохранить", "Не сохранять", defaultYes: true))
        {
            // Не записалось (занято, нет прав) — остаёмся здесь, галочки не теряем.
            await SaveChecksAsync();
            if (HasUnsavedChecks) return;
        }

        if (_path is not null && !string.Equals(_path, path, StringComparison.OrdinalIgnoreCase))
        {
            // Снимок реестра снят для конкретной установки: чужому пакету он не годится.
            _snapshot = null;
            _coverage.Clear();
        }

        _path = path;
        // Пришли из карточки пакета — показываем раздел с начала, а не с прошлой прокрутки.
        _scroll.ScrollToTop();
        RefreshPackages();
        await LoadAsync();
    }

    private string? _loadedPath;

    private async Task LoadAsync()
    {
        if (_path is null) return;
        var path = _path;
        // Тот же пакет перечитываем после захвата reg или повторного клика: несохранённые галочки оставляем.
        var pending = _profile is null || !string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase) ? []
            : _profile.Games.Where(g => _checks.GetValueOrDefault(g.Name, g.Enabled) != g.Enabled).ToDictionary(g => g.Name, g => _checks[g.Name]);
        _packageLine.Text = path + "  ·  читаю манифест…";
        try
        {
            var config = await Task.Run(() => ConfigStore.Load(path));
            if (config.Profiles is null || config.Profiles.Count == 0)
            {
                throw new InvalidOperationException("в манифесте пакета нет ни одной сборки — это не пакет линкера или он недособран.");
            }

            _config = config;
            // Пакет линкера — одна сборка. Несколько бывает у старых сборных пакетов: берём первую
            // и говорим об этом, чтобы оператор не гадал, чьи игры видит.
            _profile = config.Profiles[0];
            _checks.Clear();
            foreach (var g in _profile.Games) _checks[g.Name] = pending.GetValueOrDefault(g.Name, g.Enabled);
            _loadedPath = path;
            var more = config.Profiles.Count > 1 ? $"  ·  сборок в пакете {config.Profiles.Count}, показана «{_profile.Name}»" : "";
            _packageLine.Text = $"{path}  ·  сборка «{_profile.Name}», игр в манифесте: {_profile.Games.Count}{more}";
        }
        catch (Exception ex)
        {
            _config = null;
            _profile = null;
            _packageLine.Text = path + "  ·  не открылся: " + ex.Message;
            Say("✖ Пакет не открылся: " + ex.Message);
        }

        RenderGames();
        PaintSave();
        UpdateGates();
    }

    private string Root => PathTokens.Expand(_profile!.PortableRoot, _profile);

    // ───────────── игры пакета ─────────────

    private UIElement GamesCard()
    {
        var scan = Ghost("Найти игры платформы", "Спросить у лаунчера (Ubisoft, EA, Battle.net, Epic, GOG…), какие игры установлены, и сказать, увидит ли их чистый ПК. Ничего не меняет.");
        scan.Click += async (_, _) => await ScanAsync();
        var sync = Primary("Захватить reg игр", "Забрать в пакет ветки реестра игр, которых там ещё нет, и пересобрать Run.bat. Файлы игр остаются на игровом диске.");
        sync.Click += async (_, _) => await SyncAsync();
        var save = _save = Ghost("Сохранить галочки", "Записать, какие игры включены в пакет, и пересобрать Run.bat.");
        save.Click += async (_, _) => await SaveChecksAsync();
        var body = new StackPanel();
        body.Children.Add(Buttons(scan, sync, save));
        _gameHead = GameHeader();
        body.Children.Add(_gameHead);
        body.Children.Add(_gameRows);
        _gamesHint.Style = Res<Style>("MutedText");
        body.Children.Add(_gamesHint);
        return Card("Игры в пакете", "Галочка — игра включена: Run.bat импортирует её reg на каждом запуске. Снятая галочка после «Сохранить» убирает reg игры в *.reg.off, её ссылки и батники тоже выключаются.", body);
    }

    private static Grid GameColumns()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 120 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star), MinWidth = 120 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 140 });
        return grid;
    }

    private static UIElement GameHeader()
    {
        var grid = GameColumns();
        grid.Margin = new Thickness(12, 16, 12, 6);
        string[] heads = ["", "ИГРА", "ПАПКА", "REG-ФАЙЛ", "НА ЧИСТОМ ПК"];
        for (var i = 0; i < heads.Length; i++)
        {
            var t = new TextBlock { Text = heads[i], FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Res<Brush>("Ash") };
            Grid.SetColumn(t, i);
            grid.Children.Add(t);
        }

        return grid;
    }

    private void RenderGames()
    {
        _gameRows.Children.Clear();
        if (_gameHead is not null) _gameHead.Visibility = _profile is null || (_profile.Games.Count == 0 && _coverage.Count == 0) ? Visibility.Collapsed : Visibility.Visible;
        if (_profile is null)
        {
            _gamesHint.Text = _path is null ? "Сначала выбери пакет выше." : "Пакет не открылся — смотри строку под списком пакетов.";
            return;
        }

        foreach (var game in _profile.Games)
        {
            _coverage.TryGetValue(game.Name, out var cov);
            _gameRows.Children.Add(GameRow(game.Name, game.Links.FirstOrDefault()?.Source ?? cov?.Game.InstallDir ?? "", game.RegistryFiles.FirstOrDefault(), cov, inPackage: true, off: !game.Enabled));
        }

        // Игры, которые платформа помнит, а пакет — нет. В манифест их не пишем (раньше «Найти игры»
        // подмешивало пустые записи прямо в список игр пакета, и «Сохранить» увозило их в манифест).
        var extra = _coverage.Values.Where(c => !_profile.Games.Any(g => g.Name.Equals(c.Game.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (var cov in extra)
        {
            _gameRows.Children.Add(GameRow(cov.Game.Name, cov.Game.InstallDir ?? "", null, cov, inPackage: false));
        }

        var blind = _coverage.Values.Count(c => !c.VisibleOnClient && !_profile.Games.Any(g => !g.Enabled && g.Name.Equals(c.Game.Name, StringComparison.OrdinalIgnoreCase)));
        _gamesHint.Text = _profile.Games.Count == 0 && _coverage.Count == 0
            ? "В пакете игр нет. Поставь игру через лаунчер на игровой диск и нажми «Найти игры платформы» — линкер сам спросит у лаунчера его список."
            : _coverage.Count == 0
                ? "Нажми «Найти игры платформы», чтобы узнать, увидит ли эти игры чистый ПК."
                : blind > 0
                    ? $"Чистый ПК не увидит игр: {blind} из {_coverage.Count}. Нажми «Захватить reg игр»."
                    : $"Все игры платформы ({_coverage.Count}) чистый ПК увидит.";
    }

    private UIElement GameRow(string name, string folder, string? reg, GameCoverage? cov, bool inPackage, bool off = false)
    {
        var grid = GameColumns();
        if (inPackage)
        {
            var on = _checks.GetValueOrDefault(name, true);
            var box = Toggle(on, value => { _checks[name] = value; PaintSave(); }, $"Игра «{name}» включена в пакет");
            grid.Children.Add(box);
        }
        else
        {
            var plus = new TextBlock { Text = "+", FontWeight = FontWeights.Bold, Foreground = Res<Brush>("Amber"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, ToolTip = "Игра есть у платформы, но не в пакете" };
            grid.Children.Add(plus);
        }

        var title = new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0), ToolTip = name };
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);
        var path = new TextBlock { Text = folder.Length == 0 ? "папка неизвестна" : folder, Style = Res<Style>("PathText"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0), ToolTip = folder };
        Grid.SetColumn(path, 2);
        grid.Children.Add(path);
        var regText = new TextBlock
        {
            Text = inPackage ? (string.IsNullOrWhiteSpace(reg) ? "нет reg" : Path.GetFileName(reg)) : "не в пакете",
            Foreground = Res<Brush>(inPackage && !string.IsNullOrWhiteSpace(reg) ? "Soft" : "Amber"),
            FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0), ToolTip = reg
        };
        Grid.SetColumn(regText, 3);
        grid.Children.Add(regText);
        var verdict = new TextBlock
        {
            // Выключенная галочкой игра на чистом ПК не видна намеренно — это не ошибка.
            Text = off ? "выключена галочкой — reg в *.reg.off" : cov is null ? "нажми «Найти игры»" : cov.Verdict,
            Foreground = Res<Brush>(off ? "Ash" : cov is null ? "Ash" : !cov.VisibleOnClient ? "Rose" : cov.InstallDirKnown ? "Green" : "Amber"),
            FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            ToolTip = cov is null ? null : $"{cov.Game.Source}{Environment.NewLine}{string.Join(Environment.NewLine, cov.Game.RegistryKeys.Take(6))}"
        };
        Grid.SetColumn(verdict, 4);
        grid.Children.Add(verdict);

        return new Border
        {
            Background = Res<Brush>(inPackage ? "Panel" : "Bg"), BorderBrush = Res<Brush>("LineSoft"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 6), Child = grid
        };
    }

    private async Task ScanAsync()
    {
        var profile = _profile;
        if (profile is null) return;
        await RunAsync("Спрашиваю платформу, какие игры установлены…", log => GameSync.Analyze(profile, log).ToList(), coverage =>
        {
            _coverage.Clear();
            foreach (var c in coverage) _coverage[c.Game.Name] = c;
            if (coverage.Count == 0)
            {
                Say("Игр этой платформы на ПК не найдено. Если игра точно стоит — проверь, что выбран пакет нужного лаунчера и игровой диск подключён.");
            }
            else
            {
                foreach (var c in coverage)
                {
                    var mark = !c.VisibleOnClient ? "✖" : c.InstallDirKnown ? "✔" : "?";
                    Say($"  {mark} {c.Game.Name} — {c.Verdict} · {c.Game.InstallDir ?? "папка неизвестна"}");
                }

                var blind = coverage.Count(c => !c.VisibleOnClient);
                Say(blind > 0 ? $"⚠ Чистый ПК не увидит игр: {blind} из {coverage.Count}. Нажми «Захватить reg игр»." : $"✔ Все игры платформы ({coverage.Count}) чистый ПК увидит.");
            }

            RenderGames();
        });
    }

    private async Task SyncAsync()
    {
        if (_profile is null || _config is null) return;
        var profile = _profile;
        var config = _config;
        var root = Root;
        var ok = await RunAsync("Забираю в пакет регистрацию игр…", log =>
        {
            var added = GameSync.Sync(profile, root, log);
            var rebuilt = true;
            if (added > 0)
            {
                ConfigStore.SavePackage(ConfigDir(profile), config);
                // Run.bat импортирует reg игр при запуске — без пересборки новые игры не поедут.
                rebuilt = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log).Success;
                PackageIntegrity.Write(root, log);
            }

            return (added, rebuilt);
        }, r =>
        {
            _lastAdded = r.added;
            Say(r.added == 0
                ? "Новых игр для захвата нет — пакет уже полный."
                : r.rebuilt
                    ? $"✔ Игр добавлено в пакет: {r.added}. Run.bat пересобран."
                    : $"⚠ Reg игр забран ({r.added}), но Run.bat пересобрать не удалось — смотри «ОШИБКА» выше. Пакет раздавать нельзя.");
        });
        if (ok && _lastAdded > 0)
        {
            await LoadAsync();
            await ScanAsync();
        }
    }

    private async Task SaveChecksAsync()
    {
        if (_profile is null || _config is null) return;
        if (_profile.Games.Count == 0)
        {
            Say("В пакете нет игр — сохранять нечего. Сначала «Захватить reg игр».");
            return;
        }

        var profile = _profile;
        var config = _config;
        var root = Root;
        var before = profile.Games.ToDictionary(g => g, g => g.Enabled);
        var after = profile.Games.ToDictionary(g => g, g => _checks.GetValueOrDefault(g.Name, g.Enabled));
        var saved = await RunAsync("Сохраняю, какие игры включены, и пересобираю Run.bat…", log =>
        {
            foreach (var (g, on) in after) g.Enabled = on;
            ConfigStore.SavePackage(ConfigDir(profile), config);
            // Run.bat берёт все *.reg пакета глобом: у выключенной игры её reg уходят в *.reg.off.
            GameRegistryToggle.Apply(profile, log);
            var res = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log);
            PackageIntegrity.Write(root, log);
            return (enabled: profile.Games.Count(g => g.Enabled), ok: res.Success);
        }, r => Say(r.ok
            ? $"✔ Сохранено. Включено игр: {r.enabled} из {profile.Games.Count}."
            : $"⚠ Галочки записаны в манифест (включено {r.enabled} из {profile.Games.Count}), но пересобрать Run.bat не удалось — смотри «ОШИБКА» выше. Пакет раздавать нельзя."));
        // Не записалось — галочки остаются «несохранёнными», а не выглядят принятыми.
        if (!saved) foreach (var (g, on) in before) g.Enabled = on;
        RenderGames();
        PaintSave();
    }

    private void PaintSave()
    {
        if (_save is null) return;
        _save.Content = HasUnsavedChecks ? "Сохранить галочки •" : "Сохранить галочки";
        _save.BorderBrush = Res<Brush>(HasUnsavedChecks ? "Amber" : "Line");
    }

    // ───────────── игра по снимку реестра ─────────────

    private UIElement CaptureCard()
    {
        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = "Для лаунчера, которого линкер не умеет спрашивать про игры, или игры, которую «Найти игры» не видит. " +
                   "1) Впиши название, нажми «Шаг 1» — снимок реестра до установки. 2) Поставь игру в лаунчере на игровой диск. " +
                   "3) «Шаг 2» найдёт новые ветки реестра, сохранит их как reg игры и пересоберёт Run.bat. Без снимка Шаг 2 ищет по имени и папке игры — годится для уже установленной.",
            Style = Res<Style>("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        });

        var fields = new Grid();
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        var browse = new Button { Content = "Выбрать", Style = Res<Style>("Ghost"), Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += (_, _) => BrowseGameFolder();
        var folderRow = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        folderRow.Children.Add(browse);
        folderRow.Children.Add(Field(_gameFolder, "D:\\Games\\<игра>", "Папка игры"));
        var left = Labeled("Папка игры (необязательно)", folderRow);
        fields.Children.Add(left);
        var right = Labeled("Название игры", Field(_gameName, "под ним сохранится reg", "Название игры"));
        Grid.SetColumn(right, 2);
        fields.Children.Add(right);
        _gameFolder.TextChanged += (_, _) => AutoName();
        _gameName.TextChanged += (_, _) => UpdateGates();
        body.Children.Add(fields);

        var step1 = Ghost("Шаг 1 — снимок reg", "Снимок реестра ДО установки игры. Сделай его перед тем, как ставить игру в лаунчере.");
        step1.Click += async (_, _) => await SnapshotAsync();
        _finish.Style = Res<Style>("BtnBase");
        _finish.Padding = new Thickness(16, 9, 16, 9);
        _finish.Margin = new Thickness(0, 0, 8, 0);
        _finish.ToolTip = "После установки игры: найти НОВЫЕ ветки реестра, сохранить их как reg этой игры и пересобрать Run.bat.";
        Dim(_finish);
        _finish.Click += async (_, _) => await FinishCaptureAsync();
        _needPackage.Add(_finish);
        var row = Buttons(step1, _finish);
        row.Margin = new Thickness(0, 14, 0, 0);
        body.Children.Add(row);
        _snapshotState.Style = Res<Style>("MutedText");
        _snapshotState.Text = "Снимка нет.";
        body.Children.Add(_snapshotState);
        return Card("Добавить игру по снимку реестра", null, body);
    }

    private void AutoName()
    {
        var folder = _gameFolder.Text.Trim().TrimEnd('\\');
        var guess = folder.Length == 0 ? "" : Path.GetFileName(folder);
        // Имя подставляем, только пока оператор его не правил руками.
        if (_gameName.Text.Length == 0 || _gameName.Text == _autoName)
        {
            _gameName.Text = guess;
            _autoName = guess;
        }
    }

    private void BrowseGameFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Папка, куда лаунчер ставит игру — имя подставится из названия папки" };
        if (Directory.Exists(_gameFolder.Text.Trim())) dialog.InitialDirectory = _gameFolder.Text.Trim();
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) _gameFolder.Text = dialog.FolderName;
    }

    private async Task SnapshotAsync()
    {
        if (_profile is null) return;
        if (_gameName.Text.Trim().Length == 0)
        {
            Say("Впиши «Название игры» — под этим именем сохранятся её reg-файлы.");
            _gameName.Focus();
            return;
        }

        await RunAsync("Снимок реестра до установки…", log => RegistryGameCollector.Capture(log), snap =>
        {
            _snapshot = snap;
            _snapshotState.Text = $"Снимок сделан в {DateTime.Now:HH:mm} для «{_gameName.Text.Trim()}». Поставь игру в лаунчере, затем «Шаг 2».";
            _snapshotState.Foreground = Res<Brush>("Green");
            Say("✔ Снимок сделан. Поставь игру в лаунчере, затем нажми «Шаг 2 — сохранить reg игры».");
        });
    }

    private async Task FinishCaptureAsync()
    {
        if (_profile is null || _path is null) return;
        var name = _gameName.Text.Trim();
        var folder = _gameFolder.Text.Trim();
        if (name.Length == 0)
        {
            Say("Впиши «Название игры» — по нему называется папка reg-файлов в пакете.");
            _gameName.Focus();
            return;
        }

        if (folder.Length > 0 && !Directory.Exists(folder))
        {
            Say($"Папки «{folder}» нет. Проверь путь или очисти поле — тогда поиск пойдёт по имени игры.");
            return;
        }

        var snapshot = _snapshot;
        if (snapshot is null)
        {
            Say("Внимание: снимок (Шаг 1) не делался — ищу только по имени и папке игры, без сравнения «до/после».");
        }

        var path = _path;
        var profileName = _profile.Name;
        var ok = await RunAsync("Сохраняю reg игры и пересобираю Run.bat…", log =>
        {
            var count = RegistryGameCollector.CaptureGameRegistry(path, profileName, name, folder, snapshot, log);
            var profile = ConfigStore.Load(path).FindProfile(profileName);
            // Захват в выключенную галочкой игру не должен тайком включить её reg.
            GameRegistryToggle.Apply(profile, log);
            var res = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log);
            if (res.Success) PackageIntegrity.Write(path, log);
            return (count, ok: res.Success);
        }, r => Say(r.ok
            ? $"✔ Reg игры «{name}» сохранён (файлов: {r.count}), Run.bat пересобран."
            : $"⚠ Reg игры захвачен (файлов: {r.count}), но пересобрать Run.bat не удалось — пакет раздавать нельзя. Смотри «ОШИБКА» выше."));
        if (ok)
        {
            // Снимок одноразовый: со старым снимком захват следующей игры утащил бы ключи этой.
            _snapshot = null;
            _snapshotState.Text = "Снимка нет.";
            _snapshotState.Foreground = Res<Brush>("Muted");
            await LoadAsync();
        }
    }

    // ───────────── пакет ─────────────

    private UIElement PackageCard()
    {
        var refresh = Ghost("Обновить reg платформы", "Перезахватить reg самого лаунчера (не игр) в его текущем состоянии: после входа в аккаунт, смены настроек или обновления.");
        refresh.Click += async (_, _) => await RefreshPlatformAsync();
        var regs = Ghost("Папка reg игр", "Открыть папку с reg-файлами игр пакета — туда можно положить свой .reg вручную.");
        regs.Click += (_, _) =>
        {
            if (_profile is null) return;
            var folder = Path.Combine(Root, ConfigStore.PortableDirectoryName, "Registry", "Games");
            try { Directory.CreateDirectory(folder); } catch (Exception ex) { Say("✖ Папка reg игр не создалась: " + ex.Message); return; }
            Open(folder);
        };
        var rebuild = Ghost("Пересобрать Run.bat", "Перегенерировать Run.bat и Stop.bat пакета. Программу не запускает.");
        rebuild.Click += async (_, _) => await RebuildAsync();
        var open = Ghost("Открыть папку пакета", "Папка пакета в Проводнике.");
        open.Click += (_, _) => { if (_path is not null) Open(_path); };
        return Card("Пакет", "Ничего из этого не трогает файлы игр.", Buttons(refresh, regs, rebuild, open));
    }

    private async Task RefreshPlatformAsync()
    {
        if (_profile is null || _config is null) return;
        var profile = _profile;
        var config = _config;
        await RunAsync("Обновляю reg платформы…", log =>
        {
            var count = RegistryGameCollector.RefreshExistingRegistryFiles(profile, log);
            ConfigStore.SavePackage(ConfigDir(profile), config);
            PackageIntegrity.Write(PathTokens.Expand(profile.PortableRoot, profile), log);
            return count;
        }, count => Say($"✔ Reg платформы обновлён. Файлов: {count}."));
    }

    private async Task RebuildAsync()
    {
        if (_profile is null) return;
        var profile = _profile;
        await RunAsync("Пересобираю Run.bat и Stop.bat…", log => PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log).Success,
            ok => Say(ok ? "✔ Run.bat и Stop.bat пересобраны." : "✖ Run.bat пересобрать не удалось — смотри «ОШИБКА» выше."));
    }

    private static string ConfigDir(AppProfile profile) => string.IsNullOrWhiteSpace(profile.ConfigDirectory) ? PathTokens.Expand(profile.PortableRoot, profile) : profile.ConfigDirectory;

    // ───────────── ход операции ─────────────

    private UIElement OutputCard()
    {
        _outList.ItemsSource = _out;
        _outList.Background = Brushes.Transparent;
        _outList.BorderThickness = new Thickness(0);
        _outList.Foreground = Res<Brush>("Soft");
        _outList.FontFamily = Res<FontFamily>("Mono");
        _outList.FontSize = 12.5;
        _outList.MaxHeight = 260;
        _outList.MinHeight = 60;
        ScrollViewer.SetHorizontalScrollBarVisibility(_outList, ScrollBarVisibility.Disabled);
        _outList.ItemTemplate = new DataTemplate { VisualTree = TextTemplate() };
        // Новая строка прокручивает только сам список: без этого ScrollIntoView всплывал до
        // внешней прокрутки, и страница на каждой строке журнала уезжала вниз к «Ходу операций».
        _outList.RequestBringIntoView += (_, e) => e.Handled = true;
        var copy = new Button { Content = "Копировать", Style = Res<Style>("Ghost"), Padding = new Thickness(16, 9, 16, 9), ToolTip = "Скопировать ход операций в буфер." };
        copy.Click += (_, _) => { try { Clipboard.SetText(string.Join(Environment.NewLine, _out)); } catch { } };
        var body = new StackPanel();
        body.Children.Add(_outList);
        body.Children.Add(Buttons(copy));
        return Card("Ход операций", "То же пишется в «Журнал».", body);
    }

    private static FrameworkElementFactory TextTemplate()
    {
        var f = new FrameworkElementFactory(typeof(TextBlock));
        f.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding());
        f.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        return f;
    }

    private void Say(string line)
    {
        void Add()
        {
            _out.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
            while (_out.Count > 400) _out.RemoveAt(0);
            _outList.ScrollIntoView(_out[^1]);
            Logged?.Invoke(line);
        }

        if (_ui.CheckAccess()) Add();
        else _ui.BeginInvoke(Add);
    }

    // Тяжёлое — в фоне, итог — в UI. false — упало (сообщение уже в ходе операций).
    private async Task<bool> RunAsync<T>(string title, Func<Action<string>, T> work, Action<T> done)
    {
        if (_busy)
        {
            Say("Подожди — операция ещё идёт.");
            return false;
        }

        if (!OperationGate.TryEnter(title.TrimEnd('…')))
        {
            Say($"⚠ Сейчас выполняется: {OperationGate.What}. Дождись конца и повтори.");
            return false;
        }

        _busy = true;
        _busyText.Text = "⏳ " + title;
        UpdateGates();
        Say("⏳ " + title);
        try
        {
            var result = await Task.Run(() => work(Say));
            done(result);
            return true;
        }
        catch (Exception ex)
        {
            Say("✖ ОШИБКА: " + ErrorText(ex));
            return false;
        }
        finally
        {
            _busy = false;
            OperationGate.Leave();
            _busyText.Text = "";
            UpdateGates();
        }
    }

    // Галочки на экране отличаются от записанных в пакет.
    public bool HasUnsavedChecks => _profile is not null && _profile.Games.Any(g => _checks.GetValueOrDefault(g.Name, g.Enabled) != g.Enabled);

    private static string ErrorText(Exception ex) => ex switch
    {
        UnauthorizedAccessException => ex.Message + " — нет прав на запись. Запусти линкер от имени администратора; если пакет защищён (--harden-package), запись идёт только под админом.",
        IOException => ex.Message + " — файл занят? Закрой лаунчер (Stop.bat пакета) и повтори.",
        _ => ex.Message
    };

    private void UpdateGates()
    {
        var open = _profile is not null && !_busy;
        foreach (var b in _needPackage) b.IsEnabled = open;
        _finish.IsEnabled = open && _gameName.Text.Trim().Length > 0;
        foreach (UIElement chip in _packages.Children) chip.IsEnabled = !_busy;
        PaintSave();
    }

    private void Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Say($"✖ Не открылась папка {path}: {ex.Message}");
        }
    }

    // ───────────── кирпичики ─────────────

    private Button Ghost(string text, string tip) => Make(text, tip, "Ghost");

    private Button Primary(string text, string tip) => Make(text, tip, "Primary");

    private Button Make(string text, string tip, string style)
    {
        var b = new Button { Content = text, Style = Res<Style>(style), Padding = new Thickness(16, 9, 16, 9), Margin = new Thickness(0, 0, 8, 0), ToolTip = tip };
        Dim(b);
        _needPackage.Add(b);
        return b;
    }

    // Подсказка и на недоступной кнопке: оператор видит, чего не хватает.
    private static void Dim(Button b) => ToolTipService.SetShowOnDisabled(b, true);

    private static WrapPanel Buttons(params Button[] buttons)
    {
        var row = new WrapPanel();
        foreach (var b in buttons)
        {
            b.Margin = new Thickness(0, 0, 8, 8);
            row.Children.Add(b);
        }

        return row;
    }

    private static Border Card(string title, string? sub, UIElement body)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 16 });
        if (sub is not null) stack.Children.Add(new TextBlock { Text = sub, Style = Res<Style>("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        var holder = new ContentControl { Content = body, Margin = new Thickness(0, 14, 0, 0), Focusable = false };
        stack.Children.Add(holder);
        return new Border
        {
            Background = Res<Brush>("Surface"), BorderBrush = Res<Brush>("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(18, 16, 18, 12), Margin = new Thickness(0, 0, 0, 16), Child = stack
        };
    }

    private static UIElement Labeled(string caption, UIElement field)
    {
        var s = new StackPanel();
        s.Children.Add(new TextBlock { Text = caption, FontSize = 12, Foreground = Res<Brush>("Muted"), Margin = new Thickness(0, 0, 0, 6) });
        s.Children.Add(field);
        return s;
    }

    private static UIElement Field(TextBox box, string placeholder, string automationName)
    {
        var hint = new TextBlock { Text = placeholder, Foreground = Res<Brush>("Ash"), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        box.TextChanged += (_, _) => hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(box, automationName);
        return new Border
        {
            Background = Res<Brush>("Surface2"), BorderBrush = Res<Brush>("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 0, 12, 0), Height = 38,
            Child = new Grid { Children = { hint, box } }
        };
    }

    private static CheckBox Toggle(bool initial, Action<bool> changed, string name)
    {
        var box = new CheckBox { IsChecked = initial, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Включить / выключить игру в пакете" };
        System.Windows.Automation.AutomationProperties.SetName(box, name);
        box.Checked += (_, _) => changed(true);
        box.Unchecked += (_, _) => changed(false);
        return box;
    }

    private static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);
}
