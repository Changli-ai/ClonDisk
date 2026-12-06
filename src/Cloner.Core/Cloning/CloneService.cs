using Cloner.Core.Devices;
using Cloner.Core.Inventory;
using Cloner.Core.Logging;
using Cloner.Core.PartitionTables;

namespace Cloner.Core.Cloning;

/// <summary>Punto de entrada del clonado para la CLI y la interfaz.</summary>
public interface ICloneService
{
    /// <summary>Planifica un clonado sin escribir nada. Lee la tabla de particiones del origen.</summary>
    ClonePlanResult CreatePlan(int sourceNumber, int targetNumber, CloneOptions options);

    /// <summary>Ejecuta un plan en segundo plano. No lanza excepciones: el resultado describe cualquier fallo.</summary>
    Task<CloneResult> RunAsync(ClonePlan plan, IProgress<CloneProgress>? progress, CancellationToken cancellationToken);
}

/// <summary>Copia de una partición a otro disco (RF-15), para la CLI y la interfaz.</summary>
public interface IPartitionCloneService
{
    /// <summary>Planifica la copia sin escribir nada. Lee las tablas de particiones de los dos discos.</summary>
    PartitionClonePlanResult CreatePartitionPlan(PartitionCloneRequest request, PartitionCloneOptions options);

    /// <summary>Ejecuta un plan en segundo plano. No lanza excepciones: el resultado describe cualquier fallo.</summary>
    Task<CloneResult> RunAsync(PartitionClonePlan plan, IProgress<CloneProgress>? progress, CancellationToken cancellationToken);
}

/// <summary>Clonado contra los discos reales del equipo. Requiere administrador.</summary>
public sealed class CloneService : ICloneService, IPartitionCloneService
{
    private readonly IDiskInventory _inventory;
    private readonly ResumeStore _resume;

    /// <param name="resumeDirectory">Carpeta de los puntos de reanudación; por defecto, %LOCALAPPDATA%\ClonDisk\Reanudar.</param>
    public CloneService(IDiskInventory inventory, string? logDirectory = null, string? resumeDirectory = null)
    {
        _inventory = inventory;
        LogDirectory = logDirectory ?? DefaultLogDirectory;
        _resume = new ResumeStore(resumeDirectory ?? ResumeStore.DefaultDirectory);
    }

    /// <summary>Carpeta de los registros: %LOCALAPPDATA%\ClonDisk\Registros.</summary>
    public static string DefaultLogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClonDisk", "Registros");

    public string LogDirectory { get; }

    public ClonePlanResult CreatePlan(int sourceNumber, int targetNumber, CloneOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Elevation.IsAdministrator())
        {
            return ClonePlanResult.Blocked("Para clonar hay que ejecutar la aplicación como administrador.");
        }

        IReadOnlyList<DiskInfo> disks;
        try
        {
            disks = _inventory.GetDisks();
        }
        catch (DiskInventoryException ex)
        {
            return ClonePlanResult.Blocked(ex.Message);
        }

        var source = disks.FirstOrDefault(d => d.Number == sourceNumber);
        var target = disks.FirstOrDefault(d => d.Number == targetNumber);
        if (source is null || target is null)
        {
            return ClonePlanResult.Blocked($"No existe el disco {(source is null ? sourceNumber : targetNumber)}.");
        }

        var environment = new CloneEnvironment
        {
            HostDiskNumber = HostDisk.FindDiskNumber(AppContext.BaseDirectory, disks),
            SnapshotsAvailable = !Elevation.IsWinPE(),
        };
        var result = ClonePlanner.Create(source, target, TryReadTable(source), environment, options);
        if (result.Plan is not { } plan)
        {
            return result;
        }

        // Un clonado anterior a medias en este destino: se reanuda si sigue ahí intacto.
        var point = _resume.Load(plan.Target);
        if (point is null)
        {
            return result;
        }

