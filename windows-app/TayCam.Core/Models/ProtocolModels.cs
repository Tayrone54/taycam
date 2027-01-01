using System.Text.Json;
using System.Text.Json.Serialization;

namespace TayCam.Core.Models;

/// <summary>Constantes do protocolo TayCam v1 (protocol/PROTOCOL.md).</summary>
public static class TayCamConstants
{
    public const int ProtocolVersion = 1;
    public const string AppVersion = "0.1.2";
    public const int IPhoneTcpPort = 27016;
    public const int UsbmuxdPort = 27015;
    public const string BonjourServiceType = "_taycam._tcp";
    public const int MaxPayloadLength = 16 * 1024 * 1024;
    public const int MinBitrateBps = 4_000_000;
    public const int MaxBitrateBps = 40_000_000;
}

public static class TayCamJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Campos desconhecidos são ignorados (compatibilidade futura).
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    public static byte[] Serialize<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json) =>
        JsonSerializer.Deserialize<T>(utf8Json, Options);
}

/// <summary>Estado completo e autoritativo vindo do iPhone (STATE).</summary>
public sealed class CameraState
{
    public ulong Revision { get; set; }
    public bool Streaming { get; set; } = true;
    public string LensId { get; set; } = "";
    public string FormatId { get; set; } = "";
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public double Fps { get; set; } = 30;
    public string Codec { get; set; } = "h264"; // h264 | hevc
    public int BitrateBps { get; set; } = 12_000_000;
    public double Zoom { get; set; } = 1.0;
    public string FocusMode { get; set; } = "auto"; // auto | locked | manual
    public double LensPosition { get; set; } = 0.5;
    public string ExposureMode { get; set; } = "auto"; // auto | locked | custom
    public double Iso { get; set; } = 100;
    public double ShutterSeconds { get; set; } = 1.0 / 120.0;
    public string WhiteBalanceMode { get; set; } = "auto"; // auto | locked | manual
    public double WhiteBalanceTemperature { get; set; } = 5200;
    public double WhiteBalanceTint { get; set; }
    public string Stabilization { get; set; } = "standard"; // off | standard | cinematic
    public bool TorchEnabled { get; set; }
    public double TorchLevel { get; set; } = 0.5;
    public int RotationDegrees { get; set; }
    public bool Mirrored { get; set; }
    public bool HdrEnabled { get; set; }
    public bool MicrophoneEnabled { get; set; }
    public ulong DroppedFrames { get; set; }
}

