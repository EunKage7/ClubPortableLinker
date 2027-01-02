using System.Text;

namespace ClubPortableLinker;

// Вход, который программа держит в диспетчере учётных данных Windows (новый Epic), а не в своей папке.
// Папки и реестр пакет возвращает, а такая запись после отката C: пропадает, и программа просит войти.
//
// .portable\Login.ps1 (зовёт Run.bat перед запуском): записи нет, а в пакете она сохранена — вернуть.
// Потом, пока программа открыта, скрытый помощник сохраняет запись, как только та меняется: Stop.bat
// перед перезагрузкой никто не нажимает, а ключ входа программа может менять при каждом запуске.
// Человек вышел из аккаунта — сохранённое удаляется, иначе после отката вошёл бы следующий.
//
// Файл лежит в Data\.settings (в «ZIP без входа» не попадает) и зашифрован DPAPI: прочитать его может
// только тот же пользователь той же Windows. Не расшифровался — молчим, программа спросит вход сама.
internal static class PackageCredentials
{
    internal const string ScriptName = "Login.ps1";

    /// <summary>Рецепт программы из пакета, чей вход лежит в диспетчере учётных данных.</summary>
    private static LauncherRecipe? Recipe(AppProfile profile)
    {
        var exes = profile.AllBatches().Select(b => Path.GetFileName(PathTokens.Expand(b.TargetExe ?? "", profile))).ToList();
        return RecipeStore.All.FirstOrDefault(r => r.Credentials.Count > 0 && r.Launcher is { } l && l.Exe.Any(e => exes.Contains(e, StringComparer.OrdinalIgnoreCase)));
    }

    internal static bool Needed(AppProfile profile) => Recipe(profile) is not null;

    internal static void Write(AppProfile profile, string portableRoot)
    {
        var script = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, ScriptName);
        if (Recipe(profile) is not { } recipe)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        // PowerShell 5.1 без BOM читает русский текст в кодировке системы.
        File.WriteAllText(script, BuildScript(recipe.Credentials, recipe.Launcher!.Exe), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        PackageIntegrity.RefreshEntry(portableRoot, script, add: true);
    }

    internal static string BuildScript(IEnumerable<string> targets, IEnumerable<string> exes)
    {
        static string List(IEnumerable<string> items) => "@(" + string.Join(", ", items.Select(i => "'" + i.Replace("'", "''") + "'")) + ")";
        return Script
            .Replace("<<TARGETS>>", List(targets))
            .Replace("<<EXES>>", List(exes.Select(e => Path.GetFileNameWithoutExtension(e))))
            .Replace("<<FOLDER>>", $@"{PackageLayout.DataFolder}\{PackageRegistrySettings.FolderName}")
            .ReplaceLineEndings("\r\n");
    }

