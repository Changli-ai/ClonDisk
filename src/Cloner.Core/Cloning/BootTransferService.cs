using Cloner.Core.Inventory;
using Cloner.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Cloner.Core.Cloning;

/// <summary>
/// Hace que el Windows en uso arranque desde su propio disco cuando arranca con la partición EFI de
/// otro (caso real del 20/11/2026 y del 01/12/2026: un clon anterior conectado se quedó con el
/// arranque y no se podía usar como destino ni limpiar).
/// </summary>
public interface IBootTransferService
{
    /// <summary>Crea el arranque en la EFI del disco indicado. No lanza: los fallos van en el resultado.</summary>
    Task<BootRepairResult> TransferAsync(int diskNumber, IProgress<string>? progress);
}

/// <summary>Arranque propio para el disco del Windows en uso, contra los discos reales. Requiere administrador.</summary>
public sealed class BootTransferService(IDiskInventory inventory, string? logDirectory = null) : IBootTransferService
{
    /// <summary>
    /// Muestra la acción en este disco: tiene el Windows en uso, pero su arranque está en otro disco.
    /// Si además <see cref="CannotTransfer"/> da un motivo, se muestra en vez de la acción.
    /// </summary>
    public static bool Applies(DiskInfo disk) => BootTransferrer.Applies(disk);

    /// <summary>Motivo por el que no se puede hacer en ese disco, o nulo.</summary>
    public static string? CannotTransfer(DiskInfo disk) => BootTransferrer.Check(disk);

    public Task<BootRepairResult> TransferAsync(int diskNumber, IProgress<string>? progress) =>
        Task.Factory.StartNew(() => Transfer(diskNumber, progress), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private BootRepairResult Transfer(int diskNumber, IProgress<string>? progress)
    {
        if (!Elevation.IsAdministrator())
        {
            return new BootRepairResult(false, "Para cambiar el arranque hay que ejecutar la aplicación como administrador.");
        }

        using var log = FileLogger.Create(logDirectory ?? CloneService.DefaultLogDirectory, "arranque");
        BootRepairResult result;
        try
        {
            // RS-04: se decide con un inventario recién leído, no con el que se mostró.
            var disk = inventory.GetDisks().FirstOrDefault(d => d.Number == diskNumber);
            result = disk is null
                ? new BootRepairResult(false, $"No se encuentra el disco {diskNumber}. Actualiza la lista de discos.")
                : new BootTransferrer(new Devices.TargetFinisher(inventory), log)
                    .Transfer(disk, Environment.GetFolderPath(Environment.SpecialFolder.Windows), progress);
        }
        catch (DiskInventoryException ex)
        {
            result = new BootRepairResult(false, ex.Message);
        }

        return result with { LogPath = log.FilePath };
    }
}

/// <summary>
/// Crea con bcdboot los archivos de arranque del Windows en uso en la partición EFI de su propio
/// disco (formateándola en FAT32 si está vacía). bcdboot añade además la entrada «Windows Boot
/// Manager» de esa EFI al firmware. No borra particiones ni toca la tabla del disco, y no toca el
/// otro disco: deja de ser el del arranque cuando el equipo arranca desde este.
/// </summary>
internal sealed class BootTransferrer(ITargetFinisher finisher, ILogger log)
{
    public static bool Applies(DiskInfo disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        return disk.ContainsWindows && !disk.ContainsBootLoader;
    }

