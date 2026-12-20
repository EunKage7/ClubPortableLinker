using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// .reg игры импортируется под администратором на каждом старте пакета, на каждом клубном ПК.
// Поэтому всё, что сканер игр собирается прописать, проходит GameWriteGuard — и самое опасное
// место здесь EA: ветку для «Install Dir» называет САМ ФАЙЛ ИГРЫ (installerdata.xml). Apex
// честно просит «Respawn\Apex», а подложенный xml попросил бы автозапуск Windows.
public class GameWriteGuardTests
{
    private static LauncherRecipe Recipe(string id) => RecipeStore.BuiltIn.Single(r => r.Id == id);

    [Theory]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Respawn\Apex", "Install Dir")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Respawn\Apex", "DisplayName")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\EA Games\Battlefield 1", "Install Dir")]   // своя ветка EA
    public void Game_file_may_register_itself_under_its_own_vendor(string key, string name)
    {
        Assert.Null(GameWriteGuard.CheckHook(Recipe("ea"), new RegistryValue(key, name, @"D:\Games\Apex\"), RecipeStore.BuiltIn));
    }

    [Theory]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Install Dir")]      // автозапуск
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\exefile\shell\open\command", "Install Dir")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Something\Else", "Install Dir")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher", "Install Dir")]               // чужая платформа
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Blizzard Entertainment\StarCraft II", "Install Dir")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Telegram\Desktop", "Install Dir")]                           // чужая программа
    [InlineData(@"HKEY_CURRENT_USER\SOFTWARE\Respawn\Apex", "Install Dir")]                                // не HKLM
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Respawn", "Install Dir")]                                    // голый вендор
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Respawn\Apex\a\b", "Install Dir")]                          // слишком глубоко
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Respawn\Apex", "Debugger")]                                  // значение не из списка
    public void Game_file_cannot_write_elsewhere(string key, string name)
    {
        Assert.NotNull(GameWriteGuard.CheckHook(Recipe("ea"), new RegistryValue(key, name, @"D:\Games\Apex\"), RecipeStore.BuiltIn));
    }

    [Fact]
    public void Value_with_line_break_cannot_open_a_new_reg_section()
    {
        var injected = new RegistryValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Respawn\Apex", "DisplayName",
            "Apex\r\n[HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run]");
        Assert.NotNull(GameWriteGuard.CheckHook(Recipe("ea"), injected, RecipeStore.BuiltIn));
        Assert.NotNull(GameWriteGuard.CheckTemplate(Recipe("ubisoft"), injected with
        {
            Key = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\1"
        }));
    }

    [Fact]
    public void Recipe_without_hook_whitelist_writes_nothing_from_game_files()
    {
        // У Ubisoft список HookValues пуст: даже в свою ветку хук ничего не пишет.
        var value = new RegistryValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\1", "InstallDir", "D:/Games/X/");
        Assert.NotNull(GameWriteGuard.CheckHook(Recipe("ubisoft"), value, RecipeStore.BuiltIn));
        Assert.Null(GameWriteGuard.CheckTemplate(Recipe("ubisoft"), value));
    }

    [Theory]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Blizzard Entertainment\StarCraft II", true)]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\StarCraft II", true)]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", false)]       // вся ветка
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\X\Sub", false)]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", false)]
    public void Captured_keys_are_own_branches_or_one_uninstall_entry(string key, bool allowed)
    {
        Assert.Equal(allowed, GameWriteGuard.CheckCapture(Recipe("battlenet"), key) is null);
    }

    [Fact]
    public void Template_with_slash_in_name_is_not_written()
    {
        // Имя игры Blizzard подставляется в имя ветки: «..\..\Microsoft» сменило бы ветку.
        var plan = RecipeGameScanner.PlanFromTemplates(Recipe("battlenet"), @"D:\Games\X", "sc2", @"..\..\Microsoft\Windows");
        Assert.Empty(plan);
    }

    [Fact]
    public void Registrar_drops_a_refused_value_even_if_the_plan_came_from_elsewhere()
    {
        var game = new DiscoveredGame("EA App", "Apex", @"D:\Games\Apex", "1", "тест",
        [
            new RegistryValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Respawn\Apex", "Install Dir", @"D:\Games\Apex\"),
            new RegistryValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Install Dir", "evil.exe")
        ], "ea");

        Assert.Null(GameRegistrar.RefusedValue(game, game.RegistryPlan[0], RecipeStore.BuiltIn));
        Assert.NotNull(GameRegistrar.RefusedValue(game, game.RegistryPlan[1], RecipeStore.BuiltIn));
        Assert.NotNull(GameRegistrar.RefusedValue(game with { RecipeId = "nope" }, game.RegistryPlan[0], RecipeStore.BuiltIn));
    }

    // ── Проверка рецепта при загрузке ─────────────────────────────────────────────

    private const string GamesRecipe = """
        {
          "SchemaVersion": 2, "Id": "demo", "Name": "Demo", "Mode": "reg", "AllowedModes": ["reg"],
          "Registry": { "Owns": { "Prefixes": [ "SOFTWARE\\Demo" ] } },
          "Games": GAMES
        }
        """;

    [Theory]
    [InlineData("""{ "Discovery": "registry", "Registry": { "Root": "HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows" } }""")]
    [InlineData("""{ "Discovery": "registry" }""")]
    [InlineData("""{ "Discovery": "magic" }""")]
    [InlineData("""{ "Discovery": "files", "Files": { "Pattern": "*.item" } }""")]
    [InlineData("""{ "Discovery": "registry", "Registry": { "Root": "HKEY_LOCAL_MACHINE\\SOFTWARE\\Demo\\Games", "ConfirmKeys": ["HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run"] } }""")]
    [InlineData("""{ "Discovery": "none", "Write": [ { "Key": "HKEY_LOCAL_MACHINE\\SOFTWARE\\Other\\{id}", "Value": "Path", "Data": "{dir}" } ] }""")]
    public void Bad_games_section_rejects_the_recipe(string games)
    {
        var log = new List<string>();
        Assert.Null(RecipeStore.Parse("demo.json", GamesRecipe.Replace("GAMES", games), builtIn: false, log.Add));
        Assert.NotEmpty(log);
    }

    [Theory]
    [InlineData("""{ "Discovery": "registry", "Registry": { "Root": "HKEY_LOCAL_MACHINE\\SOFTWARE\\Demo\\Games", "InstallDirValue": "Path" }, "Write": [ { "Key": "HKEY_LOCAL_MACHINE\\SOFTWARE\\Demo\\Games\\{id}", "Value": "Path", "Data": "{dir}" } ] }""")]
    [InlineData("""{ "Discovery": "disk-scan", "DiskScan": { "Marker": "game_info.xml" } }""")]
    [InlineData("""{ "Discovery": "none" }""")]
    public void Sane_games_section_is_accepted(string games)
    {
        var log = new List<string>();
        Assert.NotNull(RecipeStore.Parse("demo.json", GamesRecipe.Replace("GAMES", games), builtIn: false, log.Add));
        Assert.Empty(log);
    }

    [Fact]
    public void Operator_recipe_registers_games_without_new_exe()
    {
        // Ради этого всё и затевалось: новая платформа со схемой «номер — подключ, путь —
        // значение» описывается файлом, без правки кода.
        var recipe = RecipeStore.Parse("demo.json", GamesRecipe.Replace("GAMES", """
            { "Discovery": "registry",
              "Registry": { "Root": "HKEY_LOCAL_MACHINE\\SOFTWARE\\Demo\\Games", "InstallDirValue": "Path", "Name": "value:Title" },
              "Write": [ { "Key": "HKEY_LOCAL_MACHINE\\SOFTWARE\\Demo\\Games\\{id}", "Value": "Path", "Data": "{dir}" } ] }
            """), builtIn: false, null)!;
        var registry = new FakeRegistryView()
            .Set(@"HKEY_LOCAL_MACHINE\SOFTWARE\Demo\Games\42", "Path", @"D:\Games\Demo Quest\")
            .Set(@"HKEY_LOCAL_MACHINE\SOFTWARE\Demo\Games\42", "Title", "Demo Quest");

        var game = Assert.Single(RecipeGameScanner.ScanInstalled(recipe, registry));
        Assert.Equal("Demo Quest", game.Name);
        Assert.Equal(@"D:\Games\Demo Quest", game.InstallDir);
        Assert.Equal(@"HKEY_LOCAL_MACHINE\SOFTWARE\Demo\Games\42", Assert.Single(game.RegistryKeys));

        var plan = RecipeGameScanner.PlanFromTemplates(recipe, @"D:\Games\Demo Quest", "42", "Demo Quest");
        Assert.Equal(@"HKEY_LOCAL_MACHINE\SOFTWARE\Demo\Games\42", Assert.Single(plan).Key);
    }
}
