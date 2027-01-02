using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace ClubPortableLinker;

// Игры лаунчеров, которые помнят их в своём файле (Wargaming и Lesta: preferences.xml).
//
// Такой файл лежит на C: и откатывается вместе с образом, а .reg его не вернёт. Поэтому запись
// об игре вписываем сами (Games.Write с File в рецепте), в двух местах:
//   • сразу на этом ПК — --register-games и кнопка в окне (Write);
//   • на клиенте при каждом старте — скрипт .portable\Games-<id>.ps1 из PortablePreRun.bat
//     (ClientScript): линкера на клиенте нет, поэтому то же самое делает PowerShell.
// Оба пути обязаны давать один и тот же файл — это сверяет GameFileWriterTests.
//
// Правим только открытый для рецепта файл (Registry.Owns.Folders, проверяет RecipeStore), только
// добавляем записи и только при закрытом лаунчере: открытый при выходе перепишет файл по-своему.
public static class GameFileWriter
{
    private static readonly Regex PathShape = new(@"^(/[A-Za-z_][A-Za-z0-9_.\-]*){2,}$");
    private static readonly Regex NameShape = new(@"^[A-Za-z_][A-Za-z0-9_.\-]*$");

    internal static RecipeRegistryWrite? FileWrite(LauncherRecipe? recipe) =>
        recipe?.Games?.Write.FirstOrDefault(w => w.File is { Length: > 0 } && Problem(w) is null && RecipeStore.IsOwnedFile(recipe, w.File));

    /// <summary>Умеет ли линкер вписать игру в файл этого лаунчера.</summary>
    public static bool Supports(LauncherRecipe? recipe) => FileWrite(recipe) is not null && recipe!.Games!.OnDisk?.Marker is { Length: > 0 };

    /// <summary>Что не так с файловой записью рецепта; null — исполнить можно.</summary>
    internal static string? Problem(RecipeRegistryWrite write)
    {
        if (!string.Equals(write.Format, "xml", StringComparison.OrdinalIgnoreCase))
        {
            return $"формат «{write.Format}» пока не пишется, только xml";
        }

        if (!PathShape.IsMatch(write.AppendUnder ?? ""))
        {
            return $"AppendUnder «{write.AppendUnder}» — нужен полный путь вида /корень/папка";
        }

        if (!NameShape.IsMatch(write.UniqueBy ?? ""))
        {
            return $"UniqueBy «{write.UniqueBy}» — нужно имя элемента";
        }

        try
        {
            var element = Load(Element(write, @"D:\x")).DocumentElement!;
            if (element.SelectSingleNode(write.UniqueBy!)?.InnerText != @"D:\x")
            {
                return $"Element: внутри нужен <{write.UniqueBy}>{{dir}}</{write.UniqueBy}>";
            }

            if (write.Create is { Length: > 0 } create && Load(create).DocumentElement!.Name != Steps(write)[0])
            {
                return $"Create: корень должен быть <{Steps(write)[0]}>";
            }
        }
        catch (XmlException ex)
        {
            return "Element или Create — не XML: " + ex.Message;
        }

        return null;
    }

    private static string[] Steps(RecipeRegistryWrite write) => write.AppendUnder!.Trim('/').Split('/');

    private static string Element(RecipeRegistryWrite write, string dir) =>
        (write.Element ?? "").Replace("{dir}", System.Security.SecurityElement.Escape(dir), StringComparison.Ordinal);

    private static XmlDocument Load(string text)
    {
        // Внешние сущности не открываем: файл лежит там, куда может писать юзер.
        var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        doc.LoadXml(text);
        return doc.DocumentType is null ? doc : throw new XmlException("в файле есть DOCTYPE — не трогаю");
    }

    private static string Norm(string? dir) => (dir ?? "").Trim().Replace('/', '\\').TrimEnd('\\');

