using ClubPortableLinker;
using Xunit;

namespace ClubPortableLinker.Tests;

public class RecipeStoreTests
{
    [Fact]
    public void Built_in_recipes_load_and_are_valid()
    {
        var log = new List<string>();
        var recipes = RecipeStore.Load(log.Add, operatorRoot: Path.Combine(Path.GetTempPath(), "cpl-no-recipes-" + Guid.NewGuid()));
        Assert.Empty(log);
        foreach (var id in new[] { "epic", "battlenet", "ea", "ubisoft" })
        {
            var recipe = recipes.Single(r => r.Id == id);
            Assert.True(recipe.BuiltIn);
            Assert.Empty(RecipeStore.Validate(recipe, id));
            Assert.NotNull(recipe.Library?.Script);
            Assert.NotNull(RecipeStore.BuiltInText(recipe.Library!.Script!));
        }
    }

    private const string Minimal = """
        {
          "SchemaVersion": 2, "Id": "demo", "Name": "Demo", "Mode": "full", "AllowedModes": ["full"],
          "Registry": { "Export": [ "HKEY_CURRENT_USER\\SOFTWARE\\Demo" ], "Owns": { "Prefixes": [ "SOFTWARE\\Demo" ] } },
          // комментарии и висячие запятые разрешены, как в профилях
        }
        """;

    [Fact]
    public void Minimal_recipe_is_accepted()
    {
        var log = new List<string>();
        Assert.NotNull(RecipeStore.Parse("demo.json", Minimal, builtIn: false, log.Add));
        Assert.Empty(log);
    }

