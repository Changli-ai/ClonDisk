using System.Buffers.Binary;
using Cloner.Core.Cloning;
using Cloner.Core.Inventory;
using Cloner.Core.Layout;
using Microsoft.Extensions.Logging.Abstractions;
using static Cloner.Core.Tests.Cloning.DiskImages;

namespace Cloner.Core.Tests.Cloning;

/// <summary>
/// Discos MBR con particiones lógicas (dentro de una extendida, encadenadas por EBR) e
/// identificadores nuevos (RF-18). Antes, el plan reconstruía la tabla y el clonado fallaba al
/// ejecutarse, porque la entrada de la extendida no estaba entre las particiones colocadas.
/// </summary>
public class LogicalPartitionTests
{
    private const uint Signature = 0xABCD0001;
    private static readonly CloneEnvironment WithSnapshots = new() { SnapshotsAvailable = true };

    /// <summary>
    /// 48 MiB: primaria de 8 MiB en 1 MiB, extendida de 30 MiB en 10 MiB y, dentro, una lógica de
    /// 20 MiB en 11 MiB, con su EBR en el primer sector de la extendida.
    /// </summary>
    private static (byte[] Image, DiskInfo Disk) LogicalDisk(bool windowsOnLogical = false)
    {
        var image = Mbr(48 * MiB, Signature, (MiB, 8 * MiB));
        var extended = image.AsSpan(446 + 16, 16);
        extended[4] = 0x05;
        BinaryPrimitives.WriteUInt32LittleEndian(extended[8..], (uint)(10 * MiB / Sector));
        BinaryPrimitives.WriteUInt32LittleEndian(extended[12..], (uint)(30 * MiB / Sector));

        var ebr = image.AsSpan((int)(10 * MiB), Sector);
        ebr[446 + 4] = 0x07;
        BinaryPrimitives.WriteUInt32LittleEndian(ebr[(446 + 8)..], (uint)(MiB / Sector));
        BinaryPrimitives.WriteUInt32LittleEndian(ebr[(446 + 12)..], (uint)(20 * MiB / Sector));
        ebr[510] = 0x55;
        ebr[511] = 0xAA;
        new Random(9).NextBytes(image.AsSpan((int)(11 * MiB), (int)(20 * MiB)));

        var logical = TestDisks.Partition(5, 11 * MiB, 20 * MiB, 'L') with { ContainsWindows = windowsOnLogical };
        var disk = TestDisks.Info(1, image,
        [
            TestDisks.Partition(1, MiB, 8 * MiB, 'E'),
            new PartitionInfo { Number = 2, OffsetBytes = 10 * MiB, SizeBytes = 30 * MiB, Kind = PartitionKind.Extended },
            logical,
        ]);
        return (image, disk);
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

    [Theory]
    [InlineData(CloneMode.UsedBlocks)]
    [InlineData(CloneMode.SectorBySector)]
    public void NewIdentifiersKeepTheLogicalPartitionsAndOnlyChangeTheSignature(CloneMode mode)
    {
        var (image, source) = LogicalDisk(windowsOnLogical: true);
        var targetImage = Garbage(48 * MiB);
        var result = ClonePlanner.Create(source, TestDisks.Info(2, targetImage), TestDisks.Table(image), WithSnapshots, new CloneOptions { Mode = mode, NewIdentifiers = true });
        var plan = result.Plan ?? throw new InvalidOperationException(string.Join(" ", result.Problems));

        // En MBR la identidad del disco es solo su firma: la tabla y la cadena de EBR se copian tal cual.
        Assert.False(plan.RebuildsTable);
        var signature = plan.NewIdentity!.MbrSignature!.Value;
        Assert.NotEqual(Signature, signature);
        Assert.Contains(plan.Steps, s => s.WritesData && s.Offset <= 10 * MiB && s.End > 10 * MiB);

        var access = Access(image, targetImage, source);
        access.FakeFinisher.WindowsAt = 11 * MiB;
        var outcome = new CloneExecutor(access, NullLogger.Instance).Execute(plan, null, CancellationToken.None);

        Assert.True(outcome.Outcome == CloneOutcome.Succeeded, outcome.Message);
        Assert.True(outcome.Verified);

        // Mismo MBR (código, entradas y marcas) salvo la firma; mismo EBR y mismos datos.
        Assert.True(targetImage.AsSpan(0, 440).SequenceEqual(image.AsSpan(0, 440)));
        Assert.Equal(signature, BinaryPrimitives.ReadUInt32LittleEndian(targetImage.AsSpan(440)));
        Assert.True(targetImage.AsSpan(444, 68).SequenceEqual(image.AsSpan(444, 68)));
        Assert.True(targetImage.AsSpan((int)(10 * MiB), Sector).SequenceEqual(image.AsSpan((int)(10 * MiB), Sector)));
        Assert.True(targetImage.AsSpan((int)MiB, (int)(8 * MiB)).SequenceEqual(image.AsSpan((int)MiB, (int)(8 * MiB))));
        Assert.True(targetImage.AsSpan((int)(11 * MiB), (int)(20 * MiB)).SequenceEqual(image.AsSpan((int)(11 * MiB), (int)(20 * MiB))));

        // Windows en la lógica: su letra pasa a la firma nueva, en la misma posición.
        var repair = Assert.Single(access.FakeFinisher.Repairs);
        Assert.False(repair.Uefi);
        Assert.Contains(repair.MountedDevicesMap, m => m.Old.AsSpan().SequenceEqual(MountedDevices.MbrValue(Signature, 11 * MiB))
            && m.New.AsSpan().SequenceEqual(MountedDevices.MbrValue(signature, 11 * MiB)));
        Assert.Contains(11 * MiB, access.FakeFinisher.WaitedOffsets);
    }

    [Fact]
    public void ChangingTheLayoutOfLogicalPartitionsIsStillRefusedInThePlan()
    {
        var (image, source) = LogicalDisk();
        var target = TestDisks.Info(2, Garbage(4 * MiB)) with { SizeBytes = 96 * MiB };

        var result = ClonePlanner.Create(source, target, TestDisks.Table(image), WithSnapshots, new CloneOptions { NewIdentifiers = true, Sizing = SizeMode.ExtendMain });

        Assert.Null(result.Plan);
        Assert.Contains(result.Problems, p => p.Contains("particiones lógicas", StringComparison.Ordinal));
    }
}
