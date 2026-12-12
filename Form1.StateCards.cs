using System.Diagnostics;
using static ClubPortableLinker.DesignKit;

namespace ClubPortableLinker;

// Экраны состояний из макета: «Диск не подключён» и «Чужие программы в пакете».
// Размеры, отступы, цвета и тексты — из ops\design-canvas\DiskOffline.dc.html и
// PackageAudit.dc.html. Числа и списки подставляются из реального прохода обслуживания.
public partial class Form1
{
    // Цвета из макета, которых нет в основной палитре окна (тонированные подложки).
    private static Color Tint(Color color, double alpha) => Blend(color, Surface, alpha);

    private Form NewStateDialog(string title, int width, int height)
    {
        return new Form
        {
            Text = title,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowIcon = false,
            ClientSize = new Size(width, height),
            BackColor = Bg,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9F)
        };
    }

    // ───────────────────────── Диск не подключён ─────────────────────────
    private void ShowDiskOfflineCard(IReadOnlyList<ServerMaintenance.DanglingLink> links)
    {
        var drives = links.Select(l => DriveOf(l.Target)).Where(d => d.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var drive = drives.Count == 1 ? drives[0] : string.Join(", ", drives);

        // Высота по содержимому: макет нарисован на пяти строках, а в жизни их бывает две —
        // фиксированные 520 оставляли снизу пустую плиту.
        var rowsShown = Math.Min(links.Count, 5);
        using var dialog = NewStateDialog("Диск не подключён", 900,
            326 + rowsShown * 39 + (links.Count > rowsShown ? 26 : 0));

        var card = new StateCard
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0),
            BackColor = Surface,
            BorderColor = Danger,
            Radius = 14
        };

        // Шапка: плитка с иконкой, заголовок с подзаголовком, справа «код 2».
        var header = new StateCard
        {
            Dock = DockStyle.Top,
            Height = 92,
            Radius = 14,
            GradientFrom = DesignKit.Blend(Danger, Surface, 0.12),
            GradientTo = Surface,
            Padding = new Padding(24, 22, 24, 18)
        };

        var badge = new StateCard
        {
            Dock = DockStyle.Right,
            Width = 62,
            Height = 26,
            Radius = 7,
            BackColor = Tint(Danger, 0.12),
            BorderColor = Blend(Danger, Surface, 0.4),
            Margin = new Padding(0)
        };
        badge.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            Text = "код 2",
            ForeColor = Danger,
            BackColor = Color.Transparent,
            Font = new Font("Consolas", 8.5F),
            TextAlign = ContentAlignment.MiddleCenter
        });

        var tile = new IconTile
        {
            Dock = DockStyle.Left,
            Width = 44,
            Height = 44,
            Kind = "disk-off",
            Tint = Danger,
            TileColor = Tint(Danger, 0.14),
            Margin = new Padding(0, 0, 16, 0)
        };

        var headText = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(16, 0, 12, 0) };
        headText.Controls.Add(new MarkupLabel
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 9.5F),
            ForeColor = TextMuted,
            AccentColor = TextPrimary,
            Markup = $"На путях Windows осталось **{Plural(links.Count, "ссылка", "ссылки", "ссылок")}**, "
                     + $"ведущих на диск **{(drive.Length > 0 ? drive : "игровой диск")}**. "
                     + "Программы по этим путям не запустятся."
        });
        headText.Controls.Add(new Label
        {
            Dock = DockStyle.Top,
            Height = 26,
            Text = "Игровой диск не подключён",
            ForeColor = TextPrimary,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 12.5F, FontStyle.Bold)
        });

        // Порядок важен: правый край, потом левый, потом растягиваемая середина.
        header.Controls.Add(headText);
        header.Controls.Add(tile);
        header.Controls.Add(WrapRight(badge, 70, 26));

        // Успокаивающая плашка: данные целы.
        var calm = BannerRow(
            "shield-check", Success,
            "Данные целы — они на неподключённом диске. Подключите его, и всё заработает само.");
        calm.Margin = new Padding(24, 0, 24, 18);

        var caption = new Label
        {
            Dock = DockStyle.Top,
            Height = 18,
            Text = "ПУТИ, КОТОРЫЕ СЕЙЧАС НЕ РАБОТАЮТ",
            ForeColor = TextFaint,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 7.5F)
        };

        // Список: в макете 5 строк и хвост «…и ещё N». Полный список — по кнопке.
        var shown = links.Take(5).ToList();
        var list = DarkList(shown.Select(l => (Control)LinkRow(l)).ToList(),
            links.Count > shown.Count ? $"…и ещё {links.Count - shown.Count} таких же" : null);
        // Подложка списка тянется по содержимому, как в макете: растянутая на всю высоту
        // выглядит как пустая таблица, будто чего-то не хватает.
        list.Dock = DockStyle.Top;
        list.Height = shown.Count * 39 + (links.Count > shown.Count ? 26 : 0) + 6;

        var actions = ActionRow(
            mainText: "Проверить снова",
            mainGlyph: "refresh",
            mainAction: () => { dialog.Close(); RunMaintenance(); },
            secondText: links.Count > shown.Count ? $"Показать все {links.Count}" : "Открыть журнал",
            secondAction: () =>
            {
                dialog.Close();
                if (links.Count > shown.Count) { ShowDanglingList(links); } else { OpenFullLog(); }
            },
            note: "Ссылки не трогаем: они оживут сами,\nкогда диск вернётся.");

        // Собираем снизу вверх: Dock.Top кладёт последнего добавленного выше остальных.
        var body = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(24, 0, 24, 0) };
        body.Controls.Add(list);
        body.Controls.Add(caption);

        card.Controls.Add(body);
        card.Controls.Add(actions);
        card.Controls.Add(calm);
        card.Controls.Add(header);

        var outer = new Panel { Dock = DockStyle.Fill, BackColor = Bg, Padding = new Padding(26) };
        outer.Controls.Add(card);
        dialog.Controls.Add(outer);
        dialog.ShowDialog(this);
    }

    private Control LinkRow(ServerMaintenance.DanglingLink link)
    {
        var row = new Panel { Dock = DockStyle.Top, Height = 39, BackColor = LogBg, Padding = new Padding(16, 0, 16, 0) };
        row.Paint += (_, e) =>
        {
            using var line = new Pen(HeaderBg);
            e.Graphics.DrawLine(line, 0, row.Height - 1, row.Width, row.Height - 1);
        };

        var icon = new IconTile
        {
            Dock = DockStyle.Left,
            Width = 26,
            Kind = "link-broken",
            Tint = link.DriveReady ? Warning : Danger,
            Weight = 1.6f
        };

        var target = new Label
        {
            Dock = DockStyle.Right,
            Width = 300,
            Text = link.Target,
            ForeColor = TextFaint,
            BackColor = Color.Transparent,
            Font = new Font("Consolas", 8.5F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft
        };
        var arrow = new IconTile
        {
            Dock = DockStyle.Right,
            Width = 24,
            Kind = "arrow-right",
            Tint = DisabledText,
            Weight = 1.6f
        };
        var source = new Label
        {
            Dock = DockStyle.Fill,
            Text = link.Link,
            ForeColor = LogFg,
            BackColor = Color.Transparent,
            Font = new Font("Consolas", 8.5F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(12, 0, 0, 0)
        };

        row.Controls.Add(source);
        row.Controls.Add(arrow);
        row.Controls.Add(target);
        row.Controls.Add(icon);
        return row;
    }

    private void ShowDanglingList(IReadOnlyList<ServerMaintenance.DanglingLink> links)
    {
        var rows = links
            .Select(l => new DetailRow(l.Link,
                (l.DriveReady ? "папка пакета не найдена → " : "диск не подключён → ") + l.Target,
                l.DriveReady ? Warning : Danger))
            .ToList();
        ShowDetails("Ссылки на путях Windows", "Полный список висячих ссылок.", rows, null, null);
    }

    // ───────────────────── Чужие программы в пакете ─────────────────────
    private void ShowPackageAuditCard(string package, string packagePath, IReadOnlyList<PackageFinding> findings)
    {
        var folders = findings.Where(f => f.Issue.Code == "link_foreign_program").ToList();
        var keys = findings.Where(f => f.Issue.Code == "registry_foreign_key").ToList();
        var applied = _lastServe?.Packages.FirstOrDefault(p =>
            string.Equals(p.PackagePath, packagePath, StringComparison.OrdinalIgnoreCase))?.State == PackageState.Ok;
        var totalKeys = CountRegistryFiles(packagePath);

        // Высота по самой длинной колонке: макет нарисован на 3–4 строках, реальных находок
        // бывает и одна — фиксированные 700 оставляли внизу пустую плиту.
        var rowsShown = Math.Max(Math.Min(folders.Count, 4), Math.Min(keys.Count, 4));
        using var dialog = NewStateDialog("Чужие программы в пакете", 900,
            348 + rowsShown * 46 + (folders.Count > 4 || keys.Count > 4 ? 26 : 0));

        var card = new StateCard
        {
            Dock = DockStyle.Fill,
            BackColor = Surface,
            BorderColor = Warning,
            Radius = 14
        };

        var header = new StateCard
        {
            Dock = DockStyle.Top,
            // 96 обрезало вторую строку подзаголовка на «…на каждом клиенте».
            Height = 108,
            Radius = 14,
            GradientFrom = DesignKit.Blend(Warning, Surface, 0.12),
            GradientTo = Surface,
            Padding = new Padding(24, 22, 24, 16)
        };
        var tile = new IconTile
        {
            Dock = DockStyle.Left,
            Width = 44,
            Kind = "warn-triangle",
            Tint = Warning,
            TileColor = Tint(Warning, 0.14)
        };
        var headText = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(16, 0, 0, 0) };
        headText.Controls.Add(new MarkupLabel
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 9.5F),
            ForeColor = TextMuted,
            AccentColor = TextPrimary,
            Markup = $"Пакет **{package}** захватил записи, у которых с ним общее только родовое слово. "
                     + "Применение увезёт их данные внутрь пакета — на каждом клиенте."
        });
        headText.Controls.Add(new Label
        {
            Dock = DockStyle.Top,
            Height = 26,
            Text = "В пакете есть чужие программы",
            ForeColor = TextPrimary,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 12.5F, FontStyle.Bold)
        });
        header.Controls.Add(headText);
        header.Controls.Add(tile);

        // Самое опасное — крупнейшая чужая папка с её размером.
        var worst = folders
            .Select(f => (Finding: f, Size: FolderSize(f.Issue.Path)))
            .OrderByDescending(x => x.Size)
            .FirstOrDefault();
        var danger = BannerRow(
            "alert-circle", Danger,
            worst.Finding is null
                ? "Чужих папок нет — захвачены только ветки реестра."
                : $"**{NameOf(worst.Finding.Issue.Path)}**{(worst.Size > 0 ? " — " + HumanSize(worst.Size) : string.Empty)}. "
                  + (applied ? "Пакет уже применён — данные внутри пакета." : "Сейчас цела: пакет ещё не применён."),
            background: Tint(Danger, 0.08),
            border: Blend(Danger, Surface, 0.35));
        danger.Margin = new Padding(24, 0, 24, 16);

        // Две колонки: чужие папки и чужие ветки реестра.
        var columns = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        columns.Controls.Add(ListColumn("ЧУЖИЕ ПАПКИ", folders.Count.ToString(),
            folders.Take(4).Select(f => (Control)FolderRow(f)).ToList(),
            folders.Count > 4 ? $"…и ещё {folders.Count - 4}" : null, new Padding(0, 0, 8, 0)), 0, 0);
        columns.Controls.Add(ListColumn("ЧУЖИЕ ВЕТКИ РЕЕСТРА",
            totalKeys > 0 ? $"{keys.Count} из {totalKeys}" : keys.Count.ToString(),
            keys.Take(4).Select(f => (Control)KeyRow(f)).ToList(),
            keys.Count > 4 ? $"…и ещё {keys.Count - 4}" : null, new Padding(8, 0, 0, 0)), 1, 0);

        var why = BannerRow(
            "info-circle", Info,
            "Run.bat импортирует **все** .reg пакета при каждом запуске, под администратором. "
            + "Так на клиент приезжает чужой реестр — вплоть до меню правой кнопки Рабочего стола Windows.",
            background: CardGradBottom,
            border: Surface2,
            textColor: TextMuted,
            height: 62);
        why.Margin = new Padding(24, 16, 24, 0);

        var actions = ActionRow(
            mainText: "Убрать чужое из пакета",
            mainGlyph: "trash",
            mainAction: () => { dialog.Close(); CleanForeign(findings); },
            secondText: "Показать список",
            secondAction: () =>
            {
                dialog.Close();
                ShowDetails("Чужие программы в пакетах", "Полный список находок.",
                    findings.Select(f => new DetailRow(f.Package, f.Issue.Message, Danger)).ToList(), null, null);
            },
            note: "Файлы не удаляются —\nпереезжают в карантин внутри пакета.");

        var body = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(24, 0, 24, 0) };
        body.Controls.Add(columns);

        card.Controls.Add(body);
        card.Controls.Add(actions);
        card.Controls.Add(why);
        card.Controls.Add(danger);
        card.Controls.Add(header);

        var outer = new Panel { Dock = DockStyle.Fill, BackColor = Bg, Padding = new Padding(26) };
        outer.Controls.Add(card);
        dialog.Controls.Add(outer);
        dialog.ShowDialog(this);
    }

    private Control FolderRow(PackageFinding finding)
    {
        var path = finding.Issue.Path ?? string.Empty;
        var row = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = LogBg, Padding = new Padding(14, 0, 14, 0) };
        row.Paint += (_, e) =>
        {
            using var line = new Pen(HeaderBg);
            e.Graphics.DrawLine(line, 0, row.Height - 1, row.Width, row.Height - 1);
        };

        var size = FolderSize(path);
        var sizeLabel = new Label
        {
            Dock = DockStyle.Right,
            Width = 62,
            Text = size > 0 ? HumanSize(size) : "—",
            ForeColor = TextDim,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 8F),
            TextAlign = ContentAlignment.MiddleRight
        };

        var text = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(10, 5, 4, 5) };
        text.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            Text = ShortPath(path),
            ForeColor = DisabledText,
            BackColor = Color.Transparent,
            Font = new Font("Consolas", 7.5F),
            AutoEllipsis = true
        });
        text.Controls.Add(new Label
        {
            Dock = DockStyle.Top,
            Height = 17,
            Text = NameOf(path),
            ForeColor = TextPrimary,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 8.5F),
            AutoEllipsis = true
        });

        row.Controls.Add(text);
        row.Controls.Add(sizeLabel);
        row.Controls.Add(Dot(Danger));
        return row;
    }

    private Control KeyRow(PackageFinding finding)
    {
        var row = new Panel { Dock = DockStyle.Top, Height = 36, BackColor = LogBg, Padding = new Padding(14, 0, 14, 0) };
        row.Paint += (_, e) =>
        {
            using var line = new Pen(HeaderBg);
            e.Graphics.DrawLine(line, 0, row.Height - 1, row.Width, row.Height - 1);
        };

        row.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            Text = ShortKey(KeyOf(finding.Issue.Message)),
            ForeColor = LogFg,
            BackColor = Color.Transparent,
            Font = new Font("Consolas", 8F),
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(10, 0, 0, 0)
        });
        row.Controls.Add(Dot(Danger));
        return row;
    }

    // ───────────────────────── общие детали ─────────────────────────
    private static Control Dot(Color color)
    {
        var dot = new IconTile { Dock = DockStyle.Left, Width = 12, Kind = "none", Tint = color };
        dot.Paint += (_, e) =>
        {
            using var brush = new SolidBrush(color);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.FillEllipse(brush, (dot.Width - 6) / 2f, (dot.Height - 6) / 2f, 6, 6);
        };
        return dot;
    }

    private Control BannerRow(string glyph, Color tint, string markup, Color? background = null,
        Color? border = null, Color? textColor = null, int height = 46)
    {
        var banner = new StateCard
        {
            Dock = DockStyle.Top,
            Height = height,
            Radius = 10,
            BackColor = background ?? Tint(tint, 0.08),
            BorderColor = border ?? Blend(tint, Surface, 0.3),
            Padding = new Padding(16, 11, 16, 11)
        };
        banner.Controls.Add(new MarkupLabel
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 9.5F),
            ForeColor = textColor ?? TextPrimary,
            AccentColor = TextPrimary,
            Markup = markup,
            Padding = new Padding(11, 0, 0, 0)
        });
        banner.Controls.Add(new IconTile
        {
            Dock = DockStyle.Left,
            Width = 22,
            Kind = glyph,
            Tint = tint,
            Weight = 1.8f
        });
        return banner;
    }

    private Control ListColumn(string caption, string counter, IReadOnlyList<Control> rows, string? tail, Padding margin)
    {
        var column = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = margin };

        var head = new Panel { Dock = DockStyle.Top, Height = 22, BackColor = Color.Transparent };
        head.Controls.Add(new Label
        {
            Dock = DockStyle.Left,
            Width = 200,
            Text = caption,
            ForeColor = TextFaint,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 7.5F)
        });
        head.Controls.Add(new Label
        {
            Dock = DockStyle.Right,
            Width = 70,
            Text = counter,
            ForeColor = Danger,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 8F),
            TextAlign = ContentAlignment.MiddleRight
        });

        column.Controls.Add(DarkList(rows, tail));
        column.Controls.Add(head);
        return column;
    }

    // Тёмная подложка списка (#0b0b0e) со скруглением и хвостом «…и ещё N».
    private Control DarkList(IReadOnlyList<Control> rows, string? tail)
    {
        var box = new StateCard
        {
            Dock = DockStyle.Fill,
            Radius = 10,
            BackColor = LogBg,
            Margin = new Padding(0, 6, 0, 0)
        };

        if (tail is not null)
        {
            box.Controls.Add(new Label
            {
                Dock = DockStyle.Top,
                Height = 26,
                Text = tail,
                ForeColor = DisabledText,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 8F),
                Padding = new Padding(14, 0, 0, 0)
            });
        }

        // Обратный порядок: Dock.Top ставит последнего добавленного первым.
        foreach (var row in rows.Reverse())
        {
            box.Controls.Add(row);
        }

        if (rows.Count == 0)
        {
            box.Controls.Add(new Label
            {
                Dock = DockStyle.Top,
                Height = 34,
                Text = "— чисто —",
                ForeColor = Success,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 8.5F),
                Padding = new Padding(14, 0, 0, 0)
            });
        }

        return box;
    }

    private Control ActionRow(string mainText, string mainGlyph, Action mainAction,
        string secondText, Action secondAction, string note)
    {
        var row = new Panel { Dock = DockStyle.Bottom, Height = 76, BackColor = Color.Transparent, Padding = new Padding(24, 20, 24, 20) };

        var main = MainButton("      " + mainText);
        // Ширину меряем по реальному тексту в его шрифте: прикидка «символы × 7» обрезала
        // кнопку до «Проверить сн…».
        main.Width = TextRenderer.MeasureText("      " + mainText, main.Font).Width + 28;
        main.Height = 40;
        main.Dock = DockStyle.Left;
        main.Radius = 10;
        main.Click += (_, _) => mainAction();
        // Отступ под иконку уже заложен пробелами в тексте кнопки.
        main.Glyph = mainGlyph;
        main.GlyphColor = OnAccent;

        var second = SecondaryButton(secondText);
        second.Width = TextRenderer.MeasureText(secondText, second.Font).Width + 30;
        second.Height = 40;
        second.Dock = DockStyle.Left;
        second.Radius = 10;
        second.Margin = new Padding(10, 0, 0, 0);
        second.Click += (_, _) => secondAction();

        var hint = new Label
        {
            Dock = DockStyle.Right,
            Width = 260,
            Text = note,
            ForeColor = TextFaint,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 8.5F),
            TextAlign = ContentAlignment.MiddleRight
        };

        // Кнопки в одном контейнере: Dock.Left у двух подряд иначе слипается с отступами.
        var buttons = new Panel { Dock = DockStyle.Left, Width = main.Width + second.Width + 10, BackColor = Color.Transparent };
        second.Left = main.Width + 10;
        second.Dock = DockStyle.None;
        second.Top = 0;
        main.Dock = DockStyle.None;
        buttons.Controls.Add(main);
        buttons.Controls.Add(second);

        row.Controls.Add(hint);
        row.Controls.Add(buttons);
        return row;
    }

    private static string DriveOf(string path)
    {
        try { return Path.GetPathRoot(path)?.TrimEnd('\\') ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string NameOf(string? path) =>
        string.IsNullOrEmpty(path) ? "—" : Path.GetFileName(path.TrimEnd('\\'));

    // Путь как в макете: только хвост, без диска и пользователя.
    private static string ShortPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) { return string.Empty; }

        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 3 ? path : string.Join('\\', parts.Skip(Math.Max(0, parts.Length - 3)));
    }

    // Куст сокращаем как в макете: полное HKEY_LOCAL_MACHINE\SOFTWARE\Classes\… не влезает
    // в колонку и переносится посреди слова.
    private static string ShortKey(string key)
    {
        return key
            .Replace("HKEY_LOCAL_MACHINE", "HKLM", StringComparison.OrdinalIgnoreCase)
            .Replace("HKEY_CURRENT_USER", "HKCU", StringComparison.OrdinalIgnoreCase)
            .Replace("HKEY_CLASSES_ROOT", "HKCR", StringComparison.OrdinalIgnoreCase)
            .Replace("HKEY_USERS", "HKU", StringComparison.OrdinalIgnoreCase)
            .Replace("\\SOFTWARE\\Classes\\", "\\Classes\\", StringComparison.OrdinalIgnoreCase)
            .Replace("\\SOFTWARE\\WOW6432Node\\", "\\WOW64\\", StringComparison.OrdinalIgnoreCase)
            .Replace("\\SOFTWARE\\", "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static string KeyOf(string message)
    {
        const string prefix = "Ветка реестра чужой программы: ";
        var start = message.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0) { return message; }

        var rest = message[(start + prefix.Length)..];
        var stop = rest.IndexOf(". Совпало", StringComparison.Ordinal);
        return stop > 0 ? rest[..stop] : rest;
    }

    private static int CountRegistryFiles(string packagePath)
    {
        try
        {
            var registry = Path.Combine(packagePath, ConfigStore.PortableDirectoryName, "Registry");
            return Directory.Exists(registry)
                ? Directory.EnumerateFiles(registry, "*.reg", SearchOption.AllDirectories).Count()
                : 0;
        }
        catch { return 0; }
    }

    // Размер папки с ограничением по времени: чужая папка может оказаться на 2 ГБ мелких
    // файлов (Telegram), и полный обход подвесил бы диалог на открытии.
    private static long FolderSize(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) { return 0; }

        var watch = Stopwatch.StartNew();
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { /* исчез по пути */ }
                if (watch.ElapsedMilliseconds > 1200) { break; }
            }
        }
        catch { /* нет доступа — покажем прочерк */ }

        return total;
    }

    private static string HumanSize(long bytes)
    {
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return value >= 100 || unit == 0
            ? $"{value:0} {units[unit]}"
            : $"{value:0.#} {units[unit]}".Replace('.', ',');
    }

    private static string Plural(int count, string one, string few, string many)
    {
        var mod100 = count % 100;
        var mod10 = count % 10;
        var word = mod100 is >= 11 and <= 14 ? many
            : mod10 == 1 ? one
            : mod10 is >= 2 and <= 4 ? few
            : many;
        return $"{count} {word}";
    }

    private static Control WrapRight(Control control, int width, int height)
    {
        var host = new Panel { Dock = DockStyle.Right, Width = width, BackColor = Color.Transparent };
        control.Dock = DockStyle.None;
        control.Width = width - 8;
        control.Height = height;
        control.Top = 2;
        control.Left = 8;
        host.Controls.Add(control);
        return host;
    }
}
