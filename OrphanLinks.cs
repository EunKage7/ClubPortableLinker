namespace ClubPortableLinker;

// Ссылки-сироты: junction в системной папке ведёт внутрь пакета, а в манифесте его нет —
// хвост прежней сборки. Пока ссылка жива, программа работает, но на чистом ПК Run.bat её не
// создаст. Живые случаи 18.12:
// - Epic: C:\Program Files (x86)\Epic Games (там Epic Online Services, 1,4 ГБ) — EOS на
//   бездиске доустанавливался бы при каждом старте;
// - EA: C:\Program Files\EA Games смотрел в папку старой раскладки, которой уже нет, — EA app
//   ставил игры по умолчанию в никуда.
public static class OrphanLinks
{
    // Живую сироту (данные в пакете есть) берём в манифест как есть — переложить её в Data\
    // потом штатно сделает --relayout (с проверкой занятых папок). Мёртвую (папки пакета нет)
    // снимаем: удаляется только ссылка, данных за ней нет.
    public static int Adopt(string packagePath, bool apply, Action<string> log)
    {
        var root = ConfigStore.ResolvePortableRoot(packagePath);
        var config = ConfigStore.Load(packagePath);
        var profile = config.Profiles[0];
        var orphans = PackageVerifier.FindOrphanLinks(config.Profiles, root);
        if (orphans.Count == 0)
        {
            log($"Сирот нет: все ссылки в пакет «{profile.Name}» описаны в манифесте.");
            return 0;
        }

        foreach (var (source, target) in orphans)
        {
            log(Directory.Exists(target)
                ? $"  живая сирота → в манифест: {source} -> {target}"
                : $"  мёртвая сирота → снять ссылку: {source} -> {target} (папки нет)");
        }

        if (!apply)
        {
            log("Это ПЛАН, добавьте --apply.");
            return 2;
        }

        var adopted = 0;
        foreach (var (source, target) in orphans)
        {
            if (Directory.Exists(target))
            {
                profile.Links.Add(new LinkRule
                {
                    Name = Path.GetFileName(source.TrimEnd('\\')),
                    Source = source,
                    Target = "{portableRoot}\\" + Path.GetRelativePath(root, target),
                    OverwriteEmptySource = true,
                    ExistingSourceAction = ExistingSourceAction.MoveToTargetOrBackup
                });
                adopted++;
                continue;
            }

            try
            {
                // Directory.Delete без recursive на junction удаляет саму ссылку, не цель.
                Directory.Delete(source);
                log($"  снята: {source}");
            }
            catch (Exception ex)
            {
                log($"  не снять {source}: {ex.Message}");
            }
        }

        if (adopted == 0)
        {
            return 1;
        }

        ConfigStore.SavePackage(root, config);
        var written = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log);
        PackageIntegrity.Write(root, log);
        log(written.Success
            ? $"В манифест взято ссылок: {adopted}, Run.bat пересобран. Дальше: --relayout --apply переложит их в Data\\."
            : "ВНИМАНИЕ: манифест обновлён, а Run.bat пересобрать не удалось — повторите команду.");
        return written.Success ? 1 : 2;
    }
}
