namespace ClubPortableLinker;

// Разбор находок обслуживания: что именно нашли и кнопка «починить».
//
// Счётчик без списка бесполезен: «чужих записей 22» не говорит оператору ни что это,
// ни что с этим делать. Хуже того, чинилось это только из консоли (`--clean-package`,
// `--refresh-launcher`) — то есть на клубном сервере не чинилось никогда, потому что
// консолью там никто не пользуется. Здесь тот же код, но по кнопке.
public partial class Form1
{
    // Строка разбора: слева — где нашли, справа — что нашли.
    private sealed record DetailRow(string Left, string Right, Color Tint);

    private void ShowDanglingDetails()
    {
        if (_lastServe is null) { Warn("Сначала нажмите «Проверить сервер»."); return; }

        Append($"Разбор: висячие ссылки — {_lastServe.Dangling.Count}.");

        if (_lastServe.Dangling.Count == 0)
        {
            ShowDetails(
                "Ссылки на путях Windows",
                "Висячих ссылок нет — все junction ведут в существующие папки.",
                [], actionText: null, action: null);
            return;
        }

        // Две причины с одинаковым симптомом, но разной ценой ошибки: не подключённый диск
        // чинится за секунду и данные целы, а пропавшая папка пакета — это уже потеря.
        // Сначала показываем отвалившийся диск: он и встречается чаще, и лечится мгновенно.
        var offline = _lastServe.Dangling.Where(d => !d.DriveReady).ToList();
        if (offline.Count > 0)
        {
            ShowDiskOfflineCard(offline);
            return;
        }

        ShowDanglingList(_lastServe.Dangling);
    }

    private void ShowForeignDetails()
    {
        if (_lastServe is null) { Warn("Сначала нажмите «Проверить сервер»."); return; }

        var findings = _lastServe.Foreign.ToList();
        if (findings.Count == 0)
        {
            ShowDetails(
                "Чужие программы в пакетах",
                "Посторонних ссылок и веток реестра в пакетах нет.",
                [], actionText: null, action: null);
            return;
        }

        // Экран макета рассказывает про ОДИН пакет: показываем самый грязный, чистим все.
        var worst = findings
            .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .First();
        ShowPackageAuditCard(worst.First().Package, worst.Key, findings);
    }

    private void ShowVersionedDetails()
    {
        if (_lastServe is null) { Warn("Сначала нажмите «Проверить сервер»."); return; }

        var findings = _lastServe.Versioned.ToList();
        var rows = findings
            .Select(f => new DetailRow(f.Package, f.Issue.Message, Warning))
            .ToList();

        ShowDetails(
            "Пути запускателей",
            rows.Count == 0
                ? "Все запускатели ведут на стабильные пути."
                : "Запускатель указывает внутрь версионной папки (patch\\13225, 13.768.7.6285). "
                  + "После обновления платформы такой папки не станет и Run.bat запустит пустоту.",
            rows,
            actionText: rows.Count == 0 ? null : "Починить пути",
            action: () => RefreshVersioned(findings));
    }

    private void CleanForeign(IReadOnlyList<PackageFinding> findings)
    {
        var packages = findings.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var answer = DarkDialog.Show(
            this,
            $"Убрать чужие записи из пакетов: {packages.Count}?\n\n"
            + "Ветки реестра переедут в карантин .portable\\Removed внутри самого пакета — "
            + "ничего не удаляется.\n\n"
            + "Если чужая ссылка уже применена, она будет ОТЦЕПЛЕНА: ссылка снимается, а данные "
            + "чужой программы возвращаются на их обычный путь Windows. Это перенос файлов — "
            + "на больших папках он занимает время.",
            "Почистить пакеты",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) { return; }

        Append("⏳ Чищу пакеты от чужих записей…");
        ShowZipProgress("Чищу пакеты…");
        RunBusy(
            () =>
            {
                var links = 0;
                var registry = 0;
                var detached = 0;
                var blocked = new List<string>();
                foreach (var package in packages)
                {
                    Append("=== " + package);
                    var result = PackageCleaner.Clean(package, apply: true, Append);
                    links += result.Links;
                    registry += result.RegistryFiles;
                    detached += result.Detached;
                    blocked.AddRange(result.BlockedLinks);
                }

                return (Links: links, Registry: registry, Detached: detached, Blocked: blocked);
            },
            result =>
            {
                // Раньше здесь было одно число, и «0» ничего не объясняло: оператор видел
                // «убрано 0» и считал кнопку сломанной. Теперь итог называет каждую часть.
                if (result.Links + result.Registry == 0 && result.Blocked.Count == 0)
                {
                    Append("Чужих записей не осталось.");
                }
                else
                {
                    Append($"✔ Убрано: ссылок {result.Links} (отцеплено с возвратом данных: "
                           + $"{result.Detached}), веток реестра {result.Registry}.");
                }

                if (result.Blocked.Count > 0)
                {
                    Warn($"Не тронуто ссылок: {result.Blocked.Count}. На пути Windows уже лежат "
                         + "реальные данные — программу переустановили после сборки пакета. "
                         + "Подробности в журнале.");
                }

                // Перепроверяем сразу: иначе на экране остаётся старый счётчик и непонятно,
                // помогла чистка или нет.
                BeginInvoke(RunMaintenance);   // после снятия _busy, иначе «операция уже выполняется»
            },
            HideZipProgress);
    }

