using System.Text.Json;

namespace ClubPortableLinker;

public sealed class LinkerSettings
{
    // Папки, в которых каталог ищет пакеты (.portable\manifest.json). Задаются админом
    // («Добавить папку») и пополняются сами при сборке/открытии пакета. У каждого
    // сервера своя раскладка — поэтому список настраиваемый, а не зашит в код.
    public List<string> CatalogRoots { get; set; } = [];

    // Отметки каталога: когда пакет последний раз проверяли и с каким итогом. В самом
    // пакете этого нет (PackageVerifier читает, но не пишет), а без даты и состояния
    // колонки таблицы каталога после перезапуска были бы всегда пустыми.
    public Dictionary<string, CatalogMark> CatalogMarks
    {
        get => _marks;
        // Словарь из файла приходит чувствительным к регистру: «d:\» и «D:\» стали бы разными пакетами.
        set
        {
            _marks = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, mark) in value ?? []) _marks[key] = mark;
        }
    }

    // Файл есть, но не прочитался: сохранять поверх него из фонового обхода нельзя.
    private bool _unread;

    private Dictionary<string, CatalogMark> _marks = new(StringComparer.OrdinalIgnoreCase);

    // Геометрия окна между запусками (0 = не сохранена, открыть по центру).
    public int WindowX { get; set; }
    public int WindowY { get; set; }
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    // Отчёт смены в Telegram (кнопка «Отчёт смены», флаг --report). Пусто — только файл в Logs\.
    // Файл настроек лежит рядом с exe на сервере клуба и в репозиторий не попадает.
    public string ReportTelegramToken { get; set; } = "";
    public string ReportTelegramChatId { get; set; } = "";

    // Стоят ли лаунчеры в образе C: клуба (yes|no|unknown). От этого зависит вердикт режима:
    // в образе — режим рецепта (none/reg), не в образе — полный портабл. Окно спрашивает один раз,
    // CLI берёт --in-image, без ответа собирается полный с предупреждением.
    public string LaunchersInImage { get; set; } = "unknown";

    // «Обслуживание» → «Чинить самому»: проверка сама правит пакеты: новые и удалённые игры,
    // обновления лаунчеров, Run.bat, права; забирает реестр игр,
    // поставленных после сборки (выключено — как --serve --no-capture).
    public bool MaintenanceCaptureGames { get; set; } = true;

    // «Обслуживание» → «Закрывать пакеты от записи». null — человека ещё не спросили: слежение
    // права не трогает, а просит решить. Да/нет запоминается для всех пакетов.
    public bool? MaintenanceHarden { get; set; }

    // Эффекты окна (звёзды, кометы, солнце, плавные появления). Переключаются в визитке
    // ZAKAT. По умолчанию включены — системную «анимацию Windows» не слушаем: на серверных
    // образах она выключена, и эффекты пропадали без объяснений.
    public bool Effects { get; set; } = true;

    internal static string SettingsPath =>
        System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
            "linker.settings.json");

    private static readonly Lazy<LinkerSettings> SharedInstance = new(Load);

    // Один экземпляр на всё окно. Раньше каждый раздел держал свою копию, и Save() одного
    // затирал поля другого: ответ «лаунчеры в образе» стирал отметки проверок и «Эффекты».
    // Интерфейс читает и пишет только через Shared; Load — для CLI и движка (разовое чтение).
    public static LinkerSettings Shared => SharedInstance.Value;

    public static LinkerSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                return JsonSerializer.Deserialize<LinkerSettings>(File.ReadAllText(SettingsPath)) ?? new LinkerSettings();
            }
        }
        catch
        {
            // Битый файл (опечатка при правке руками) не мешает запуску, но следующий Save()
            // перезапишет его умолчаниями — оставляем копию, чтобы было что вернуть.
            try { File.Copy(SettingsPath, SettingsPath + ".bad", overwrite: true); } catch { }
            return new LinkerSettings { _unread = true };
        }

        return new LinkerSettings();
    }

    // Папка, где лежит пакет, попадает в поиск раздела «Пакеты»: оператор мог собрать его не в
    // <диск>:\Programs. Пакет прямо в корне диска запоминается сам, иначе скан обходил бы весь диск.
    // true — список изменился.
    public bool RememberPackage(string packageRoot)
    {
        try
        {
            var package = Path.GetFullPath(packageRoot).TrimEnd('\\');
            var parent = Path.GetDirectoryName(package);
            var root = string.IsNullOrWhiteSpace(parent) || Path.GetPathRoot(package) == parent ? package : parent;
            if (PackageCatalog.OperatorRoots(this).Contains(root, StringComparer.OrdinalIgnoreCase)) return false;
            CatalogRoots.Add(root);
            Save();
            return true;
        }
        catch
        {
            return false; // поиск — удобство, сборке и открытию пакета не мешает
        }
    }

    // Отметка «проверен» одна на все дороги: окно, --verify-package, репетиция, ежечасный обход.
    // Раньше её ставило только окно, и карточка писала «111 дн. назад» о пакете, который сегодня
    // проверяли командой.
    public void Mark(string packageRoot, PackageVerificationReport report)
    {
        CatalogMarks[MarkKey(packageRoot)] = new CatalogMark
        {
            CheckedUtc = DateTime.UtcNow.ToString("O"),
            State = report.StateText,
            Errors = report.ErrorCount
        };
        Save();
    }

    // Для команд и фонового обхода. Пакет, которого нет в библиотеке (временный, на флешке), в
    // настройки не пишем. Отметка — удобство: сама проверка из-за неё не падает.
    public static void MarkChecked(string packageRoot, PackageVerificationReport report)
    {
        try
        {
            var key = MarkKey(packageRoot);
            var settings = Load();
            if (settings._unread) return;
            var known = settings.CatalogMarks.Keys.Contains(key, StringComparer.OrdinalIgnoreCase)
                || PackageCatalog.OperatorRoots(settings).Any(root => key.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
            if (known) settings.Mark(key, report);
        }
        catch
        {
            // настройки недоступны — остаёмся без отметки
        }
    }

    public static string MarkKey(string packageRoot) => Path.GetFullPath(packageRoot).TrimEnd('\\');

    // Чужие отметки свежее моих — мои устарели: пакет проверили из другого процесса.
    public void MergeMarks(IReadOnlyDictionary<string, CatalogMark> disk)
    {
        foreach (var (key, mark) in disk)
        {
            var mine = CatalogMarks.Keys.FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (mine is null || When(mark) > When(CatalogMarks[mine])) CatalogMarks[mine ?? key] = mark;
        }

        static DateTime When(CatalogMark mark) => DateTime.TryParse(mark.CheckedUtc, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var when) ? when : DateTime.MinValue;
    }

    // Причина последнего неудачного сохранения (или null). UI показывает её оператору:
    // раньше ошибка глоталась молча, а интерфейс всё равно писал «Папка поиска добавлена» —
    // при запуске с read-only/откатываемого образа или из Program Files настройки и геометрия
    // окна терялись после перезапуска, и понять почему было невозможно.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LastSaveError { get; private set; }

    // Бота для отчёта вписывают в файл руками, часто при открытом окне. Интерфейс эти поля не
    // меняет, поэтому прав всегда файл: иначе закрытие окна затирало бы свежий токен пустым.
    public void ReloadHandEdited()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            if (JsonSerializer.Deserialize<LinkerSettings>(File.ReadAllText(SettingsPath)) is not { } disk) return;
            ReportTelegramToken = disk.ReportTelegramToken;
            ReportTelegramChatId = disk.ReportTelegramChatId;
            MergeMarks(disk.CatalogMarks);
        }
        catch (JsonException)
        {
            // Опечатка при правке руками: следующий Save() запишет поверх, поэтому оставляем копию.
            try { File.Copy(SettingsPath, SettingsPath + ".bad", overwrite: true); } catch { }
        }
        catch
        {
            // файл занят — остаёмся при своём
        }
    }

    public void Save()
    {
        ReloadHandEdited();
        try
        {
            // Через временный файл: обрыв записи не должен оставить обрезанный json — тогда при
            // следующем запуске пропали бы все папки поиска и отметки.
            var temp = SettingsPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, SettingsPath, overwrite: true);
            LastSaveError = null;
        }
        catch (Exception ex)
        {
            LastSaveError = $"{ex.Message} (файл: {SettingsPath})";
        }
    }
}

// Итог последней проверки пакета: дата + короткое состояние для колонки таблицы.
public sealed class CatalogMark
{
    public string CheckedUtc { get; set; } = "";
    public string State { get; set; } = "";
    public int Errors { get; set; }
}
