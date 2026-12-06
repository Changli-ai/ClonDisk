using System.Buffers.Binary;
using Cloner.Core;
using Cloner.Core.Cloning;
using Cloner.Core.Devices;
using Cloner.Core.FileCopy;
using Cloner.Core.Inventory;
using Cloner.Core.Layout;
using Cloner.Core.PartitionTables;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cloner.IntegrationTests;

/// <summary>
/// Arranque propio del clon de un Windows que arranca desde otro disco, con VHD reales: el clon
/// recibe una partición EFI nueva, formateada en FAT32, y la tabla definitiva la marca como EFI.
/// bcdboot no se ejecuta: con un Windows de mentira fallaría y, en un equipo UEFI, podría tocar las
/// entradas de arranque del firmware; la llamada se registra para comprobar sus parámetros. Requiere
/// una consola de administrador.
/// </summary>
[Collection(VirtualDiskTests.Name)]
public sealed class OwnBootTests : IDisposable
{
    private const long MiB = 1024 * 1024;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cloner-vhd", Guid.NewGuid().ToString("N"));
    private readonly List<VirtualDisk> _disks = [];

    public OwnBootTests()
    {
        if (Elevation.IsAdministrator())
        {
            Directory.CreateDirectory(_directory);
        }
    }

    [AdminFact]
    public void WindowsWithoutEfiIsClonedWithANewFat32EfiPartition()
    {
        var source = NewDisk("origen.vhd", 64, label: "ORIGEN");
        var target = NewDisk("destino.vhd", 192);

        // Estructura mínima de un Windows: lo que busca el remate para reconocerlo.
        var sourceInfo = source.Info();
        var windowsPartition = sourceInfo.Partitions.Single(p => p.Volume?.Label == "ORIGEN");
        var config = Path.Combine(windowsPartition.Volume!.Path, "Windows", "System32", "config");
        Directory.CreateDirectory(config);
        File.WriteAllBytes(Path.Combine(config, "SYSTEM"), new byte[64 * 1024]);
        sourceInfo = source.Info();

        // El VHD no es el Windows en uso: se marca como tal, sin arranque propio (su EFI estaría en otro disco).
        var windowsDisk = sourceInfo with
        {
            ContainsWindows = true,
            ContainsBootLoader = false,
            Partitions = sourceInfo.Partitions.Select(p => p.Volume?.Label == "ORIGEN" ? p with { ContainsWindows = true } : p).ToList(),
        };
        Assert.DoesNotContain(windowsDisk.Partitions, p => p.Kind == PartitionKind.EfiSystem);

        var plan = ClonePlanner.Create(
            windowsDisk,
            target.Info(),
            ReadTable(source.Number),
            new CloneEnvironment { SnapshotsAvailable = true },
            new CloneOptions { VirtualTargetOnly = true, Alignment = AlignmentMode.Never }).Plan;
        Assert.NotNull(plan);
        Assert.Equal(OwnBootKind.NewEfi, plan.OwnBoot);
        Assert.Equal(BusKind.Virtual, plan.Target.Bus);
        Assert.Equal(target.FilePath, plan.Target.Location, ignoreCase: true);
        var efi = Assert.Single(plan.Layout.Created);

        var inventory = new DiskInventory();
        var access = new RecordingAccess(new Win32DiskAccess(virtualTargetOnly: true, inventory));
        CloneResult result;
        try
        {
            result = new CloneExecutor(access, NullLogger.Instance).Execute(plan, null, CancellationToken.None);
        }
        finally
        {
            VirtualDisk.NoteSnapshotUse();
        }

        Assert.True(result.Outcome == CloneOutcome.Succeeded, result.Message);
        Assert.True(result.Verified, result.Message);
        var repair = Assert.Single(access.Finisher.Repairs);
        Assert.True(repair.Uefi);
        Assert.NotEqual(repair.WindowsVolume, repair.SystemVolume);

        // El clon, con identificadores nuevos, convive en línea con el original y tiene su EFI.
        var clone = target.Info();
        Assert.NotEqual(sourceInfo.Identifier, clone.Identifier);
        Assert.False(clone.IsOffline);
        var clonedEfi = Assert.Single(clone.Partitions, p => p.Kind == PartitionKind.EfiSystem);
        Assert.Equal(efi.Offset, clonedEfi.OffsetBytes);
        Assert.Equal(StyleConversion.EfiBytes, clonedEfi.SizeBytes);
        var clonedWindows = clone.Partitions.Single(p => p.Volume?.Label == "ORIGEN").Volume!;
        Assert.True(File.Exists(Path.Combine(clonedWindows.Path, "Windows", "System32", "config", "SYSTEM")));

        // En el archivo: la entrada GPT es de tipo EFI y su volumen, FAT32.
        source.Detach();
        target.Detach();
        var data = target.ReadData();
        var table = PartitionTable.Read(data.AsSpan(0, PartitionTable.HeadBytes), 512);
        Assert.Null(table.Defect);
        var boot = data.AsSpan((int)efi.Offset, 512);
        Assert.True(boot.Slice(0x52, 8).SequenceEqual("FAT32   "u8), "La partición EFI nueva no está formateada en FAT32.");
        Assert.Equal(0xAA55, BinaryPrimitives.ReadUInt16LittleEndian(boot[510..]));
        Assert.Contains(Enumerable.Range(0, 128), i =>
            new Guid(data.AsSpan((2 * 512) + (i * 128), 16)) == PartitionTypes.EfiSystem
            && BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan((2 * 512) + (i * 128) + 32)) == efi.Offset / 512);
    }

    public void Dispose()
    {
        foreach (var disk in _disks)
        {
            disk.Dispose();
        }

        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private VirtualDisk NewDisk(string name, int sizeMiB, string? label = null)
    {
        var disk = VirtualDisk.Create(Path.Combine(_directory, name), sizeMiB, label);
        _disks.Add(disk);
        return disk;
    }

    private static PartitionTableInfo ReadTable(int diskNumber)
    {
        using var device = DiskDevice.OpenDisk(diskNumber, writable: false);
        using var buffer = new AlignedBuffer(PartitionTable.HeadBytes);
        device.Read(0, buffer.Span);
        return PartitionTable.Read(buffer.Span, device.SectorSize);
    }

    /// <summary>Acceso real a los discos, salvo bcdboot, que solo se registra.</summary>
    private sealed class RecordingAccess(IDiskAccess inner) : IDiskAccess
    {
        public RecordingFinisher Finisher { get; } = new(inner.Finisher);

        ITargetFinisher IDiskAccess.Finisher => Finisher;

        public TimeSpan IdentitySettleTime => inner.IdentitySettleTime;

        public IBlockDevice Open(DiskIdentity disk, bool writable) => inner.Open(disk, writable);

        public IDisposable LockVolumes(IReadOnlyList<VolumeRef> volumes, bool dismount) => inner.LockVolumes(volumes, dismount);

        public ISnapshotSet CreateSnapshots(IReadOnlyList<string> volumePaths, int sectorSize) => inner.CreateSnapshots(volumePaths, sectorSize);

        public IVolumeSource OpenVolume(string volumePath, int sectorSize) => inner.OpenVolume(volumePath, sectorSize);

        public bool SetOffline(IBlockDevice target, bool offline) => inner.SetOffline(target, offline);
    }

    private sealed class RecordingFinisher(ITargetFinisher inner) : ITargetFinisher
    {
        public List<BootRepair> Repairs { get; } = [];

        public void RepairBoot(BootRepair repair) => Repairs.Add(repair);

        public int RepairBootInPlace(string windowsVolume, string systemVolume, bool uefi, byte[] windowsIdentity) =>
            throw new NotSupportedException("Esta prueba no repara el arranque en el sitio.");

        public void WriteBootFiles(string windowsDirectory, string systemVolume, bool uefi) =>
            throw new NotSupportedException("Esta prueba no crea archivos de arranque.");

        public IReadOnlyDictionary<long, string> WaitForVolumes(int diskNumber, IReadOnlyCollection<long> partitionOffsets) =>
            inner.WaitForVolumes(diskNumber, partitionOffsets);

        public void FormatVolume(string volumePath, string label, string fileSystem = "NTFS") => inner.FormatVolume(volumePath, label, fileSystem);

        public void SetVolumeLabel(string volumePath, string label) => inner.SetVolumeLabel(volumePath, label);

        public FileCopyResult CopyFiles(string sourceRoot, string targetRoot, CopyExclusions exclusions, bool update, Action<long, string>? progress, CancellationToken cancellation) =>
            inner.CopyFiles(sourceRoot, targetRoot, exclusions, update, progress, cancellation);

        public void ExtendVolume(string volumePath, long partitionBytes, int sectorSize) => inner.ExtendVolume(volumePath, partitionBytes, sectorSize);

        public string? FindWindowsVolume(IEnumerable<string> volumePaths) => inner.FindWindowsVolume(volumePaths);

        public void WaitBeforeRemovingVolumes(Action<int>? secondsLeft = null) => inner.WaitBeforeRemovingVolumes(secondsLeft);

        public void RemoveDriveLetters(IEnumerable<string> volumePaths) => inner.RemoveDriveLetters(volumePaths);

        public char EnsureDriveLetter(string volumePath) => inner.EnsureDriveLetter(volumePath);
    }
}
