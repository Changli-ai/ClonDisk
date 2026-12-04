using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cloner.Core.Inventory;
using Cloner.Core.PartitionTables;

namespace Cloner.Core.Cloning;

/// <summary>
/// Lo que queda en un destino tras cancelar (o interrumpir) un clonado durante la copia archivo a
/// archivo de sus particiones reducidas (RF-14), para poder reanudarlo. El destino se queda sin
/// tabla, como cualquier clon interrumpido (RS-05), pero esas particiones conservan su NTFS
/// («ClonDisk incompleto») con lo ya copiado. Se reconocen por su posición en el disco y por el
/// número de serie que recibió cada NTFS al formatearlo.
/// </summary>
public sealed record ResumePoint
{
    public int Version { get; init; } = 1;

    public string? SourceSerial { get; init; }

    /// <summary>GUID (GPT) o firma (MBR) del disco de origen.</summary>
    public string? SourceIdentifier { get; init; }

    public long SourceSize { get; init; }

    public string? TargetSerial { get; init; }
    public string? TargetLocation { get; init; }
    public string? TargetDevicePath { get; init; }
    public long TargetSize { get; init; }

    /// <summary>
    /// Identificador de la tabla provisional con la que se copiaban los archivos. Si el proceso se
    /// terminó a la fuerza, el destino se queda con ella en lugar de sin tabla.
    /// </summary>
    public string? TableIdentifier { get; init; }

    public DateTime StartedUtc { get; init; }
    public DateTime UpdatedUtc { get; init; }

    /// <summary>Bytes de archivos que había en el destino la última vez que se guardó.</summary>
    public long BytesCopied { get; init; }

    /// <summary>Particiones reducidas que ya tienen su NTFS y parte de sus archivos.</summary>
    public IReadOnlyList<ResumePartition> Partitions { get; init; } = [];

    internal static ResumePoint Start(ClonePlan plan, string? tableIdentifier, DateTime now) => new()
    {
        SourceSerial = plan.Source.SerialNumber,
        SourceIdentifier = plan.Source.Identifier,
        SourceSize = plan.Source.SizeBytes,
        TargetSerial = plan.Target.SerialNumber,
        TargetLocation = plan.Target.Location,
        TargetDevicePath = plan.Target.DevicePath,
        TargetSize = plan.Target.SizeBytes,
        TableIdentifier = tableIdentifier,
        StartedUtc = now,
        UpdatedUtc = now,
    };
}

/// <summary>Una partición reducida del destino con su NTFS ya creado.</summary>
/// <param name="SourceNumber">Número de la partición del origen que se copia en ella.</param>
/// <param name="VolumeSerial">Número de serie del NTFS (sector de arranque, posición 0x48).</param>
public sealed record ResumePartition(int SourceNumber, long TargetOffset, long TargetSize, ulong VolumeSerial);

/// <summary>Dónde se guardan los puntos de reanudación: uno por disco de destino.</summary>
internal interface IResumeStore
{
    ResumePoint? Load(DiskIdentity target);

    void Save(ResumePoint point);

    void Delete(DiskIdentity target);
}

/// <summary>Puntos de reanudación en archivos JSON, en %LOCALAPPDATA%\ClonDisk\Reanudar.</summary>
internal sealed class ResumeStore(string directory) : IResumeStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClonDisk", "Reanudar");

    public ResumePoint? Load(DiskIdentity target)
    {
        var path = PathFor(target.SerialNumber, target.Location, target.DevicePath, target.SizeBytes);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<ResumePoint>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Save(ResumePoint point)
    {
        ArgumentNullException.ThrowIfNull(point);
        var path = PathFor(point.TargetSerial, point.TargetLocation, point.TargetDevicePath, point.TargetSize);
        Directory.CreateDirectory(directory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(point, Json));
        File.Move(temporary, path, overwrite: true);
    }

    public void Delete(DiskIdentity target)
    {
        var path = PathFor(target.SerialNumber, target.Location, target.DevicePath, target.SizeBytes);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>Un archivo por disco: el nombre sale de su número de serie (o de su ubicación) y su capacidad.</summary>
    private string PathFor(string? serial, string? location, string? devicePath, long size)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{serial ?? location ?? devicePath}|{size}").ToUpperInvariant();
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
        return Path.Combine(directory, $"destino-{name}.json");
    }
}

/// <summary>
/// Decide si un clonado puede reanudar lo que dejó a medias otro anterior en el mismo destino. No
/// escribe nada: lee la tabla del destino y el sector de arranque de cada partición reducida.
/// </summary>
internal static class ResumeCheck
{
    /// <summary>Firma de un sector de arranque NTFS («NTFS    » en la posición 3).</summary>
    private static ReadOnlySpan<byte> NtfsOemId => "NTFS    "u8;

    /// <summary>
    /// Aplica al plan el punto de reanudación, si lo hay y es válido. Si no lo es, el plan queda
    /// igual y avisa de por qué se empieza de cero.
    /// </summary>
    /// <param name="readTarget">Lee del destino (posición, longitud); nulo si no se puede leer.</param>
    public static ClonePlan Apply(ClonePlan plan, ResumePoint? point, Func<long, int, byte[]>? readTarget)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (point is null)
        {
            return plan;
        }

