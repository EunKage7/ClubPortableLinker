using System.Diagnostics;
using static ClubPortableLinker.DesignKit;

namespace ClubPortableLinker;

// Экран «Операция остановлена» из макета (ops\design-canvas\ErrorState.dc.html).
//
// Раньше сорвавшаяся операция оставляла в журнале строку «ОШИБКА: Отказано в доступе» —
// она уезжала вверх за пару секунд, и оператор оставался без ответов на три вопроса:
// потеряны ли данные, кто виноват и что нажать. Экран отвечает на все три сразу.
public partial class Form1
{
    private sealed record ErrorDetails(string Title, string Detail, string Code, string[] Lines, string Advice);

    private void ShowOperationError(Exception error, Action? retry)
    {
        SafeShow(() => ShowErrorCard(DescribeError(error), retry));
    }

    // Разбор исключения в человеческий текст. Главное здесь — «занято» отличается от
    // «нет места» и от всего остального: у них разные ответы на вопрос «что делать».
    private ErrorDetails DescribeError(Exception error)
    {
        // Движок уже выяснил, КТО держит папки, — показываем поимённо. Раньше этот случай
        // приходил как обычное InvalidOperationException «Проверьте лог» и попадал в общую
        // ветку: оператор видел стек-трейс .NET и ни слова о том, что закрыть.
        if (error is PackageBusyException busyError)
        {
            var busyLines = new List<string> { "ERR  Исходные папки заняты работающими программами" };
            busyLines.AddRange(busyError.Holders.Select(holder => "Держит: " + holder));
            busyLines.Add("Ничего не перенесено: остановка произошла ДО первой ссылки.");

            return new ErrorDetails(
                Title: "Операция остановлена: папки заняты",
                Detail: "Данные не потеряны — пакет не остался применённым наполовину.",
                Code: "код 1",
                Lines: busyLines.ToArray(),
                Advice: "Закройте перечисленные программы (**Stop.bat** в корне пакета "
                        + "или диспетчер задач) и повторите операцию.");
        }

        var path = PathFromError(error);
        var busy = error is IOException or UnauthorizedAccessException;

        var lines = new List<string>();
        var advice = "Подробности — в журнале. Данные остались там, где были до операции.";

        if (busy && path is not null)
        {
            lines.Add("ERR  " + path + " — папка занята");

            var holders = LockingProcesses.FindForFolder(path);
            if (holders.Count > 0)
            {
                lines.Add("Держит процесс: " + string.Join(", ",
                    holders.Select(h => $"{h.Name} (PID {h.Pid})")));
                advice = "Закройте программу через **Stop.bat** в корне пакета и повторите операцию.";
            }
            else
            {
                lines.Add("Определить держащий процесс не удалось.");
                advice = "Закройте программу (в том числе её фоновый апдейтер) и повторите операцию.";
            }

            lines.Add("Остаток домержится при повторном запуске.");
        }
        else
        {
            lines.Add("ERR  " + error.Message);
            if (path is not null)
            {
                lines.Add(path);
            }
        }

        return new ErrorDetails(
            Title: busy ? "Операция остановлена: файл занят" : "Операция остановлена",
            Detail: "Данные не потеряны — перенос останавливается до изменения, а не посередине файла.",
            Code: "код 1",
            Lines: lines.ToArray(),
            Advice: advice);
    }

    private static string? PathFromError(Exception error)
    {
        // .NET кладёт путь в сообщение в кавычках либо как второй токен — вытаскиваем то,
        // что похоже на абсолютный путь Windows.
        var message = error.Message;
        var start = message.IndexOf(":\\", StringComparison.Ordinal);
        if (start < 2)
        {
            return null;
        }

        var from = start - 1;
        var end = message.IndexOfAny(['\'', '"', '\n'], from);
        var candidate = (end > from ? message[from..end] : message[from..]).Trim().TrimEnd('.', ' ');
        return candidate.Length > 3 ? candidate : null;
    }

