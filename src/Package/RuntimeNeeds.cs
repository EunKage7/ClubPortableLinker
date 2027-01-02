using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Чего программе не хватит на другом ПК: библиотеки Visual C++ и DirectX, которых в чистой Windows нет.
// На ПК сборки они стоят, поэтому заметить это тут нельзя: новый Epic и RAGE MP без Visual C++ просто
// не открываются, без внятной ошибки. Мастер называет их сразу, Run.bat — на том ПК, где их нет.
internal static class RuntimeNeeds
{
    internal sealed record Need(string Dll, bool X64, string Name, string Url);

    private const string VcPage = "https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist";

    // Только то, что ставится прямо в System32/SysWOW64: Visual C++ 2005 и 2008 живут в WinSxS, mfc42 и
    // xaudio2_8/2_9 есть в самой Windows — по файлу их не проверить или проверять незачем.
    private static readonly (Regex Dll, string Name, string? Url)[] Known =
    [
        (Pattern(@"^(msvcp|vcruntime|concrt|vccorlib|vcomp|mfcm?)140"), "Visual C++ 2015-2022", null),
        (Pattern(@"^(msvcp|msvcr|vccorlib|vcomp|mfcm?)120"), "Visual C++ 2013", VcPage),
        (Pattern(@"^(msvcp|msvcr|vccorlib|vcomp|mfcm?)110"), "Visual C++ 2012", VcPage),
        (Pattern(@"^(msvcp|msvcr|vcomp|mfcm?)100"), "Visual C++ 2010", VcPage),
        (Pattern(@"^(d3dx(9|10|11)_|d3dcompiler_4[0-3]|xinput1_[1-3]\.|x3daudio1_|xaudio2_[0-7]\.|xapofx1_)"), "DirectX End-User Runtime", "https://www.microsoft.com/download/details.aspx?id=35"),
    ];

