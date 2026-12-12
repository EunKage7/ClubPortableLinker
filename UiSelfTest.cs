using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace ClubPortableLinker;

// Визуальный автотест интерфейса (этап 1 плана ops\ROADMAP.md).
//
// Зачем отдельный режим внутри программы, а не скрипт снаружи: снаружи видно только
// картинку, и «влезает ли текст в кнопку» приходится определять глазами по скриншоту —
// именно так в прошлой сессии дважды был сделан неверный вывод. Изнутри процесса можно
// ЗАМЕРИТЬ: сравнить ширину текста в реальном шрифте контрола с его шириной, проверить,
// что контрол не вылез за клиентскую область родителя, что у каждой кнопки есть обработчик
// и подсказка. Это факты, а не впечатление.
//
// Запуск:  ClubPortableLinker.exe --ui-selftest <папка-отчёта> [--scale 1.25]
// Ничего в системе не меняет: только строит окно, снимает его и пишет отчёт.
internal static class UiSelfTest
{
    private const uint PwRenderFullContent = 2;

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    private sealed record Finding(string Kind, string Where, string Detail);

    // Имена файлов снимков по вкладкам. Массив ОТСТАВАЛ от окна: вкладок стало пять
    // («Обслуживание»), а имён осталось четыре — весь визуальный тест падал с
    // IndexOutOfRange ещё до первого снимка. Обращение теперь через Slug(), который
    // переживает любую следующую вкладку.
    private static readonly string[] TabSlugs =
        ["1-sozdat", "2-primenit", "3-igry", "4-biblioteka", "5-obsluzhivanie"];

    // Прогон с увеличенным шрифтом: там корневые контейнеры заведомо больше окна, и это
    // отдельный факт, а не шесть расхождений.
    private static bool ScaledFonts;

    // Насколько глубоко контрол лежит от формы. Нужно только для прогонов с увеличенным
    // шрифтом: там корневые контейнеры (шапка, сайдбар, тело, подсказка) заведомо шире
    // окна, потому что форма отмасштабирована под шрифт, а размер окна фиксирован. Это
    // один факт про размер окна — он отдельной находкой; настоящие расхождения лежат
    // глубже, в карточках и кнопках.
    // Раскладка считается устоявшейся, когда два замера подряд дают одинаковый отпечаток
    // (сумма координат и размеров всех контролов). Обычно хватает одной итерации; предел в
    // 8 попыток — чтобы тест не завис, если что-то анимируется бесконечно.
    /// <summary>Дождаться, пока раскладка устоится.</summary>
    /// <remarks>
    /// Прежняя версия выходила по ПЕРВОМУ совпадению отпечатка и не проверяла, разложилось ли
    /// окно вообще. Из-за этого тест иногда снимал ещё не собранное окно и выдавал десятки
    /// «расхождений» с невозможными числами (Width=0, Width=-35, X=-345) и снимком 160×28,
    /// а следующий прогон на том же коде давал 0. Такой тест хуже, чем никакого: он одинаково
    /// легко и прячет поломку, и выдумывает её.
    ///
    /// Теперь ждём ДВА совпадения отпечатка подряд и убеждаемся, что раскладка осмысленная —
    /// окно ненулевого размера и его дети реально расставлены.
    /// </remarks>
    private static void WaitForStableLayout(Control root)
    {
        var previous = LayoutFingerprint(root);
        var stableInARow = 0;

        for (var attempt = 0; attempt < 25; attempt++)
        {
            Pump(220);
            var current = LayoutFingerprint(root);

            if (current == previous && LayoutLooksReady(root))
            {
                if (++stableInARow >= 2)
                {
                    return;
                }
            }
            else
            {
                stableInARow = 0;
            }

            previous = current;
        }
    }

