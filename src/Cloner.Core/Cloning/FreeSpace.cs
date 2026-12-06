using System.Globalization;
using Cloner.Core.Inventory;
using Cloner.Core.PartitionTables;

namespace Cloner.Core.Cloning;

/// <summary>Un hueco sin particionar de un disco donde se puede crear una partición, alineado a 1 MiB.</summary>
public sealed record FreeRegion(long Offset, long SizeBytes)
{
    public long End => Offset + SizeBytes;
}

/// <summary>
/// Espacio sin particionar de un disco donde puede ir la copia de una partición (RF-15). Los huecos
/// empiezan alineados a 1 MiB y se descartan los menores de <see cref="MinimumBytes"/>, como los
/// que Windows deja entre particiones. No toca discos.
/// </summary>
public static class FreeSpace
{
    public const long MiB = 1024 * 1024;

    /// <summary>Hueco más pequeño que se ofrece.</summary>
    public const long MinimumBytes = 16 * MiB;

    /// <summary>Entradas y cabecera de la GPT de respaldo, al final del disco, si no se ha leído su tabla.</summary>
    private const long GptBackupBytes = 128 * 128;

    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("es-ES");

    /// <summary>Huecos libres del disco según su tabla y sus particiones, del primero al último.</summary>
    public static IReadOnlyList<FreeRegion> Find(DiskInfo disk) => Find(disk, null);

    /// <param name="table">Tabla leída del disco, para afinar el espacio utilizable de una GPT.</param>
    internal static IReadOnlyList<FreeRegion> Find(DiskInfo disk, PartitionTableInfo? table)
    {
        ArgumentNullException.ThrowIfNull(disk);
        var sector = Math.Max(512, disk.LogicalSectorSize);
        long start;
        long end;
        switch (disk.PartitionStyle)
        {
            case PartitionStyle.Gpt:
                start = table?.Gpt is { } gpt ? Math.Max(MiB, gpt.FirstUsableLba * sector) : MiB;
                end = table?.Gpt is { } header
                    ? (header.LastUsableLba + 1) * sector
                    : disk.SizeBytes - GptBackupBytes - sector;
                break;
            case PartitionStyle.Mbr:
                start = MiB;
                end = Math.Min(disk.SizeBytes, (long)uint.MaxValue * sector);
                break;
            default:
                return [];
        }

        // Una partición extendida cubre sus lógicas: dentro de ella no se crean primarias.
        var used = disk.Partitions
            .Select(p => (Start: p.OffsetBytes, End: p.OffsetBytes + p.SizeBytes))
            .OrderBy(p => p.Start)
            .ToList();

        var regions = new List<FreeRegion>();
        var cursor = start;
        foreach (var (partitionStart, partitionEnd) in used)
        {
            Add(regions, cursor, Math.Min(partitionStart, end));
            cursor = Math.Max(cursor, partitionEnd);
        }

        Add(regions, cursor, end);
        return regions;
    }

    /// <summary>Por qué no se puede crear una partición más en el disco, o nulo si se puede.</summary>
    public static string? WhyNoNewPartition(DiskInfo disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        switch (disk.PartitionStyle)
        {
            case PartitionStyle.Raw:
                return $"El disco {disk.Number} no está inicializado (no tiene tabla de particiones). Inicialízalo antes, por ejemplo con «Limpiar y formatear» en «Discos del equipo».";
            case PartitionStyle.Mbr:
                // Las lógicas están dentro de la extendida; las primarias (y la extendida) ocupan las cuatro entradas del MBR.
                var extended = disk.Partitions.FirstOrDefault(p => p.Kind == PartitionKind.Extended);
                var primaries = disk.Partitions.Count(p => extended is null || p == extended
                    || p.OffsetBytes < extended.OffsetBytes || p.OffsetBytes >= extended.OffsetBytes + extended.SizeBytes);
                return primaries >= 4
                    ? $"La tabla MBR del disco {disk.Number} ya tiene sus cuatro particiones primarias: no admite otra."
                    : null;
            default:
                return disk.Partitions.Count >= 128
                    ? $"La tabla GPT del disco {disk.Number} no tiene entradas libres."
                    : null;
        }
    }

    /// <summary>Texto corto de un hueco: tamaño y posición.</summary>
    public static string Describe(FreeRegion region)
    {
        ArgumentNullException.ThrowIfNull(region);
        return $"Espacio libre de {ByteSize.Format(region.SizeBytes, Culture)} (a partir de {ByteSize.Format(region.Offset, Culture)})";
    }

    private static void Add(List<FreeRegion> regions, long start, long end)
    {
        var aligned = (start + MiB - 1) / MiB * MiB;
        if (end - aligned >= MinimumBytes)
        {
            regions.Add(new FreeRegion(aligned, end - aligned));
        }
    }
}