        var reason = PlanMismatch(plan, point)
            ?? (readTarget is null ? "no se pudo leer el destino" : TargetMismatch(plan, point, readTarget));
        if (reason is not null)
        {
            return plan with
            {
                Warnings = [.. plan.Warnings, $"En este destino hay un clonado anterior a medias (del {When(point)}), pero no se puede reanudar: {reason}. Se empieza de cero."],
            };
        }

        if (!plan.Options.Resume)
        {
            return plan with
            {
                Resumable = point,
                Warnings = [.. plan.Warnings, $"En este destino hay un clonado anterior a medias (del {When(point)}) que se podría reanudar. Se empieza de cero: lo que ya se había copiado se borra."],
            };
        }

        // Las particiones con lo ya copiado no se borran ni se formatean: se actualizan.
        var kept = point.Partitions.Select(p => p.TargetOffset).ToHashSet();
        var steps = plan.Steps.Where(s => !(s.Kind == CloneStepKind.Clear && kept.Contains(s.Offset))).ToList();
        var names = point.Partitions
            .Select(p => plan.FileSteps.First(s => s.Offset == p.TargetOffset).Partition!)
            .Select(p => $"la partición {p.Number} ({(p.DriveLetter is { } letter ? $"{letter}:" : p.Volume?.Label ?? InventoryText.Kind(p.Kind))})");
        var note = $"Se reanuda el clonado interrumpido el {When(point)}: en el destino, {string.Join(" y ", names)} ya tiene "
            + $"{ByteSize.Format(point.BytesCopied, CultureInfo.GetCultureInfo("es-ES"))} copiados archivo a archivo. Solo se copian los archivos que falten o hayan cambiado "
            + "y se borran del clon los que ya no estén en el origen. El resto del disco se copia de nuevo.";
        return plan with { Steps = steps, Resumable = point, Resumes = true, Warnings = [note, .. plan.Warnings] };
    }

    /// <summary>Lo que impide reanudar según el plan (otro origen, otra distribución…), o nulo.</summary>
    internal static string? PlanMismatch(ClonePlan plan, ResumePoint point)
    {
        if (point.Version != 1)
        {
            return "lo guardó otra versión de ClonDisk";
        }

        if (point.SourceSize != plan.Source.SizeBytes
            || !string.Equals(point.SourceIdentifier, plan.Source.Identifier, StringComparison.OrdinalIgnoreCase)
            || !SameOrUnknown(point.SourceSerial, plan.Source.SerialNumber))
        {
            return "era de otro disco de origen";
        }

        if (point.TargetSize != plan.Target.SizeBytes || !SameOrUnknown(point.TargetSerial, plan.Target.SerialNumber))
        {
            return "era de otro disco de destino";
        }

        if (point.Partitions.Count == 0 || plan.FileSteps.Count == 0)
        {
            return "este clonado no copia archivo a archivo";
        }

        foreach (var kept in point.Partitions)
        {
            var step = plan.FileSteps.FirstOrDefault(s => s.Offset == kept.TargetOffset);
            if (step is null || step.Length != kept.TargetSize || step.Partition!.Number != kept.SourceNumber)
            {
                return "las particiones del destino quedarían en otra posición o con otro tamaño";
            }

            // Lo que se borra al empezar (y al cancelar) no puede caer dentro de la partición.
            var end = kept.TargetOffset + kept.TargetSize;
            if (plan.Steps.Any(s => s.Kind == CloneStepKind.Clear && s.Offset != kept.TargetOffset && s.Offset < end && s.End > kept.TargetOffset))
            {
                return "la partición reducida llega a una zona del disco que se borra al empezar";
            }
        }

        return null;
    }

    /// <summary>Lo que impide reanudar según el contenido del destino, o nulo.</summary>
    internal static string? TargetMismatch(ClonePlan plan, ResumePoint point, Func<long, int, byte[]> readTarget)
    {
        var sectorSize = plan.Target.SectorSize;
        var table = PartitionTable.Read(readTarget(0, PartitionTable.HeadBytes), sectorSize);
        if (table.Style != PartitionStyle.Raw && !string.Equals(table.Identifier, point.TableIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            return "el destino tiene ahora otra tabla de particiones";
        }

        foreach (var kept in point.Partitions)
        {
            if (NtfsSerial(readTarget(kept.TargetOffset, sectorSize)) != kept.VolumeSerial)
            {
                return "en el destino ya no está la copia a medias";
            }
        }

        return null;
    }

    /// <summary>Número de serie de un sector de arranque NTFS, o nulo si no lo es.</summary>
    internal static ulong? NtfsSerial(ReadOnlySpan<byte> bootSector) =>
        bootSector.Length >= 0x50 && bootSector.Slice(3, 8).SequenceEqual(NtfsOemId)
            ? BinaryPrimitives.ReadUInt64LittleEndian(bootSector[0x48..])
            : null;

    private static bool SameOrUnknown(string? expected, string? actual) =>
        expected is null || actual is null
        || string.Equals(Normalize(expected), Normalize(actual), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string serial) =>
        string.Concat(serial.Where(c => !char.IsWhiteSpace(c) && c is not ('-' or '_' or '.')));

    private static string When(ResumePoint point) =>
        point.UpdatedUtc.ToLocalTime().ToString("d 'de' MMMM 'a las' H:mm", CultureInfo.GetCultureInfo("es-ES"));
}
