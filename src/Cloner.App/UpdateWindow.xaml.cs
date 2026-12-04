using System.Diagnostics;
using System.Windows;
using Cloner.App.Controls;
using Cloner.App.ViewModels;

namespace Cloner.App;

/// <summary>Aviso de versión nueva (o resultado de buscarla), con el ajuste de buscar al abrir.</summary>
public partial class UpdateWindow : RoundedWindow
{
    public UpdateWindow(UpdateViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private UpdateViewModel ViewModel => (UpdateViewModel)DataContext;

    /// <summary>Muestra el aviso centrado sobre <paramref name="owner"/>.</summary>
    public static void Open(Window owner, UpdateViewModel viewModel)
    {
        var window = new UpdateWindow(viewModel);
        if (owner is { IsLoaded: true })
        {
            window.Owner = owner;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        window.ShowDialog();
    }

    /// <summary>
    /// Abre una dirección en el navegador. ClonDisk se ejecuta como administrador: a través del
    /// Explorador el navegador se abre con los permisos normales del usuario, no elevado.
    /// </summary>
    public static void OpenInBrowser(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        try
        {
            using var process = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{address.AbsoluteUri}\"") { UseShellExecute = false });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            MessageDialog.Show(null, "No se pudo abrir el navegador", $"{ex.Message}\n\nDirección: {address.AbsoluteUri}", MessageKind.Error);
        }
    }

    private void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        ViewModel.DownloadCommand.Execute(null);
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
