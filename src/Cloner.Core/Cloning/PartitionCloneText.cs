using System.Globalization;
using Cloner.Core.Inventory;

namespace Cloner.Core.Cloning;

/// <summary>Textos en español de la copia de una partición, para la CLI y la interfaz.</summary>
public static class PartitionCloneText
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("es-ES");

    /// <summary>Nombre corto de una partición: letra y etiqueta, o su etiqueta, o su tipo.</summary>
    public static string Name(PartitionInfo partition)
    {
        ArgumentNullException.ThrowIfNull(partition);
        return partition.DriveLetter is { } letter
            ? partition.Volume?.Label is { Length: > 0 } label ? $"{letter}: {label}" : $"{letter}:"
            : partition.Volume?.Label is { Length: > 0 } name ? name : InventoryText.Kind(partition.Kind);
    }

    /// <summary>«Partición 2 (E: Datos, 100 GB) del disco 1».</summary>
    public static string Source(PartitionClonePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var partition = plan.SourcePartition;
        return $"Partición {partition.Number} ({Name(partition)}, {Size(partition.SizeBytes)}) del disco {plan.Source.Number}";
    }

    /// <summary>Dónde queda la copia.</summary>
    public static string Destination(PartitionClonePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.Replaced is { } replaced
            ? $"En lugar de la partición {replaced.Number} ({Name(replaced)}, {Size(replaced.SizeBytes)}) del disco {plan.Target.Number}"
            : $"Partición nueva de {Size(plan.TargetSize)} en el espacio libre del disco {plan.Target.Number}";
    }

    /// <summary>Cómo se copia y cuánto.</summary>
    public static string Method(PartitionClonePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.CopiesFiles)
        {
            return $"Archivo a archivo, porque la copia es más pequeña que el origen: unos {Size(plan.BytesToCopy)}";
        }

        return plan.UsedBlocksOnly
            ? $"Copia inteligente, solo los bloques en uso: unos {Size(plan.BytesToCopy)}"
            : $"Copia íntegra de la partición: {Size(plan.BytesToCopy)}";
    }

    /// <summary>Qué se pierde en el destino.</summary>
    public static string Erased(PartitionClonePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.Replaced is { } replaced
            ? $"Se borrará todo el contenido de la partición {replaced.Number} ({Name(replaced)}, {Size(replaced.SizeBytes)}"
                + (replaced.Volume is { } volume ? $", {Size(volume.UsedBytes)} en uso" : string.Empty) + $") del disco {plan.Target.Number}."
            : $"No se borra nada: la copia va al espacio sin particionar del disco {plan.Target.Number} y sus particiones no se tocan.";
    }

    private static string Size(long bytes) => ByteSize.Format(bytes, Culture);
}
