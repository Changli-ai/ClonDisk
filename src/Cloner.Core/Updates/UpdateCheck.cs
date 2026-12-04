using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

namespace Cloner.Core.Updates;

/// <summary>La última versión publicada de ClonDisk.</summary>
/// <param name="Version">Versión (mayor.menor.revisión).</param>
/// <param name="Tag">Etiqueta de la Release en GitHub, por ejemplo «v0.1.7».</param>
/// <param name="DownloadUrl">Descarga directa del .zip de esa versión.</param>
/// <param name="ReleaseUrl">Página de la Release, con las novedades y la huella SHA-256.</param>
public sealed record UpdateInfo(Version Version, string Tag, Uri DownloadUrl, Uri ReleaseUrl);

/// <summary>Consulta cuál es la última versión publicada.</summary>
public interface IUpdateChecker
{
    /// <exception cref="UpdateCheckException">No se pudo saber (sin conexión, respuesta inesperada…).</exception>
    Task<UpdateInfo> GetLatestAsync(CancellationToken cancellationToken);
}

/// <summary>No se pudo comprobar si hay una versión nueva. El mensaje es para el usuario.</summary>
public sealed class UpdateCheckException : Exception
{
    public UpdateCheckException()
    {
    }

    public UpdateCheckException(string message)
        : base(message)
    {
    }

    public UpdateCheckException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Direcciones de las Releases y comparación de versiones.</summary>
public static class UpdateCheck
{
    public const string Repository = "https://github.com/Changli-ai/ClonDisk";

    /// <summary>Nombre fijo del .zip que lleva cada Release (además del que incluye la versión).</summary>
    public const string ZipName = "ClonDisk-win-x64.zip";

    /// <summary>GitHub responde con una redirección a la página de la última Release.</summary>
    public static readonly Uri LatestRelease = new(Repository + "/releases/latest");

    /// <summary>
    /// Versión de esta copia de ClonDisk, sin el commit (la de <c>Directory.Build.props</c>).
    /// </summary>
    public static Version CurrentVersion =>
        Normalize(typeof(UpdateCheck).Assembly.GetName().Version ?? new Version(0, 0, 0));

    /// <summary>«v0.1.7» o «0.1.7» → 0.1.7; nulo si no es una versión.</summary>
    public static Version? ParseTag(string? tag)
    {
        var text = tag?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (text[0] is 'v' or 'V')
        {
            text = text[1..];
        }

        // Una versión previa («0.2.0-beta») no se ofrece como actualización.
        if (text.Contains('-', StringComparison.Ordinal) || text.Contains('+', StringComparison.Ordinal))
        {
            return null;
        }

        return Version.TryParse(text, out var version) ? Normalize(version) : null;
    }

    /// <summary>
    /// Etiqueta a partir de la dirección a la que redirige <see cref="LatestRelease"/>
    /// (…/releases/tag/v0.1.7); nulo si no tiene esa forma.
    /// </summary>
    public static string? TagFromLocation(Uri? location)
    {
        if (location is null)
        {
            return null;
        }

        var absolute = location.IsAbsoluteUri ? location : new Uri(new Uri("https://github.com"), location);
        const string marker = "/releases/tag/";
        var path = absolute.AbsolutePath;
        var at = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return null;
        }

        var tag = Uri.UnescapeDataString(path[(at + marker.Length)..].TrimEnd('/'));
        return tag.Length == 0 || tag.Contains('/', StringComparison.Ordinal) ? null : tag;
    }

    public static UpdateInfo Describe(string tag, Version version)
    {
        var escaped = Uri.EscapeDataString(tag);
        return new UpdateInfo(
            version,
            tag,
            new Uri($"{Repository}/releases/download/{escaped}/{ZipName}"),
            new Uri($"{Repository}/releases/tag/{escaped}"));
    }

    /// <summary>La versión publicada es más nueva que la que está en uso.</summary>
    public static bool IsNewer(Version latest, Version current)
    {
        ArgumentNullException.ThrowIfNull(latest);
        ArgumentNullException.ThrowIfNull(current);
        return Normalize(latest) > Normalize(current);
    }

    /// <summary>Texto de una versión para mostrar: «0.1.7».</summary>
    public static string Format(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return Normalize(version).ToString(3);
    }

    private static Version Normalize(Version version) =>
        new(Math.Max(0, version.Major), Math.Max(0, version.Minor), Math.Max(0, version.Build));

    internal static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Pregunta a GitHub por la última Release siguiendo solo la redirección de
/// <see cref="UpdateCheck.LatestRelease"/>: una petición anónima, sin la API (que limita las
/// consultas) y sin enviar nada del equipo.
/// </summary>
public sealed class GitHubUpdateChecker : IUpdateChecker, IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly HttpClient _http;

    public GitHubUpdateChecker()
        : this(new HttpClientHandler { AllowAutoRedirect = false })
    {
    }

    /// <param name="handler">Para las pruebas; no debe seguir las redirecciones.</param>
    public GitHubUpdateChecker(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = Timeout };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ClonDisk", UpdateCheck.Format(UpdateCheck.CurrentVersion)));
    }

    public async Task<UpdateInfo> GetLatestAsync(CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, UpdateCheck.LatestRelease);
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateCheckException("No se pudo conectar con GitHub. Comprueba la conexión a internet.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpdateCheckException("GitHub no respondió a tiempo. Inténtalo más tarde.", ex);
        }

        using (response)
        {
            if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.MovedPermanently or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect))
            {
                throw new UpdateCheckException(UpdateCheck.Invariant($"GitHub respondió de forma inesperada (código {(int)response.StatusCode})."));
            }

            var tag = UpdateCheck.TagFromLocation(response.Headers.Location);
            var version = UpdateCheck.ParseTag(tag);
            if (tag is null || version is null)
            {
                throw new UpdateCheckException("GitHub no indicó cuál es la última versión.");
            }

            return UpdateCheck.Describe(tag, version);
        }
    }

    public void Dispose() => _http.Dispose();
}
