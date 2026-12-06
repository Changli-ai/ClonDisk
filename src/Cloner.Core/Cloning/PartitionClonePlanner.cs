using System.Globalization;
using Cloner.Core.Inventory;
using Cloner.Core.Layout;
using Cloner.Core.PartitionTables;

namespace Cloner.Core.Cloning;

/// <summary>
/// Decide si se puede copiar una partición a otro disco (RF-15) y produce su plan: dónde va la
/// copia, con qué tamaño, cómo se copia (por bloques o archivo a archivo) y qué se pierde. Aplica
/// las mismas reglas de seguridad que el clonado de discos (RS-02, RS-06). No toca discos.
/// </summary>
internal static class PartitionClonePlanner
{
    /// <summary>Margen sobre lo usado al estimar lo que se copia de un volumen NTFS.</summary>
    private const long UsedBlocksMargin = 64L * 1024 * 1024;

    private const long MiB = LayoutPlanner.MiB;
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("es-ES");

    /// <param name="sourceHead">Principio del disco de origen (su tabla), o nulo si no se pudo leer.</param>
    /// <param name="targetHead">Principio del disco de destino (su tabla), o nulo si no se pudo leer.</param>
    public static PartitionClonePlanResult Create(
        DiskInfo source,
        byte[]? sourceHead,
        DiskInfo target,
        byte[]? targetHead,
        CloneEnvironment environment,
        PartitionCloneRequest request,
        PartitionCloneOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);

        var problems = new List<string>();
        var partition = source.Partitions.FirstOrDefault(p => p.Number == request.SourcePartition);
        if (partition is null)
        {
            return PartitionClonePlanResult.Blocked($"El disco {source.Number} no tiene la partición {request.SourcePartition}.");
        }

        if (source.Number == target.Number)
        {
            return PartitionClonePlanResult.Blocked("La copia tiene que ir a otro disco: elige un destino en un disco distinto del de la partición de origen.");
        }

        CheckSource(source, partition, environment, problems);
        ClonePlanner.CheckTarget(source, target, environment, new CloneOptions { VirtualTargetOnly = options.VirtualTargetOnly }, problems);
        if (source.LogicalSectorSize != target.LogicalSectorSize)
        {
            problems.Add($"Los discos tienen distinto tamaño de sector lógico ({source.LogicalSectorSize} B en el origen y {target.LogicalSectorSize} B en el destino).");
        }

        var sector = target.LogicalSectorSize;
        var targetTable = ReadTable(target, targetHead, problems);
        var sourceTable = sourceHead is not null && sector > 0 ? PartitionTable.Read(sourceHead, source.LogicalSectorSize) : null;
        if (problems.Count > 0 || targetTable is null)
        {
            return new PartitionClonePlanResult { Problems = problems };
        }

        var head = targetHead!;

        // Adónde va la copia: una partición de datos que se sustituye o un hueco libre.
        PartitionInfo? replaced = null;
        FreeRegion? region = null;
        long offset;
        long room;
        if (request.TargetPartition is { } number)
        {
            replaced = target.Partitions.FirstOrDefault(p => p.Number == number);
            if (replaced is null)
            {
                return PartitionClonePlanResult.Blocked($"El disco {target.Number} no tiene la partición {number}.");
            }

            if (replaced.Kind != PartitionKind.BasicData)
            {
                return PartitionClonePlanResult.Blocked($"Solo se puede sustituir una partición de datos, y la partición {number} del disco {target.Number} es de tipo «{InventoryText.Kind(replaced.Kind)}».");
            }

            offset = replaced.OffsetBytes;
            room = replaced.SizeBytes;
        }
        else
        {
            var why = FreeSpace.WhyNoNewPartition(target);
            if (why is not null || !PartitionEntries.HasFreeSlot(head, targetTable, sector))
            {
                return PartitionClonePlanResult.Blocked(why ?? $"La tabla de particiones del disco {target.Number} no admite otra partición.");
            }

            var regions = FreeSpace.Find(target, targetTable);
            region = request.FreeOffset is { } start
                ? regions.FirstOrDefault(r => r.Offset == start)
                : regions.MaxBy(r => r.SizeBytes);
            if (region is null)
            {
                return PartitionClonePlanResult.Blocked(request.FreeOffset is null
                    ? $"El disco {target.Number} no tiene espacio sin particionar (al menos {Size(FreeSpace.MinimumBytes)}). Elige una de sus particiones de datos para sustituirla."
                    : $"Ese espacio libre del disco {target.Number} ya no existe. Vuelve a elegir el destino.");
            }

            offset = region.Offset;
            room = region.SizeBytes;
        }

