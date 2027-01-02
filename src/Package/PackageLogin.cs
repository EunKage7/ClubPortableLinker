using System.Text;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

/// <summary>Где в пакете лежит вход в аккаунт.</summary>
/// <param name="Places">Папки и файлы относительно пакета.</param>
/// <param name="RegistryFiles">.reg (относительно пакета), в которых есть похожие на вход значения.</param>
public sealed record LoginFootprint(IReadOnlyList<string> Places, IReadOnlyList<string> RegistryFiles)
{
    public bool Any => Places.Count + RegistryFiles.Count > 0;

    public string Describe(int limit = 6)
    {
        var all = Places.Concat(RegistryFiles.Select(f => f + " (значения в реестре)")).ToList();
        return string.Join("\n", all.Take(limit).Select(p => "• " + p)) + (all.Count > limit ? $"\n• и ещё {all.Count - limit}" : "");
    }
}

// Вход в аккаунт внутри пакета. ZIP пакета часто отдают другому человеку, а вместе с ним уезжала и
// сессия: Epic, Battle.net, EA, Ubisoft хранят её в папках, которые рецепт сам помечает «вход».
//
// Ищем по трём приметам: папки «вход/сессия» из рецепта, хранилища встроенного браузера и файлы входа
// известных лаунчеров. Программу, которой линкер не знает, так можно и не распознать, поэтому обещать
// «входа в архиве точно нет» нельзя.
public static class PackageLogin
{
    private static readonly HashSet<string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cookies", "Cookies-journal", "Login Data", "Login Data-journal", "Login Data For Account", "Web Data", "Web Data-journal",
        "launcher_accounts.json", "launcher_accounts_microsoft_store.json", "launcher_msa_credentials.bin", "launcher_msa_credentials_microsoft_store.bin",
        "TlauncherProfiles.json", "loginusers.vdf", "RobloxCookies.dat"
    };

    private static readonly HashSet<string> Folders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Local Storage", "Session Storage", "IndexedDB", "tdata"
    };

    private static readonly Regex SecretValue = new(
        @"^""[^""]*(?:token|passw|session|cookie|credential|remember|autologin|refresh_?key|auth_?(?:key|data|ticket)|(?:^|_)sid)[^""]*""=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static LoginFootprint Find(string packageRoot)
    {
        var root = Path.GetFullPath(packageRoot).TrimEnd('\\', '/');
        var places = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var profile in ConfigStore.Load(root).Profiles)
            {
                foreach (var place in RecipePlaces(profile, root))
                {
                    places.Add(place);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // манифест не читается — остаются общие приметы
        }

        // Сохранённые из реестра настройки: чужому человеку они ни к чему, а вход среди них бывает.
        if (Directory.Exists(PackageRegistrySettings.Folder(root)))
        {
            places.Add(Path.GetRelativePath(root, PackageRegistrySettings.Folder(root)));
        }

        var stack = new Stack<string>([root]);
        while (stack.Count > 0)
        {
            var folder = stack.Pop();
            try
            {
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                {
                    var relative = Path.GetRelativePath(root, entry.FullName);
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || places.Contains(relative))
                    {
                        continue;
                    }

                    if (entry is DirectoryInfo)
                    {
                        if (Folders.Contains(entry.Name))
                        {
                            places.Add(relative);
                        }
                        else if (folder != root || !entry.Name.Equals(ConfigStore.PortableDirectoryName, StringComparison.OrdinalIgnoreCase))
                        {
                            stack.Push(entry.FullName);
                        }
                    }
                    else if (Files.Contains(entry.Name) || SteamLogin(entry))
                    {
                        places.Add(relative);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // непрочитанное назовёт сама упаковка
            }
        }

        return new LoginFootprint([.. places], [.. RegistryFiles(root).Where(f => Strip(File.ReadAllBytes(f)) is not null).Select(f => Path.GetRelativePath(root, f))]);
    }

    private static bool SteamLogin(FileSystemInfo file) =>
        file.Name.StartsWith("ssfn", StringComparison.OrdinalIgnoreCase)
        || (file.Name.Equals("config.vdf", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(Path.GetDirectoryName(file.FullName)) is { } parent && parent.Equals("config", StringComparison.OrdinalIgnoreCase))
        || (file.Name.Equals("local.vdf", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(Path.GetDirectoryName(file.FullName)) is { } steam && steam.Equals("Steam", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> RecipePlaces(AppProfile profile, string root)
    {
        var exes = profile.AllBatches().Select(b => PathTokens.Expand(b.TargetExe ?? "", profile)).Where(e => e.Length > 0).ToList();
        foreach (var recipe in RecipeStore.All.Where(r => r.Launcher is { } l && exes.Any(e => l.Exe.Contains(Path.GetFileName(e), StringComparer.OrdinalIgnoreCase))))
        {
            var folders = recipe.Folders.Where(f => Regex.IsMatch(f.Why, @"вход|сесси", RegexOptions.IgnoreCase)).Select(f => f.Path)
                .Concat(recipe.Secrets.Select(s => s.Path));
            foreach (var folder in folders)
            {
                var windows = Environment.ExpandEnvironmentVariables(folder).TrimEnd('\\');
                var link = profile.AllLinks().FirstOrDefault(l => PathTokens.Expand(l.Source, profile).TrimEnd('\\').Equals(windows, StringComparison.OrdinalIgnoreCase));
                var inside = link is not null ? PathTokens.Expand(link.Target, profile).TrimEnd('\\') : AutoPortableBuilder.PackageFileOf(profile, windows);
                // Программа лежит в этой же папке — целиком её не выкинуть, пакет стал бы пустым.
                if (inside is null || exes.Any(e => Under(e, windows) || Under(e, inside)))
                {
                    continue;
                }

                if ((Directory.Exists(inside) || File.Exists(inside)) && Under(inside, root))
                {
                    yield return Path.GetRelativePath(root, inside);
                }
            }
        }
    }

    private static bool Under(string path, string folder) => path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> RegistryFiles(string root) =>
        new[] { Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry"), Path.Combine(root, "Registry"), Path.Combine(root, "Reg") }
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.reg", SearchOption.AllDirectories));

    /// <summary>.reg без значений, похожих на вход. null — таких нет, файл едет как есть.</summary>
    internal static byte[]? Strip(byte[] file)
    {
        // Не UTF-16 читаем побайтно (Latin1): остальные символы вернутся ровно теми же байтами.
        var unicode = file is [0xFF, 0xFE, ..];
        var encoding = unicode ? Encoding.Unicode : Encoding.Latin1;
        var text = encoding.GetString(file);
        var kept = new StringBuilder(text.Length);
        var dropping = false;
        var dropped = false;
        foreach (var line in text.Split('\n'))
        {
            // Длинное значение reg export переносит обратной чертой в конце строки.
            var drop = dropping || SecretValue.IsMatch(line);
            dropping = drop && line.TrimEnd('\r').EndsWith('\\');
            dropped |= drop;
            if (!drop)
            {
                kept.Append(line).Append('\n');
            }
        }

        if (!dropped)
        {
            return null;
        }

        kept.Length -= kept.Length > 0 ? 1 : 0;
        return encoding.GetBytes(kept.ToString());
    }
}
