using Cloner.Core.Inventory;
using Cloner.Core.Layout;
using Cloner.Core.PartitionTables;

namespace Cloner.Core.Cloning;

/// <summary>Opciones que elige el usuario para un clonado.</summary>
public sealed record CloneOptions
{
    /// <summary>Releer el destino al terminar y compararlo con lo escrito (RF-32).</summary>
    public bool Verify { get; init; } = true;

    /// <summary>Solo admite destinos virtuales (VHD/VHDX). Para pruebas y desarrollo.</summary>
    public bool VirtualTargetOnly { get; init; }

    /// <summary>Modo de copia (RF-12). Por defecto, la copia inteligente.</summary>
    public CloneMode Mode { get; init; } = CloneMode.UsedBlocks;

    /// <summary>Uso del espacio sobrante cuando el destino es mayor (RF-13).</summary>
    public SizeMode Sizing { get; init; } = SizeMode.Keep;

    /// <summary>Alineación de las particiones a 1 MiB (RF-16). Por defecto, solo en SSD.</summary>
    public AlignmentMode Alignment { get; init; } = AlignmentMode.Auto;

    /// <summary>El clon recibe identificadores de disco y de partición nuevos (RF-18).</summary>
    public bool NewIdentifiers { get; init; }

    /// <summary>Estilo de la tabla del destino (RF-17); nulo para conservar el del origen.</summary>
    public PartitionStyle? TargetStyle { get; init; }

    /// <summary>
    /// Si el destino tiene lo que dejó a medias un clonado anterior del mismo origen (la copia
    /// archivo a archivo de las particiones reducidas), reanudarlo en lugar de empezar de cero.
    /// </summary>
    public bool Resume { get; init; } = true;
}

/// <summary>Modo de copia (RF-12).</summary>
public enum CloneMode
{
    /// <summary>Copia íntegra de todos los sectores del origen.</summary>
    SectorBySector,

    /// <summary>
    /// Copia inteligente: de los volúmenes NTFS solo se copian los bloques en uso y el espacio
    /// sin particionar no se copia. El resto de particiones se copia entero.
    /// </summary>
    UsedBlocks,
}

/// <summary>
/// Arranque propio que recibe el clon de un Windows que arranca desde otro disco (su partición EFI,
/// o la activa en MBR, está en otro disco del equipo).
/// </summary>
public enum OwnBootKind
{
    /// <summary>No hace falta, o no se puede: el clon se copia con el arranque que tenga.</summary>
    None,

    /// <summary>GPT sin partición EFI: se crea una detrás de las particiones y se llena con bcdboot (UEFI).</summary>
    NewEfi,

    /// <summary>GPT con una partición EFI que no es la que usa el equipo: se rehace su arranque con bcdboot (UEFI).</summary>
    ExistingEfi,

    /// <summary>MBR: la partición de Windows queda activa y se rehace su arranque en ella con bcdboot (BIOS).</summary>
    ActiveWindows,
}

/// <summary>Tipo de operación de un paso del plan.</summary>
public enum CloneStepKind
{
    /// <summary>Escribir ceros en el destino.</summary>
    Clear,

    /// <summary>Copiar un tramo del origen a la misma posición del destino.</summary>
    Copy,

    /// <summary>
    /// Copiar una partición (o la parte de ella fuera de la cabeza del disco) a la misma posición
    /// del destino, leyendo del disco o de la instantánea de su volumen.
    /// </summary>
    CopyPartition,

    /// <summary>Escribir la copia de respaldo GPT al final del destino, ajustada a su tamaño.</summary>
    WriteBackupGpt,

    /// <summary>
    /// Partición reducida (RF-14): con el clon montado se formatea y se copian los archivos de su
    /// volumen, leídos de la instantánea. No pasa por la copia por bloques ni por su verificación.
    /// </summary>
    CopyFiles,

    /// <summary>Copiar el principio del disco, con la tabla de particiones. Siempre es el último paso.</summary>
    WritePartitionTable,
}

/// <summary>Una operación del plan sobre el tramo [Offset, Offset + Length) del destino.</summary>
public sealed record CloneStep(CloneStepKind Kind, long Offset, long Length, string Description)
{
    public long End => Offset + Length;

    /// <summary>Si el paso deja en el destino bloques que la verificación debe comprobar.</summary>
    public bool WritesData => Kind is not (CloneStepKind.Clear or CloneStepKind.CopyFiles);

    /// <summary>Partición del origen que se copia (pasos <see cref="CloneStepKind.CopyPartition"/>).</summary>
    public PartitionInfo? Partition { get; init; }

    /// <summary>Se lee de una instantánea VSS del volumen, no del disco.</summary>
    public bool FromSnapshot { get; init; }

    /// <summary>Solo se copian los bloques que el sistema de archivos tiene en uso.</summary>
    public bool UsedBlocksOnly { get; init; }

    /// <summary>Bytes que se espera escribir; con copia inteligente, menos que <see cref="Length"/>.</summary>
    public long EstimatedBytes { get; init; } = -1;

    /// <summary>Posición del origen de la que se lee; si la partición se mueve, distinta de <see cref="Offset"/>.</summary>
    public long SourceOffset { get; init; } = -1;

    internal long ExpectedBytes => EstimatedBytes >= 0 ? EstimatedBytes : Length;

    internal long ReadOffset => SourceOffset >= 0 ? SourceOffset : Offset;

