using System.Runtime.CompilerServices;
using Microsoft.Win32;

// Настоящий Run.bat под админом ставит в HKLM метку «машинная часть сделана». Тесты запускают его
// десятками за прогон, и метки копились на рабочем ПК сотнями. Убираем свои, когда прогон кончился:
// только те, что появились за это время, и только с именами тестовых пакетов.
internal static class UpMarkCleanup
{
    private const string UpKey = @"SOFTWARE\ClubPortableLinker\Up";
    private static readonly string[] TestPackages = ["Test-", "UserTest-", "Spare-", "CliAsk-", "Zorblax-", "Quorva-", "cpltest-"];

    [ModuleInitializer]
    internal static void Watch()
    {
        var before = Names();
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(UpKey, writable: true);
                foreach (var name in Names().Except(before).Where(n => TestPackages.Any(p => n.StartsWith(p, StringComparison.Ordinal))))
                {
                    key?.DeleteValue(name, throwOnMissingValue: false);
                }
            }
            catch
            {
                // без прав админа меток и не было
            }
        };
    }

    private static HashSet<string> Names()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(UpKey);
            return key?.GetValueNames().ToHashSet(StringComparer.Ordinal) ?? [];
        }
        catch
        {
            return [];
        }
    }
}