    private void RefreshVersioned(IReadOnlyList<PackageFinding> findings)
    {
        var packages = findings.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var answer = DarkDialog.Show(
            this,
            $"Перевести запускатели на стабильные пути в пакетах: {packages.Count}?\n\n"
            + "Программа ищет тот же exe вне версионной папки и переписывает Run.bat на него.",
            "Починить пути запускателей",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) { return; }

        Append("⏳ Чиню пути запускателей…");
        ShowZipProgress("Чиню запускатели…");
        RunBusy(
            () =>
            {
                var fixedCount = 0;
                foreach (var package in packages)
                {
                    Append("=== " + package);
                    fixedCount += PackageCleaner.RefreshLaunchers(package, apply: true, Append);
                }

                return fixedCount;
            },
            fixedCount =>
            {
                if (fixedCount > 0)
                {
                    Append($"✔ Переведено запускателей на стабильный путь: {fixedCount}.");
                }
                else
                {
                    // Молчаливый ноль читался как «кнопка не работает». Стабильного близнеца
                    // рядом нет — значит вендор держит exe только в версионной папке, и лечится
                    // это пересборкой пакета по главной папке программы.
                    Append("Стабильной копии запускателя в пакете нет — путь оставлен как есть.");
                    Warn("Стабильного запускателя рядом не нашлось.\n\n"
                         + "Такой пакет надо пересобрать по главной папке программы: вкладка "
                         + "«Создать пакет» → «Б · Уже установлено» → «Собрать портабл автоматически».");
                }

                BeginInvoke(RunMaintenance);   // после снятия _busy
            },
            HideZipProgress);
    }

