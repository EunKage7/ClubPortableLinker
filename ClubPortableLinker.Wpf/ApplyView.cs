namespace ClubPortableLinker.Wpf;

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

// «Применить / Проверить» в новом окне — вкладка ② старого окна целиком:
// открыть пакет и выбрать сборку; безопасные действия (проверка, план, папка, reg, ZIP, ярлык);
// действия, которые меняют диск и реестр (всё, ссылки, реестр, пересобрать Run.bat, вернуть
// как было) — каждое с подтверждением; карточка вердикта проверки.
public sealed class ApplyView : UserControl
{
    private readonly TextBox _folder = new();
    private readonly WrapPanel _builds = new() { Margin = new Thickness(0, 0, 0, 4) };
    private readonly TextBlock _openState = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 2, 0, 0) };
    private readonly List<Button> _needPackage = [];
    private readonly List<Button> _changing = [];
    private readonly LogPane _log = new();
    private readonly BusyBar _busy = new();
    private readonly TextBlock _vTitle = new() { FontSize = 20, FontFamily = Ui.Res<FontFamily>("Display"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _vSub = new() { FontSize = 13, Margin = new Thickness(0, 4, 0, 12), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _vLinks = Metric();
    private readonly TextBlock _vReg = Metric();
    private readonly TextBlock _vBatch = Metric();
    private readonly TextBlock _vGames = Metric();
    private readonly TextBlock _vSize = Metric();
    private readonly TextBlock _vDetails = new() { FontFamily = Ui.Res<FontFamily>("Mono"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
    private readonly Border _vDot = new() { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
    private PortableConfig? _config;
    private string? _build;
    private bool _verdictStale;

    // Пакет изменился (применён, проверен, откатан) — окно обновляет библиотеку.
    public event Action<string>? PackageChanged;

    public event Action<string>? Logged;

    public string? PackageFolder => _config is null ? null : _folder.Text.Trim();

    public ApplyView()
    {
        _log.Logged += line => Logged?.Invoke(line);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var root = new DockPanel { Margin = new Thickness(28, 24, 28, 24) };

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        header.Children.Add(new TextBlock { Text = "Применить / Проверить", Style = Ui.Res<Style>("H1") });
        header.Children.Add(new TextBlock
        {
            Text = "Открой пакет: проверь, применяй на этом ПК, пакуй в ZIP или верни программу как было. Всё, что меняет диск и реестр, спросит подтверждение.",
            Style = Ui.Res<Style>("MutedText"), FontSize = 14, Margin = new Thickness(0, 8, 0, 0)
        });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // ── пакет ──
        var pick = Ui.Btn("Выбрать…", tip: "Папка пакета (там, где Run.bat).");
        var open = Ui.Btn("Открыть пакет", "Primary");
        pick.Click += (_, _) =>
        {
            if (Ui.PickFolder(this, "Папка пакета (где Run.bat)", _folder.Text) is { } folder) Open(folder);
        };
        open.Click += (_, _) => Open(_folder.Text);
        _folder.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) Open(_folder.Text); };
        var packageCard = Ui.Card(new StackPanel
        {
            Children =
            {
                Ui.LabeledRow("Папка пакета", Ui.Field(_folder, "D:\\Programs\\Steam — или перетащи папку сюда", "Папка пакета"), pick, open),
                _builds,
                _openState
            }
        });
        DockPanel.SetDock(packageCard, Dock.Top);
        root.Children.Add(packageCard);

        // ── действия | вердикт ──
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 300 });

        var verify = Need(Ui.Btn("Проверить пакет", "Primary", "Ссылки, реестр, Run.bat, переносимость на чужой ПК. Ничего не меняет."));
        var plan = Need(Ui.Btn("План", tip: "Что сделает «Сделать всё» — без изменений на диске."));
        var folder = Need(Ui.Btn("Открыть папку пакета", tip: "Папка пакета в Проводнике."));
        var reg = Need(Ui.Btn("Открыть reg", tip: "Папка .reg-файлов пакета."));
        var zip = Need(Ui.Btn("Запаковать в ZIP", tip: "Архив пакета, чтобы перенести на другой диск или сервер."));
        var shortcut = Need(Ui.Btn("Ярлык на рабочий стол", tip: "Ярлык на Run.bat с иконкой программы."));
        verify.Click += async (_, _) => await VerifyAsync();
        plan.Click += async (_, _) => await ExecuteAsync(false, OperationMode.All);
        folder.Click += (_, _) => WithProfile(p => Ui.Open(PackageOps.PackageRoot(p), _log.Append));
        reg.Click += (_, _) => WithProfile(p =>
        {
            var dir = PackageOps.RegistryFolder(p);
            Directory.CreateDirectory(dir);
            Ui.Open(dir, _log.Append);
        });
        zip.Click += async (_, _) => await ZipAsync();
        shortcut.Click += (_, _) => WithProfile(p =>
        {
            var lnk = PackageOps.CreateDesktopShortcut(p, out var icon);
            _log.Append($"✔ Ярлык на рабочем столе: {lnk}" + (icon ? "" : " (иконка по умолчанию)"));
            _log.Append("  Перенесёшь пакет в другое место — пересоздай ярлык: он хранит полный путь.");
        });

        var all = Change(Ui.Btn("Сделать всё · ссылки + реестр + Run.bat", "Primary", "Перенести данные в пакет, поставить ссылки, импортировать reg и пересобрать Run.bat."));
        var links = Change(Ui.Btn("Только ссылки", tip: "Перенести данные и поставить ссылки, без реестра."));
        var regs = Change(Ui.Btn("Только реестр", tip: "Импортировать .reg пакета в реестр этого ПК."));
        var rebuild = Change(Ui.Btn("Пересобрать Run.bat", tip: "Заново создать Run.bat и Stop.bat по описанию пакета."));
        var restore = Change(Ui.Btn("Вернуть как было", tip: "Снять ссылки и вернуть данные на исходные пути на C:. Сначала покажет план."));
        all.Click += async (_, _) => await ExecuteAsync(true, OperationMode.All);
        links.Click += async (_, _) => await ExecuteAsync(true, OperationMode.Links);
        regs.Click += async (_, _) => await ExecuteAsync(true, OperationMode.Registry);
        rebuild.Click += async (_, _) => await ExecuteAsync(true, OperationMode.Batches);
        restore.Click += async (_, _) => await RestoreAsync();

        var actions = new StackPanel
        {
            Children =
            {
                Ui.Card(new StackPanel { Children = { Ui.Caption("Безопасно", "ничего не меняют на диске"), Ui.Buttons(verify, plan, folder, reg, zip, shortcut) } }),
                Ui.Card(new StackPanel { Children = { Ui.Caption("Меняют диск и реестр", "каждое спросит подтверждение"), Ui.Buttons(all, links, regs, rebuild, restore) } })
            }
        };
        body.Children.Add(actions);

        var metrics = new Grid();
        metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var r = 0;
        foreach (var (label, value) in new[] { ("Ссылки", _vLinks), ("Реестр", _vReg), ("Run.bat", _vBatch), ("Игры", _vGames), ("Размер", _vSize) })
        {
            metrics.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, Foreground = Ui.Brush("Muted"), FontSize = 13, Margin = new Thickness(0, 3, 18, 3) };
            Grid.SetRow(l, r);
            Grid.SetRow(value, r);
            Grid.SetColumn(value, 1);
            metrics.Children.Add(l);
            metrics.Children.Add(value);
            r++;
        }

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Children = { _vDot, _vTitle } };
        var verdict = Ui.Card(new StackPanel { Children = { Ui.Caption("Итог проверки"), titleRow, _vSub, metrics, _vDetails } }, new Thickness(0));
        verdict.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(verdict, 2);
        body.Children.Add(verdict);
        DockPanel.SetDock(body, Dock.Top);
        root.Children.Add(body);

        DockPanel.SetDock(_busy, Dock.Top);
        _busy.Margin = new Thickness(0, 14, 0, 12);
        root.Children.Add(_busy);
        _log.MinHeight = 200;
        root.Children.Add(_log);

        scroll.Content = root;
        Content = scroll;

        AllowDrop = true;
        DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) Open(files[0]); };

        OperationGate.Changed += UpdateGates;
        ResetVerdict("Пакет не открыт", "Укажи папку пакета и нажми «Открыть пакет» — или выбери пакет в библиотеке.");
        UpdateGates();
    }

    private Button Need(Button b) { _needPackage.Add(b); return b; }

    private Button Change(Button b) { _needPackage.Add(b); _changing.Add(b); return b; }

    private static TextBlock Metric() => new() { FontSize = 13, Margin = new Thickness(0, 3, 0, 3), TextWrapping = TextWrapping.Wrap };

    // ───────────── пакет ─────────────

    // Открыть пакет: из поля, диалога, перетаскивания, библиотеки или после сборки.
    public void Open(string? input)
    {
        var path = input?.Trim().Trim('"') ?? "";
        _config = null;
        _build = null;
        _builds.Children.Clear();
        if (path.Length == 0)
        {
            _openState.Text = "Пакет не открыт: укажи папку пакета.";
            _openState.Foreground = Ui.Brush("Amber");
            UpdateGates();
            return;
        }

        try
        {
            var config = ConfigStore.Load(path);
            var root = ConfigStore.ResolvePortableRoot(path);
            _folder.Text = root;
            if (!ConfigStore.HasHiddenManifest(root))
            {
                // Старый пакет с profiles.json: переносим в скрытое описание, как старое окно.
                var manifest = ConfigStore.SavePackage(root, config);
                _log.Append("Старый profiles.json перенесён в описание пакета: " + manifest);
            }

            _config = config;
            RememberRoot(root);
            foreach (var profile in config.Profiles)
            {
                var name = profile.Name;
                var chip = new Button { Content = name, Style = Ui.Res<Style>("Ghost"), Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(14, 7, 14, 7) };
                chip.Click += (_, _) => SelectBuild(name);
                _builds.Children.Add(chip);
            }

            _builds.Visibility = config.Profiles.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            SelectBuild(config.Profiles.FirstOrDefault()?.Name);
            _openState.Text = config.Profiles.Count switch
            {
                0 => "В папке нет ни одной сборки — это не пакет линкера.",
                1 => $"Открыт пакет «{config.Profiles[0].Name}».",
                _ => $"В пакете сборок: {config.Profiles.Count}. Выбери, с какой работать."
            };
            _openState.Foreground = config.Profiles.Count == 0 ? Ui.Brush("Amber") : Ui.Brush("Soft");
            _log.Append($"Открыт пакет: {root} (сборок: {config.Profiles.Count}).");
            ResetVerdict("Ещё не проверяли", "Нажми «Проверить пакет» — здесь появятся итог и подробности.");
        }
        catch (Exception ex)
        {
            _openState.Text = "Не открылся: " + ex.Message;
            _openState.Foreground = Ui.Brush("Rose");
            _log.Append("ОШИБКА: " + ex.Message);
            ResetVerdict("Пакет не открыт", ex.Message);
        }

        UpdateGates();
    }

    private void SelectBuild(string? name)
    {
        _build = name;
        foreach (var chip in _builds.Children.OfType<Button>())
        {
            var on = (string)chip.Content == name;
            chip.Background = on ? new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E)) : Brushes.Transparent;
            chip.Foreground = on ? Brushes.White : Ui.Brush("Soft");
        }
    }

    // Папка, где лежит пакет, попадает в поиск библиотеки — как в старом окне.
    private void RememberRoot(string packageRoot)
    {
        try
        {
            var parent = Path.GetDirectoryName(packageRoot.TrimEnd('\\'));
            if (string.IsNullOrWhiteSpace(parent)) return;
            var settings = LinkerSettings.Load();
            if (settings.CatalogRoots.Contains(parent, StringComparer.OrdinalIgnoreCase)) return;
            settings.CatalogRoots.Add(parent);
            settings.Save();
        }
        catch
        {
            // поиск библиотеки — удобство, открытию пакета не мешает
        }
    }

    private AppProfile? Profile()
    {
        if (_config is null || _build is null) return null;
        return _config.FindProfile(_build);
    }

    private void WithProfile(Action<AppProfile> action)
    {
        if (Profile() is not { } profile)
        {
            _log.Append("Сначала открой пакет.");
            return;
        }

        try { action(profile); }
        catch (Exception ex) { _log.Append("ОШИБКА: " + ex.Message); }
    }

    private void UpdateGates()
    {
        var open = Profile() is not null;
        var free = !OperationGate.Busy;
        foreach (var b in _needPackage) b.IsEnabled = open && (free || !_changing.Contains(b) && !IsHeavy(b));
        if (!open && _openState.Text.Length == 0)
        {
            _openState.Text = "Пакет не открыт — действия ниже недоступны. Укажи папку и нажми «Открыть пакет».";
            _openState.Foreground = Ui.Brush("Muted");
        }
    }

    // Проверка, план и ZIP — тоже фоновые операции: пока идёт перенос, их не запускаем.
    private bool IsHeavy(Button b) => b.Content is "Проверить пакет" or "План" or "Запаковать в ZIP";

    // ───────────── операции ─────────────

    private async Task<T?> RunAsync<T>(string what, Func<T> work) where T : class
    {
        if (!OperationGate.TryEnter(what))
        {
            Ui.Tell(this, "Идёт другая операция", $"Сейчас выполняется: {OperationGate.What}. Дождись конца и повтори.");
            return null;
        }

        _busy.Start(what);
        _log.Append("⏳ " + what);
        try
        {
            return await Task.Run(work);
        }
        catch (Exception ex)
        {
            _log.Append("ОШИБКА: " + ex.Message);
            Program.AppendCrashLog("применить/проверить (WPF): " + ex);
            return null;
        }
        finally
        {
            _busy.Stop();
            OperationGate.Leave();
            UpdateGates();
        }
    }

    private async Task VerifyAsync()
    {
        if (Profile() is not { } profile) return;
        var input = _folder.Text.Trim();
        var build = _build;
        var summary = await RunAsync("Проверяю пакет…", () => Verify(input, build, profile));
        if (summary is null) return;
        ShowVerdict(summary);
        try
        {
            var settings = LinkerSettings.Load();
            settings.CatalogMarks[Path.GetFullPath(input).TrimEnd('\\')] = new CatalogMark
            {
                CheckedUtc = DateTime.UtcNow.ToString("O"),
                State = summary.Report.StateText,
                Errors = summary.Report.ErrorCount
            };
            settings.Save();
        }
        catch
        {
            // отметка для библиотеки — не главное
        }

        _log.Append(summary.Report.State switch
        {
            PackageState.Ok => "✔ Итог: пакет исправен, проблем не найдено.",
            PackageState.NotApplied => "✔ Итог: пакет цел, но на этом ПК ещё не применён — «Сделать всё» или Run.bat применят его.",
            _ => $"✖ Итог: проблем — {summary.Report.ErrorCount}. Переносить пакет на другие ПК нельзя, смотри строки выше."
        });
        PackageChanged?.Invoke(input);
    }

    private sealed record Summary(PackageVerificationReport Report, int LinksOk, int Links, int RegFiles, bool BatchesOk, int Games, int GamesNoReg, long Size, string Details);

    // Фоновый поток: только файлы и Append (он сам маршалит).
    private Summary Verify(string input, string? build, AppProfile profile)
    {
        var report = PackageVerifier.Verify(input, build);
        using (var writer = new StringWriter())
        {
            PackageVerifier.WriteText(report, writer);
            foreach (var line in writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)) _log.Append(line);
        }

        var details = report.Issues
            .Where(i => i.Severity.Equals("error", StringComparison.OrdinalIgnoreCase))
            .Take(6).Select(i => "✖ " + i.Message).ToList();
        // Предупреждения не делают пакет сломанным, но их стоит видеть в итоге, а не только в журнале.
        details.AddRange(report.Issues
            .Where(i => i.Severity.Equals("warning", StringComparison.OrdinalIgnoreCase))
            .Take(4).Select(i => "⚠ " + i.Message));
        var root = PackageOps.PackageRoot(profile);
        var linksOk = 0;
        foreach (var link in profile.AllLinks())
        {
            var source = PathTokens.Expand(link.Source, profile);
            var target = PathTokens.Expand(link.Target, profile);
            var exists = Directory.Exists(source) || File.Exists(source);
            var isLink = exists && File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint);
            var actual = isLink ? PackageVerifier.ResolveLinkTarget(source) : null;
            var ours = isLink && (actual is null || string.Equals(Path.GetFullPath(actual).TrimEnd('\\'), Path.GetFullPath(target).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            if (ours) linksOk++;
            else if (details.Count < 8)
            {
                details.Add(isLink ? $"✖ {source} ведёт в другое место: {actual}" : exists ? $"… {source} ещё не ссылка, данные на месте" : $"✖ {source} нет на диске");
            }
        }

        var regFiles = new[] { Path.Combine(ConfigStore.PortableDirectoryName, "Registry"), "Registry", "Reg" }
            .Select(f => Path.Combine(root, f)).Where(Directory.Exists)
            .Sum(f => Directory.GetFiles(f, "*.reg", SearchOption.AllDirectories).Length);
        var batchesOk = profile.AllBatches().All(b => File.Exists(PathTokens.Expand(b.Path, profile)));
        try
        {
            ReadinessAudit.Print(ReadinessAudit.Inspect(input, _ => { }), _log.Append);
        }
        catch (Exception ex)
        {
            _log.Append("Проверка переносимости пропущена: " + ex.Message);
        }

        return new Summary(report, linksOk, profile.AllLinks().Count(), regFiles, batchesOk, profile.Games.Count,
            profile.Games.Count(g => g.RegistryFiles.Count == 0), Library.Measure(root, CancellationToken.None),
            details.Count > 0 ? string.Join(Environment.NewLine, details) : "замечаний нет");
    }

    private void ResetVerdict(string title, string sub)
    {
        _vDot.Background = Ui.Brush("Ash");
        _vTitle.Text = title;
        _vSub.Text = sub;
        _vSub.Foreground = Ui.Brush("Muted");
        foreach (var m in new[] { _vLinks, _vReg, _vBatch, _vGames, _vSize }) { m.Text = "—"; m.Foreground = Ui.Brush("Soft"); }
        _vDetails.Text = "";
        _verdictStale = false;
    }

    private void ShowVerdict(Summary s)
    {
        _verdictStale = false;
        var (title, sub, brush) = s.Report.State switch
        {
            PackageState.Ok => ("Пакет исправен", "готов к переносу на другие ПК", "Green"),
            PackageState.NotApplied => ("Цел, но не применён на этом ПК", "Run.bat применит его при запуске", "Amber"),
            _ => ($"Проблем: {s.Report.ErrorCount}", "переносить нельзя — смотри замечания", "Rose")
        };
        _vDot.Background = Ui.Brush(brush);
        _vTitle.Text = title;
        _vSub.Text = $"{sub} · проверено {DateTime.Now:HH:mm}";
        _vSub.Foreground = Ui.Brush("Muted");
        _vLinks.Text = $"{s.LinksOk} из {s.Links} на месте";
        _vLinks.Foreground = s.LinksOk == s.Links ? Ui.Brush("Green") : Ui.Brush("Amber");
        _vReg.Text = $"{s.RegFiles} .reg";
        _vBatch.Text = s.BatchesOk ? "на месте" : "нет файла";
        _vBatch.Foreground = s.BatchesOk ? Ui.Brush("Green") : Ui.Brush("Rose");
        _vGames.Text = s.Games == 0 ? "нет" : s.GamesNoReg > 0 ? $"{s.Games}, без reg: {s.GamesNoReg}" : $"{s.Games}";
        _vGames.Foreground = s.GamesNoReg > 0 ? Ui.Brush("Amber") : Ui.Brush("Soft");
        _vSize.Text = PackageItem.FormatSize(s.Size);
        _vDetails.Text = s.Details;
        _vDetails.Foreground = s.Details.Contains('✖') ? Ui.Brush("Rose") : s.Details.Contains('⚠') ? Ui.Brush("Amber") : Ui.Brush("Muted");
    }

    // После применения/отката прежний вердикт уже не описывает пакет.
    private void MarkStale()
    {
        if (_verdictStale) return;
        _verdictStale = true;
        _vDot.Background = Ui.Brush("Amber");
        _vSub.Text = "Состояние изменилось — проверь заново.";
        _vSub.Foreground = Ui.Brush("Amber");
    }

    private async Task ExecuteAsync(bool apply, OperationMode mode)
    {
        if (Profile() is not { } profile) return;
        if (apply && mode is OperationMode.All or OperationMode.Links && !Ui.Confirm(this, "Перенос данных",
                "Данные будут ПЕРЕМЕЩЕНЫ (не скопированы) в папку пакета, на прежних путях останутся ссылки.\n\nПрограмма должна быть закрыта (или запусти Stop.bat пакета). Вернуть можно кнопкой «Вернуть как было».\n\nПродолжить?",
                "Применить", "Отмена"))
        {
            _log.Append("Отменено.");
            return;
        }

        if (apply && mode is OperationMode.Registry && !Ui.Confirm(this, "Импорт реестра",
                "Все .reg из пакета будут импортированы в реестр ЭТОГО ПК (под администратором).\n\nОтката нет. Импортируй только reg из пакетов, которые собирал сам.\n\nПродолжить?",
                "Импортировать", "Отмена"))
        {
            _log.Append("Отменено.");
            return;
        }

        if (apply && mode is OperationMode.Batches && !Ui.Confirm(this, "Пересобрать Run.bat",
                "Run.bat и Stop.bat пакета будут созданы заново по его описанию — со свежей защитой и самолечением этой версии линкера.\n\nСвои правки в Run.bat (если делал руками) пропадут.\n\nПродолжить?",
                "Пересобрать", "Отмена"))
        {
            _log.Append("Отменено.");
            return;
        }

        var options = new ExecutionOptions(apply, mode);
        var what = !apply ? "Считаю план…" : mode switch
        {
            OperationMode.Links => "Ставлю ссылки…",
            OperationMode.Registry => "Импортирую реестр…",
            OperationMode.Batches => "Пересобираю Run.bat…",
            _ => "Применяю пакет…"
        };
        PortableEngine.ByteProgress = OnBytes;
        ExecutionResult? result;
        try
        {
            result = await RunAsync(what, () => PortableEngine.Execute(profile, options, _log.Append));
        }
        finally
        {
            PortableEngine.ByteProgress = null;
        }

        if (result is null) return;
        _log.Append(!apply && result.Success ? "✔ План готов — на диске ничего не изменено."
            : result.Success ? "✔ Готово."
            : result.Holders.Count > 0 ? $"✖ Не применено: файлы заняты ({string.Join(", ", result.Holders)}). Закрой программы (или Stop.bat пакета) и повтори."
            : "✖ Завершено с ошибками — смотри строки «ОШИБКА» выше.");
        if (apply)
        {
            MarkStale();
            PackageChanged?.Invoke(_folder.Text.Trim());
        }
    }

    private async Task RestoreAsync()
    {
        if (Profile() is not { } profile) return;
        if (OperationGate.Busy)
        {
            Ui.Tell(this, "Идёт другая операция", $"Сейчас выполняется: {OperationGate.What}. Дождись конца и повтори.");
            return;
        }

        try
        {
            // Сначала план — видно, что именно вернётся.
            PortableEngine.Restore(profile, apply: false, _log.Append);
        }
        catch (Exception ex)
        {
            _log.Append("ОШИБКА: " + ex.Message);
            return;
        }

        if (!Ui.Confirm(this, "Вернуть как было",
                $"Вернуть сборку «{profile.Name}» как было?\n\n• ссылки на путях Windows будут сняты\n• данные из пакета переедут обратно на исходные пути\n• реестр НЕ меняется (прежние значения ключей пакету неизвестны)\n\nПлан уже в журнале ниже. Программа должна быть закрыта. Продолжить?",
                "Вернуть", "Отмена"))
        {
            _log.Append("Откат отменён.");
            return;
        }

        PortableEngine.ByteProgress = OnBytes;
        ExecutionResult? result;
        try
        {
            result = await RunAsync("Возвращаю данные на исходные пути…", () => PortableEngine.Restore(profile, apply: true, _log.Append));
        }
        finally
        {
            PortableEngine.ByteProgress = null;
        }

        if (result is null) return;
        _log.Append(result.Success
            ? "✔ Готово: данные возвращены. Папку пакета можно удалить, если всё на месте."
            : "✖ Откат завершён с ошибками — смотри строки «ОШИБКА» выше.");
        MarkStale();
        PackageChanged?.Invoke(_folder.Text.Trim());
    }

    private async Task ZipAsync()
    {
        if (Profile() is not { } profile) return;
        var root = PackageOps.PackageRoot(profile);
        if (!Directory.Exists(root))
        {
            _log.Append("Пакет не найден: " + root);
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить пакет как ZIP",
            Filter = "ZIP-архив (*.zip)|*.zip",
            FileName = (Path.GetFileName(root.TrimEnd('\\')) is { Length: > 0 } n ? n : "package") + "_Portable.zip",
            InitialDirectory = Path.GetDirectoryName(root.TrimEnd('\\')) ?? root
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var zip = dialog.FileName;
        if (PackageOps.IsSameOrInside(zip, root))
        {
            Ui.Tell(this, "Не туда", "Архив нельзя класть внутрь самого пакета — он начнёт паковать сам себя. Выбери другую папку.");
            return;
        }

        var result = await RunAsync("Пакую в ZIP…", () => (object)PackageArchiver.CreateZip(root, zip, _log.Append,
            (done, total) => { if (total > 0) Dispatcher.BeginInvoke(() => _busy.Progress((double)done / total, $"В архиве {done} из {total} файлов")); }));
        if (result is not ZipResult z) return;
        _log.Append(z.Complete ? "✔ ZIP готов: " + zip : "⚠ ZIP создан, но НЕПОЛНЫЙ — переносить нельзя. Смотри строки «НЕ ПРОЧИТАНО» / «пропущен файл» выше.");
        try { PackageOps.Reveal(zip); } catch { /* открыть папку не критично */ }
    }

    private void OnBytes(long done, long total)
    {
        if (total <= 0) return;
        Dispatcher.BeginInvoke(() => _busy.Progress((double)done / total, $"Переношу: {PackageItem.FormatSize(done)} из {PackageItem.FormatSize(total)}"));
    }
}
