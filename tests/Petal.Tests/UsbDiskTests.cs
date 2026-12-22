using System.IO;
using Petal.App.Wheels;

namespace Petal.Tests;

/// <summary>
/// Eject Drives finds USB hard disks and SSDs, which Windows calls fixed. Nothing is ejected here: the disks are only
/// asked what they are.
/// </summary>
public sealed class UsbDiskTests
{
    [Fact]
    public void Only_usb_disks_are_taken_each_with_all_its_drives_and_never_the_one_windows_is_on()
    {
        UsbDisks.Volume[] volumes =
        [
            new("C:", 0, 17), // NVMe, inside the PC
            new("D:", 1, 11), // SATA
            new("G:", 2, UsbDisks.UsbBus),
            new("E:", 2, UsbDisks.UsbBus), // the same USB disk, a second partition
            new("F:", 3, UsbDisks.UsbBus),
            new("W:", 4, UsbDisks.UsbBus), // Windows started from a USB disk
        ];
        var disks = UsbDisks.Group(volumes, windowsDisk: 4);
        Assert.Equal(2, disks.Count);
        Assert.Equal(["E:", "G:"], disks[0]);
        Assert.Equal(["F:"], disks[1]);
    }

    [Fact]
    public void The_disk_windows_is_on_is_read_and_found_among_the_devices()
    {
        var windows = Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');
        var volume = UsbDisks.Describe(windows);
        Assert.NotNull(volume);
        Assert.Equal(windows, volume.Value.Drive);
        // A real bus (SATA, NVMe, SAS, USB…), read from the device's own description.
        Assert.InRange(volume.Value.Bus, 1, 0x20);
        var device = UsbDisks.DiskDevice(volume.Value.Disk);
        Assert.NotNull(device);
        Assert.NotNull(UsbDisks.Parent(device.Value));
        Assert.DoesNotContain(UsbDisks.Find(), disk => disk.Contains(windows, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void Every_usb_disk_found_is_one_and_no_disk_inside_the_pc_is()
    {
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            var letter = drive.Name.TrimEnd('\\');
            var found = UsbDisks.Find().Any(d => d.Contains(letter, StringComparer.OrdinalIgnoreCase));
            var bus = UsbDisks.Describe(letter)?.Bus;
            Assert.Equal(bus == UsbDisks.UsbBus && !Environment.SystemDirectory.StartsWith(letter, StringComparison.OrdinalIgnoreCase), found);
        }
    }

    [Fact]
    public void A_disk_number_that_is_not_there_has_no_device() =>
        Assert.Null(UsbDisks.DiskDevice(4321));
}
