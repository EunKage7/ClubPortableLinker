namespace ClubPortableLinker.Wpf;

using System.Text.RegularExpressions;

// Движок один на окно и командную строку, и его строки зовут «добавьте --apply». В окне ключей нет:
// показываем то же самое словами окна. В файл журнала строки идут как есть.
internal static class PlainText
{
    private const string Flags = @"--[a-z][\w-]*(?: (?:--[a-z][\w-]*|Batches|«[^»]*»|""[^""]*""))*";

    private static readonly (Regex Find, string Put)[] Rules =
    [
        (new(@"(?:Это (?:только )?план|Это предпросмотр)[.,:]? *(?:Реальная репетиция: *)?добавьте --apply[^.]*\.", RegexOptions.IgnoreCase), "Это план, ничего не изменено."),
        (new(@"Чтобы выполнить — повторите с --apply\."), "Это план, ничего не изменено."),
        (new(@"Команда: ClubPortableLinker\.exe --restore-package.*$"), "Вернуть: открой пакет → «Все действия» → «Вернуть на C:»."),
        (new(@"(?:запусти мастер с|потом) --resume"), "нажми «Продолжить прерванное»"),
        (new(@"--port --resume(?: \(или («[^»]*») в окне\))?"), "«Продолжить прерванное»"),
        (new(@" *\((?:или |CLI: |добавьте )?" + Flags + @"\)"), ""),
        (new(@"(?:Дальше: )?--relayout --apply переложит"), "«Обслуживание» → «Переложить в Data» переложит"),
        (new(@"--sync-games(?: (?:--[a-z][\w-]*|""[^""]*""))*"), "«Обслуживание» → «Навести порядок в играх»"),
        (new(@",? или " + Flags), ""),
        (new(@"(?<=[:«]\s?)--clean-package(?: --apply)?"), "«Обслуживание» → «Исправить»"),
        (new(@"--harden-package(?: --apply)?"), "«Обслуживание» → «Закрыть от записи»"),
        (new(@"(?<=[:«]\s?)--apply-package(?: --mode Batches)?"), "«Применить»")
    ];

    public static string Of(string line)
    {
        if (!line.Contains("--", StringComparison.Ordinal)) return line;
        foreach (var (find, put) in Rules) line = find.Replace(line, put);
        return line;
    }
}
