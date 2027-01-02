using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace ClubPortableLinker;

// Обратимый «откат» лаунчера для проверки режима (LauncherCheck).
//
// Настоящий откат C: стирает всё, что лаунчер записал после установки. Здесь то же самое, но
// ничего не удаляется: папка или файл переименовываются рядом («X» → «X.cpl-check»), ключ реестра
// перед удалением целиком пишется в журнал. Переименование внутри тома мгновенное и не читает
// содержимое, а junction переименовывается сам, не трогая того, на что указывает.
//
// Журнал пишется ДО каждого шага: свет погас посреди проверки — следующий запуск (или
// --check-launcher --undo) возвращает всё на место. Повторный возврат безопасен.
public sealed class CheckJournal
{
    public string Launcher { get; set; } = "";
    public string Folder { get; set; } = "";
    public string StartedUtc { get; set; } = "";
    // Чья это ветка HKCU: под другой учёткой возврат записал бы её чужому пользователю.
    public string UserSid { get; set; } = "";
    // Реестр уже вернулся, не хватило только папки: повтор не должен откатить его ещё раз.
    public bool RegistryReturned { get; set; }
    // Папки и файлы, отложенные в сторону.
    public List<string> Moved { get; set; } = [];
    public List<SavedKey> Keys { get; set; } = [];
    public List<SavedValue> Values { get; set; } = [];
}

public sealed class SavedValue
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public int Kind { get; set; }
    public string? Text { get; set; }
    public List<string>? Lines { get; set; }
    public byte[]? Bytes { get; set; }
    public long Number { get; set; }
}

public sealed class SavedKey
{
    public string Key { get; set; } = "";
    public List<SavedValue> Values { get; set; } = [];
    public List<SavedKey> SubKeys { get; set; } = [];
    // Свои права ключа, если они не просто унаследованы.
    public string? Sddl { get; set; }
}

public sealed class CheckRollback
{
    public const string AsideSuffix = ".cpl-check";
    private const string FreshSuffix = ".cpl-check-new";

    private readonly string journalPath;
    private readonly Action<string> log;
    // Возврат после обрыва, а не в конце той же проверки.
    private bool late;

    public CheckJournal Journal { get; }

    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ClubPortableLinker", "launcher-check");

    public CheckRollback(string root, CheckJournal journal, Action<string> log)
    {
        this.log = log;
        Journal = journal;
        Directory.CreateDirectory(root);
        journalPath = Path.Combine(root, "journal.json");
        if (journal.UserSid.Length == 0)
        {
            journal.UserSid = CurrentSid();
        }
    }

    private static string CurrentSid()
    {
        using var user = WindowsIdentity.GetCurrent();
        return user.User?.Value ?? "";
    }

