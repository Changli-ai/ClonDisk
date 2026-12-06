using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Hashing;
using System.Runtime.ExceptionServices;
using Cloner.Core.Devices;
using Cloner.Core.FileCopy;
using Cloner.Core.Inventory;
using Cloner.Core.Layout;
using Cloner.Core.Logging;
using Cloner.Core.PartitionTables;
using Microsoft.Extensions.Logging;

namespace Cloner.Core.Cloning;

/// <summary>
/// Aplica el plan de copia de una partición (RF-15). El disco de destino sigue en uso: solo se
/// escribe en el hueco libre o en la partición que se sustituye (bloqueada y desmontada), y en su
/// entrada de la tabla. Orden (como RS-05): se borra el principio del sitio de la copia, se copian
/// los datos, se verifican, se escribe el principio de la copia (con su sector de arranque) y, por
/// último, la entrada de la tabla. Si se interrumpe, no queda una partición que parezca válida.
/// </summary>
internal sealed class PartitionCloneExecutor
{
    private const int ChunkBytes = CloneExecutor.ChunkBytes;
    private const int BufferCount = 4;
    private const long MiB = LayoutPlanner.MiB;
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("es-ES");

    /// <summary>Tipo de la entrada mientras se prepara una copia archivo a archivo en espacio libre.</summary>
    private static readonly ConvertedType ProvisionalType = new(PartitionTypes.BasicData, 0, "ClonDisk", 0x07);

    private readonly IDiskAccess _access;
    private readonly ILogger _log;
    private readonly TimeProvider _time;

    public PartitionCloneExecutor(IDiskAccess access, ILogger log, TimeProvider? time = null)
    {
        _access = access;
        _log = log;
        _time = time ?? TimeProvider.System;
    }

