using System.Diagnostics;

namespace ClubPortableLinker;

/// <summary>Версия запускателя, с которой собран (или последний раз принят) пакет.</summary>
public sealed class LauncherStamp
{
    /// <summary>Имя запускателя из манифеста (BatchRule.Name).</summary>
    public string Batch { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTime StampedUtc { get; set; }
}

/// <summary>Запускатель, чья версия на диске разошлась с той, что в пакете.</summary>
public sealed record LauncherDrift(string Batch, string Exe, string Was, string Now)
{
    public bool Downgraded => LauncherStamps.IsOlder(Now, Was);
}

// Пакет знает, с какой версией лаунчера он собран.
//
// Раньше версия не хранилась нигде (в коде не было ни одного FileVersionInfo). Лаунчер
// обновился на сервере — пакет об этом не знает, пока не сломается: новая версия завела
// папку или ветку реестра, которой в пакете нет, и после отката образа на клиенте её нет.
// Новый Epic — живой пример: правило писалось под старую раскладку.
//
// Как работает:
//  • при сохранении манифеста запускатели без отметки получают её (старые пакеты — на первом
//    сохранении или обходе обслуживания);
//  • проверка сравнивает версию exe на диске с отметкой → launcher_updated;
//  • оператор смотрит, что появилось (--diff-package), и принимает версию: --accept-launcher.
// Отметку НЕ обновляем молча при каждом сохранении: иначе захват игр ночным обходом
// «узаконил» бы обновление, которое никто не проверял.
public static class LauncherStamps
{
    /// <summary>Проставить отметки запускателям, у которых их нет. Возвращает число новых.</summary>
    public static int EnsureStamped(AppProfile profile) => Stamp(profile, overwrite: false);

    /// <summary>Принять текущие версии всех запускателей (после проверки обновления).</summary>
    public static int Restamp(AppProfile profile) => Stamp(profile, overwrite: true);

    public static IReadOnlyList<LauncherDrift> FindDrift(AppProfile profile)
    {
        var drift = new List<LauncherDrift>();
        if (profile.LauncherStamps is not { Count: > 0 } stamps)
        {
            return drift;
        }

        foreach (var batch in profile.Batches)
        {
            var stamp = stamps.FirstOrDefault(s => s.Batch.Equals(batch.Name, StringComparison.OrdinalIgnoreCase));
            if (stamp is null || string.IsNullOrWhiteSpace(stamp.Version))
            {
                continue;
            }

            var exe = ResolveExe(profile, batch);
            var now = exe is null ? null : ReadVersion(exe);
            if (now is not null && !SameVersion(stamp.Version, now))
            {
                drift.Add(new LauncherDrift(batch.Name, exe!, stamp.Version, now));
            }
        }

        return drift;
    }

    // Только запускатели самой платформы (profile.Batches), не игр: у игр свои апдейтеры,
    // и «игра обновилась» — норма, а не повод пересматривать пакет.
    private static int Stamp(AppProfile profile, bool overwrite)
    {
        var changed = 0;
        foreach (var batch in profile.Batches)
        {
            if (string.IsNullOrWhiteSpace(batch.Name))
            {
                continue;
            }

            profile.LauncherStamps ??= [];
            var existing = profile.LauncherStamps.FirstOrDefault(s => s.Batch.Equals(batch.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null && !overwrite)
            {
                continue;
            }

            var exe = ResolveExe(profile, batch);
            var version = exe is null ? null : ReadVersion(exe);
            if (version is null)
            {
                continue;   // exe ещё не на месте (пакет не применён) — отметим в следующий раз
            }

            if (existing is null)
            {
                profile.LauncherStamps.Add(new LauncherStamp { Batch = batch.Name, Version = version, StampedUtc = DateTime.UtcNow });
                changed++;
            }
            else if (!SameVersion(existing.Version, version))
            {
                existing.Version = version;
                existing.StampedUtc = DateTime.UtcNow;
                changed++;
            }
        }

        // Запускатель убрали из манифеста — его отметка тоже не нужна.
        profile.LauncherStamps?.RemoveAll(s => !profile.Batches.Any(b => b.Name.Equals(s.Batch, StringComparison.OrdinalIgnoreCase)));
        if (profile.LauncherStamps is { Count: 0 })
        {
            profile.LauncherStamps = null;
        }

        return changed;
    }

    // Тот же exe, что запустит Run.bat: путь из манифеста, а если версионной папки уже нет —
    // самая свежая соседняя (Run.bat делает так же). Внутри пакета рекурсивно НЕ ищем: обход
    // папки Steam на сотни ГБ ради одной строки версии — недопустимый боттлнек.
    private static string? ResolveExe(AppProfile profile, BatchRule batch)
    {
        if (string.IsNullOrWhiteSpace(batch.TargetExe))
        {
            return null;
        }

        try
        {
            var exe = Path.GetFullPath(PathTokens.Expand(batch.TargetExe, profile));
            if (File.Exists(exe))
            {
                return exe;
            }

            return PackageVerifier.ResolveVersionedExe(exe);
        }
        catch
        {
            return null;
        }
    }

    internal static string? ReadVersion(string exe)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exe);
            var version = FirstNonEmpty(info.ProductVersion, info.FileVersion);
            if (version is not null)
            {
                return version;
            }

            // Ресурса версии нет (часть Electron-сборок) — числа из полей.
            return info.FileMajorPart + info.FileMinorPart + info.FileBuildPart + info.FilePrivatePart > 0
                ? $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}"
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.Select(v => v?.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v) && v.Any(char.IsDigit));

    // «1.2.0» и «1.2» — одна версия; «1.2.3 (build abc)» сравниваем по числовой части.
    internal static bool SameVersion(string a, string b)
    {
        if (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (System.Version.TryParse(NumericPart(a), out var va) && System.Version.TryParse(NumericPart(b), out var vb))
        {
            return Pad(va) == Pad(vb);
        }

        return false;
    }

    internal static bool IsOlder(string a, string b) =>
        System.Version.TryParse(NumericPart(a), out var va) && System.Version.TryParse(NumericPart(b), out var vb)
        && Pad(va) < Pad(vb);

    private static string NumericPart(string value)
    {
        var digits = new string(value.Trim().TakeWhile(c => char.IsDigit(c) || c == '.').ToArray()).Trim('.');
        return digits.Contains('.') ? digits : digits + ".0";
    }

    private static System.Version Pad(System.Version v) =>
        new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
}
