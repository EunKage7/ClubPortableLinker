namespace ClubPortableLinker.Wpf;

using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Threading;

// Данные библиотеки. Вся работа с диском — в фоне, в UI только присваивания.
// Никакой записи: скан, чтение манифестов, размеры и PackageVerifier — read-only.
public sealed class Library
{
    private readonly Dispatcher _ui;
    private CancellationTokenSource? _sizeScan;

    public Library(Dispatcher ui) => _ui = ui;

    private string _lastRoots = "";

    public LinkerSettings Settings { get; } = LinkerSettings.Shared;
    public ObservableCollection<PackageItem> Items { get; } = [];

    public event Action? Changed;
    public event Action<string>? Log;

    public async Task ScanAsync()
    {
        Settings.ReloadHandEdited(); // проверки из командной строки и фонового обхода
        var roots = PackageCatalog.OperatorRoots(Settings);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (found, truncated) = await Task.Run(() => PackageCatalog.FindDetailed(roots));
        var where = string.Join(", ", roots);
        // Скан идёт после каждой операции: в журнал — только когда в нём есть новость.
        var news = where != _lastRoots || found.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Items.Count || truncated;
        _lastRoots = where;
        if (news) Log?.Invoke($"Скан {roots.Count} папок занял {watch.Elapsed.TotalSeconds:0.0} с: {where}");
        Items.Clear();
        foreach (var path in found.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => Path.GetFileName(p.TrimEnd('\\')), StringComparer.CurrentCultureIgnoreCase))
        {
            var item = new PackageItem(path);
            ApplyMark(item);
            Items.Add(item);
        }