        // Tamaño de la copia y cómo se copia.
        var sourceSize = partition.SizeBytes;
        var volume = partition.Volume;
        var fromSnapshot = environment.SnapshotsAvailable && !source.IsReadOnly && volume is not null && ClonePlanner.SupportsSnapshots(volume.FileSystem);
        var isNtfs = string.Equals(volume?.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase);
        var usedBlocksOnly = options.Mode == CloneMode.UsedBlocks && isNtfs && (fromSnapshot || source.IsReadOnly);
        long size;
        var copiesFiles = false;
        if (room >= sourceSize)
        {
            size = replaced is not null || options.FillFreeSpace ? room : sourceSize;
        }
        else
        {
            var where = replaced is not null ? $"la partición {replaced.Number} del disco {target.Number}" : $"el espacio libre del disco {target.Number}";
            var fits = $"La partición de origen ({Size(sourceSize)}) no cabe en {where} ({Size(room)})";
            if (!LayoutPlanner.IsShrinkable(partition))
            {
                problems.Add($"{fits}. Solo se puede copiar en un sitio más pequeño una partición de datos NTFS, archivo a archivo.");
            }
            else if (options.Mode == CloneMode.SectorBySector)
            {
                problems.Add($"{fits}. Copiando sector a sector no se puede reducir: usa la copia inteligente.");
            }
            else if (LayoutPlanner.MinimumSize(partition) > room)
            {
                problems.Add($"{fits}, y sus datos ({Size(volume!.UsedBytes)} en uso) tampoco: hacen falta al menos {Size(LayoutPlanner.MinimumSize(partition))}.");
            }
            else if (!fromSnapshot && !source.IsReadOnly)
            {
                problems.Add($"{fits}. Para copiarla archivo a archivo hace falta una instantánea (VSS) de su volumen, y aquí no se puede crear.");
            }

            size = room;
            copiesFiles = true;
        }

        // Tipo de la entrada de la copia en la tabla del destino.
        var sourceEntry = sourceTable is { Defect: null } && sourceHead is not null && sourceTable.Style != PartitionStyle.Raw
            ? PartitionEntries.Read(sourceHead, sourceTable, source.LogicalSectorSize).FirstOrDefault(e => e.Offset == partition.OffsetBytes)
            : null;
        var entryType = EntryType(partition, sourceEntry, targetTable.Style);
        if (entryType is null)
        {
            problems.Add($"La partición {partition.Number} es de un tipo ({partition.TypeId ?? "desconocido"}) que no se puede crear en una tabla {StyleConversion.Name(targetTable.Style)}.");
        }

        var changesType = false;
        if (replaced is not null && entryType is not null && !copiesFiles)
        {
            var current = PartitionEntries.Read(head, targetTable, sector).FirstOrDefault(e => e.Offset == replaced.OffsetBytes);
            changesType = current is null
                ? !SameMbrType(replaced, entryType)
                : current.GptType is { } gptType
                    ? gptType != entryType.GptType || current.Attributes != entryType.GptAttributes || current.Name != entryType.GptName
                    : current.MbrType != entryType.MbrType;
            if (current is null && changesType)
            {
                problems.Add($"La partición {replaced.Number} del disco {target.Number} es una partición lógica de tipo distinto al del origen: no se puede cambiar su tipo.");
            }
        }

        if (problems.Count > 0)
        {
            return new PartitionClonePlanResult { Problems = problems };
        }

        var extends = !copiesFiles && size - sourceSize >= MiB && LayoutPlanner.IsGrowable(partition);
        var plan = new PartitionClonePlan
        {
            Source = DiskIdentity.From(source),
            SourcePartition = partition,
            SourcePartitions = source.Partitions,
            Target = DiskIdentity.From(target),
            TargetPartitions = target.Partitions,
            Replaced = replaced,
            FreeRegion = region,
            TargetOffset = offset,
            TargetSize = size,
            Options = options,
            FromSnapshot = fromSnapshot,
            UsedBlocksOnly = usedBlocksOnly && !copiesFiles,
            CopiesFiles = copiesFiles,
            Extends = extends,
            SourceIsReadOnly = source.IsReadOnly,
            SourceIsSystemDisk = source.ContainsWindows,
            BytesToCopy = copiesFiles
                ? volume!.UsedBytes
                : usedBlocksOnly ? Math.Min(sourceSize, volume!.UsedBytes + UsedBlocksMargin) : sourceSize,
            TargetTableImage = head.AsSpan(0, PartitionEntries.Length(targetTable, sector)).ToArray(),
            TargetTable = targetTable,
            EntryType = entryType!,
            ChangesEntryType = changesType,
            Warnings = [],
        };

