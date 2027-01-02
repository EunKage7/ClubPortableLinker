using System.Text;
using System.Text.RegularExpressions;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Аудит 20.12: два robocopy в сгенерированных батниках шли без /XJ — :absorb в Run.bat
// (/MOVE!) и перенос ресурсов в PreRun RAGE MP. Без /XJ robocopy заходит внутрь вложенной
// junction (соседний пакет, библиотека игр на D:) и копирует/стирает чужие данные.
public class RobocopyJunctionTests
{
    private static readonly Regex Robocopy = new(@"^\s*robocopy\b.*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private static void AssertEveryRobocopyHasXj(string script)
    {
        var calls = Robocopy.Matches(script).Select(m => m.Value).ToList();
        Assert.NotEmpty(calls);
        Assert.All(calls, call => Assert.Contains(" /XJ", call, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RunBat_absorb_does_not_follow_junctions()
    {
        var root = Directory.CreateTempSubdirectory("cpl-xj-absorb-").FullName;
        try
        {
            var target = Path.Combine(root, "Data", "Program Files", "Test");
            var profile = new AppProfile
            {
                Name = "Test", PortableRoot = root, ConfigDirectory = root,
                Links = [new LinkRule { Name = "Test", Source = @"C:\Program Files\cpl-xj-test", Target = target }]
            };
            string Script()
            {
                var content = new StringBuilder();
                PortableEngine.AppendRunBatServiceRoutines(content, profile);
                return content.ToString();
            }

            // Обычной программе забирать нечего: ни подпрограммы, ни обращений к ней.
            var plain = Script();
            Assert.DoesNotContain(":absorb", plain);
            Assert.DoesNotContain("CPL_ABS", plain);

            Directory.CreateDirectory(Path.Combine(target, "resources"));
            File.WriteAllText(Path.Combine(target, "resources", "app-update.yml"), "");
            AssertEveryRobocopyHasXj(Script());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RageMp_prerun_does_not_follow_junctions()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-xj-" + Guid.NewGuid().ToString("N"));
        try
        {
            AutoPortableBuilder.WriteRageMpPreRun(root, @"\\server\rage", _ => { });
            var bat = File.ReadAllText(Path.Combine(root, ConfigStore.PortableDirectoryName, "PortablePreRun.bat"));
            AssertEveryRobocopyHasXj(bat);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
