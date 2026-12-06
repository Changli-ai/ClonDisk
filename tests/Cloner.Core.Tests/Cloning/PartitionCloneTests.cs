using System.Buffers.Binary;
using System.IO.Hashing;
using Cloner.Core.Cloning;
using Cloner.Core.Devices;
using Cloner.Core.Inventory;
using Cloner.Core.Layout;
using Cloner.Core.PartitionTables;
using Microsoft.Extensions.Logging.Abstractions;
using static Cloner.Core.Tests.Cloning.DiskImages;

namespace Cloner.Core.Tests.Cloning;

/// <summary>Copia de una partición a otro disco (RF-15): planificación, tabla del destino y ejecución.</summary>
public class PartitionCloneTests
{
    private static readonly Guid SourceGuid = new("cccccccc-1111-2222-3333-444444444444");
    private static readonly Guid TargetGuid = new("dddddddd-1111-2222-3333-444444444444");
    private static readonly CloneEnvironment NoSnapshots = new();
    private static readonly CloneEnvironment WithSnapshots = new() { SnapshotsAvailable = true };

    /// <summary>
    /// Origen GPT con una partición de datos E: y destino GPT de 64 MiB con una partición F: de
    /// 1 a 9 MiB (o del tamaño indicado) y el resto libre.
    /// </summary>
    private sealed class Setup
    {
        public Setup(
            long sourcePartition = 20 * MiB,
            long targetPartition = 8 * MiB,
            long targetSize = 64 * MiB,
            bool mbrTarget = false,
            long? usedBytes = null)
        {
            SourceImage = Gpt(sourcePartition + (4 * MiB), SourceGuid, (MiB, sourcePartition));
            BootSectorAt(SourceImage, MiB);
            BootSectorAt(SourceImage, MiB + sourcePartition - Sector);
            OriginalSource = (byte[])SourceImage.Clone();
            TargetImage = mbrTarget
                ? Mbr(targetSize, 0x01020304, (MiB, targetPartition))
                : Gpt(targetSize, TargetGuid, (MiB, targetPartition));
            OriginalTarget = (byte[])TargetImage.Clone();

            var partition = TestDisks.Partition(1, MiB, sourcePartition, 'E', "Datos");
            if (usedBytes is { } used)
            {
                partition = partition with { Volume = partition.Volume! with { FreeBytes = sourcePartition - used } };
            }

            SourceDisk = TestDisks.Info(1, SourceImage, [partition]);
            TargetDisk = TestDisks.Info(2, TargetImage, [TestDisks.Partition(1, MiB, targetPartition, 'F', "Viejo")]);
            Source = new MemoryDisk(SourceImage);
            Target = new MemoryDisk(TargetImage);
            Access.Disks[1] = Source;
            Access.Disks[2] = Target;
            Access.Volumes[partition.Volume!.Path] = (1, MiB, sourcePartition, null);
        }

        public byte[] SourceImage { get; }
        public byte[] OriginalSource { get; }
        public byte[] TargetImage { get; }
        public byte[] OriginalTarget { get; }
        public DiskInfo SourceDisk { get; set; }
        public DiskInfo TargetDisk { get; set; }
        public MemoryDisk Source { get; }
        public MemoryDisk Target { get; }
        public FakeDiskAccess Access { get; } = new();

        public PartitionClonePlanResult Plan(
            PartitionCloneOptions? options = null,
            CloneEnvironment? environment = null,
            int? replace = null,
            long? freeOffset = null) =>
            PartitionClonePlanner.Create(
                SourceDisk,
                SourceImage[..PartitionTable.HeadBytes],
                TargetDisk,
                TargetImage[..PartitionTable.HeadBytes],
                environment ?? NoSnapshots,
                new PartitionCloneRequest { SourceDisk = 1, SourcePartition = 1, TargetDisk = 2, TargetPartition = replace, FreeOffset = freeOffset },
                options ?? new PartitionCloneOptions());

        public PartitionClonePlan PlanOrThrow(PartitionCloneOptions? options = null, CloneEnvironment? environment = null, int? replace = null)
        {
            var result = Plan(options, environment, replace);
            return result.Plan ?? throw new InvalidOperationException(string.Join(" ", result.Problems));
        }

        public CloneResult Run(PartitionClonePlan plan, CancellationToken cancellation = default) =>
            new PartitionCloneExecutor(Access, NullLogger.Instance).Execute(plan, null, cancellation);
    }

