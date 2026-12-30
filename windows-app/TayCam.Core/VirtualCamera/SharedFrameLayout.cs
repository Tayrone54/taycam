namespace TayCam.Core.VirtualCamera;

/// <summary>
/// Espelho em C# do layout de memória compartilhada definido em
/// windows-app/virtual-camera/shared/TayCamSharedFrame.h (fonte da verdade).
/// TayCam.Tests valida estes offsets/tamanhos/magic; se mudar um lado, mude
/// o outro e suba a versão (incluindo os nomes do mapping/evento).
///
/// Transporte local, na sessão do usuário: um escritor (TayCam.exe) publica
/// o frame NV12 mais recente; o filtro DirectShow em cada aplicativo
/// consumidor lê com sequence-lock (sequence ímpar = escrevendo,
/// par = frame pronto) e entrega quadro de espera se o heartbeat
/// (QueryPerformanceCounter do escritor) estiver velho (&gt; 1 s).
/// </summary>
public static class SharedFrameLayout
{
    public const string MappingName = @"Local\TayCam.SharedFrame.v1";
    public const string FrameReadyEventName = @"Local\TayCam.FrameReady.v1";

    /// <summary>CLSID do filtro DirectShow "TayCam" (o mesmo no C++ e no registro).</summary>
    public const string FilterClsid = "{A122330F-26AD-472E-AA99-F0A54699F7D5}";
    public const string FilterFriendlyName = "TayCam";

    public const uint Magic = 0x46534354; // 'TCSF' little-endian
    public const uint Version = 1;
    public const int HeaderBytes = 256;
    public const uint PixelFormatNv12 = 1;
    public const uint FlagHasFrame = 1u << 0;

    public const int MaxWidth = 3840;
    public const int MaxHeight = 2160;
    public const int MaxPayloadBytes = MaxWidth * MaxHeight * 3 / 2; // 12.441.600
    public const int MappingBytes = HeaderBytes + MaxPayloadBytes;   // 12.441.856

    // Offsets dos campos do header (bytes a partir do início do mapping).
    public const int OffsetMagic = 0;
    public const int OffsetVersion = 4;
    public const int OffsetHeaderBytes = 8;
    public const int OffsetWidth = 12;
    public const int OffsetHeight = 16;
    public const int OffsetFpsNum = 20;
    public const int OffsetFpsDen = 24;
    public const int OffsetPixelFormat = 28;
    public const int OffsetSequence = 32;
    public const int OffsetPtsMicroseconds = 40;
    public const int OffsetPayloadBytes = 48;
    public const int OffsetStrideY = 52;
    public const int OffsetStrideUV = 56;
    public const int OffsetReserved0 = 60;
    public const int OffsetWriterHeartbeatQpc = 64;
    public const int OffsetWriterPid = 72;
    public const int OffsetFlags = 76;
    public const int OffsetPayload = HeaderBytes;

    /// <summary>Bytes do payload NV12 contíguo (Y + UV interleaved, sem padding).</summary>
    public static int PayloadBytes(int width, int height) => width * height * 3 / 2;

    /// <summary>Dimensões aceitas no barramento: pares, positivas, até 3840x2160.</summary>
    public static bool IsValidSize(int width, int height) =>
        width > 0 && height > 0
        && width % 2 == 0 && height % 2 == 0
        && width <= MaxWidth && height <= MaxHeight;
}
