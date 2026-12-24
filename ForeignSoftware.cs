using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Известные программы, которым НЕ место в пакете лаунчера или игры (2026-12-13).
//
// Проверка по родовому слову («Desktop», «Launcher») ловит только то, что притянуто ИМЕНЕМ.
// Живой случай: в пакете «EA Desktop» лежали три ветки GitHub Desktop — протоколы
// `github-windows` / `x-github-client` и `HKLM\SOFTWARE\GitHub`. В их ключах нет ни одного
// слова из «EA Desktop», поэтому старая проверка считала их «вендорской папкой» и молчала,
// а Run.bat импортировал их на каждом клиентском ПК под администратором.
//
// Здесь — короткий список заведомо НЕ игровых программ (dev-инструменты, мессенджеры,
// удалённый доступ, драйверы). Ветка чужая, если её корневой ключ назван именем такой
// программы или ВСЕ exe, на которые она указывает, лежат в папке такой программы.
// Пакет, который сам называется этим именем (собрали GitHub Desktop), своим ключам не чужой.
internal static partial class ForeignSoftware
{
    internal static readonly string[] Vendors =
    [
        "GitHub", "Git", "GitForWindows", "Docker", "JetBrains", "Python", "Node.js", "Postman",
        "Microsoft VS Code", "VSCode", "Notepad++", "Sublime Text",
        "Telegram", "TelegramDesktop", "WhatsApp", "Viber", "Slack", "Zoom",
        "AnyDesk", "TeamViewer", "RustDesk", "Devolutions", "Remote Desktop Manager",
        "NVIDIA", "Tailscale", "WireGuard", "OpenVPN",
        "7-Zip", "WinRAR", "VideoLAN", "Mozilla", "Obsidian", "Claude", "Anthropic"
    ];

    [GeneratedRegex(@"[A-Za-z]:\\[^""|<>]*?\.exe", RegexOptions.IgnoreCase)]
    private static partial Regex ExePathRegex();

