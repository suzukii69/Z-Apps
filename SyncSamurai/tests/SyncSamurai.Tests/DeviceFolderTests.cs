using SyncSamurai.Receiver;

namespace SyncSamurai.Tests;

public class DeviceFolderTests
{
    [Fact]
    public void Phones_and_tablets_go_to_the_mobile_folder_and_PCs_to_the_PC_folder()
    {
        var cfg = new ReceiverConfig();
        Assert.Equal(Path.Combine("Remote_Mobile_Device_Backups", "Pixel"), cfg.NewDeviceFolder("Pixel", "Android"));
        Assert.Equal(Path.Combine("Remote_PC_Backups", "Desk"), cfg.NewDeviceFolder("Desk", "Windows"));
        Assert.Equal(Path.Combine("Remote_PC_Backups", "Mac"), cfg.NewDeviceFolder("Mac", "macOS"));
    }

    [Fact]
    public void Folder_names_can_be_changed_and_duplicates_are_numbered()
    {
        var cfg = new ReceiverConfig { PcFolderName = "Office PCs" };
        cfg.Devices.Add(new DeviceRecord { Folder = cfg.NewDeviceFolder("Desk", "Linux") });
        Assert.Equal(Path.Combine("Office PCs", "Desk (2)"), cfg.NewDeviceFolder("Desk", "Linux"));
    }
}
