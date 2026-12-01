using System.Globalization;
using Cloner.Core;
using Cloner.Core.Cloning;
using Cloner.Core.Inventory;

namespace Cloner.Cli;

/// <summary>
/// Comando <c>own-boot</c>: hace que el Windows en uso arranque con la partición EFI de su propio
/// disco, y no con la de otro, para que ese otro disco deje de ser necesario.
/// </summary>
internal static class OwnBootCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            Console.Error.WriteLine("Uso: clondisk-cli own-boot <disco>   (el disco del Windows en uso, como lo muestra «list»)");
            return CloneCommand.Usage;
        }

        if (!Elevation.IsAdministrator())
        {
            Console.Error.WriteLine("Para cambiar el arranque hay que ejecutar la consola como administrador.");
            return CloneCommand.Blocked;
        }

        var inventory = new DiskInventory();
        var disks = inventory.GetDisks();
        var disk = disks.FirstOrDefault(d => d.Number == number);
        if (disk is null)
        {
            Console.Error.WriteLine($"No existe el disco {number}. Usa «list» para ver los discos.");
            return CloneCommand.Usage;
        }

        if (BootTransferService.CannotTransfer(disk) is { } reason)
        {
            Console.Error.WriteLine($"No se puede hacer en el disco {number}: {reason}");
            return CloneCommand.Blocked;
        }

        var current = disks.FirstOrDefault(d => d.ContainsBootLoader && !d.ContainsWindows);
        Console.WriteLine($"Ahora el Windows en uso arranca con la partición EFI {(current is null ? "de otro disco" : $"del disco {current.Number} ({current.Model})")}.");
        Console.WriteLine($"Se crearán sus archivos de arranque con bcdboot en la partición EFI del disco {number}: {disk.Model}.");
        Console.WriteLine("No se borran datos ni particiones y no se toca el otro disco. bcdboot añade este disco al orden");
        Console.WriteLine("de arranque del equipo; el otro disco sigue siendo el del arranque hasta que reinicies.");
        if (disk.Partitions.Any(p => p.ContainsWindows && p.Encryption is EncryptionState.On))
        {
            Console.WriteLine("C: está cifrada con BitLocker: al reiniciar puede pedir la clave de recuperación.");
        }

        Console.Write($"Para continuar, escribe {CloneText.BootTransferConfirmationWord} y pulsa Intro: ");
        if (!string.Equals(Console.ReadLine()?.Trim(), CloneText.BootTransferConfirmationWord, StringComparison.Ordinal))
        {
            Console.WriteLine("Cancelado. No se ha cambiado nada.");
            return CloneCommand.Cancelled;
        }

        var progress = new Progress<string>(text => Console.WriteLine($"  {text}…"));
        var result = await new BootTransferService(inventory).TransferAsync(number, progress);
        Console.WriteLine();
        Console.WriteLine(result.Succeeded ? $"Completado: {result.Message}" : $"Ha fallado: {result.Message}");
        if (result.LogPath is not null)
        {
            Console.WriteLine($"Registro: {result.LogPath}");
        }

        return result.Succeeded ? CloneCommand.Succeeded : CloneCommand.Failed;
    }
}
