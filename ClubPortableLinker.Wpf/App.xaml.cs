namespace ClubPortableLinker.Wpf;

using System.Windows;

public partial class App : Application
{
    public App()
    {
        // До создания первого окна: чёткий текст для всех окон и выбор «Эффектов» оператора.
        Crisp.Apply();
        Motion.On = LinkerSettings.Shared.Effects;
    }
}