    /// <summary>
    /// Одна проверка на машину: вторая приняла бы живой журнал первой за обрыв. null — уже идёт.
    /// Файл, а не mutex: он освобождается сам, если процесс убили, и виден из любой учётной записи.
    /// </summary>
    public static IDisposable? TryLock(string root)
    {
        Directory.CreateDirectory(root);
        try
        {
            return new FileStream(Path.Combine(root, "check.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Имя лаунчера, проверка которого оборвалась и ждёт возврата. null — всё чисто или проверка ещё идёт.</summary>
    public static string? Interrupted(string root)
    {
        if (!File.Exists(Path.Combine(root, "journal.json")))
        {
            return null;
        }

        using var gate = TryLock(root);
        return gate is null ? null : Pending(root, _ => { })?.Journal.Launcher;
    }

    /// <summary>Нет ли на машине оборванной проверки.</summary>
    public static bool IsClean() => !File.Exists(Path.Combine(DefaultRoot, "journal.json"));

    /// <summary>Незаконченная проверка (процесс убили, свет погас). null — всё чисто.</summary>
    public static CheckRollback? Pending(string root, Action<string> log)
    {
        var path = Path.Combine(root, "journal.json");
        if (!File.Exists(path))
        {
            return null;
        }

        // Битый журнал молча не пропускаем: по нему возвращаются данные лаунчера.
        var journal = JsonSerializer.Deserialize<CheckJournal>(File.ReadAllText(path))
            ?? throw new InvalidOperationException("Журнал проверки пустой: " + path);
        return new CheckRollback(root, journal, log) { late = true };
    }

    private void Save()
    {
        var temp = journalPath + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(stream, Journal, new JsonSerializerOptions { WriteIndented = true });
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, journalPath, overwrite: true);
    }

    // ---- отложить ----

    public void SetAside(string path)
    {
        path = path.TrimEnd('\\');
        if (!Exists(path))
        {
            return;
        }

        if (Exists(path + AsideSuffix))
        {
            throw new InvalidOperationException($"Рядом уже лежит {path + AsideSuffix} от прошлой проверки. Сначала верни его: --check-launcher --undo.");
        }

        Journal.Moved.Add(path);
        Save();
        try
        {
            Rename(path, path + AsideSuffix);
        }
        catch (Exception ex)
        {
            var holders = string.Join(", ", LockingProcesses.FindForFolder(path).Select(p => p.Name).Distinct());
            throw new InvalidOperationException(holders.Length > 0
                ? $"папку {path} держит {holders}. Закрой и повтори проверку"
                : $"не удалось отложить {path}: {ex.Message}", ex);
        }

        log($"  отложено: {path}");
    }

    public void RemoveKey(string key)
    {
        if (RegistryTree.Read(key) is not { } saved)
        {
            return;
        }

        // Ветку, которую Windows не даст удалить, нельзя и вернуть: возврат завис бы навсегда.
        RegistryTree.EnsureDeletable(key);

        Journal.Keys.Add(saved);
        Save();
        RegistryTree.Delete(key);
        log($"  ветка снята: {key}");
    }

    public void RemoveValue(string key, string name)
    {
        if (RegistryTree.ReadValue(key, name) is not { } saved)
        {
            return;
        }

        Journal.Values.Add(saved);
        Save();
        RegistryTree.DeleteValue(key, name);
        log($"  значение снято: {key} [{name}]");
    }

    // ---- вернуть часть (этапы «реестр» и «файлы») ----

    public void PutBackRegistry(IReadOnlyCollection<string> keys, IReadOnlyCollection<(string Key, string Name)> values)
    {
        foreach (var saved in Journal.Keys.Where(k => keys.Contains(k.Key, StringComparer.OrdinalIgnoreCase)))
        {
            RegistryTree.Write(saved);
            log($"  вернул ветку: {saved.Key}");
        }

        foreach (var saved in Journal.Values.Where(v => values.Any(x =>
                     x.Key.Equals(v.Key, StringComparison.OrdinalIgnoreCase) && x.Name.Equals(v.Name, StringComparison.OrdinalIgnoreCase))))
        {
            RegistryTree.WriteValue(saved);
            log($"  вернул значение: {saved.Key} [{saved.Name}]");
        }
    }

    /// <summary>Вернуть копию одного файла из отложенного на прежнее место.</summary>
    public void PutBackCopy(string originalPath)
    {
        var aside = AsidePathOf(originalPath);
        if (aside is null || !File.Exists(aside))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        File.Copy(aside, originalPath, overwrite: true);
        log($"  вернул файл: {originalPath}");
    }

    // Где сейчас лежит отложенный файл: он сам отложен или внутри отложенной папки.
    internal string? AsidePathOf(string originalPath)
    {
        foreach (var moved in Journal.Moved)
        {
            if (originalPath.Equals(moved, StringComparison.OrdinalIgnoreCase))
            {
                return moved + AsideSuffix;
            }

            if (originalPath.StartsWith(moved + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return moved + AsideSuffix + originalPath[moved.Length..];
            }
        }

        return null;
    }

    // ---- вернуть всё ----

    /// <summary>Вернуть машину как было. false — что-то занято: журнал остаётся, возврат можно повторить.</summary>
    public bool Restore()
    {
        if (Journal.Keys.Any(k => RegistryTree.IsUserKey(k.Key)) || Journal.Values.Any(v => RegistryTree.IsUserKey(v.Key)))
        {
            if (Journal.UserSid != CurrentSid())
            {
                log("  Проверку начинал другой пользователь Windows. Войди под ним и повтори: --check-launcher --undo");
                return false;
            }
        }

        var ok = true;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        foreach (var path in Journal.Moved)
        {
            var aside = path + AsideSuffix;
            try
            {
                if (Exists(aside))
                {
                    // Созданное за время проверки сперва отходит в сторону и удаляется только
                    // после того, как настоящее вернулось: ни в один момент данных не ноль.
                    if (Exists(path))
                    {
                        DropFresh(path, stamp + "-0");
                        Rename(path, path + FreshSuffix);
                    }

                    Rename(aside, path);
                    log($"  вернул: {path}");
                }
            }
            catch (Exception ex)
            {
                ok = false;
                log($"  НЕ ВЕРНУЛ: {path} — {ex.Message}. Данные целы, лежат в {aside}");
                continue;
            }

            try
            {
                DropFresh(path, stamp);
            }
            catch (Exception ex)
            {
                log($"  след проверки не удалён (не мешает): {path + FreshSuffix} — {ex.Message}");
            }
        }

        if (!Journal.RegistryReturned)
        {
            var registryOk = RestoreRegistry(stamp);
            ok &= registryOk;
            Journal.RegistryReturned = registryOk;
        }

        if (ok)
        {
            File.Delete(journalPath);
        }
        else
        {
            Save();
            log($"  Возврат не закончен. Закрой лаунчер и повтори: --check-launcher --undo (журнал: {journalPath})");
        }

        return ok;
    }

    // Созданное лаунчером за время проверки. Сразу после проверки это мусор. После обрыва человек мог
    // пользоваться лаунчером неделю, и там его новые данные: не удаляем, а оставляем рядом с датой.
    private void DropFresh(string path, string stamp)
    {
        var fresh = path + FreshSuffix;
        if (!Exists(fresh))
        {
            return;
        }

        if (!late)
        {
            DeleteAny(fresh);
            return;
        }

        Rename(fresh, fresh + "-" + stamp);
        log($"  новое после обрыва сохранил: {fresh}-{stamp}. Не нужно — удали.");
    }

    private bool RestoreRegistry(string stamp)
    {
        var ok = true;
        if (late && Journal.Keys.Count > 0)
        {
            try
            {
                var now = Journal.Keys.Select(k => RegistryTree.Read(k.Key)).OfType<SavedKey>().ToList();
                if (now.Count > 0)
                {
                    var copy = Path.Combine(Path.GetDirectoryName(journalPath)!, $"registry-before-undo-{stamp}.json");
                    File.WriteAllText(copy, JsonSerializer.Serialize(now, new JsonSerializerOptions { WriteIndented = true }));
                    log($"  реестр, каким он был до возврата, сохранил: {copy}");
                }
            }
            catch (Exception ex)
            {
                log($"  реестр не возвращаю: не сохранилась копия нынешнего — {ex.Message}");
                return false;
            }
        }

        // Сначала снять всё, потом записать всё: ветка игры лежит внутри ветки лаунчера и сохранена
        // отдельно. По одной («снял-записал») корень стёр бы только что вернувшуюся игру.
        foreach (var saved in Journal.Keys)
        {
            try
            {
                RegistryTree.Delete(saved.Key);
            }
            catch (Exception ex)
            {
                ok = false;
                log($"  след проверки в реестре не снят: {saved.Key} — {ex.Message}");
            }
        }

        foreach (var saved in Journal.Keys)
        {
            try
            {
                RegistryTree.Write(saved);
                log($"  ветка вернулась: {saved.Key}");
            }
            catch (Exception ex)
            {
                ok = false;
                log($"  ВЕТКА НЕ ВЕРНУЛАСЬ: {saved.Key} — {ex.Message}");
            }
        }

        foreach (var saved in Journal.Values)
        {
            try
            {
                RegistryTree.WriteValue(saved);
            }
            catch (Exception ex)
            {
                ok = false;
                log($"  ЗНАЧЕНИЕ НЕ ВЕРНУЛОСЬ: {saved.Key} [{saved.Name}] — {ex.Message}");
            }
        }

        // Windows пишет реестр на диск с задержкой. Журнал удаляем только после записи.
        if (ok && Journal.Keys.Count + Journal.Values.Count > 0 && !RegistryTree.Flush())
        {
            ok = false;
            log("  реестр не записался на диск");
        }

        return ok;
    }

    private static bool Exists(string path) => Directory.Exists(path) || File.Exists(path) || new DirectoryInfo(path).LinkTarget is not null;

    // Лаунчер мог закрыться секунду назад, а антивирус ещё держит файл — ждём недолго.
    private static void Rename(string from, string to)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(from))
                {
                    File.Move(from, to);
                }
                else
                {
                    Directory.Move(from, to);
                }

                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is (IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(500);
            }
        }
    }

    // Рекурсивное удаление .NET ссылку снимает, а внутрь неё не заходит.
    private static void DeleteAny(string path)
    {
        if (File.Exists(path))
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        else if (Directory.Exists(path))
        {
            if (new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                Directory.Delete(path);
                return;
            }

            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions
                     { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                if (file.IsReadOnly)
                {
                    file.IsReadOnly = false;
                }
            }

            Directory.Delete(path, recursive: true);
        }
    }
}

// Ветка реестра целиком: прочитать со всеми типами значений и записать обратно один в один.
internal static class RegistryTree
{
    internal static (RegistryKey Hive, string Sub) Split(string key)
    {
        var slash = key.IndexOf('\\');
        var hive = slash < 0 ? key : key[..slash];
        var sub = slash < 0 ? "" : key[(slash + 1)..].TrimEnd('\\');
        // Голый куст или SOFTWARE целиком не читаем и не удаляем никогда.
        if (sub.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length < 2)
        {
            throw new InvalidOperationException("Слишком широкая ветка реестра: " + key);
        }

        return hive.ToUpperInvariant() switch
        {
            "HKEY_CURRENT_USER" => (Registry.CurrentUser, sub),
            "HKEY_LOCAL_MACHINE" => (Registry.LocalMachine, sub),
            _ => throw new InvalidOperationException("Куст не поддерживается: " + key)
        };
    }

