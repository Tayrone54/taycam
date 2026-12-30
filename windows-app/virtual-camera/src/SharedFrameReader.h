// Leitor do barramento de frames (memória compartilhada) + conversão para o
// formato negociado com o aplicativo consumidor. Código 100% próprio.
#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <cstdint>
#include <vector>

#include "../shared/TayCamSharedFrame.h"

namespace taycam {

// Um frame NV12 consistente copiado da memória compartilhada (ou vazio).
struct SharedFrame {
    bool hasSignal = false;  // false = entregar quadro de espera
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t fpsNum = 0;
    uint32_t fpsDen = 1;
    int64_t ptsMicroseconds = 0;
    uint64_t sequence = 0;
    std::vector<uint8_t> nv12;  // Y + UV contíguo, strides = width
};

// Abre (e reabre quando o escritor aparece) o mapping/evento nomeados e copia
// frames consistentes via sequence-lock. Nunca bloqueia além das tentativas
// limitadas de cópia: sem escritor ou com heartbeat velho, hasSignal=false.
class SharedFrameReader {
public:
    SharedFrameReader() = default;
    ~SharedFrameReader();
    SharedFrameReader(const SharedFrameReader&) = delete;
    SharedFrameReader& operator=(const SharedFrameReader&) = delete;

    // Evento "frame novo" para a thread de entrega esperar (pode ser nullptr
    // enquanto o TayCam.exe não criou o evento; nesse caso a espera é por
    // timeout e TryOpen é chamado de novo a cada ciclo).
    HANDLE FrameReadyEvent() const { return event_; }

    // Garante mapping/evento abertos se o escritor já os criou. Barato de
    // chamar repetidamente; só faz chamadas ao SO quando algo falta.
    void TryOpen();

    // Copia o frame atual se houver sinal fresco. Retorna false (e
    // frame.hasSignal=false) sem sinal; nunca espera o escritor.
    bool ReadLatest(SharedFrame& frame);

private:
    void CloseMapping();
    bool HeartbeatFresh(int64_t heartbeatQpc) const;

    HANDLE mapping_ = nullptr;
    HANDLE event_ = nullptr;
    const uint8_t* view_ = nullptr;
    int64_t qpcFrequency_ = 0;
};

// Escala (bilinear, preservando o aspecto com barras) um frame NV12 para
// dstWidth x dstHeight NV12 contíguo. dst precisa ter dstWidth*dstHeight*3/2.
void ScaleNv12(const uint8_t* src, uint32_t srcWidth, uint32_t srcHeight,
               uint8_t* dst, uint32_t dstWidth, uint32_t dstHeight);

// Converte NV12 (BT.709 limited range) para RGB32 bottom-up (o layout que o
// DirectShow espera com biHeight positivo): linhas gravadas de baixo para
// cima, bytes B,G,R,X por pixel. dst precisa ter width*height*4 bytes.
void ConvertNv12ToRgb32BottomUp(const uint8_t* nv12, uint32_t width,
                                uint32_t height, uint8_t* dst);

// Gera o quadro de espera NV12 (fundo escuro + "TAYCAM / AGUARDANDO IPHONE"
// em fonte bitmap 5x7 própria desenhada no plano Y).
void GenerateWaitingFrameNv12(uint8_t* dst, uint32_t width, uint32_t height);

}  // namespace taycam
