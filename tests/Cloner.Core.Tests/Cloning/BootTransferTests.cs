using Cloner.Core.Cloning;
using Cloner.Core.Inventory;
using Microsoft.Extensions.Logging.Abstractions;
using static Cloner.Core.Tests.Cloning.DiskImages;

namespace Cloner.Core.Tests.Cloning;

/// <summary>
/// «Arrancar desde este disco»: el Windows en uso arranca con la EFI de otro disco (caso real del
/// 01/12/2026) y pasa a arrancar con la de su propio disco.
/// </summary>
public class BootTransferTests
{
    private const string WindowsDirectory = @"C:\Windows";

    /// <summary>Disco 0 como el del caso real: EFI, MSR, C: con Windows y recuperación, sin el arranque en uso.</summary>
    private static DiskInfo WindowsDisk(string? efiFileSystem = "FAT32", bool efi = true, PartitionStyle style = PartitionStyle.Gpt)
    {
        var image = Gpt(64 * MiB, Guid.NewGuid());
        var efiPartition = TestDisks.Partition(1, MiB, 8 * MiB) with { Kind = efi ? PartitionKind.EfiSystem : PartitionKind.BasicData };
        efiPartition = efiPartition with { Volume = efiPartition.Volume! with { FileSystem = efiFileSystem } };
        var msr = TestDisks.Partition(2, 9 * MiB, 4 * MiB) with { Kind = PartitionKind.MicrosoftReserved, Volume = null };
        var windows = TestDisks.Partition(3, 13 * MiB, 40 * MiB, 'C') with { ContainsWindows = true };
        return TestDisks.Info(0, image, [efiPartition, msr, windows]) with
        {
            ContainsWindows = true,
            ContainsBootLoader = false,
            PartitionStyle = style,
        };
    }

    private static (BootRepairResult Result, FakeFinisher Finisher) Transfer(DiskInfo disk, string windowsDirectory = WindowsDirectory, Exception? failure = null)
    {
        var finisher = new FakeFinisher { BootFilesFailure = failure };
        var result = new BootTransferrer(finisher, NullLogger.Instance).Transfer(disk, windowsDirectory, progress: null);
        return (result, finisher);
    }

    [Fact]
    public void BootFilesOfTheRunningWindowsAreCreatedInItsOwnEfi()
    {
        var disk = WindowsDisk();

        Assert.True(BootTransferService.Applies(disk));
        Assert.Null(BootTransferService.CannotTransfer(disk));
        var (result, finisher) = Transfer(disk);

        Assert.True(result.Succeeded, result.Message);
        var call = Assert.Single(finisher.BootFiles);
        Assert.Equal(WindowsDirectory, call.Windows);
        Assert.Equal(disk.Partitions[0].Volume!.Path, call.System);
        Assert.True(call.Uefi);
        Assert.Empty(finisher.Formatted);
        Assert.Contains("Reinicia", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnformattedEfiIsFormattedInFat32First()
    {
        var disk = WindowsDisk(efiFileSystem: null);

        var (result, finisher) = Transfer(disk);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal([(disk.Partitions[0].Volume!.Path, "EFI")], finisher.Formatted);
        Assert.Equal(["FAT32"], finisher.FileSystems);
        Assert.Single(finisher.BootFiles);
    }

    [Fact]
    public void OnlyTheWindowsDiskWhoseBootIsElsewhereOffersIt()
    {
        var disk = WindowsDisk();

        Assert.False(BootTransferService.Applies(disk with { ContainsBootLoader = true }));
        Assert.False(BootTransferService.Applies(disk with { ContainsWindows = false }));
        Assert.Contains("ya arranca desde este disco", BootTransferService.CannotTransfer(disk with { ContainsBootLoader = true }), StringComparison.Ordinal);
        Assert.Contains("no tiene el Windows en uso", BootTransferService.CannotTransfer(disk with { ContainsWindows = false }), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MBR")]
    [InlineData("sin EFI")]
    [InlineData("EFI en NTFS")]
    public void UnsupportedDisksAreRefusedWithoutTouchingAnything(string variant)
    {
        var disk = variant switch
        {
            "MBR" => WindowsDisk(style: PartitionStyle.Mbr),
            "sin EFI" => WindowsDisk(efi: false),
            _ => WindowsDisk(efiFileSystem: "NTFS"),
        };

        var (result, finisher) = Transfer(disk);

        Assert.False(result.Succeeded);
        Assert.NotNull(BootTransferService.CannotTransfer(disk));
        Assert.Empty(finisher.BootFiles);
        Assert.Empty(finisher.Formatted);
    }

    [Fact]
    public void AWindowsFolderOnAnotherDriveIsRefused()
    {
        var (result, finisher) = Transfer(WindowsDisk(), windowsDirectory: @"D:\Windows");

        Assert.False(result.Succeeded);
        Assert.Contains(@"D:\Windows", result.Message, StringComparison.Ordinal);
        Assert.Empty(finisher.BootFiles);
    }

    [Fact]
    public void AFailedBcdbootIsReported()
    {
        var (result, _) = Transfer(WindowsDisk(), failure: new CloneException("bcdboot no pudo rehacer el arranque del clon: fallo simulado."));

        Assert.False(result.Succeeded);
        Assert.Contains("fallo simulado", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLockedBootDiskSaysHowToFreeIt()
    {
        var bootDisk = TestDisks.Info(1, Gpt(8 * MiB, Guid.NewGuid()), []) with { ContainsBootLoader = true };

        Assert.Contains("Arrancar desde este disco", DiskProtection.WhyLocked(bootDisk, hostDiskNumber: null), StringComparison.Ordinal);
    }
}