    private static XmlNode? Container(XmlDocument doc, RecipeRegistryWrite write, bool create)
    {
        var steps = Steps(write);
        XmlNode? node = doc.DocumentElement;
        if (node?.Name != steps[0])
        {
            return null;
        }

        foreach (var step in steps.Skip(1))
        {
            var next = node!.SelectSingleNode(step);
            if (next is null)
            {
                if (!create)
                {
                    return null;
                }

                next = node.AppendChild(doc.CreateElement(step));
            }

            node = next;
        }

        return node;
    }

    private static List<(XmlNode Node, string Dir)> Entries(XmlNode? container, RecipeRegistryWrite write) =>
        container is null
            ? []
            : container.ChildNodes.OfType<XmlElement>()
                .Select(e => ((XmlNode)e, Norm(e.SelectSingleNode(write.UniqueBy!)?.InnerText)))
                .Where(e => e.Item2.Length > 0)
                .ToList();

    /// <summary>Папки игр, которые лаунчер уже помнит.</summary>
    internal static List<string> Read(string text, RecipeRegistryWrite write) =>
        Entries(Container(Load(text), write, create: false), write).Select(e => e.Dir).ToList();

    /// <summary>Вписать папки, которых в файле ещё нет. Ничего не добавили — тот же текст.</summary>
    internal static (string Text, List<string> Added) Insert(string text, RecipeRegistryWrite write, IEnumerable<string> dirs)
    {
        var doc = Load(text);
        var known = Entries(Container(doc, write, create: false), write).Select(e => e.Dir).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = dirs.Select(Norm).Where(d => Path.IsPathFullyQualified(d) && known.Add(d)).ToList();
        if (added.Count == 0)
        {
            return (text, added);
        }

        var container = Container(doc, write, create: true)
            ?? throw new XmlException($"корень файла не <{Steps(write)[0]}> — лаунчер сменил формат, не трогаю");
        foreach (var dir in added)
        {
            var fragment = doc.CreateDocumentFragment();
            fragment.InnerXml = Element(write, dir);
            container.AppendChild(fragment);
        }

        return (doc.OuterXml, added);
    }

    /// <summary>Убрать записи обо всех играх — так файл выглядит после отката (репетиция).</summary>
    internal static string RemoveAll(string text, RecipeRegistryWrite write)
    {
        var doc = Load(text);
        foreach (var (node, _) in Entries(Container(doc, write, create: false), write))
        {
            node.ParentNode!.RemoveChild(node);
        }

        return doc.OuterXml;
    }

    internal static string FilePath(RecipeRegistryWrite write) => Environment.ExpandEnvironmentVariables(write.File!);

    /// <summary>Открыт ли лаунчер: при выходе он перезапишет файл, и наша запись пропадёт.</summary>
    internal static bool LauncherRunning(LauncherRecipe recipe) =>
        (recipe.Launcher?.Exe ?? []).Any(exe =>
        {
            var found = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe));
            foreach (var process in found)
            {
                process.Dispose();
            }