    /// <summary>Pone un sector de arranque NTFS mínimo (firma y marca 55 AA) en la imagen.</summary>
    private static void BootSectorAt(byte[] image, long offset)
    {
        "NTFS    "u8.CopyTo(image.AsSpan((int)offset + 3));
        image[offset + 510] = 0x55;
        image[offset + 511] = 0xAA;
    }

    private static uint HiddenSectors(byte[] image, long offset) => BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan((int)offset + 0x1C));

    private static IReadOnlyList<TableEntry> Entries(byte[] image)
    {
        var table = TestDisks.Table(image);
        Assert.Null(table.Defect);
        return PartitionEntries.Read(image.AsSpan(0, PartitionTable.HeadBytes), table, Sector);
    }

    /// <summary>La GPT de respaldo (al final) es válida y tiene las mismas entradas que la principal.</summary>
    private static void AssertBackupMatches(byte[] image)
    {
        var primary = TestDisks.Table(image).Gpt!;
        var backup = GptHeader.TryParse(image.AsSpan((int)(primary.AlternateLba * Sector), Sector));
        Assert.NotNull(backup);
        Assert.Equal(primary.EntriesCrc, backup.EntriesCrc);
        var entries = image.AsSpan((int)(backup.PartitionEntryLba * Sector), primary.EntriesSectors * Sector);
        Assert.True(backup.EntriesMatch(entries));
    }

    [Fact]
    public void FreeSpaceListsAlignedGapsAndIgnoresSmallOnes()
    {
        var image = Gpt(64 * MiB, TargetGuid, (MiB, 8 * MiB), (9 * MiB + (512 * 1024), 10 * MiB));
        var disk = TestDisks.Info(2, image,
        [
            TestDisks.Partition(1, MiB, 8 * MiB),
            TestDisks.Partition(2, 9 * MiB + (512 * 1024), 10 * MiB),
        ]);

        var regions = FreeSpace.Find(disk);

        // El hueco de medio MiB entre las dos particiones no cuenta; el del final empieza alineado.
        var region = Assert.Single(regions);
        Assert.Equal(20 * MiB, region.Offset);
        Assert.Equal((64 * MiB) - (33 * Sector) - (20 * MiB), region.SizeBytes);
        Assert.Null(FreeSpace.WhyNoNewPartition(disk));
    }

    [Fact]
    public void FullMbrTableAdmitsNoMorePartitions()
    {
        var image = Mbr(64 * MiB, 1, (MiB, MiB), (2 * MiB, MiB), (3 * MiB, MiB), (4 * MiB, MiB));
        var disk = TestDisks.Info(2, image, [.. Enumerable.Range(1, 4).Select(i => TestDisks.Partition(i, i * MiB, MiB))]);

        Assert.NotNull(FreeSpace.WhyNoNewPartition(disk));
        var setup = new Setup { TargetDisk = disk };
        Assert.NotEmpty(setup.Plan().Problems);
    }

    [Fact]
    public void AddingAndRemovingAnEntryRestoresTheOriginalTable()
    {
        foreach (var image in new[] { Gpt(64 * MiB, TargetGuid, (MiB, 8 * MiB)), Mbr(64 * MiB, 7, (MiB, 8 * MiB)) })
        {
            var table = TestDisks.Table(image);
            var length = PartitionEntries.Length(table, Sector);
            var type = new ConvertedType(PartitionTypes.BasicData, 0, "Datos", 0x07);

            var added = PartitionEntries.Add(image, table, Sector, 16 * MiB, 8 * MiB, type, Guid.NewGuid(), noDriveLetter: false);
            var entries = PartitionEntries.Read(added.Head, table, Sector);
            Assert.Equal(2, entries.Count);
            Assert.Contains(entries, e => e.Offset == 16 * MiB && e.Size == 8 * MiB);

            var removed = PartitionEntries.Remove(added.Head, table, Sector, 16 * MiB);
            Assert.Equal(image[..length], removed.Head);
            if (table.Gpt is { } gpt)
            {
                Assert.Equal(image[(int)((gpt.AlternateLba - gpt.EntriesSectors) * Sector)..], removed.Backup);
            }
        }
    }

    [Fact]
    public void PlanToFreeSpaceCreatesAPartitionOfTheSourceSize()
    {
        var setup = new Setup();

        var plan = setup.PlanOrThrow();

        Assert.True(plan.CreatesPartition);
        Assert.Null(plan.Replaced);
        Assert.Equal(9 * MiB, plan.TargetOffset);
        Assert.Equal(20 * MiB, plan.TargetSize);
        Assert.False(plan.CopiesFiles);
        Assert.False(plan.Extends);
        Assert.Contains(plan.Warnings, w => w.Contains("partición nueva", StringComparison.Ordinal));
        Assert.Equal(PartitionTypes.BasicData, plan.EntryType.GptType);
    }

    [Fact]
    public void FillingTheFreeSpaceGrowsTheCopy()
    {
        var setup = new Setup();

        var plan = setup.PlanOrThrow(new PartitionCloneOptions { FillFreeSpace = true });

        Assert.Equal(plan.FreeRegion!.SizeBytes, plan.TargetSize);
        Assert.True(plan.Extends);
    }

    [Fact]
    public void ReplacingAPartitionKeepsItsPlaceAndSize()
    {
        var setup = new Setup(targetPartition: 24 * MiB);

        var plan = setup.PlanOrThrow(replace: 1);

        Assert.False(plan.CreatesPartition);
        Assert.Equal(1, plan.Replaced!.Number);
        Assert.Equal(MiB, plan.TargetOffset);
        Assert.Equal(24 * MiB, plan.TargetSize);
        Assert.True(plan.Extends);
        Assert.False(plan.ChangesEntryType);
        Assert.Contains(plan.Warnings, w => w.Contains("Se borrará todo el contenido de la partición 1", StringComparison.Ordinal));
    }

    [Fact]
    public void UnsafeOrImpossibleCopiesAreRefused()
    {
        var setup = new Setup();

        // El mismo disco.
        setup.TargetDisk = setup.TargetDisk with { Number = 1 };
        Assert.Contains("otro disco", Assert.Single(setup.Plan().Problems), StringComparison.Ordinal);

        // El disco del Windows en uso no puede ser destino (RS-02).
        setup.TargetDisk = TestDisks.Info(2, setup.TargetImage, [TestDisks.Partition(1, MiB, 8 * MiB, 'C')]) with { ContainsWindows = true };
        Assert.Contains(setup.Plan().Problems, p => p.Contains("disco del sistema", StringComparison.Ordinal));

        // Solo se sustituyen particiones de datos.
        setup.TargetDisk = TestDisks.Info(2, setup.TargetImage, [TestDisks.Partition(1, MiB, 8 * MiB) with { Kind = PartitionKind.Recovery }]);
        Assert.Contains("partición de datos", Assert.Single(setup.Plan(replace: 1).Problems), StringComparison.Ordinal);

        // La reservada de Microsoft no se copia.
        var msr = new Setup();
        msr.SourceDisk = msr.SourceDisk with { Partitions = [msr.SourceDisk.Partitions[0] with { Kind = PartitionKind.MicrosoftReserved, Volume = null }] };
        Assert.Contains(msr.Plan().Problems, p => p.Contains("MSR", StringComparison.Ordinal));

        // Solo destinos virtuales en pruebas.
        var physical = new Setup();
        physical.TargetDisk = physical.TargetDisk with { Bus = BusKind.Sata };
        Assert.Contains(physical.Plan(new PartitionCloneOptions { VirtualTargetOnly = true }).Problems, p => p.Contains("virtuales", StringComparison.Ordinal));
    }

    [Fact]
    public void SmallerTargetNeedsRoomForTheDataAndTheSmartCopy()
    {
        // 64 MiB con 32 MiB en uso: hacen falta al menos 48 MiB (lo usado más 16 MiB).
        var setup = new Setup(sourcePartition: 64 * MiB, targetPartition: 40 * MiB, targetSize: 100 * MiB);

        var tooSmall = setup.Plan(replace: 1, environment: WithSnapshots);
        Assert.Contains(tooSmall.Problems, p => p.Contains("hacen falta al menos 48", StringComparison.Ordinal));

        var free = setup.PlanOrThrow(environment: WithSnapshots);
        Assert.True(free.CopiesFiles);
        Assert.Equal(free.FreeRegion!.SizeBytes, free.TargetSize);

        var sector = setup.Plan(new PartitionCloneOptions { Mode = CloneMode.SectorBySector }, WithSnapshots);
        Assert.Contains(sector.Problems, p => p.Contains("sector a sector", StringComparison.Ordinal));
    }

    [Fact]
    public void GptPartitionCopiedToAnMbrDiskGetsTheMbrDataType()
    {
        var setup = new Setup(mbrTarget: true);

        var plan = setup.PlanOrThrow();
        Assert.Equal(0x07, plan.EntryType.MbrType);

        var result = setup.Run(plan);

        Assert.Equal(CloneOutcome.Succeeded, result.Outcome);
        var entry = Assert.Single(Entries(setup.TargetImage), e => e.Offset == 9 * MiB);
        Assert.Equal(0x07, entry.MbrType);
        Assert.Equal(20 * MiB, entry.Size);
        Assert.Equal(setup.OriginalTarget[440..444], setup.TargetImage[440..444]);
    }

    [Fact]
    public void CopyToFreeSpaceWritesTheDataThenItsBootSectorAndTheEntryLast()
    {
        var setup = new Setup();
        var plan = setup.PlanOrThrow();

        var result = setup.Run(plan);

        Assert.Equal(CloneOutcome.Succeeded, result.Outcome);
        Assert.True(result.Verified);

        // Los datos son los del origen, salvo el campo que dice dónde empieza la partición.
        var copy = setup.TargetImage.AsSpan((int)(9 * MiB), (int)(20 * MiB)).ToArray();
        var original = setup.OriginalSource.AsSpan((int)MiB, (int)(20 * MiB)).ToArray();
        Assert.Equal((uint)(9 * MiB / Sector), HiddenSectors(copy, 0));
        Assert.Equal((uint)(9 * MiB / Sector), HiddenSectors(copy, (20 * MiB) - Sector));
        copy.AsSpan(0x1C, 4).Clear();
        original.AsSpan(0x1C, 4).Clear();
        copy.AsSpan((int)(20 * MiB) - Sector + 0x1C, 4).Clear();
        original.AsSpan((int)(20 * MiB) - Sector + 0x1C, 4).Clear();
        Assert.Equal(XxHash128.Hash(original), XxHash128.Hash(copy));

        // La tabla conserva la partición que había y gana la nueva; la de respaldo coincide.
        var entries = Entries(setup.TargetImage);
        Assert.Equal(2, entries.Count);
        var created = Assert.Single(entries, e => e.Offset == 9 * MiB);
        Assert.Equal(20 * MiB, created.Size);
        Assert.Equal(PartitionTypes.BasicData, created.GptType);
        Assert.Equal(0UL, created.Attributes);
        AssertBackupMatches(setup.TargetImage);
        Assert.Equal(TargetGuid, TestDisks.Table(setup.TargetImage).Gpt!.DiskGuid);

        // La partición F: no se ha tocado y la tabla es lo último que se escribe.
        Assert.Equal(setup.OriginalTarget.AsSpan((int)MiB, (int)(8 * MiB)).ToArray(), setup.TargetImage.AsSpan((int)MiB, (int)(8 * MiB)).ToArray());
        Assert.Equal(0, setup.Target.Writes[^1].Offset);
        Assert.Equal(setup.OriginalSource, setup.SourceImage);
        Assert.Contains(FakeFinisher.VolumeAt(9 * MiB), setup.Access.FakeFinisher.LettersAssigned);
        Assert.Contains("Q:", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReplacingAPartitionLocksItCopiesIntoItAndGrowsTheCopy()
    {
        var setup = new Setup(targetPartition: 24 * MiB);
        var plan = setup.PlanOrThrow(replace: 1);

        var result = setup.Run(plan);

        Assert.Equal(CloneOutcome.Succeeded, result.Outcome);
        // El origen se bloquea sin desmontar; la partición sustituida, desmontada.
        var (volumes, _) = Assert.Single(setup.Access.Locks, l => l.Dismount);
        Assert.Equal(setup.TargetDisk.Partitions[0].Volume!.Path, Assert.Single(volumes).Path);

        Assert.Equal((uint)(MiB / Sector), HiddenSectors(setup.TargetImage, MiB));
        Assert.Equal(setup.OriginalSource.AsSpan((int)(2 * MiB), (int)(18 * MiB)).ToArray(), setup.TargetImage.AsSpan((int)(2 * MiB), (int)(18 * MiB)).ToArray());

        // La entrada no cambia (mismo tipo) y la copia se amplía a toda la partición.
        Assert.Equal(setup.OriginalTarget[..(34 * Sector)], setup.TargetImage[..(34 * Sector)]);
        Assert.Equal((FakeFinisher.VolumeAt(MiB), 24 * MiB), Assert.Single(setup.Access.FakeFinisher.Extended));
        Assert.Empty(setup.Access.FakeFinisher.LettersAssigned);
    }

    [Fact]
    public void CancelledCopyLeavesTheFreeSpaceFreeAndEmpty()
    {
        var setup = new Setup();
        var plan = setup.PlanOrThrow();
        using var cancellation = new CancellationTokenSource();
        setup.Target.AfterWrite = offset =>
        {
            if (offset > 12 * MiB)
            {
                cancellation.Cancel();
            }
        };

        var result = setup.Run(plan, cancellation.Token);

        Assert.Equal(CloneOutcome.Cancelled, result.Outcome);
        Assert.Contains("sigue libre", result.Message, StringComparison.Ordinal);
        Assert.Equal(setup.OriginalTarget[..(34 * Sector)], setup.TargetImage[..(34 * Sector)]);
        Assert.True(setup.TargetImage.AsSpan((int)(9 * MiB), (int)MiB).IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public void FailedVerificationEmptiesTheReplacedPartition()
    {
        var setup = new Setup(targetPartition: 24 * MiB);
        var plan = setup.PlanOrThrow(replace: 1);
        setup.Target.CorruptReads.Add(2 * MiB);

        var result = setup.Run(plan);

        Assert.Equal(CloneOutcome.VerificationFailed, result.Outcome);
        Assert.Contains("vacía", result.Message, StringComparison.Ordinal);
        Assert.True(setup.TargetImage.AsSpan((int)MiB, (int)MiB).IndexOfAnyExcept((byte)0) < 0);
        Assert.Empty(setup.Access.FakeFinisher.Extended);
    }

    [Fact]
    public void ChangedTargetTableStopsBeforeWriting()
    {
        var setup = new Setup();
        var plan = setup.PlanOrThrow();
        var other = Gpt(64 * MiB, Guid.NewGuid(), (MiB, 8 * MiB));
        other.AsSpan(0, 34 * Sector).CopyTo(setup.TargetImage);

        var result = setup.Run(plan);

        Assert.Equal(CloneOutcome.Failed, result.Outcome);
        Assert.Contains("ha cambiado", result.Message, StringComparison.Ordinal);
        Assert.Empty(setup.Target.Writes);
    }

    [Fact]
    public void SmallerFreeSpaceIsFilledFileByFileAndGetsItsFinalEntry()
    {
        var setup = new Setup(sourcePartition: 64 * MiB, targetSize: 64 * MiB);
        var plan = setup.PlanOrThrow(environment: WithSnapshots);
        Assert.True(plan.CopiesFiles);
        Assert.True(plan.FromSnapshot);
        var finisher = setup.Access.FakeFinisher;
        TableEntry? provisional = null;
        finisher.OnFormat = (_, _) => provisional = Entries(setup.TargetImage).Single(e => e.Offset == 9 * MiB);

        var result = setup.Run(plan);

        Assert.Equal(CloneOutcome.Succeeded, result.Outcome);

        // Mientras se prepara, la partición nueva no tiene letra; al final, sí, con el tipo del origen.
        Assert.NotNull(provisional);
        Assert.Equal(TableBuilder.NoDriveLetterAttribute, provisional.Attributes);
        var final = Assert.Single(Entries(setup.TargetImage), e => e.Offset == 9 * MiB);
        Assert.Equal(0UL, final.Attributes);
        Assert.Equal(plan.TargetSize, final.Size);
        AssertBackupMatches(setup.TargetImage);

        var volume = FakeFinisher.VolumeAt(9 * MiB);
        Assert.Equal((volume, CloneExecutor.IncompleteLabel), Assert.Single(finisher.Formatted));
        Assert.Contains(volume, finisher.LettersRemoved);
        var (from, to) = Assert.Single(finisher.FileCopies);
        Assert.StartsWith(@"\\?\GLOBALROOT\Instantanea0\", from, StringComparison.Ordinal);
        Assert.Equal(volume, to);
        Assert.Equal((volume, "Datos"), Assert.Single(finisher.Labels));
        Assert.Contains(volume, finisher.LettersAssigned);
        var snapshot = Assert.Single(setup.Access.Snapshots);
        Assert.True(snapshot.Completed && snapshot.Disposed);
    }

    [Fact]
    public void FailureBeforeFormattingRemovesTheProvisionalEntry()
    {
        var setup = new Setup(sourcePartition: 64 * MiB, targetSize: 64 * MiB);
        var plan = setup.PlanOrThrow(environment: WithSnapshots);
        setup.Access.FakeFinisher.OnFormat = (_, _) => throw new CloneException("Windows no pudo formatear el volumen.");

        var result = setup.Run(plan);

        Assert.Equal(CloneOutcome.Failed, result.Outcome);
        Assert.Equal(setup.OriginalTarget[..(34 * Sector)], setup.TargetImage[..(34 * Sector)]);
        var backup = (int)((64 * MiB) - (33 * Sector));
        Assert.Equal(setup.OriginalTarget[backup..], setup.TargetImage[backup..]);
    }
}
