using System.Diagnostics;
using Cloner.Core.FileCopy;

namespace Cloner.IntegrationTests;

/// <summary>Copia por archivos entre carpetas temporales del disco del sistema; no requiere administrador.</summary>
public sealed class FileTreeCopierTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cloner-files", Guid.NewGuid().ToString("N"));
    private readonly string _source;
    private readonly string _target;

    public FileTreeCopierTests()
    {
        _source = Path.Combine(_root, "origen");
        _target = Path.Combine(_root, "destino");
        Directory.CreateDirectory(_source);
        Directory.CreateDirectory(_target);
    }

    [Fact]
    public void CopiesContentStreamsLinksAttributesAndTimes()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_source, "Documentos", "Sub"));
        var text = Path.Combine(_source, "Documentos", "nota.txt");
        File.WriteAllText(text, "contenido principal");
        File.WriteAllText(text + ":oculto", "flujo alternativo");
        var big = Path.Combine(docs.FullName, "grande.bin");
        var data = new byte[3 * 1024 * 1024 + 17];
        new Random(5).NextBytes(data);
        File.WriteAllBytes(big, data);
        var linked = Path.Combine(_source, "enlace.bin");
        RunCmd($"mklink /H \"{linked}\" \"{big}\"");
        File.WriteAllText(Path.Combine(_source, "pagefile.sys"), "no se copia");
        RunCmd($"mklink /J \"{Path.Combine(_source, "Union")}\" \"{docs.FullName}\"");

        var stamp = new DateTime(2020, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(text, stamp);
        File.SetAttributes(text, FileAttributes.Hidden | FileAttributes.ReadOnly);
        Directory.SetLastWriteTimeUtc(docs.FullName, stamp);

        var copier = new FileTreeCopier(CopyExclusions.Default(), withSecurity: false, progress: null, CancellationToken.None);
        var result = copier.Copy(_source, _target);

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.HardLinks);
        Assert.Equal(1, result.Skipped);

        var copiedText = Path.Combine(_target, "Documentos", "nota.txt");
        Assert.Equal("contenido principal", File.ReadAllText(copiedText));
        Assert.Equal("flujo alternativo", File.ReadAllText(copiedText + ":oculto"));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(copiedText));
        Assert.Equal(FileAttributes.Hidden | FileAttributes.ReadOnly, File.GetAttributes(copiedText) & (FileAttributes.Hidden | FileAttributes.ReadOnly));
        Assert.Equal(stamp, Directory.GetLastWriteTimeUtc(Path.Combine(_target, "Documentos", "Sub")));

        var copiedBig = Path.Combine(_target, "Documentos", "Sub", "grande.bin");
        Assert.Equal(data, File.ReadAllBytes(copiedBig));
        File.AppendAllText(copiedBig, "x");
        Assert.Equal(data.Length + 1, new FileInfo(Path.Combine(_target, "enlace.bin")).Length);

        Assert.False(File.Exists(Path.Combine(_target, "pagefile.sys")));

        // La unión se copia como unión, sin seguirla: apunta al mismo sitio que la del origen.
        var junction = new DirectoryInfo(Path.Combine(_target, "Union"));
        Assert.True(junction.Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(docs.FullName, junction.LinkTarget);
    }

    [Fact]
    public void ManyNamesOfTheSameFileStayOneFileWhenCopiedInParallel()
    {
        var original = Path.Combine(_source, "original.bin");
        File.WriteAllBytes(original, new byte[100_000]);
        for (var i = 0; i < 6; i++)
        {
            var directory = Directory.CreateDirectory(Path.Combine(_source, $"c{i}"));
            RunCmd($"mklink /H \"{Path.Combine(directory.FullName, "enlace.bin")}\" \"{original}\"");
            for (var f = 0; f < 50; f++)
            {
                File.WriteAllText(Path.Combine(directory.FullName, $"relleno{f}.txt"), "x");
            }
        }

        var result = new FileTreeCopier(CopyExclusions.Default(), withSecurity: false, progress: null, CancellationToken.None, workers: 8).Copy(_source, _target);

        Assert.Empty(result.Errors);
        Assert.Equal(6, result.HardLinks);
        Assert.Equal(1 + 300, result.Files);
        File.AppendAllText(Path.Combine(_target, "c3", "enlace.bin"), "x");
        Assert.Equal(100_001, new FileInfo(Path.Combine(_target, "original.bin")).Length);
        Assert.Equal(100_001, new FileInfo(Path.Combine(_target, "c5", "enlace.bin")).Length);
    }

    [Fact]
    public void UpdateSkipsWhatIsAlreadyCopiedAndMirrorsTheRest()
    {
        var stamp = new DateTime(2021, 6, 7, 8, 9, 10, DateTimeKind.Utc);
        string Source(string name, string text)
        {
            var path = Path.Combine(_source, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            File.SetLastWriteTimeUtc(path, stamp);
            return path;
        }

        Source(@"igual.txt", "sin cambios");
        Source(@"Carpeta\igual2.txt", "tampoco cambia");
        var changed = Source(@"cambia.txt", "versión vieja");
        Source(@"a medias.bin", new string('x', 5000));
        Source(@"era carpeta", "ahora es un archivo");
        var readOnly = Source(@"solo lectura.txt", "protegido");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var first = new FileTreeCopier(CopyExclusions.Default(), withSecurity: false, progress: null, CancellationToken.None).Copy(_source, _target);
        Assert.Empty(first.Errors);

        // Cambios en el origen desde el primer intento.
        File.SetAttributes(readOnly, FileAttributes.Normal);
        File.WriteAllText(changed, "versión nueva, más larga");
        File.SetLastWriteTimeUtc(changed, stamp.AddDays(1));
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        Source(@"Nueva\nuevo.txt", "nuevo");

        // Restos en el destino: un archivo a medias, una carpeta donde ahora hay un archivo y
        // cosas que ya no están en el origen (incluida una de solo lectura).
        File.WriteAllText(Path.Combine(_target, "a medias.bin"), "xx");
        File.Delete(Path.Combine(_target, "era carpeta"));
        Directory.CreateDirectory(Path.Combine(_target, "era carpeta", "dentro"));
        File.WriteAllText(Path.Combine(_target, "era carpeta", "dentro", "resto.txt"), "resto");
        var orphan = Path.Combine(_target, "Borrado", "huerfano.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        File.WriteAllText(orphan, "ya no está en el origen");
        File.SetAttributes(orphan, FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(_target, "suelto.txt"), "sobra");
        var systemVolume = Path.Combine(_target, "System Volume Information");
        Directory.CreateDirectory(systemVolume);
        File.WriteAllText(Path.Combine(systemVolume, "de Windows.dat"), "no se toca");

        var progress = new List<long>();
        var result = new FileTreeCopier(CopyExclusions.Default(), withSecurity: false, (bytes, _) => progress.Add(bytes), CancellationToken.None) { Update = true }
            .Copy(_source, _target);

        Assert.Empty(result.Errors);
        Assert.Equal(3, result.Unchanged); // igual.txt, igual2.txt y solo lectura.txt
        Assert.Equal(4, result.Files); // cambia.txt, a medias.bin, era carpeta y nuevo.txt
        Assert.True(result.Removed > 0);
        Assert.Equal(result.Bytes + result.UnchangedBytes, progress[^1]);

        foreach (var file in Directory.EnumerateFiles(_source, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(_target, Path.GetRelativePath(_source, file));
            Assert.Equal(File.ReadAllText(file), File.ReadAllText(copy));
            Assert.Equal(File.GetLastWriteTimeUtc(file), File.GetLastWriteTimeUtc(copy));
        }

        Assert.True(File.Exists(Path.Combine(_target, "era carpeta")));
        Assert.False(Directory.Exists(Path.Combine(_target, "Borrado")));
        Assert.False(File.Exists(Path.Combine(_target, "suelto.txt")));
        Assert.True(File.Exists(Path.Combine(systemVolume, "de Windows.dat")));
        Assert.Equal(FileAttributes.ReadOnly, File.GetAttributes(Path.Combine(_target, "solo lectura.txt")) & FileAttributes.ReadOnly);
    }

    [Fact]
    public void UpdateLinksMissingNamesToTheCopyThatIsAlreadyThere()
    {
        var original = Path.Combine(_source, "original.bin");
        File.WriteAllBytes(original, new byte[50_000]);
        new FileTreeCopier(CopyExclusions.Default(), withSecurity: false, progress: null, CancellationToken.None).Copy(_source, _target);

        // El segundo nombre aparece después del primer intento.
        Directory.CreateDirectory(Path.Combine(_source, "otra"));
        RunCmd($"mklink /H \"{Path.Combine(_source, "otra", "enlace.bin")}\" \"{original}\"");

        var result = new FileTreeCopier(CopyExclusions.Default(), withSecurity: false, progress: null, CancellationToken.None, workers: 1) { Update = true }
            .Copy(_source, _target);

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.Unchanged);
        Assert.Equal(1, result.HardLinks);
        File.AppendAllText(Path.Combine(_target, "otra", "enlace.bin"), "x");
        Assert.Equal(50_001, new FileInfo(Path.Combine(_target, "original.bin")).Length);
    }

    [Fact]
    public void StopsWhenCancelled()
    {
        File.WriteAllText(Path.Combine(_source, "a.txt"), "a");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var copier = new FileTreeCopier(CopyExclusions.Default(), withSecurity: false, progress: null, cancellation.Token);

        Assert.Throws<OperationCanceledException>(() => copier.Copy(_source, _target));
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        // Las uniones se borran sin seguirlas.
        foreach (var junction in Directory.EnumerateDirectories(_root, "Union", SearchOption.AllDirectories).ToList())
        {
            Directory.Delete(junction);
        }

        Directory.Delete(_root, recursive: true);
    }

    private static void RunCmd(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c {command}") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
