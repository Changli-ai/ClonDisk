using System.Windows.Controls;

namespace Cloner.App;

/// <summary>
/// Asistente para copiar una partición (opciones, revisión, progreso y resultado). Se muestra dentro
/// de la ventana principal, en el lugar de la sección «Partición».
/// </summary>
public partial class PartitionCloneView : UserControl
{
    public PartitionCloneView()
    {
        InitializeComponent();
    }
}
