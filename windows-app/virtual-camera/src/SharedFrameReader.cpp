#include "SharedFrameReader.h"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace taycam {
namespace {

using namespace shared;

template <typename T>
T ReadField(const uint8_t* base, uint32_t offset) {
    T value;
    std::memcpy(&value, base + offset, sizeof(T));
    return value;
}

// Leitura volátil da sequence com barreira: é o coração do sequence-lock.
uint64_t ReadSequence(const uint8_t* base) {
    const volatile uint64_t* ptr =
        reinterpret_cast<const volatile uint64_t*>(base + kOffsetSequence);
    const uint64_t value = *ptr;
    MemoryBarrier();
    return value;
}

int64_t QpcNow() {
    LARGE_INTEGER counter;
    QueryPerformanceCounter(&counter);
    return counter.QuadPart;
}

uint8_t ClampByte(int value) {
    return static_cast<uint8_t>(std::clamp(value, 0, 255));
}

// Escala bilinear de um plano com amostras de bytesPerSample bytes, gravando
// no retângulo (dstX,dstY,dstRectW,dstRectH) de um plano destino com stride
// dstStride (em bytes). Usado para Y (1 byte) e UV (2 bytes por amostra).
void ScalePlaneBilinear(const uint8_t* src, uint32_t srcW, uint32_t srcH,
                        uint32_t bytesPerSample, uint8_t* dst,
                        uint32_t dstStrideBytes, uint32_t dstX, uint32_t dstY,
                        uint32_t dstRectW, uint32_t dstRectH) {
    if (srcW == 0 || srcH == 0 || dstRectW == 0 || dstRectH == 0)
        return;
    const uint32_t srcStrideBytes = srcW * bytesPerSample;

    // Índices/pesos horizontais pré-calculados (o loop interno fica simples).
    std::vector<uint32_t> x0(dstRectW), x1(dstRectW);
    std::vector<uint32_t> xWeight(dstRectW);  // 0..256
    for (uint32_t dx = 0; dx < dstRectW; ++dx) {
        const double sx = (dx + 0.5) * static_cast<double>(srcW) / dstRectW - 0.5;
        const double clamped = std::clamp(sx, 0.0, static_cast<double>(srcW - 1));
        const uint32_t ix = static_cast<uint32_t>(clamped);
        x0[dx] = ix;
        x1[dx] = std::min(ix + 1, srcW - 1);
        xWeight[dx] = static_cast<uint32_t>((clamped - ix) * 256.0 + 0.5);
    }

    for (uint32_t dy = 0; dy < dstRectH; ++dy) {
        const double sy = (dy + 0.5) * static_cast<double>(srcH) / dstRectH - 0.5;
        const double clampedY = std::clamp(sy, 0.0, static_cast<double>(srcH - 1));
        const uint32_t iy = static_cast<uint32_t>(clampedY);
        const uint32_t iy1 = std::min(iy + 1, srcH - 1);
        const uint32_t yWeight =
            static_cast<uint32_t>((clampedY - iy) * 256.0 + 0.5);
        const uint8_t* row0 = src + static_cast<size_t>(iy) * srcStrideBytes;
        const uint8_t* row1 = src + static_cast<size_t>(iy1) * srcStrideBytes;
        uint8_t* dstRow = dst + static_cast<size_t>(dstY + dy) * dstStrideBytes +
                          static_cast<size_t>(dstX) * bytesPerSample;
        for (uint32_t dx = 0; dx < dstRectW; ++dx) {
            const uint32_t wx = xWeight[dx];
            const uint32_t wy = yWeight;
            const uint8_t* p00 = row0 + static_cast<size_t>(x0[dx]) * bytesPerSample;
            const uint8_t* p10 = row0 + static_cast<size_t>(x1[dx]) * bytesPerSample;
            const uint8_t* p01 = row1 + static_cast<size_t>(x0[dx]) * bytesPerSample;
            const uint8_t* p11 = row1 + static_cast<size_t>(x1[dx]) * bytesPerSample;
            uint8_t* out = dstRow + static_cast<size_t>(dx) * bytesPerSample;
            for (uint32_t b = 0; b < bytesPerSample; ++b) {
                const uint32_t top = p00[b] * (256 - wx) + p10[b] * wx;
                const uint32_t bottom = p01[b] * (256 - wx) + p11[b] * wx;
                out[b] = static_cast<uint8_t>(
                    (top * (256 - wy) + bottom * wy + 32768) >> 16);
            }
        }
    }
}

// Fonte bitmap 5x7 própria (só as letras do quadro de espera). Cada linha é
// uma string de 5 caracteres; '#' = pixel aceso.
struct Glyph {
    char letter;
    const char* rows[7];
};
constexpr Glyph kGlyphs[] = {
    {'A', {".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"}},
    {'C', {".####", "#....", "#....", "#....", "#....", "#....", ".####"}},
    {'D', {"####.", "#...#", "#...#", "#...#", "#...#", "#...#", "####."}},
    {'E', {"#####", "#....", "#....", "####.", "#....", "#....", "#####"}},
    {'G', {".####", "#....", "#....", "#.###", "#...#", "#...#", ".###."}},
    {'H', {"#...#", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"}},
    {'I', {"#####", "..#..", "..#..", "..#..", "..#..", "..#..", "#####"}},
    {'M', {"#...#", "##.##", "#.#.#", "#.#.#", "#...#", "#...#", "#...#"}},
    {'N', {"#...#", "##..#", "#.#.#", "#..##", "#...#", "#...#", "#...#"}},
    {'O', {".###.", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."}},
    {'P', {"####.", "#...#", "#...#", "####.", "#....", "#....", "#...."}},
    {'R', {"####.", "#...#", "#...#", "####.", "#.#..", "#..#.", "#...#"}},
    {'T', {"#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#.."}},
    {'U', {"#...#", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."}},
    {'Y', {"#...#", "#...#", ".#.#.", "..#..", "..#..", "..#..", "..#.."}},
    {' ', {".....", ".....", ".....", ".....", ".....", ".....", "....."}},
};

const Glyph* FindGlyph(char letter) {
    for (const Glyph& glyph : kGlyphs) {
        if (glyph.letter == letter)
            return &glyph;
    }
    return nullptr;
}

// Desenha texto centrado horizontalmente no plano Y (valor de luma dado).
void DrawTextCenteredY(uint8_t* yPlane, uint32_t width, uint32_t height,
                       const char* text, uint32_t scale, int32_t centerY,
                       uint8_t luma) {
    const size_t length = std::strlen(text);
    if (length == 0 || scale == 0)
        return;
    const uint32_t charAdvance = 6 * scale;  // 5 de glifo + 1 de respiro
    const uint32_t textWidth = static_cast<uint32_t>(length) * charAdvance - scale;
    const uint32_t textHeight = 7 * scale;
    int32_t startX = (static_cast<int32_t>(width) - static_cast<int32_t>(textWidth)) / 2;
    int32_t startY = centerY - static_cast<int32_t>(textHeight) / 2;
    for (size_t i = 0; i < length; ++i) {
        const Glyph* glyph = FindGlyph(text[i]);
        if (glyph == nullptr)
            continue;
        const int32_t glyphX = startX + static_cast<int32_t>(i * charAdvance);
        for (int row = 0; row < 7; ++row) {
            for (int col = 0; col < 5; ++col) {
                if (glyph->rows[row][col] != '#')
                    continue;
                for (uint32_t dy = 0; dy < scale; ++dy) {
                    const int32_t y = startY + row * static_cast<int32_t>(scale) +
                                      static_cast<int32_t>(dy);
                    if (y < 0 || y >= static_cast<int32_t>(height))
                        continue;
                    uint8_t* line = yPlane + static_cast<size_t>(y) * width;
                    for (uint32_t dx = 0; dx < scale; ++dx) {
                        const int32_t x = glyphX + col * static_cast<int32_t>(scale) +
                                          static_cast<int32_t>(dx);
                        if (x >= 0 && x < static_cast<int32_t>(width))
                            line[x] = luma;
                    }
                }
            }
        }
    }
}

}  // namespace

SharedFrameReader::~SharedFrameReader() {
    CloseMapping();
    if (event_ != nullptr)
        CloseHandle(event_);
}

void SharedFrameReader::CloseMapping() {
    if (view_ != nullptr) {
        UnmapViewOfFile(view_);
        view_ = nullptr;
    }
    if (mapping_ != nullptr) {
        CloseHandle(mapping_);
        mapping_ = nullptr;
    }
}

void SharedFrameReader::TryOpen() {
    if (qpcFrequency_ == 0) {
        LARGE_INTEGER frequency;
        if (QueryPerformanceFrequency(&frequency))
            qpcFrequency_ = frequency.QuadPart;
    }
    if (mapping_ == nullptr) {
        mapping_ = OpenFileMappingW(FILE_MAP_READ, FALSE, kMappingName);
        if (mapping_ != nullptr) {
            view_ = static_cast<const uint8_t*>(
                MapViewOfFile(mapping_, FILE_MAP_READ, 0, 0, kMappingBytes));
            if (view_ == nullptr)
                CloseMapping();
        }
    }
    if (event_ == nullptr)
        event_ = OpenEventW(SYNCHRONIZE, FALSE, kFrameReadyEventName);
}

bool SharedFrameReader::HeartbeatFresh(int64_t heartbeatQpc) const {
    if (heartbeatQpc <= 0 || qpcFrequency_ <= 0)
        return false;
    const double ageSeconds =
        static_cast<double>(QpcNow() - heartbeatQpc) / qpcFrequency_;
    return ageSeconds >= 0.0 && ageSeconds <= kHeartbeatStaleSeconds;
}

bool SharedFrameReader::ReadLatest(SharedFrame& frame) {
    frame.hasSignal = false;
    TryOpen();
    if (view_ == nullptr)
        return false;

    // Cópia consistente via sequence-lock, com tentativas limitadas para
    // nunca travar o aplicativo consumidor se o escritor estiver no meio
    // de uma escrita longa (frame 4K) ou tiver morrido escrevendo.
    for (int attempt = 0; attempt < 16; ++attempt) {
        const uint64_t sequenceBefore = ReadSequence(view_);
        if ((sequenceBefore & 1u) != 0) {
            // Escritor no meio da escrita: cede a CPU e tenta de novo.
            SwitchToThread();
            continue;
        }

        const uint32_t magic = ReadField<uint32_t>(view_, kOffsetMagic);
        const uint32_t version = ReadField<uint32_t>(view_, kOffsetVersion);
        const uint32_t width = ReadField<uint32_t>(view_, kOffsetWidth);
        const uint32_t height = ReadField<uint32_t>(view_, kOffsetHeight);
        const uint32_t fpsNum = ReadField<uint32_t>(view_, kOffsetFpsNum);
        const uint32_t fpsDen = ReadField<uint32_t>(view_, kOffsetFpsDen);
        const uint32_t pixelFormat =
            ReadField<uint32_t>(view_, kOffsetPixelFormat);
        const int64_t pts = ReadField<int64_t>(view_, kOffsetPtsMicroseconds);
        const uint32_t payloadBytes =
            ReadField<uint32_t>(view_, kOffsetPayloadBytes);
        const uint32_t strideY = ReadField<uint32_t>(view_, kOffsetStrideY);
        const uint32_t strideUV = ReadField<uint32_t>(view_, kOffsetStrideUV);
        const int64_t heartbeat =
            ReadField<int64_t>(view_, kOffsetWriterHeartbeatQpc);
        const uint32_t flags = ReadField<uint32_t>(view_, kOffsetFlags);

        const bool headerSane =
            magic == kMagic && version == kVersion &&
            pixelFormat == kPixelFormatNv12 && (flags & kFlagHasFrame) != 0 &&
            width >= 2 && height >= 2 && width <= kMaxWidth &&
            height <= kMaxHeight && (width % 2) == 0 && (height % 2) == 0 &&
            strideY == width && strideUV == width &&
            payloadBytes == width * height * 3 / 2 &&
            payloadBytes <= kMaxPayloadBytes;
        if (!headerSane)
            return false;
        if (!HeartbeatFresh(heartbeat))
            return false;

        frame.nv12.resize(payloadBytes);
        std::memcpy(frame.nv12.data(), view_ + kOffsetPayload, payloadBytes);
        MemoryBarrier();
        const uint64_t sequenceAfter = ReadSequence(view_);
        if (sequenceAfter != sequenceBefore)
            continue;  // escritor trocou o frame no meio: copia de novo

        frame.hasSignal = true;
        frame.width = width;
        frame.height = height;
        frame.fpsNum = fpsNum;
        frame.fpsDen = fpsDen == 0 ? 1 : fpsDen;
        frame.ptsMicroseconds = pts;
        frame.sequence = sequenceBefore;
        return true;
    }
    return false;
}

void ScaleNv12(const uint8_t* src, uint32_t srcWidth, uint32_t srcHeight,
               uint8_t* dst, uint32_t dstWidth, uint32_t dstHeight) {
    const size_t dstYBytes = static_cast<size_t>(dstWidth) * dstHeight;
    const size_t dstUvBytes = dstYBytes / 2;

    if (srcWidth == dstWidth && srcHeight == dstHeight) {
        std::memcpy(dst, src, dstYBytes + dstUvBytes);
        return;
    }

    // Fundo das barras: preto limitado (Y=16, UV neutro=128).
    std::memset(dst, 16, dstYBytes);
    std::memset(dst + dstYBytes, 128, dstUvBytes);

    // Retângulo destino preservando o aspecto da fonte (dimensões pares).
    const double scale = std::min(static_cast<double>(dstWidth) / srcWidth,
                                  static_cast<double>(dstHeight) / srcHeight);
    uint32_t rectW = static_cast<uint32_t>(srcWidth * scale);
    uint32_t rectH = static_cast<uint32_t>(srcHeight * scale);
    rectW = std::max(2u, rectW & ~1u);
    rectH = std::max(2u, rectH & ~1u);
    rectW = std::min(rectW, dstWidth);
    rectH = std::min(rectH, dstHeight);
    const uint32_t rectX = ((dstWidth - rectW) / 2) & ~1u;
    const uint32_t rectY = ((dstHeight - rectH) / 2) & ~1u;

    ScalePlaneBilinear(src, srcWidth, srcHeight, 1, dst, dstWidth, rectX,
                       rectY, rectW, rectH);
    ScalePlaneBilinear(src + static_cast<size_t>(srcWidth) * srcHeight,
                       srcWidth / 2, srcHeight / 2, 2, dst + dstYBytes,
                       dstWidth, rectX / 2, rectY / 2, rectW / 2, rectH / 2);
}

void ConvertNv12ToRgb32BottomUp(const uint8_t* nv12, uint32_t width,
                                uint32_t height, uint8_t* dst) {
    const uint8_t* yPlane = nv12;
    const uint8_t* uvPlane = nv12 + static_cast<size_t>(width) * height;
    // BT.709 limited range em ponto fixo (coeficientes x256):
    //   Y' = 1.164*(Y-16); R = Y' + 1.793*(V-128)
    //   G = Y' - 0.213*(U-128) - 0.533*(V-128); B = Y' + 2.115*(U-128)
    for (uint32_t y = 0; y < height; ++y) {
        const uint8_t* yRow = yPlane + static_cast<size_t>(y) * width;
        const uint8_t* uvRow = uvPlane + static_cast<size_t>(y / 2) * width;
        // Bottom-up: a primeira linha da imagem vai para o fim do buffer.
        uint8_t* dstRow =
            dst + static_cast<size_t>(height - 1 - y) * width * 4;
        for (uint32_t x = 0; x < width; ++x) {
            const int yy = (static_cast<int>(yRow[x]) - 16) * 298;
            const int u = static_cast<int>(uvRow[(x & ~1u)]) - 128;
            const int v = static_cast<int>(uvRow[(x & ~1u) + 1]) - 128;
            uint8_t* pixel = dstRow + static_cast<size_t>(x) * 4;
            pixel[0] = ClampByte((yy + 541 * u + 128) >> 8);              // B
            pixel[1] = ClampByte((yy - 55 * u - 136 * v + 128) >> 8);     // G
            pixel[2] = ClampByte((yy + 459 * v + 128) >> 8);              // R
            pixel[3] = 255;
        }
    }
}

void GenerateWaitingFrameNv12(uint8_t* dst, uint32_t width, uint32_t height) {
    const size_t yBytes = static_cast<size_t>(width) * height;
    std::memset(dst, 24, yBytes);            // fundo escuro (luma limitado)
    std::memset(dst + yBytes, 128, yBytes / 2);  // croma neutro

    const uint32_t titleScale = std::max(2u, width / 160);
    const uint32_t subtitleScale = std::max(1u, width / 320);
    const int32_t centerY = static_cast<int32_t>(height) / 2;
    DrawTextCenteredY(dst, width, height, "TAYCAM", titleScale,
                      centerY - static_cast<int32_t>(8 * subtitleScale), 235);
    DrawTextCenteredY(dst, width, height, "AGUARDANDO IPHONE", subtitleScale,
                      centerY + static_cast<int32_t>(8 * titleScale), 180);
}

}  // namespace taycam
