using System.Diagnostics;

namespace ClubPortableLinker.Tests;

// Работающий линкер нельзя подменить новым exe: старый процесс терял свои библиотеки и зависал без окна.
public class SelfGuardTests
{
    [Fact]
    public void HeldExe_CannotBeSwapped_ButStillReadsAndRuns()
    {
        var dir = Directory.CreateTempSubdirectory("cpl-guard-").FullName;
        try
        {
            var exe = Path.Combine(dir, "app.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), exe);
            using (var hold = SelfGuard.Hold(exe))
            {
                Assert.NotNull(hold);
                Assert.ThrowsAny<IOException>(() => File.Move(exe, exe + ".old"));
                Assert.ThrowsAny<IOException>(() => File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), exe, overwrite: true));
                Assert.NotEmpty(File.ReadAllBytes(exe));
                using var second = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
                Assert.True(second.WaitForExit(10000));
                Assert.Equal(0, second.ExitCode);
            }

            File.Move(exe, exe + ".old");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Hold_MissingFile_DoesNotThrow()
    {
        Assert.Null(SelfGuard.Hold(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe")));
        Assert.Null(SelfGuard.Hold(null));
    }

    [Fact]
    public void ErrorText_IsNeverEmpty()
    {
        Assert.Contains("System.Diagnostics.Tracing", SelfGuard.Describe(new FileNotFoundException("", "System.Diagnostics.Tracing, Version=10.0.0.0")));
        Assert.Equal(nameof(InvalidOperationException), SelfGuard.Describe(new InvalidOperationException("")));
        Assert.Equal("текст", SelfGuard.Describe(new InvalidOperationException("текст")));
    }
}
