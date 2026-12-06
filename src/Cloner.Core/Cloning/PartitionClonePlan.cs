using Cloner.Core.Inventory;
using Cloner.Core.Layout;
using Cloner.Core.PartitionTables;

namespace Cloner.Core.Cloning;

/// <summary>
/// Qué partición se copia y adónde (RF-15): a un hueco sin particionar de otro disco, donde se crea
/// una partición nueva, o en lugar de una partición de datos de otro disco, que se sobrescribe.
/// </summary>
public sealed record PartitionCloneRequest
{
    public required int SourceDisk { get; init; }

    /// <summary>Número de la partición de origen en su disco.</summary>
    public required int SourcePartition { get; init; }

    public required int TargetDisk { get; init; }

    /// <summary>Partición del destino que se sustituye; nulo para crear una nueva en espacio libre.</summary>
    public int? TargetPartition { get; init; }

    /// <summary>
    /// Principio del hueco libre (<see cref="FreeRegion.Offset"/>) donde se crea la partición; nulo
    /// para el hueco mayor. No se usa si se sustituye una partición.
    /// </summary>
    public long? FreeOffset { get; init; }
}

/// <summary>Opciones del clonado de una partición.</summary>
public sealed record PartitionCloneOptions
{
    /// <summary>Releer lo escrito al terminar y compararlo (RF-32).</summary>
    public bool Verify { get; init; } = true;

    /// <summary>Solo admite destinos virtuales (VHD/VHDX). Para pruebas y desarrollo.</summary>
    public bool VirtualTargetOnly { get; init; }

    /// <summary>Copia inteligente (solo bloques en uso de NTFS) o sector a sector (RF-12).</summary>
    public CloneMode Mode { get; init; } = CloneMode.UsedBlocks;

    /// <summary>En espacio libre, la partición nueva ocupa todo el hueco y no solo el tamaño del origen.</summary>
    public bool FillFreeSpace { get; init; }
}

/// <summary>
/// Plan inmutable del clonado de una partición: qué se lee, dónde se escribe y qué se pierde. Se
/// muestra para la confirmación (RS-03) y el ejecutor lo aplica sin decidir nada.
/// </summary>
public sealed record PartitionClonePlan
{
    public required DiskIdentity Source { get; init; }
    public required PartitionInfo SourcePartition { get; init; }

    /// <summary>Particiones del disco de origen al planificar; se revalidan antes de escribir (RS-04).</summary>
    public required IReadOnlyList<PartitionInfo> SourcePartitions { get; init; }

    public required DiskIdentity Target { get; init; }

    /// <summary>Particiones del disco de destino al planificar; se revalidan antes de escribir (RS-04).</summary>
    public required IReadOnlyList<PartitionInfo> TargetPartitions { get; init; }

    /// <summary>Partición del destino que se sobrescribe; nula si se crea una nueva en espacio libre.</summary>
    public PartitionInfo? Replaced { get; init; }

    /// <summary>Hueco libre donde se crea la partición nueva; nulo si se sustituye una.</summary>
    public FreeRegion? FreeRegion { get; init; }

    /// <summary>Posición de la copia en el disco de destino.</summary>
    public required long TargetOffset { get; init; }

    /// <summary>Tamaño de la partición de la copia.</summary>
    public required long TargetSize { get; init; }

    public long TargetEnd => TargetOffset + TargetSize;

    public required PartitionCloneOptions Options { get; init; }
    public CloneMode Mode => Options.Mode;

    /// <summary>Se lee de una instantánea VSS del volumen de origen.</summary>
    public bool FromSnapshot { get; init; }

    /// <summary>Solo se copian los bloques que NTFS tiene en uso.</summary>
    public bool UsedBlocksOnly { get; init; }

    /// <summary>
    /// La copia es más pequeña que el origen: se formatea y se llena archivo a archivo, como una
    /// partición reducida (RF-14).
    /// </summary>
    public bool CopiesFiles { get; init; }

    /// <summary>La copia es mayor que el origen y su NTFS se amplía al terminar.</summary>
    public bool Extends { get; init; }

    /// <summary>El disco de origen es de solo lectura.</summary>
    public bool SourceIsReadOnly { get; init; }

    /// <summary>El disco de origen es el del Windows en uso: se excluye lo que Windows no deja copiar.</summary>
    public bool SourceIsSystemDisk { get; init; }

    public bool CreatesPartition => Replaced is null;

    public required IReadOnlyList<string> Warnings { get; init; }

    /// <summary>Bytes que se escribirán; con copia inteligente o por archivos, una estimación.</summary>
    public long BytesToCopy { get; init; }

    /// <summary>Tabla del destino al planificar (sus bytes del principio del disco): se exige igual al ejecutar.</summary>
    internal byte[] TargetTableImage { get; init; } = [];

    internal PartitionTableInfo TargetTable { get; init; } = new(PartitionStyle.Raw, null, null, "sin leer");

    /// <summary>Tipo que recibe la entrada de la copia en la tabla del destino.</summary>
    internal ConvertedType EntryType { get; init; } = new(PartitionTypes.BasicData, 0, "Datos", 0x07);

    /// <summary>Al sustituir una partición, su entrada cambia de tipo para ser como la del origen.</summary>
    internal bool ChangesEntryType { get; init; }
}

/// <summary>Resultado de planificar el clonado de una partición: un plan, o los motivos que lo impiden.</summary>
public sealed record PartitionClonePlanResult
{
    public PartitionClonePlan? Plan { get; init; }

    /// <summary>Motivos que impiden el clonado. Si hay alguno, <see cref="Plan"/> es nulo.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    public IReadOnlyList<string> Warnings { get; init; } = [];

    public static PartitionClonePlanResult Blocked(params string[] problems) => new() { Problems = problems };
}
