using System.Reflection;
using System.Text;

namespace ClubPortableLinker;

/// <summary>
/// Текст встроенной справки: GUIDE.md, вшитый в exe ресурсом, плюс раздел «Если что-то пошло
/// не так», собранный из тех же подсказок, что оператор видит под ошибками в журнале.
/// </summary>
internal static class GuideText
{
    public static string Full() => Guide() + Troubleshooting();

    public static string Guide()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ClubPortableLinker.GUIDE.md");
            if (stream is not null)
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
        }
        catch
        {
            // ниже — запасной текст
        }

        return "Club Portable Linker\n====================\n\nСправка не найдена в сборке.\n";
    }

    public static string Troubleshooting()
    {
        var sb = new StringBuilder();
        sb.AppendLine().AppendLine("Если что-то пошло не так").AppendLine("------------------------").AppendLine();
        sb.AppendLine("Под каждой ошибкой в журнале линкер пишет первый шаг. Здесь — все шаги целиком.").AppendLine();
        foreach (var entry in ErrorHelp.All)
        {
            sb.AppendLine("### " + entry.Title).AppendLine();
            if (entry.Why.Length > 0) sb.AppendLine(entry.Why).AppendLine();
            for (var i = 0; i < entry.Steps.Length; i++) sb.AppendLine($"{i + 1}. {entry.Steps[i]}");
            sb.AppendLine();
        }

        return sb.ToString();
    }
}
