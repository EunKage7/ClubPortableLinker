using System.Text.Json;
using Xunit;

namespace ClubPortableLinker.Tests;

public class LegacyConfigTests
{
    // Пакеты первых версий описаны файлом profiles.json в корне: они должны открываться и дальше.
    [Fact]
    public void Old_package_with_profiles_json_still_opens()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "profiles.json"),
                JsonSerializer.Serialize(new { Profiles = new[] { new { Name = "Old", PortableRoot = "{configDir}" } } }));

            Assert.Equal("Old", ConfigStore.Load(root).FindProfile("Old").Name);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Plan_without_config_says_what_is_missing()
    {
        var error = new StringWriter();
        Assert.Equal(1, Cli.Run(["--plan", "--profile", "Old"], new StringWriter(), error));
        Assert.Contains("--config", error.ToString());
    }
}
