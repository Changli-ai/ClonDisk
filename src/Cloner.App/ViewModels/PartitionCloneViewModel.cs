using System.Collections.ObjectModel;
using Cloner.Core.Cloning;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cloner.App.ViewModels;

/// <summary>Asistente para copiar una partición (RF-15): opciones, revisión, copia y resultado.</summary>
public sealed partial class PartitionCloneViewModel : WizardViewModel
{
    private readonly IPartitionCloneService _service;
    private readonly PartitionCloneRequest _request;

    public PartitionCloneViewModel(IPartitionCloneService service, PartitionCloneRequest request, PlaceChoice source, PlaceChoice target, ICloneDialogs dialogs)
        : base(dialogs)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        _service = service;
        _request = request;
        SourceChoice = source;
        TargetChoice = target;
        Verify = true;
        UseSmartCopy = true;
        Stage = CloneStage.Select;
    }

    /// <summary>La partición elegida, para la cabecera de las opciones.</summary>
    public PlaceChoice SourceChoice { get; }

    /// <summary>Dónde va la copia.</summary>
    public PlaceChoice TargetChoice { get; }

    /// <summary>La copia va a un espacio libre: se puede ocupar entero.</summary>
    public bool ToFreeSpace => TargetChoice.IsFreeSpace;

    [ObservableProperty]
    public partial bool Verify { get; set; }

    /// <summary>Copia inteligente (RF-12); si es falso, sector a sector.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseSectorCopy))]
    public partial bool UseSmartCopy { get; set; }

    public bool UseSectorCopy
    {
        get => !UseSmartCopy;
        set => UseSmartCopy = !value;
    }

    /// <summary>En un espacio libre, la copia ocupa todo el espacio y no solo el tamaño del origen.</summary>
    [ObservableProperty]
    public partial bool FillFreeSpace { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReviewCommand))]
    public partial bool IsPlanning { get; set; }

    /// <summary>Motivos por los que no se puede copiar con estas opciones.</summary>
    public ObservableCollection<string> Problems { get; } = [];

    // --- Revisión (RS-03) ---

    public PartitionClonePlan? Plan { get; private set; }
    public string SourceSummary { get; private set; } = string.Empty;
    public string TargetSummary { get; private set; } = string.Empty;
    public string EraseText { get; private set; } = string.Empty;

    /// <summary>Se sustituye una partición: el aviso de lo que se borra va en rojo.</summary>
    public bool Erases => Plan?.Replaced is not null;

    public string MethodText { get; private set; } = string.Empty;
    public IReadOnlyList<string> Warnings { get; private set; } = [];
    public bool HasWarnings => Warnings.Count > 0;
    public string ConfirmText { get; private set; } = string.Empty;
    public string StartText => Erases ? "Borrar la partición y copiar" : "Crear la partición y copiar";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    public partial bool Confirmed { get; set; }

    private bool CanReview => !IsPlanning;

    [RelayCommand(CanExecute = nameof(CanReview))]
    private async Task ReviewAsync()
    {
        Problems.Clear();
        IsPlanning = true;
        try
        {
            var options = new PartitionCloneOptions
            {
                Verify = Verify,
                Mode = UseSmartCopy ? CloneMode.UsedBlocks : CloneMode.SectorBySector,
                FillFreeSpace = ToFreeSpace && FillFreeSpace,
            };
            var request = _request;
            var result = await Task.Run(() => _service.CreatePartitionPlan(request, options));
            if (result.Plan is not { } plan)
            {
                foreach (var problem in result.Problems)
                {
                    Problems.Add(problem);
                }

                return;
            }

            ShowPlan(plan);
            Stage = CloneStage.Review;
        }
        finally
        {
            IsPlanning = false;
        }
    }

    [RelayCommand]
    private void Back()
    {
        Confirmed = false;
        Stage = CloneStage.Select;
    }

    private bool CanStart => Confirmed && Plan is not null;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartAsync()
    {
        var plan = Plan!;
        return RunAsync(
            $"Copiando la partición {plan.SourcePartition.Number} del disco {plan.Source.Number} al disco {plan.Target.Number}",
            (progress, cancellation) => _service.RunAsync(plan, progress, cancellation));
    }

    protected override string CancelTitle => "Cancelar la copia";

    protected override string CancelConsequence => Plan?.Replaced is null
        ? "Si cancelas, no se creará la partición nueva: el espacio libre del destino volverá a quedar libre."
        : "Si cancelas, la partición de destino quedará vacía o a medias: lo que tenía ya se ha borrado.";

    protected override string SuccessTitle(CloneResult result) =>
        result.Verified ? "Partición copiada y verificada" : "Partición copiada";

    private void ShowPlan(PartitionClonePlan plan)
    {
        Plan = plan;
        SourceSummary = PartitionCloneText.Source(plan);
        TargetSummary = PartitionCloneText.Destination(plan);
        EraseText = PartitionCloneText.Erased(plan);
        MethodText = $"{PartitionCloneText.Method(plan)}. "
            + (plan.Options.Verify && !plan.CopiesFiles ? "Al terminar se comprobará que la copia coincide." : "No se verificará al terminar.");
        Warnings = plan.Warnings;
        ConfirmText = plan.Replaced is { } replaced
            ? $"Entiendo que se borrará todo el contenido de la partición {replaced.Number} del disco {plan.Target.Number}."
            : $"Entiendo que se creará una partición nueva en el disco {plan.Target.Number}.";
        Confirmed = false;

        foreach (var name in new[]
        {
            nameof(Plan), nameof(SourceSummary), nameof(TargetSummary), nameof(EraseText), nameof(Erases),
            nameof(MethodText), nameof(Warnings), nameof(HasWarnings), nameof(ConfirmText), nameof(StartText),
        })
        {
            OnPropertyChanged(name);
        }

        StartCommand.NotifyCanExecuteChanged();
    }
}
