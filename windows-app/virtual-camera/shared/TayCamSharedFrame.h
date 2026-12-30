// TayCamSharedFrame.h — layout único do barramento de frames entre o
// TayCam.exe (único escritor) e o filtro DirectShow TayCamVirtualCamera.dll
// (um leitor por aplicativo consumidor: Discord, Zoom, OBS, navegador...).
//
// Este header é a fonte da verdade do layout. O lado C# espelha exatamente
// as mesmas constantes/offsets em
//   windows-app/TayCam.Core/VirtualCamera/SharedFrameLayout.cs
// e TayCam.Tests valida offsets, tamanhos e magic contra os valores daqui.
// Se mudar qualquer offset, mude os dois lados e suba a versão (v1 -> v2,
// incluindo os nomes do mapping/evento).
//
// Transporte (somente na sessão do usuário, nada sai da máquina):
//   Named file mapping: Local\TayCam.SharedFrame.v1
//   Named event (auto-reset, sinalizado a cada frame novo):
//                       Local\TayCam.FrameReady.v1
//
// Layout da memória (little-endian, x64; header de 256 bytes + payload):
//
//   Offset  Tipo    Campo
//   ------  ------  -----------------------------------------------------
//        0  u32     magic            = 'TCSF' (0x46534354)
//        4  u32     version          = 1
//        8  u32     headerBytes      = 256
//       12  u32     width            largura do frame NV12 (par)
//       16  u32     height           altura do frame NV12 (par)
//       20  u32     fpsNum           fps = fpsNum / fpsDen
//       24  u32     fpsDen
//       28  u32     pixelFormat      = 1 (NV12, BT.709 limited range)
//       32  u64     sequence         sequence-lock (ver abaixo)
//       40  i64     ptsMicroseconds  PTS do frame (relógio do iPhone)
//       48  u32     payloadBytes     = width*height*3/2
//       52  u32     strideY          = width
//       56  u32     strideUV         = width
//       60  u32     reserved0        = 0
//       64  i64     writerHeartbeatQpc  QueryPerformanceCounter do escritor
//       72  u32     writerPid        PID do TayCam.exe
//       76  u32     flags            bit 0 = hasFrame (1 = frame válido)
//       80  u8[176] reserved         = 0
//      256  u8[]    payload          plano Y (strideY*height bytes) seguido
//                                    do plano UV interleaved
//                                    (strideUV*(height/2) bytes), contíguo,
//                                    sem padding entre os planos.
//
// Capacidade: payload máximo 3840x2160 NV12 = 12.441.600 bytes;
// mapping total = 256 + 12.441.600 = 12.441.856 bytes.
//
// Sequence-lock (um escritor, múltiplos leitores, sem mutex):
//   - O escritor grava sequence ímpar, escreve header+payload, aplica
//     barreira de memória e grava sequence par (incremento de 2 por frame),
//     atualiza writerHeartbeatQpc e sinaliza o evento FrameReady.
//   - O leitor lê sequence; se ímpar, tenta de novo. Copia header+payload e
//     relê sequence: se mudou, descarta a cópia e tenta de novo (limitado).
//   - Se o mapping não existir, hasFrame=0 ou o heartbeat estiver velho
//     (> 1 segundo de QPC), o leitor considera "sem sinal" e entrega um
//     quadro de espera gerado localmente — o consumidor nunca trava.
#pragma once

#include <cstdint>

namespace taycam::shared {

inline constexpr wchar_t kMappingName[] = L"Local\\TayCam.SharedFrame.v1";
inline constexpr wchar_t kFrameReadyEventName[] = L"Local\\TayCam.FrameReady.v1";

// CLSID do filtro DirectShow "TayCam" (o mesmo no C#, no registro COM e na
// categoria CLSID_VideoInputDeviceCategory). Não reutilizar para outra coisa.
inline constexpr wchar_t kFilterClsidString[] =
    L"{A122330F-26AD-472E-AA99-F0A54699F7D5}";
inline constexpr wchar_t kFilterFriendlyName[] = L"TayCam";

inline constexpr uint32_t kMagic = 0x46534354u;  // 'TCSF' little-endian
inline constexpr uint32_t kVersion = 1;
inline constexpr uint32_t kHeaderBytes = 256;
inline constexpr uint32_t kPixelFormatNv12 = 1;
inline constexpr uint32_t kFlagHasFrame = 1u << 0;

inline constexpr uint32_t kMaxWidth = 3840;
inline constexpr uint32_t kMaxHeight = 2160;
inline constexpr uint32_t kMaxPayloadBytes = kMaxWidth * kMaxHeight * 3 / 2;
inline constexpr uint32_t kMappingBytes = kHeaderBytes + kMaxPayloadBytes;

// Offsets dos campos do header (bytes a partir do início do mapping).
inline constexpr uint32_t kOffsetMagic = 0;
inline constexpr uint32_t kOffsetVersion = 4;
inline constexpr uint32_t kOffsetHeaderBytes = 8;
inline constexpr uint32_t kOffsetWidth = 12;
inline constexpr uint32_t kOffsetHeight = 16;
inline constexpr uint32_t kOffsetFpsNum = 20;
inline constexpr uint32_t kOffsetFpsDen = 24;
inline constexpr uint32_t kOffsetPixelFormat = 28;
inline constexpr uint32_t kOffsetSequence = 32;
inline constexpr uint32_t kOffsetPtsMicroseconds = 40;
inline constexpr uint32_t kOffsetPayloadBytes = 48;
inline constexpr uint32_t kOffsetStrideY = 52;
inline constexpr uint32_t kOffsetStrideUV = 56;
inline constexpr uint32_t kOffsetReserved0 = 60;
inline constexpr uint32_t kOffsetWriterHeartbeatQpc = 64;
inline constexpr uint32_t kOffsetWriterPid = 72;
inline constexpr uint32_t kOffsetFlags = 76;
inline constexpr uint32_t kOffsetPayload = kHeaderBytes;

// Heartbeat mais velho que isto = escritor parado/fechado = quadro de espera.
inline constexpr double kHeartbeatStaleSeconds = 1.0;

#pragma pack(push, 1)
struct SharedFrameHeader {
    uint32_t magic;
    uint32_t version;
    uint32_t headerBytes;
    uint32_t width;
    uint32_t height;
    uint32_t fpsNum;
    uint32_t fpsDen;
    uint32_t pixelFormat;
    uint64_t sequence;
    int64_t ptsMicroseconds;
    uint32_t payloadBytes;
    uint32_t strideY;
    uint32_t strideUV;
    uint32_t reserved0;
    int64_t writerHeartbeatQpc;
    uint32_t writerPid;
    uint32_t flags;
    uint8_t reserved[176];
};
#pragma pack(pop)

static_assert(sizeof(SharedFrameHeader) == kHeaderBytes,
              "SharedFrameHeader precisa ter exatamente 256 bytes");
static_assert(kMaxPayloadBytes == 12441600u, "3840x2160 NV12 = 12.441.600");
static_assert(kMappingBytes == 12441856u, "256 + payload máximo");

}  // namespace taycam::shared