        plan = ReadTarget(target, read => ResumeCheck.Apply(plan, point, read));
        return result with { Plan = plan, Warnings = plan.Warnings };
    }

    /// <summary>Abre el destino en solo lectura y comprueba que es el del plan antes de leerlo.</summary>
    private static ClonePlan ReadTarget(DiskInfo target, Func<Func<long, int, byte[]>?, ClonePlan> use)
    {
        try
        {
            using var device = DiskDevice.OpenDisk(target.Number, writable: false);
            if (DiskIdentity.From(target).FindMismatch(device.QueryFacts()) is not null)
            {
                return use(null);
            }

            return use((offset, length) =>
            {
                using var buffer = new AlignedBuffer(length);
                device.Read(offset, buffer.Span);
                return buffer.Span.ToArray();
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return use(null);
        }
    }

    public Task<CloneResult> RunAsync(ClonePlan plan, IProgress<CloneProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return Task.Factory.StartNew(
            () => Run(plan, progress, cancellationToken),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private CloneResult Run(ClonePlan plan, IProgress<CloneProgress>? progress, CancellationToken cancellationToken)
    {
        using var log = FileLogger.Create(LogDirectory, "clonado");
        CloneResult result;
        try
        {
            // RS-04: justo antes de escribir se comprueba con un inventario nuevo que los discos siguen siendo los del plan.
            var change = PlanValidation.FindChange(plan, _inventory.GetDisks());
            if (change is not null)
            {
                CloneLog.RevalidationFailed(log, change);
                result = new CloneResult
                {
                    Outcome = CloneOutcome.Failed,
                    Message = $"{change} No se ha escrito nada. Vuelve a revisar el clonado.",
                };
            }
            else
            {
                var executor = new CloneExecutor(new Win32DiskAccess(plan.Options.VirtualTargetOnly, _inventory), log, resume: _resume);
                result = executor.Execute(plan, progress, cancellationToken);
            }
        }
        catch (DiskInventoryException ex)
        {
            CloneLog.RevalidationError(log, ex);
            result = new CloneResult { Outcome = CloneOutcome.Failed, Message = $"{ex.Message} No se ha escrito nada." };
        }

        return result with { LogPath = log.FilePath };
    }

    private static PartitionTableInfo? TryReadTable(DiskInfo source) =>
        TryReadHead(source) is { } head ? PartitionTable.Read(head, source.LogicalSectorSize) : null;

    /// <summary>Lee en solo lectura el primer MiB del disco (su tabla), si sigue siendo el del inventario.</summary>
    private static byte[]? TryReadHead(DiskInfo disk)
    {
        try
        {
            using var device = DiskDevice.OpenDisk(disk.Number, writable: false);
            if (DiskIdentity.From(disk).FindMismatch(device.QueryFacts()) is not null || device.SectorSize != disk.LogicalSectorSize)
            {
                return null;
            }

            using var buffer = new AlignedBuffer(PartitionTable.HeadBytes);
            device.Read(0, buffer.Span);
            return buffer.Span.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public PartitionClonePlanResult CreatePartitionPlan(PartitionCloneRequest request, PartitionCloneOptions options)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        if (!Elevation.IsAdministrator())
        {
            return PartitionClonePlanResult.Blocked("Para copiar una partición hay que ejecutar la aplicación como administrador.");
        }

        IReadOnlyList<DiskInfo> disks;
        try
        {
            disks = _inventory.GetDisks();
        }
        catch (DiskInventoryException ex)
        {
            return PartitionClonePlanResult.Blocked(ex.Message);
        }

        var source = disks.FirstOrDefault(d => d.Number == request.SourceDisk);
        var target = disks.FirstOrDefault(d => d.Number == request.TargetDisk);
        if (source is null || target is null)
        {
            return PartitionClonePlanResult.Blocked($"No existe el disco {(source is null ? request.SourceDisk : request.TargetDisk)}.");
        }

        var environment = new CloneEnvironment
        {
            HostDiskNumber = HostDisk.FindDiskNumber(AppContext.BaseDirectory, disks),
            SnapshotsAvailable = !Elevation.IsWinPE(),
        };
        return PartitionClonePlanner.Create(source, TryReadHead(source), target, TryReadHead(target), environment, request, options);
    }

    public Task<CloneResult> RunAsync(PartitionClonePlan plan, IProgress<CloneProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return Task.Factory.StartNew(
            () => Run(plan, progress, cancellationToken),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private CloneResult Run(PartitionClonePlan plan, IProgress<CloneProgress>? progress, CancellationToken cancellationToken)
    {
        using var log = FileLogger.Create(LogDirectory, "particion");
        CloneResult result;
        try
        {
            // RS-04: justo antes de escribir, los discos y sus particiones siguen siendo los del plan.
            var change = PlanValidation.FindChange(plan, _inventory.GetDisks());
            if (change is not null)
            {
                CloneLog.RevalidationFailed(log, change);
                result = new CloneResult
                {
                    Outcome = CloneOutcome.Failed,
                    Message = $"{change} No se ha escrito nada. Vuelve a revisar la copia.",
                };
            }
            else
            {
                var executor = new PartitionCloneExecutor(new Win32DiskAccess(plan.Options.VirtualTargetOnly, _inventory), log);
                result = executor.Execute(plan, progress, cancellationToken);
            }
        }
        catch (DiskInventoryException ex)
        {
            CloneLog.RevalidationError(log, ex);
            result = new CloneResult { Outcome = CloneOutcome.Failed, Message = $"{ex.Message} No se ha escrito nada." };
        }

        return result with { LogPath = log.FilePath };
    }
}

/// <summary>Comprobaciones previas a la ejecución sobre un inventario recién leído.</summary>
internal static class PlanValidation
{
    /// <summary>Describe qué cambió desde que se hizo el plan, o nulo si nada.</summary>
    public static string? FindChange(ClonePlan plan, IReadOnlyList<DiskInfo> disks) =>
        FindChange([(plan.Source, plan.SourcePartitions, "origen"), (plan.Target, plan.TargetPartitions, "destino")], disks);

    /// <summary>Lo mismo para la copia de una partición: sus dos discos y todas sus particiones.</summary>
    public static string? FindChange(PartitionClonePlan plan, IReadOnlyList<DiskInfo> disks) =>
        FindChange([(plan.Source, plan.SourcePartitions, "origen"), (plan.Target, plan.TargetPartitions, "destino")], disks);

    private static string? FindChange(IReadOnlyList<(DiskIdentity Identity, IReadOnlyList<PartitionInfo> Partitions, string Role)> planned, IReadOnlyList<DiskInfo> disks)
    {
        foreach (var (identity, partitions, role) in planned)
        {
            var current = disks.FirstOrDefault(d => d.Number == identity.Number);
            if (current is null)
            {
                return $"El disco de {role} ({identity.Number}) ya no está conectado.";
            }

            if (identity.FindMismatch(current) is { } mismatch)
            {
                return $"El disco {identity.Number} ya no es el {role} que se eligió: {mismatch}.";
            }

            if (!SameLayout(partitions, current.Partitions))
            {
                return $"Las particiones del disco de {role} han cambiado desde que se revisó el clonado.";
            }
        }

        return null;
    }

    private static bool SameLayout(IReadOnlyList<PartitionInfo> planned, IReadOnlyList<PartitionInfo> current) =>
        planned.Count == current.Count
        && planned.Zip(current).All(pair =>
            pair.First.OffsetBytes == pair.Second.OffsetBytes
            && pair.First.SizeBytes == pair.Second.SizeBytes
            && string.Equals(pair.First.Volume?.Path, pair.Second.Volume?.Path, StringComparison.OrdinalIgnoreCase));
}
