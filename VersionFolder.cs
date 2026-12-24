using System.Text;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Папка с версией в имени: Roblox `Versions\version-<hash>`, Squirrel `app-1.2.3`, Ubisoft `patch\13225`.
// При обновлении программа заводит новую папку, а старая может остаться. Живой случай (24.12.2026):
// Roblox скачал 0.751 рядом с 0.733, Run.bat увидел, что прежний exe на месте, и запускал старую
// версию; .reg пакета возвращал на неё и ссылки roblox:// из браузера.
//
// Поэтому свежая папка ищется всегда: та, где exe новее. Время exe переживает копирование пакета,
// время папки — нет. Run.bat (AppendRunBatVersion) и линкер выбирают одинаково.
internal sealed record VersionFolder(string Parent, string Name, string Pattern, string Rest)
{
    private const string Continuation = @"(?:\\\s*)?";   // перенос строки внутри hex(2): «22,00,\⏎  43,00»

    internal string Exe => ExeIn(Name);

    private string ExeIn(string name) => $"{Parent}\\{name}\\{Rest}";

    internal static VersionFolder? Parse(string? exePath)
    {
        var segments = (exePath ?? "").Split('\\');
        for (var i = segments.Length - 2; i >= 1; i--)
        {
            var segment = segments[i];
            var pattern =
                PackageVerifier.IsHashVersionSegment(segment) ? "version-*"
                : segment.StartsWith("app-", StringComparison.OrdinalIgnoreCase) && segment.Length > 4 && char.IsDigit(segment[4]) ? "app-*"
                : segment.Any(char.IsDigit) && segment.All(c => char.IsDigit(c) || c == '.') ? "*"
                : null;
            if (pattern is not null)
            {
                return new VersionFolder(string.Join('\\', segments[..i]), segment, pattern, string.Join('\\', segments[(i + 1)..]));
            }
        }

        return null;
    }

