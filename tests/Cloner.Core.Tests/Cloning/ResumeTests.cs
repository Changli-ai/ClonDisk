using System.Buffers.Binary;
using Cloner.Core.Cloning;
using Cloner.Core.Inventory;
using Cloner.Core.PartitionTables;
using Microsoft.Extensions.Logging.Abstractions;
using static Cloner.Core.Tests.Cloning.DiskImages;

namespace Cloner.Core.Tests.Cloning;

/// <summary>Reanudar un clonado cancelado durante la copia archivo a archivo de una partición reducida.</summary>
public class ResumeTests
{
    private static readonly CloneEnvironment WithSnapshots = new() { SnapshotsAvailable = true };

    [Fact]
    public void CancellingTheFileCopyLeavesNoTableButKeepsWhatWasCopied()
    {
        var setup = new Setup();
        using var cancellation = new CancellationTokenSource();
        setup.Access.FakeFinisher.DuringFileCopy = cancellation.Cancel;

        var result = setup.Run(setup.Plan(), cancellation.Token);

        Assert.Equal(CloneOutcome.Cancelled, result.Outcome);
        Assert.True(result.CanResume);
        Assert.Contains("continuará donde se quedó", result.Message, StringComparison.Ordinal);

        // RS-05: sin tabla de particiones…
        Assert.Equal(PartitionStyle.Raw, TestDisks.Table(setup.TargetImage).Style);
        Assert.True(setup.TargetImage.AsSpan(0, (int)MiB).IndexOfAnyExcept((byte)0) < 0);

        // …pero la partición reducida conserva su NTFS, y el punto de reanudación lo reconoce.
        Assert.Equal(setup.Serial, ResumeCheck.NtfsSerial(setup.TargetImage.AsSpan((int)MiB, Sector)));
        var point = Assert.Single(setup.Store.Points.Values);
        var kept = Assert.Single(point.Partitions);
        Assert.Equal((1, MiB, 36 * MiB, setup.Serial), (kept.SourceNumber, kept.TargetOffset, kept.TargetSize, kept.VolumeSerial));
        Assert.Equal(400, point.BytesCopied);
        Assert.Equal(setup.Source.Identifier, point.SourceIdentifier);
    }

    [Fact]
    public void TheNextCloneResumesWithoutClearingOrFormattingAndThenForgetsIt()
    {
        var setup = new Setup();
        setup.CancelOnce();

        var plan = setup.Plan();

        Assert.True(plan.Resumes);
        Assert.NotNull(plan.Resumable);
        Assert.StartsWith("Se reanuda el clonado interrumpido", plan.Warnings[0], StringComparison.Ordinal);
        Assert.DoesNotContain(plan.Steps, s => s.Kind == CloneStepKind.Clear && s.Offset == MiB);
        Assert.Contains(plan.Steps, s => s.Kind == CloneStepKind.Clear && s.Offset == 0);

        var finisher = new FakeFinisher();
        var result = setup.Run(plan, CancellationToken.None, finisher);

        Assert.Equal(CloneOutcome.Succeeded, result.Outcome);
        Assert.DoesNotContain(finisher.Formatted, f => f.Volume == FakeFinisher.VolumeAt(MiB));
        Assert.Equal([true], finisher.FileCopyUpdates);
        Assert.Contains("Se ha reanudado el clonado anterior", result.Message, StringComparison.Ordinal);
        Assert.False(result.CanResume);
        Assert.Empty(setup.Store.Points);

        // El clon queda completo, con su tabla.
        Assert.Equal(setup.Source.Identifier, TestDisks.Table(setup.TargetImage).Identifier, ignoreCase: true);
        Assert.Equal(setup.Serial, ResumeCheck.NtfsSerial(setup.TargetImage.AsSpan((int)MiB, Sector)));
    }

