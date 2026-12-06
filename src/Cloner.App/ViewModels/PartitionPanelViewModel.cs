using System.Globalization;
using Cloner.Core;
using Cloner.Core.Cloning;
using Cloner.Core.Inventory;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cloner.App.ViewModels;

/// <summary>
/// Un sitio que se puede elegir en la pantalla «Partición»: una partición de origen, o, en el destino,
/// un espacio libre (partición nueva) o una partición de datos que se sustituye.
/// </summary>
/// <param name="Partition">Número de la partición (de origen o la que se sustituye); nulo para un espacio libre.</param>
/// <param name="FreeOffset">Principio del espacio libre, en bytes; nulo si es una partición.</param>
/// <param name="Glyph">Icono (Segoe MDL2 Assets).</param>
public sealed record PlaceChoice(int Disk, int? Partition, long? FreeOffset, string Title, string Details, string Glyph)
{
    /// <summary>Por qué no se puede elegir; nulo si se puede.</summary>
    public string? DisabledReason { get; init; }

    public bool IsSelectable => DisabledReason is null;

    /// <summary>Es un espacio libre del destino: la copia será una partición nueva.</summary>
    public bool IsFreeSpace => FreeOffset is not null;

    /// <summary>Línea al pie de la tarjeta elegida.</summary>
    public string Footer { get; init; } = string.Empty;

    /// <summary>Es el destino (verde); si no, el origen (azul).</summary>
    public bool IsTarget { get; init; }

    public string Role => IsTarget ? "DESTINO" : "ORIGEN";

    /// <summary>Disco al que pertenece, para la tarjeta elegida.</summary>
    public string DiskTitle { get; init; } = string.Empty;

    public bool Matches(PlaceChoice? other) =>
        other is not null && other.Disk == Disk && other.Partition == Partition && other.FreeOffset == FreeOffset;
}

/// <summary>Un disco y sus sitios en las listas de la pantalla «Partición».</summary>
public sealed record DiskPlaces(string Header, string Details, IReadOnlyList<PlaceChoice> Places)
{
    /// <summary>Texto del candado si este equipo necesita el disco.</summary>
    public string? LockLabel { get; init; }

    public bool IsLocked => LockLabel is not null;

    /// <summary>Por qué no se puede usar el disco (solo como destino); nulo si se puede.</summary>
    public string? DisabledReason { get; init; }

    public bool HasDisabledReason => DisabledReason is not null;
}

/// <summary>
/// Pantalla «Partición» (RF-15): la partición que se copia y dónde va, en otro disco. «Siguiente» abre
/// el asistente con las opciones, la revisión y la copia.
/// </summary>
public sealed partial class PartitionPanelViewModel : ObservableObject
{
    private const string PartitionGlyph = "";
    private const string FreeGlyph = "";
    private const string ReplaceGlyph = "";
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("es-ES");

    private readonly Func<IReadOnlyList<DiskInfo>> _disks;
    private readonly Func<int?> _hostDisk;
    private readonly Action<PartitionCloneRequest, PlaceChoice, PlaceChoice> _start;

