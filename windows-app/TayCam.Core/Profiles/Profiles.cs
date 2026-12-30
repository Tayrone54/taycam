using System.Text.Json;
using TayCam.Core.Models;

namespace TayCam.Core.Profiles;

/// <summary>Perfil favorito: alvo de qualidade aplicado como COMMAND com clamp às capabilities reais.</summary>
public sealed class CameraProfile
{
    public string Name { get; set; } = "";
    public string Transport { get; set; } = "wifi"; // wifi | usb (preferência)
    public int TargetWidth { get; set; } = 1920;
    public int TargetHeight { get; set; } = 1080;
    public double TargetFps { get; set; } = 30;
    public string Codec { get; set; } = "h264";
    public int BitrateBps { get; set; } = 12_000_000;
    public bool HdrEnabled { get; set; }
    public bool MicrophoneEnabled { get; set; }

    public override string ToString() => Name;
}

public sealed class ProfileStore
{
    private readonly string _filePath;

    public ProfileStore(string filePath) => _filePath = filePath;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TayCam", "profiles.json");

    public static List<CameraProfile> Presets() => new()
    {
        new CameraProfile
        {
            Name = "Live 4K60 USB", Transport = "usb",
            TargetWidth = 3840, TargetHeight = 2160, TargetFps = 60,
            Codec = "h264", BitrateBps = 32_000_000,
        },
        new CameraProfile
        {
            Name = "Call 1080p Wi-Fi", Transport = "wifi",
            TargetWidth = 1920, TargetHeight = 1080, TargetFps = 30,
            Codec = "h264", BitrateBps = 10_000_000,
        },
    };

    public List<CameraProfile> Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var json = File.ReadAllText(_filePath);
                var profiles = JsonSerializer.Deserialize<List<CameraProfile>>(json, TayCamJson.Options);
                if (profiles is { Count: > 0 })
                    return profiles;
            }
        }
        catch
        {
            // Arquivo corrompido não pode impedir o app de abrir: volta aos presets.
        }
        return Presets();
    }

    public void Save(IReadOnlyList<CameraProfile> profiles)
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(_filePath,
            JsonSerializer.Serialize(profiles, new JsonSerializerOptions(TayCamJson.Options) { WriteIndented = true }));
    }
}

/// <summary>Escolha de formato real mais próximo de um alvo (resolução/FPS/HDR).</summary>
public static class FormatSelector
{
    /// <summary>
    /// Formato da lente que melhor atende o alvo: prefere resolução exata e
    /// maxFps suficiente; sem exata, o mais próximo em pixels sem passar do
    /// alvo quando possível. Retorna null se a lente não tem formatos.
    /// </summary>
    public static FormatCapability? Closest(
        LensCapability lens, int targetWidth, int targetHeight, double targetFps, bool hdr)
    {
        if (lens.Formats.Count == 0)
            return null;

        var targetPixels = (long)targetWidth * targetHeight;
        return lens.Formats
            .OrderBy(f => Math.Abs((long)f.Width * f.Height - targetPixels))
            .ThenBy(f => f.MaxFps >= targetFps ? 0 : 1)
            .ThenBy(f => Math.Abs(f.MaxFps - targetFps))
            .ThenBy(f => hdr && f.HdrSupported ? 0 : 1)
            .First();
    }

    /// <summary>Patch que aplica o perfil na lente atual, clampado às capabilities.</summary>
    public static CameraStatePatch PatchForProfile(CameraProfile profile, LensCapability lens)
    {
        var format = Closest(lens, profile.TargetWidth, profile.TargetHeight, profile.TargetFps, profile.HdrEnabled);
        var patch = new CameraStatePatch
        {
            Codec = profile.Codec,
            BitrateBps = Math.Clamp(profile.BitrateBps, TayCamConstants.MinBitrateBps, TayCamConstants.MaxBitrateBps),
            HdrEnabled = profile.HdrEnabled && (format?.HdrSupported ?? false),
            MicrophoneEnabled = profile.MicrophoneEnabled,
        };
        if (format is not null)
        {
            patch.FormatId = format.Id;
            patch.Fps = Math.Clamp(profile.TargetFps, Math.Max(1, format.MinFps), format.MaxFps);
        }
        return patch;
    }
}
