using System.IO;
using System.Text.Json;

namespace Cloner.App;

/// <summary>Ajustes de la interfaz, guardados en %LOCALAPPDATA%\ClonDisk\ajustes.json.</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Al abrir ClonDisk se pregunta a GitHub si hay una versión nueva.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Archivo de donde se leyó y donde se guarda; nulo para no guardar (pruebas).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FilePath { get; private set; }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClonDisk", "ajustes.json");

    /// <summary>Lee los ajustes; si el archivo no existe o no se entiende, se usan los de siempre.</summary>
    public static AppSettings Load(string path)
    {
        AppSettings settings;
        try
        {
            settings = File.Exists(path)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            settings = new AppSettings();
        }

        settings.FilePath = path;
        return settings;
    }

    /// <summary>Guarda los ajustes. Un fallo no es grave: solo se pierde el cambio al cerrar.</summary>
    public void Save()
    {
        if (FilePath is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Se seguirá usando el valor en memoria hasta cerrar la aplicación.
        }
    }
}
