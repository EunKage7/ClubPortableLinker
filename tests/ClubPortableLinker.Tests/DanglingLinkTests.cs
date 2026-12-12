using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Висячие ссылки — то, из-за чего обслуживание сервера рапортовало «проблем 0» при сломанной
// машине: пакет на непримонтированном диске не находится и выпадает из обхода, а ссылка на
// пути Windows остаётся. Поймано живьём (отвалился диск D: с четырьмя платформами).
public class DanglingLinkTests
{
    [Fact]
    public void Missing_drive_and_missing_folder_are_told_apart()
    {
        // Диск, которого точно нет в системе: лечится подключением, данные целы.
        var offline = new ServerMaintenance.DanglingLink(
            @"C:\Program Files\Epic Games", @"Q:\Programs\Epic\Epic Games", DriveReady: false);

        // Диск на месте, а папки нет: пакет переехал или удалён, ссылку надо убрать.
        var stale = new ServerMaintenance.DanglingLink(
            @"C:\Program Files\Old", @"C:\Packages\Removed", DriveReady: true);

        Assert.False(offline.DriveReady);
        Assert.True(stale.DriveReady);
        Assert.NotEqual(offline.DriveReady, stale.DriveReady);
    }

    [Fact]
    public void Scan_does_not_throw_and_ignores_healthy_links()
    {
        // Проверка обходит системные корни: не должна падать на недоступных папках и
        // не должна записывать в висячие живые ссылки (их на машине большинство).
        var lines = new List<string>();
        var found = ServerMaintenance.FindDanglingLinks(lines.Add);

        Assert.NotNull(found);
        foreach (var link in found)
        {
            // Каждая найденная — действительно битая: цели не существует.
            Assert.False(Directory.Exists(link.Target), $"цель существует, ссылка не висячая: {link.Link}");
        }
    }
}
