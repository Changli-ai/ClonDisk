using System.Globalization;
using Cloner.Core.Cloning;
using Cloner.Core.Inventory;

namespace Cloner.Cli;

/// <summary>Comandos <c>plan-part</c> y <c>clone-part</c>: copiar una partición a otro disco (RF-15).</summary>
internal static class PartitionCommand
{
    private const string UsageArguments =
        "<disco>:<partición> <disco destino>[:<partición>] [--at <MiB>] [--fill] [--sector] [--no-verify] [--virtual-only]";

    /// <param name="execute">Falso para <c>plan-part</c>: solo muestra el plan.</param>
    public static async Task<int> RunAsync(string[] args, bool execute)
    {
        if (!TryParse(args, out var request, out var options, out var error))
        {
            Console.Error.WriteLine(error);
            Console.Error.WriteLine($"Uso: clondisk-cli {(execute ? "clone-part" : "plan-part")} {UsageArguments}");
            return CloneCommand.Usage;
        }

        var service = new CloneService(new DiskInventory());
        var result = service.CreatePartitionPlan(request, options);
        if (result.Plan is not { } plan)
        {
            Console.Error.WriteLine("No se puede copiar la partición:");
            foreach (var problem in result.Problems)
            {
                Console.Error.WriteLine($"  - {problem}");
            }

            return CloneCommand.Blocked;
        }

        WritePlan(Console.Out, plan);
        if (!execute)
        {
            Console.WriteLine();
            Console.WriteLine("No se ha escrito nada. Para copiar, usa el comando «clone-part» con los mismos argumentos.");
            return CloneCommand.Succeeded;
        }

        // RS-03: confirmación explícita antes de escribir.
        var word = plan.Replaced is null ? CloneText.CopyConfirmationWord : CloneText.ConfirmationWord;
        Console.WriteLine();
        Console.Write(plan.Replaced is { } replaced
            ? $"Para borrar la partición {replaced.Number} del disco {plan.Target.Number} y copiar, escribe {word} y pulsa Intro: "
            : $"Para crear la partición en el disco {plan.Target.Number} y copiar, escribe {word} y pulsa Intro: ");
        if (!string.Equals(Console.ReadLine()?.Trim(), word, StringComparison.Ordinal))
        {
            Console.WriteLine("Cancelado. No se ha escrito nada.");
            return CloneCommand.Cancelled;
        }

        return await ExecuteAsync(service, plan);
    }

    public static void WritePlan(TextWriter output, PartitionClonePlan plan)
    {
        output.WriteLine("Plan de copia de una partición");
        output.WriteLine();
        output.WriteLine($"  Origen:  {PartitionCloneText.Source(plan)}");
        output.WriteLine($"           {plan.Source.Describe(CultureInfo.GetCultureInfo("es-ES"))}");
        output.WriteLine($"  Destino: {PartitionCloneText.Destination(plan)}");
        output.WriteLine($"           {plan.Target.Describe(CultureInfo.GetCultureInfo("es-ES"))}");
        output.WriteLine();
        output.WriteLine($"  {PartitionCloneText.Erased(plan)}");
        output.WriteLine($"  {PartitionCloneText.Method(plan)}. Verificación al terminar: {(plan.Options.Verify && !plan.CopiesFiles ? "sí" : "no")}.");
        if (plan.Warnings.Count > 0)
        {
            output.WriteLine();
            output.WriteLine("  Avisos:");
            foreach (var warning in plan.Warnings)
            {
                output.WriteLine($"    - {warning}");
            }
        }
    }

    private static async Task<int> ExecuteAsync(CloneService service, PartitionClonePlan plan)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            if (!cancellation.IsCancellationRequested)
            {
                Console.WriteLine();
                Console.WriteLine("Cancelando…");
                cancellation.Cancel();
            }
        };

        Console.CancelKeyPress += onCancel;
        try
        {
            Console.WriteLine();
            Console.WriteLine("Copiando. Pulsa Ctrl+C para cancelar.");
            var progress = new CloneCommand.ConsoleProgress();
            var result = await service.RunAsync(plan, progress, cancellation.Token);
            progress.Complete();

            Console.WriteLine();
            Console.WriteLine($"{CloneText.Outcome(result.Outcome)}: {result.Message}");
            Console.WriteLine($"Duración: {CloneText.Duration(result.Elapsed)}.");
            if (result.LogPath is not null)
            {
                Console.WriteLine($"Registro: {result.LogPath}");
            }

            return result.Outcome switch
            {
                CloneOutcome.Succeeded => CloneCommand.Succeeded,
                CloneOutcome.Cancelled => CloneCommand.Cancelled,
                CloneOutcome.VerificationFailed => CloneCommand.VerificationFailed,
                _ => CloneCommand.Failed,
            };
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static bool TryParse(string[] args, out PartitionCloneRequest request, out PartitionCloneOptions options, out string? error)
    {
        request = new PartitionCloneRequest { SourceDisk = -1, SourcePartition = -1, TargetDisk = -1 };
        options = new PartitionCloneOptions();
        error = null;

        var positional = new List<string>();
        long? at = null;
        var rest = args.Skip(1).ToList();
        for (var i = 0; i < rest.Count; i++)
        {
            switch (rest[i].ToLowerInvariant())
            {
                case "--no-verify":
                    options = options with { Verify = false };
                    break;
                case "--sector":
                    options = options with { Mode = CloneMode.SectorBySector };
                    break;
                case "--fill":
                    options = options with { FillFreeSpace = true };
                    break;
                case "--virtual-only":
                    options = options with { VirtualTargetOnly = true };
                    break;
                case "--at":
                    if (i + 1 >= rest.Count || !long.TryParse(rest[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var mib))
                    {
                        error = "Después de --at va el principio del espacio libre en MiB (el que muestra «list»).";
                        return false;
                    }

                    at = mib * FreeSpace.MiB;
                    i++;
                    break;
                default:
                    if (rest[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        error = $"Argumento no válido: {rest[i]}";
                        return false;
                    }

                    positional.Add(rest[i]);
                    break;
            }
        }

        if (positional.Count != 2 || !TryDiskPartition(positional[0], out var sourceDisk, out var sourcePartition) || sourcePartition is null
            || !TryDiskPartition(positional[1], out var targetDisk, out var targetPartition))
        {
            error = "Indica la partición de origen como <disco>:<partición> (por ejemplo, 1:3) y el disco de destino, con «:<partición>» si se sustituye una de sus particiones.";
            return false;
        }

        if (targetPartition is not null && (at is not null || options.FillFreeSpace))
        {
            error = "--at y --fill solo sirven para copiar en espacio libre, no al sustituir una partición.";
            return false;
        }

        request = new PartitionCloneRequest
        {
            SourceDisk = sourceDisk,
            SourcePartition = sourcePartition.Value,
            TargetDisk = targetDisk,
            TargetPartition = targetPartition,
            FreeOffset = at,
        };
        return true;
    }

    private static bool TryDiskPartition(string text, out int disk, out int? partition)
    {
        partition = null;
        var parts = text.Split(':');
        if (parts.Length is < 1 or > 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out disk))
        {
            disk = -1;
            return false;
        }

        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return false;
            }

            partition = number;
        }

        return true;
    }
}