    internal static SavedKey? Read(string key)
    {
        var (hive, sub) = Split(key);
        using var opened = hive.OpenSubKey(sub);
        return opened is null ? null : Read(opened, key);
    }

    private static SavedKey Read(RegistryKey opened, string key)
    {
        var saved = new SavedKey { Key = key, Sddl = OwnRights(opened) };
        foreach (var name in opened.GetValueNames())
        {
            saved.Values.Add(ReadValue(opened, key, name));
        }

        foreach (var name in opened.GetSubKeyNames())
        {
            // Нет доступа к подключу — исключение: удалять то, что не сохранили, нельзя.
            using var child = opened.OpenSubKey(name)
                ?? throw new InvalidOperationException($"Не читается {key}\\{name}");
            saved.SubKeys.Add(Read(child, key + "\\" + name));
        }

        return saved;
    }

    internal static SavedValue? ReadValue(string key, string name)
    {
        var (hive, sub) = Split(key);
        using var opened = hive.OpenSubKey(sub);
        return opened?.GetValue(name) is null ? null : ReadValue(opened, key, name);
    }

    private static SavedValue ReadValue(RegistryKey opened, string key, string name)
    {
        var kind = opened.GetValueKind(name);
        var data = opened.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        var saved = new SavedValue { Key = key, Name = name, Kind = (int)kind };
        switch (data)
        {
            case string text when WellFormed(text): saved.Text = text; break;
            case string[] lines when lines.All(WellFormed): saved.Lines = [.. lines]; break;
            case int number: saved.Number = number; break;
            case long number: saved.Number = number; break;
            // Число неправильной длины .NET отдаёт байтами, а назад числом их не запишет.
            case byte[] bytes when kind is not (RegistryValueKind.DWord or RegistryValueKind.QWord): saved.Bytes = bytes; break;
            default:
                // REG_LINK, REG_RESOURCE_LIST и подобное .NET назад не запишет — не трогаем.
                throw new InvalidOperationException($"Значение неизвестного типа: {key} [{name}]");
        }

        return saved;
    }