    public CloneResult Execute(PartitionClonePlan plan, IProgress<CloneProgress>? progress, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var started = _time.GetTimestamp();
        var state = new RunState();
        LogPlan(plan);

        IBlockDevice? source = null;
        IBlockDevice? target = null;
        try
        {
            Report(progress, ClonePhase.Preparing, "Comprobando los discos");
            source = _access.Open(plan.Source, writable: false);
            target = _access.Open(plan.Target, writable: true);
            CheckDevices(plan, source, target);
            CheckTargetTable(plan, target);
            cancellation.ThrowIfCancellationRequested();

            // RS-06: la partición que se sustituye no puede estar en uso.
            if (plan.Replaced is { Volume: not null } replaced)
            {
                state.TargetLock = _access.LockVolumes([Reference(replaced)], dismount: true);
            }

            state.SourceLock = LockSource(plan);
            OpenSource(plan, state, progress);
            cancellation.ThrowIfCancellationRequested();

            return plan.CopiesFiles
                ? CopyFiles(plan, target, state, started, progress, cancellation)
                : CopyBlocks(plan, source, target, state, started, progress, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Undo(plan, target, state);
            return Finish(state, started, CloneOutcome.Cancelled, Interrupted(plan, state, "Se ha cancelado la copia."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CloneLog.CloneError(_log, ex);
            Undo(plan, target, state);
            var reason = ex is IOException or UnauthorizedAccessException or CloneException ? ex.Message : $"Error inesperado: {ex.Message}";
            return Finish(state, started, CloneOutcome.Failed, Interrupted(plan, state, reason.TrimEnd('.') + "."));
        }
        finally
        {
            state.Release(completed: false);
            state.TargetLock?.Dispose();
            if (target is not null && state.TargetModified && !state.Refreshed)
            {
                RefreshLayout(target);
            }

            target?.Dispose();
            source?.Dispose();
        }
    }

    /// <summary>Copia por bloques: la copia es igual o mayor que el origen.</summary>
    private CloneResult CopyBlocks(
        PartitionClonePlan plan,
        IBlockDevice source,
        IBlockDevice target,
        RunState state,
        long started,
        IProgress<CloneProgress>? progress,
        CancellationToken cancellation)
    {
        var partition = plan.SourcePartition;
        var sourceSize = partition.SizeBytes;
        var headLength = (int)Math.Min(MiB, sourceSize);
        var ranges = Expand(plan, source, state.Volume, headLength);
        var clears = Clears(plan);
        var copyBytes = ranges.Sum(r => r.Length) + headLength;
        var meter = new ProgressMeter(clears.Sum(c => c.Length) + copyBytes + (plan.Options.Verify ? copyBytes : 0), _time);
        CloneLog.VolumesLocked(_log);

        state.Phase = ClonePhase.Copying;
        foreach (var (offset, length) in clears)
        {
            state.TargetModified = true;
            WriteZeros(target, offset, length);
            meter.Advance(length);
        }

        var written = Pipe(plan, ranges, target, state, meter, progress, cancellation);

        // El principio de la copia, con su sector de arranque, va al final: hasta aquí no es un volumen válido.
        cancellation.ThrowIfCancellationRequested();
        using (var head = new AlignedBuffer(headLength))
        {
            if (state.Volume is { } volume && volume.Length >= headLength)
            {
                volume.Device.Read(0, head.Span);
            }
            else
            {
                source.Read(partition.OffsetBytes, head.Span);
            }

            BootSector.SetHiddenSectors(head.Span[..plan.Source.SectorSize], plan.TargetOffset / plan.Source.SectorSize);
            target.Write(plan.TargetOffset, head.Span);
            written.Add(new WrittenChunk(plan.TargetOffset, headLength, XxHash3.HashToUInt64(head.Span)));
            state.BytesWritten += headLength;
            meter.Advance(headLength);
            CloneLog.PartitionHeadWritten(_log, headLength);
        }

        target.Flush();
        CloneLog.CopyFinished(_log, state.BytesWritten, state.DataHash);

        // La instantánea ya no hace falta: se libera antes de verificar.
        state.Release(completed: true);

        if (plan.Options.Verify)
        {
            state.Phase = ClonePhase.Verifying;
            var mismatches = Verify(target, written, meter, progress, cancellation);
            if (mismatches.Count > 0)
            {
                CloneLog.VerificationMismatch(_log, mismatches.Count, mismatches[0]);
                Undo(plan, target, state);
                return Finish(state, started, CloneOutcome.VerificationFailed,
                    $"La copia no coincide con lo leído del origen ({mismatches.Count.ToString("N0", Culture)} bloques distintos, el primero en el byte {mismatches[0].ToString("N0", Culture)}). "
                    + Interrupted(plan, state, string.Empty).TrimStart());
            }

            state.Verified = true;
            CloneLog.VerificationPassed(_log);
        }

        // Por último, la entrada de la tabla: la copia aparece como partición.
        state.Phase = ClonePhase.Finishing;
        progress?.Report(meter.Snapshot(ClonePhase.Finishing, "Escribiendo la tabla de particiones"));
        var sector = plan.Target.SectorSize;
        if (plan.CreatesPartition)
        {
            WriteTable(target, PartitionEntries.Add(plan.TargetTableImage, plan.TargetTable, sector, plan.TargetOffset, plan.TargetSize, plan.EntryType, Guid.NewGuid(), noDriveLetter: false), "partición nueva");
        }
        else if (plan.ChangesEntryType)
        {
            WriteTable(target, PartitionEntries.SetType(plan.TargetTableImage, plan.TargetTable, sector, plan.TargetOffset, plan.EntryType), "tipo de la partición sustituida");
        }

        state.TargetComplete = true;
        state.TargetLock?.Dispose();
        state.TargetLock = null;
        state.SourceLock?.Dispose();
        state.SourceLock = null;
        RefreshLayout(target);
        state.Refreshed = true;

        var notes = Complete(plan, meter, progress);
        var summary = (state.Verified
            ? "La partición se ha copiado y la copia coincide con lo leído del origen."
            : "La partición se ha copiado, pero no se ha verificado.") + notes;
        return Finish(state, started, CloneOutcome.Succeeded, summary);
    }

    /// <summary>
    /// Copia archivo a archivo: la copia es más pequeña que el origen. Se formatea la partición de
    /// la copia y se llenan sus archivos desde la instantánea, como una partición reducida (RF-14).
    /// </summary>
    private CloneResult CopyFiles(
        PartitionClonePlan plan,
        IBlockDevice target,
        RunState state,
        long started,
        IProgress<CloneProgress>? progress,
        CancellationToken cancellation)
    {
        var finisher = _access.Finisher;
        var sector = plan.Target.SectorSize;
        var partition = plan.SourcePartition;
        var meter = new ProgressMeter(Math.Max(1, plan.BytesToCopy), _time);
        void Say(string item) => progress?.Report(meter.Snapshot(ClonePhase.Copying, item));

        state.Phase = ClonePhase.Copying;
        string volumePath;
        TableImage? table = null;
        if (plan.Replaced is { } replaced)
        {
            // Ya se comprobó que no estaba en uso; Windows la formatea montada.
            state.TargetLock?.Dispose();
            state.TargetLock = null;
            volumePath = replaced.Volume!.Path;
        }
        else
        {
            // La partición nueva aparece primero vacía y sin letra (GPT) o con la letra quitada en
            // cuanto aparece (MBR), para que Windows no ofrezca formatearla mientras se prepara.
            state.TargetModified = true;
            WriteZeros(target, plan.TargetOffset, Math.Min(MiB, plan.TargetSize));
            table = PartitionEntries.Add(plan.TargetTableImage, plan.TargetTable, sector, plan.TargetOffset, plan.TargetSize, ProvisionalType, Guid.NewGuid(), noDriveLetter: true);
            WriteTable(target, table, "partición nueva, provisional");
            state.WrittenTable = table;
            target.RefreshLayout();
            Say("Esperando a que Windows monte la partición nueva");
            volumePath = finisher.WaitForVolumes(plan.Target.Number, [plan.TargetOffset])[plan.TargetOffset];
            finisher.RemoveDriveLetters([volumePath]);
        }

        var name = Describe(partition);
        Say($"Formateando la copia de {name}");
        state.TargetModified = true;
        finisher.FormatVolume(volumePath, CloneExecutor.IncompleteLabel);
        state.Formatted = true;
        CloneLog.VolumeFormatted(_log, name, plan.TargetSize);

        var sourceRoot = state.Snapshots is { } snapshots ? snapshots.RootFor(partition.Volume!.Path) : partition.Volume!.Path;
        var exclusions = plan.SourceIsSystemDisk ? CopyExclusions.ForVolume(partition.DriveLetter) : CopyExclusions.Default();
        long reported = 0;
        var result = finisher.CopyFiles(sourceRoot, volumePath, exclusions, update: false, (bytes, path) =>
        {
            meter.Advance(bytes - reported);
            reported = bytes;
            if (meter.ShouldReport())
            {
                progress?.Report(meter.Snapshot(ClonePhase.Copying, $"{name}: {path}"));
            }
        }, cancellation);
        state.BytesWritten += result.Bytes;
        CloneLog.FilesCopied(_log, name, result.Files, result.Directories, result.HardLinks, result.Bytes, result.Skipped, result.Errors.Count);
        foreach (var error in result.Errors)
        {
            CloneLog.FileNotCopied(_log, error);
        }

        // Sin la etiqueta la copia sigue siendo válida: un fallo aquí solo se anota.
        try
        {
            finisher.SetVolumeLabel(volumePath, partition.Volume.Label ?? string.Empty);
        }
        catch (CloneException ex)
        {
            CloneLog.LabelFailed(_log, ex.Message);
        }

        state.Release(completed: true);
        state.Phase = ClonePhase.Finishing;
        if (table is not null)
        {
            Say("Escribiendo la tabla de particiones");
            WriteTable(target, PartitionEntries.SetType(table.Head, plan.TargetTable, sector, plan.TargetOffset, plan.EntryType), "tipo definitivo de la partición nueva");
            RefreshLayout(target);
        }

        state.Refreshed = true;
        state.TargetComplete = true;
        var notes = string.Empty;
        if (plan.CreatesPartition)
        {
            notes = Letter(plan, volumePath);
        }

        var summary = "La partición se ha copiado archivo a archivo." + notes;
        if (result.Errors.Count > 0)
        {
            summary += $" {result.Errors.Count.ToString("N0", Culture)} archivos o carpetas no se pudieron copiar; están en el registro.";
        }

        return Finish(state, started, CloneOutcome.Succeeded, summary);
    }

    /// <summary>Con la copia ya en la tabla: ampliarla y darle letra. Devuelve lo que se añade al resumen.</summary>
    private string Complete(PartitionClonePlan plan, ProgressMeter meter, IProgress<CloneProgress>? progress)
    {
        var growsOrNamed = plan.Extends || (plan.CreatesPartition && plan.SourcePartition is { Kind: PartitionKind.BasicData, Volume: not null });
        if (!growsOrNamed)
        {
            return plan.CreatesPartition ? " Se ha creado su partición en el disco de destino." : string.Empty;
        }

        progress?.Report(meter.Snapshot(ClonePhase.Finishing, "Esperando a que Windows monte la copia"));
        var volumePath = _access.Finisher.WaitForVolumes(plan.Target.Number, [plan.TargetOffset])[plan.TargetOffset];
        var notes = string.Empty;
        if (plan.Extends)
        {
            progress?.Report(meter.Snapshot(ClonePhase.Finishing, "Ampliando la copia"));
            _access.Finisher.ExtendVolume(volumePath, plan.TargetSize, plan.Target.SectorSize);
            var extended = Describe(plan.SourcePartition);
            CloneLog.VolumeExtended(_log, extended, plan.TargetSize);
            notes += $" Su sistema de archivos se ha ampliado a {ByteSize.Format(plan.TargetSize, Culture)}.";
        }

        if (plan.CreatesPartition)
        {
            notes += Letter(plan, volumePath);
        }

        return notes;
    }

    /// <summary>Da letra a una partición nueva de datos (Windows no siempre se la da). No falla si no puede.</summary>
    private string Letter(PartitionClonePlan plan, string volumePath)
    {
        if (plan.SourcePartition.Kind != PartitionKind.BasicData)
        {
            return " Se ha creado su partición en el disco de destino.";
        }

        try
        {
            var letter = _access.Finisher.EnsureDriveLetter(volumePath);
            CloneLog.DriveLetterAssigned(_log, letter);
            return $" La copia está en la unidad {letter}:.";
        }
        catch (CloneException ex)
        {
            CloneLog.DriveLetterFailed(_log, ex.Message);
            return " No se le pudo dar una letra de unidad: asígnasela en Administración de discos si la necesitas.";
        }
    }

    /// <summary>
    /// Deshace lo que dejaría una copia a medias con aspecto válido: el principio de la copia vuelve a
    /// quedar a ceros y, si se había creado la entrada provisional antes de formatear, se quita. Una
    /// copia archivo a archivo ya formateada se deja con la etiqueta «ClonDisk incompleto».
    /// </summary>
    private void Undo(PartitionClonePlan plan, IBlockDevice? target, RunState state)
    {
        if (target is null || !state.TargetModified || state.TargetComplete || state.Formatted)
        {
            return;
        }

        try
        {
            if (state.WrittenTable is { } written && plan.CreatesPartition)
            {
                // Sin la entrada vuelve a ser la tabla original, también la GPT de respaldo.
                WriteTable(target, PartitionEntries.Remove(written.Head, plan.TargetTable, plan.Target.SectorSize, plan.TargetOffset), "se quita la partición nueva");
                state.WrittenTable = null;
            }

            WriteZeros(target, plan.TargetOffset, Math.Min(MiB, plan.TargetSize));
            target.Flush();
            CloneLog.PartitionUndone(_log, "el principio de la copia vuelve a estar a ceros");
        }
        catch (Exception ex) when (ex is IOException or CloneException or UnauthorizedAccessException)
        {
            CloneLog.InvalidateFailed(_log, ex);
        }
    }

    /// <summary>Qué ha quedado en el destino tras una copia interrumpida.</summary>
    private static string Interrupted(PartitionClonePlan plan, RunState state, string reason)
    {
        string what;
        if (!state.TargetModified)
        {
            what = "No se ha escrito nada en el destino.";
        }
        else if (state.TargetComplete)
        {
            what = "La copia de los datos terminó, pero no se pudo rematar.";
        }
        else if (state.Formatted)
        {
            what = plan.CreatesPartition
                ? $"La partición nueva ha quedado a medias, con la etiqueta «{CloneExecutor.IncompleteLabel}»: bórrala o repite la copia."
                : $"La partición {plan.Replaced!.Number} del destino ha quedado a medias, con la etiqueta «{CloneExecutor.IncompleteLabel}»; su contenido anterior se ha perdido.";
        }
        else
        {
            what = plan.CreatesPartition
                ? "No se ha creado la partición nueva: el espacio del destino sigue libre."
                : $"La partición {plan.Replaced!.Number} del destino ha quedado vacía, sin formato; su contenido anterior se ha perdido.";
        }

        return string.IsNullOrEmpty(reason) ? what : $"{reason} {what}";
    }

    /// <summary>Bloquea el volumen de origen si se lee del disco (con instantánea no hace falta).</summary>
    private IDisposable? LockSource(PartitionClonePlan plan)
    {
        var partition = plan.SourcePartition;
        if (plan.SourceIsReadOnly || plan.FromSnapshot || partition.Volume is null)
        {
            return null;
        }

        try
        {
            return _access.LockVolumes([Reference(partition)], dismount: false);
        }
        catch (CloneException ex) when (partition.Kind == PartitionKind.EfiSystem)
        {
            // Windows tiene abierta la partición EFI, pero no la cambia en uso normal.
            CloneLog.LockSkipped(_log, Describe(partition), ex.Message);
            return null;
        }
    }

    /// <summary>Crea la instantánea del volumen de origen o lo abre para leer su mapa de bits.</summary>
    private void OpenSource(PartitionClonePlan plan, RunState state, IProgress<CloneProgress>? progress)
    {
        var partition = plan.SourcePartition;
        var sector = plan.Source.SectorSize;
        if (plan.FromSnapshot)
        {
            var name = Describe(partition);
            Report(progress, ClonePhase.Preparing, $"Creando una instantánea de {name}");
            state.Snapshots = _access.CreateSnapshots([partition.Volume!.Path], sector);
            CloneLog.SnapshotsCreated(_log, name);
            if (!plan.CopiesFiles)
            {
                state.Volume = state.Snapshots.Open(partition.Volume.Path);
            }
        }
        else if (plan.UsedBlocksOnly)
        {
            state.Volume = _access.OpenVolume(partition.Volume!.Path, sector);
        }
    }

    /// <summary>
    /// Tramos que se copian, en posiciones de la copia: del volumen (instantánea), o del disco para
    /// lo que el volumen no deja leer. El primer MiB se copia aparte, al final.
    /// </summary>
    private static List<CopyRange> Expand(PartitionClonePlan plan, IBlockDevice disk, IVolumeSource? volume, int headLength)
    {
        var partition = plan.SourcePartition;
        var size = partition.SizeBytes;
        var deviceEnd = volume is null ? 0 : Math.Min(volume.Length, size);
        var used = plan.UsedBlocksOnly ? volume?.ReadUsedRanges() : null;
        IEnumerable<ByteRange> wanted = used is null
            ? [new ByteRange(0, size)]
            : [.. used, new ByteRange(deviceEnd, size - deviceEnd)];

        var ranges = new List<CopyRange>();
        foreach (var range in wanted)
        {
            var start = Math.Max(range.Offset, headLength);
            var end = Math.Min(range.Offset + range.Length, size);
            if (end <= start)
            {
                continue;
            }

            var inVolumeEnd = volume is null ? start : Math.Min(end, deviceEnd);
            if (inVolumeEnd > start)
            {
                ranges.Add(new CopyRange(volume!.Device, start, start, inVolumeEnd - start));
            }

            var rawStart = Math.Max(start, inVolumeEnd);
            if (end > rawStart)
            {
                ranges.Add(new CopyRange(disk, partition.OffsetBytes + rawStart, rawStart, end - rawStart));
            }
        }

        return ranges;
    }

    /// <summary>
    /// Lo que se borra antes de copiar: el principio del sitio de la copia y, si la copia es mayor que
    /// el origen, el final de ese sitio (donde un NTFS anterior guardaba la copia de su sector de arranque).
    /// </summary>
    private static List<(long Offset, long Length)> Clears(PartitionClonePlan plan)
    {
        var clears = new List<(long Offset, long Length)> { (plan.TargetOffset, Math.Min(MiB, plan.TargetSize)) };
        var sourceSize = plan.SourcePartition.SizeBytes;
        if (plan.TargetSize > sourceSize)
        {
            var start = plan.TargetOffset + Math.Max(Math.Max(sourceSize, plan.TargetSize - MiB), MiB);
            if (start < plan.TargetEnd)
            {
                clears.Add((start, plan.TargetEnd - start));
            }
        }

        return clears;
    }

    /// <summary>Lee los tramos en un hilo y los escribe en otro, con la huella de cada bloque escrito.</summary>
    private static List<WrittenChunk> Pipe(
        PartitionClonePlan plan,
        List<CopyRange> ranges,
        IBlockDevice target,
        RunState state,
        ProgressMeter meter,
        IProgress<CloneProgress>? progress,
        CancellationToken cancellation)
    {
        var written = new List<WrittenChunk>();
        var overall = new XxHash128();
        var item = $"Copiando {Describe(plan.SourcePartition)}";
        var sector = plan.Source.SectorSize;
        var backupBoot = plan.SourcePartition.SizeBytes - sector;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var token = linked.Token;
        var buffers = Enumerable.Range(0, BufferCount).Select(_ => new AlignedBuffer(ChunkBytes)).ToList();
        try
        {
            using var free = new BlockingCollection<AlignedBuffer>(new ConcurrentQueue<AlignedBuffer>(buffers));
            using var full = new BlockingCollection<(AlignedBuffer Buffer, int Length, long Offset)>(BufferCount);
            Exception? readError = null;
            var reader = Task.Factory.StartNew(
                () =>
                {
                    try
                    {
                        foreach (var range in ranges)
                        {
                            for (var relative = range.Relative; relative < range.Relative + range.Length; relative += ChunkBytes)
                            {
                                token.ThrowIfCancellationRequested();
                                var length = (int)Math.Min(ChunkBytes, range.Relative + range.Length - relative);
                                var buffer = free.Take(token);
                                var data = buffer.Span[..length];
                                range.Source.Read(range.SourceOffset + (relative - range.Relative), data);

                                // La copia del sector de arranque (al final de un NTFS) también dice dónde empieza la partición.
                                if (backupBoot >= relative && backupBoot + sector <= relative + length)
                                {
                                    BootSector.SetHiddenSectors(data.Slice((int)(backupBoot - relative), sector), plan.TargetOffset / sector);
                                }

                                var offset = plan.TargetOffset + relative;
                                written.Add(new WrittenChunk(offset, length, XxHash3.HashToUInt64(data)));
                                overall.Append(data);
                                full.Add((buffer, length, offset), token);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        readError = ex;
                        linked.Cancel();
                    }
                    finally
                    {
                        full.CompleteAdding();
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            Exception? writeError = null;
            try
            {
                foreach (var (buffer, length, offset) in full.GetConsumingEnumerable(token))
                {
                    state.TargetModified = true;
                    target.Write(offset, buffer.Span[..length]);
                    state.BytesWritten += length;
                    free.Add(buffer, token);
                    meter.Advance(length);
                    if (meter.ShouldReport())
                    {
                        progress?.Report(meter.Snapshot(ClonePhase.Copying, item));
                    }
                }
            }
            catch (Exception ex)
            {
                writeError = ex;
                linked.Cancel();
            }

            reader.Wait(CancellationToken.None);
            var error = new[] { readError, writeError }.FirstOrDefault(e => e is not null and not OperationCanceledException)
                ?? readError ?? writeError;
            if (error is not null)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }

            cancellation.ThrowIfCancellationRequested();
            state.DataHash = Convert.ToHexStringLower(overall.GetCurrentHash());
            return written;
        }
        finally
        {
            foreach (var buffer in buffers)
            {
                buffer.Dispose();
            }
        }
    }

    /// <summary>Relee lo escrito y devuelve dónde empiezan los bloques que no coinciden.</summary>
    private static List<long> Verify(IBlockDevice target, List<WrittenChunk> written, ProgressMeter meter, IProgress<CloneProgress>? progress, CancellationToken cancellation)
    {
        var mismatches = new List<long>();
        using var buffer = new AlignedBuffer(ChunkBytes);
        foreach (var chunk in written)
        {
            cancellation.ThrowIfCancellationRequested();
            var data = buffer.Span[..chunk.Length];
            target.Read(chunk.Offset, data);
            if (XxHash3.HashToUInt64(data) != chunk.Hash)
            {
                mismatches.Add(chunk.Offset);
            }

            meter.Advance(chunk.Length);
            if (meter.ShouldReport())
            {
                progress?.Report(meter.Snapshot(ClonePhase.Verifying, "Comparando con lo copiado"));
            }
        }

        return mismatches;
    }

    private static void CheckDevices(PartitionClonePlan plan, IBlockDevice source, IBlockDevice target)
    {
        if (source.Length != plan.Source.SizeBytes || target.Length != plan.Target.SizeBytes)
        {
            throw new CloneException("La capacidad de los discos no coincide con la del plan.");
        }

        if (source.SectorSize != target.SectorSize || source.SectorSize != plan.Source.SectorSize)
        {
            throw new CloneException("El tamaño de sector de los discos no coincide con el del plan.");
        }

        if (source.CanWrite || !target.CanWrite)
        {
            throw new InvalidOperationException("El origen debe abrirse en solo lectura y el destino en escritura.");
        }

        if (plan.TargetEnd > target.Length || plan.SourcePartition.OffsetBytes + plan.SourcePartition.SizeBytes > source.Length)
        {
            throw new CloneException("La partición queda fuera del disco.");
        }
    }

    /// <summary>Último control (RS-04): la tabla del destino es exactamente la que se vio al planificar.</summary>
    private static void CheckTargetTable(PartitionClonePlan plan, IBlockDevice target)
    {
        var current = ReadBytes(target, 0, plan.TargetTableImage.Length);
        if (!current.AsSpan().SequenceEqual(plan.TargetTableImage))
        {
            throw new CloneException($"La tabla de particiones del disco {plan.Target.Number} ha cambiado desde que se revisó la copia. Vuelve a revisarla.");
        }
    }

    /// <summary>Escribe una tabla modificada: primero la GPT de respaldo, después el principio del disco.</summary>
    private void WriteTable(IBlockDevice target, TableImage image, string action)
    {
        if (image.Backup is { } backup)
        {
            if (image.BackupOffset < image.Head.Length || image.BackupOffset + backup.Length > target.Length)
            {
                throw new CloneException("La GPT de respaldo del destino no está donde indica su cabecera.");
            }

            WriteChecked(target, image.BackupOffset, backup);
        }

        WriteChecked(target, 0, image.Head);
        target.Flush();
        CloneLog.PartitionEntryWritten(_log, action, 0, image.Head.Length);
    }

    private static void WriteChecked(IBlockDevice target, long offset, byte[] data)
    {
        using var buffer = new AlignedBuffer(data.Length);
        data.CopyTo(buffer.Span);
        target.Write(offset, buffer.Span);
        buffer.Span.Clear();
        target.Read(offset, buffer.Span);
        if (!buffer.Span.SequenceEqual(data))
        {
            throw new CloneException($"La tabla de particiones escrita en el byte {offset} no coincide al releerla.");
        }
    }

    private static void WriteZeros(IBlockDevice target, long offset, long length)
    {
        using var zeros = new AlignedBuffer((int)Math.Min(ChunkBytes, length));
        for (var position = offset; position < offset + length; position += zeros.Span.Length)
        {
            target.Write(position, zeros.Span[..(int)Math.Min(zeros.Span.Length, offset + length - position)]);
        }
    }

    private void RefreshLayout(IBlockDevice target)
    {
        try
        {
            target.Flush();
            target.RefreshLayout();
        }
        catch (IOException ex)
        {
            CloneLog.RefreshFailed(_log, ex);
        }
    }

    private CloneResult Finish(RunState state, long started, CloneOutcome outcome, string message)
    {
        var result = new CloneResult
        {
            Outcome = outcome,
            Message = message,
            TargetModified = state.TargetModified,
            TargetComplete = state.TargetComplete,
            Verified = state.Verified,
            BytesWritten = state.BytesWritten,
            Elapsed = _time.GetElapsedTime(started),
            DataHash = state.DataHash,
        };

        CloneLog.Finished(_log, outcome == CloneOutcome.Succeeded ? LogLevel.Information : LogLevel.Warning, outcome, message, result.Elapsed);
        return result;
    }

    private void LogPlan(PartitionClonePlan plan)
    {
        var where = plan.Replaced is { } replaced
            ? $"en lugar de la partición {replaced.Number} del disco {plan.Target.Number}"
            : $"partición nueva en el disco {plan.Target.Number}";
        var mode = plan.CopiesFiles ? "archivo a archivo" : CloneText.Mode(plan.Mode);
        var verify = plan.Options.Verify ? "sí" : "no";
        var from = $"partición {plan.SourcePartition.Number} ({Describe(plan.SourcePartition)}) del disco {plan.Source.Number}";
        var to = $"{where}, bytes {plan.TargetOffset.ToString("N0", Culture)}–{plan.TargetEnd.ToString("N0", Culture)}";
        CloneLog.PartitionPlanStarted(_log, mode, verify, from, to);
        var sourceDisk = plan.Source.Describe(Culture);
        var targetDisk = plan.Target.Describe(Culture);
        CloneLog.PlanDisk(_log, "Origen", sourceDisk, plan.Source.SerialNumber, plan.Source.Identifier, plan.Source.Location);
        CloneLog.PlanDisk(_log, "Destino", targetDisk, plan.Target.SerialNumber, plan.Target.Identifier, plan.Target.Location);
        if (plan.Replaced is { } erased)
        {
            var lost = $"Partición {erased.Number} ({Describe(erased)})";
            CloneLog.TargetPartitionErased(_log, lost);
        }

        foreach (var warning in plan.Warnings)
        {
            CloneLog.PlanWarning(_log, warning);
        }
    }

    private static void Report(IProgress<CloneProgress>? progress, ClonePhase phase, string item) =>
        progress?.Report(new CloneProgress { Phase = phase, CurrentItem = item });

    private static VolumeRef Reference(PartitionInfo partition) =>
        new(partition.Volume!.Path, partition.DriveLetter is { } letter ? $"{letter}:" : partition.Volume.Label ?? $"de la partición {partition.Number}");

    private static string Describe(PartitionInfo partition) => partition.DriveLetter is { } letter
        ? partition.Volume?.Label is { Length: > 0 } label ? $"{letter}: {label}" : $"{letter}:"
        : partition.Volume?.Label is { Length: > 0 } name ? name : $"la partición {partition.Number}";

    private static byte[] ReadBytes(IBlockDevice device, long offset, int length)
    {
        using var buffer = new AlignedBuffer(length);
        device.Read(offset, buffer.Span);
        return buffer.Span.ToArray();
    }

    /// <summary>Un tramo: se lee de <paramref name="Source"/> y va a la posición <paramref name="Relative"/> de la copia.</summary>
    private sealed record CopyRange(IBlockDevice Source, long SourceOffset, long Relative, long Length);

    private readonly record struct WrittenChunk(long Offset, int Length, ulong Hash);

    private sealed class RunState
    {
        public ClonePhase Phase { get; set; } = ClonePhase.Preparing;
        public bool TargetModified { get; set; }
        public bool TargetComplete { get; set; }
        public bool Verified { get; set; }
        public bool Refreshed { get; set; }

        /// <summary>Tabla con la entrada provisional de la partición nueva (copia archivo a archivo), si se escribió.</summary>
        public TableImage? WrittenTable { get; set; }

        /// <summary>La copia por archivos ya formateó su partición.</summary>
        public bool Formatted { get; set; }

        public long BytesWritten { get; set; }
        public string? DataHash { get; set; }
        public IDisposable? TargetLock { get; set; }
        public IDisposable? SourceLock { get; set; }
        public ISnapshotSet? Snapshots { get; set; }
        public IVolumeSource? Volume { get; set; }

        /// <summary>Cierra el volumen y libera la instantánea y el bloqueo del origen.</summary>
        public void Release(bool completed)
        {
            Volume?.Dispose();
            Volume = null;
            if (Snapshots is not null)
            {
                if (completed)
                {
                    Snapshots.Complete();
                }

                Snapshots.Dispose();
                Snapshots = null;
            }

            SourceLock?.Dispose();
            SourceLock = null;
        }
    }
}