    [Fact]
    public void APartitionThatReachesTheEndOfTheTargetIsResumedIntact()
    {
        // Caso de la prueba con VHD: la partición reducida ocupa todo el destino. El borrado del
        // final no puede caer dentro de ella (ni al empezar ni al cancelar).
        var setup = new Setup(fillsTarget: true);
        var first = setup.Plan();
        var files = Assert.Single(first.FileSteps);
        Assert.True(files.End > setup.TargetImage.Length - MiB, "La partición debería llegar al último MiB.");
        Assert.DoesNotContain(first.Steps, s => s.Kind == CloneStepKind.Clear && s.Offset != files.Offset && s.Offset < files.End && s.End > files.Offset);

        // Lo escrito al final de la partición durante la copia sobrevive a la cancelación.
        using var cancellation = new CancellationTokenSource();
        var tail = (int)files.End - Sector;
        setup.Access.FakeFinisher.DuringFileCopy = () =>
        {
            setup.TargetImage.AsSpan(tail, Sector).Fill(0xAB);
            cancellation.Cancel();
        };
        Assert.Equal(CloneOutcome.Cancelled, setup.Run(first, cancellation.Token).Outcome);
        Assert.Equal(PartitionStyle.Raw, TestDisks.Table(setup.TargetImage).Style);
        Assert.True(setup.TargetImage.AsSpan(tail, Sector).IndexOfAnyExcept((byte)0xAB) < 0, "Se borró el final de la partición.");

        var plan = setup.Plan();
        Assert.True(plan.Resumes, string.Join(" ", plan.Warnings));
        Assert.Equal(CloneOutcome.Succeeded, setup.Run(plan, CancellationToken.None, new FakeFinisher()).Outcome);
    }

    [Fact]
    public void StartingOverIsAChoice()
    {
        var setup = new Setup();
        setup.CancelOnce();

        var plan = setup.Plan(new CloneOptions { Resume = false });

        Assert.False(plan.Resumes);
        Assert.NotNull(plan.Resumable);
        Assert.Contains(plan.Warnings, w => w.Contains("se podría reanudar. Se empieza de cero", StringComparison.Ordinal));
        Assert.Contains(plan.Steps, s => s.Kind == CloneStepKind.Clear && s.Offset == MiB);

        var finisher = new FakeFinisher();
        var result = setup.Run(plan, CancellationToken.None, finisher);
        Assert.Equal(CloneOutcome.Succeeded, result.Outcome);
        Assert.Equal([false], finisher.FileCopyUpdates);
        Assert.Empty(setup.Store.Points);
    }

    [Fact]
    public void AnotherSourceIsNotResumed()
    {
        var setup = new Setup();
        setup.CancelOnce();
        var point = Assert.Single(setup.Store.Points.Values);

        var plan = ResumeCheck.Apply(setup.Plan(apply: false), point with { SourceIdentifier = Guid.NewGuid().ToString() }, setup.ReadTarget);

        Assert.False(plan.Resumes);
        Assert.Null(plan.Resumable);
        Assert.Contains(plan.Warnings, w => w.Contains("otro disco de origen", StringComparison.Ordinal) && w.Contains("Se empieza de cero", StringComparison.Ordinal));
    }

    [Fact]
    public void AnotherLayoutIsNotResumed()
    {
        var setup = new Setup();
        setup.CancelOnce();
        var point = Assert.Single(setup.Store.Points.Values);
        var moved = point with { Partitions = [point.Partitions[0] with { TargetSize = 30 * MiB }] };

        var plan = ResumeCheck.Apply(setup.Plan(apply: false), moved, setup.ReadTarget);

        Assert.False(plan.Resumes);
        Assert.Contains(plan.Warnings, w => w.Contains("otra posición o con otro tamaño", StringComparison.Ordinal));
    }

    [Fact]
    public void ATargetThatChangedIsNotResumed()
    {
        var setup = new Setup();
        setup.CancelOnce();

        // Otro programa formateó la partición después de cancelar: su NTFS tiene otro número de serie.
        BinaryPrimitives.WriteUInt64LittleEndian(setup.TargetImage.AsSpan((int)MiB + 0x48), 12345);
        var plan = setup.Plan();

        Assert.False(plan.Resumes);
        Assert.Contains(plan.Warnings, w => w.Contains("ya no está la copia a medias", StringComparison.Ordinal));
    }