    private static Regex Pattern(string text) => new(text, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static (string Name, string? Url)? KnownDll(string dll) =>
        Known.Where(k => k.Dll.IsMatch(dll)).Select(k => ((string, string?)?)(k.Name, k.Url)).FirstOrDefault();

    /// <summary>Библиотеки, которые программа и её службы ждут от Windows: в пакете рядом с ними их нет.</summary>
    internal static IReadOnlyList<Need> Find(AppProfile profile)
    {
        var needs = new List<Need>();
        foreach (var exe in Executables(profile))
        {
            Collect(exe, needs);
        }

        return [.. needs.Distinct().OrderBy(n => n.Name, StringComparer.Ordinal).ThenBy(n => n.X64).ThenBy(n => n.Dll, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>То же для человека: «Visual C++ 2015-2022 x64».</summary>
    internal static IReadOnlyList<(string Name, string Url)> Names(AppProfile profile) =>
        [.. Find(profile).Select(n => (n.Name, n.Url)).Distinct()];

    private static IEnumerable<string> Executables(AppProfile profile)
    {
        var paths = new List<string>();
        foreach (var batch in profile.AllBatches())
        {
            paths.Add(PathTokens.Expand(batch.TargetExe ?? "", profile));
        }

        paths.AddRange(Services(profile).Select(s => RollbackDrill.NormalizeImagePath(Environment.ExpandEnvironmentVariables(s.BinPath))));
        return paths
            .Where(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            // Данные уже в пакете — смотрим там; ещё не переехали — по пути Windows.
            .Select(p => AutoPortableBuilder.PackageFileOf(profile, p) is { } inside && File.Exists(inside) ? inside : p)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Службы, которые пакет регистрирует сам (sc create в скриптах .portable).</summary>
    internal static IReadOnlyList<(string Name, string BinPath)> Services(AppProfile profile)
    {
        var result = new List<(string, string)>();
        try
        {
            var portable = Path.Combine(PathTokens.Expand(profile.PortableRoot, profile), ConfigStore.PortableDirectoryName);
            if (!Directory.Exists(portable))
            {
                return result;
            }

            foreach (var script in Directory.EnumerateFiles(portable, "*.bat", SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var line in File.ReadLines(script))
                {
                    if (AutoPortableBuilder.ParseServiceLine(line) is { } service)
                    {
                        result.Add((service.Name.Replace("%%", "%"), service.BinPath.Replace("%%", "%")));
                    }
                    else if (Regex.Match(line, @"^\s*sc(?:\.exe)?\s+create\s+""?([A-Za-z0-9_.-]+)", RegexOptions.IgnoreCase) is { Success: true } own)
                    {
                        result.Add((own.Groups[1].Value, ""));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // не прочитали скрипт — служб из него не знаем
        }

        return result;
    }

    // Exe и те библиотеки из его папки, которые он грузит: Visual C++ часто просит не сам exe, а его dll.
    private static void Collect(string exe, List<Need> needs)
    {
        var folder = Path.GetDirectoryName(exe)!;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { exe };
        var queue = new Queue<string>(seen);
        while (queue.Count > 0)
        {
            var (x64, imports) = Imports(queue.Dequeue());
            foreach (var dll in imports)
            {
                var near = Path.Combine(folder, dll);
                if (File.Exists(near))
                {
                    if (seen.Add(near))
                    {
                        queue.Enqueue(near);
                    }
                }
                // Имя уходит в батник: ничего, кроме обычного имени файла.
                else if (KnownDll(dll) is { } known && Regex.IsMatch(dll, @"^[A-Za-z0-9_]+\.dll$", RegexOptions.IgnoreCase))
                {
                    var bits = x64 ? "x64" : "x86";
                    needs.Add(new Need(dll.ToLowerInvariant(), x64,
                        known.Name.StartsWith("Visual", StringComparison.Ordinal) ? $"{known.Name} {bits}" : known.Name,
                        known.Url ?? $"https://aka.ms/vs/17/release/vc_redist.{bits}.exe"));
                }
            }
        }
    }

    // Свежесть Run.bat сверяется часто, а файлы программы меняются редко.
    private static readonly ConcurrentDictionary<(string, long, long), (bool, List<string>)> Cache = new();

    private static (bool X64, List<string> Imports) Imports(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return Cache.GetOrAdd((path.ToLowerInvariant(), info.Length, info.LastWriteTimeUtc.Ticks), _ => (PeImports.Is64(path), PeImports.Read(path)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException or OutOfMemoryException)
        {
            return (true, []);   // занят или битый: про такой файл просто не говорим
        }
    }

    internal static void AppendRoutine(StringBuilder content, IReadOnlyList<Need> needs)
    {
        if (needs.Count == 0)
        {
            return;
        }

        content
            .AppendLine("rem Чего программе не хватает в этой Windows. Запуск не отменяем: вдруг заработает и так.")
            .AppendLine(":runtime")
            .AppendLine("set \"CPL_RT=\"")
            // 32-битный cmd видит вместо System32 другую папку - судить по ней нельзя.
            .AppendLine("if defined PROCESSOR_ARCHITEW6432 exit /b 0");
        foreach (var need in needs)
        {
            content.AppendLine($"call :runtime_dll \"{(need.X64 ? "System32" : "SysWOW64")}\\{need.Dll}\" \"{need.Name}\" \"{need.Url}\"");
        }

        content
            .AppendLine("exit /b 0")
            .AppendLine(":runtime_dll")
            .AppendLine("if exist \"%SystemRoot%\\%~1\" exit /b 0")
            .AppendLine("if \"%CPL_RT%\"==\"%~2\" exit /b 0")
            .AppendLine("set \"CPL_RT=%~2\"")
            .AppendLine("call :fail \"В этой Windows нет %~2, программа может не открыться. Поставьте его отсюда и запустите Run.bat снова\" \"%~3\"")
            .AppendLine("exit /b 0")
            .AppendLine();
    }
}