    // Раскладка считается собранной, если само окно ненулевое и заметная часть его контейнеров
    // получила размеры. На неразложенном окне почти всё нулевое — именно это и надо отсеять.
    private static bool LayoutLooksReady(Control root)
    {
        if (root.Width < 200 || root.Height < 200)
        {
            return false;
        }

        var total = 0;
        var sized = 0;
        foreach (var c in FindAll<Control>(root))
        {
            total++;
            if (c.Width > 0 && c.Height > 0)
            {
                sized++;
            }
        }

        if (total == 0 || sized * 4 < total * 3) // не меньше трёх четвертей
        {
            return false;
        }

        // И ни один КОНТЕЙНЕР с видимыми детьми не должен быть нулевым: доля «три четверти»
        // легко набирается листьями, пока сетки ещё не пересчитаны, — а выдуманные
        // расхождения порождают именно нулевые родители.
        foreach (var c in FindAll<Control>(root))
        {
            if (c.Visible && c.Controls.Count > 0 && c.Controls.Cast<Control>().Any(x => x.Visible)
                && (c.Width <= 0 || c.Height <= 0))
            {
                return false;
            }
        }

        return true;
    }

    private static long LayoutFingerprint(Control root)
    {
        long sum = 0;
        foreach (var c in FindAll<Control>(root))
        {
            var b = c.Bounds;
            sum += b.X + (b.Y * 3L) + (b.Width * 7L) + (b.Height * 11L);
        }

        return sum;
    }

    private static int DepthFromForm(Control control)
    {
        var depth = 0;
        for (var parent = control.Parent; parent is not null and not Form; parent = parent.Parent)
        {
            depth++;
        }

        return depth;
    }

    private static string Slug(int index) =>
        index >= 0 && index < TabSlugs.Length ? TabSlugs[index] : $"{index + 1}-tab";

    // Кнопки, которые ЖМЁМ живьём. Всё остальное не трогаем: «Сделать всё», «Ссылки»,
    // «Реестр», «Вернуть как было» необратимы, а «...»/«Добавить папку» открывают модальный
    // диалог и подвесили бы автотест насмерть.
    private static readonly string[] SafeToClick =
    [
        "Всё", "Ошибки", "Успех",
        "Создать пакет", "Применить / Проверить", "Игры и reg", "Библиотека",
        "Сканировать ПК", "Сканировать"
    ];

    // Идёт самотест: окно не показывает тосты (они отдельные окна поверх снимков) и
    // держит журнал открытым — по нему сверяется палитра.
    public static bool Running { get; private set; }

