using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Обновление правил профиля в УЖЕ собранном пакете (--refresh-profile).
//
// Первая версия команды заменяла правила целиком — и на живых пакетах предлагала откровенный
// регресс: у EA подставляла версионную папку запускателя (13.778.0.6291-…), которая протухнет
// с ближайшим апдейтом, у RAGE MP — путь ВНУТРЬ пакета (D:\Programs\…), убивающий переносимость
// на другой ПК. Причина: сборщик выбирает exe по тому, что видит на машине СЕЙЧАС, а для
// готового пакета это не улучшение. За гниющие пути отвечает --refresh-launcher.
public class RefreshProfileTests
{
    [Fact]
    public void Merge_updates_arguments_but_never_touches_launcher_path()
    {
        var profile = new AppProfile { Name = "Pack" };
        profile.Batches.Add(new BatchRule
        {
            Name = "EA",
            TargetExe = @"C:\Program Files\EA\EA Desktop\EADesktop.exe",
            Arguments = "%*"
        });
        profile.Batches.Add(new BatchRule
        {
            Name = "BlueStacks",
            TargetExe = @"C:\Program Files\BlueStacks_nxt\HD-Player.exe",
            Arguments = "--instance Nougat32 %*"
        });

        // То, что предложил бы сборщик по текущему состоянию машины.
        var fresh = new List<BatchRule>
        {
            new()
            {
                Name = "EA",
                TargetExe = @"C:\Program Files\EA\13.778.0.6291-1787725087\EA Desktop\EADesktop.exe",
                Arguments = "%*"
            },
            new()
            {
                Name = "BlueStacks",
                TargetExe = @"D:\Programs\BlueStacks\HD-Player.exe",
                Arguments = "--instance %BS_INSTANCE% %*"
            },
            new()
            {
                Name = "BlueStacks Multi-Instance",
                TargetExe = @"C:\Program Files\BlueStacks_nxt\HD-MultiInstanceManager.exe",
                Arguments = "%*"
            }
        };

        var changed = AutoPortableBuilder.MergeProfileBatches(profile, fresh);

        // Пути запускателей остались прежними: ни версионная папка, ни путь внутрь пакета
        // не должны просочиться в готовый пакет.
        Assert.Equal(@"C:\Program Files\EA\EA Desktop\EADesktop.exe",
            profile.Batches.Single(b => b.Name == "EA").TargetExe);
        Assert.Equal(@"C:\Program Files\BlueStacks_nxt\HD-Player.exe",
            profile.Batches.Single(b => b.Name == "BlueStacks").TargetExe);

        // Аргументы — единственное, что профиль вправе переписать.
        Assert.Equal("--instance %BS_INSTANCE% %*",
            profile.Batches.Single(b => b.Name == "BlueStacks").Arguments);
        Assert.Equal("%*", profile.Batches.Single(b => b.Name == "EA").Arguments);

        // Правило, которого в старом пакете не было, добавляется целиком.
        Assert.Contains(profile.Batches, b => b.Name == "BlueStacks Multi-Instance");

        // В отчёт попадает ровно одно изменение аргументов и одно добавление.
        Assert.Single(changed, line => line.Contains('→'));
        Assert.Single(changed, line => line.StartsWith("добавлено"));
    }

    // Пакет, собранный обычным путём, назван так, как его назвал оператор («BlueStacks 5»),
    // а профиль всегда даёт фиксированное «BlueStacks». Если сверять только по имени, в
    // манифест ляжет ВТОРОЕ правило на тот же Run.bat — с мёртвым путём запускателя и двойной
    // записью файла при каждом применении.
    [Fact]
    public void Merge_matches_by_target_batch_file_when_name_differs()
    {
        var profile = new AppProfile { Name = "BlueStacks 5" };
        profile.Batches.Add(new BatchRule
        {
            Name = "BlueStacks 5",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = @"C:\Program Files\BlueStacks_nxt\HD-Player.exe",
            Arguments = "--instance Nougat32 %*"
        });

        var changed = AutoPortableBuilder.MergeProfileBatches(profile, new List<BatchRule>
        {
            new()
            {
                Name = "BlueStacks",
                Path = @"{portableRoot}\Run.bat",
                TargetExe = @"D:\Programs\BlueStacks\HD-Player.exe",
                Arguments = "--instance %BS_INSTANCE% %*"
            }
        });

        Assert.Single(profile.Batches);                       // дубля на тот же Run.bat нет
        Assert.Equal("BlueStacks 5", profile.Batches[0].Name); // имя оператора не переписываем
        Assert.Equal("--instance %BS_INSTANCE% %*", profile.Batches[0].Arguments);
        Assert.Equal(@"C:\Program Files\BlueStacks_nxt\HD-Player.exe", profile.Batches[0].TargetExe);
        Assert.Single(changed);
    }

    [Fact]
    public void Merge_keeps_batches_the_profile_does_not_know_about()
    {
        var profile = new AppProfile { Name = "Pack" };
        profile.Batches.Add(new BatchRule
        {
            Name = "Ручной запуск оператора",
            TargetExe = @"C:\Tools\my.exe",
            Arguments = "-x"
        });

        var changed = AutoPortableBuilder.MergeProfileBatches(profile, new List<BatchRule>
        {
            new() { Name = "BlueStacks", TargetExe = @"C:\BS\HD-Player.exe", Arguments = "--instance %BS_INSTANCE% %*" }
        });

        Assert.Contains(profile.Batches, b => b.Name == "Ручной запуск оператора");
        Assert.Single(changed);
    }
}
