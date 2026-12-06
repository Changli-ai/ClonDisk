using Cloner.Core;
using Cloner.Core.Cloning;
using Cloner.Core.Inventory;

namespace Cloner.IntegrationTests;

/// <summary>
/// Copia de una partición entre discos virtuales (etapa 6, RF-15). Solo escribe en los VHD que crea,
/// con el servicio en modo «solo destinos virtuales». El origen se monta en solo lectura: así no hace
/// falta una instantánea y Windows no lo cambia. Requiere una consola de administrador.
/// </summary>
[Collection(VirtualDiskTests.Name)]
public sealed class PartitionCloneTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cloner-vhd", Guid.NewGuid().ToString("N"));
    private readonly List<VirtualDisk> _disks = [];

    public PartitionCloneTests()
    {
        if (Elevation.IsAdministrator())
        {
            Directory.CreateDirectory(_directory);
        }
    }

    [AdminFact]
    public async Task PartitionIsCopiedToTheFreeSpaceOfAnotherDiskWithoutTouchingItsPartitions()
    {
        var source = NewSource(64);
        var target = NewDisk(VirtualDisk.CreateWithFreeSpace(Path.Combine(_directory, "destino.vhd"), 128, 40, "DESTINO"));
        var kept = WriteFile(target, "DESTINO", "conservado.bin", 1, 2);

        var (plan, result) = await Copy(source, target, new PartitionCloneOptions());

        Assert.True(result.Outcome == CloneOutcome.Succeeded, result.Message);
        Assert.True(result.Verified, result.Message);
        Assert.True(plan.CreatesPartition);
        Assert.False(plan.CopiesFiles);

        var after = target.Info();
        Assert.Equal(2, after.Partitions.Count(p => p.Kind == PartitionKind.BasicData));
        var copy = after.Partitions.Single(p => p.Volume?.Label == "ORIGEN");
        Assert.Equal(plan.TargetOffset, copy.OffsetBytes);
        Assert.Equal(plan.SourcePartition.SizeBytes, copy.SizeBytes);
        Assert.NotNull(copy.DriveLetter);
        Assert.Equal(source.Sample, File.ReadAllBytes(Path.Combine(copy.Volume!.Path, "muestra.bin")));

        // La partición que ya tenía el destino sigue intacta.
        Assert.Equal(kept, ReadFile(target, "DESTINO", "conservado.bin"));
    }

    [AdminFact]
    public async Task ReplacedPartitionReceivesTheCopyAndGrowsToItsSize()
    {
        var source = NewSource(64);
        var target = NewDisk(VirtualDisk.Create(Path.Combine(_directory, "destino.vhd"), 128, label: "VIEJA"));
        WriteFile(target, "VIEJA", "borrado.bin", 1, 3);
        var replaced = target.Info().Partitions.Single(p => p.Volume?.Label == "VIEJA");

        var (plan, result) = await Copy(source, target, new PartitionCloneOptions(), replaced.Number);

        Assert.True(result.Outcome == CloneOutcome.Succeeded, result.Message);
        Assert.True(result.Verified, result.Message);
        Assert.True(plan.Extends);

        var copy = target.Info().Partitions.Single(p => p.Number == replaced.Number);
        Assert.Equal(replaced.OffsetBytes, copy.OffsetBytes);
        Assert.Equal(replaced.SizeBytes, copy.SizeBytes);
        Assert.Equal("ORIGEN", copy.Volume?.Label);

        // El NTFS se amplió hasta ocupar la partición entera (menos de 1 MiB de diferencia).
        Assert.True(copy.Volume!.SizeBytes > plan.SourcePartition.SizeBytes, $"Volumen de {copy.Volume.SizeBytes} bytes.");
        Assert.True(replaced.SizeBytes - copy.Volume.SizeBytes < 1024 * 1024, $"Volumen de {copy.Volume.SizeBytes} bytes.");
        Assert.Equal(source.Sample, File.ReadAllBytes(Path.Combine(copy.Volume.Path, "muestra.bin")));
        Assert.False(File.Exists(Path.Combine(copy.Volume.Path, "borrado.bin")));
    }

    [AdminFact]
    public async Task SmallerFreeSpaceIsFilledFileByFile()
    {
        var source = NewSource(128);
        var target = NewDisk(VirtualDisk.CreateWithFreeSpace(Path.Combine(_directory, "destino.vhd"), 100, 40, "DESTINO"));

        var (plan, result) = await Copy(source, target, new PartitionCloneOptions());

        Assert.True(result.Outcome == CloneOutcome.Succeeded, result.Message);
        Assert.True(plan.CopiesFiles);
        Assert.True(plan.TargetSize < plan.SourcePartition.SizeBytes);

        var copy = target.Info().Partitions.Single(p => p.Volume?.Label == "ORIGEN");
        Assert.Equal(plan.TargetSize, copy.SizeBytes);
        Assert.NotNull(copy.DriveLetter);
        Assert.Equal(source.Sample, File.ReadAllBytes(Path.Combine(copy.Volume!.Path, "muestra.bin")));
        Assert.Equal(source.Small, File.ReadAllBytes(Path.Combine(copy.Volume.Path, "carpeta", "pequeno.txt")));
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

    private sealed record Source(VirtualDisk Disk, int Partition, byte[] Sample, byte[] Small);

    /// <summary>VHD GPT con una partición NTFS «ORIGEN» con archivos, montado en solo lectura.</summary>
    private Source NewSource(int sizeMiB)
    {
        var disk = NewDisk(VirtualDisk.Create(Path.Combine(_directory, "origen.vhd"), sizeMiB, label: "ORIGEN"));
        var sample = WriteFile(disk, "ORIGEN", "muestra.bin", 8, 42);
        var root = disk.Info().Partitions.Single(p => p.Volume?.Label == "ORIGEN").Volume!.Path;
        Directory.CreateDirectory(Path.Combine(root, "carpeta"));
        var small = "Una partición copiada por ClonDisk."u8.ToArray();
        File.WriteAllBytes(Path.Combine(root, "carpeta", "pequeno.txt"), small);

        disk.Detach();
        disk.Attach(readOnly: true);
        var number = disk.Info().Partitions.Single(p => p.Volume?.Label == "ORIGEN").Number;
        return new Source(disk, number, sample, small);
    }

    private VirtualDisk NewDisk(VirtualDisk disk)
    {
        _disks.Add(disk);
        return disk;
    }

    private static byte[] WriteFile(VirtualDisk disk, string label, string name, int sizeMiB, int seed)
    {
        var volume = disk.Info().Partitions.Single(p => p.Volume?.Label == label).Volume!;
        var data = new byte[sizeMiB * 1024 * 1024];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(Path.Combine(volume.Path, name), data);
        return data;
    }

    private static byte[] ReadFile(VirtualDisk disk, string label, string name) =>
        File.ReadAllBytes(Path.Combine(disk.Info().Partitions.Single(p => p.Volume?.Label == label).Volume!.Path, name));

    private async Task<(PartitionClonePlan Plan, CloneResult Result)> Copy(Source source, VirtualDisk target, PartitionCloneOptions options, int? replace = null)
    {
        var service = new CloneService(new DiskInventory(), _directory, Path.Combine(_directory, "reanudar"));
        var request = new PartitionCloneRequest
        {
            SourceDisk = source.Disk.Number,
            SourcePartition = source.Partition,
            TargetDisk = target.Number,
            TargetPartition = replace,
        };
        var planned = service.CreatePartitionPlan(request, options with { VirtualTargetOnly = true });
        Assert.True(planned.Plan is not null, string.Join(" ", planned.Problems));

        // Doble comprobación antes de escribir: el destino es el VHD de esta prueba.
        var plan = planned.Plan!;
        Assert.Equal(BusKind.Virtual, plan.Target.Bus);
        Assert.Equal(target.FilePath, plan.Target.Location, ignoreCase: true);

        var result = await service.RunAsync(plan, null, CancellationToken.None);
        return (plan, result);
    }
}
