using System.Diagnostics;

namespace ClubPortableLinker;

// Вкладка «Обслуживание» — интерфейс к ежедневной серверной рутине (`--serve`).
//
// Зачем отдельный экран: обслуживание было только командой. Оператор клуба запускал её из
// консоли (или не запускал вовсе), а результат жил одной простынёй текста. Самое важное —
// «можно ли пускать клиентов» — приходилось вычитывать глазами.
//
// Экран отвечает на этот вопрос первой строкой, а под ним показывает три проверки, из-за
// которых смена реально ломается:
//   • висячие ссылки  — не смонтирован игровой диск (ловили дважды за день);
//   • чужие программы — пакет тянет чужие папки и ветки реестра по родовому слову;
//   • версионные пути — Run.bat запускает `patch\13225\…`, который исчезнет после апдейта.
public partial class Form1
{
    private Label? _serveVerdictTitle;
    private Label? _serveVerdictText;
    private Panel? _serveVerdictCard;
    private Label? _serveDangling;
    private Label? _serveForeign;
    private Label? _serveVersioned;
    private ListView? _serveList;
    private Button? _serveFix;
    private Button? _clientUp;
    private Control? _serveEmpty;
    private MaintenanceSnapshot? _lastServe;
    private string? _lastShiftText;
    private string? _lastShiftFile;