    public PartitionPanelViewModel(
        Func<IReadOnlyList<DiskInfo>> disks,
        Func<int?> hostDisk,
        Action<PartitionCloneRequest, PlaceChoice, PlaceChoice> start)
    {
        ArgumentNullException.ThrowIfNull(disks);
        ArgumentNullException.ThrowIfNull(hostDisk);
        ArgumentNullException.ThrowIfNull(start);
        _disks = disks;
        _hostDisk = hostDisk;
        _start = start;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSource))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial PlaceChoice? Source { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTarget))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial PlaceChoice? Target { get; set; }

    public bool HasSource => Source is not null;
    public bool HasTarget => Target is not null;

    /// <summary>Particiones de cada disco que se pueden copiar.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<DiskPlaces> SourceGroups { get; set; } = [];

    /// <summary>Espacios libres y particiones de datos de los demás discos.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<DiskPlaces> TargetGroups { get; set; } = [];

    /// <summary>Hay que elegir antes el origen para ver los destinos.</summary>
    public bool NeedsSource => Source is null;

    partial void OnSourceChanged(PlaceChoice? value)
    {
        if (value is not null && Target is not null && Target.Disk == value.Disk)
        {
            Target = null;
        }

        OnPropertyChanged(nameof(NeedsSource));
        TargetGroups = BuildTargets();
    }

    [RelayCommand]
    private void ChooseSource(PlaceChoice? choice)
    {
        if (choice is { IsSelectable: true })
        {
            Source = choice;
        }
    }

    [RelayCommand]
    private void ChooseTarget(PlaceChoice? choice)
    {
        if (choice is { IsSelectable: true })
        {
            Target = choice;
        }
    }

    [RelayCommand]
    private void ClearSource()
    {
        Source = null;
        Target = null;
    }

    [RelayCommand]
    private void ClearTarget() => Target = null;

    private bool CanNext => Source is not null && Target is not null;

    [RelayCommand(CanExecute = nameof(CanNext))]
    private void Next()
    {
        var source = Source!;
        var target = Target!;
        _start(Request(source, target), source, target);
    }

    /// <summary>Petición al motor a partir de lo elegido.</summary>
    public static PartitionCloneRequest Request(PlaceChoice source, PlaceChoice target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        return new PartitionCloneRequest
        {
            SourceDisk = source.Disk,
            SourcePartition = source.Partition ?? throw new ArgumentException("El origen tiene que ser una partición.", nameof(source)),
            TargetDisk = target.Disk,
            TargetPartition = target.Partition,
            FreeOffset = target.FreeOffset,
        };
    }

    /// <summary>Vuelve a construir las listas con los discos actuales y conserva lo elegido si sigue ahí.</summary>
    public void Refresh()
    {
        SourceGroups = BuildSources();
        Source = SourceGroups.SelectMany(g => g.Places).FirstOrDefault(p => p.IsSelectable && p.Matches(Source));
        TargetGroups = BuildTargets();
        Target = TargetGroups.SelectMany(g => g.Places).FirstOrDefault(p => p.IsSelectable && p.Matches(Target));
    }

    private List<DiskPlaces> BuildSources()
    {
        var host = _hostDisk();
        var groups = new List<DiskPlaces>();
        foreach (var disk in _disks())
        {
            var places = disk.Partitions
                .Where(p => p.Kind != PartitionKind.Extended)
                .OrderBy(p => p.OffsetBytes)
                .Select(p => new PlaceChoice(disk.Number, p.Number, null, PartitionTitle(p), PartitionDetails(p), PartitionGlyph)
                {
                    DisabledReason = p.Kind switch
                    {
                        PartitionKind.MicrosoftReserved => "Reservada de Microsoft: no guarda datos",
                        PartitionKind.Dynamic => "Los discos dinámicos no se admiten",
                        _ => null,
                    },
                    Footer = "Solo se lee: no se modifica.",
                    DiskTitle = DiskTitle(disk),
                })
                .ToList();
            if (places.Count == 0)
            {
                continue;
            }

            groups.Add(new DiskPlaces(DiskTitle(disk), DiskDetails(disk), places) { LockLabel = DiskProtection.LockLabel(disk, host) });
        }

        return groups;
    }

    private List<DiskPlaces> BuildTargets()
    {
        if (Source is not { } source)
        {
            return [];
        }

        var host = _hostDisk();
        var groups = new List<DiskPlaces>();
        foreach (var disk in _disks().Where(d => d.Number != source.Disk))
        {
            var locked = DiskProtection.WhyLocked(disk, host);
            var noNew = FreeSpace.WhyNoNewPartition(disk);
            var places = new List<PlaceChoice>();
            foreach (var region in FreeSpace.Find(disk))
            {
                places.Add(new PlaceChoice(
                    disk.Number,
                    null,
                    region.Offset,
                    $"Espacio libre · {ByteSize.Format(region.SizeBytes, Culture)}",
                    $"Partición nueva a partir de {ByteSize.Format(region.Offset, Culture)}; no se borra nada",
                    FreeGlyph)
                {
                    DisabledReason = locked ?? noNew,
                    IsTarget = true,
                    Footer = "Se creará una partición nueva; las demás no se tocan.",
                    DiskTitle = DiskTitle(disk),
                });
            }

            foreach (var partition in disk.Partitions.Where(p => p.Kind == PartitionKind.BasicData).OrderBy(p => p.OffsetBytes))
            {
                places.Add(new PlaceChoice(
                    disk.Number,
                    partition.Number,
                    null,
                    $"Sustituir {PartitionTitle(partition)}",
                    PartitionDetails(partition) + " · se borra su contenido",
                    ReplaceGlyph)
                {
                    DisabledReason = locked,
                    IsTarget = true,
                    Footer = "Se borrará todo su contenido.",
                    DiskTitle = DiskTitle(disk),
                });
            }

            groups.Add(new DiskPlaces(DiskTitle(disk), DiskDetails(disk), places)
            {
                LockLabel = DiskProtection.LockLabel(disk, host),
                DisabledReason = locked
                    ?? (places.Count == 0
                        ? noNew ?? "No tiene espacio libre ni particiones de datos. Puedes dejarlo vacío con «Limpiar y formatear» en «Discos del equipo»."
                        : null),
            });
        }

        return groups;
    }

    private static string DiskTitle(DiskInfo disk) => $"Disco {disk.Number} · {disk.Model} · {ByteSize.Format(disk.SizeBytes, Culture)}";

    private static string DiskDetails(DiskInfo disk) =>
        $"{InventoryText.Media(disk.Media)} {InventoryText.Bus(disk.Bus)} · {InventoryText.Style(disk.PartitionStyle)}";

    private static string PartitionTitle(PartitionInfo partition) =>
        $"Partición {partition.Number} · {PartitionCloneText.Name(partition)}";

    private static string PartitionDetails(PartitionInfo partition)
    {
        var parts = new List<string> { ByteSize.Format(partition.SizeBytes, Culture) };
        if (partition.Volume is { } volume)
        {
            if (!string.IsNullOrEmpty(volume.FileSystem))
            {
                parts.Add(volume.FileSystem);
            }

            if (volume.SizeBytes > 0)
            {
                parts.Add($"{ByteSize.Format(volume.UsedBytes, Culture)} en uso");
            }
        }

        if (partition.ContainsWindows)
        {
            parts.Add("Windows");
        }
        else if (partition.Kind != PartitionKind.BasicData && (partition.DriveLetter is not null || !string.IsNullOrEmpty(partition.Volume?.Label)))
        {
            // Sin letra ni etiqueta, el nombre ya es el tipo.
            parts.Add(InventoryText.Kind(partition.Kind));
        }

        return string.Join(" · ", parts);
    }
}