    public static int Run(string[] args)
    {
        Running = true;
        var outDir = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal)
            ? args[1]
            : Path.Combine(AppContext.BaseDirectory, "ui-selftest");
        var scale = 1.0f;
        var scaleIndex = Array.FindIndex(args, a => a.Equals("--scale", StringComparison.OrdinalIgnoreCase));
        if (scaleIndex >= 0 && scaleIndex + 1 < args.Length)
        {
            float.TryParse(args[scaleIndex + 1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out scale);
            if (scale < 0.5f || scale > 3f) { scale = 1.0f; }
        }

        Directory.CreateDirectory(outDir);
        ApplicationConfiguration.Initialize();

        var findings = new List<Finding>();
        var shots = new List<string>();
        var report = new StringBuilder();

        var form = new Form1();
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(0, 0);
        form.Show();
        Pump(1200);

        // Отдельный режим для экранов состояний: они модальные, живут поверх окна и по
        // клику мышью снимаются ненадёжно (нужно попасть в кнопку, дождаться прохода,
        // не задеть соседнюю). Здесь они открываются напрямую и снимаются как есть.
        if (args.Contains("--states", StringComparer.OrdinalIgnoreCase))
        {
            var states = form.CaptureStateCards(outDir, Pump);
            form.Close();
            Pump(300);
            foreach (var shot in states)
            {
                Console.WriteLine("снимок: " + shot);
            }

            return 0;
        }

        if (Math.Abs(scale - 1.0f) > 0.001f)
        {
            // Увеличиваем ТОЛЬКО шрифты, раскладку не трогаем. Это не эмуляция системного
            // DPI (её честно не сделать: form.Scale вместе с фикс-размерами ячеек даёт
            // раскладку, которой на живом 125 % не бывает, и тест сыпет выдуманными
            // расхождениями — проверено). Зато это ровно тот риск, который DPI и приносит:
            // шрифт вырос, ширины остались — что перестанет влезать.
            ScaleFonts(form, scale);
            ScaledFonts = true;
            Pump(800);
        }

        var geometries = new (string Tag, Action Apply)[]
        {
            ("min", () => { form.WindowState = FormWindowState.Normal; form.Size = form.MinimumSize; }),
            ("1400x900", () => { form.WindowState = FormWindowState.Normal; form.Size = new Size(1400, 900); }),
            ("max", () => { form.WindowState = FormWindowState.Maximized; })
        };

        var tabs = FindAll<TabControl>(form).FirstOrDefault();
        if (tabs is null)
        {
            Console.Error.WriteLine("UI-selftest: TabControl не найден — окно построено не так, как ожидалось.");
            return 3;
        }

        var scaleTag = Math.Abs(scale - 1.0f) < 0.001f ? "font100" : $"font{(int)Math.Round(scale * 100)}";

        foreach (var (tag, apply) in geometries)
        {
            // На масштабах >100% снимаем только рабочий размер: min/max там повторяют те же
            // расхождения, а отчёт разбухает вдвое.
            if (scaleTag != "font100" && tag != "1400x900") { continue; }

            apply();
            Pump(700);

            // Ждём, пока раскладка УСТОИТСЯ. Без этого замер иногда попадал в момент, когда
            // WinForms ещё пересчитывает окно после смены размера: родители с нулевой
            // шириной, контролы с отрицательным X — и отчёт разом выдавал 122 выдуманных
            // расхождения, а следующий прогон на том же коде — ноль. Тест, который врёт
            // через раз, читать никто не станет.
            WaitForStableLayout(form);

            for (var i = 0; i < tabs.TabPages.Count; i++)
            {
                tabs.SelectedIndex = i;
                Pump(600);
                // Тяжёлые вкладки (каталог, обслуживание) раскладываются дольше паузы —
                // без ожидания снимок уходил с недособранной сеткой.
                WaitForStableLayout(form);

                var name = $"{scaleTag}-{tag}-tab{Slug(i)}.png";
                var path = Path.Combine(outDir, name);
                if (Capture(form, path)) { shots.Add(name); }

                foreach (var f in Inspect(tabs.TabPages[i], $"{tag} · вкладка {i + 1}"))
                {
                    findings.Add(f);
                }
            }

            // Содержимое за краем окна — на КАЖДОЙ геометрии (см. ниже про 2026-12-12).
            if (!ScaledFonts)
            {
                var overflow = FindAll<Control>(form)
                    .Where(c => c.Visible && DepthFromForm(c) is 1 or 2 or 3 && c is not TabControl)
                    .Select(c => (Control: c, Box: form.RectangleToClient(c.RectangleToScreen(c.ClientRectangle))))
                    .Where(x => x.Box.Right > form.ClientSize.Width + 3 || x.Box.Bottom > form.ClientSize.Height + 3)
                    .OrderByDescending(x => x.Box.Right)
                    .FirstOrDefault();
                if (overflow.Control is not null)
                {
                    findings.Add(new Finding(
                        "вылез за окно",
                        $"{tag} · окно {form.ClientSize.Width}×{form.ClientSize.Height}",
                        $"{Describe(overflow.Control)} — правый/нижний край {overflow.Box.Right}×{overflow.Box.Bottom}"));
                }
            }

            // Шапка, сайдбар, журнал и подсказка живут вне вкладок. Меряем их ЗДЕСЬ, пока
            // окно устоялось после apply(), а не отдельным проходом в конце: там замер шёл
            // сразу после сворачивания из «максимума», ловил контролы с прежними размерами
            // (Panel 1136 px в родителе 785) и выдавал шесть выдуманных расхождений —
            // причём только на крупных шрифтах, где пересчёт дольше.
            if (tag == "1400x900")
            {
                foreach (var c in form.Controls.Cast<Control>())
                {
                    foreach (var f in Inspect(c, "постоянные элементы"))
                    {
                        findings.Add(f);
                    }
                }

                // Сколько места интерфейсу НУЖНО против того, сколько дали. При крупном
                // системном шрифте это главный вопрос: влезает ли окно на рабочий монитор.
                // На обычном шрифте любое превышение — уже баг: 2026-12-12 баннерная полоса
                // с AutoSize запомнила ширину развёрнутого окна, и на минимальном окне шапка,
                // журнал и подвал уехали за правый край. Постоянные элементы проверялись
                // только на 1400×900, поэтому тест этого не видел.
                if (ScaledFonts)
                {
                    // Считаем по контролам ПЕРВЫХ УРОВНЕЙ, а не по прямым детям формы:
                    // корневой контейнер растянут по окну (Dock.Fill), его размер всегда
                    // равен окну, и по нему нехватка места не видна — вылезают его дети.
                    var needed = Size.Empty;
                    foreach (var c in FindAll<Control>(form).Where(c => DepthFromForm(c) is 1 or 2))
                    {
                        var box = form.RectangleToClient(c.RectangleToScreen(c.ClientRectangle));
                        needed = new Size(Math.Max(needed.Width, box.Right), Math.Max(needed.Height, box.Bottom));
                    }

                    var have = form.ClientSize;
                    if (needed.Width > have.Width + 3 || needed.Height > have.Height + 3)
                    {
                        findings.Add(new Finding(
                            "не влезает при крупном шрифте",
                            $"{scaleTag} · окно {have.Width}×{have.Height}",
                            $"содержимому нужно {needed.Width}×{needed.Height} — "
                            + "на таком системном шрифте окно придётся разворачивать."));
                    }
                }
            }
        }

        // Шапка, сайдбар, журнал и подсказка живут вне вкладок — их проверяем отдельно,
        // иначе расхождения в них не попали бы в отчёт вовсе.
        // Постоянные элементы уже проверены внутри цикла геометрий, на устоявшемся окне.
        form.WindowState = FormWindowState.Normal;
        form.Size = new Size(1400, 900);
        Pump(500);

        var buttons = FindAll<Button>(form).ToList();

        // --click «Текст кнопки» [--wait 30]: нажать конкретную кнопку и снять результат.
        // Нужно, чтобы проверять не только раскладку, но и что действие реально заполняет
        // интерфейс (например «Проверить все» — колонки «Проверен» и «Состояние»).
        var clickIndex = Array.FindIndex(args, a => a.Equals("--click", StringComparison.OrdinalIgnoreCase));
        if (clickIndex >= 0 && clickIndex + 1 < args.Length)
        {
            var wanted = args[clickIndex + 1];
            var waitIndex = Array.FindIndex(args, a => a.Equals("--wait", StringComparison.OrdinalIgnoreCase));
            var waitMs = waitIndex >= 0 && waitIndex + 1 < args.Length && int.TryParse(args[waitIndex + 1], out var sec)
                ? sec * 1000
                : 20000;

            var target = buttons.FirstOrDefault(b => b.Text.Contains(wanted, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                Console.Error.WriteLine($"UI-selftest: кнопка «{wanted}» не найдена.");
            }
            else
            {
                Console.WriteLine($"UI-selftest: жму «{target.Text}» и жду {waitMs / 1000} с…");
                target.PerformClick();
                Pump(waitMs);
                var shot = Path.Combine(outDir, $"{scaleTag}-click.png");
                if (Capture(form, shot)) { shots.Add(Path.GetFileName(shot)); }
            }
        }

        findings.AddRange(CheckButtons(buttons));
        findings.AddRange(ClickSafeButtons(buttons));
        findings.AddRange(CheckPalette(form, Path.Combine(outDir, $"{scaleTag}-1400x900-tab{Slug(0)}.png")));

        // Тексты сообщений сверяем с живым окном — но только когда рядом есть исходники
        // (--sources). На клубной машине их нет, и проверка молча пропускается.
        var sourcesIndex = Array.FindIndex(args, a => a.Equals("--sources", StringComparison.OrdinalIgnoreCase));
        if (sourcesIndex >= 0 && sourcesIndex + 1 < args.Length)
        {
            foreach (var (kind, where, detail) in UiSelfTestMessages.Check(args[sourcesIndex + 1], form))
            {
                findings.Add(new Finding(kind, where, detail));
            }
        }

        report.AppendLine($"# UI-selftest · шрифт {scaleTag}");
        report.AppendLine();
        report.AppendLine($"Окно: {form.Width}×{form.Height}, минимум {form.MinimumSize.Width}×{form.MinimumSize.Height}.");
        report.AppendLine($"Кнопок в окне: {buttons.Count}. Снимков: {shots.Count}.");
        report.AppendLine();

        if (findings.Count == 0)
        {
            report.AppendLine("Расхождений не найдено.");
        }
        else
        {
            report.AppendLine("| Тип | Где | Что именно |");
            report.AppendLine("|---|---|---|");
            foreach (var f in findings.OrderBy(f => f.Kind, StringComparer.Ordinal))
            {
                report.AppendLine($"| {f.Kind} | {f.Where} | {Escape(f.Detail)} |");
            }
        }

        report.AppendLine();
        report.AppendLine("## Снимки");
        foreach (var s in shots)
        {
            report.AppendLine($"- `{s}`");
        }

        var reportPath = Path.Combine(outDir, $"selftest-{scaleTag}.md");
        File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));