        var warnings = BuildWarnings(source, target, plan);
        return new PartitionClonePlanResult { Plan = plan with { Warnings = warnings }, Warnings = warnings };
    }

    private static void CheckSource(DiskInfo source, PartitionInfo partition, CloneEnvironment environment, List<string> problems)
    {
        switch (partition.Kind)
        {
            case PartitionKind.Extended:
                problems.Add($"La partición {partition.Number} es la partición extendida, que solo contiene las lógicas: elige una de ellas.");
                break;
            case PartitionKind.MicrosoftReserved:
                problems.Add($"La partición {partition.Number} es la reservada de Microsoft (MSR): no guarda datos y no hace falta copiarla.");
                break;
            case PartitionKind.Dynamic:
                problems.Add($"La partición {partition.Number} es de un disco dinámico, que no se admite.");
                break;
        }

        if (partition.ContainsWindows)
        {
            if (!environment.SnapshotsAvailable)
            {
                problems.Add($"La partición {partition.Number} es la del Windows en uso y aquí no se pueden crear instantáneas (VSS) para copiarla en caliente.");
            }
            else if (partition.Volume is not { } volume || !ClonePlanner.SupportsSnapshots(volume.FileSystem))
            {
                problems.Add($"No se puede hacer una instantánea del volumen de Windows (partición {partition.Number}).");
            }
        }

        if (partition.SizeBytes <= 0 || source.LogicalSectorSize <= 0 || partition.SizeBytes % source.LogicalSectorSize != 0)
        {
            problems.Add($"El tamaño de la partición {partition.Number} no es un número entero de sectores.");
        }
    }

    private static PartitionTableInfo? ReadTable(DiskInfo target, byte[]? head, List<string> problems)
    {
        if (target.PartitionStyle == PartitionStyle.Raw)
        {
            problems.Add(FreeSpace.WhyNoNewPartition(target)!);
            return null;
        }

        if (head is null || target.LogicalSectorSize <= 0)
        {
            problems.Add($"No se pudo leer la tabla de particiones del disco {target.Number}.");
            return null;
        }

        var table = PartitionTable.Read(head, target.LogicalSectorSize);
        if (table.Defect is not null)
        {
            problems.Add($"La tabla de particiones del disco {target.Number} no es válida: {table.Defect}.");
            return null;
        }

        if (table.Style != target.PartitionStyle || !string.Equals(table.Identifier, target.Identifier, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"Lo leído del disco {target.Number} no coincide con lo que informa Windows. Actualiza la lista de discos.");
            return null;
        }

        return table;
    }

    /// <summary>
    /// Tipo de la copia en la tabla del destino: el mismo que en el origen (en GPT, con sus atributos
    /// y su nombre) o su equivalente si las tablas son de estilos distintos. Nulo si no lo tiene.
    /// </summary>
    internal static ConvertedType? EntryType(PartitionInfo partition, TableEntry? sourceEntry, PartitionStyle targetStyle)
    {
        var converted = StyleConversion.TypeFor(partition);
        var mbrType = sourceEntry is { GptType: null, MbrType: > 0 }
            ? sourceEntry.MbrType
            : ParseMbrType(partition.TypeId) ?? converted?.MbrType ?? 0;
        if (targetStyle == PartitionStyle.Gpt)
        {
            return sourceEntry?.GptType is { } gptType
                ? new ConvertedType(gptType, sourceEntry.Attributes, sourceEntry.Name, mbrType)
                : converted;
        }

        return mbrType == 0 ? null : new ConvertedType(converted?.GptType ?? PartitionTypes.BasicData, converted?.GptAttributes ?? 0, converted?.GptName ?? string.Empty, mbrType);
    }

    private static byte? ParseMbrType(string? typeId) =>
        typeId is { Length: 4 } && typeId.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        && byte.TryParse(typeId.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static bool SameMbrType(PartitionInfo partition, ConvertedType type) => ParseMbrType(partition.TypeId) == type.MbrType;

    private static List<string> BuildWarnings(DiskInfo source, DiskInfo target, PartitionClonePlan plan)
    {
        var warnings = new List<string>();
        var partition = plan.SourcePartition;
        var name = Describe(partition);
        if (plan.Replaced is { } replaced)
        {
            var used = replaced.Volume is { } v ? $", {Size(v.UsedBytes)} en uso" : string.Empty;
            warnings.Add($"Se borrará todo el contenido de la partición {replaced.Number} del disco {target.Number} ({Describe(replaced)}, {Size(replaced.SizeBytes)}{used}). La copia ocupará su lugar y conservará su tamaño.");
            if (replaced.Encryption is EncryptionState.On or EncryptionState.Suspended)
            {
                warnings.Add($"La partición {replaced.Number} del destino está cifrada con BitLocker: su contenido se pierde igualmente.");
            }
        }
        else
        {
            warnings.Add($"Se creará una partición nueva de {Size(plan.TargetSize)} en el espacio libre del disco {target.Number}; no se toca ninguna de sus particiones."
                + (plan.TargetSize < plan.FreeRegion!.SizeBytes ? $" Quedarán libres {Size(plan.FreeRegion.SizeBytes - plan.TargetSize)}." : string.Empty));
        }

        if (partition.ContainsWindows)
        {
            warnings.Add("Es la partición del Windows en uso: la copia tendrá sus archivos, pero no arrancará por sí sola. Para pasar Windows a otro disco usa «Migrar el sistema».");
        }
        else if (partition.Kind is PartitionKind.EfiSystem or PartitionKind.Recovery || partition.ContainsBootLoader)
        {
            warnings.Add($"Es una partición de {(partition.Kind == PartitionKind.Recovery ? "recuperación" : "arranque")}: su copia sola no hace que el otro disco arranque.");
        }

        if (plan.FromSnapshot)
        {
            warnings.Add($"Se copiará a partir de una instantánea de {name}: lo que cambie en ella después de empezar no estará en la copia.");
        }
        else if (partition.Volume is not null && !plan.SourceIsReadOnly)
        {
            warnings.Add($"Mientras se copia, {name} estará bloqueada: ciérrala en los programas que la usen.");
        }

        if (DiskHealth.Assess(source) != HealthIssues.None)
        {
            warnings.Add("El disco de origen presenta problemas de salud: la copia puede detenerse si encuentra sectores ilegibles.");
        }

        if (partition.Encryption is EncryptionState.On or EncryptionState.Suspended)
        {
            warnings.Add(plan.FromSnapshot
                ? "La partición está cifrada con BitLocker y se copia desde una instantánea: la copia quedará sin cifrar. Vuelve a activar el cifrado después si lo necesitas."
                : "La partición está cifrada con BitLocker: se copia cifrada y se abrirá con la misma contraseña o clave de recuperación.");
        }

        if (plan.CopiesFiles)
        {
            warnings.Add($"La copia ({Size(plan.TargetSize)}) es más pequeña que el origen ({Size(partition.SizeBytes)}): se formatea y sus archivos se copian uno a uno. "
                + "No se copian los archivos de paginación e hibernación ni los cifrados con EFS.");
        }
        else if (plan.Extends)
        {
            warnings.Add($"La copia ocupa {Size(plan.TargetSize)} y su sistema de archivos se amplía al terminar (el origen tiene {Size(partition.SizeBytes)}).");
        }
        else if (plan.TargetSize - partition.SizeBytes >= MiB)
        {
            warnings.Add($"La copia ocupa {Size(plan.TargetSize)}, pero su sistema de archivos conserva el tamaño del origen ({Size(partition.SizeBytes)}): solo se amplían los NTFS de datos.");
        }

        if (plan.CreatesPartition)
        {
            warnings.Add(partition.Kind == PartitionKind.BasicData
                ? "La copia tendrá la misma etiqueta que el origen y Windows le dará una letra de unidad."
                : "La copia tendrá el mismo tipo que el origen.");
        }

        return warnings;
    }

    private static string Describe(PartitionInfo partition) => partition.DriveLetter is { } letter
        ? partition.Volume?.Label is { Length: > 0 } label ? $"{letter}: {label}" : $"{letter}:"
        : partition.Volume?.Label is { Length: > 0 } name ? name : InventoryText.Kind(partition.Kind);

    private static string Size(long bytes) => ByteSize.Format(bytes, Culture);
}
