using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using TayCam.Core.Diagnostics;

namespace TayCam.Windows.Services;

/// <summary>
/// Nativos embutidos no .exe portátil (build-portable.ps1): DLLs do FFmpeg
/// 7.1 (LGPL, shared) e TayCamVirtualCamera.dll, como EmbeddedResource com
/// LogicalName determinístico + manifesto JSON com tamanho/SHA-256 de cada
/// arquivo. Build de desenvolvimento sem a pasta de staging compila igual,
/// só sem os recursos — a UI explica isso em vez de fingir que registrou.
///
/// Extração do FFmpeg na primeira execução para
/// %LOCALAPPDATA%\TayCam\ffmpeg\&lt;versão&gt;\:
/// - extrai o que falta e confere SHA-256 de cada arquivo extraído contra
///   o manifesto embutido (divergiu = apaga e reporta erro);
/// - grava um marcador com o hash do manifesto; nas execuções seguintes,
///   marcador igual + arquivos presentes com os tamanhos certos = não
///   reextrai nem recalcula hash (rápido); qualquer divergência reextrai
///   e reverifica os hashes.
/// A DLL da câmera virtual é extraída (elevada) para
/// %ProgramData%\TayCam\VirtualCamera\ no registro, também com hash.
/// </summary>
public static class EmbeddedNatives
{
    public const string VirtualCameraResourceName =
        "TayCam.Native.TayCamVirtualCamera.dll";
    public const string ManifestResourceName = "TayCam.Native.manifest.json";
    public const string FfmpegLicenseResourceName =
        "TayCam.Native.ffmpeg-license.txt";
    private const string FfmpegResourcePrefix = "TayCam.Native.ffmpeg.";

    /// <summary>DLLs esperadas do FFmpeg 7.1 shared (avcodec 61 etc.).</summary>
    public static readonly string[] ExpectedFfmpegDlls =
    {
        "avcodec-61.dll", "avformat-61.dll", "avutil-59.dll",
        "swscale-8.dll", "swresample-5.dll", "avfilter-10.dll",
        "avdevice-61.dll",
    };

    public sealed record NativeFileEntry(
        string Name, string Kind, long Size, string Sha256);

    public sealed record NativeManifest(
        string FfmpegVersion, string FfmpegSource, List<NativeFileEntry> Files);

    private static readonly Lazy<NativeManifest?> ManifestLazy = new(LoadManifest);
    private static readonly Lazy<string?> ManifestHashLazy = new(() =>
    {
        using var stream = OpenResource(ManifestResourceName);
        return stream is null ? null : Sha256Hex(stream);
    });

    public static NativeManifest? Manifest => ManifestLazy.Value;

    public static bool HasEmbeddedVirtualCamera =>
        OpenResource(VirtualCameraResourceName) is { } stream
        && DisposeAndTrue(stream);

    public static bool HasEmbeddedFfmpeg =>
        Manifest?.Files.Any(f => f.Kind == "ffmpeg") == true;

    public static string FfmpegVersionLabel =>
        Manifest?.FfmpegVersion ?? "7.1";

    private static bool DisposeAndTrue(Stream stream)
    {
        stream.Dispose();
        return true;
    }

    private static Stream? OpenResource(string logicalName) =>
        Assembly.GetExecutingAssembly().GetManifestResourceStream(logicalName);

