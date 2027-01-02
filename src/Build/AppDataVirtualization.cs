namespace ClubPortableLinker;

// Видит ли процесс настоящий AppData или виртуальную копию упакованного приложения (2026-12-13).
//
// Живой случай: линкер, запущенный из упакованного (MSIX) приложения, применял пакеты RSI и
// EXBO — ссылки «создавались», проверка была зелёной, а настоящая Windows их не видела:
// НОВЫЕ папки в AppData уходили в …\Packages\<приложение>\LocalCache. Уже существующие при
// этом правились по-настоящему (EA применился честно), поэтому ловушка выглядит случайной.
//
// Признак «запущен внутри пакета» (GetCurrentPackageFullName) не годится: повышенный процесс
// идентичность пакета теряет, а виртуализацию — нет. Поэтому проверяем делом: создаём метку
// в LocalAppData и смотрим, не появилась ли она в LocalCache какого-нибудь пакета.
internal static class AppDataVirtualization
{
    private static readonly Lazy<string?> Package = new(Probe);

    /// <summary>Имя пакета, в чью копию уходят записи в AppData, или null (всё честно).</summary>
    internal static string? RedirectingPackage => Package.Value;

    private static string? Probe()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local))
        {
            return null;
        }

        var marker = "cpl-probe-" + Guid.NewGuid().ToString("N");
        var markerPath = Path.Combine(local, marker);
        try
        {
            Directory.CreateDirectory(markerPath);
            return FindPackageHolding(Path.Combine(local, "Packages"), marker);
        }
        catch
        {
            return null;
        }
        finally
        {
            try
            {
                Directory.Delete(markerPath);
            }
            catch
            {
                // метка — пустая папка, оставить её не страшно
            }
        }
    }

    /// <summary>В LocalCache какого пакета лежит папка с этим именем.</summary>
    internal static string? FindPackageHolding(string packagesRoot, string marker)
    {
        try
        {
            if (!Directory.Exists(packagesRoot))
            {
                return null;
            }

            foreach (var package in Directory.EnumerateDirectories(packagesRoot))
            {
                if (Directory.Exists(Path.Combine(package, "LocalCache", "Local", marker)))
                {
                    return Path.GetFileName(package);
                }
            }
        }
        catch
        {
            // нет доступа к Packages — считаем, что подмены нет
        }

        return null;
    }

    /// <summary>Путь в профиле пользователя, который подменяется виртуализацией.</summary>
    internal static bool IsUnderAppData(string path) =>
        IsUnderAppData(path,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    internal static bool IsUnderAppData(string path, string localAppData, string roamingAppData)
    {
        static bool Under(string p, string root) =>
            !string.IsNullOrEmpty(root) &&
            (p.Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
             p.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

        try
        {
            var full = Path.GetFullPath(path).TrimEnd('\\');
            return Under(full, localAppData) || Under(full, roamingAppData);
        }
        catch
        {
            return false;
        }
    }
}
