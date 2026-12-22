using System.Text;

namespace ClubPortableLinker;

public enum ShiftLevel { Ok, Attention, Stop }

/// <summary>Итог проверки сервера: что показать на карточке и что отправить админу.</summary>
public sealed record ShiftVerdict(ShiftLevel Level, string Title);

/// <summary>Сырые итоги обслуживания — то, из чего собирается вердикт и отчёт.</summary>
public sealed record ShiftInput(
    IReadOnlyList<PackageServiceResult> Packages,
    IReadOnlyList<ServerMaintenance.DanglingLink> Dangling,
    int Conflicts,
    int Foreign,
    int Versioned,
    int Stale = 0);

// Отчёт смены (2026-12-13).
//
// «Проверить сервер» уже знает всё, что нужно админу утром, но чтобы это увидеть, надо было
// подойти к серверу и открыть программу. Теперь каждая проверка оставляет короткий отчёт в
// Logs\ рядом с exe, а если в linker.settings.json задан Telegram-бот — отчёт уходит в чат
// одной кнопкой (GUI) или флагом --report (ночная задача планировщика).
//
// Вердикт живёт здесь, а не в форме: раньше GUI и --serve решали «можно ли пускать клиентов»
// каждый по-своему, и ночной отчёт мог разойтись с тем, что видит оператор на экране.
public static class ShiftReport
{
    public static ShiftVerdict Decide(ShiftInput input)
    {
        var offline = input.Dangling.Count(d => !d.DriveReady);
        var broken = input.Packages.Count(p => p.State == PackageState.Broken);
        if (offline > 0)
        {
            return new ShiftVerdict(ShiftLevel.Stop, "Игровой диск не подключён");
        }

        if (broken > 0 || input.Conflicts > 0)
        {
            return new ShiftVerdict(ShiftLevel.Stop, "Клиентов пускать нельзя");
        }

        if (input.Packages.Any(p => p.WatchNotes.Any(n => n.Kind == WatchKind.NeedsYou))
            || input.Dangling.Count > 0 || input.Foreign > 0 || input.Versioned > 0 || input.Stale > 0)
        {
            return new ShiftVerdict(ShiftLevel.Attention, "Работает, но есть что починить");
        }

        return new ShiftVerdict(ShiftLevel.Ok, "Всё в порядке — клиентов можно пускать");
    }

    public static string BuildText(ShiftInput input, DateTime now, string machine)
    {
        var verdict = Decide(input);
        var mark = verdict.Level switch
        {
            ShiftLevel.Ok => "🟢",
            ShiftLevel.Attention => "🟡",
            _ => "🔴"
        };

        var sb = new StringBuilder();
        sb.AppendLine($"{mark} {verdict.Title}");
        sb.AppendLine($"{machine} · {now:dd.MM.yyyy HH:mm}");
        sb.AppendLine();

        var ok = input.Packages.Count(p => p.State == PackageState.Ok);
        var notApplied = input.Packages.Where(p => p.State == PackageState.NotApplied).ToList();
        var broken = input.Packages.Where(p => p.State == PackageState.Broken).ToList();
        sb.AppendLine($"Пакетов: {input.Packages.Count} · исправных: {ok} · не применено: {notApplied.Count} · с проблемами: {broken.Count}");

        if (input.Dangling.Count > 0)
        {
            sb.AppendLine($"Висячих ссылок: {input.Dangling.Count}");
        }

        if (input.Conflicts > 0)
        {
            sb.AppendLine($"Конфликтов путей: {input.Conflicts}");
        }

        if (input.Foreign > 0)
        {
            sb.AppendLine($"Чужих записей в пакетах: {input.Foreign}");
        }

        if (input.Versioned > 0)
        {
            sb.AppendLine($"Протухнут пути запуска: {input.Versioned}");
        }

        if (input.Stale > 0)
        {
            sb.AppendLine($"Устарело в пакетах: {input.Stale} (лаунчер обновился, удалённые игры, не та буква диска)");
        }

        foreach (var (title, kind) in new[] { ("Поправил сам", WatchKind.Fixed), ("Нужен ты", WatchKind.NeedsYou) })
        {
            // Сломанные пакеты ниже отдельным списком с причинами — здесь их не повторяем.
            var lines = WatchSummary.Lines(input.Packages.Where(p => kind == WatchKind.Fixed || p.State != PackageState.Broken), kind);
            if (lines.Count == 0) continue;
            sb.AppendLine();
            sb.AppendLine(title + ":");
            foreach (var line in lines.Take(10)) sb.AppendLine("• " + Shorten(line, 240));
            if (lines.Count > 10) sb.AppendLine($"  и ещё {lines.Count - 10}");
        }

        foreach (var item in broken)
        {
            sb.AppendLine();
            sb.AppendLine($"✖ {item.ProfileName}");
            foreach (var problem in item.Problems.Take(2))
            {
                sb.AppendLine("  " + Shorten(problem, 160));
            }
        }

        foreach (var link in input.Dangling.Take(5))
        {
            sb.AppendLine($"⚠ {link.Link} → {link.Target}{(link.DriveReady ? "" : " (диск не подключён)")}");
        }

        if (notApplied.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Не применены здесь: " + string.Join(", ", notApplied.Select(p => p.ProfileName)));
        }

        var needs = input.Packages.SelectMany(p => p.ImageNeeds).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (needs.Count > 0)
        {
            sb.AppendLine("Нужно в образе: " + string.Join(", ", needs));
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>Сохраняет отчёт в Logs\ рядом с exe. Возвращает путь или null.</summary>
    public static string? Save(string text, DateTime now, string? folder = null)
    {
        try
        {
            folder ??= Path.Combine(
                Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "Logs");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"shift-{now:yyyy-MM-dd_HHmm}.txt");
            File.WriteAllText(path, text, new UTF8Encoding(true));
            return path;
        }
        catch
        {
            return null;   // read-only образ: отчёт останется только в журнале
        }
    }

    public static bool TelegramConfigured(LinkerSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.ReportTelegramToken) &&
        !string.IsNullOrWhiteSpace(settings.ReportTelegramChatId);

    /// <summary>Отправляет отчёт в Telegram. Возвращает null при успехе или текст ошибки.</summary>
    public static async Task<string?> SendTelegramAsync(LinkerSettings settings, string text)
    {
        if (!TelegramConfigured(settings))
        {
            return "Telegram не настроен: заполните ReportTelegramToken и ReportTelegramChatId в linker.settings.json.";
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            using var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["chat_id"] = settings.ReportTelegramChatId.Trim(),
                ["text"] = Shorten(text, 4000),
                ["disable_web_page_preview"] = "true"
            });
            var url = $"https://api.telegram.org/bot{settings.ReportTelegramToken.Trim()}/sendMessage";
            using var response = await http.PostAsync(url, body).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            // Токен в текст ошибки не попадает: в ответе Telegram его нет, URL мы не печатаем.
            var answer = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return $"Telegram ответил {(int)response.StatusCode}: {Shorten(answer, 200)}";
        }
        catch (Exception ex)
        {
            return "Не удалось отправить в Telegram: " + ex.Message;
        }
    }

    private static string Shorten(string value, int max) =>
        value.Length <= max ? value : value[..(max - 1)] + "…";
}
