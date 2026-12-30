using System.IO;
using System.Text.Json;
using TayCam.Core.Models;

namespace TayCam.Windows.Services;

/// <summary>Preferências locais do app (%LOCALAPPDATA%\TayCam\settings.json).</summary>
public sealed class AppSettings
{
    public bool StartMinimizedToTray { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public string LastTransport { get; set; } = "wifi";
    public string LastHost { get; set; } = "";
    public double AudioVolume { get; set; } = 0.8;
    public bool AudioMuted { get; set; }
    /// <summary>Publicar frames na câmera virtual quando ela estiver registrada.</summary>
    public bool VirtualCameraEnabled { get; set; } = true;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TayCam", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), TayCamJson.Options)
                       ?? new AppSettings();
        }
        catch
        {
            // Preferência corrompida não impede o app de abrir.
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(this, new JsonSerializerOptions(TayCamJson.Options) { WriteIndented = true }));
        }
        catch
        {
            // Salvar preferência é best-effort.
        }
    }
}
