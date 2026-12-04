using System.ComponentModel;
using System.Windows;
using Cloner.App.ViewModels;
using Cloner.Core.Cloning;
using Cloner.Core.Inventory;
using Cloner.Core.Updates;
using Microsoft.Win32;

namespace Cloner.App;

/// <summary>
/// Ventana principal: barra lateral, secciones y, en su lugar, el asistente de clonado. Mientras se
/// clona, cerrarla equivale a pedir la cancelación.
/// </summary>
public partial class MainWindow : Window, ICloneDialogs
{
    public MainWindow()
        : this(CreateViewModel())
    {
    }

    public MainWindow(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        DataContext = viewModel;
        SidebarLogo.Source = AppIcon.Largest();
        SidebarVersion.Text = AppIcon.Version;
        SourceInitialized += (_, _) => UpdateChrome();
        viewModel.PickDisk = (title, choices) => DiskPickerWindow.Pick(this, title, choices);
        viewModel.ConfirmRepair = question =>
            MessageDialog.Confirm(this, "Reparar el arranque", question, "Reparar el arranque");
        viewModel.ShowRepairResult = (text, ok) =>
            MessageDialog.Show(this, "Reparar el arranque", text, ok ? MessageKind.Success : MessageKind.Error);
        viewModel.ConfirmPrepare = question =>
            MessageDialog.Confirm(this, "Limpiar y formatear", question, "Borrar y formatear", kind: MessageKind.Warning, dangerous: true);
        viewModel.ShowPrepareResult = (text, ok) =>
            MessageDialog.Show(this, "Limpiar y formatear", text, ok ? MessageKind.Success : MessageKind.Error);
        viewModel.ConfirmTransfer = question =>
            MessageDialog.Confirm(this, "Arrancar desde este disco", question, "Arrancar desde este disco");
        viewModel.ShowTransferResult = (text, ok) =>
            MessageDialog.Show(this, "Arrancar desde este disco", text, ok ? MessageKind.Success : MessageKind.Error);
        viewModel.CloneDialogs = this;
        if (viewModel.Updates is { } updates)
        {
            updates.ShowDialog = () => UpdateWindow.Open(this, updates);
        }
        // Si la pantalla de carga ya leyó los discos, no se vuelven a leer.
        Loaded += async (_, _) =>
        {
            if (!viewModel.HasLoaded)
            {
                await viewModel.RefreshCommand.ExecuteAsync(null);
            }

            // Sin bloquear la ventana: si hay una versión nueva, se avisa en cuanto se sabe.
            if (viewModel.Updates is { } startup)
            {
                await startup.CheckOnStartupAsync();
            }
        };
    }

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    public bool ConfirmCancel() => MessageDialog.Confirm(
        this,
        "Cancelar el clonado",
        "Si cancelas, el disco de destino quedará incompleto y sin tabla de particiones.",
        "Cancelar el clonado",
        "Seguir clonando",
        MessageKind.Warning,
        dangerous: true);

    public string? ChooseLogDestination(string suggestedName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Exportar el registro",
            FileName = suggestedName,
            DefaultExt = ".log",
            Filter = "Registro (*.log)|*.log|Texto (*.txt)|*.txt",
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    public void ShowError(string message) =>
        MessageDialog.Show(this, "No se pudo continuar", message, MessageKind.Error);

    protected override void OnClosing(CancelEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (ViewModel.ActiveWizard is { IsRunning: true } running)
        {
            // Mientras se cancela no se vuelve a preguntar: basta con esperar a que termine.
            e.Cancel = true;
            if (!running.IsCancelling)
            {
                running.CancelCommand.Execute(null);
            }
        }

        base.OnClosing(e);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateChrome();
    }

    /// <summary>
    /// Maximizada, Windows deja fuera de la pantalla el borde de cambiar el tamaño: se compensa para que
    /// no se corte el contenido. Además, el botón alterna entre maximizar y restaurar.
    /// </summary>
    private void UpdateChrome()
    {
        var maximized = WindowState == WindowState.Maximized;
        RootGrid.Margin = maximized ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? "Restaurar" : "Maximizar";
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    internal static MainViewModel CreateViewModel()
    {
        var inventory = new DiskInventory();
        return new MainViewModel(inventory, new CloneService(inventory), new BootRepairService(inventory), new DiskPreparationService(inventory), new BootTransferService(inventory))
        {
            Updates = new UpdateViewModel(
                new GitHubUpdateChecker(),
                AppSettings.Load(AppSettings.DefaultPath),
                UpdateCheck.CurrentVersion,
                UpdateWindow.OpenInBrowser),
        };
    }
}