        Console.WriteLine($"UI-selftest: снимков {shots.Count}, расхождений {findings.Count}.");
        foreach (var f in findings)
        {
            Console.WriteLine($"  [{f.Kind}] {f.Where}: {f.Detail}");
        }
        Console.WriteLine($"Отчёт: {reportPath}");

        form.Dispose();
        return findings.Count == 0 ? 0 : 1;
    }

    // Обход дерева: ищем текст, который не помещается в свой контрол, и контролы,
    // вылезшие за клиентскую область родителя.
    private static IEnumerable<Finding> Inspect(Control root, string where)
    {
        foreach (var c in Walk(root))
        {
            if (!c.Visible || c.Width <= 0 || c.Height <= 0)
            {
                continue;
            }

            var clipped = MeasureClip(c);
            if (clipped is not null)
            {
                yield return new Finding("обрезан текст", where, clipped);
            }

            // TabControl намеренно растянут за пределы хоста: так прячется его светлая
            // системная рамка (см. BuildTabHost). Это приём, а не расхождение.
            if (c is TabControl)
            {
                continue;
            }

            // Корневые контейнеры окна при увеличенном шрифте «вылезают» все разом: форма
            // отмасштабирована под шрифт, а размер окна остался. Это ОДИН факт («интерфейсу
            // нужно больше места, чем есть»), и он отдельной находкой ниже — а шесть
            // одинаковых строк про шапку, сайдбар и журнал только прячут настоящие.
            if (ScaledFonts && DepthFromForm(c) <= 2)
            {
                continue;
            }

            if (c.Parent is { } p && !(p is ScrollableControl { AutoScroll: true }))
            {
                // DisplayRectangle, а не ClientRectangle: она учитывает Padding родителя.
                // По ClientRectangle любая таблица с Padding(2) давала ложные срабатывания на
                // ровно уложенных ячейках. Допуск 3px — на округления раскладки при масштабе.
                var box = p.DisplayRectangle;

                // Родитель с нулевой стороной — это НЕ «ребёнок вылез», а замер, попавший в
                // момент пересчёта раскладки: в такой прогон отчёт разом выдавал полсотни
                // расхождений вида «Label 200×42 не влезает в 144×0», а следующий прогон на
                // том же коде — ноль. Реальное переполнение всегда меряется против родителя
                // с размерами; нулевого пропускаем, иначе тест врёт через раз.
                if (box.Width <= 0 || box.Height <= 0)
                {
                    continue;
                }

                if (c.Right > box.Right + 3 || c.Bottom > box.Bottom + 3 || c.Left < box.Left - 3)
                {
                    yield return new Finding("вылез за родителя", where,
                        $"{Describe(c)} — {c.Bounds} не влезает в {box} ({p.GetType().Name})");
                }
            }
        }
    }

    // null — текст помещается; иначе описание, насколько не хватает.
    private static string? MeasureClip(Control c)
    {
        var text = c.Text;
        var isPlaceholder = false;
        if (c is TextBox { TextLength: 0 } box && !string.IsNullOrEmpty(box.PlaceholderText))
        {
            text = box.PlaceholderText;
            isPlaceholder = true;
        }

        if (string.IsNullOrWhiteSpace(text) || c is RichTextBox || c is ListBox || c is ListView || c is CheckedListBox)
        {
            return null;
        }

        if (c is Label { AutoSize: true } || c is GroupBox)
        {
            return null; // GroupBox: заголовок рисуется поверх рамки и не режется
        }

        var avail = c.Width - c.Padding.Horizontal - (isPlaceholder ? 8 : 6);
        if (avail <= 0)
        {
            return null;
        }

        var multiline = c is Label { AutoEllipsis: false } and not LinkLabel
            || c is Button { } b && IsMultilineButton(b);

        if (multiline)
        {
            var need = TextRenderer.MeasureText(text, c.Font, new Size(avail, int.MaxValue), TextFormatFlags.WordBreak);
            var space = c.Height - c.Padding.Vertical;
            return need.Height > space + 1
                ? $"{Describe(c)} — нужно {need.Height}px по высоте, есть {space}px: «{Shorten(text)}»"
                : null;
        }

        var flat = TextRenderer.MeasureText(text, c.Font);
        return flat.Width > avail
            ? $"{Describe(c)} — нужно {flat.Width}px по ширине, есть {avail}px: «{Shorten(text)}»"
            : null;
    }

    private static bool IsMultilineButton(Button b)
    {
        // RoundedButton.Multiline — своё свойство: у обычной Button его нет.
        var prop = b.GetType().GetProperty("Multiline");
        return prop?.PropertyType == typeof(bool) && prop.GetValue(b) is true;
    }

    // Кнопка без обработчика — мёртвая: жмёшь и ничего. Кнопка без подсказки —
    // непонятная: оператор в клубе не догадается, что она делает.
    private static IEnumerable<Finding> CheckButtons(IEnumerable<Button> buttons)
    {
        var clickKey = typeof(Control).GetField("EventClick",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.GetValue(null);
        var eventsProp = typeof(Component).GetProperty("Events",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        foreach (var b in buttons)
        {
            if (!b.Visible || clickKey is null)
            {
                continue;
            }

            var list = eventsProp?.GetValue(b) as EventHandlerList;
            if (list?[clickKey] is null)
            {
                yield return new Finding("кнопка молчит", "все вкладки", $"«{Shorten(b.Text)}» — нет обработчика Click");
            }
        }
    }

    private static IEnumerable<Finding> ClickSafeButtons(IEnumerable<Button> buttons)
    {
        foreach (var b in buttons.Where(b => b.Visible && SafeToClick.Contains(b.Text)))
        {
            string? error = null;
            try
            {
                b.PerformClick();
                Pump(250);
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
            }

            if (error is not null)
            {
                yield return new Finding("кнопка падает", "клик вживую", $"«{Shorten(b.Text)}» — {error}");
            }
        }
    }

    // Палитра: сверяем ФАКТИЧЕСКИЕ пиксели снимка с эталоном макета v3. Точки берём не
    // «на глаз по координатам», а по позиции реальных контролов — иначе при смене раскладки
    // проверка молча меряла бы не тот пиксель и всегда говорила «совпадает».
    private static IEnumerable<Finding> CheckPalette(Form form, string shotPath)
    {
        if (!File.Exists(shotPath))
        {
            yield break;
        }

        using var bmp = new Bitmap(shotPath);

        foreach (var (name, want, control) in PaletteProbes(form))
        {
            if (control is null)
            {
                yield return new Finding("палитра", "снимок", $"{name}: контрол не найден, проверить нечего");
                continue;
            }

            // Снимок сделан PrintWindow со всего окна, его левый верхний угол = form.Location.
            var screen = control.PointToScreen(new Point(control.Width / 2, Math.Min(6, control.Height / 2)));
            var x = screen.X - form.Left;
            var y = screen.Y - form.Top;
            if (x < 0 || y < 0 || x >= bmp.Width || y >= bmp.Height)
            {
                continue;
            }

            var px = bmp.GetPixel(x, y);
            var hex = $"{px.R:X2}{px.G:X2}{px.B:X2}";
            if (!hex.Equals(want, StringComparison.OrdinalIgnoreCase))
            {
                yield return new Finding("палитра", "снимок", $"{name}: #{hex}, эталон #{want}");
            }
        }
    }

    private static IEnumerable<(string Name, string Want, Control? Control)> PaletteProbes(Form form)
    {
        yield return ("фон журнала", "0E0F11", FindAll<RichTextBox>(form).FirstOrDefault()?.Parent);
    }

    private static bool Capture(Form form, string path)
    {
        try
        {
            using var bmp = new Bitmap(form.Width, form.Height);
            using (var g = Graphics.FromImage(bmp))
            {
                var dc = g.GetHdc();
                PrintWindow(form.Handle, dc, PwRenderFullContent);
                g.ReleaseHdc(dc);
            }

            bmp.Save(path, ImageFormat.Png);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"UI-selftest: снимок не сделан ({path}): {ex.Message}");
            return false;
        }
    }

    private static void ScaleFonts(Control root, float scale)
    {
        // Сначала СНИМАЕМ все шрифты, потом присваиваем. Если менять шрифт по ходу обхода,
        // дети, наследующие шрифт родителя, получают уже увеличенный размер и умножаются
        // второй раз — в глубину дерева это давало шрифт в сотни пунктов и выдуманные
        // «расхождения» на 7931px (поймано на прогоне font150).
        var snapshot = Walk(root).Prepend(root).Select(c => (Control: c, Font: c.Font)).ToList();
        foreach (var (control, font) in snapshot)
        {
            try
            {
                control.Font = new Font(font.FontFamily, font.Size * scale, font.Style);
            }
            catch
            {
                // шрифт может быть недоступен в нужном размере — не повод валить тест
            }
        }
    }

    private static IEnumerable<Control> Walk(Control root)
    {
        foreach (Control c in root.Controls)
        {
            yield return c;
            foreach (var inner in Walk(c))
            {
                yield return inner;
            }
        }
    }

    private static IEnumerable<T> FindAll<T>(Control root) where T : Control
        => Walk(root).OfType<T>();

    private static string Describe(Control c)
    {
        var kind = c.GetType().Name;
        return string.IsNullOrWhiteSpace(c.Name) ? kind : $"{kind} {c.Name}";
    }

    private static string Shorten(string text)
    {
        text = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return text.Length <= 60 ? text : text[..57] + "…";
    }

    private static string Escape(string text) => text.Replace("|", "\\|");

    // Прокачка очереди сообщений: без неё WinForms не успевает разложить контролы,
    // и замеры пришлись бы на недостроенное окно.
    private static void Pump(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
    }
}
