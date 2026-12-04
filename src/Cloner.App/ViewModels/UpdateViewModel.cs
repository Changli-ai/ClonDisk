using Cloner.Core.Updates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cloner.App.ViewModels;

/// <summary>Estado de la búsqueda de una versión nueva.</summary>
public enum UpdateState
{
    NotChecked,
    Checking,
    Available,
    UpToDate,
    Failed,
}

/// <summary>
/// Aviso de versión nueva: se comprueba al abrir ClonDisk (si el ajuste lo permite) o al pulsar
/// «Buscar actualizaciones» en la barra lateral.
/// </summary>
public sealed partial class UpdateViewModel : ObservableObject
{
    private readonly IUpdateChecker _checker;
    private readonly AppSettings _settings;
    private readonly Action<Uri> _open;

    /// <param name="open">Abre una dirección en el navegador.</param>
    public UpdateViewModel(IUpdateChecker checker, AppSettings settings, Version current, Action<Uri> open)
    {
        ArgumentNullException.ThrowIfNull(checker);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(open);
        _checker = checker;
        _settings = settings;
        _open = open;
        Current = current;
    }

    public Version Current { get; }

    /// <summary>La ventana lo asigna: muestra la ventana de aviso.</summary>
    public Action? ShowDialog { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdate), nameof(IsChecking), nameof(Heading), nameof(Message), nameof(BadgeText))]
    [NotifyCanExecuteChangedFor(nameof(DownloadCommand), nameof(OpenReleaseNotesCommand), nameof(OpenCommand))]
    public partial UpdateState State { get; set; }

    public UpdateInfo? Latest { get; private set; }

    public string? Error { get; private set; }

    public bool HasUpdate => State == UpdateState.Available;

    public bool IsChecking => State == UpdateState.Checking;

    /// <summary>Texto del aviso de la barra lateral.</summary>
    public string BadgeText => Latest is { } latest && HasUpdate
        ? $"Versión {UpdateCheck.Format(latest.Version)} disponible"
        : string.Empty;

    public string Heading => State switch
    {
        UpdateState.Available => "Hay una versión nueva de ClonDisk",
        UpdateState.UpToDate => "Tienes la versión más reciente",
        UpdateState.Failed => "No se pudo buscar actualizaciones",
        _ => "Buscando actualizaciones…",
    };

    public string Message => State switch
    {
        UpdateState.Available =>
            $"Ya está disponible la versión {UpdateCheck.Format(Latest!.Version)}; tienes la {UpdateCheck.Format(Current)}. "
            + "«Descargar» baja el archivo .zip con tu navegador. Cuando termine, cierra ClonDisk, descomprímelo y usa "
            + "los archivos nuevos en lugar de los anteriores. No lo hagas mientras se está clonando.",
        UpdateState.UpToDate => $"ClonDisk {UpdateCheck.Format(Current)} es la última versión publicada.",
        UpdateState.Failed => Error ?? "No se pudo comprobar.",
        _ => "Preguntando a GitHub cuál es la última versión publicada.",
    };

    /// <summary>Buscar una versión nueva cada vez que se abre ClonDisk.</summary>
    public bool CheckOnStartup
    {
        get => _settings.CheckForUpdates;
        set
        {
            if (_settings.CheckForUpdates != value)
            {
                _settings.CheckForUpdates = value;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Pregunta por la última versión. Nunca lanza: un fallo queda en <see cref="State"/>.</summary>
    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        if (IsChecking)
        {
            return;
        }

        State = UpdateState.Checking;
        try
        {
            var latest = await _checker.GetLatestAsync(cancellationToken);
            Latest = latest;
            Error = null;
            State = UpdateCheck.IsNewer(latest.Version, Current) ? UpdateState.Available : UpdateState.UpToDate;
        }
        catch (UpdateCheckException ex)
        {
            Error = ex.Message;
            State = UpdateState.Failed;
        }
        catch (OperationCanceledException)
        {
            State = UpdateState.NotChecked;
        }
    }

    /// <summary>Al abrir ClonDisk: si el ajuste lo permite y hay una versión nueva, muestra el aviso.</summary>
    public async Task CheckOnStartupAsync()
    {
        if (!CheckOnStartup)
        {
            return;
        }

        await CheckAsync();
        if (HasUpdate)
        {
            ShowDialog?.Invoke();
        }
    }

    /// <summary>Desde la barra lateral: muestra el aviso y, si aún no se sabe nada, busca a la vez.</summary>
    [RelayCommand(CanExecute = nameof(CanOpen))]
    private async Task OpenAsync()
    {
        var check = HasUpdate ? Task.CompletedTask : CheckAsync();
        ShowDialog?.Invoke();
        await check;
    }

    private bool CanOpen => !IsChecking;

    [RelayCommand(CanExecute = nameof(HasUpdate))]
    private void Download() => _open(Latest!.DownloadUrl);

    [RelayCommand(CanExecute = nameof(HasUpdate))]
    private void OpenReleaseNotes() => _open(Latest!.ReleaseUrl);
}
