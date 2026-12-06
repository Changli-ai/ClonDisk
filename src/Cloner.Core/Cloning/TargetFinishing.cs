using Cloner.Core.FileCopy;

namespace Cloner.Core.Cloning;

/// <summary>Datos para rehacer el arranque de un clon de Windows con otros identificadores o posiciones.</summary>
/// <param name="WindowsVolume">Volumen del clon con la carpeta Windows.</param>
/// <param name="SystemVolume">Volumen del clon con el cargador: la partición EFI (UEFI) o la activa (BIOS).</param>
/// <param name="Uefi">Arranque UEFI (GPT) o BIOS (MBR).</param>
/// <param name="MountedDevicesMap">Valores de MountedDevices que hay que traducir en el registro del clon.</param>
internal sealed record BootRepair(string WindowsVolume, string SystemVolume, bool Uefi, IReadOnlyList<(byte[] Old, byte[] New)> MountedDevicesMap);

/// <summary>
/// Trabajo sobre el clon ya montado por Windows, después de copiar: ampliar sistemas de archivos
/// (RF-13) y rehacer el arranque (RF-18). En pruebas se sustituye por un doble.
/// </summary>
internal interface ITargetFinisher
{
    /// <summary>
    /// Espera a que Windows monte los volúmenes del disco y devuelve su ruta
    /// (<c>\\?\Volume{GUID}\</c>) por desplazamiento de partición.
    /// </summary>
    /// <exception cref="CloneException">No aparecieron a tiempo.</exception>
    IReadOnlyDictionary<long, string> WaitForVolumes(int diskNumber, IReadOnlyCollection<long> partitionOffsets);

    /// <summary>Formatea el volumen (formato rápido) con la etiqueta indicada.</summary>
    /// <param name="fileSystem">NTFS, o FAT32 para una partición EFI.</param>
    void FormatVolume(string volumePath, string label, string fileSystem = "NTFS");

    void SetVolumeLabel(string volumePath, string label);

    /// <summary>Copia archivo a archivo el contenido de un volumen en otro (RF-14).</summary>
    /// <param name="update">
    /// El destino ya tiene parte de la copia (se reanuda): solo se copia lo que falte o haya
    /// cambiado y se borra lo que ya no esté en el origen.
    /// </param>
    FileCopyResult CopyFiles(string sourceRoot, string targetRoot, CopyExclusions exclusions, bool update, Action<long, string>? progress, CancellationToken cancellation);

    /// <summary>Amplía el sistema de archivos del volumen para que ocupe toda su partición.</summary>
    void ExtendVolume(string volumePath, long partitionBytes, int sectorSize);

    /// <summary>Volumen que contiene una instalación de Windows, o nulo.</summary>
    string? FindWindowsVolume(IEnumerable<string> volumePaths);

    /// <summary>Rehace el BCD con bcdboot y traduce las letras del registro del clon.</summary>
    void RepairBoot(BootRepair repair);

    /// <summary>
    /// Repara un clon ya terminado: en su registro, la letra C: pasa a apuntar a
    /// <paramref name="windowsIdentity"/> (la identidad actual de su partición de Windows) y se
    /// rehace su BCD con bcdboot. Devuelve cuántos valores de MountedDevices se corrigieron.
    /// </summary>
    int RepairBootInPlace(string windowsVolume, string systemVolume, bool uefi, byte[] windowsIdentity);

    /// <summary>
    /// Crea con bcdboot, en el volumen de arranque <paramref name="systemVolume"/>, los archivos de
    /// arranque del Windows de <paramref name="windowsDirectory"/> (por ejemplo, el que está en uso,
    /// <c>C:\Windows</c>). No toca su registro.
    /// </summary>
    void WriteBootFiles(string windowsDirectory, string systemVolume, bool uefi);

    /// <summary>
    /// Espera antes de que desaparezcan los volúmenes del clon: quitarlos justo después de
    /// montarlos puede bloquear el equipo por una carrera de volsnap (incidente del 14/11/2026).
    /// </summary>
    /// <param name="secondsLeft">Recibe cada segundo lo que falta, para mostrarlo.</param>
    void WaitBeforeRemovingVolumes(Action<int>? secondsLeft = null);

    /// <summary>
    /// Quita las letras de unidad que Windows haya dado a los volúmenes del clon mientras se
    /// prepara, para que el Explorador no los abra ni ofrezca formatearlos. No falla si no puede.
    /// </summary>
    void RemoveDriveLetters(IEnumerable<string> volumePaths);

    /// <summary>
    /// Letra de unidad del volumen: la que ya tenga o, si no tiene, una libre que se le asigna y se
    /// queda (para la copia nueva de una partición de datos, RF-15).
    /// </summary>
    /// <exception cref="CloneException">No se le pudo dar ninguna.</exception>
    char EnsureDriveLetter(string volumePath);
}