    public static string? Check(DiskInfo disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        if (!disk.ContainsWindows)
        {
            return "Este disco no tiene el Windows en uso.";
        }

        if (disk.ContainsBootLoader)
        {
            return "El Windows en uso ya arranca desde este disco.";
        }

        if (disk.PartitionStyle != PartitionStyle.Gpt)
        {
            return "Solo está disponible para discos GPT (arranque UEFI). En un disco MBR (arranque BIOS) hay que marcar como activa una partición de este disco y rehacer en ella el arranque.";
        }

        if (!disk.Partitions.Any(p => p.ContainsWindows))
        {
            return "No se encuentra la partición de Windows en este disco.";
        }

        var efi = disk.Partitions.FirstOrDefault(p => p.Kind == PartitionKind.EfiSystem);
        if (efi is null)
        {
            return "Este disco no tiene partición EFI propia, que es de donde arranca Windows en UEFI. Habría que crearla (por ejemplo, de 100 MB, reduciendo C: en Administración de discos).";
        }

        if (efi.Volume is not { } volume)
        {
            return "La partición EFI de este disco no tiene un volumen que Windows reconozca.";
        }

        if (!string.IsNullOrEmpty(volume.FileSystem) && !IsFat(volume.FileSystem))
        {
            return $"La partición EFI de este disco tiene el sistema de archivos {volume.FileSystem}, y debe ser FAT32.";
        }

        return null;
    }

    /// <param name="windowsDirectory">Carpeta del Windows en uso (por ejemplo, <c>C:\Windows</c>).</param>
    public BootRepairResult Transfer(DiskInfo disk, string windowsDirectory, IProgress<string>? progress)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentException.ThrowIfNullOrEmpty(windowsDirectory);
        BootTransferLog.Started(log, disk.Number, disk.Model, disk.SerialNumber);
        var problem = Check(disk);
        if (problem is not null)
        {
            return Fail(problem);
        }

        // La carpeta del Windows en uso tiene que estar en este disco.
        var windows = disk.Partitions.First(p => p.ContainsWindows);
        if (windows.DriveLetter is { } letter && char.ToUpperInvariant(windowsDirectory[0]) != char.ToUpperInvariant(letter))
        {
            return Fail($"El Windows en uso está en {windowsDirectory}, y la partición de Windows de este disco es {letter}:.");
        }

        var efi = disk.Partitions.First(p => p.Kind == PartitionKind.EfiSystem);
        var volume = efi.Volume!;
        try
        {
            if (string.IsNullOrEmpty(volume.FileSystem))
            {
                progress?.Report("Formateando la partición EFI en FAT32");
                finisher.FormatVolume(volume.Path, "EFI", "FAT32");
                BootTransferLog.Formatted(log, efi.Number);
            }

            progress?.Report("Creando los archivos de arranque con bcdboot");
            finisher.WriteBootFiles(windowsDirectory, volume.Path, uefi: true);
            BootTransferLog.Done(log, efi.Number, windowsDirectory);
        }
        catch (Exception ex) when (ex is CloneException or IOException or UnauthorizedAccessException)
        {
            return Fail(ex.Message);
        }

        return new BootRepairResult(true,
            $"Listo: el Windows en uso tiene ahora su arranque en la partición EFI del disco {disk.Number}. "
            + "Reinicia el equipo para que arranque desde ella. Para comprobarlo, apágalo, desconecta el otro disco y enciéndelo: si Windows arranca, ya no depende de él. "
            + "Si al reiniciar sigue arrancando desde el otro disco, elige este primero en el orden de arranque del equipo (BIOS/UEFI). "
            + "Cuando el equipo arranque desde este disco, el otro aparecerá sin candado y podrás usarlo como destino o limpiarlo.");

        BootRepairResult Fail(string reason)
        {
            BootTransferLog.Failed(log, reason);
            return new BootRepairResult(false, reason);
        }
    }

    private static bool IsFat(string fileSystem) =>
        fileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase);
}

internal static partial class BootTransferLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Arranque propio para el Windows en uso del disco {Number} ({Model}, serie {Serial}).")]
    public static partial void Started(ILogger logger, int number, string model, string? serial);

    [LoggerMessage(Level = LogLevel.Information, Message = "Partición EFI {Partition} formateada en FAT32.")]
    public static partial void Formatted(ILogger logger, int partition);

    [LoggerMessage(Level = LogLevel.Information, Message = "Archivos de arranque creados en la partición EFI {Partition} para {Windows}.")]
    public static partial void Done(ILogger logger, int partition, string windows);

    [LoggerMessage(Level = LogLevel.Error, Message = "No se cambió el arranque: {Reason}")]
    public static partial void Failed(ILogger logger, string reason);
}