    [Fact]
    public void ATargetWithAnotherTableIsNotResumed()
    {
        var setup = new Setup();
        setup.CancelOnce();
        var point = Assert.Single(setup.Store.Points.Values);
        var other = Gpt(44 * MiB, Guid.NewGuid(), (40 * MiB, MiB));

        var plan = ResumeCheck.Apply(setup.Plan(apply: false), point, (offset, length) => offset == 0 ? other.AsSpan(0, length).ToArray() : setup.ReadTarget(offset, length));

        Assert.False(plan.Resumes);
        Assert.Contains(plan.Warnings, w => w.Contains("otra tabla de particiones", StringComparison.Ordinal));
    }

    [Fact]
    public void ResumingIsCheckedAgainBeforeWriting()
    {
        var setup = new Setup();
        setup.CancelOnce();
        var plan = setup.Plan();
        Assert.True(plan.Resumes);

        // Entre la revisión y el clonado, la partición deja de tener la copia a medias.
        setup.TargetImage.AsSpan((int)MiB, Sector).Clear();
        var before = setup.TargetImage.ToArray();
        var result = setup.Run(plan, CancellationToken.None, new FakeFinisher());

        Assert.Equal(CloneOutcome.Failed, result.Outcome);
        Assert.Contains("No se puede reanudar", result.Message, StringComparison.Ordinal);
        Assert.False(result.TargetModified);
        Assert.Equal(before, setup.TargetImage);
    }

    [Fact]
    public void AFailureWhileResumingKeepsTheResumePoint()
    {
        var setup = new Setup();
        setup.CancelOnce();
        var finisher = new FakeFinisher { FileCopyFailure = new IOException("Disco lleno") };

        var result = setup.Run(setup.Plan(), CancellationToken.None, finisher);

        Assert.Equal(CloneOutcome.Failed, result.Outcome);
        Assert.True(result.CanResume);
        Assert.Single(setup.Store.Points);
        Assert.Equal(setup.Serial, ResumeCheck.NtfsSerial(setup.TargetImage.AsSpan((int)MiB, Sector)));
    }

    [Fact]
    public void WithoutFileCopyThereIsNothingToResume()
    {
        var setup = new Setup();
        setup.CancelOnce();
        var point = Assert.Single(setup.Store.Points.Values);

        Assert.Equal("este clonado no copia archivo a archivo", ResumeCheck.PlanMismatch(setup.Plan(apply: false) with { Steps = [] }, point));
    }

