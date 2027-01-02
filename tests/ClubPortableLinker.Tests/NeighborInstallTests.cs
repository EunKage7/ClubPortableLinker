namespace ClubPortableLinker.Tests;

// Пока мастер ставит одну программу, рядом ставится другая: в пакет она попасть не должна.
public class NeighborInstallTests
{
    private const string Main = @"C:\Program Files\Blackmagic Design";
    private static readonly string[] Tokens = ["DaVinci", "Resolve"];

    private static NeighborInstall.Entry Entry(string name, string publisher, params string[] paths) => new(name, publisher, paths);

    private static readonly NeighborInstall.Entry Own = Entry("DaVinci Resolve", "Blackmagic Design Pty", Main + @"\DaVinci Resolve\Resolve.exe");

    [Fact]
    public void Another_program_installed_meanwhile_is_left_out()
    {
        var found = NeighborInstall.Find([Main, @"C:\Program Files\Foo Player"], Main, Tokens,
            [Own, Entry("Foo Player 2", "Foo Ltd", @"C:\Program Files\Foo Player\unins000.exe")], null);

        Assert.Equal((@"C:\Program Files\Foo Player", "Foo Player 2"), Assert.Single(found));
    }

    [Theory]
    [InlineData("Blackmagic RAW", "Blackmagic Design")]  // тот же издатель
    [InlineData("DaVinci Control Panels", "Other")]      // наше имя в записи
    public void Parts_of_the_same_install_are_kept(string name, string publisher) =>
        Assert.Empty(NeighborInstall.Find([Main, @"C:\Program Files\Extra"], Main, Tokens,
            [Own, Entry(name, publisher, @"C:\Program Files\Extra\a.exe")], null));

    [Fact]
    public void Folder_without_its_own_record_is_kept() =>
        Assert.Empty(NeighborInstall.Find([Main, @"C:\Program Files\Extra"], Main, Tokens, [Own], null));

    [Theory]
    [InlineData("\"C:\\X\\unins000.exe\" /S", @"C:\X\unins000.exe")]
    [InlineData(@"C:\X\app.exe,0", @"C:\X\app.exe")]
    [InlineData(@"C:\X\", @"C:\X")]
    [InlineData("MsiExec.exe /X{1}", null)]
    public void Path_is_read_from_an_uninstall_record(string value, string? expected) =>
        Assert.Equal(expected, NeighborInstall.PathIn(value));
}