    [GeneratedRegex(@"^""DisplayName""=""([^""]+)""", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex DisplayNameRegex();

    private static readonly string[] SkipSegments =
        ["HKEY_LOCAL_MACHINE", "HKEY_CURRENT_USER", "HKEY_CLASSES_ROOT", "HKEY_USERS", "SOFTWARE", "Classes", "WOW6432Node"];

    /// <summary>Чья это ветка, если она заведомо чужая для пакета; иначе null.</summary>
    internal static string? OwnerOfRegistryFile(string packageName, string regFile)
    {
        string text;
        try
        {
            using var reader = new StreamReader(regFile, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch
        {
            return null;
        }

        return OwnerOfRegistryText(packageName, RegistryExportFix.DecodeHexStrings(text));
    }

    internal static string? OwnerOfRegistryText(string packageName, string text)
    {
        var candidates = Vendors.Where(vendor => !IsOwnName(packageName, vendor)).ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        // 1) Корневой ключ назван именем чужой программы.
        var rootKey = text.Split('\n')
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith("[HKEY_", StringComparison.OrdinalIgnoreCase) && line.EndsWith(']'));
        if (rootKey is not null)
        {
            var segments = rootKey.Trim('[', ']').Split('\\')
                .Where(segment => !SkipSegments.Contains(segment, StringComparer.OrdinalIgnoreCase));
            foreach (var segment in segments)
            {
                // Uninstall-записи с GUID ничего не говорят о владельце по имени ключа.
                if (segment.StartsWith('{'))
                {
                    break;
                }

                var owner = candidates.FirstOrDefault(vendor => SegmentNames(segment, vendor));
                if (owner is not null)
                {
                    return owner;
                }
            }
        }

        // 2) Uninstall-запись: имя ключа — GUID, владельца выдаёт DisplayName. Живой случай —
        //    пакет DaVinci с записями «NVIDIA Аудиодрайвер HD», «NVIDIA Virtual Audio».
        var displayName = DisplayNameRegex().Match(text);
        if (displayName.Success)
        {
            var first = displayName.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            var owner = first is null ? null : candidates.FirstOrDefault(vendor => SegmentNames(first, vendor));
            if (owner is not null)
            {
                return owner;
            }
        }

        // 3) Ветка указывает только на exe чужой программы (протокол, ассоциация, автозапуск).
        var exes = ExePathRegex().Matches(text.Replace(@"\\", @"\"))
            .Select(match => match.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (exes.Count == 0)
        {
            return null;
        }

        string? common = null;
        foreach (var exe in exes)
        {
            var owner = candidates.FirstOrDefault(vendor =>
                exe.Split('\\').Any(segment => SegmentNames(Path.GetFileNameWithoutExtension(segment), vendor) ||
                                               SegmentNames(segment, vendor)));
            if (owner is null)
            {
                return null;   // хоть один exe не чужой — ветку не трогаем
            }

            common ??= owner;
        }

        return common;
    }

    /// <summary>
    /// Чья программа лежит по пути exe/sys (папка или имя файла названы чужой программой).
    /// </summary>
    internal static string? OwnerOfPath(string packageName, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var candidates = Vendors.Where(vendor => !IsOwnName(packageName, vendor)).ToList();
        var segments = path.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);

        // Папка издателя НАД собственной папкой программы — не чужая: «VideoLAN\VLC\vlc.exe»
        // у пакета VLC. Поймано автотестом Max на живой установке VLC.
        var own = -1;
        for (var i = segments.Length - 1; i >= 0; i--)
        {
            if (IsOwnSegment(packageName, Path.GetFileNameWithoutExtension(segments[i])))
            {
                own = i;
                break;
            }
        }

        for (var i = own + 1; i < segments.Length; i++)
        {
            var segment = segments[i];
            var bare = Path.GetFileNameWithoutExtension(segment);
            var owner = candidates.FirstOrDefault(vendor => SegmentNames(segment, vendor) || SegmentNames(bare, vendor));
            if (owner is not null)
            {
                return owner;
            }
        }

        return null;
    }

    /// <summary>Чужая ли служба: по отображаемому имени (первое слово) или по пути бинарника.</summary>
    internal static string? OwnerOfService(string packageName, string name, string displayName, string imagePath)
    {
        var candidates = Vendors.Where(vendor => !IsOwnName(packageName, vendor)).ToList();
        foreach (var label in new[] { displayName, name })
        {
            var first = label.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            var owner = first is null ? null : candidates.FirstOrDefault(vendor => SegmentNames(first, vendor));
            if (owner is not null)
            {
                return owner;
            }
        }

        var exe = ExePathRegex().Match(imagePath.Replace("\\\"", "\"")).Value;
        return OwnerOfPath(packageName, exe.Length > 0 ? exe : imagePath);
    }

    // Строже IsOwnName: сегмент пути — это сама программа, а не случайная подстрока
    // («EA» внутри «Steam» не делает папку Steam своей для пакета EA).
    private static bool IsOwnSegment(string packageName, string segment)
    {
        var name = Compact(packageName);
        var s = Compact(segment);
        return name.Length > 0 && s.Length > 0 &&
               (s.Equals(name, StringComparison.OrdinalIgnoreCase)
                || (name.Length >= 4 && s.StartsWith(name, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsOwnName(string packageName, string vendor)
    {
        var name = Compact(packageName);
        var v = Compact(vendor);
        return name.Length > 0 && v.Length > 0 &&
               (name.Contains(v, StringComparison.OrdinalIgnoreCase) || v.Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    // «GitHub CLI», «github-windows», «GitHubDesktop» — имя программы в начале сегмента.
    // Короткие имена (Git, Zoom) — только целым сегментом, иначе «Gitaly», «Zoomer».
    private static bool SegmentNames(string segment, string vendor)
    {
        var s = Compact(segment);
        var v = Compact(vendor);
        if (s.Length == 0 || v.Length == 0)
        {
            return false;
        }

        return v.Length >= 5
            ? s.StartsWith(v, StringComparison.OrdinalIgnoreCase)
            : s.Equals(v, StringComparison.OrdinalIgnoreCase);
    }

    private static string Compact(string value) =>
        new(value.Where(char.IsLetterOrDigit).ToArray());
}