    // Содержимое записи никуда не выводится: ни на экран, ни в журнал.
    private const string Script = """
        # Служебное: вход программы из диспетчера учётных данных Windows. Зовёт Run.bat.
        # start - вернуть запись, если её нет, и оставить помощника; watch - помощник, сохраняет её в пакет.
        param([string]$Do)
        $ErrorActionPreference = 'Stop'
        $targets = <<TARGETS>>
        $exes = <<EXES>>
        $data = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', '<<FOLDER>>'))
        $who = $env:COMPUTERNAME + '-' + [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        function FileOf($i) { [IO.Path]::Combine($data, "login-$who-$i.dat") }

        function Load {
            Add-Type -AssemblyName System.Security
            Add-Type -TypeDefinition @'
        using System;
        using System.IO;
        using System.Runtime.InteropServices;
        public static class CplLogin {
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            struct Cred { public int Flags, Type; public string Target, Comment; public long Written; public int Size; public IntPtr Blob; public int Persist, Count; public IntPtr Attributes; public string Alias, User; }
            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredReadW(string target, int type, int flags, out IntPtr cred);
            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredWriteW(ref Cred cred, int flags);
            [DllImport("advapi32.dll")] static extern void CredFree(IntPtr cred);
            // null - записи нет. written меняется при каждой перезаписи.
            public static byte[] Read(string target, out long written) {
                IntPtr p; written = 0;
                if (!CredReadW(target, 1, 0, out p)) {
                    if (Marshal.GetLastWin32Error() == 1168) return null;
                    throw new System.ComponentModel.Win32Exception();
                }
                try {
                    var c = (Cred)Marshal.PtrToStructure(p, typeof(Cred));
                    var blob = new byte[c.Size];
                    if (c.Size > 0) Marshal.Copy(c.Blob, blob, 0, c.Size);
                    written = c.Written;
                    var m = new MemoryStream(); var w = new BinaryWriter(m);
                    w.Write(c.Persist); w.Write(c.User ?? ""); w.Write(c.Comment ?? ""); w.Write(blob.Length); w.Write(blob); w.Flush();
                    return m.ToArray();
                } finally { CredFree(p); }
            }
            public static void Write(string target, byte[] saved) {
                var r = new BinaryReader(new MemoryStream(saved));
                var c = new Cred { Type = 1, Target = target, Persist = r.ReadInt32() };
                var user = r.ReadString(); var comment = r.ReadString();
                c.User = user.Length > 0 ? user : null; c.Comment = comment.Length > 0 ? comment : null;
                c.Size = r.ReadInt32();
                var blob = r.ReadBytes(c.Size);
                c.Blob = Marshal.AllocHGlobal(Math.Max(1, blob.Length));
                try {
                    Marshal.Copy(blob, 0, c.Blob, blob.Length);
                    if (!CredWriteW(ref c, 0)) throw new System.ComponentModel.Win32Exception();
                } finally { Marshal.FreeHGlobal(c.Blob); }
            }
        }
        '@
        }

        if ($Do -eq 'start') {
            try {
                if (@(0..($targets.Count - 1) | Where-Object { [IO.File]::Exists((FileOf $_)) }).Count -gt 0) {
                    Load
                    for ($i = 0; $i -lt $targets.Count; $i++) {
                        $file = FileOf $i; $at = 0L
                        if (-not [IO.File]::Exists($file)) { continue }
                        # Запись в Windows есть - она свежее сохранённой, не трогаем.
                        if ($null -ne [CplLogin]::Read($targets[$i], [ref]$at)) { continue }
                        [CplLogin]::Write($targets[$i], [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($file), $null, 'CurrentUser'))
                        Write-Host '  Вход в аккаунт вернулся из пакета.'
                    }
                }
            } catch { }   # другой ПК или пользователь: программа спросит вход сама
            try { Start-Process "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -WindowStyle Hidden -WorkingDirectory "$env:SystemRoot\System32" -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" watch" } catch { }
            exit 0
        }

        if ($Do -ne 'watch') { exit 1 }
        $mutex = New-Object Threading.Mutex($false, "Local\cpl-login-$($exes[0])")
        try { if (-not $mutex.WaitOne(10000)) { exit 0 } } catch { }   # помощник уже работает
        Load
        $session = (Get-Process -Id $PID).SessionId
        $saved = @{}; $missing = @{}

        function Keep {
            for ($i = 0; $i -lt $targets.Count; $i++) {
                try {
                    $at = 0L; $file = FileOf $i
                    $now = [CplLogin]::Read($targets[$i], [ref]$at)
                    if ($null -eq $now) {
                        # Была и пропала дважды подряд - человек вышел из аккаунта.
                        if ($saved.ContainsKey($i)) { $missing[$i]++; if ($missing[$i] -ge 2) { [IO.File]::Delete($file); $saved.Remove($i) } }
                        continue
                    }
                    $missing[$i] = 0
                    if ($saved[$i] -eq $at) { continue }
                    if (-not [IO.Directory]::Exists([IO.Path]::GetDirectoryName($data))) { continue }   # пакет унесли или диск отключён
                    [void][IO.Directory]::CreateDirectory($data)
                    [IO.File]::WriteAllBytes("$file.new", [Security.Cryptography.ProtectedData]::Protect($now, $null, 'CurrentUser'))
                    if ([IO.File]::Exists($file)) { [IO.File]::Replace("$file.new", $file, [NullString]::Value) } else { [IO.File]::Move("$file.new", $file) }
                    $saved[$i] = $at
                } catch { }   # диск занят или отключён: попробуем в следующий раз
            }
        }
        function Running { @(Get-Process -Name $exes -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $session }).Count -gt 0 }

        for ($n = 0; $n -lt 60 -and -not (Running); $n++) { Start-Sleep 2 }
        while (Running) { Keep; Start-Sleep 5 }
        Keep; Start-Sleep 2; Keep
        exit 0

        """;
}