    // Обрывок суррогатной пары JSON молча заменил бы на «?».
    private static bool WellFormed(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string? OwnRights(RegistryKey opened)
    {
        try
        {
            var rights = opened.GetAccessControl(AccessControlSections.Access);
            return rights.AreAccessRulesProtected || rights.GetAccessRules(true, false, typeof(SecurityIdentifier)).Count > 0
                ? rights.GetSecurityDescriptorSddlForm(AccessControlSections.Access)
                : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new InvalidOperationException($"Не читаются права ветки {opened.Name}", ex);
        }
    }

    internal static bool IsUserKey(string key) => key.StartsWith("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase);

    // Удаление дерева идёт по одному ключу: отказ на середине оставил бы ветку полуснятой.
    internal static void EnsureDeletable(string key)
    {
        var (hive, sub) = Split(key);
        void Check(string path)
        {
            try
            {
                using var opened = hive.OpenSubKey(path, RegistryKeyPermissionCheck.ReadWriteSubTree,
                    RegistryRights.Delete | RegistryRights.ReadKey | RegistryRights.WriteKey);
                foreach (var child in opened?.GetSubKeyNames() ?? [])
                {
                    Check(path + "\\" + child);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
            {
                throw new InvalidOperationException($"ветка {hive.Name}\\{path} защищена, временно снять её нельзя", ex);
            }
        }

        Check(sub);
    }

    [DllImport("advapi32.dll")]
    private static extern int RegFlushKey(SafeRegistryHandle key);

    // RegistryKey.Flush молчит, если писали через другой объект, поэтому напрямую.
    internal static bool Flush()
    {
        using var user = Registry.CurrentUser.OpenSubKey("SOFTWARE");
        using var machine = Registry.LocalMachine.OpenSubKey("SOFTWARE");
        return (user is null || RegFlushKey(user.Handle) == 0) && (machine is null || RegFlushKey(machine.Handle) == 0);
    }

    internal static void Write(SavedKey saved)
    {
        var (hive, sub) = Split(saved.Key);
        using (var opened = hive.CreateSubKey(sub, writable: true))
        {
            foreach (var value in saved.Values)
            {
                Put(opened, value);
            }
        }

        foreach (var child in saved.SubKeys)
        {
            Write(child);
        }

        // Права — последними: с ними в ключ уже могло бы не записаться.
        if (saved.Sddl is { Length: > 0 } sddl)
        {
            using var opened = hive.OpenSubKey(sub, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ChangePermissions | RegistryRights.ReadKey);
            var rights = new RegistrySecurity();
            rights.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
            opened?.SetAccessControl(rights);
        }
    }

    internal static void WriteValue(SavedValue value)
    {
        var (hive, sub) = Split(value.Key);
        using var opened = hive.CreateSubKey(sub, writable: true);
        Put(opened, value);
    }

    private static void Put(RegistryKey opened, SavedValue value)
    {
        var kind = (RegistryValueKind)value.Kind;
        object data = kind switch
        {
            RegistryValueKind.DWord => unchecked((int)value.Number),
            RegistryValueKind.QWord => value.Number,
            RegistryValueKind.MultiString => (value.Lines ?? []).ToArray(),
            RegistryValueKind.String or RegistryValueKind.ExpandString => value.Text ?? "",
            _ => value.Bytes ?? []
        };
        opened.SetValue(value.Name, data, kind);
    }

    internal static void Delete(string key)
    {
        var (hive, sub) = Split(key);
        hive.DeleteSubKeyTree(sub, throwOnMissingSubKey: false);
    }

    internal static void DeleteValue(string key, string name)
    {
        var (hive, sub) = Split(key);
        using var opened = hive.OpenSubKey(sub, writable: true);
        opened?.DeleteValue(name, throwOnMissingValue: false);
    }
}

// Где в состоянии лаунчера записан путь к игре. По содержимому, а не по имени файла: формат
// незнакомого лаунчера заранее неизвестен (json, xml, ini, sqlite, свой бинарный).
internal static class PathMentions
{
    private const int MaxFile = 32 * 1024 * 1024;

    // Журналы путь к игре упоминают, но игру лаунчер берёт не оттуда.
    internal static bool IsNoise(string file) =>
        Regex.IsMatch(file, @"(\.log(\.\d+)?|\.dmp|\.etl|\.exe|\.dll|\.pak|\.sys|\.msi)$|\\(logs?|crash(es|pad|dumps)?|cache|code cache|gpucache|shadercache|webcache[^\\]*)\\", RegexOptions.IgnoreCase);

    internal static IEnumerable<string> Files(string pathOrFolder)
    {
        if (File.Exists(pathOrFolder))
        {
            return [pathOrFolder];
        }

        if (!Directory.Exists(pathOrFolder))
        {
            return [];
        }

        // Корень может быть ссылкой (данные уже в пакете), внутренние ссылки не обходим.
        return Directory.EnumerateFiles(pathOrFolder, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 12
        });
    }

    internal static byte[]? ReadShared(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is 0 or > MaxFile)
            {
                return null;
            }

            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            return data;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> Spellings(string folder)
    {
        var plain = folder.TrimEnd('\\');
        yield return plain;
        yield return plain.Replace(@"\", @"\\");
        yield return plain.Replace('\\', '/');
        yield return plain.Replace(@"\", @"\/");
    }

    /// <summary>Есть ли в байтах путь к папке (UTF-8 или UTF-16, с любыми слешами).</summary>
    internal static bool Contains(byte[] data, string folder)
    {
        // Latin1 — байт в символ: ищем подстроку сразу в тексте и в бинарнике.
        var text = Encoding.Latin1.GetString(data);
        foreach (var spelling in Spellings(folder))
        {
            foreach (var encoding in new Encoding[] { Encoding.UTF8, Encoding.Unicode })
            {
                var needle = Encoding.Latin1.GetString(encoding.GetBytes(spelling));
                for (var at = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase); at >= 0;
                     at = text.IndexOf(needle, at + 1, StringComparison.OrdinalIgnoreCase))
                {
                    var next = at + needle.Length;
                    // «D:\Games\WoT» не должен находиться в «D:\Games\WoT_EU».
                    if (next >= text.Length || !(char.IsAsciiLetterOrDigit(text[next]) || text[next] is '_' or '-' or ' ' or '.'))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    internal static bool Contains(string text, string folder) => Contains(Encoding.UTF8.GetBytes(text), folder);

    private static readonly Regex AnyPath = new(
        @"(?<![A-Za-z])[A-Za-z]:(?:\\\\|\\/|\\|/)[^""'<>|*?\x00-\x1F]{1,240}", RegexOptions.Compiled);

    /// <summary>Все пути Windows из байтов файла.</summary>
    internal static IEnumerable<string> Paths(byte[] data)
    {
        var texts = new List<string> { Encoding.UTF8.GetString(data) };
        if (Array.IndexOf(data, (byte)0) >= 0)
        {
            texts.Add(Encoding.Unicode.GetString(data));
        }

        foreach (Match match in texts.SelectMany(t => AnyPath.Matches(t)))
        {
            yield return match.Value.Replace(@"\/", @"\").Replace(@"\\", @"\").Replace('/', '\\').TrimEnd('\\', ' ', ',', ';');
        }
    }
}