        if (news) Log?.Invoke($"Найдено пакетов: {Items.Count}" + (truncated ? " (скан оборван по лимиту папок, показаны не все)" : ""));
        Changed?.Invoke();
        _ = Task.Run(() => LoadManifests(Items.ToList()));
        StartSizeScan(Items.ToList());
    }

    // Вернулись в окно или открыли карточку: пакет могли проверить, подключить или вернуть на C:
    // командой, пока окно стояло открытым. Отметка новее показанной — прежний отчёт уже неправда.
    public void RefreshMarks()
    {
        Settings.ReloadHandEdited();
        var changed = false;
        foreach (var item in Items)
        {
            if (item.Status == TileStatus.Busy
                || !Settings.CatalogMarks.TryGetValue(LinkerSettings.MarkKey(item.Path), out var mark)
                || mark.CheckedUtc == item.MarkUtc) continue;
            item.LastReport = null;
            ApplyMark(item);
            changed = true;
        }

        if (changed) Changed?.Invoke();
    }

    // Последняя проверка из настроек — чтобы статус был сразу.
    private void ApplyMark(PackageItem item)
    {
        var key = LinkerSettings.MarkKey(item.Path);
        if (!Settings.CatalogMarks.TryGetValue(key, out var mark))
        {
            item.Status = TileStatus.Check;
            item.Explain = "Пакет ещё не проверяли на этом ПК. Нажми «Проверить пакет».";
            return;
        }

        item.MarkUtc = mark.CheckedUtc;
        item.NotReady = null;
        item.CheckedText = DescribeChecked(mark.CheckedUtc);
        if (mark.Errors > 0 || mark.State.StartsWith("проблем", StringComparison.OrdinalIgnoreCase))
        {
            item.Status = TileStatus.Broken;
            item.Explain = $"При последней проверке нашлось проблем: {mark.Errors}. Открой пакет и проверь заново, чтобы увидеть, что именно.";
        }
        else if (NotReady(mark.State) is { } why)
        {
            (item.NotReady, item.Explain) = why;
            item.Status = TileStatus.Check;
        }
        else if (mark.State.Contains("не применён", StringComparison.OrdinalIgnoreCase))
        {
            // Отметка прежней версии: она не различала целый пакет без ссылок и пустой.
            item.Status = TileStatus.Check;
            item.Explain = "На этом ПК пакет не подключён. Нажми «Проверить пакет», чтобы узнать, что с ним.";
        }
        else
        {
            item.Status = TileStatus.Ok;
            item.Explain = "Ссылки на месте, реестр совпадает. " + DescribeDrill(item.Path);
        }
    }

    // Проверен, но не готов: подпись на плитке и что делать. null — готов, сломан или не проверяли.
    internal static (string Label, string Explain)? NotReady(string stateText) => stateText switch
    {
        "не подключён" => ("Не подключён", "Пакет цел, но к этому ПК не подключён: ссылок на C: не хватает. Запусти его Run.bat, и он подключится сам."),
        "возвращён на C:" => ("Возвращён на C:", "Данные вернули на C:, программа работает оттуда. Папку пакета можно удалить. Нужен снова — открой пакет и нажми «Применить всё»."),
        "пустой" => ("Пустой", "В пакете нет данных программы: сборка не закончена. Поставь программу и собери пакет заново: «Создать пакет» → «Уже установлено»."),
        "старая заготовка" => ("Заготовка", "Рабочий пакет этой программы лежит в другой папке, а этот пустой. Подключать его не нужно, можно убрать: «Обслуживание» → «Убрать заготовку»."),
        _ => null
    };

    // Перечитать манифест одного пакета после операции из карточки (захват игр, правила,
    // применение): счётчики ссылок, reg и игр на плитке должны совпадать с пакетом.
    public Task ReloadAsync(PackageItem item) => Task.Run(() => LoadManifests([item]));

    private void LoadManifests(List<PackageItem> items)
    {
        foreach (var item in items)
        {
            try
            {
                var config = ConfigStore.Load(item.Path);
                var profile = config.Profiles?.FirstOrDefault();
                var links = profile?.AllLinks().Count() ?? 0;
                var reg = profile?.AllRegistryFiles().Count() ?? 0;
                var games = profile?.Games?.Count ?? 0;
                var light = links == 0 && reg == 0 && GameFileWriter.RecipesOfPackage(ConfigStore.ResolvePortableRoot(item.Path)).Count > 0;
                _ui.BeginInvoke(() =>
                {
                    item.LinkCount = links;
                    item.GameCount = games;
                    item.ModeLabel = light ? "Лёгкий пакет" : links == 0 && reg > 0 ? "Только реестр" : "Полный портабл";
                });
            }
            catch (Exception ex)
            {
                _ui.BeginInvoke(() =>
                {
                    item.ModeLabel = "описание не читается";
                    item.Explain = "Описание пакета не читается: " + ex.Message;
                });
            }
        }
    }

    // Размеры по одному и в фоне. Junction и симлинки НЕ обходим: внутри них данные другого
    // места (часто — соседнего пакета), их счёт дал бы двойной размер, а обход мог бы уйти
    // в петлю.
    private void StartSizeScan(List<PackageItem> items)
    {
        _sizeScan?.Cancel();
        var cts = new CancellationTokenSource();
        _sizeScan = cts;
        Task.Run(() =>
        {
            foreach (var item in items)
            {
                if (cts.IsCancellationRequested) return;
                var size = Measure(item.Path, cts.Token);
                _ui.BeginInvoke(() => { item.SizeBytes = size; Changed?.Invoke(); });
            }
        }, cts.Token);
    }

    internal static long Measure(string path, CancellationToken token)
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
                    try { total += new FileInfo(file).Length; } catch { /* файл исчез или занят */ }
                }

                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (new DirectoryInfo(sub).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    stack.Push(sub);
                }
            }
            catch
            {
                // нет доступа — не считаем эту папку
            }
        }

        return total;
    }

    // false — проверки не было (уже идёт другая) или она упала.
    public async Task<bool> VerifyAsync(PackageItem item)
    {
        if (item.Status == TileStatus.Busy) return false;
        item.Status = TileStatus.Busy;
        PackageVerificationReport report;
        try
        {
            report = await Task.Run(() => PackageVerifier.Verify(item.Path));
        }
        catch (Exception ex)
        {
            item.Status = TileStatus.Broken;
            item.Explain = "Проверка не прошла: " + ex.Message;
            Log?.Invoke($"✖ {item.Name}: {ex.Message}");
            Changed?.Invoke();
            return false;
        }

        item.LastReport = report;
        item.NotReady = null;
        Settings.Mark(item.Path, report);
        item.MarkUtc = Settings.CatalogMarks.GetValueOrDefault(LinkerSettings.MarkKey(item.Path))?.CheckedUtc ?? "";
        item.CheckedText = "только что";
        switch (report.State)
        {
            case PackageState.Broken:
                item.Status = TileStatus.Broken;
                item.Explain = report.Issues.FirstOrDefault(i => i.Severity.Equals("error", StringComparison.OrdinalIgnoreCase))?.Message
                    ?? $"Проблем: {report.ErrorCount}.";
                break;
            case PackageState.NotApplied:
                if (NotReady(report.StateText) is { } why) (item.NotReady, item.Explain) = why;
                item.Status = TileStatus.Check;
                break;
            default:
                item.Status = TileStatus.Ok;
                item.Explain = "Ссылки на месте, реестр совпадает. " + DescribeDrill(item.Path);
                break;
        }

        Log?.Invoke($"{(report.State == PackageState.Broken ? "✖" : report.IsEmpty || report.IsSuperseded ? "⚠" : "✔")} {item.Name}: {report.StateText}");
        Changed?.Invoke();
        return true;
    }

    // Проверка смотрит файлы, а запуск с нуля доказывает только репетиция.
    internal static string DescribeDrill(string package)
    {
        try
        {
            var last = PackageHistory.Read(package).LastOrDefault(e => e.Operation == HistoryOperations.DrillFinished && e.Note?.Contains("отменена") != true);
            if (last is null) return "Репетиции «чистый ПК» ещё не было.";
            var day = DateTimeOffset.TryParse(last.Timestamp, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when)
                ? when.ToLocalTime().ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture) : "";
            return last.Note == "репетиция пройдена" ? $"Репетиция пройдена {day}." : $"Последняя репетиция не пройдена ({day}).";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static string DescribeChecked(string utc)
    {
        if (!DateTime.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)) return "не проверялся";
        var local = when.ToLocalTime();
        var days = (DateTime.Now.Date - local.Date).Days;
        return days switch
        {
            0 => "сегодня, " + local.ToString("HH:mm"),
            1 => "вчера, " + local.ToString("HH:mm"),
            _ => $"{days} дн. назад"
        };
    }
}