    /// <summary>La partición se escribe en otra posición del destino.</summary>
    public bool Moves => SourceOffset >= 0 && SourceOffset != Offset;
}

/// <summary>
/// Plan inmutable de un clonado: todo lo que se leerá y escribirá. Se muestra al usuario para
/// la confirmación (RS-03) y el ejecutor lo aplica sin tomar decisiones propias.
/// </summary>
public sealed record ClonePlan
{
    public required DiskIdentity Source { get; init; }
    public required DiskIdentity Target { get; init; }
    public required CloneOptions Options { get; init; }
    public CloneMode Mode => Options.Mode;

    /// <summary>El origen es el disco del sistema en uso: se clona en caliente desde instantáneas.</summary>
    public bool SourceIsSystemDisk { get; init; }

    /// <summary>El disco de origen es de solo lectura: sus volúmenes no pueden cambiar durante la copia.</summary>
    public bool SourceIsReadOnly { get; init; }

    /// <summary>Particiones del origen, para mostrar el progreso por partición.</summary>
    public required IReadOnlyList<PartitionInfo> SourcePartitions { get; init; }

    /// <summary>Particiones del destino que se perderán.</summary>
    public required IReadOnlyList<PartitionInfo> TargetPartitions { get; init; }

    public required IReadOnlyList<CloneStep> Steps { get; init; }

    /// <summary>La tabla GPT se ajusta al tamaño del destino, que es mayor que el origen.</summary>
    public bool AdjustsGpt { get; init; }

    /// <summary>Posición y tamaño de cada partición en el destino (RF-13, RF-16).</summary>
    public TargetLayout Layout { get; init; } = new() { Placements = [] };

    /// <summary>Identificadores nuevos del clon (RF-18), o nulo si conserva los del origen.</summary>
    public TableIdentity? NewIdentity { get; init; }

    /// <summary>
    /// Arranque propio del clon de un Windows que arranca desde otro disco. Lleva siempre
    /// identificadores nuevos (<see cref="NewIdentity"/>) y se rehace con bcdboot al terminar.
    /// </summary>
    public OwnBootKind OwnBoot { get; init; }

    /// <summary>Estilo de la tabla del clon: el del origen o el de la conversión (RF-17).</summary>
    public PartitionStyle TargetStyle => Layout.Style ?? Source.PartitionStyle;

    /// <summary>La tabla del destino se genera de nuevo en lugar de copiarse.</summary>
    public bool RebuildsTable => ClonePlanner.RebuildsTable(Layout, NewIdentity, SourceTable);

    /// <summary>
    /// Al terminar la copia hay trabajo sobre el clon montado: ampliar sistemas de archivos o
    /// rehacer su arranque si es un disco de Windows con otros identificadores o posiciones.
    /// </summary>
    public bool NeedsFinishing =>
        Layout.Style is not null
        || Layout.Created.Count > 0
        || Layout.Placements.Any(p => p.Grows || p.Shrinks)
        || NewIdentity is not null
        || (Source.PartitionStyle == PartitionStyle.Mbr && Layout.Placements.Any(p => p.Moves));

    public required IReadOnlyList<string> Warnings { get; init; }

    /// <summary>
    /// Clonado anterior a medias en este destino que se puede reanudar (se reanude o no, según
    /// <see cref="CloneOptions.Resume"/>); nulo si no lo hay.
    /// </summary>
    public ResumePoint? Resumable { get; init; }

    /// <summary>
    /// Se reanuda <see cref="Resumable"/>: sus particiones no se borran ni se formatean, y la copia
    /// por archivos solo copia lo que falte o haya cambiado. Lo demás se copia de nuevo.
    /// </summary>
    public bool Resumes { get; init; }

    /// <summary>Tabla de particiones del origen tal como se leyó al planificar; se revalida al ejecutar.</summary>
    internal PartitionTableInfo SourceTable { get; init; } = new(PartitionStyle.Raw, null, null, "sin leer");

    /// <summary>
    /// Bytes de datos que se escribirán en el destino, sin contar el borrado previo. Con copia
    /// inteligente es una estimación: el tamaño exacto se conoce al leer los volúmenes.
    /// </summary>
    public long BytesToCopy => Steps.Where(s => s.WritesData || s.Kind == CloneStepKind.CopyFiles).Sum(s => s.ExpectedBytes);

    /// <summary>Pasos de copia por archivos de las particiones reducidas.</summary>
    public IReadOnlyList<CloneStep> FileSteps => Steps.Where(s => s.Kind == CloneStepKind.CopyFiles).ToList();

    /// <summary>Volúmenes del origen que se leen desde una instantánea.</summary>
    public IReadOnlyList<PartitionInfo> SnapshotPartitions =>
        Steps.Where(s => s.FromSnapshot && s.Partition is not null).Select(s => s.Partition!).Distinct().ToList();

    /// <summary>Espacio del destino que queda sin asignar tras el clon.</summary>
    public long ExtraTargetBytes => Target.SizeBytes - Source.SizeBytes;
}

/// <summary>Resultado de planificar: un plan, o los motivos que lo impiden.</summary>
public sealed record ClonePlanResult
{
    public ClonePlan? Plan { get; init; }

    /// <summary>Motivos que impiden el clonado. Si hay alguno, <see cref="Plan"/> es nulo.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>Avisos que no impiden el clonado.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public static ClonePlanResult Blocked(params string[] problems) => new() { Problems = problems };
}