    private static NativeManifest? LoadManifest()
    {
        try
        {
            using var stream = OpenResource(ManifestResourceName);
            if (stream is null)
                return null;
            using var reader = new StreamReader(stream);
            return JsonSerializer.Deserialize<NativeManifest>(
                reader.ReadToEnd(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch
        {
            return null;
        }
    }

    private static string Sha256Hex(Stream stream)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private static string Sha256HexOfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Sha256Hex(stream);
    }

    /// <summary>
    /// Garante o FFmpeg embutido extraído e verificado; devolve a pasta ou
    /// null (sem embutido / falha de extração — detalhe no log).
    /// </summary>
    public static string? EnsureFfmpegExtracted(FileLogger log)
    {
        var manifest = Manifest;
        if (manifest is null || !HasEmbeddedFfmpeg)
            return null;
        var entries = manifest.Files.Where(f => f.Kind == "ffmpeg").ToList();
        var versionDir = SanitizeDirectoryName(manifest.FfmpegVersion);
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TayCam", "ffmpeg", versionDir);
        var markerPath = Path.Combine(directory, ".taycam-manifest.sha256");
        var manifestHash = ManifestHashLazy.Value ?? "";

        try
        {
            Directory.CreateDirectory(directory);
            var markerMatches = File.Exists(markerPath)
                && File.ReadAllText(markerPath).Trim() == manifestHash;
            var allPresentWithRightSize = entries.All(entry =>
            {
                var path = Path.Combine(directory, entry.Name);
                return File.Exists(path) && new FileInfo(path).Length == entry.Size;
            });
            if (markerMatches && allPresentWithRightSize)
                return directory;

            foreach (var entry in entries)
            {
                var destination = Path.Combine(directory, entry.Name);
                if (File.Exists(destination)
                    && new FileInfo(destination).Length == entry.Size
                    && Sha256HexOfFile(destination) == entry.Sha256)
                    continue;  // já está íntegro, não reextrai
                ExtractResource(FfmpegResourcePrefix + entry.Name, destination);
                if (Sha256HexOfFile(destination) != entry.Sha256)
                {
                    File.Delete(destination);
                    log.Warn($"FFmpeg embutido: hash divergiu em {entry.Name}; " +
                             "arquivo removido.");
                    return null;
                }
            }
            // Licença do FFmpeg ao lado das DLLs extraídas (LGPL).
            using (var license = OpenResource(FfmpegLicenseResourceName))
            {
                if (license is not null)
                {
                    using var licenseFile = File.Create(
                        Path.Combine(directory, "FFMPEG-LICENSE.txt"));
                    license.CopyTo(licenseFile);
                }
            }
            File.WriteAllText(markerPath, manifestHash);
            log.Info($"FFmpeg {manifest.FfmpegVersion} extraído e verificado " +
                     $"em {directory}.");
            return directory;
        }
        catch (Exception ex)
        {
            log.Error("Falha ao extrair o FFmpeg embutido", ex);
            return null;
        }
    }

    /// <summary>
    /// Extrai a DLL da câmera virtual embutida para o destino (chamado no
    /// processo elevado, destino em %ProgramData%) conferindo o hash do
    /// manifesto quando ele existe. Sem embutido, tenta a DLL ao lado do
    /// executável (build de desenvolvimento). Devolve null em sucesso ou a
    /// mensagem de erro.
    /// </summary>
    public static string? ExtractVirtualCameraDll(string destinationPath)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            using (var resource = OpenResource(VirtualCameraResourceName))
            {
                if (resource is not null)
                {
                    using var file = File.Create(destinationPath);
                    resource.CopyTo(file);
                }
                else
                {
                    var besideExe = Path.Combine(
                        AppContext.BaseDirectory, "TayCamVirtualCamera.dll");
                    if (!File.Exists(besideExe))
                        return "Este build não traz a TayCamVirtualCamera.dll " +
                               "embutida (build de desenvolvimento). Use o " +
                               "TayCam-v0.1.1.exe portátil gerado pelo " +
                               "build-portable.ps1, ou coloque a DLL ao lado " +
                               "do executável.";
                    File.Copy(besideExe, destinationPath, overwrite: true);
                }
            }
            var entry = Manifest?.Files.FirstOrDefault(
                f => f.Kind == "virtual-camera");
            if (entry is not null && Sha256HexOfFile(destinationPath) != entry.Sha256)
            {
                File.Delete(destinationPath);
                return "A TayCamVirtualCamera.dll extraída não confere com o " +
                       "hash do manifesto embutido; registro cancelado.";
            }
            return null;
        }
        catch (IOException ex)
        {
            return "Não consegui gravar a DLL da câmera virtual " +
                   $"({ex.Message}). Feche o OBS e qualquer aplicativo que " +
                   "esteja usando a câmera TayCam (Discord, Zoom, Meet, " +
                   "navegador) e clique em Registrar de novo. Depois " +
                   "reabra o aplicativo para ele carregar a DLL nova.";
        }
        catch (Exception ex)
        {
            return $"Falha ao extrair a DLL da câmera virtual: {ex.Message}";
        }
    }

    private static void ExtractResource(string logicalName, string destination)
    {
        using var resource = OpenResource(logicalName)
            ?? throw new FileNotFoundException(
                $"Recurso embutido ausente: {logicalName}");
        var tempPath = destination + ".tmp";
        using (var file = File.Create(tempPath))
            resource.CopyTo(file);
        File.Move(tempPath, destination, overwrite: true);
    }

    private static string SanitizeDirectoryName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(value
            .Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim();
        return sanitized.Length == 0 ? "7.1" : sanitized;
    }
}