    // Файл, который программа пишет в новую папку последним (рецепт, VersionReady): пока его нет,
    // обновление не докачано и запускать эту папку нельзя.
    internal string? ReadyFile => RecipeStore.All.Select(r => r.VersionReady?.Split(@"\*\"))
        .FirstOrDefault(p => p is [var tail, _] && Parent.EndsWith("\\" + tail, StringComparison.OrdinalIgnoreCase))?[1];

    /// <summary>Папка, из которой Run.bat запустит программу; null — программы нет ни в одной.</summary>
    internal VersionFolder? Freshest()
    {
        var best = File.Exists(Exe) ? this : null;
        try
        {
            var ready = ReadyFile;
            foreach (var folder in new DirectoryInfo(Parent).EnumerateDirectories(Pattern))
            {
                var next = this with { Name = folder.Name };
                if (File.Exists(next.Exe) && (ready is null || File.Exists(Path.Combine(folder.FullName, ready)))
                    && (best is null || File.GetLastWriteTimeUtc(next.Exe) > File.GetLastWriteTimeUtc(best.Exe)))
                {
                    best = next;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // папки нет или она не читается — остаётся то, что нашли
        }

        return best;
    }

    /// <summary>Какой exe запустит Run.bat: свежая версия или сам путь, если версии в нём нет.</summary>
    internal static string? CurrentExe(string exePath) =>
        Parse(exePath) is { } folder ? folder.Freshest()?.Exe : File.Exists(exePath) ? exePath : null;

    // Папка запускателя: какая записана в манифесте и какая свежая. Ссылка на C: может ещё не стоять.
    private static (VersionFolder Was, VersionFolder Now)? Follow(AppProfile profile, BatchRule batch)
    {
        try
        {
            var exe = Path.GetFullPath(PathTokens.Expand(batch.TargetExe, profile));
            return Parse(exe) is { } was && (was.Freshest() ?? Parse(PortableEngine.MapThroughLinks(exe, profile))?.Freshest()) is { } now
                ? (was, now)
                : null;
        }
        catch
        {
            return null;   // битый путь поймает проверка
        }
    }

    // ─── реестр пакета ──────────────────────────────────────────────────────────────

    // Имена версий этой программы в .reg: записанная в манифесте и любая, в которой лежит тот же exe.
    internal IReadOnlyList<string> NamesIn(IEnumerable<string> regTexts)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var rest = Regex.Escape(Rest.Replace(@"\", @"\\"));
        foreach (var text in regTexts)
        {
            if (!Editable(text))
            {
                continue;
            }

            if (Regex.IsMatch(text, Patterns([Name]).Text, RegexOptions.IgnoreCase))
            {
                names.Add(Name);
            }

            foreach (Match match in Regex.Matches(text, $@"\\\\([A-Za-z0-9._-]+)\\\\{rest}(?![\w.])", RegexOptions.IgnoreCase))
            {
                if (Parse($@"x\{match.Groups[1].Value}\x") is { } other && other.Pattern == Pattern)
                {
                    names.Add(match.Groups[1].Value);
                }
            }
        }

        return [.. names];
    }

    // Выражения для поиска версии в строках и в hex(1)/hex(2). Уходят и в Run.bat, в PowerShell.
    // Голое число (13225) — версия только сразу за своей папкой; у «version-…» и «app-…» имя говорит само.
    internal (string Text, string Hex) Patterns(IEnumerable<string> names)
    {
        var all = names.ToList();
        var leaf = Pattern == "*" ? Parent[(Parent.LastIndexOf('\\') + 1)..] + "\\" : "";
        return (
            $"(?<={(leaf.Length > 0 ? Regex.Escape(leaf.Replace(@"\", @"\\")) : "^|[^A-Za-z0-9._-]")})(?:{string.Join('|', all.Select(Regex.Escape))})(?![A-Za-z0-9_-]|[.][A-Za-z0-9])",
            $"{(leaf.Length > 0 ? $"(?<={HexPattern(leaf)},{Continuation})" : "")}(?:{string.Join('|', all.Select(HexPattern))})(?!,{Continuation}(?:3[0-9]|2e),)");
    }

    internal static string Hex(string text) => string.Join(',', Encoding.Unicode.GetBytes(text).Select(b => b.ToString("x2")));

    private static string HexPattern(string text) => Hex(text).Replace(",", "," + Continuation);

    internal string Rebase(string regText, IReadOnlyList<string> names, string version)
    {
        var old = names.Where(n => !n.Equals(version, StringComparison.OrdinalIgnoreCase)).ToList();
        if (old.Count == 0 || !Editable(regText))
        {
            return regText;
        }

        var (text, hex) = Patterns(old);
        regText = Regex.Replace(regText, text, _ => version, RegexOptions.IgnoreCase);
        return Regex.Replace(regText, hex, _ => Hex(version), RegexOptions.IgnoreCase);
    }

    private static bool Editable(string regText) =>
        !regText.StartsWith("REGEDIT4", StringComparison.Ordinal) && !regText.Contains('\uFFFD');

    /// <summary>Тот же .reg, каким его импортирует Run.bat: с путями на свежую версию.</summary>
    internal static string RebaseToCurrent(AppProfile profile, string regText)
    {
        foreach (var batch in profile.Batches)
        {
            if (Follow(profile, batch) is var (was, now))
            {
                var names = was.NamesIn(PortableEngine.PackageRegistryFiles(profile).Select(File.ReadAllText).Append(regText));
                regText = was.Rebase(regText, names, now.Name);
            }
        }

        return regText;
    }

    /// <summary>Программа обновилась в новую папку, а в манифесте ещё прежняя.</summary>
    internal static bool IsBehind(AppProfile profile) => profile.Batches.Any(b =>
        Follow(profile, b) is var (was, now) && !was.Name.Equals(now.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Программа обновилась: записать новую папку в манифест и .reg пакета. Run.bat справится и без
    /// этого, но подставлял бы версию на каждом запуске. true — манифест или .reg поменялись.
    /// </summary>
    internal static bool Adopt(AppProfile profile, Action<string> log)
    {
        var changed = false;
        foreach (var file in PortableEngine.PackageRegistryFiles(profile))
        {
            var text = File.ReadAllText(file);
            var fresh = RebaseToCurrent(profile, text);
            if (!string.Equals(text, fresh, StringComparison.Ordinal))
            {
                var temp = file + ".tmp";
                File.WriteAllText(temp, fresh, Encoding.Unicode);
                File.Move(temp, file, overwrite: true);
                log($"  новая версия записана в {Path.GetFileName(file)}");
                changed = true;
            }
        }

        foreach (var batch in profile.Batches)
        {
            if (Follow(profile, batch) is not var (was, now) || was.Name.Equals(now.Name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            batch.TargetExe = Swap(batch.TargetExe);
            batch.WorkingDirectory = Swap(batch.WorkingDirectory);
            log($"  «{batch.Name}»: {was.Name} → {now.Name}");
            changed = true;

            string Swap(string path) => string.Join('\\', path.Split('\\')
                .Select(s => s.Equals(was.Name, StringComparison.OrdinalIgnoreCase) ? now.Name : s));
        }

        return changed;
    }
}