    [Fact]
    public void NtfsSerialIsReadOnlyFromNtfsBootSectors()
    {
        var sector = new byte[Sector];
        Assert.Null(ResumeCheck.NtfsSerial(sector));
        "NTFS    "u8.CopyTo(sector.AsSpan(3));
        BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(0x48), 0xABCDEF);
        Assert.Equal(0xABCDEFUL, ResumeCheck.NtfsSerial(sector));
    }

    [Fact]
    public void TheStoreKeepsOnePointPerTargetDisk()
    {
        var directory = Path.Combine(Path.GetTempPath(), "clondisk-reanudar", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ResumeStore(directory);
            var setup = new Setup();
            var target = setup.Plan(apply: false).Target;
            Assert.Null(store.Load(target));

            var point = new ResumePoint
            {
                SourceIdentifier = "fuente",
                TargetSerial = target.SerialNumber,
                TargetLocation = target.Location,
                TargetDevicePath = target.DevicePath,
                TargetSize = target.SizeBytes,
                BytesCopied = 7,
                Partitions = [new ResumePartition(1, MiB, 36 * MiB, 99)],
            };
            store.Save(point);
            var loaded = store.Load(target);

            Assert.NotNull(loaded);
            Assert.Equal(7, loaded.BytesCopied);
            Assert.Equal(point.Partitions, loaded.Partitions);
            Assert.Null(store.Load(target with { SizeBytes = target.SizeBytes * 2 }));

            store.Delete(target);
            Assert.Null(store.Load(target));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    /// <summary>
    /// Origen de 48 MiB con una NTFS de datos de 39 MiB y otra FAT32 detrás; destino de 44 MiB, así
    /// que la NTFS se reduce a 36 MiB y se copia archivo a archivo.
    /// </summary>
    private sealed class Setup
    {
        /// <param name="fillsTarget">
        /// Con una sola NTFS de 45,5 MiB y un destino de 44 MiB: la partición reducida llega hasta la
        /// GPT de respaldo, al final del destino.
        /// </param>
        public Setup(bool fillsTarget = false)
        {
            if (fillsTarget)
            {
                SourceImage = Gpt(48 * MiB, Guid.NewGuid(), (MiB, 45 * MiB + MiB / 2));
                Source = TestDisks.Info(1, SourceImage, [TestDisks.Partition(1, MiB, 45 * MiB + MiB / 2, 'E', "Datos")]);
                TargetImage = Garbage(44 * MiB);
                return;
            }

            SourceImage = Gpt(48 * MiB, Guid.NewGuid(), (MiB, 39 * MiB), (40 * MiB, 6 * MiB));
            var data = TestDisks.Partition(1, MiB, 39 * MiB, 'E', "Datos");
            var other = TestDisks.Partition(2, 40 * MiB, 6 * MiB, 'F', "Otra");
            other = other with { Volume = other.Volume! with { FileSystem = "FAT32" } };
            Source = TestDisks.Info(1, SourceImage, [data, other]);
            TargetImage = Garbage(44 * MiB);
        }

        public byte[] SourceImage { get; }
        public DiskInfo Source { get; }
        public byte[] TargetImage { get; }
        public MemoryResumeStore Store { get; } = new();
        public FakeDiskAccess Access { get; } = new();

        /// <summary>Número de serie que recibe el NTFS de la partición reducida al formatearla.</summary>
        public ulong Serial { get; } = 0x1122334455667788;

        public byte[] ReadTarget(long offset, int length) => TargetImage.AsSpan((int)offset, length).ToArray();

        /// <summary>Planifica como el servicio: con el punto de reanudación guardado, si lo hay.</summary>
        public ClonePlan Plan(CloneOptions? options = null, bool apply = true)
        {
            var result = ClonePlanner.Create(Source, TestDisks.Info(2, TargetImage), TestDisks.Table(SourceImage), WithSnapshots, options ?? new CloneOptions());
            var plan = result.Plan ?? throw new InvalidOperationException(string.Join(" ", result.Problems));
            return apply ? ResumeCheck.Apply(plan, Store.Load(plan.Target), ReadTarget) : plan;
        }

        public CloneResult Run(ClonePlan plan, CancellationToken cancellation, FakeFinisher? finisher = null)
        {
            var access = finisher is null ? Access : new FakeDiskAccess(finisher);
            access.Disks[1] = new MemoryDisk(SourceImage);
            access.Disks[2] = new MemoryDisk(TargetImage);
            foreach (var partition in Source.Partitions)
            {
                access.Volumes[partition.Volume!.Path] = (1, partition.OffsetBytes, partition.SizeBytes, null);
            }

            // Formatear la partición reducida deja en la imagen un sector de arranque NTFS.
            access.FakeFinisher.OnFormat = (volume, fileSystem) =>
            {
                if (volume == FakeFinisher.VolumeAt(MiB) && fileSystem == "NTFS")
                {
                    var boot = TargetImage.AsSpan((int)MiB, Sector);
                    boot.Clear();
                    "NTFS    "u8.CopyTo(boot[3..]);
                    BinaryPrimitives.WriteUInt64LittleEndian(boot[0x48..], Serial);
                }
            };

            return new CloneExecutor(access, NullLogger.Instance, resume: Store).Execute(plan, null, cancellation);
        }

        /// <summary>Un primer clonado que se cancela a mitad de la copia por archivos.</summary>
        public void CancelOnce()
        {
            using var cancellation = new CancellationTokenSource();
            Access.FakeFinisher.DuringFileCopy = cancellation.Cancel;
            var result = Run(Plan(), cancellation.Token);
            Assert.Equal(CloneOutcome.Cancelled, result.Outcome);
            Assert.True(result.CanResume);
        }
    }
}

/// <summary>Puntos de reanudación en memoria.</summary>
internal sealed class MemoryResumeStore : IResumeStore
{
    public Dictionary<string, ResumePoint> Points { get; } = [];

    public ResumePoint? Load(DiskIdentity target) => Points.GetValueOrDefault(Key(target.Location, target.SizeBytes));

    public void Save(ResumePoint point) => Points[Key(point.TargetLocation, point.TargetSize)] = point;

    public void Delete(DiskIdentity target) => Points.Remove(Key(target.Location, target.SizeBytes));

    private static string Key(string? location, long size) => $"{location}|{size}";
}