    [Theory]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKEY_CURRENT_USER\SOFTWARE\DemoEvil")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Demo")]
    public void Foreign_registry_key_rejects_recipe(string key)
    {
        var text = Minimal.Replace(@"HKEY_CURRENT_USER\\SOFTWARE\\Demo", key.Replace(@"\", @"\\"));
        var log = new List<string>();
        Assert.Null(RecipeStore.Parse("demo.json", text, builtIn: false, log.Add));
        Assert.Contains(log, l => l.Contains("Owns.Prefixes"));
    }

    [Theory]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Demo\Games")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Demo")]
    public void Own_branches_in_all_hives_are_accepted(string key)
    {
        var text = Minimal.Replace(@"HKEY_CURRENT_USER\\SOFTWARE\\Demo", key.Replace(@"\", @"\\"));
        Assert.NotNull(RecipeStore.Parse("demo.json", text, builtIn: false, null));
    }

    [Theory]
    [InlineData("SOFTWARE")]
    [InlineData(@"SOFTWARE\Microsoft")]
    [InlineData(@"SOFTWARE\Classes")]
    [InlineData(@"SYSTEM\Demo")]
    public void Too_broad_owns_prefix_rejects_recipe(string prefix)
    {
        var text = Minimal
            .Replace(@"""Export"": [ ""HKEY_CURRENT_USER\\SOFTWARE\\Demo"" ]", @"""Export"": [ ]")
            .Replace(@"[ ""SOFTWARE\\Demo"" ]", $@"[ ""{prefix.Replace(@"\", @"\\")}"" ]");
        var log = new List<string>();
        Assert.Null(RecipeStore.Parse("demo.json", text, builtIn: false, log.Add));
    }

    [Theory]
    [InlineData(@"""SchemaVersion"": 2", @"""SchemaVersion"": 1")]
    [InlineData(@"""Id"": ""demo""", @"""Id"": ""other""")]
    [InlineData(@"""Mode"": ""full""", @"""Mode"": ""reg""")]
    [InlineData(@"""Mode"": ""full""", @"""Mode"": ""portable""")]
    public void Broken_header_rejects_recipe(string from, string to)
    {
        Assert.Null(RecipeStore.Parse("demo.json", Minimal.Replace(from, to), builtIn: false, null));
    }

    private const string WithFolders = """
        {
          "SchemaVersion": 2, "Id": "demo", "Name": "Demo", "Mode": "reg", "AllowedModes": ["reg", "full"],
          "Registry": { "Owns": { "Prefixes": [ "SOFTWARE\\Demo" ], "Folders": [ "%ProgramData%\\Demo" ] } },
          "Library": { "Files": [ "LIBFILE" ] },
          "Games": { "Discovery": "files", "Files": { "Dir": "%ProgramData%\\Demo", "Pattern": "preferences.xml" }, "Write": [ { "File": "WRITEFILE", "Format": "xml", "AppendUnder": "/demo/games", "Element": "<game><working_dir>{dir}</working_dir></game>", "UniqueBy": "working_dir" } ] }
        }
        """;

    private static string Folders(string lib, string write) => WithFolders
        .Replace("LIBFILE", lib.Replace(@"\", @"\\"))
        .Replace("WRITEFILE", write.Replace(@"\", @"\\"));

    [Fact]
    public void Files_inside_owned_folders_are_accepted()
    {
        var log = new List<string>();
        Assert.NotNull(RecipeStore.Parse("demo.json", Folders(@"%ProgramData%\Demo\settings.ini", @"%ProgramData%\Demo\Games\preferences.xml"), builtIn: false, log.Add));
        Assert.Empty(log);
    }

    [Theory]
    [InlineData(@"%ProgramData%\DemoEvil\settings.ini", @"%ProgramData%\Demo\p.xml")]
    [InlineData(@"%ProgramData%\Demo\..\Microsoft\x.ini", @"%ProgramData%\Demo\p.xml")]
    [InlineData(@"%ProgramData%\Demo\settings.ini", @"C:\Windows\System32\drivers\etc\hosts")]
    [InlineData(@"%ProgramData%\Demo", @"%ProgramData%\Demo\p.xml")]
    public void Files_outside_owned_folders_reject_recipe(string lib, string write)
    {
        var log = new List<string>();
        Assert.Null(RecipeStore.Parse("demo.json", Folders(lib, write), builtIn: false, log.Add));
        Assert.Contains(log, l => l.Contains("Owns.Folders"));
    }

    [Fact]
    public void File_write_is_not_checked_as_registry_key()
    {
        // У файловой записи Key пустой — это не «ключ вне Owns.Prefixes».
        Assert.NotNull(RecipeStore.Parse("demo.json", Folders(@"%ProgramData%\Demo\a.ini", @"%ProgramData%\Demo\b.xml"), builtIn: false, null));
    }

    [Fact]
    public void Operator_recipe_cannot_bring_own_script()
    {
        var text = Minimal.Replace(@"""Mode"": ""full""", @"""Mode"": ""full"", ""Library"": { ""Script"": ""Library-Demo.ps1"" }");
        var log = new List<string>();
        var recipe = RecipeStore.Parse("demo.json", text, builtIn: false, log.Add);
        Assert.NotNull(recipe);
        Assert.Null(recipe!.Library!.Script);
        Assert.Contains(log, l => l.Contains("Library.Script"));
    }

    [Fact]
    public void Operator_file_overrides_built_in_and_broken_file_is_skipped()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cpl-recipes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var epic = File.ReadAllText(RecipeFile("epic"));
            File.WriteAllText(Path.Combine(dir, "epic.json"), epic.Replace("\"Epic Games Launcher\"", "\"Epic (свой рецепт)\""));
            File.WriteAllText(Path.Combine(dir, "broken.json"), "{ not json");
            var log = new List<string>();
            var recipes = RecipeStore.Load(log.Add, dir);
            var overridden = recipes.Single(r => r.Id == "epic");
            Assert.False(overridden.BuiltIn);
            Assert.Equal("Epic (свой рецепт)", overridden.Hint);
            Assert.Null(overridden.Library!.Script);
            Assert.Contains(log, l => l.Contains("перекрыт"));
            Assert.Contains(log, l => l.Contains("broken.json") && l.Contains("пропущен"));
            Assert.Contains(recipes, r => r.Id == "ubisoft" && r.BuiltIn);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static string RecipeFile(string id)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "recipes", id + ".json")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return Path.Combine(dir ?? throw new FileNotFoundException(id), "recipes", id + ".json");
    }
}
