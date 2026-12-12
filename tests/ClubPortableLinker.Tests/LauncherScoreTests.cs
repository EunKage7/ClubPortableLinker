using ClubPortableLinker;
using Xunit;
using Xunit.Abstractions;

namespace ClubPortableLinker.Tests;

// Оценщик главного exe смотрит на сегменты пути только НИЖЕ корня сканирования.
// Раньше предки корня портили оценку: «...\Downloads\App» отсекался как «папка загрузок»,
// «D:\Games\2077\...» штрафовался как «версионная папка» — и Run.bat не создавался.
public sealed class LauncherScoreTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cpl-score-" + Guid.NewGuid().ToString("N")[..8]);

    private string MakeExe(params string[] parts)
    {
        var path = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Минимальный «оконный» PE: MZ, e_lfanew=0x40, PE\0\0, Subsystem=2 (GUI).
        var bytes = new byte[0x40 + 4 + 20 + 96];
        bytes[0] = (byte)'M'; bytes[1] = (byte)'Z';
        BitConverter.GetBytes(0x40).CopyTo(bytes, 0x3C);
        BitConverter.GetBytes(0x00004550u).CopyTo(bytes, 0x40);
        BitConverter.GetBytes((ushort)2).CopyTo(bytes, 0x40 + 4 + 20 + 68);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void AncestorDownloadsFolder_DoesNotRejectExe()
    {
        var exe = MakeExe("Downloads", "SweepApp", "SweepApp.exe");
        var scanRoot = Path.Combine(_root, "Downloads", "SweepApp");
        var tokens = AutoPortableBuilder.BuildTokens("SweepApp", scanRoot);
        output.WriteLine("tokens: " + string.Join(", ", tokens));

        var withRoot = AutoPortableBuilder.ScoreLauncher(exe, tokens, scanRoot);
        var noRoot = AutoPortableBuilder.ScoreLauncher(exe, tokens);
        output.WriteLine($"score: с корнем {withRoot}, без корня {noRoot}");

        Assert.True(withRoot > 0);
        Assert.True(noRoot < 0); // старое поведение: «папка загрузок» по предку
    }

    [Fact]
    public void AncestorNumericFolder_IsNotVersionPenalty()
    {
        var exe = MakeExe("2077", "SweepApp", "SweepApp.exe");
        var scanRoot = Path.Combine(_root, "2077", "SweepApp");
        var tokens = AutoPortableBuilder.BuildTokens("SweepApp", scanRoot);

        Assert.True(AutoPortableBuilder.ScoreLauncher(exe, tokens, scanRoot)
            > AutoPortableBuilder.ScoreLauncher(exe, tokens));
    }

    [Fact]
    public void VersionFolderBelowRoot_StillPenalized()
    {
        var stable = MakeExe("App", "SweepApp.exe");
        var patched = MakeExe("App", "patch", "13225", "SweepApp.exe");
        var scanRoot = Path.Combine(_root, "App");
        var tokens = AutoPortableBuilder.BuildTokens("SweepApp", scanRoot);

        Assert.True(AutoPortableBuilder.ScoreLauncher(stable, tokens, scanRoot)
            > AutoPortableBuilder.ScoreLauncher(patched, tokens, scanRoot));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }
}