/// <summary>Patch parcial de um COMMAND. Só campos não-nulos são enviados.</summary>
public sealed class CameraStatePatch
{
    public bool? Streaming { get; set; }
    public string? LensId { get; set; }
    public string? FormatId { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public double? Fps { get; set; }
    public string? Codec { get; set; }
    public int? BitrateBps { get; set; }
    public double? Zoom { get; set; }
    public string? FocusMode { get; set; }
    public double? LensPosition { get; set; }
    public string? ExposureMode { get; set; }
    public double? Iso { get; set; }
    public double? ShutterSeconds { get; set; }
    public string? WhiteBalanceMode { get; set; }
    public double? WhiteBalanceTemperature { get; set; }
    public double? WhiteBalanceTint { get; set; }
    public string? Stabilization { get; set; }
    public bool? TorchEnabled { get; set; }
    public double? TorchLevel { get; set; }
    public int? RotationDegrees { get; set; }
    public bool? Mirrored { get; set; }
    public bool? HdrEnabled { get; set; }
    public bool? MicrophoneEnabled { get; set; }

    /// <summary>Sobrepõe os campos definidos de <paramref name="other"/> neste patch.</summary>
    public void MergeFrom(CameraStatePatch other)
    {
        Streaming = other.Streaming ?? Streaming;
        LensId = other.LensId ?? LensId;
        FormatId = other.FormatId ?? FormatId;
        Width = other.Width ?? Width;
        Height = other.Height ?? Height;
        Fps = other.Fps ?? Fps;
        Codec = other.Codec ?? Codec;
        BitrateBps = other.BitrateBps ?? BitrateBps;
        Zoom = other.Zoom ?? Zoom;
        FocusMode = other.FocusMode ?? FocusMode;
        LensPosition = other.LensPosition ?? LensPosition;
        ExposureMode = other.ExposureMode ?? ExposureMode;
        Iso = other.Iso ?? Iso;
        ShutterSeconds = other.ShutterSeconds ?? ShutterSeconds;
        WhiteBalanceMode = other.WhiteBalanceMode ?? WhiteBalanceMode;
        WhiteBalanceTemperature = other.WhiteBalanceTemperature ?? WhiteBalanceTemperature;
        WhiteBalanceTint = other.WhiteBalanceTint ?? WhiteBalanceTint;
        Stabilization = other.Stabilization ?? Stabilization;
        TorchEnabled = other.TorchEnabled ?? TorchEnabled;
        TorchLevel = other.TorchLevel ?? TorchLevel;
        RotationDegrees = other.RotationDegrees ?? RotationDegrees;
        Mirrored = other.Mirrored ?? Mirrored;
        HdrEnabled = other.HdrEnabled ?? HdrEnabled;
        MicrophoneEnabled = other.MicrophoneEnabled ?? MicrophoneEnabled;
    }
}

public sealed class FormatCapability
{
    public string Id { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public double MinFps { get; set; }
    public double MaxFps { get; set; }
    public bool HdrSupported { get; set; }
    public double FieldOfView { get; set; }
    public string PixelFormat { get; set; } = "";

    public string ResolutionLabel => $"{Width}×{Height}";
    public override string ToString() => $"{ResolutionLabel} até {MaxFps:0} fps";
}

public sealed class LensCapability
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Position { get; set; } = ""; // back | front | unspecified
    public string Kind { get; set; } = ""; // ultraWide | wide | telephoto | trueDepth | other
    public bool HasTorch { get; set; }
    public double MinZoom { get; set; } = 1;
    public double MaxZoom { get; set; } = 1;
    public double MinIso { get; set; }
    public double MaxIso { get; set; }
    public double MinExposureSeconds { get; set; }
    public double MaxExposureSeconds { get; set; }
    public bool SupportsFocusLock { get; set; }
    public bool SupportsManualFocus { get; set; }
    public bool SupportsWhiteBalanceLock { get; set; }
    public bool SupportsManualWhiteBalance { get; set; }
    public List<string> StabilizationModes { get; set; } = new();
    public List<FormatCapability> Formats { get; set; } = new();

    public override string ToString() => Name;
}

public sealed class Capabilities
{
    public List<LensCapability> Lenses { get; set; } = new();
}

public sealed class DeviceInfo
{
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public string SystemVersion { get; set; } = "";
}

public sealed class HelloWindows
{
    public int ProtocolVersion { get; set; } = TayCamConstants.ProtocolVersion;
    public string AppVersion { get; set; } = TayCamConstants.AppVersion;
    public string Transport { get; set; } = "wifi"; // wifi | usb
    public string PairingCode { get; set; } = "";
}

public sealed class HelloIos
{
    public int ProtocolVersion { get; set; }
    public string AppVersion { get; set; } = "";
    public DeviceInfo Device { get; set; } = new();
    public Capabilities Capabilities { get; set; } = new();
    public CameraState State { get; set; } = new();
}

public sealed class CommandMessage
{
    public string CommandId { get; set; } = "";
    public string Origin { get; set; } = "windows";
    public CameraStatePatch Patch { get; set; } = new();
}

public sealed class AckMessage
{
    public string CommandId { get; set; } = "";
    public ulong Revision { get; set; }
    public bool Accepted { get; set; }
}

public sealed class ErrorMessage
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
    public string? CommandId { get; set; }
}

public sealed class VideoConfigMessage
{
    public string Codec { get; set; } = "h264";
    public int Width { get; set; }
    public int Height { get; set; }
    public double Fps { get; set; }
    public int BitrateBps { get; set; }
    public int RotationDegrees { get; set; }
    public bool Mirrored { get; set; }
    public bool HdrEnabled { get; set; }
    public string FormatId { get; set; } = "";
    /// <summary>SPS/PPS (H.264) ou VPS/SPS/PPS (HEVC), sem start codes, base64.</summary>
    public List<string> ParameterSets { get; set; } = new();
}

public sealed class AudioConfigMessage
{
    public string Encoding { get; set; } = "pcm_s16le";
    public int SampleRate { get; set; } = 48000;
    public int Channels { get; set; } = 1;
    public int BitsPerSample { get; set; } = 16;
}

public sealed class PingMessage
{
    public long SentAtMicroseconds { get; set; }
}

public sealed class ByeMessage
{
    public string? Reason { get; set; }
}
