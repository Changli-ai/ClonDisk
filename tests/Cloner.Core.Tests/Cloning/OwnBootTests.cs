using System.Buffers.Binary;
using Cloner.Core.Cloning;
using Cloner.Core.Inventory;
using Cloner.Core.Layout;
using Cloner.Core.PartitionTables;
using Microsoft.Extensions.Logging.Abstractions;
using static Cloner.Core.Tests.Cloning.DiskImages;

namespace Cloner.Core.Tests.Cloning;

/// <summary>
/// Arranque propio del clon de un Windows que arranca desde otro disco (su EFI o su partición
/// activa están en otro disco del equipo, caso real del 20/11/2026).
/// </summary>
public class OwnBootTests
{
    private static readonly CloneEnvironment WithSnapshots = new() { SnapshotsAvailable = true };

    /// <summary>GUID único de la partición i (desde 1) en las imágenes GPT de prueba.</summary>
    private static Guid SourcePartitionGuid(int index) => new(index, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]);

    private static PartitionInfo Windows(int number, long offset, long size) =>
        TestDisks.Partition(number, offset, size, 'C') with { ContainsWindows = true };

    /// <summary>Partición EFI vieja del propio disco: no es la del arranque en uso.</summary>
    private static PartitionInfo StaleEfi(int number, long offset, long size)
    {
        var partition = TestDisks.Partition(number, offset, size) with { Kind = PartitionKind.EfiSystem };
        return partition with { Volume = partition.Volume! with { FileSystem = "FAT32" } };
    }

    private static PartitionInfo Msr(int number, long offset, long size) =>
        TestDisks.Partition(number, offset, size) with { Kind = PartitionKind.MicrosoftReserved, Volume = null };

    /// <summary>Disco con el Windows en uso, cuyo arranque está en otro disco.</summary>
    private static DiskInfo WindowsDisk(byte[] image, params PartitionInfo[] partitions) =>
        TestDisks.Info(1, image, partitions) with { ContainsWindows = true, ContainsBootLoader = false };

    private static ClonePlan PlanOrThrow(DiskInfo source, byte[] image, DiskInfo target, CloneOptions? options = null)
    {
        var result = ClonePlanner.Create(source, target, TestDisks.Table(image), WithSnapshots, options ?? new CloneOptions());
        return result.Plan ?? throw new InvalidOperationException(string.Join(" ", result.Problems));
    }

    [Fact]
    public void GptWindowsWithoutEfiGetsANewEfiBehindItsPartitions()
    {
        var image = Gpt(160 * MiB, Guid.NewGuid(), (MiB, 30 * MiB));
        var source = WindowsDisk(image, Windows(1, MiB, 30 * MiB));
        var targetImage = Garbage(160 * MiB);

        var plan = PlanOrThrow(source, image, TestDisks.Info(2, targetImage));

        // El plan revisable (RS-03) dice qué se añade, que se rehace el arranque y por qué cambian los identificadores.
        Assert.Equal(OwnBootKind.NewEfi, plan.OwnBoot);
        var efi = Assert.Single(plan.Layout.Created);
        Assert.Equal(PartitionKind.EfiSystem, efi.Kind);
        Assert.Equal(31 * MiB, efi.Offset);
        Assert.Equal(StyleConversion.EfiBytes, efi.Size);
        var windows = Assert.Single(plan.Layout.Placements);
        Assert.False(windows.Moves || windows.Grows || windows.Shrinks);
        Assert.NotNull(plan.NewIdentity);
        Assert.Single(plan.NewIdentity!.CreatedGuids);
        Assert.Contains(plan.Steps, s => s.Kind == CloneStepKind.Clear && s.Offset == efi.Offset);
        Assert.Contains(plan.Warnings, w => w.Contains("se le crea una partición EFI de 100 MB", StringComparison.Ordinal) && w.Contains("bcdboot (UEFI)", StringComparison.Ordinal));
        Assert.Contains(plan.Warnings, w => w.Contains("identificadores de disco y de partición nuevos, aunque no se hayan pedido", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Warnings, w => w.Contains("mismo identificador", StringComparison.Ordinal));
        Assert.Contains(CloneText.Layout(plan), l => l.Contains("Partición EFI nueva", StringComparison.Ordinal));
        Assert.Contains("partición EFI nueva", CloneText.OwnBoot(plan), StringComparison.Ordinal);

        var access = Access(image, targetImage, source);
        access.FakeFinisher.WindowsAt = MiB;
        var result = new CloneExecutor(access, NullLogger.Instance).Execute(plan, null, CancellationToken.None);

        Assert.True(result.Outcome == CloneOutcome.Succeeded, result.Message);
        Assert.True(result.BootRebuilt);
        Assert.Contains("propio arranque", result.Message, StringComparison.Ordinal);
        var finisher = access.FakeFinisher;
        Assert.Contains((FakeFinisher.VolumeAt(efi.Offset), "EFI"), finisher.Formatted);
        Assert.Contains("FAT32", finisher.FileSystems);

        // bcdboot en modo UEFI hacia la EFI nueva, con C: traducida al GUID nuevo de su partición.
        var repair = Assert.Single(finisher.Repairs);
        Assert.True(repair.Uefi);
        Assert.Equal(FakeFinisher.VolumeAt(efi.Offset), repair.SystemVolume);
        Assert.Equal(FakeFinisher.VolumeAt(MiB), repair.WindowsVolume);
        var map = Assert.Single(repair.MountedDevicesMap);
        Assert.Equal(MountedDevices.GptValue(SourcePartitionGuid(1)), map.Old);
        Assert.Equal(MountedDevices.GptValue(plan.NewIdentity.PartitionGuids[MiB]), map.New);

        // Tabla definitiva: Windows conserva su entrada (y su número) y la EFI ocupa la siguiente, ya como EFI.
        Assert.Equal(1, finisher.QuietWaits);
        var table = TestDisks.Table(targetImage);
        Assert.Null(table.Defect);
        Assert.Equal(plan.NewIdentity.DiskGuid, table.Gpt!.DiskGuid);
        var first = targetImage.AsSpan(2 * Sector, 128);
        Assert.Equal(BasicDataType, new Guid(first[..16]));
        Assert.Equal(plan.NewIdentity.PartitionGuids[MiB], new Guid(first.Slice(16, 16)));
        var second = targetImage.AsSpan((2 * Sector) + 128, 128);
        Assert.Equal(PartitionTypes.EfiSystem, new Guid(second[..16]));
        Assert.Equal(plan.NewIdentity.CreatedGuids[0], new Guid(second.Slice(16, 16)));
        Assert.Equal(efi.Offset / Sector, BinaryPrimitives.ReadInt64LittleEndian(second[32..]));
        Assert.Equal((efi.End / Sector) - 1, BinaryPrimitives.ReadInt64LittleEndian(second[40..]));
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(second[48..]));

        // La GPT de respaldo del final coincide con la principal.
        var lastLba = (160 * MiB / Sector) - 1;
        Assert.True(targetImage.AsSpan((int)((lastLba - 32) * Sector), 128 * 128).SequenceEqual(targetImage.AsSpan(2 * Sector, 128 * 128)));
    }

    [Fact]
    public void TheProvisionalTableShowsTheNewEfiAsDataWithoutDriveLetter()
    {
        var image = Gpt(160 * MiB, Guid.NewGuid(), (MiB, 30 * MiB));
        var source = WindowsDisk(image, Windows(1, MiB, 30 * MiB));
        var plan = PlanOrThrow(source, image, TestDisks.Info(2, Garbage(160 * MiB)));
        var head = image.AsSpan(0, PartitionTable.HeadBytes);

        var built = TableBuilder.Build(head, plan.SourceTable, plan.Layout, 160 * MiB / Sector, Sector, plan.NewIdentity, provisional: true);

        // Así Windows monta la EFI vacía para formatearla en FAT32, sin darle letra.
        var efi = built.Head.AsSpan((2 * Sector) + 128, 128);
        Assert.Equal(BasicDataType, new Guid(efi[..16]));
        Assert.Equal(TableBuilder.NoDriveLetterAttribute, BinaryPrimitives.ReadUInt64LittleEndian(efi[48..]));
    }

    [Fact]
    public void WithExtendMainTheEfiStaysAtTheEndOfTheGrownDisk()
    {
        var image = Gpt(160 * MiB, Guid.NewGuid(), (MiB, 30 * MiB));
        var source = WindowsDisk(image, Windows(1, MiB, 30 * MiB));
        var target = TestDisks.Info(2, Garbage(4 * MiB)) with { SizeBytes = 400 * MiB };

        var plan = PlanOrThrow(source, image, target, new CloneOptions { Sizing = SizeMode.ExtendMain });

        var windows = Assert.Single(plan.Layout.Placements);
        var efi = Assert.Single(plan.Layout.Created);
        Assert.True(windows.Grows);
        Assert.Equal(efi.Offset, windows.TargetEnd);
        Assert.Equal(0, efi.Offset % MiB);
        Assert.True(efi.End <= (400 * MiB) - (33 * Sector));
        Assert.True(efi.End > (400 * MiB) - (33 * Sector) - MiB, "Entre la EFI y la GPT de respaldo no debería quedar espacio sin usar.");
    }

    [Fact]
    public void WithoutRoomForTheEfiTheCloneKeepsItsLayoutAndSaysWhatSizeIsNeeded()
    {
        // Destino igual de grande y lleno: la EFI obligaría a reducir C: y a copiarla archivo a archivo.
        var image = Gpt(48 * MiB, Guid.NewGuid(), (MiB, 40 * MiB));
        var source = WindowsDisk(image, Windows(1, MiB, 40 * MiB));

        var plan = PlanOrThrow(source, image, TestDisks.Info(2, Garbage(48 * MiB)));

        Assert.Equal(OwnBootKind.None, plan.OwnBoot);
        Assert.Empty(plan.Layout.Created);
        Assert.Null(plan.NewIdentity);
        Assert.Empty(plan.FileSteps);
        Assert.Contains(plan.Warnings, w => w.Contains("está en otro disco", StringComparison.Ordinal) && w.Contains("al menos 142 MB", StringComparison.Ordinal));
        Assert.Contains(plan.Warnings, w => w.Contains("mismo identificador", StringComparison.Ordinal));
    }

    [Fact]
    public void SectorBySectorNeverShrinksToMakeRoomForTheEfi()
    {
        var image = Gpt(4 * MiB, Guid.NewGuid());
        var windows = Windows(1, MiB, 390 * MiB);
        var source = WindowsDisk(image, windows) with { SizeBytes = 400 * MiB };
        var target = TestDisks.Info(2, Garbage(4 * MiB)) with { SizeBytes = 400 * MiB };

        var plan = PlanOrThrow(source, image, target, new CloneOptions { Mode = CloneMode.SectorBySector });

        Assert.Equal(OwnBootKind.None, plan.OwnBoot);
        Assert.Contains(plan.Warnings, w => w.Contains("no cabe una partición EFI propia", StringComparison.Ordinal));
    }

    [Fact]
    public void ASmallerTargetThatAlreadyShrinksAlsoMakesRoomForTheEfi()
    {
        var image = Gpt(4 * MiB, Guid.NewGuid());
        var windows = Windows(1, MiB, 390 * MiB);
        var source = WindowsDisk(image, windows) with { SizeBytes = 400 * MiB };
        var target = TestDisks.Info(2, Garbage(4 * MiB)) with { SizeBytes = 330 * MiB };

        var plan = PlanOrThrow(source, image, target);

        Assert.Equal(OwnBootKind.NewEfi, plan.OwnBoot);
        var placement = Assert.Single(plan.Layout.Placements);
        Assert.True(placement.Shrinks);
        var efi = Assert.Single(plan.Layout.Created);
        Assert.True(placement.TargetEnd <= efi.Offset);
        Assert.True(efi.End <= (330 * MiB) - (33 * Sector));
        Assert.Single(plan.FileSteps);
    }

    [Fact]
    public void GptWindowsWithAStaleEfiOfItsOwnRebuildsThatEfi()
    {
        var image = Gpt(48 * MiB, Guid.NewGuid(), (MiB, 8 * MiB), (9 * MiB, 4 * MiB), (13 * MiB, 30 * MiB));
        var source = WindowsDisk(image, StaleEfi(1, MiB, 8 * MiB), Msr(2, 9 * MiB, 4 * MiB), Windows(3, 13 * MiB, 30 * MiB));
        var targetImage = Garbage(48 * MiB);

        var plan = PlanOrThrow(source, image, TestDisks.Info(2, targetImage));

        Assert.Equal(OwnBootKind.ExistingEfi, plan.OwnBoot);
        Assert.Empty(plan.Layout.Created);
        Assert.NotNull(plan.NewIdentity);
        Assert.Contains(plan.Warnings, w => w.Contains("la partición EFI de este disco no es la que usa el equipo", StringComparison.Ordinal));

        var access = Access(image, targetImage, source);
        access.FakeFinisher.WindowsAt = 13 * MiB;
        var result = new CloneExecutor(access, NullLogger.Instance).Execute(plan, null, CancellationToken.None);

        Assert.True(result.Outcome == CloneOutcome.Succeeded, result.Message);
        Assert.True(result.BootRebuilt);
        var repair = Assert.Single(access.FakeFinisher.Repairs);
        Assert.True(repair.Uefi);
        Assert.Equal(FakeFinisher.VolumeAt(MiB), repair.SystemVolume);
        Assert.Equal(FakeFinisher.VolumeAt(13 * MiB), repair.WindowsVolume);
        Assert.Contains(repair.MountedDevicesMap, m => m.Old.AsSpan().SequenceEqual(MountedDevices.GptValue(SourcePartitionGuid(3)))
            && m.New.AsSpan().SequenceEqual(MountedDevices.GptValue(plan.NewIdentity!.PartitionGuids[13 * MiB])));
        Assert.Empty(access.FakeFinisher.Formatted);
        Assert.Equal(plan.NewIdentity!.DiskGuid, TestDisks.Table(targetImage).Gpt!.DiskGuid);
    }

    [Fact]
    public void MbrWindowsBecomesTheActivePartitionWithBootCode()
    {
        var image = Mbr(48 * MiB, 0xCAFE0003, (MiB, 8 * MiB), (9 * MiB, 30 * MiB));
        image[446] = 0x80;  // Una partición de datos vieja estaba marcada como activa.
        var old = TestDisks.Partition(1, MiB, 8 * MiB, 'D') with { IsActive = true };
        var source = WindowsDisk(image, old, Windows(2, 9 * MiB, 30 * MiB));
        var targetImage = Garbage(48 * MiB);

        var plan = PlanOrThrow(source, image, TestDisks.Info(2, targetImage));

        Assert.Equal(OwnBootKind.ActiveWindows, plan.OwnBoot);
        Assert.Equal(2, plan.Layout.Active?.Number);
        Assert.NotNull(plan.NewIdentity?.MbrSignature);
        Assert.Contains(CloneText.Layout(plan), l => l.StartsWith("Partición 2 (C:)", StringComparison.Ordinal) && l.Contains("activa", StringComparison.Ordinal));
        Assert.Contains(plan.Warnings, w => w.Contains("bcdboot (BIOS)", StringComparison.Ordinal));

        var access = Access(image, targetImage, source);
        access.FakeFinisher.WindowsAt = 9 * MiB;
        var result = new CloneExecutor(access, NullLogger.Instance).Execute(plan, null, CancellationToken.None);

        Assert.True(result.Outcome == CloneOutcome.Succeeded, result.Message);
        Assert.Equal(0x00, targetImage[446]);
        Assert.Equal(0x80, targetImage[446 + 16]);
        Assert.True(targetImage.AsSpan(0, MbrBootCode.Length).SequenceEqual(MbrBootCode.Create()), "Sin código de Windows en el origen, el MBR lleva el de ClonDisk.");
        Assert.Equal(plan.NewIdentity!.MbrSignature!.Value, BinaryPrimitives.ReadUInt32LittleEndian(targetImage.AsSpan(440)));

        // bcdboot en modo BIOS sobre la propia partición de Windows.
        var repair = Assert.Single(access.FakeFinisher.Repairs);
        Assert.False(repair.Uefi);
        Assert.Equal(FakeFinisher.VolumeAt(9 * MiB), repair.SystemVolume);
        Assert.Equal(repair.WindowsVolume, repair.SystemVolume);
        Assert.Contains(repair.MountedDevicesMap, m => m.Old.AsSpan().SequenceEqual(MountedDevices.MbrValue(0xCAFE0003, 9 * MiB))
            && m.New.AsSpan().SequenceEqual(MountedDevices.MbrValue(plan.NewIdentity.MbrSignature.Value, 9 * MiB)));
    }

    [Fact]
    public void AnExistingWindowsMbrBootCodeIsKept()
    {
        var image = Mbr(48 * MiB, 0xCAFE0004, (9 * MiB, 30 * MiB));
        var code = new byte[MbrBootCode.Length];
        new Random(7).NextBytes(code);
        "Invalid partition table"u8.CopyTo(code.AsSpan(300));
        code.CopyTo(image, 0);
        var source = WindowsDisk(image, Windows(1, 9 * MiB, 30 * MiB));
        var plan = PlanOrThrow(source, image, TestDisks.Info(2, Garbage(48 * MiB)));

        var built = TableBuilder.Build(image.AsSpan(0, PartitionTable.HeadBytes), plan.SourceTable, plan.Layout, 48 * MiB / Sector, Sector, plan.NewIdentity);

        Assert.True(built.Head.AsSpan(0, MbrBootCode.Length).SequenceEqual(code));
        Assert.Equal(0x80, built.Head[446]);
    }

    [Fact]
    public void MbrWithLogicalPartitionsKeepsTheWarning()
    {
        var image = Mbr(48 * MiB, 0xCAFE0005, (MiB, 8 * MiB));
        var extended = TestDisks.Partition(2, 10 * MiB, 30 * MiB) with { Kind = PartitionKind.Extended, Volume = null };
        var source = WindowsDisk(image, Windows(1, MiB, 8 * MiB), extended);

        var result = ClonePlanner.Create(source, TestDisks.Info(2, Garbage(48 * MiB)), TestDisks.Table(image), WithSnapshots, new CloneOptions());

        Assert.Equal(OwnBootKind.None, result.Plan?.OwnBoot ?? OwnBootKind.None);
        Assert.Contains(result.Warnings, w => w.Contains("particiones lógicas", StringComparison.Ordinal));
    }

    [Fact]
    public void AFailedBcdbootStillFinishesTheCloneAndSaysHowToRepairIt()
    {
        var image = Gpt(160 * MiB, Guid.NewGuid(), (MiB, 30 * MiB));
        var source = WindowsDisk(image, Windows(1, MiB, 30 * MiB));
        var targetImage = Garbage(160 * MiB);
        var plan = PlanOrThrow(source, image, TestDisks.Info(2, targetImage));
        var access = Access(image, targetImage, source);
        access.FakeFinisher.WindowsAt = MiB;
        access.FakeFinisher.RepairFailure = new CloneException("bcdboot no pudo rehacer el arranque del clon: fallo simulado.");

        var result = new CloneExecutor(access, NullLogger.Instance).Execute(plan, null, CancellationToken.None);

        Assert.True(result.Outcome == CloneOutcome.Succeeded, result.Message);
        Assert.False(result.BootRebuilt);
        Assert.Contains("fallo simulado", result.Message, StringComparison.Ordinal);
        Assert.Contains("Reparar el arranque", result.Message, StringComparison.Ordinal);

        // La tabla definitiva se escribe igual: la EFI figura como EFI, lista para «Reparar el arranque».
        Assert.Equal(PartitionTypes.EfiSystem, new Guid(targetImage.AsSpan((2 * Sector) + 128, 16)));
    }

    [Fact]
    public void AWindowsThatBootsFromItsOwnDiskIsUnchanged()
    {
        var image = Gpt(160 * MiB, Guid.NewGuid(), (MiB, 30 * MiB));
        var source = WindowsDisk(image, Windows(1, MiB, 30 * MiB)) with { ContainsBootLoader = true };

        var plan = PlanOrThrow(source, image, TestDisks.Info(2, Garbage(160 * MiB)));

        Assert.Equal(OwnBootKind.None, plan.OwnBoot);
        Assert.Null(plan.NewIdentity);
        Assert.Empty(plan.Layout.Created);
    }

    [Fact]
    public void ConvertingAlreadyGivesTheCloneItsOwnBoot()
    {
        var image = Mbr(160 * MiB, 0xCAFE0006, (MiB, 30 * MiB));
        var source = WindowsDisk(image, Windows(1, MiB, 30 * MiB));

        var plan = PlanOrThrow(source, image, TestDisks.Info(2, Garbage(160 * MiB)), new CloneOptions { TargetStyle = PartitionStyle.Gpt });

        Assert.Equal(OwnBootKind.None, plan.OwnBoot);
        Assert.Single(plan.Layout.Created, c => c.Kind == PartitionKind.EfiSystem);
        Assert.Contains(plan.Warnings, w => w.Contains("al convertir la tabla, el clon recibe su propio arranque", StringComparison.Ordinal));
    }

    private static FakeDiskAccess Access(byte[] sourceImage, byte[] targetImage, DiskInfo source)
    {
        var access = new FakeDiskAccess();
        access.Disks[1] = new MemoryDisk(sourceImage);
        access.Disks[2] = new MemoryDisk(targetImage);
        foreach (var partition in source.Partitions.Where(p => p.Volume is not null))
        {
            access.Volumes[partition.Volume!.Path] = (1, partition.OffsetBytes, partition.SizeBytes, null);
        }

        return access;
    }
}