    // Игры пакета не на месте: удалённые — reg в карантин, уехавшие на другую букву — путь
    // переписать. Оригиналы reg остаются в .portable\Removed, файлы игр не трогаются.
    private void TidyGames(PackageServiceResult item, IReadOnlyList<PackageFinding> findings)
    {
        var lines = string.Join("\n", findings.Take(8).Select(f => "• " + f.Issue.Message.Split(". ")[0]));
        var answer = DarkDialog.Show(
            this,
            $"Навести порядок в играх пакета «{item.ProfileName}»?\n\n{lines}\n\n"
            + "Удалённым играм регистрация уйдёт в карантин (.portable\\Removed), уехавшим на другой диск — "
            + "перепишется буква. Файлы игр не трогаются.",
            "Игры не на месте",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) { return; }

        Append($"⏳ Навожу порядок в играх: {item.ProfileName}");
        RunBusy(
            () =>
            {
                var root = ConfigStore.ResolvePortableRoot(item.PackagePath);
                var config = ConfigStore.Load(root);
                var profile = config.Profiles[0];
                var tidy = GameStalenessCheck.Tidy(profile, root, prune: true, apply: true, Append);
                if (tidy.Changed)
                {
                    ConfigStore.SavePackage(root, config);
                    PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), Append);
                    PackageIntegrity.Write(root, Append);
                }

                return tidy;
            },
            tidy =>
            {
                Append(tidy.Changed
                    ? $"✔ Переписано на новый диск: {tidy.Retargeted}, убрано удалённых: {tidy.Pruned}."
                    : "Ничего не изменено — подробности в журнале.");
                if (tidy.Skipped > 0)
                {
                    Warn("Часть игр не тронута: нет папки библиотеки или диска. Подробности в журнале.");
                }

                BeginInvoke(RunMaintenance);   // после снятия _busy
            },
            HideZipProgress);
    }

    // Лаунчер обновился после сборки: показать, что нового он завёл вне пакета, и принять версию.
    private void AcceptLauncher(PackageServiceResult item, IReadOnlyList<PackageFinding> findings)
    {
        Append($"⏳ Сверяю «{item.ProfileName}» после обновления лаунчера…");
        RunBusy(
            () => AutoPortableBuilder.DiffPackage(item.PackagePath, null, Append),
            fresh =>
            {
                var answer = DarkDialog.Show(
                    this,
                    (findings.FirstOrDefault()?.Issue.Message.Split(" Проверьте")[0] ?? "Лаунчер обновился.") + "\n\n"
                    + (fresh > 0
                        ? $"Новых папок вне пакета: {fresh} (список в журнале). На клиенте после отката их не будет — "
                          + "лучше пересобрать пакет. Всё равно принять новую версию?"
                        : "Новых папок вне пакета нет. Принять новую версию?"),
                    "Обновление лаунчера",
                    MessageBoxButtons.YesNo,
                    fresh > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Question);
                if (answer != DialogResult.Yes) { return; }

                var root = ConfigStore.ResolvePortableRoot(item.PackagePath);
                var config = ConfigStore.Load(root);
                LauncherStamps.Restamp(config.Profiles[0]);
                ConfigStore.SavePackage(root, config);
                PackageIntegrity.Write(root, Append);
                Append("✔ Версия лаунчера принята.");
                BeginInvoke(RunMaintenance);
            });
    }

    private void ShowDetails(string title, string hint, IReadOnlyList<DetailRow> rows, string? actionText, Action? action)
    {
        using var dialog = new Form
        {
            Text = title,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowIcon = false,
            ClientSize = new Size(880, 480),
            MinimumSize = new Size(640, 360),
            BackColor = Bg,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9.5F)
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Bg,
            Padding = new Padding(16, 14, 16, 12)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));

        var hintLabel = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = TextMuted,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 9F),
            Text = hint
        };

        var list = new DarkListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            GridLines = false,
            BackColor = LogBg,
            ForeColor = TextPrimary,
            BorderStyle = BorderStyle.None,
            Font = new Font("Consolas", 9F),
            // Без OwnerDraw заголовки рисует Windows — белой полосой поверх тёмной темы.
            OwnerDraw = true
        };
        list.Columns.Add("ГДЕ", 210);
        list.Columns.Add("ЧТО НАШЛИ", 630);
        list.DrawColumnHeader += (_, e) =>
        {
            using var back = new SolidBrush(Surface);
            e.Graphics.FillRectangle(back, e.Bounds);
            using var line = new Pen(Border);
            e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            using var text = new SolidBrush(TextDim);
            using var font = new Font("Segoe UI Semibold", 8F);
            e.Graphics.DrawString(e.Header?.Text, font, text,
                new RectangleF(e.Bounds.Left + 8, e.Bounds.Top, e.Bounds.Width - 10, e.Bounds.Height),
                new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap });
        };
        list.DrawSubItem += (_, e) =>
        {
            using var back = new SolidBrush(LogBg);
            e.Graphics.FillRectangle(back, e.Bounds);
            using var text = new SolidBrush(e.SubItem?.ForeColor ?? TextMuted);
            e.Graphics.DrawString(e.SubItem?.Text, list.Font!, text,
                new RectangleF(e.Bounds.Left + 8, e.Bounds.Top, e.Bounds.Width - 10, e.Bounds.Height),
                new StringFormat
                {
                    LineAlignment = StringAlignment.Center,
                    // Слева пути и имена пакетов — режем середину, чтобы остался хвост.
                    // Справа человеческая фраза: там EllipsisPath съедал самое важное —
                    // название чужой программы в середине предложения.
                    Trimming = e.ColumnIndex == 0 ? StringTrimming.EllipsisPath : StringTrimming.EllipsisWord,
                    FormatFlags = StringFormatFlags.NoWrap
                });
        };
        foreach (var row in rows)
        {
            var item = new ListViewItem(row.Left) { ForeColor = row.Tint };
            item.SubItems.Add(new ListViewItem.ListViewSubItem(item, row.Right) { ForeColor = TextMuted });
            list.Items.Add(item);
        }

        if (rows.Count == 0)
        {
            // Пустое состояние: пустая таблица без объяснения читается как «не работает».
            list.Items.Add(new ListViewItem("— чисто —") { ForeColor = Success });
        }

        list.Resize += (_, _) =>
        {
            var free = list.ClientSize.Width - 210 - 4;
            if (free > 200) { list.Columns[1].Width = free; }
        };

        // Ряд кнопок — сеткой: во FlowLayoutPanel он разъезжается при смене DPI.
        var buttons = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Bg
        };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));

        var close = SecondaryButton("Закрыть");
        close.Width = 110;
        close.Height = 36;
        close.Click += (_, _) => dialog.Close();

        buttons.Controls.Add(new Panel { Dock = DockStyle.Fill, BackColor = Bg }, 0, 0);
        if (actionText is not null && action is not null)
        {
            var act = MainButton(actionText);
            act.Width = 180;
            act.Height = 36;
            act.Click += (_, _) =>
            {
                dialog.Close();
                action();
            };
            buttons.Controls.Add(act, 1, 0);
        }
        else
        {
            buttons.Controls.Add(new Panel { Dock = DockStyle.Fill, BackColor = Bg }, 1, 0);
        }

        buttons.Controls.Add(close, 2, 0);

        layout.Controls.Add(hintLabel, 0, 0);
        layout.Controls.Add(list, 0, 1);
        layout.Controls.Add(buttons, 0, 2);
        dialog.Controls.Add(layout);
        dialog.ShowDialog(this);
    }
}
