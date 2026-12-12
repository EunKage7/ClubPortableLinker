using System.Drawing.Imaging;

namespace ClubPortableLinker;

// Снимки экранов состояний для визуального теста (`--ui-selftest <папка> --states`).
//
// Зачем отдельный режим: эти экраны модальные и появляются только после реального прохода
// обслуживания с реальной находкой. Ловить их кликами по координатам — гадание: надо попасть
// в карточку, дождаться конца прохода, не задеть соседнюю кнопку. Здесь они открываются
// напрямую на подставных данных, снимаются и закрываются.
public partial class Form1
{
    internal IReadOnlyList<string> CaptureStateCards(string outDir, Action<int> pump)
    {
        Directory.CreateDirectory(outDir);
        var shots = new List<string>();

        // Каждый экран показывается модально, поэтому снимаем его из таймера изнутри его же
        // цикла сообщений: иначе ShowDialog не вернёт управление до закрытия.
        shots.Add(CaptureModal(outDir, "state-disk-offline.png", pump, () => ShowDiskOfflineCard(
        [
            new ServerMaintenance.DanglingLink(@"C:\Program Files\Epic Games", @"D:\Programs\Epic\ProgramFiles\Epic Games", false),
            new ServerMaintenance.DanglingLink(@"C:\Program Files (x86)\Battle.net", @"D:\Programs\BattleNet\ProgramFilesX86\Battle.net", false),
            new ServerMaintenance.DanglingLink(@"C:\Program Files (x86)\Ubisoft", @"D:\Programs\Ubisoft\ProgramFilesX86\Ubisoft", false),
            new ServerMaintenance.DanglingLink(@"C:\ProgramData\Electronic Arts", @"D:\Programs\EA\ProgramData\Electronic Arts", false)
        ])));

        shots.Add(CaptureModal(outDir, "state-package-audit.png", pump, () => ShowPackageAuditCard(
            "EA Desktop", @"D:\Programs\EA",
            [
                Foreign("link_foreign_program", "Ссылка ведёт на чужую программу: «Telegram Desktop».",
                    @"C:\Users\Оператор\AppData\Roaming\Telegram Desktop"),
                Foreign("link_foreign_program", "Ссылка ведёт на чужую программу: «Docker Desktop».",
                    @"C:\Users\Оператор\AppData\Roaming\Docker Desktop"),
                Foreign("registry_foreign_key",
                    "Ветка реестра чужой программы: HKEY_CURRENT_USER\\Software\\TelegramDesktop. Совпало только родовое слово.",
                    @"D:\Programs\EA\.portable\Registry\EA Desktop__HKCU_TelegramDesktop.reg"),
                Foreign("registry_foreign_key",
                    "Ветка реестра чужой программы: HKEY_LOCAL_MACHINE\\SOFTWARE\\Classes\\DesktopBackground. Совпало только родовое слово.",
                    @"D:\Programs\EA\.portable\Registry\EA Desktop__HKLM_DesktopBackground.reg")
            ])));

        // Прогоняем через НАСТОЯЩИЙ разбор ошибки, а не подставной текст: снимок должен
        // доказывать, что ветка «папки заняты» действительно называет держателей. Именно
        // она молчала на живом прогоне 2026-08-29 и показывала стек-трейс .NET.
        shots.Add(CaptureModal(outDir, "state-error.png", pump, () => ShowErrorCard(
            DescribeError(new PackageBusyException(
            [
                @"Everything (PID 19436) — C:\Program Files\Everything\Everything.exe",
                @"Steam (PID 8124) — C:\Program Files (x86)\Steam\steam.exe"
            ])),
            retry: () => { })));

        shots.Add(CaptureVerifyCard(outDir, pump));
        shots.Add(CaptureEmptyStates(outDir, pump));
        return shots.Where(s => s.Length > 0).ToList();
    }