    private void ShowErrorCard(ErrorDetails details, Action? retry)
    {
        // Высота ровно под содержимое: шапка + блок строк + плашка + ряд кнопок.
        using var dialog = NewStateDialog("Операция остановлена", 900, 300 + details.Lines.Length * 24);

        var card = new StateCard
        {
            Dock = DockStyle.Fill,
            BackColor = Surface,
            BorderColor = Danger,
            Radius = 14
        };

        var header = new StateCard
        {
            Dock = DockStyle.Top,
            Height = 88,
            Radius = 14,
            BackColor = Surface,
            Padding = new Padding(24, 20, 24, 16)
        };
        var badge = new StateCard
        {
            Radius = 7,
            BackColor = Tint(Danger, 0.12),
            BorderColor = Blend(Danger, Surface, 0.4)
        };
        badge.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            Text = details.Code,
            ForeColor = Danger,
            BackColor = Color.Transparent,
            Font = new Font("Consolas", 8.5F),
            TextAlign = ContentAlignment.MiddleCenter
        });

        var headText = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(15, 0, 12, 0) };
        headText.Controls.Add(new MarkupLabel
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 9F),
            ForeColor = TextMuted,
            AccentColor = TextPrimary,
            Markup = details.Detail
        });
        headText.Controls.Add(new Label
        {
            Dock = DockStyle.Top,
            Height = 24,
            Text = details.Title,
            ForeColor = TextPrimary,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 12F, FontStyle.Bold),
            AutoEllipsis = true
        });

        header.Controls.Add(headText);
        header.Controls.Add(new IconTile
        {
            Dock = DockStyle.Left,
            Width = 40,
            Kind = "error-circle",
            Tint = Danger,
            TileColor = Tint(Danger, 0.14),
            Radius = 11,
            Weight = 2.2f
        });
        header.Controls.Add(WrapRight(badge, 70, 26));

        // Что именно случилось — моноширинный блок на самом тёмном фоне, как в макете.
        var details_box = new StateCard
        {
            Dock = DockStyle.Top,
            Height = 22 + details.Lines.Length * 24,
            Radius = 10,
            BackColor = LogBg,
            Padding = new Padding(17, 11, 17, 11),
            Margin = new Padding(24, 0, 24, 0)
        };
        for (var i = details.Lines.Length - 1; i >= 0; i--)
        {
            details_box.Controls.Add(new Label
            {
                Dock = DockStyle.Top,
                Height = 24,
                Text = details.Lines[i],
                ForeColor = i == 0 ? Danger : i == details.Lines.Length - 1 ? TextFaint : TextMuted,
                BackColor = Color.Transparent,
                Font = new Font("Consolas", 9F),
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            });
        }

        var advice = BannerRow("info-circle", Info, details.Advice,
            background: CardGradBottom, border: Surface2);
        advice.Margin = new Padding(24, 16, 24, 0);

        // «Как исправить» — раздел справки с полными шагами для этой ошибки.
        var help = ErrorHelp.Find(details.Title + " " + string.Join(" ", details.Lines), isError: true);
        var actions = ErrorActions(dialog, retry, help?.GuideSection);

        var body = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(24, 0, 24, 0) };
        body.Controls.Add(new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent });

        card.Controls.Add(body);
        card.Controls.Add(actions);
        card.Controls.Add(advice);
        card.Controls.Add(details_box);
        card.Controls.Add(header);

        var outer = new Panel { Dock = DockStyle.Fill, BackColor = Bg, Padding = new Padding(26) };
        outer.Controls.Add(card);
        dialog.Controls.Add(outer);
        dialog.ShowDialog(this);
    }

    private Control ErrorActions(Form dialog, Action? retry, string? guideSection = null)
    {
        var row = new Panel { Dock = DockStyle.Bottom, Height = 76, BackColor = Color.Transparent, Padding = new Padding(24, 20, 24, 20) };

        var buttons = new Panel { Dock = DockStyle.Left, Width = 560, BackColor = Color.Transparent };
        var left = 0;

        if (retry is not null)
        {
            var again = MainButton("      Повторить");
            again.Width = TextRenderer.MeasureText("      Повторить", again.Font).Width + 28;
            again.Height = 40;
            again.Radius = 10;
            again.Left = left;
            again.Glyph = "refresh";
            again.GlyphColor = OnAccent;
            again.Click += (_, _) => { dialog.Close(); retry(); };
            buttons.Controls.Add(again);
            left += again.Width + 10;
        }

        // Stop.bat — то, чем оператор реально закрывает зависший лаунчер вместе с его
        // фоновыми процессами. Кнопка появляется, только если он есть в текущем пакете.
        var stop = FindStopBat();
        if (stop is not null)
        {
            var kill = SecondaryButton("      Запустить Stop.bat");
            kill.Width = TextRenderer.MeasureText("      Запустить Stop.bat", kill.Font).Width + 28;
            kill.Height = 40;
            kill.Radius = 10;
            kill.Left = left;
            kill.ForeColor = Danger;
            kill.BorderColor = Danger;
            kill.Glyph = "stop-square";
            kill.GlyphColor = Danger;
            kill.Click += (_, _) => { dialog.Close(); RunStopBat(stop); };
            buttons.Controls.Add(kill);
            left += kill.Width + 10;
        }

        var journal = SecondaryButton("Открыть журнал");
        journal.Width = TextRenderer.MeasureText("Открыть журнал", journal.Font).Width + 30;
        journal.Height = 40;
        journal.Radius = 10;
        journal.Left = left;
        journal.Click += (_, _) => { dialog.Close(); OpenFullLog(); };
        buttons.Controls.Add(journal);
        left += journal.Width + 10;

        var howTo = SecondaryButton("      Как исправить");
        howTo.Width = TextRenderer.MeasureText("      Как исправить", howTo.Font).Width + 28;
        howTo.Height = 40;
        howTo.Radius = 10;
        howTo.Left = left;
        howTo.Glyph = "help-circle";
        howTo.GlyphColor = Info;
        howTo.Click += (_, _) => { dialog.Close(); OpenGuide(guideSection ?? "Если что-то пошло не так"); };
        buttons.Controls.Add(howTo);
        buttons.Width = left + howTo.Width;

        row.Controls.Add(buttons);
        return row;
    }

    private string? FindStopBat()
    {
        // Папка пакета, с которой оператор сейчас работает на вкладке «Применить/Проверить»,
        // и папка последнего обслуженного пакета — Stop.bat лежит в корне любой из них.
        foreach (var folder in new[] { _packageFolder.Text.Trim(), _lastServeFolder })
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                continue;
            }

            try
            {
                var candidate = Path.Combine(ConfigStore.ResolvePortableRoot(folder), "Stop.bat");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // не пакет — просто нет кнопки
            }
        }

        return null;
    }

    /// <summary>
    /// Запустить Stop.bat пакета и честно доложить, чем это кончилось.
    /// </summary>
    /// <remarks>
    /// Раньше ожидание шло прямо в UI-потоке: окно белело и не отвечало до 15 секунд, без
    /// курсора ожидания. Хуже другое — результат не проверялся вовсе: истёкший таймаут,
    /// ненулевой код возврата и даже `process == null` (Process.Start с UseShellExecute
    /// вправе вернуть null) одинаково давали зелёное «✔ Stop.bat отработал». Оператор жал
    /// «Повторить», лаунчер был жив, и он получал ту же ошибку «файлы заняты».
    /// </remarks>
    private void RunStopBat(string path)
    {
        Append("⏳ Запускаю Stop.bat: " + path);

        RunBusy(
            () =>
            {
                // Скрыто и без паузы (CPL_NOPAUSE): при ошибке Stop.bat теперь ждёт человека,
                // а здесь человек — это журнал линкера. Вывод Stop.bat («Не закрылись: …»)
                // переносим в журнал, иначе список зависших программ не увидел бы никто.
                var info = new ProcessStartInfo("cmd.exe", $"/c \"\"{path}\"\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(path)!
                };
                info.Environment["CPL_NOPAUSE"] = "1";

                using var process = Process.Start(info);
                if (process is null)
                {
                    return (Started: false, Exited: false, Code: -1);
                }

                var output = new System.Collections.Concurrent.ConcurrentQueue<string>();
                process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) { output.Enqueue(e.Data.Trim()); } };
                process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) { output.Enqueue(e.Data.Trim()); } };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var exited = process.WaitForExit(15000);
                if (exited)
                {
                    process.WaitForExit();   // дочитать хвост вывода
                }

                foreach (var line in output.Where(l => !l.StartsWith("---", StringComparison.Ordinal)))
                {
                    Append("  Stop.bat: " + line);
                }

                return (Started: true, Exited: exited, Code: exited ? process.ExitCode : -1);
            },
            outcome =>
            {
                if (!outcome.Started)
                {
                    Append("ОШИБКА: не удалось запустить Stop.bat — закройте программу вручную и повторите.");
                }
                else if (!outcome.Exited)
                {
                    Append("Stop.bat ещё выполняется (ждали 15 секунд). Дождитесь его окна и повторите операцию.");
                }
                else if (outcome.Code != 0)
                {
                    Append($"Stop.bat завершился с кодом {outcome.Code} — программа могла остаться запущенной. Проверьте и повторите.");
                }
                else
                {
                    Append("✔ Stop.bat отработал. Повторите операцию.");
                }
            });
    }
}