            return found.Length > 0;
        });

    /// <summary>Вписать папки игр в файл лаунчера. null — готово, иначе почему нет.</summary>
    internal static string? Write(LauncherRecipe recipe, IReadOnlyCollection<string> dirs, bool apply, Func<LauncherRecipe, bool>? running = null)
    {
        if (FileWrite(recipe) is not { } write)
        {
            return $"рецепт «{recipe.Id}» не описывает запись в файл";
        }

        var path = FilePath(write);
        if (!Directory.Exists(Path.GetDirectoryName(path)))
        {
            return $"{recipe.Name} на этом ПК не стоит: нет папки {Path.GetDirectoryName(path)}";
        }

        try
        {
            var exists = File.Exists(path);
            if (!exists && write.Create is not { Length: > 0 })
            {
                return $"нет файла {path}: запустите {recipe.Name} один раз и повторите";
            }

            Encoding encoding = new UTF8Encoding(false);
            var text = exists ? ReadText(path, out encoding) : write.Create!;
            var (updated, added) = Insert(text, write, dirs);
            if (added.Count == 0 || !apply)
            {
                return null;
            }

            if ((running ?? LauncherRunning)(recipe))
            {
                return $"{recipe.Name} открыт: при выходе он сотрёт запись. Закройте его (и значок у часов) и повторите";
            }

            WriteText(path, updated, encoding);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            return $"{path}: {ex.Message}";
        }
    }

    internal static string ReadText(string path, out Encoding encoding)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes is [0xFF, 0xFE, ..])
        {
            encoding = new UnicodeEncoding(false, true);
            return encoding.GetString(bytes, 2, bytes.Length - 2);
        }

        var bom = bytes is [0xEF, 0xBB, 0xBF, ..];
        encoding = new UTF8Encoding(bom);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        }
        catch (DecoderFallbackException)
        {
            throw new IOException("файл не в UTF-8 — не трогаю");
        }
    }

    // Через временный файл: оборванная запись не оставит лаунчеру обрезанные настройки.
    internal static void WriteText(string path, string text, Encoding encoding)
    {
        var temp = path + ".cpl-tmp";
        try
        {
            File.WriteAllText(temp, text, encoding);
            if (File.Exists(path))
            {
                File.Replace(temp, path, null);
            }
            else
            {
                File.Move(temp, path);
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    // ── Клиент: то же самое при каждом старте ────────────────────────────────────

    internal const string ScriptPrefix = "Games-";

    internal static string ScriptName(LauncherRecipe recipe) => $"{ScriptPrefix}{recipe.Id}.ps1";

    private static string Quote(string? value) => "'" + (value ?? "").Replace("'", "''") + "'";

    internal static string ClientScript(LauncherRecipe recipe)
    {
        var write = FileWrite(recipe)!;
        var onDisk = recipe.Games!.OnDisk!;
        var names = string.Join(", ", recipe.Launcher!.Exe.Select(e => Quote(Path.GetFileNameWithoutExtension(e))));
        var skip = string.Join(", ", DiskGameScanner.SkipFolders.Select(Quote));
        return $"""
            param([string]$Roots)
            $ErrorActionPreference = 'SilentlyContinue'
            $Title = {Quote(recipe.Name)}
            $File = [Environment]::ExpandEnvironmentVariables({Quote(write.File)})
            $Processes = @({names})
            $Marker = {Quote(onDisk.Marker)}
            $MarkerText = {Quote(onDisk.MarkerContains)}
            $Steps = {Quote(write.AppendUnder!.Trim('/'))}.Split('/')
            $Element = {Quote(write.Element)}
            $Unique = {Quote(write.UniqueBy)}
            $Create = {Quote(write.Create)}
            $Skip = @({skip})

            """ + AutoPortableBuilder.ConfigTextFunctions + ClientBody;
    }

    private const string ClientBody = """
        function Get-Norm([string]$Dir) { return $Dir.Trim().Replace('/', '\').TrimEnd('\') }
        function Get-Folders([string]$Path) {
            try { $all = [IO.Directory]::GetDirectories($Path) } catch { return }
            foreach ($d in $all) {
                $n = [IO.Path]::GetFileName($d)
                if (-not $n.StartsWith('.') -and $Skip -notcontains $n) { $d }
            }
        }
        function Test-Game([string]$Dir) {
            $m = [IO.Path]::Combine($Dir, $Marker)
            if (-not [IO.File]::Exists($m)) { return $false }
            if ($MarkerText.Length -eq 0) { return $true }
            try {
                if ((New-Object IO.FileInfo $m).Length -ge 4194304) { return $false }
                return [IO.File]::ReadAllText($m).IndexOf($MarkerText, [StringComparison]::OrdinalIgnoreCase) -ge 0
            } catch { return $false }
        }

        # Лаунчера на этом ПК нет - вписывать некуда.
        if (-not [IO.Directory]::Exists([IO.Path]::GetDirectoryName($File))) { exit 0 }
        $exists = [IO.File]::Exists($File)
        if (-not $exists -and $Create.Length -eq 0) {
            Write-Host "  ${Title}: нет файла $File. Откройте лаунчер один раз в образе C:, тогда игры впишутся."
            exit 0
        }

        # Игры ищем на всех дисках, кроме системного: в корне и на уровень глубже (D:\Games\Игра).
        if ($Roots) { $disks = $Roots.Split(';') } else {
            $disks = [IO.DriveInfo]::GetDrives() | Where-Object {
                $_.DriveType -ne 'CDRom' -and $_.Name.TrimEnd('\') -ne $env:SystemDrive -and $_.IsReady
            } | ForEach-Object { $_.Name }
        }
        $games = New-Object Collections.Generic.List[string]
        foreach ($disk in $disks) {
            foreach ($first in Get-Folders $disk) {
                if (Test-Game $first) { $games.Add($first); continue }
                foreach ($second in Get-Folders $first) { if (Test-Game $second) { $games.Add($second) } }
            }
        }
        if ($games.Count -eq 0) { exit 0 }

        $text = if ($exists) { Read-Text $File } else { $script:Enc = New-Object Text.UTF8Encoding $false; $Create }
        if ($null -eq $text) { exit 0 }
        try {
            $doc = New-Object Xml.XmlDocument
            $doc.PreserveWhitespace = $true
            $doc.XmlResolver = $null
            $doc.LoadXml($text)
        } catch { Write-Host "  ${Title}: не разобрал $File, игры не вписал."; exit 0 }
        # get_Name(), а не .Name: у узла есть атрибут name, и PowerShell отдал бы его.
        if ($null -ne $doc.DocumentType -or $doc.DocumentElement.get_Name() -ne $Steps[0]) { exit 0 }

        $node = $doc.DocumentElement
        foreach ($step in ($Steps | Select-Object -Skip 1)) {
            $next = $node.SelectSingleNode($step)
            if ($null -eq $next) { $next = $node.AppendChild($doc.CreateElement($step)) }
            $node = $next
        }
        $known = @()
        foreach ($child in $node.ChildNodes) {
            if ($child.NodeType -ne 'Element') { continue }
            $value = $child.SelectSingleNode($Unique)
            if ($null -ne $value) { $known += Get-Norm $value.InnerText }
        }
        $added = 0
        foreach ($game in $games) {
            $dir = Get-Norm $game
            if ($known -contains $dir) { continue }
            $known += $dir
            $part = $doc.CreateDocumentFragment()
            $part.InnerXml = $Element.Replace('{dir}', [Security.SecurityElement]::Escape($dir))
            [void]$node.AppendChild($part)
            $added++
        }
        if ($added -eq 0) { exit 0 }

        # Открытый лаунчер при выходе перепишет файл и сотрёт запись.
        if (Get-Process -Name $Processes) {
            Write-Host "  $Title уже открыт и не видит игр: $added. Закройте его (и значок у часов) и запустите снова."
            exit 0
        }
        if ($exists) { Write-Text $File $doc.OuterXml } else {
            try { [IO.File]::WriteAllText($File, $doc.OuterXml, $script:Enc) } catch { }
        }
        exit 0
        """;

    /// <summary>Положить скрипт в пакет и позвать его из PortablePreRun.bat.</summary>
    internal static void AddToPackage(string portableRoot, LauncherRecipe recipe, Action<string> log)
    {
        var folder = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName);
        Directory.CreateDirectory(folder);
        // BOM обязателен: Windows PowerShell 5.1 без него читает скрипт в ANSI.
        File.WriteAllText(Path.Combine(folder, ScriptName(recipe)),
            ClientScript(recipe).Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(true));
        AutoPortableBuilder.UpsertPreRunBlock(portableRoot, "Games " + recipe.Id,
        [
            $"rem {recipe.Id}: tell the launcher about games found on the games disk (its own file on C: is rolled back).",
            $"powershell -NoProfile -ExecutionPolicy Bypass -File \"%~dp0{ScriptName(recipe)}\""
        ], log);
        log($"{recipe.Name}: Run.bat сам вписывает найденные на игровом диске игры в {Path.GetFileName(FileWrite(recipe)!.File)}.");
    }

    /// <summary>Рецепты, чьи игры этот пакет вписывает при старте.</summary>
    internal static List<LauncherRecipe> RecipesOfPackage(string portableRoot)
    {
        var folder = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName);
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, ScriptPrefix + "*.ps1")
                .Select(f => RecipeStore.Get(Path.GetFileNameWithoutExtension(f)[ScriptPrefix.Length..]))
                .Where(Supports).Select(r => r!).ToList()
            : [];
    }

    // ── Лёгкий пакет: лаунчер в образе, на игровом диске только запуск ───────────

    /// <summary>
    /// Пакет без ссылок и .reg для режима «только reg»: лаунчер остаётся на C: в образе, Run.bat
    /// вписывает ему игры с игрового диска и запускает.
    /// </summary>
    public static PackageBuildResult BuildLightPackage(LauncherRecipe recipe, string destination, string? launcherFolder, bool apply, Action<string> log)
    {
        if (!Supports(recipe))
        {
            throw new InvalidOperationException($"{recipe.Name}: рецепт не описывает, как вписать игру в файл лаунчера. Соберите обычный пакет (--auto-folder).");
        }

        var exe = FindExe(recipe, launcherFolder)
            ?? throw new InvalidOperationException($"{recipe.Name} на этом ПК не найден. Поставьте его или укажите папку: --source.");
        if (!string.Equals(PlatformGameScanner.ResolveThroughLinks(exe), exe, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{recipe.Name} уже живёт в пакете: {PlatformGameScanner.ResolveThroughLinks(exe)}. Лёгкий пакет нужен, только когда лаунчер стоит в образе C:.");
        }

        var root = Path.GetFullPath(destination).TrimEnd('\\');
        if (root.StartsWith(Path.GetPathRoot(Environment.SystemDirectory)!, StringComparison.OrdinalIgnoreCase))
        {
            log($"ВНИМАНИЕ: {root} на системном диске, откат сотрёт и пакет. Собирайте на игровой диск.");
        }

        var manifest = Path.Combine(root, ConfigStore.PortableDirectoryName, ConfigStore.ManifestFileName);
        if (File.Exists(manifest)
                ? ConfigStore.Load(manifest).Profiles.Any(p => p.AllLinks().Any() || p.AllRegistryFiles().Any())
                : Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
        {
            throw new InvalidOperationException($"{root} занята: там другой пакет или чужие файлы. Укажите пустую папку.");
        }

        Directory.CreateDirectory(root);
        var profile = new AppProfile { Name = recipe.Name, PortableRoot = "{configDir}", ConfigDirectory = root };
        profile.Batches.Add(new BatchRule
        {
            Name = recipe.Launcher!.Batch?.Name ?? recipe.Name,
            Path = @"{portableRoot}\Run.bat",
            TargetExe = exe,
            Arguments = recipe.Launcher.Batch?.Args ?? "%*",
            WorkingDirectory = Path.GetDirectoryName(exe)!
        });

        log($"Лёгкий пакет: {recipe.Name}. Лаунчер остаётся в {Path.GetDirectoryName(exe)}, ссылок и .reg нет.");
        AddToPackage(root, recipe, log);
        var config = ConfigStore.SavePackage(root, new PortableConfig { SchemaVersion = PortableConfig.CurrentSchemaVersion, Profiles = [profile] });
        if (apply && !PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log).Success)
        {
            throw new InvalidOperationException("Run.bat не записан. Подробности в журнале.");
        }

        PackageIntegrity.Write(root, log);
        return new PackageBuildResult(root, config, profile);
    }

    private static string? FindExe(LauncherRecipe recipe, string? folder)
    {
        var folders = folder is { Length: > 0 } ? [Path.GetFullPath(folder)] : AutoPortableBuilder.RecipeInstallDirs(recipe);
        return folders.SelectMany(dir => recipe.Launcher!.Exe.Select(exe => Path.Combine(dir, exe))).FirstOrDefault(File.Exists);
    }
}