    // Пустые состояния: каталог показываем с заведомо непопадающим фильтром (на рабочей
    // машине пакетов два десятка), а список игр пуст сам по себе до «Найти игры».
    private string CaptureEmptyStates(string outDir, Action<int> pump)
    {
        var path = Path.Combine(outDir, "state-empty.png");
        try
        {
            var tabs = FindTabControl(this);
            if (tabs is null || tabs.TabPages.Count < 4)
            {
                return string.Empty;
            }

            _catalogFilter.Text = "нет-такого-пакета";
            ApplyCatalogFilter();
            tabs.SelectedIndex = 3;
            pump(500);

            // DrawToBitmap перебирает дочерние контролы по индексу, а не по z-order: таблица
            // (индекс 1) рисуется ПОВЕРХ оверлея (индекс 0) и на снимке его не видно, хотя
            // на живом экране всё наоборот. Прячем таблицу на время снимка — оверлей и так
            // непрозрачный и занимает всю её область.
            var listWasVisible = _packageCatalog.Visible;
            _packageCatalog.Visible = false;
            pump(200);

            using (var bitmap = new Bitmap(Width, Height))
            {
                DrawToBitmap(bitmap, new Rectangle(0, 0, Width, Height));
                bitmap.Save(path, ImageFormat.Png);
            }

            _packageCatalog.Visible = listWasVisible;
            _catalogFilter.Text = string.Empty;
            ApplyCatalogFilter();
            return path;
        }
        catch
        {
            return string.Empty;
        }
    }

    // Карточка «Результат проверки» — не модальная, живёт на вкладке ②. Заполняем её
    // подставным итогом и снимаем вкладку: так видно вёрстку с реальными значениями,
    // не гоняя проверку настоящего пакета.
    private string CaptureVerifyCard(string outDir, Action<int> pump)
    {
        var path = Path.Combine(outDir, "state-check-result.png");
        try
        {
            var tabs = Controls.Find("tabs", searchAllChildren: true).FirstOrDefault() as TabControl
                       ?? FindTabControl(this);
            if (tabs is not null && tabs.TabPages.Count > 1)
            {
                tabs.SelectedIndex = 1;
                pump(400);
            }

            UpdateVerifyCard(new VerifySummary(
                LinksOk: 8, LinksTotal: 8, RegFiles: 3, BatchesOk: true,
                GamesNoReg: 0, GamesTotal: 1, Problems: 0,
                State: PackageState.Ok, SizeBytes: 1_503_238_553L,
                Details: "замечаний нет", When: new DateTime(2026, 8, 26, 5, 12, 0),
                ProfileName: "Ubisoft Connect"));
            pump(400);

            using var bitmap = new Bitmap(Width, Height);
            DrawToBitmap(bitmap, new Rectangle(0, 0, Width, Height));
            bitmap.Save(path, ImageFormat.Png);
            return path;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static TabControl? FindTabControl(Control root)
    {
        foreach (Control child in root.Controls)
        {
            if (child is TabControl found) { return found; }

            var nested = FindTabControl(child);
            if (nested is not null) { return nested; }
        }

        return null;
    }

    private static PackageFinding Foreign(string code, string message, string path) =>
        new("EA Desktop", @"D:\Programs\EA", new PackageVerificationIssue("error", code, message, path));

    private string CaptureModal(string outDir, string fileName, Action<int> pump, Action show)
    {
        var path = Path.Combine(outDir, fileName);
        var saved = string.Empty;

        // Таймер срабатывает уже внутри модального цикла показанного окна: снимаем верхнее
        // окно приложения и закрываем его, чтобы ShowDialog вернул управление.
        var timer = new System.Windows.Forms.Timer { Interval = 900 };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var modal = Application.OpenForms.Cast<Form>().LastOrDefault(f => f.Modal);
            if (modal is not null)
            {
                try
                {
                    using var bitmap = new Bitmap(modal.Width, modal.Height);
                    modal.DrawToBitmap(bitmap, new Rectangle(0, 0, modal.Width, modal.Height));
                    bitmap.Save(path, ImageFormat.Png);
                    saved = path;
                }
                catch
                {
                    // снимок не удался — вернём пустую строку, тест это заметит
                }

                modal.Close();
            }
        };

        timer.Start();
        show();
        timer.Dispose();
        pump(200);
        return saved;
    }
}
