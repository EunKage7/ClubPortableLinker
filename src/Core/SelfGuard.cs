namespace ClubPortableLinker;

// Exe собран одним файлом: .NET достаёт из него свои библиотеки по мере надобности, каждый раз
// открывая файл по пути. Windows разрешает переименовать работающий exe и положить на его место
// новый — после этого старый процесс читает чужой файл и падает на первой же ещё не загруженной
// библиотеке (FileNotFoundException с пустым текстом). Поэтому, пока линкер работает, подменить
// его файл нельзя: копирование честно скажет «файл занят», линкер надо закрыть.
internal static class SelfGuard
{
    private static FileStream? _own;

    /// <summary>Держать свой exe до конца процесса.</summary>
    internal static void HoldOwnExe() => _own ??= Hold(Environment.ProcessPath);

    /// <summary>Читать и запускать файл можно, переименовать, удалить или перезаписать — нет.</summary>
    internal static FileStream? Hold(string? path)
    {
        try { return path is null ? null : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Текст ошибки для окна. У сбоя загрузки библиотеки Message бывает пустым.</summary>
    internal static string Describe(Exception ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.Message)) return ex.Message.Trim();
        return ex is FileNotFoundException { FileName.Length: > 0 } missing
            ? $"не найден файл «{missing.FileName.Split(',')[0]}». Закрой линкер и открой заново."
            : ex.GetType().Name;
    }
}
