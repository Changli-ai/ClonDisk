using System.Globalization;
using System.IO;
using Cloner.Core;
using Cloner.Core.Cloning;
using Cloner.Core.Inventory;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cloner.App.ViewModels;

/// <summary>
/// Lo común a los asistentes que se muestran dentro de la ventana principal (clonar un disco, copiar
/// una partición): fases, progreso, cancelación, resultado y registro.
/// </summary>
public abstract partial class WizardViewModel : ObservableObject
{
    protected static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("es-ES");

    private CancellationTokenSource? _cancellation;

    protected WizardViewModel(ICloneDialogs dialogs)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        Dialogs = dialogs;
    }

    protected ICloneDialogs Dialogs { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelecting), nameof(IsReviewing), nameof(IsRunning), nameof(IsFinished), nameof(StepNumber))]
    public partial CloneStage Stage { get; set; }

    /// <summary>Paso del indicador: el 1 (qué copiar y dónde) se eligió antes de abrir el asistente.</summary>
    public int StepNumber => Stage switch
    {
        CloneStage.Select => 2,
        CloneStage.Review => 3,
        _ => 4,
    };

    public bool IsSelecting => Stage == CloneStage.Select;
    public bool IsReviewing => Stage == CloneStage.Review;
    public bool IsRunning => Stage == CloneStage.Running;
    public bool IsFinished => Stage == CloneStage.Finished;

    // --- Progreso (RF-30) ---

    public string RunTitle { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string PhaseText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double Percent { get; set; }

    [ObservableProperty]
    public partial string PercentText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SpeedText { get; set; } = "—";

    [ObservableProperty]
    public partial string RemainingText { get; set; } = "—";

    [ObservableProperty]
    public partial string CurrentItem { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string BytesText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    public partial bool IsCancelling { get; set; }

    // --- Resultado ---

    [ObservableProperty]
    public partial ResultTone Tone { get; set; }

    [ObservableProperty]
    public partial string ResultTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ResultMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial IReadOnlyList<PropertyRow> ResultDetails { get; set; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportLogCommand))]
    public partial string? LogPath { get; set; }

    /// <summary>El clon se dejó sin conexión: se muestra cómo usarlo sin estropear su arranque.</summary>
    [ObservableProperty]
    public partial bool ShowOfflineNotice { get; set; }

    public string OfflineNoticeTitle { get; } = CloneText.OfflineNoticeTitle;

    public IReadOnlyList<string> OfflineNoticeSteps { get; } =
        CloneText.OfflineNoticeSteps.Select((step, i) => $"{i + 1}. {step}").ToList();

    /// <summary>Copia con progreso y cancelación, y muestra el resultado.</summary>
    /// <param name="title">Qué se está haciendo («Clonando el disco 1 en el disco 2»).</param>
    protected async Task RunAsync(string title, Func<IProgress<CloneProgress>, CancellationToken, Task<CloneResult>> run)
    {
        ArgumentNullException.ThrowIfNull(run);
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        IsCancelling = false;
        RunTitle = title;
        OnPropertyChanged(nameof(RunTitle));
        ApplyProgress(new CloneProgress { Phase = ClonePhase.Preparing, BytesTotal = 1, CurrentItem = "Comprobando los discos" });
        Stage = CloneStage.Running;

        try
        {
            var progress = new Progress<CloneProgress>(ApplyProgress);
            var result = await run(progress, cancellation.Token);
            ShowResult(result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DiskInventoryException)
        {
            // El servicio informa de los fallos en el resultado; esto cubre lo que ocurra antes, como crear el registro.
            ShowResult(new CloneResult { Outcome = CloneOutcome.Failed, Message = $"No se pudo empezar: {ex.Message}" });
        }
        finally
        {
            _cancellation = null;
            Stage = CloneStage.Finished;
        }
    }

    private bool CanCancel => !IsCancelling;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        if (_cancellation is null || IsCancelling || !Dialogs.ConfirmCancel(CancelTitle, CancelConsequence))
        {
            return;
        }

        IsCancelling = true;
        PhaseText = "Cancelando…";
        CurrentItem = "Deteniendo la copia";
        _cancellation.Cancel();
    }

    /// <summary>Pide a la ventana principal que cierre el asistente y vuelva a la sección elegida.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Salir del asistente. Mientras se copia equivale a pedir la cancelación.</summary>
    [RelayCommand]
    private void Close()
    {
        if (IsRunning)
        {
            if (!IsCancelling)
            {
                Cancel();
            }

            return;
        }

        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private bool CanExportLog => LogPath is not null;

    [RelayCommand(CanExecute = nameof(CanExportLog))]
    private void ExportLog()
    {
        var destination = Dialogs.ChooseLogDestination(Path.GetFileName(LogPath!));
        if (destination is null)
        {
            return;
        }

        try
        {
            File.Copy(LogPath!, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialogs.ShowError($"No se pudo guardar el registro: {ex.Message}");
        }
    }

    private void ApplyProgress(CloneProgress progress)
    {
        if (!IsCancelling)
        {
            PhaseText = CloneText.Phase(progress.Phase);
        }

        Percent = progress.Fraction * 100;
        PercentText = CloneText.Percent(progress.Fraction);
        SpeedText = CloneText.Speed(progress.BytesPerSecond);
        RemainingText = CloneText.Duration(progress.Remaining);
        CurrentItem = progress.CurrentItem ?? string.Empty;
        BytesText = progress.BytesTotal > 1
            ? $"{ByteSize.Format(progress.BytesDone, Culture)} de {ByteSize.Format(progress.BytesTotal, Culture)}"
            : "—";
    }

    /// <summary>Título y botón del diálogo de cancelar.</summary>
    protected virtual string CancelTitle => "Cancelar el clonado";

    /// <summary>Qué queda en el destino si se cancela.</summary>
    protected virtual string CancelConsequence => "Si cancelas, el disco de destino quedará incompleto y sin tabla de particiones.";

    /// <summary>Título del resultado cuando todo fue bien.</summary>
    protected abstract string SuccessTitle(CloneResult result);

    /// <summary>Filas propias de cada asistente, entre los datos copiados y la huella.</summary>
    protected virtual void AddResultDetails(List<PropertyRow> details, CloneResult result)
    {
    }

    private void ShowResult(CloneResult result)
    {
        Tone = result.Outcome switch
        {
            CloneOutcome.Succeeded => ResultTone.Success,
            CloneOutcome.Cancelled => ResultTone.Neutral,
            _ => ResultTone.Error,
        };
        ResultTitle = result.Outcome == CloneOutcome.Succeeded ? SuccessTitle(result) : CloneText.Outcome(result.Outcome);
        ResultMessage = result.Message;

        var details = new List<PropertyRow>
        {
            new("Duración", CloneText.Duration(result.Elapsed)),
            new("Datos copiados", ByteSize.Format(result.BytesWritten, Culture)),
        };
        AddResultDetails(details, result);
        if (result.DataHash is not null)
        {
            details.Add(new PropertyRow("Huella de lo copiado", result.DataHash));
        }

        if (result.LogPath is not null)
        {
            details.Add(new PropertyRow("Registro", result.LogPath));
        }

        ResultDetails = details;
        LogPath = result.LogPath;
        ShowOfflineNotice = result.TargetLeftOffline;
    }
}