    // Отчёт смены: в Telegram, если бот настроен, иначе — открыть файл отчёта.
    private async void SendShiftReport()
    {
        if (_lastShiftText is null)
        {
            Warn("Сначала нажмите «Проверить сервер» — отчёт собирается из её итогов.");
            return;
        }

        var settings = LinkerSettings.Load();
        if (!ShiftReport.TelegramConfigured(settings))
        {
            Append("Telegram для отчёта не настроен — открываю файл. Бот: ReportTelegramToken и ReportTelegramChatId в linker.settings.json.");
            if (_lastShiftFile is not null)
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_lastShiftFile) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    Append("Не удалось открыть отчёт: " + ex.Message);
                }
            }

            return;
        }

        Append("⏳ Отправляю отчёт смены в Telegram…");
        var error = await ShiftReport.SendTelegramAsync(settings, _lastShiftText);
        if (error is null)
        {
            Append("✔ Отчёт смены отправлен в Telegram.");
        }
        else
        {
            Append("ОШИБКА: " + error);
        }
    }
    // Пакет, по которому последний раз работали на вкладке обслуживания: из него берётся
    // Stop.bat для экрана ошибки.
    private string? _lastServeFolder;

    private Control BuildMaintenancePanel()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Bg
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 104));
        // Карточкам-счётчикам нужно 100 px внутри плюс отступ строки: на 104 они вылезали
        // за родителя на всех трёх размерах окна (замер визуального теста).
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 118));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        root.Controls.Add(BuildVerdictCard(), 0, 0);
        root.Controls.Add(BuildCheckCards(), 0, 1);
        root.Controls.Add(BuildServeList(), 0, 2);
        return root;
    }

    // Полоса вердикта: одна фраза, по которой видно, можно ли начинать смену.
    private Control BuildVerdictCard()
    {
        var card = new CardPanel
        {
            Dock = DockStyle.Fill,
            AccentTop = Success,
            AccentBottom = Success,
            Padding = new Padding(20, 14, 16, 14),
            // Правый отступ как у карточек ниже (Card: 10 px) — иначе полоса вердикта
            // торчала правее «Пакетов сервера» на 10 px.
            Margin = new Padding(0, 0, 10, 10)
        };

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 330,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent
        };
        var run = MainButton("Проверить сервер");
        run.Width = 170;
        run.Height = 38;
        run.Click += (_, _) => RunMaintenance();
        _tips.SetToolTip(run, "Обойти все пакеты: проверить, забрать реестр новых игр, пересобрать Run.bat. То же, что команда --serve.");
        var report = SecondaryButton("Открыть журнал");
        report.Width = 140;
        report.Height = 38;
        report.Click += (_, _) => OpenFullLog();
        var shift = SecondaryButton("Отчёт смены");
        shift.Width = 140;
        shift.Height = 38;
        shift.Click += (_, _) => SendShiftReport();
        _tips.SetToolTip(shift, "Короткий итог проверки: в Telegram (если настроен бот в linker.settings.json) или файлом из Logs\\.");
        // Автоподключение при загрузке (ClientUp): задача планировщика от SYSTEM подключает
        // пакеты до входа юзера — лаунчер с ярлыка игры или по протоколу находит свои данные.
        _clientUp = SecondaryButton("Автоподключение");
        _clientUp.Width = 160;
        _clientUp.Height = 38;
        _clientUp.Click += (_, _) => ToggleClientUp();
        // Незнакомая программа: разведка (что ей принадлежит и почему) и знания PortableApps.
        var explore = SecondaryButton("Разведать программу");
        // Второй ряд кнопок (строка вердикта 104 px вмещает 38 + 30): основной ряд не трогаем.
        explore.Width = 170;
        explore.Height = 30;
        explore.Margin = new Padding(3, 0, 3, 0);
        explore.Click += (_, _) => ExploreProgram();
        _tips.SetToolTip(explore, "Выбрать папку незнакомой программы: линкер покажет её папки, реестр, протоколы, службы, файрвол, где путь к играм и какой нужен режим. То же, что --footprint.");
        var paf = SecondaryButton("Из PortableApps");
        paf.Width = 140;
        paf.Height = 30;
        paf.Margin = new Padding(3, 0, 3, 0);
        paf.Click += (_, _) => ImportPortableApps();
        _tips.SetToolTip(paf, "Взять папки и ветки программы из launcher.ini PortableApps.com → профиль-файл. То же, что --import-paf.");
        actions.Width = 640;
        actions.WrapContents = true;
        actions.Controls.AddRange(new Control[] { run, shift, report, _clientUp, explore, paf });
        RefreshClientUpButton();

        var text = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };
        _serveVerdictTitle = new Label
        {
            Dock = DockStyle.Top,
            Height = 26,
            ForeColor = TextPrimary,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI Semibold", 12F),
            Text = "Сервер не проверялся"
        };
        _serveVerdictText = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = TextMuted,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 9F),
            AutoEllipsis = true,
            Text = "Нажмите «Проверить сервер» перед началом смены."
        };
        text.Controls.Add(_serveVerdictText);
        text.Controls.Add(_serveVerdictTitle);

        card.Controls.Add(text);
        card.Controls.Add(actions);
        _serveVerdictCard = card;
        return card;
    }

    private Control BuildCheckCards()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Bg,
            Margin = new Padding(0, 0, 0, 10)
        };
        for (var i = 0; i < 3; i++)
        {
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 3));
        }

        // Подписи короткие: замер показал, что «висячих ссылок — нажмите, чтобы увидеть»
        // требует 239 px при 224 доступных, а «сломаются после обновления — нажмите,
        // чтобы починить» — 328 при 226. Что карточка кликабельна, говорит курсор-рука
        // и подсказка; обрезанная фраза не говорит ничего.
        grid.Controls.Add(BuildCheckCard("Ссылки на путях Windows", "висячих ссылок",
            out _serveDangling, ShowDanglingDetails,
            "Junction на путях Windows, ведущие в никуда. Нажмите — покажу список и причину."), 0, 0);
        grid.Controls.Add(BuildCheckCard("Чужие программы", "записей в пакетах",
            out _serveForeign, ShowForeignDetails,
            "Чужие папки и ветки реестра внутри пакетов. Нажмите — покажу и предложу убрать."), 1, 0);
        grid.Controls.Add(BuildCheckCard("Пути запускателей", "сломаются после обновления",
            out _serveVersioned, ShowVersionedDetails,
            "Запускатели в версионных папках. Нажмите — покажу и переведу на стабильный путь."), 2, 0);
        return grid;
    }

    private Control BuildCheckCard(string title, string hint, out Label value, Action onClick, string tip)
    {
        var card = new CardPanel
        {
            Dock = DockStyle.Fill,
            AccentTop = Border,
            AccentBottom = Border,
            Padding = new Padding(16, 10, 12, 10),
            Margin = new Padding(0, 0, 10, 0)
        };

        var head = new Label
        {
            Dock = DockStyle.Top,
            Height = 20,
            ForeColor = TextPrimary,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI Semibold", 9F),
            Text = title
        };
        var number = new Label
        {
            Dock = DockStyle.Top,
            // 34 обрезало цифру: шрифту 19pt нужно 36 px (замер визуального теста).
            Height = 38,
            ForeColor = TextFaint,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 19F, FontStyle.Bold),
            Text = "—"
        };
        var note = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = TextDim,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 8F),
            AutoEllipsis = true,
            Text = hint
        };

        card.Controls.Add(note);
        card.Controls.Add(number);
        card.Controls.Add(head);
        value = number;

        // Клик по карточке = «покажи, что именно нашёл». Метки перехватывают мышь и Click
        // по ним до панели не доходит, поэтому вешаем обработчик на карточку и на каждого
        // ребёнка: иначе кликабельной была бы только полоска отступов по краям.
        card.Cursor = Cursors.Hand;
        card.Click += (_, _) => SafeShow(onClick);
        _tips.SetToolTip(card, tip);
        foreach (Control child in card.Controls)
        {
            child.Cursor = Cursors.Hand;
            child.Click += (_, _) => SafeShow(onClick);
            _tips.SetToolTip(child, tip);
        }

        return card;
    }

    private Control BuildServeList()
    {
        _serveList = new DarkListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            GridLines = false,
            BackColor = Bg,
            ForeColor = TextPrimary,
            BorderStyle = BorderStyle.None,
            Font = new Font("Segoe UI", 9.5F),
            OwnerDraw = true
        };
        _serveList.Columns.Add("ПАКЕТ", 210);
        _serveList.Columns.Add("ПУТЬ", 520);
        _serveList.Columns.Add("ИГРЫ", 130);
        _serveList.Columns.Add("СОСТОЯНИЕ", 130, HorizontalAlignment.Right);
        _serveList.Resize += (_, _) =>
        {
            var free = _serveList.ClientSize.Width - 210 - 130 - 130 - 4;
            if (free > 140) { _serveList.Columns[1].Width = free; }
        };
        // Та же отрисовка, что у таблицы лаунчеров: тёмный фон, цветной маркер, моно-путь.
        _serveList.DrawColumnHeader += DrawPlatformHeader;
        _serveList.DrawSubItem += DrawServeSubItem;
        WireRowHover(_serveList);
        _serveList.DoubleClick += (_, _) => OpenSelectedServePackage();

        // Раньше это была единственная карточка в окне с ТУСКЛЫМ мелким заголовком вместо
        // обычного: он сидел вплотную к верхней кромке и читался как случайная подпись, а не
        // как название раздела. Теперь заголовок общий (хелпер Card), а подсказка про двойной
        // клик ушла отдельной строкой — ровно как «ничего не меняют на диске» на вкладке ②.
        var caption = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = TextFaint,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 8.5F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = "двойной клик по строке — открыть папку пакета"
        };

        // Пустая таблица занимала пол-экрана голой сеткой с заголовками колонок и ничего не
        // объясняла: на «Играх» и в «Библиотеке» для этого давно есть пустое состояние, а на
        // «Обслуживании» его не было. Оператор, открывший вкладку впервые, видел пустоту и не
        // понимал, надо ли чего-то ждать.
        _serveEmpty = EmptyState(
            "Сервер ещё не проверяли",
            "Один проход проверит все пакеты: ссылки, реестр, игры и готовность к раздаче. Делается перед началом смены.",
            glyph: "shield-check",
            actionText: "Проверить сервер",
            actionGlyph: "refresh",
            action: RunMaintenance);

        var listHost = new Panel { Dock = DockStyle.Fill, BackColor = Bg };
        listHost.Controls.Add(_serveEmpty);
        listHost.Controls.Add(_serveList);
        _serveEmpty.BringToFront();

        // Проверить можно было, а исправить — нет: оператор видел «проблем 2» и шёл искать
        // нужную кнопку по другим вкладкам. Теперь действие стоит прямо над таблицей и
        // называется по тому, что именно будет сделано с выбранным пакетом.
        _serveFix = SecondaryButton("Исправить выбранный");
        _serveFix.Dock = DockStyle.Right;
        _serveFix.Width = 220;
        _serveFix.Enabled = false;
        _serveFix.Click += (_, _) => FixSelectedServePackage();
        _tips.SetToolTip(_serveFix, "Не применён — применить на этом ПК. Сломан — применить заново (вернёт ссылки и реестр). Заготовка — убрать в корзину.");
        _serveList.SelectedIndexChanged += (_, _) => UpdateServeFixButton();
        caption.Text = "двойной клик — открыть папку · выберите строку и «Исправить»";

        var head = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = new Padding(0) };
        head.Controls.Add(caption);
        head.Controls.Add(_serveFix);

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Surface
        };
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.Controls.Add(head, 0, 0);
        grid.Controls.Add(listHost, 0, 1);

        return Card("Пакеты сервера", grid);
    }

    // Показывать пустое состояние, пока в таблице нет строк.
    private void UpdateServeEmptyState()
    {
        if (_serveEmpty is null || _serveList is null)
        {
            return;
        }

        _serveEmpty.Visible = _serveList.Items.Count == 0;
        if (_serveEmpty.Visible)
        {
            _serveEmpty.BringToFront();
        }
    }

    private void DrawServeSubItem(object? sender, DrawListViewSubItemEventArgs e)
    {
        var color = (e.Item?.Tag as ServeRow)?.Color ?? TextMuted;
        var selected = e.Item?.Selected == true;

        using (var back = new SolidBrush(RowBackColor(_serveList!, selected, e.ItemIndex)))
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
                var dot = new Rectangle(e.Bounds.Left + 10, e.Bounds.Top + (e.Bounds.Height / 2) - 3, 7, 7);
                using (var marker = new SolidBrush(color))
                {
                    e.Graphics.FillEllipse(marker, dot);
                }

                using var name = new SolidBrush(TextPrimary);
                e.Graphics.DrawString(e.Item?.Text, _serveList!.Font!, name,
                    new RectangleF(dot.Right + 10, box.Top, box.Width - 28, box.Height), format);
                break;
            }

            case 1:
            {
                using var path = new SolidBrush(TextMuted);
                using var mono = new Font("Consolas", 9F);
                e.Graphics.DrawString(e.SubItem?.Text, mono, path, box, format);
                break;
            }

            case 3:
            {
                using var state = new SolidBrush(color);
                using var bold = new Font("Segoe UI Semibold", 8.5F);
                e.Graphics.DrawString(e.SubItem?.Text, bold, state, box, format);
                break;
            }

            default:
            {
                using var plain = new SolidBrush(TextMuted);
                e.Graphics.DrawString(e.SubItem?.Text, _serveList!.Font!, plain, box, format);
                break;
            }
        }
    }

    private void OpenSelectedServePackage()
    {
        var index = _serveList?.SelectedIndices.Count > 0 ? _serveList.SelectedIndices[0] : -1;
        if (index < 0 || _serveList?.Items[index].SubItems.Count < 2)
        {
            return;
        }

        var path = _serveList!.Items[index].SubItems[1].Text;
        if (!Directory.Exists(path))
        {
            Warn("Папка пакета недоступна — возможно, не подключён диск.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: " + ex.Message);
        }
    }

    // Полный проход обслуживания. Всё тяжёлое — в фоне, интерфейс обновляем в onSuccess.
    private void RunMaintenance()
    {
        if (_busy)
        {
            Warn("Операция уже выполняется. Дождитесь «Готово» и повторите.");
            return;
        }

        Append("⏳ Обслуживание сервера…");
        ShowZipProgress("Проверяю сервер…");

        RunBusy(
            () =>
            {
                var dangling = ServerMaintenance.FindDanglingLinks(Append);
                var packages = PackageCatalog.Find(BuildCatalogRoots());
                var conflicts = ServerMaintenance.FindPathConflicts(packages, Append);
                var results = ServerMaintenance.Run(packages, captureNewGames: true, Append);

                // Автоподключение включено — держим список пакетов в задаче свежим.
                ClientUp.RefreshIfInstalled(packages, Append);

                // Чужие записи и версионные пути видит проверка пакета — считаем по её кодам,
                // чтобы карточки показывали ровно то же, что и `--verify-package`.
                var findings = new List<PackageFinding>();
                foreach (var item in results)
                {
                    try
                    {
                        var report = PackageVerifier.Verify(item.PackagePath);
                        foreach (var issue in report.Issues)
                        {
                            // info-замечания не считаем: «версионный путь» с резолвером в Run.bat
                            // проверка помечает как info — он уже переживает обновление, и
                            // карточка «сломаются после обновления: 1» была ложной тревогой.
                            if (!issue.Severity.Equals("info", StringComparison.OrdinalIgnoreCase) &&
                                issue.Code is "link_foreign_program" or "registry_foreign_key" or "service_foreign"
                                or "registry_forbidden_key" or "package_acl_weak"
                                or "launcher_versioned_path" or "layout_legacy"
                                or "launcher_updated" or "game_files_missing" or "game_path_wrong_drive")
                            {
                                findings.Add(new PackageFinding(item.ProfileName, item.PackagePath, issue));
                            }
                        }
                    }
                    catch
                    {
                        // недоступный пакет уже посчитан в results как проблемный
                    }
                }

                return new MaintenanceSnapshot(dangling, conflicts.Count, results, findings);
            },
            ApplyMaintenanceSnapshot,
            HideZipProgress);
    }

    // Одна находка проверки, привязанная к пакету: и показать в списке, и починить.
    private sealed record PackageFinding(string Package, string Path, PackageVerificationIssue Issue);

    private sealed record MaintenanceSnapshot(
        IReadOnlyList<ServerMaintenance.DanglingLink> Dangling,
        int Conflicts,
        IReadOnlyList<PackageServiceResult> Packages,
        IReadOnlyList<PackageFinding> Findings)
    {
        public IEnumerable<PackageFinding> Foreign => Findings.Where(f =>
            f.Issue.Code is "link_foreign_program" or "registry_foreign_key" or "service_foreign" or "registry_forbidden_key");

        public IEnumerable<PackageFinding> Versioned =>
            Findings.Where(f => f.Issue.Code == "launcher_versioned_path");

        public IEnumerable<PackageFinding> Stale => Findings.Where(f => IsStaleFinding(f));
    }

    // Пакет протух: лаунчер обновился, игры удалены или уехали на другую букву.
    private static bool IsStaleFinding(PackageFinding f) =>
        f.Issue.Code is "launcher_updated" or "game_files_missing" or "game_path_wrong_drive";

    private static bool IsGameFinding(PackageFinding f) =>
        f.Issue.Code is "game_files_missing" or "game_path_wrong_drive";

    private void ApplyMaintenanceSnapshot(MaintenanceSnapshot snapshot)
    {
        _lastServe = snapshot;
        RefreshClientUpButton();
        _lastServeFolder = snapshot.Packages.FirstOrDefault(p => p.State == PackageState.Ok)?.PackagePath
                           ?? snapshot.Packages.FirstOrDefault()?.PackagePath;
        var broken = snapshot.Packages.Count(p => p.State == PackageState.Broken);
        var ok = snapshot.Packages.Count(p => p.State == PackageState.Ok);
        var offline = snapshot.Dangling.Count(d => !d.DriveReady);
        var foreign = snapshot.Foreign.Count();
        var versioned = snapshot.Versioned.Count();

        SetCheck(_serveDangling, snapshot.Dangling.Count, snapshot.Dangling.Count == 0 ? Success : Danger);
        SetCheck(_serveForeign, foreign, foreign == 0 ? Success : Danger);
        SetCheck(_serveVersioned, versioned, versioned == 0 ? Success : Warning);

        // Вердикт по самой тяжёлой находке: сначала то, из-за чего смена не начнётся вообще.
        // Заголовок решает ShiftReport — тот же, что уйдёт в отчёт смены и в --serve.
        var shiftInput = new ShiftInput(snapshot.Packages, snapshot.Dangling, snapshot.Conflicts, foreign, versioned, snapshot.Stale.Count());
        var title = ShiftReport.Decide(shiftInput).Title;
        _lastShiftText = ShiftReport.BuildText(shiftInput, DateTime.Now, Environment.MachineName);
        _lastShiftFile = ShiftReport.Save(_lastShiftText, DateTime.Now);
        string detail;
        Color accent;
        if (offline > 0)
        {
            accent = Danger;
            detail = $"Ссылок в пустоту: {offline}. Данные целы — подключите диск и проверьте снова.";
        }
        else if (broken > 0 || snapshot.Conflicts > 0)
        {
            accent = Danger;
            detail = $"Пакетов с проблемами: {broken}, конфликтов путей: {snapshot.Conflicts}. Подробности — в журнале.";
        }
        else if (snapshot.Dangling.Count > 0 || foreign > 0 || versioned > 0)
        {
            accent = Warning;
            detail = $"Висячих ссылок: {snapshot.Dangling.Count}, чужих записей: {foreign}, гниющих путей запускателей: {versioned}. Нажмите на карточку — покажу список и починю.";
        }
        else
        {
            accent = Success;
            detail = $"Проверено пакетов: {snapshot.Packages.Count}, исправных: {ok}. Висячих ссылок и конфликтов нет.";
        }

        if (_serveVerdictTitle is not null) { _serveVerdictTitle.Text = title; }
        if (_serveVerdictText is not null) { _serveVerdictText.Text = detail; }
        if (_serveVerdictCard is CardPanel card)
        {
            card.AccentTop = accent;
            card.AccentBottom = accent;
            card.Invalidate();
        }

        if (_serveList is not null)
        {
            _serveList.BeginUpdate();
            _serveList.Items.Clear();
            foreach (var item in snapshot.Packages)
            {
                var color = item.State switch
                {
                    PackageState.Ok => Success,
                    PackageState.NotApplied => Info,
                    _ => Danger
                };

                var row = new ListViewItem(item.ProfileName) { Tag = new ServeRow(color, item) };
                row.SubItems.Add(item.PackagePath);
                // Видимых игр считаем ПОСЛЕ прохода: невидимые до старта минус те, чьи ветки
                // обслуживание только что забрало в пакет. Без слагаемого GamesCaptured
                // колонка показывала состояние «до» и противоречила журналу: там «захвачено
                // веток — 1», а в таблице «0 из 1».
                var visible = Math.Min(item.GamesTotal,
                    item.GamesTotal - item.GamesInvisibleBefore + item.GamesCaptured);
                row.SubItems.Add(item.GamesTotal == 0 ? "—" : $"{visible} из {item.GamesTotal}");
                row.SubItems.Add(item.State switch
                {
                    PackageState.Ok when FindingsFor(item, f => f.Issue.Code == "layout_legacy").Count > 0 => "исправен · старая раскладка",
                    PackageState.Ok => "исправен",
                    PackageState.NotApplied when IsSuperseded(item) => "заготовка",
                    PackageState.NotApplied when IsEmptyPackage(item) => "пустой",
                    PackageState.NotApplied => "не применён",
                    _ => $"проблем {item.Problems.Count}"
                });
                _serveList.Items.Add(row);
            }

            _serveList.EndUpdate();
        }

        UpdateServeEmptyState();
        // Таблица собрана заново, выбора больше нет — кнопка не должна обещать действие над
        // строкой, которой уже нет (после «Убрать заготовку» она так и висела активной).
        UpdateServeFixButton();

        // Строка журнала обязана повторять вердикт карточки. Раньше она смотрела только на
        // offline и broken, а конфликты путей мимо неё проходили: карточка писала «Клиентов
        // пускать нельзя», а в журнал уходило зелёное «✔ Клиентов пускать нельзя» — строка
        // попадала в фильтр «Успех» и терялась среди нормальных.
        Append((accent == Danger ? "✖ " : accent == Warning ? "⚠ " : "✔ ") + title);
    }

    // Разбор находки — вспомогательный экран. Если он сломается, вкладка обслуживания
    // должна остаться рабочей и сказать, что случилось, а не молча проглотить нажатие.
    private void SafeShow(Action show)
    {
        try
        {
            show();
        }
        catch (Exception ex)
        {
            // В журнал — сообщение, стек — в чёрный ящик: полный стек .NET занимал экран
            // и прятал строки о том, что произошло.
            Append("ОШИБКА разбора: " + ex.Message);
            Program.AppendCrashLog("разбор находки не открылся: " + ex);
            Warn("Не удалось открыть разбор: " + ex.Message);
        }
    }

    private void SetCheck(Label? label, int value, Color color)
    {
        if (label is null)
        {
            return;
        }

        label.Text = value.ToString();
        label.ForeColor = color;
    }

    private sealed record ServeRow(Color Color, PackageServiceResult Result);

    private static bool IsEmptyPackage(PackageServiceResult item) =>
        item.Problems.Any(p => p.StartsWith("package_empty", StringComparison.Ordinal));

    private static bool IsSuperseded(PackageServiceResult item) =>
        item.Problems.Any(p => p.StartsWith("package_superseded", StringComparison.Ordinal));

    private ServeRow? SelectedServeRow() =>
        _serveList?.SelectedItems.Count > 0 ? _serveList.SelectedItems[0].Tag as ServeRow : null;

    // Что именно чинить у выбранного пакета. Порядок важен: сначала то, что повторное
    // применение НЕ лечит. Чужая ветка реестра после «применить заново» никуда не денется —
    // Run.bat снова импортирует её на клиенте; протухший путь запускателя тоже.
    private enum ServeFix { None, RetireStub, CleanForeign, Harden, RefreshLaunchers, TidyGames, AcceptLauncher, Relayout, Apply }

    private IReadOnlyList<PackageFinding> FindingsFor(PackageServiceResult item, Func<PackageFinding, bool> filter) =>
        _lastServe?.Findings
            .Where(f => string.Equals(f.Path, item.PackagePath, StringComparison.OrdinalIgnoreCase) && filter(f))
            .ToList() ?? [];

    private static bool IsForeignFinding(PackageFinding f) =>
        f.Issue.Code is "link_foreign_program" or "registry_foreign_key" or "service_foreign" or "registry_forbidden_key";

    private ServeFix FixFor(PackageServiceResult item)
    {
        if (IsSuperseded(item)) return ServeFix.RetireStub;
        if (IsEmptyPackage(item)) return ServeFix.None;   // применять нечего — только пересборка
        if (FindingsFor(item, IsForeignFinding).Count > 0) return ServeFix.CleanForeign;
        // Открытый на запись пакет — до повторного применения: применение его тоже закрыло
        // бы, но только если всё остальное прошло, а тут чинить больше нечего.
        if (FindingsFor(item, f => f.Issue.Code == "package_acl_weak").Count > 0) return ServeFix.Harden;
        if (FindingsFor(item, f => f.Issue.Code == "launcher_versioned_path").Count > 0) return ServeFix.RefreshLaunchers;
        if (FindingsFor(item, IsGameFinding).Count > 0) return ServeFix.TidyGames;
        if (FindingsFor(item, f => f.Issue.Code == "launcher_updated").Count > 0) return ServeFix.AcceptLauncher;
        // Переезд в Data\ заодно применяет пакет — поэтому он и для «не применён» подходит.
        if (FindingsFor(item, f => f.Issue.Code == "layout_legacy").Count > 0) return ServeFix.Relayout;
        return item.State == PackageState.Ok ? ServeFix.None : ServeFix.Apply;
    }

    private void UpdateServeFixButton()
    {
        if (_serveFix is null)
        {
            return;
        }

        var row = SelectedServeRow();
        var fix = row is null ? ServeFix.None : FixFor(row.Result);
        _serveFix.Enabled = fix != ServeFix.None;
        _serveFix.Text = (row?.Result, fix) switch
        {
            (null, _) => "Исправить выбранный",
            (var r, ServeFix.None) when IsEmptyPackage(r!) => "Пустой — пересоберите",
            (_, ServeFix.RetireStub) => "Убрать заготовку",
            (_, ServeFix.CleanForeign) => "Убрать чужие записи",
            (_, ServeFix.Harden) => "Закрыть от записи юзерами",
            (_, ServeFix.RefreshLaunchers) => "Починить путь запуска",
            (_, ServeFix.TidyGames) => "Навести порядок в играх",
            (_, ServeFix.AcceptLauncher) => "Принять обновление лаунчера",
            (_, ServeFix.Relayout) => "Переложить в Data",
            ({ State: PackageState.NotApplied }, _) => "Применить на этом ПК",
            (_, ServeFix.Apply) => "Починить (применить заново)",
            _ => "Пакет исправен"
        };
    }

    private void FixSelectedServePackage()
    {
        var row = SelectedServeRow();
        if (row is null)
        {
            Warn("Выберите пакет в таблице.");
            return;
        }

        var item = row.Result;
        switch (FixFor(item))
        {
            case ServeFix.RetireStub:
                RetireStubPackage(item);
                return;
            case ServeFix.CleanForeign:
                CleanForeign(FindingsFor(item, IsForeignFinding));
                return;
            case ServeFix.Harden:
                HardenPackage(item);
                return;
            case ServeFix.RefreshLaunchers:
                RefreshVersioned(FindingsFor(item, f => f.Issue.Code == "launcher_versioned_path"));
                return;
            case ServeFix.TidyGames:
                TidyGames(item, FindingsFor(item, IsGameFinding));
                return;
            case ServeFix.AcceptLauncher:
                AcceptLauncher(item, FindingsFor(item, f => f.Issue.Code == "launcher_updated"));
                return;
            case ServeFix.Relayout:
                RelayoutPackage(item);
                return;
            case ServeFix.None:
                return;
        }

        // Применение — та же процедура, что на вкладке «Применить»: с подтверждением,
        // прогрессом и журналом. Повторное применение и есть починка: Run.bat-логика
        // возвращает ссылки на место и импортирует реестр пакета.
        _packageFolder.Text = item.PackagePath;
        LoadPackage();
        if (_config is null)
        {
            return;
        }

        SelectTab(1);
        Append($"Исправление из «Обслуживания»: {item.ProfileName} — применяю пакет на этом ПК.");
        Run(true, OperationMode.All);
    }

    // Закрыть пакет от записи юзерами клуба: служебные файлы и папки служб — только чтение,
    // данные программы — как были. Меняются только права, файлы не трогаются.
    private void HardenPackage(PackageServiceResult item)
    {
        Append($"⏳ Закрываю пакет от записи юзерами: {item.ProfileName}");
        RunBusy(
            () =>
            {
                var root = ConfigStore.ResolvePortableRoot(item.PackagePath);
                var profile = ConfigStore.Load(root).Profiles[0];
                return PackageAcl.Harden(root, profile, Append);
            },
            ok =>
            {
                if (ok)
                {
                    Append("✔ Пакет закрыт: .reg, скрипты запуска и папки служб юзерам только для чтения.");
                }
                else
                {
                    Warn("Закрыть пакет целиком не вышло — подробности в журнале.");
                }

                BeginInvoke(RunMaintenance);
            });
    }

    // Автоподключение при загрузке: включить (или обновить список) / выключить.
    private void ToggleClientUp()
    {
        if (_busy)
        {
            Warn("Операция уже выполняется. Дождитесь «Готово» и повторите.");
            return;
        }

        var installed = ClientUp.IsInstalled();
        var answer = DarkDialog.Show(this,
            installed
                ? "Автоподключение включено: при запуске ПК задача от SYSTEM подключает все пакеты, "
                  + "и лаунчер с ярлыка игры или по протоколу находит свои данные без Run.bat.\n\n"
                  + "«Да» — обновить список пакетов, «Нет» — выключить автоподключение."
                : "При запуске ПК задача планировщика (от SYSTEM) подключит ссылки, реестр и службы "
                  + "всех пакетов — до входа юзера. Тогда лаунчер, запущенный с ярлыка игры, из автозапуска "
                  + "или по ссылке из браузера, находит свои данные, а Run.bat запускает его без запроса прав.\n\n"
                  + "Задача и скрипт лягут на C: в %ProgramData% — сохраните образ C: после включения.\n\nВключить?",
            "Автоподключение при загрузке",
            installed ? MessageBoxButtons.YesNoCancel : MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (answer == DialogResult.Cancel || (!installed && answer != DialogResult.Yes))
        {
            return;
        }

        var turnOff = installed && answer == DialogResult.No;
        var roots = BuildCatalogRoots();
        Append(turnOff ? "⏳ Выключаю автоподключение…" : "⏳ Включаю автоподключение…");
        RunBusy(
            () => turnOff ? ClientUp.Remove(Append) : ClientUp.Install(PackageCatalog.Find(roots), Append),
            ok =>
            {
                if (!ok)
                {
                    Warn(turnOff ? "Выключить автоподключение не вышло — см. журнал." : "Автоподключение включено не полностью — см. журнал.");
                }

                RefreshClientUpButton();
            });
    }

    private void RefreshClientUpButton()
    {
        if (_clientUp is null)
        {
            return;
        }

        // Окно строится до появления хэндла — тогда проверим, когда он появится.
        if (!IsHandleCreated)
        {
            HandleCreated += OnHandleCreatedRefreshClientUp;
            return;
        }

        var button = _clientUp;
        Task.Run(ClientUp.IsInstalled).ContinueWith(task =>
        {
            if (button.IsDisposed || IsDisposed)
            {
                return;
            }

            var on = task.Status == TaskStatus.RanToCompletion && task.Result;
            void Apply()
            {
                button.Text = on ? "Автоподключение ✓" : "Автоподключение";
                _tips.SetToolTip(button, on
                    ? $"Включено: при запуске ПК задача «{ClientUp.TaskName}» подключает пакеты. Журнал на клиенте: {ClientUp.LogPath}. Нажмите, чтобы обновить список или выключить."
                    : "Выключено: лаунчер с ярлыка игры или по протоколу стартует без данных пакета. Нажмите, чтобы включить (то же, что --client-up-install).");
            }

            try
            {
                BeginInvoke(Apply);
            }
            catch (InvalidOperationException)
            {
                // форма ещё без хэндла — подпись по умолчанию тоже верная
            }
        });
    }

    private void OnHandleCreatedRefreshClientUp(object? sender, EventArgs e)
    {
        HandleCreated -= OnHandleCreatedRefreshClientUp;
        RefreshClientUpButton();
    }

    // Старая раскладка → как на образе: Data\<путь как на C:>, короткий Run.bat.
    // Данные только переименовываются внутри папки пакета, ничего не копируется.
    private void RelayoutPackage(PackageServiceResult item)
    {
        var answer = DarkDialog.Show(this,
            $"Пакет «{item.ProfileName}»\n{item.PackagePath}\n\n"
            + "Папки программы переедут внутри пакета в Data\\ — по тем же путям, что на C: "
            + "(Program Files (x86), ProgramData, AppData\\Local…). Run.bat станет коротким: "
            + "сверху один столбец путей, ниже служебное.\n\n"
            + "Данные не копируются и не удаляются. Программу пакета закройте перед переездом.\n\nПереложить?",
            "Переложить в Data", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes)
        {
            return;
        }

        Append($"⏳ Перекладываю «{item.ProfileName}» в Data\\…");
        ShowZipProgress("Перекладываю пакет…");
        RunBusy(
            () => PackageLayout.MigrateAndApply(item.PackagePath, force: false, Append),
            ok =>
            {
                Append(ok ? $"✔ «{item.ProfileName}» переложен и применён." : $"✖ «{item.ProfileName}»: переезд не завершён — см. журнал выше.");
                BeginInvoke(RunMaintenance);   // после снятия _busy
            },
            HideZipProgress);
    }

    // Пустая заготовка, вытесненная рабочим пакетом. Удаляем в КОРЗИНУ, не насовсем:
    // если оператор ошибся с выбором, папка возвращается одним «Восстановить».
    private void RetireStubPackage(PackageServiceResult item)
    {
        var answer = DarkDialog.Show(this,
            $"Пакет «{item.ProfileName}»\n{item.PackagePath}\n\n" +
            "Под его пути данных нет, а сами пути уже ведут в другой, рабочий пакет. " +
            "Папка уйдёт в Корзину (можно восстановить). Рабочий пакет не тронется.\n\nУбрать?",
            "Убрать старую заготовку", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes)
        {
            Append("Отменено пользователем.");
            return;
        }

        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(item.PackagePath,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            Append($"✔ Заготовка убрана в Корзину: {item.PackagePath}");
            RunMaintenance();
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: не удалось убрать заготовку: " + ex.Message);
        }
    }
}
