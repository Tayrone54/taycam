// TayCamVirtualCamera.dll — filtro DirectShow de captura "TayCam".
//
// Código 100% próprio (sem BaseClasses): implementa manualmente IBaseFilter,
// IPin (saída), IAMStreamConfig, IKsPropertySet (categoria do pin),
// IEnumPins e IEnumMediaTypes. O frame vem da memória compartilhada que o
// TayCam.exe publica (shared/TayCamSharedFrame.h); sem sinal fresco, entrega
// um quadro de espera gerado localmente para o grafo nunca travar.
//
// Registro (DllRegisterServer, chamado elevado pelo TayCam.exe):
//   HKCR\CLSID\{A122330F-26AD-472E-AA99-F0A54699F7D5}\InprocServer32
//   + categoria CLSID_VideoInputDeviceCategory via IFilterMapper2, pin de
//     saída PIN_CATEGORY_CAPTURE, nome amigável "TayCam".
// É isso que faz "TayCam" aparecer como webcam no Discord/Zoom/Meet/
// Chrome/Edge/Teams/OBS (todos enumeram dispositivos DirectShow de captura).

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <objbase.h>
#include <dshow.h>
#include <strmif.h>
#include <dvdmedia.h>  // VIDEOINFOHEADER2 (FORMAT_VideoInfo2)
#include <uuids.h>
#include <ks.h>
#include <ksmedia.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "../shared/TayCamSharedFrame.h"
#include "SharedFrameReader.h"

namespace {

// CLSID do filtro (o mesmo de shared/TayCamSharedFrame.h e do C#).
// {A122330F-26AD-472E-AA99-F0A54699F7D5}
constexpr GUID kClsidTayCamFilter = {
    0xA122330F, 0x26AD, 0x472E,
    {0xAA, 0x99, 0xF0, 0xA5, 0x46, 0x99, 0xF7, 0xD5}};

// Códigos VFW_E_* usados (valores oficiais do DirectShow; definidos aqui
// para não depender de qual header os expõe em cada versão do SDK).
constexpr HRESULT kVfwEAlreadyConnected = 0x80040204L;
constexpr HRESULT kVfwEInvalidDirection = 0x80040208L;
constexpr HRESULT kVfwENotConnected = 0x80040209L;
constexpr HRESULT kVfwENoAllocator = 0x8004020AL;
constexpr HRESULT kVfwECannotConnect = 0x80040217L;
constexpr HRESULT kVfwETypeNotAccepted = 0x80040221L;
constexpr HRESULT kVfwEWrongState = 0x8004021EL;
constexpr HRESULT kVfwENoClock = 0x80040213L;

HINSTANCE g_instance = nullptr;
std::atomic<long> g_objectCount{0};
std::atomic<long> g_lockCount{0};

// Log diagnóstico limitado em %LOCALAPPDATA%\TayCam\virtual-camera.log:
// formato negociado, allocator, falhas de GetBuffer/Receive e primeiro
// frame. Sem ele, um consumidor mostrando verde/preto é indiagnosticável.
void LogDiag(const char* format, ...) {
    static std::mutex logMutex;
    std::lock_guard<std::mutex> lock(logMutex);
    WCHAR localAppData[MAX_PATH];
    if (GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH) == 0)
        return;
    WCHAR dir[MAX_PATH];
    wsprintfW(dir, L"%s\\TayCam", localAppData);
    CreateDirectoryW(dir, nullptr);
    WCHAR path[MAX_PATH];
    wsprintfW(path, L"%s\\virtual-camera.log", dir);
    FILE* file = nullptr;
    if (_wfopen_s(&file, path, L"a") != 0 || file == nullptr)
        return;
    SYSTEMTIME now;
    GetLocalTime(&now);
    std::fprintf(file, "[%02d:%02d:%02d.%03d] ", now.wHour, now.wMinute,
                 now.wSecond, now.wMilliseconds);
    va_list args;
    va_start(args, format);
    std::vfprintf(file, format, args);
    va_end(args);
    std::fputc('\n', file);
    std::fclose(file);
}

// Formatos negociáveis reais: NV12 e RGB32 em 4 resoluções x 60/30 fps.
// A ordem importa: é a ordem de EnumMediaTypes/GetStreamCaps e a tentativa
// de Connect sem tipo proposto. 1080p60 NV12 primeiro (melhor padrão para
// chamadas); 4K continua disponível para quem pedir explicitamente.
struct FormatSpec {
    bool rgb32;
    LONG width;
    LONG height;
    LONG fps;
};
constexpr FormatSpec kFormats[] = {
    {false, 1920, 1080, 60}, {false, 1920, 1080, 30},
    {false, 1280, 720, 60},  {false, 1280, 720, 30},
    {false, 2560, 1440, 60}, {false, 2560, 1440, 30},
    {false, 3840, 2160, 60}, {false, 3840, 2160, 30},
    {true, 1920, 1080, 60},  {true, 1920, 1080, 30},
    {true, 1280, 720, 60},   {true, 1280, 720, 30},
    {true, 2560, 1440, 60},  {true, 2560, 1440, 30},
    {true, 3840, 2160, 60},  {true, 3840, 2160, 30},
};
constexpr int kFormatCount = static_cast<int>(sizeof(kFormats) / sizeof(kFormats[0]));

LONG SampleSizeBytes(const FormatSpec& format) {
    const LONGLONG pixels = static_cast<LONGLONG>(format.width) * format.height;
    return static_cast<LONG>(format.rgb32 ? pixels * 4 : pixels * 3 / 2);
}

REFERENCE_TIME AvgTimePerFrame(LONG fps) {
    return (10000000LL + fps / 2) / fps;  // unidades de 100 ns
}

void FreeMediaType(AM_MEDIA_TYPE& mediaType) {
    if (mediaType.cbFormat != 0 && mediaType.pbFormat != nullptr)
        CoTaskMemFree(mediaType.pbFormat);
    if (mediaType.pUnk != nullptr)
        mediaType.pUnk->Release();
    std::memset(&mediaType, 0, sizeof(mediaType));
}

HRESULT CopyMediaType(AM_MEDIA_TYPE* destination, const AM_MEDIA_TYPE& source) {
    *destination = source;
    destination->pbFormat = nullptr;
    destination->pUnk = nullptr;
    if (source.cbFormat != 0 && source.pbFormat != nullptr) {
        destination->pbFormat =
            static_cast<BYTE*>(CoTaskMemAlloc(source.cbFormat));
        if (destination->pbFormat == nullptr)
            return E_OUTOFMEMORY;
        std::memcpy(destination->pbFormat, source.pbFormat, source.cbFormat);
    }
    if (source.pUnk != nullptr) {
        destination->pUnk = source.pUnk;
        destination->pUnk->AddRef();
    }
    return S_OK;
}

HRESULT BuildMediaType(const FormatSpec& format, AM_MEDIA_TYPE* mediaType) {
    std::memset(mediaType, 0, sizeof(*mediaType));
    mediaType->majortype = MEDIATYPE_Video;
    mediaType->subtype = format.rgb32 ? MEDIASUBTYPE_RGB32 : MEDIASUBTYPE_NV12;
    mediaType->bFixedSizeSamples = TRUE;
    mediaType->bTemporalCompression = FALSE;
    mediaType->lSampleSize = SampleSizeBytes(format);
    mediaType->formattype = FORMAT_VideoInfo;
    mediaType->cbFormat = sizeof(VIDEOINFOHEADER);
    mediaType->pbFormat =
        static_cast<BYTE*>(CoTaskMemAlloc(sizeof(VIDEOINFOHEADER)));
    if (mediaType->pbFormat == nullptr)
        return E_OUTOFMEMORY;
    auto* info = reinterpret_cast<VIDEOINFOHEADER*>(mediaType->pbFormat);
    std::memset(info, 0, sizeof(*info));
    info->rcSource = {0, 0, format.width, format.height};
    info->rcTarget = info->rcSource;
    const LONGLONG bitRate =
        static_cast<LONGLONG>(mediaType->lSampleSize) * format.fps * 8;
    info->dwBitRate = bitRate > 0xFFFFFFFFLL
                          ? 0xFFFFFFFFu
                          : static_cast<DWORD>(bitRate);
    info->dwBitErrorRate = 0;
    info->AvgTimePerFrame = AvgTimePerFrame(format.fps);
    BITMAPINFOHEADER& bitmap = info->bmiHeader;
    bitmap.biSize = sizeof(BITMAPINFOHEADER);
    bitmap.biWidth = format.width;
    // RGB32 bottom-up (biHeight positivo) é o layout clássico do DirectShow;
    // a conversão grava as linhas invertidas. NV12: biHeight = altura.
    bitmap.biHeight = format.height;
    bitmap.biPlanes = 1;
    bitmap.biBitCount = format.rgb32 ? 32 : 12;
    bitmap.biCompression =
        format.rgb32 ? BI_RGB : MAKEFOURCC('N', 'V', '1', '2');
    bitmap.biSizeImage = static_cast<DWORD>(mediaType->lSampleSize);
    return S_OK;
}

// Casa um AM_MEDIA_TYPE proposto com um formato real nosso. Flexível no
// que os consumidores variam: FORMAT_VideoInfo ou VideoInfo2, biHeight
// com sinal, AvgTimePerFrame 0 ou de outro fps (ex.: OBS pede 30 fps num
// cap de 60) — escolhe o fps mais próximo do mesmo subtype/resolução em
// vez de recusar e deixar o grafo sem formato acordado.
int MatchFormat(const AM_MEDIA_TYPE* mediaType) {
    if (mediaType == nullptr || mediaType->majortype != MEDIATYPE_Video ||
        mediaType->pbFormat == nullptr)
        return -1;
    const bool rgb32 = mediaType->subtype == MEDIASUBTYPE_RGB32;
    if (!rgb32 && mediaType->subtype != MEDIASUBTYPE_NV12)
        return -1;
    LONG width = 0;
    LONG height = 0;
    REFERENCE_TIME avgTime = 0;
    if (mediaType->formattype == FORMAT_VideoInfo &&
        mediaType->cbFormat >= sizeof(VIDEOINFOHEADER)) {
        const auto* info =
            reinterpret_cast<const VIDEOINFOHEADER*>(mediaType->pbFormat);
        width = info->bmiHeader.biWidth;
        height = info->bmiHeader.biHeight;
        avgTime = info->AvgTimePerFrame;
    } else if (mediaType->formattype == FORMAT_VideoInfo2 &&
               mediaType->cbFormat >= sizeof(VIDEOINFOHEADER2)) {
        const auto* info =
            reinterpret_cast<const VIDEOINFOHEADER2*>(mediaType->pbFormat);
        width = info->bmiHeader.biWidth;
        height = info->bmiHeader.biHeight;
        avgTime = info->AvgTimePerFrame;
    } else {
        return -1;
    }
    if (height < 0)
        height = -height;
    int best = -1;
    REFERENCE_TIME bestDiff = -1;
    for (int i = 0; i < kFormatCount; ++i) {
        const FormatSpec& format = kFormats[i];
        if (format.rgb32 != rgb32 || format.width != width ||
            format.height != height)
            continue;
        if (avgTime <= 0) {
            // Sem fps pedido: prefere 30 (padrão de chamada/OBS).
            if (format.fps == 30)
                return i;
            if (best < 0)
                best = i;
            continue;
        }
        REFERENCE_TIME diff = avgTime - AvgTimePerFrame(format.fps);
        if (diff < 0)
            diff = -diff;
        if (best < 0 || diff < bestDiff) {
            best = i;
            bestDiff = diff;
        }
    }
    return best;
}

// Estado compartilhado entre filtro e pin (shared_ptr: nenhum dos dois
// depende do tempo de vida do outro para acessar o estado com segurança).
struct FilterState {
    std::mutex mutex;
    FILTER_STATE filterState = State_Stopped;
    IFilterGraph* graph = nullptr;      // sem AddRef (o grafo é dono do filtro)
    IReferenceClock* clock = nullptr;   // com AddRef
    WCHAR filterName[128] = L"TayCam";

    // Conexão do pin de saída (ponteiros com AddRef enquanto conectado).
    IPin* connectedPin = nullptr;
    IMemInputPin* inputPin = nullptr;
    IMemAllocator* allocator = nullptr;
    int formatIndex = 0;  // 1920x1080 NV12 60 por padrão
    bool allocatorCommitted = false;

    // Thread de entrega.
    std::thread deliveryThread;
    HANDLE stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    std::atomic<bool> threadRunning{false};
    REFERENCE_TIME streamTimeBase = 0;  // tStart do Run()
    LONGLONG frameIndex = 0;
    LONGLONG runStartQpc = 0;       // QPC do último Run()
    REFERENCE_TIME lastTimestamp = -1;  // monotonicidade dos timestamps
    LONGLONG deliveredCount = 0;

    ~FilterState() {
        if (clock != nullptr)
            clock->Release();
        if (stopEvent != nullptr)
            CloseHandle(stopEvent);
    }
};

void ReleaseConnectionLocked(FilterState& state) {
    if (state.allocator != nullptr) {
        if (state.allocatorCommitted)
            state.allocator->Decommit();
        state.allocator->Release();
        state.allocator = nullptr;
        state.allocatorCommitted = false;
    }
    if (state.inputPin != nullptr) {
        state.inputPin->Release();
        state.inputPin = nullptr;
    }
    if (state.connectedPin != nullptr) {
        state.connectedPin->Release();
        state.connectedPin = nullptr;
    }
}

void StopDeliveryThread(FilterState& state) {
    if (state.stopEvent != nullptr)
        SetEvent(state.stopEvent);
    if (state.deliveryThread.joinable())
        state.deliveryThread.join();
    state.threadRunning = false;
    if (state.stopEvent != nullptr)
        ResetEvent(state.stopEvent);
}

// Corpo da thread de entrega: um sample por período do fps negociado,
// esperando o evento de frame novo (com timeout) para não girar à toa e
// para o quadro de espera manter o grafo vivo sem o TayCam.exe aberto.
void DeliveryLoop(std::shared_ptr<FilterState> state) {
    taycam::SharedFrameReader reader;
    taycam::SharedFrame frame;
    std::vector<uint8_t> scaledNv12;
    uint32_t scaledWidth = 0;
    uint32_t scaledHeight = 0;
    bool waitingFrameReady = false;
    LONGLONG getBufferFailures = 0;
    bool loggedFirstDelivery = false;

    LARGE_INTEGER frequency{};
    QueryPerformanceFrequency(&frequency);

    while (WaitForSingleObject(state->stopEvent, 0) != WAIT_OBJECT_0) {
        FormatSpec format;
        IMemInputPin* inputPin = nullptr;
        IMemAllocator* allocator = nullptr;
        FILTER_STATE filterState;
        {
            std::lock_guard<std::mutex> lock(state->mutex);
            format = kFormats[state->formatIndex];
            filterState = state->filterState;
            inputPin = state->inputPin;
            allocator = state->allocator;
            if (inputPin != nullptr)
                inputPin->AddRef();
            if (allocator != nullptr)
                allocator->AddRef();
        }
        if (inputPin == nullptr || allocator == nullptr ||
            filterState != State_Running) {
            if (inputPin != nullptr)
                inputPin->Release();
            if (allocator != nullptr)
                allocator->Release();
            // Pausado/desconectado: espera curta sem entregar (fonte ao vivo
            // não faz preroll) e sem travar o Stop (stopEvent acorda).
            HANDLE waits[] = {state->stopEvent};
            WaitForMultipleObjects(1, waits, FALSE, 50);
            continue;
        }

        const auto cycleStart = [] {
            LARGE_INTEGER now;
            QueryPerformanceCounter(&now);
            return now.QuadPart;
        }();

        // Espera um frame novo no máximo até o próximo período; o timeout
        // garante cadência constante (repete o último frame ou o de espera).
        reader.TryOpen();
        const DWORD periodMs =
            static_cast<DWORD>((1000 + format.fps / 2) / format.fps);
        if (HANDLE frameEvent = reader.FrameReadyEvent()) {
            HANDLE waits[] = {state->stopEvent, frameEvent};
            WaitForMultipleObjects(2, waits, FALSE, periodMs);
        } else {
            WaitForSingleObject(state->stopEvent, periodMs);
        }
        if (WaitForSingleObject(state->stopEvent, 0) == WAIT_OBJECT_0) {
            inputPin->Release();
            allocator->Release();
            break;
        }
        // Reconfere estado/conexão depois da espera: Pause/Stop/Disconnect
        // durante a espera não podem gerar entrega fora de hora.
        {
            std::lock_guard<std::mutex> lock(state->mutex);
            if (state->filterState != State_Running ||
                state->inputPin != inputPin ||
                state->allocator != allocator) {
                inputPin->Release();
                allocator->Release();
                continue;
            }
        }

        const bool hasSignal = reader.ReadLatest(frame);
        const uint32_t dstWidth = static_cast<uint32_t>(format.width);
        const uint32_t dstHeight = static_cast<uint32_t>(format.height);
        if (scaledWidth != dstWidth || scaledHeight != dstHeight) {
            scaledNv12.assign(static_cast<size_t>(dstWidth) * dstHeight * 3 / 2,
                              0);
            scaledWidth = dstWidth;
            scaledHeight = dstHeight;
            waitingFrameReady = false;
        }
        if (hasSignal) {
            taycam::ScaleNv12(frame.nv12.data(), frame.width, frame.height,
                              scaledNv12.data(), dstWidth, dstHeight);
            waitingFrameReady = false;
        } else if (!waitingFrameReady) {
            taycam::GenerateWaitingFrameNv12(scaledNv12.data(), dstWidth,
                                             dstHeight);
            waitingFrameReady = true;
        }

        IMediaSample* sample = nullptr;
        // AM_GBF_NOWAIT: fonte ao vivo descarta o ciclo em vez de bloquear
        // esperando buffer (bloquear aqui travaria o Stop do grafo se o
        // consumidor segurasse todos os buffers).
        HRESULT hr = allocator->GetBuffer(&sample, nullptr, nullptr,
                                          AM_GBF_NOWAIT);
        if (FAILED(hr) || sample == nullptr) {
            // Sem buffer = consumidor segurando todos; registra de forma
            // limitada para o log mostrar se é isso que trava a imagem.
            if (++getBufferFailures == 1 || getBufferFailures % 300 == 0)
                LogDiag("GetBuffer falhou hr=0x%08lX (falhas=%lld) formato=%s %ldx%ld@%ld",
                        static_cast<unsigned long>(hr), getBufferFailures,
                        format.rgb32 ? "RGB32" : "NV12", format.width,
                        format.height, format.fps);
        }
        if (SUCCEEDED(hr) && sample != nullptr) {
            BYTE* buffer = nullptr;
            const LONG bufferSize = sample->GetSize();
            const LONG sampleBytes = SampleSizeBytes(format);
            if (bufferSize < sampleBytes) {
                if (++getBufferFailures == 1 || getBufferFailures % 300 == 0)
                    LogDiag("buffer menor que o sample: buffer=%ld sample=%ld formato=%s %ldx%ld@%ld",
                            bufferSize, sampleBytes,
                            format.rgb32 ? "RGB32" : "NV12", format.width,
                            format.height, format.fps);
            }
            if (SUCCEEDED(sample->GetPointer(&buffer)) && buffer != nullptr &&
                bufferSize >= sampleBytes) {
                if (format.rgb32) {
                    taycam::ConvertNv12ToRgb32BottomUp(
                        scaledNv12.data(), dstWidth, dstHeight, buffer);
                } else {
                    std::memcpy(buffer, scaledNv12.data(),
                                static_cast<size_t>(sampleBytes));
                }
                sample->SetActualDataLength(sampleBytes);

                // Timestamp de relógio real desde o Run() (QPC), monotônico:
                // frameIndex*fps pausa junto com a entrega e pode ficar
                // atrasado/futuro para o consumidor descartar o sample.
                REFERENCE_TIME start = 0;
                {
                    LARGE_INTEGER nowQpc;
                    QueryPerformanceCounter(&nowQpc);
                    std::lock_guard<std::mutex> lock(state->mutex);
                    if (state->runStartQpc > 0 && frequency.QuadPart > 0) {
                        start = static_cast<REFERENCE_TIME>(
                            (nowQpc.QuadPart - state->runStartQpc) * 10000000LL /
                            frequency.QuadPart);
                    }
                    if (start <= state->lastTimestamp)
                        start = state->lastTimestamp + 1;
                    state->lastTimestamp = start;
                    state->frameIndex++;
                    state->deliveredCount++;
                }
                REFERENCE_TIME end = start + AvgTimePerFrame(format.fps);
                sample->SetTime(&start, &end);
                sample->SetSyncPoint(TRUE);
                sample->SetDiscontinuity(FALSE);
                sample->SetPreroll(FALSE);
                if (!loggedFirstDelivery) {
                    loggedFirstDelivery = true;
                    LogDiag("primeira entrega formato=%s %ldx%ld@%ld sinal=%d Y0=%u UV0=%u,%u buffer=%ld",
                            format.rgb32 ? "RGB32" : "NV12", format.width,
                            format.height, format.fps, hasSignal ? 1 : 0,
                            scaledNv12.empty() ? 0 : scaledNv12[0],
                            scaledNv12.size() > static_cast<size_t>(dstWidth) * dstHeight
                                ? scaledNv12[static_cast<size_t>(dstWidth) * dstHeight] : 0,
                            scaledNv12.size() > static_cast<size_t>(dstWidth) * dstHeight + 1
                                ? scaledNv12[static_cast<size_t>(dstWidth) * dstHeight + 1] : 0,
                            bufferSize);
                }
                // Receive pode bloquear se o consumidor estiver lento; o
                // allocator com poucos buffers limita esse bloqueio e o
                // Stop espera a thread — comportamento padrão de fonte
                // DirectShow (o grafo para antes de desconectar).
                const HRESULT receiveHr = inputPin->Receive(sample);
                if (FAILED(receiveHr) && receiveHr != S_FALSE) {
                    static std::atomic<LONGLONG> receiveFailures{0};
                    const LONGLONG failures = ++receiveFailures;
                    if (failures == 1 || failures % 300 == 0)
                        LogDiag("Receive falhou hr=0x%08lX (falhas=%lld)",
                                static_cast<unsigned long>(receiveHr), failures);
                }
            }
            sample->Release();
        }

        inputPin->Release();
        allocator->Release();

        // Ritmo: dorme o restante do período (acordando no stopEvent). Se
        // atrasou (conversão 4K, consumidor lento), não tenta recuperar com
        // rajada: o próximo ciclo começa já.
        LARGE_INTEGER now;
        QueryPerformanceCounter(&now);
        const double elapsedMs = static_cast<double>(now.QuadPart - cycleStart) *
                                 1000.0 / frequency.QuadPart;
        const double periodExactMs = 1000.0 / format.fps;
        if (elapsedMs < periodExactMs) {
            const DWORD sleepMs =
                static_cast<DWORD>(periodExactMs - elapsedMs + 0.5);
            if (sleepMs > 0)
                WaitForSingleObject(state->stopEvent, sleepMs);
        }
    }
    state->threadRunning = false;
}

void EnsureDeliveryThread(const std::shared_ptr<FilterState>& state) {
    std::lock_guard<std::mutex> lock(state->mutex);
    if (!state->threadRunning && !state->deliveryThread.joinable()) {
        ResetEvent(state->stopEvent);
        state->threadRunning = true;
        state->deliveryThread = std::thread(DeliveryLoop, state);
    }
}

}  // namespace

namespace {

// ---------- Enumeradores ----------

class EnumMediaTypes final : public IEnumMediaTypes {
public:
    explicit EnumMediaTypes(ULONG index = 0) : index_(index) {
        g_objectCount++;
    }
    ~EnumMediaTypes() { g_objectCount--; }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (ppv == nullptr)
            return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IEnumMediaTypes) {
            *ppv = static_cast<IEnumMediaTypes*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&refCount_));
    }
    ULONG STDMETHODCALLTYPE Release() override {
        const LONG count = InterlockedDecrement(&refCount_);
        if (count == 0)
            delete this;
        return static_cast<ULONG>(count);
    }
    HRESULT STDMETHODCALLTYPE Next(ULONG count, AM_MEDIA_TYPE** mediaTypes,
                                   ULONG* fetched) override {
        if (mediaTypes == nullptr)
            return E_POINTER;
        ULONG done = 0;
        while (done < count && index_ < static_cast<ULONG>(kFormatCount)) {
            auto* mediaType = static_cast<AM_MEDIA_TYPE*>(
                CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
            if (mediaType == nullptr)
                return E_OUTOFMEMORY;
            const HRESULT hr =
                BuildMediaType(kFormats[index_], mediaType);
            if (FAILED(hr)) {
                CoTaskMemFree(mediaType);
                return hr;
            }
            mediaTypes[done++] = mediaType;
            index_++;
        }
        if (fetched != nullptr)
            *fetched = done;
        return done == count ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Skip(ULONG count) override {
        index_ += count;
        return index_ <= static_cast<ULONG>(kFormatCount) ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Reset() override {
        index_ = 0;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Clone(IEnumMediaTypes** clone) override {
        if (clone == nullptr)
            return E_POINTER;
        *clone = new (std::nothrow) EnumMediaTypes(index_);
        return *clone != nullptr ? S_OK : E_OUTOFMEMORY;
    }

private:
    LONG refCount_ = 1;
    ULONG index_;
};

class TayCamPin;

class EnumPins final : public IEnumPins {
public:
    EnumPins(TayCamPin* pin, ULONG index = 0);
    ~EnumPins();

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (ppv == nullptr)
            return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IEnumPins) {
            *ppv = static_cast<IEnumPins*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&refCount_));
    }
    ULONG STDMETHODCALLTYPE Release() override {
        const LONG count = InterlockedDecrement(&refCount_);
        if (count == 0)
            delete this;
        return static_cast<ULONG>(count);
    }
    HRESULT STDMETHODCALLTYPE Next(ULONG count, IPin** pins,
                                   ULONG* fetched) override;
    HRESULT STDMETHODCALLTYPE Skip(ULONG count) override {
        index_ += count;
        return index_ <= 1 ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Reset() override {
        index_ = 0;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Clone(IEnumPins** clone) override;

private:
    LONG refCount_ = 1;
    TayCamPin* pin_;
    ULONG index_;
};

// ---------- Pin de saída ----------

class TayCamPin final : public IPin, public IAMStreamConfig,
                        public IKsPropertySet {
public:
    explicit TayCamPin(std::shared_ptr<FilterState> state)
        : state_(std::move(state)) {
        g_objectCount++;
    }
    ~TayCamPin() { g_objectCount--; }

    // O filtro se registra aqui para QueryPinInfo (sem AddRef: o filtro é
    // dono do pin; o estado compartilhado sobrevive aos dois).
    void SetOwnerFilter(IBaseFilter* filter) {
        std::lock_guard<std::mutex> lock(state_->mutex);
        ownerFilter_ = filter;
    }
    void ClearOwnerFilter() {
        std::lock_guard<std::mutex> lock(state_->mutex);
        ownerFilter_ = nullptr;
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (ppv == nullptr)
            return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IPin) {
            *ppv = static_cast<IPin*>(this);
        } else if (riid == IID_IAMStreamConfig) {
            *ppv = static_cast<IAMStreamConfig*>(this);
        } else if (riid == IID_IKsPropertySet) {
            *ppv = static_cast<IKsPropertySet*>(this);
        } else {
            *ppv = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&refCount_));
    }
    ULONG STDMETHODCALLTYPE Release() override {
        const LONG count = InterlockedDecrement(&refCount_);
        if (count == 0)
            delete this;
        return static_cast<ULONG>(count);
    }

    // IPin
    HRESULT STDMETHODCALLTYPE Connect(IPin* receivePin,
                                      const AM_MEDIA_TYPE* mediaType) override {
        if (receivePin == nullptr)
            return E_POINTER;
        {
            std::lock_guard<std::mutex> lock(state_->mutex);
            if (state_->connectedPin != nullptr)
                return kVfwEAlreadyConnected;
        }
        PIN_DIRECTION direction;
        if (FAILED(receivePin->QueryDirection(&direction)) ||
            direction != PINDIR_INPUT)
            return kVfwEInvalidDirection;

        // Com tipo proposto: só aceita se for um formato real nosso.
        // Sem tipo: tenta cada formato na ordem até o downstream aceitar.
        int candidates[kFormatCount];
        int candidateCount = 0;
        if (mediaType != nullptr) {
            const int matched = MatchFormat(mediaType);
            if (matched < 0)
                return kVfwETypeNotAccepted;
            candidates[candidateCount++] = matched;
        } else {
            // Formato atual (IAMStreamConfig) primeiro, depois os demais.
            int current;
            {
                std::lock_guard<std::mutex> lock(state_->mutex);
                current = state_->formatIndex;
            }
            candidates[candidateCount++] = current;
            for (int i = 0; i < kFormatCount; ++i) {
                if (i != current)
                    candidates[candidateCount++] = i;
            }
        }

        for (int c = 0; c < candidateCount; ++c) {
            const int formatIndex = candidates[c];
            AM_MEDIA_TYPE proposed;
            HRESULT hr = BuildMediaType(kFormats[formatIndex], &proposed);
            if (FAILED(hr))
                return hr;
            hr = receivePin->ReceiveConnection(this, &proposed);
            if (SUCCEEDED(hr)) {
                hr = FinishConnection(receivePin, formatIndex);
                if (SUCCEEDED(hr)) {
                    FreeMediaType(proposed);
                    return S_OK;
                }
                receivePin->Disconnect();
            }
            FreeMediaType(proposed);
        }
        return kVfwECannotConnect;
    }

    HRESULT STDMETHODCALLTYPE ReceiveConnection(
        IPin*, const AM_MEDIA_TYPE*) override {
        // Pin de saída nunca recebe conexão; quem chama é Connect().
        return kVfwEInvalidDirection;
    }

    HRESULT STDMETHODCALLTYPE Disconnect() override {
        // Para a entrega antes de soltar o downstream: fechar o aplicativo
        // consumidor não pode deixar a thread entregando num pin morto.
        StopDeliveryThread(*state_);
        IPin* downstream = nullptr;
        {
            std::lock_guard<std::mutex> lock(state_->mutex);
            if (state_->connectedPin == nullptr)
                return S_FALSE;
            downstream = state_->connectedPin;
            downstream->AddRef();
            ReleaseConnectionLocked(*state_);
            state_->filterState = State_Stopped;
        }
        downstream->Disconnect();
        downstream->Release();
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE ConnectedTo(IPin** pin) override {
        if (pin == nullptr)
            return E_POINTER;
        std::lock_guard<std::mutex> lock(state_->mutex);
        if (state_->connectedPin == nullptr) {
            *pin = nullptr;
            return kVfwENotConnected;
        }
        *pin = state_->connectedPin;
        (*pin)->AddRef();
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE ConnectionMediaType(
        AM_MEDIA_TYPE* mediaType) override {
        if (mediaType == nullptr)
            return E_POINTER;
        std::lock_guard<std::mutex> lock(state_->mutex);
        if (state_->connectedPin == nullptr)
            return kVfwENotConnected;
        return BuildMediaType(kFormats[state_->formatIndex], mediaType);
    }

    HRESULT STDMETHODCALLTYPE QueryPinInfo(PIN_INFO* info) override {
        if (info == nullptr)
            return E_POINTER;
        std::lock_guard<std::mutex> lock(state_->mutex);
        info->pFilter = ownerFilter_;
        if (info->pFilter != nullptr)
            info->pFilter->AddRef();
        info->dir = PINDIR_OUTPUT;
        wcscpy_s(info->achName, L"Output");
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE QueryDirection(PIN_DIRECTION* direction) override {
        if (direction == nullptr)
            return E_POINTER;
        *direction = PINDIR_OUTPUT;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE QueryId(LPWSTR* id) override {
        if (id == nullptr)
            return E_POINTER;
        const wchar_t* name = L"Output";
        const size_t bytes = (wcslen(name) + 1) * sizeof(wchar_t);
        *id = static_cast<LPWSTR>(CoTaskMemAlloc(bytes));
        if (*id == nullptr)
            return E_OUTOFMEMORY;
        std::memcpy(*id, name, bytes);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE QueryAccept(
        const AM_MEDIA_TYPE* mediaType) override {
        return MatchFormat(mediaType) >= 0 ? S_OK : S_FALSE;
    }

    HRESULT STDMETHODCALLTYPE EnumMediaTypes(
        IEnumMediaTypes** enumerator) override {
        if (enumerator == nullptr)
            return E_POINTER;
        *enumerator = new (std::nothrow) class EnumMediaTypes();
        return *enumerator != nullptr ? S_OK : E_OUTOFMEMORY;
    }

    HRESULT STDMETHODCALLTYPE QueryInternalConnections(IPin** pins,
                                                       ULONG* count) override {
        if (count == nullptr)
            return E_POINTER;
        (void)pins;
        *count = 0;
        return S_FALSE;  // sem conexões internas (fonte pura)
    }

    HRESULT STDMETHODCALLTYPE EndOfStream() override { return S_OK; }
    HRESULT STDMETHODCALLTYPE BeginFlush() override { return S_OK; }
    HRESULT STDMETHODCALLTYPE EndFlush() override { return S_OK; }
    HRESULT STDMETHODCALLTYPE NewSegment(REFERENCE_TIME, REFERENCE_TIME,
                                         double) override {
        return S_OK;
    }

    // IAMStreamConfig
    HRESULT STDMETHODCALLTYPE SetFormat(AM_MEDIA_TYPE* mediaType) override {
        if (mediaType == nullptr) {
            // nullptr = voltar ao padrão (1080p60 NV12).
            return ApplyFormat(0);
        }
        const int matched = MatchFormat(mediaType);
        if (matched < 0)
            return kVfwETypeNotAccepted;
        return ApplyFormat(matched);
    }

    HRESULT STDMETHODCALLTYPE GetFormat(AM_MEDIA_TYPE** mediaType) override {
        if (mediaType == nullptr)
            return E_POINTER;
        *mediaType = static_cast<AM_MEDIA_TYPE*>(
            CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
        if (*mediaType == nullptr)
            return E_OUTOFMEMORY;
        std::lock_guard<std::mutex> lock(state_->mutex);
        const HRESULT hr =
            BuildMediaType(kFormats[state_->formatIndex], *mediaType);
        if (FAILED(hr)) {
            CoTaskMemFree(*mediaType);
            *mediaType = nullptr;
        }
        return hr;
    }

    HRESULT STDMETHODCALLTYPE GetNumberOfCapabilities(
        int* count, int* size) override {
        if (count == nullptr || size == nullptr)
            return E_POINTER;
        *count = kFormatCount;
        *size = sizeof(VIDEO_STREAM_CONFIG_CAPS);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetStreamCaps(int index,
                                            AM_MEDIA_TYPE** mediaType,
                                            BYTE* caps) override {
        if (mediaType == nullptr || caps == nullptr)
            return E_POINTER;
        if (index < 0 || index >= kFormatCount)
            return E_INVALIDARG;
        *mediaType = static_cast<AM_MEDIA_TYPE*>(
            CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
        if (*mediaType == nullptr)
            return E_OUTOFMEMORY;
        const FormatSpec& format = kFormats[index];
        HRESULT hr = BuildMediaType(format, *mediaType);
        if (FAILED(hr)) {
            CoTaskMemFree(*mediaType);
            *mediaType = nullptr;
            return hr;
        }
        auto* streamCaps = reinterpret_cast<VIDEO_STREAM_CONFIG_CAPS*>(caps);
        std::memset(streamCaps, 0, sizeof(*streamCaps));
        streamCaps->guid = FORMAT_VideoInfo;
        streamCaps->VideoStandard = 0;
        streamCaps->InputSize = {format.width, format.height};
        streamCaps->MinCroppingSize = streamCaps->InputSize;
        streamCaps->MaxCroppingSize = streamCaps->InputSize;
        streamCaps->CropGranularityX = 2;
        streamCaps->CropGranularityY = 2;
        streamCaps->CropAlignX = 0;
        streamCaps->CropAlignY = 0;
        streamCaps->MinOutputSize = streamCaps->InputSize;
        streamCaps->MaxOutputSize = streamCaps->InputSize;
        streamCaps->OutputGranularityX = 2;
        streamCaps->OutputGranularityY = 2;
        streamCaps->StretchTapsX = 0;
        streamCaps->StretchTapsY = 0;
        streamCaps->ShrinkTapsX = 0;
        streamCaps->ShrinkTapsY = 0;
        streamCaps->MinFrameInterval = AvgTimePerFrame(format.fps);
        streamCaps->MaxFrameInterval = AvgTimePerFrame(format.fps);
        const LONGLONG bitsPerSecond =
            static_cast<LONGLONG>(SampleSizeBytes(format)) * format.fps * 8;
        streamCaps->MinBitsPerSecond = bitsPerSecond;
        streamCaps->MaxBitsPerSecond = bitsPerSecond;
        return S_OK;
    }

    // IKsPropertySet: só a categoria do pin (PIN_CATEGORY_CAPTURE), que é o
    // que vários grafos usam para reconhecer o pin como captura.
    HRESULT STDMETHODCALLTYPE Set(REFGUID, DWORD, void*, DWORD, void*,
                                  DWORD) override {
        return E_PROP_SET_UNSUPPORTED;
    }
    HRESULT STDMETHODCALLTYPE Get(REFGUID propSet, DWORD propId, void*,
                                  DWORD, void* data, DWORD dataLength,
                                  DWORD* bytesReturned) override {
        if (propSet == AMPROPSETID_Pin &&
            propId == AMPROPERTY_PIN_CATEGORY) {
            if (bytesReturned != nullptr)
                *bytesReturned = sizeof(GUID);
            if (data == nullptr)
                return S_OK;
            if (dataLength < sizeof(GUID))
                return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
            *static_cast<GUID*>(data) = PIN_CATEGORY_CAPTURE;
            return S_OK;
        }
        return E_PROP_ID_UNSUPPORTED;
    }
    HRESULT STDMETHODCALLTYPE QuerySupported(REFGUID propSet, DWORD propId,
                                             DWORD* support) override {
        if (support == nullptr)
            return E_POINTER;
        if (propSet == AMPROPSETID_Pin &&
            propId == AMPROPERTY_PIN_CATEGORY) {
            *support = KSPROPERTY_SUPPORT_GET;
            return S_OK;
        }
        return E_PROP_ID_UNSUPPORTED;
    }

private:
    // Depois do ReceiveConnection aceito: negocia allocator com o
    // downstream (GetAllocator/NotifyAllocator) e guarda a conexão.
    HRESULT FinishConnection(IPin* receivePin, int formatIndex) {
        IMemInputPin* inputPin = nullptr;
        HRESULT hr = receivePin->QueryInterface(IID_IMemInputPin,
                                                reinterpret_cast<void**>(&inputPin));
        if (FAILED(hr))
            return hr;

        ALLOCATOR_PROPERTIES requirements{};
        requirements.cbAlign = 1;
        inputPin->GetAllocatorRequirements(&requirements);

        IMemAllocator* allocator = nullptr;
        hr = inputPin->GetAllocator(&allocator);
        if (FAILED(hr) || allocator == nullptr) {
            inputPin->Release();
            return FAILED(hr) ? hr : kVfwENoAllocator;
        }

        // Respeita os requisitos do downstream: cbBuffer nunca menor que
        // o pedido nem que o sample; buffers de sobra para o consumidor
        // segurar o frame atual sem travar a entrega (GetBuffer NOWAIT).
        ALLOCATOR_PROPERTIES properties{};
        properties.cBuffers = requirements.cBuffers > 4 ? requirements.cBuffers : 4;
        properties.cbBuffer = SampleSizeBytes(kFormats[formatIndex]);
        if (requirements.cbBuffer > properties.cbBuffer)
            properties.cbBuffer = requirements.cbBuffer;
        properties.cbAlign = requirements.cbAlign > 1 ? requirements.cbAlign : 1;
        properties.cbPrefix = requirements.cbPrefix;
        ALLOCATOR_PROPERTIES actual{};
        hr = allocator->SetProperties(&properties, &actual);
        LogDiag("FinishConnection formato=%s %ldx%ld@%ld req(buffers=%ld cb=%ld align=%ld prefix=%ld) pedido(buffers=%ld cb=%ld) actual(buffers=%ld cb=%ld) hr=0x%08lX",
                kFormats[formatIndex].rgb32 ? "RGB32" : "NV12",
                kFormats[formatIndex].width, kFormats[formatIndex].height,
                kFormats[formatIndex].fps, requirements.cBuffers,
                requirements.cbBuffer, requirements.cbAlign,
                requirements.cbPrefix, properties.cBuffers,
                properties.cbBuffer, actual.cBuffers, actual.cbBuffer,
                static_cast<unsigned long>(hr));
        if (SUCCEEDED(hr) &&
            (actual.cbBuffer < SampleSizeBytes(kFormats[formatIndex]) ||
             actual.cBuffers < 1))
            hr = kVfwENoAllocator;
        if (SUCCEEDED(hr))
            hr = inputPin->NotifyAllocator(allocator, FALSE);
        if (FAILED(hr)) {
            allocator->Release();
            inputPin->Release();
            return hr;
        }

        std::lock_guard<std::mutex> lock(state_->mutex);
        ReleaseConnectionLocked(*state_);
        state_->connectedPin = receivePin;
        receivePin->AddRef();
        state_->inputPin = inputPin;      // referência já é nossa
        state_->allocator = allocator;    // idem
        state_->formatIndex = formatIndex;
        state_->frameIndex = 0;
        state_->lastTimestamp = -1;
        return S_OK;
    }

    HRESULT ApplyFormat(int formatIndex) {
        IPin* downstream = nullptr;
        IMemInputPin* inputPin = nullptr;
        IMemAllocator* allocator = nullptr;
        FILTER_STATE filterState;
        {
            std::lock_guard<std::mutex> lock(state_->mutex);
            if (formatIndex == state_->formatIndex)
                return S_OK;
            downstream = state_->connectedPin;
            inputPin = state_->inputPin;
            allocator = state_->allocator;
            filterState = state_->filterState;
            if (downstream != nullptr)
                downstream->AddRef();
            if (inputPin != nullptr)
                inputPin->AddRef();
            if (allocator != nullptr)
                allocator->AddRef();
        }
        if (downstream == nullptr) {
            std::lock_guard<std::mutex> lock(state_->mutex);
            state_->formatIndex = formatIndex;
            return S_OK;
        }
        // Conectado: só troca com o grafo parado e se o downstream aceitar
        // o novo tipo; aí renegocia o allocator para o novo tamanho.
        HRESULT result = S_OK;
        if (filterState != State_Stopped) {
            result = kVfwEWrongState;
        } else {
            AM_MEDIA_TYPE proposed;
            result = BuildMediaType(kFormats[formatIndex], &proposed);
            if (SUCCEEDED(result)) {
                if (downstream->QueryAccept(&proposed) != S_OK) {
                    result = kVfwETypeNotAccepted;
                } else if (allocator != nullptr && inputPin != nullptr) {
                    // Reconexão de verdade: o downstream precisa receber o
                    // novo tipo via ReceiveConnection, senão filtro e
                    // consumidor discordam do formato/allocator e a imagem
                    // não aparece (verde/preto). Depois renegocia o
                    // allocator respeitando os requisitos dele.
                    int previousFormatIndex;
                    {
                        std::lock_guard<std::mutex> lock(state_->mutex);
                        previousFormatIndex = state_->formatIndex;
                        // Publica antes: callbacks do downstream durante o
                        // ReceiveConnection (ConnectionMediaType) já veem o
                        // formato novo.
                        state_->formatIndex = formatIndex;
                    }
                    result = downstream->ReceiveConnection(this, &proposed);
                    if (FAILED(result)) {
                        std::lock_guard<std::mutex> lock(state_->mutex);
                        state_->formatIndex = previousFormatIndex;
                    }
                    if (SUCCEEDED(result)) {
                        ALLOCATOR_PROPERTIES requirements{};
                        requirements.cbAlign = 1;
                        inputPin->GetAllocatorRequirements(&requirements);
                        ALLOCATOR_PROPERTIES properties{};
                        properties.cBuffers =
                            requirements.cBuffers > 4 ? requirements.cBuffers : 4;
                        properties.cbBuffer =
                            SampleSizeBytes(kFormats[formatIndex]);
                        if (requirements.cbBuffer > properties.cbBuffer)
                            properties.cbBuffer = requirements.cbBuffer;
                        properties.cbAlign =
                            requirements.cbAlign > 1 ? requirements.cbAlign : 1;
                        properties.cbPrefix = requirements.cbPrefix;
                        ALLOCATOR_PROPERTIES actual{};
                        result = allocator->SetProperties(&properties, &actual);
                        if (SUCCEEDED(result) &&
                            (actual.cbBuffer <
                                 SampleSizeBytes(kFormats[formatIndex]) ||
                             actual.cBuffers < 1))
                            result = kVfwENoAllocator;
                        if (SUCCEEDED(result))
                            result = inputPin->NotifyAllocator(allocator, FALSE);
                        LogDiag("ApplyFormat formato=%s %ldx%ld@%ld actual(buffers=%ld cb=%ld) hr=0x%08lX",
                                kFormats[formatIndex].rgb32 ? "RGB32" : "NV12",
                                kFormats[formatIndex].width,
                                kFormats[formatIndex].height,
                                kFormats[formatIndex].fps, actual.cBuffers,
                                actual.cbBuffer,
                                static_cast<unsigned long>(result));
                    }
                    if (SUCCEEDED(result)) {
                        std::lock_guard<std::mutex> lock(state_->mutex);
                        state_->formatIndex = formatIndex;
                        state_->frameIndex = 0;
                        state_->lastTimestamp = -1;
                    }
                }
                FreeMediaType(proposed);
            }
        }
        if (downstream != nullptr)
            downstream->Release();
        if (inputPin != nullptr)
            inputPin->Release();
        if (allocator != nullptr)
            allocator->Release();
        return result;
    }

    LONG refCount_ = 1;
    std::shared_ptr<FilterState> state_;
    IBaseFilter* ownerFilter_ = nullptr;  // protegido por state_->mutex
};

EnumPins::EnumPins(TayCamPin* pin, ULONG index) : pin_(pin), index_(index) {
    g_objectCount++;
    pin_->AddRef();
}
EnumPins::~EnumPins() {
    pin_->Release();
    g_objectCount--;
}
HRESULT EnumPins::Next(ULONG count, IPin** pins, ULONG* fetched) {
    if (pins == nullptr)
        return E_POINTER;
    ULONG done = 0;
    while (done < count && index_ < 1) {
        pins[done] = static_cast<IPin*>(pin_);
        pin_->AddRef();
        done++;
        index_++;
    }
    if (fetched != nullptr)
        *fetched = done;
    return done == count ? S_OK : S_FALSE;
}
HRESULT EnumPins::Clone(IEnumPins** clone) {
    if (clone == nullptr)
        return E_POINTER;
    *clone = new (std::nothrow) EnumPins(pin_, index_);
    return *clone != nullptr ? S_OK : E_OUTOFMEMORY;
}

}  // namespace

namespace {

// ---------- Filtro ----------

class TayCamFilter final : public IBaseFilter {
public:
    TayCamFilter() : state_(std::make_shared<FilterState>()) {
        g_objectCount++;
        pin_ = new (std::nothrow) TayCamPin(state_);
        if (pin_ != nullptr)
            pin_->SetOwnerFilter(this);
    }
    ~TayCamFilter() {
        StopDeliveryThread(*state_);
        {
            std::lock_guard<std::mutex> lock(state_->mutex);
            ReleaseConnectionLocked(*state_);
        }
        if (pin_ != nullptr) {
            pin_->ClearOwnerFilter();
            pin_->Release();
        }
        g_objectCount--;
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (ppv == nullptr)
            return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IPersist ||
            riid == IID_IMediaFilter || riid == IID_IBaseFilter) {
            *ppv = static_cast<IBaseFilter*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&refCount_));
    }
    ULONG STDMETHODCALLTYPE Release() override {
        const LONG count = InterlockedDecrement(&refCount_);
        if (count == 0)
            delete this;
        return static_cast<ULONG>(count);
    }

    // IPersist
    HRESULT STDMETHODCALLTYPE GetClassID(CLSID* classId) override {
        if (classId == nullptr)
            return E_POINTER;
        *classId = kClsidTayCamFilter;
        return S_OK;
    }

    // IMediaFilter
    HRESULT STDMETHODCALLTYPE Stop() override {
        LogDiag("Stop");
        StopDeliveryThread(*state_);
        std::lock_guard<std::mutex> lock(state_->mutex);
        state_->filterState = State_Stopped;
        if (state_->allocator != nullptr && state_->allocatorCommitted) {
            state_->allocator->Decommit();
            state_->allocatorCommitted = false;
        }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Pause() override {
        LogDiag("Pause");
        HRESULT hr = CommitAllocator();
        if (FAILED(hr))
            return hr;
        {
            std::lock_guard<std::mutex> lock(state_->mutex);
            state_->filterState = State_Paused;
        }
        EnsureDeliveryThread(state_);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Run(REFERENCE_TIME start) override {
        HRESULT hr = CommitAllocator();
        if (FAILED(hr))
            return hr;
        {
            std::lock_guard<std::mutex> lock(state_->mutex);
            if (state_->filterState == State_Stopped) {
                state_->frameIndex = 0;
                state_->lastTimestamp = -1;
            }
            state_->streamTimeBase = start;
            LARGE_INTEGER nowQpc;
            QueryPerformanceCounter(&nowQpc);
            state_->runStartQpc = nowQpc.QuadPart;
            state_->filterState = State_Running;
            LogDiag("Run formato=%s %ldx%ld@%ld conectado=%d",
                    kFormats[state_->formatIndex].rgb32 ? "RGB32" : "NV12",
                    kFormats[state_->formatIndex].width,
                    kFormats[state_->formatIndex].height,
                    kFormats[state_->formatIndex].fps,
                    state_->connectedPin != nullptr ? 1 : 0);
        }
        EnsureDeliveryThread(state_);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetState(DWORD, FILTER_STATE* state) override {
        if (state == nullptr)
            return E_POINTER;
        std::lock_guard<std::mutex> lock(state_->mutex);
        *state = state_->filterState;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetSyncSource(IReferenceClock* clock) override {
        std::lock_guard<std::mutex> lock(state_->mutex);
        if (state_->clock != nullptr)
            state_->clock->Release();
        state_->clock = clock;
        if (state_->clock != nullptr)
            state_->clock->AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetSyncSource(IReferenceClock** clock) override {
        if (clock == nullptr)
            return E_POINTER;
        std::lock_guard<std::mutex> lock(state_->mutex);
        *clock = state_->clock;
        if (*clock != nullptr)
            (*clock)->AddRef();
        return *clock != nullptr ? S_OK : kVfwENoClock;
    }

    // IBaseFilter
    HRESULT STDMETHODCALLTYPE EnumPins(IEnumPins** enumerator) override {
        if (enumerator == nullptr)
            return E_POINTER;
        if (pin_ == nullptr)
            return E_OUTOFMEMORY;
        *enumerator = new (std::nothrow) class EnumPins(pin_);
        return *enumerator != nullptr ? S_OK : E_OUTOFMEMORY;
    }
    HRESULT STDMETHODCALLTYPE FindPin(LPCWSTR id, IPin** pin) override {
        if (id == nullptr || pin == nullptr)
            return E_POINTER;
        if (wcscmp(id, L"Output") == 0 && pin_ != nullptr) {
            *pin = static_cast<IPin*>(pin_);
            pin_->AddRef();
            return S_OK;
        }
        *pin = nullptr;
        return E_INVALIDARG;
    }
    HRESULT STDMETHODCALLTYPE QueryFilterInfo(FILTER_INFO* info) override {
        if (info == nullptr)
            return E_POINTER;
        std::lock_guard<std::mutex> lock(state_->mutex);
        wcscpy_s(info->achName, state_->filterName);
        info->pGraph = state_->graph;
        if (info->pGraph != nullptr)
            info->pGraph->AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE JoinFilterGraph(IFilterGraph* graph,
                                              LPCWSTR name) override {
        std::lock_guard<std::mutex> lock(state_->mutex);
        state_->graph = graph;  // sem AddRef: o grafo é dono do filtro
        if (name != nullptr && name[0] != L'\0')
            wcscpy_s(state_->filterName, name);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE QueryVendorInfo(LPWSTR* vendorInfo) override {
        if (vendorInfo == nullptr)
            return E_POINTER;
        *vendorInfo = nullptr;
        return E_NOTIMPL;
    }

private:
    HRESULT CommitAllocator() {
        std::lock_guard<std::mutex> lock(state_->mutex);
        if (state_->allocator != nullptr && !state_->allocatorCommitted) {
            const HRESULT hr = state_->allocator->Commit();
            if (FAILED(hr))
                return hr;
            state_->allocatorCommitted = true;
        }
        return S_OK;
    }

    LONG refCount_ = 1;
    std::shared_ptr<FilterState> state_;
    TayCamPin* pin_ = nullptr;
};

// ---------- Class factory ----------

class TayCamClassFactory final : public IClassFactory {
public:
    TayCamClassFactory() { g_objectCount++; }
    ~TayCamClassFactory() { g_objectCount--; }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (ppv == nullptr)
            return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&refCount_));
    }
    ULONG STDMETHODCALLTYPE Release() override {
        const LONG count = InterlockedDecrement(&refCount_);
        if (count == 0)
            delete this;
        return static_cast<ULONG>(count);
    }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID riid,
                                             void** ppv) override {
        if (ppv == nullptr)
            return E_POINTER;
        *ppv = nullptr;
        if (outer != nullptr)
            return CLASS_E_NOAGGREGATION;
        auto* filter = new (std::nothrow) TayCamFilter();
        if (filter == nullptr)
            return E_OUTOFMEMORY;
        const HRESULT hr = filter->QueryInterface(riid, ppv);
        filter->Release();
        return hr;
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override {
        if (lock)
            g_lockCount++;
        else
            g_lockCount--;
        return S_OK;
    }

private:
    LONG refCount_ = 1;
};

// ---------- Registro ----------

HRESULT WriteRegistryString(HKEY key, const wchar_t* valueName,
                            const wchar_t* value) {
    const DWORD bytes =
        static_cast<DWORD>((wcslen(value) + 1) * sizeof(wchar_t));
    const LSTATUS status = RegSetValueExW(
        key, valueName, 0, REG_SZ, reinterpret_cast<const BYTE*>(value),
        bytes);
    return HRESULT_FROM_WIN32(status);
}

HRESULT RegisterComServer(const wchar_t* modulePath) {
    std::wstring clsidKey = L"CLSID\\";
    clsidKey += taycam::shared::kFilterClsidString;
    HKEY key = nullptr;
    LSTATUS status = RegCreateKeyExW(HKEY_CLASSES_ROOT, clsidKey.c_str(), 0,
                                     nullptr, REG_OPTION_NON_VOLATILE,
                                     KEY_WRITE, nullptr, &key, nullptr);
    if (status != ERROR_SUCCESS)
        return HRESULT_FROM_WIN32(status);
    HRESULT hr = WriteRegistryString(key, nullptr, L"TayCam Virtual Camera");
    HKEY inprocKey = nullptr;
    if (SUCCEEDED(hr)) {
        status = RegCreateKeyExW(key, L"InprocServer32", 0, nullptr,
                                 REG_OPTION_NON_VOLATILE, KEY_WRITE, nullptr,
                                 &inprocKey, nullptr);
        hr = HRESULT_FROM_WIN32(status);
    }
    if (SUCCEEDED(hr))
        hr = WriteRegistryString(inprocKey, nullptr, modulePath);
    if (SUCCEEDED(hr))
        hr = WriteRegistryString(inprocKey, L"ThreadingModel", L"Both");
    if (inprocKey != nullptr)
        RegCloseKey(inprocKey);
    RegCloseKey(key);
    return hr;
}

HRESULT RegisterInCaptureCategory() {
    IFilterMapper2* mapper = nullptr;
    HRESULT hr = CoCreateInstance(CLSID_FilterMapper2, nullptr,
                                  CLSCTX_INPROC_SERVER, IID_IFilterMapper2,
                                  reinterpret_cast<void**>(&mapper));
    if (FAILED(hr))
        return hr;

    // const_cast: a constness de REGPINTYPES/REGFILTERPINS varia entre
    // versões do Windows SDK; assim compila nas duas.
    REGPINTYPES mediaTypes[] = {
        {const_cast<GUID*>(&MEDIATYPE_Video),
         const_cast<GUID*>(&MEDIASUBTYPE_NV12)},
        {const_cast<GUID*>(&MEDIATYPE_Video),
         const_cast<GUID*>(&MEDIASUBTYPE_RGB32)},
    };
    REGFILTERPINS2 pin{};
    pin.dwFlags = REG_PINFLAG_B_OUTPUT;
    pin.cInstances = 1;
    pin.nMediaTypes = 2;
    pin.lpMediaType = mediaTypes;
    pin.nMediums = 0;
    pin.lpMedium = nullptr;
    pin.clsPinCategory = const_cast<GUID*>(&PIN_CATEGORY_CAPTURE);

    REGFILTER2 filter{};
    filter.dwVersion = 2;
    filter.dwMerit = MERIT_NORMAL;
    filter.cPins2 = 1;
    filter.rgPins2 = &pin;

    hr = mapper->RegisterFilter(kClsidTayCamFilter,
                                taycam::shared::kFilterFriendlyName, nullptr,
                                &CLSID_VideoInputDeviceCategory, nullptr,
                                &filter);
    mapper->Release();
    return hr;
}

HRESULT UnregisterFromCaptureCategory() {
    IFilterMapper2* mapper = nullptr;
    HRESULT hr = CoCreateInstance(CLSID_FilterMapper2, nullptr,
                                  CLSCTX_INPROC_SERVER, IID_IFilterMapper2,
                                  reinterpret_cast<void**>(&mapper));
    if (FAILED(hr))
        return hr;
    hr = mapper->UnregisterFilter(&CLSID_VideoInputDeviceCategory, nullptr,
                                  kClsidTayCamFilter);
    mapper->Release();
    // Já removido não é erro para o "desregistrar e limpar tudo".
    if (hr == HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND))
        hr = S_OK;
    return hr;
}

}  // namespace

// ---------- Exports COM ----------

extern "C" BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, void*) {
    if (reason == DLL_PROCESS_ATTACH) {
        g_instance = instance;
        DisableThreadLibraryCalls(instance);
    }
    return TRUE;
}

extern "C" HRESULT __stdcall DllGetClassObject(REFCLSID clsid, REFIID riid,
                                               void** ppv) {
    if (ppv == nullptr)
        return E_POINTER;
    *ppv = nullptr;
    if (clsid != kClsidTayCamFilter)
        return CLASS_E_CLASSNOTAVAILABLE;
    auto* factory = new (std::nothrow) TayCamClassFactory();
    if (factory == nullptr)
        return E_OUTOFMEMORY;
    const HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

extern "C" HRESULT __stdcall DllCanUnloadNow() {
    return (g_objectCount.load() == 0 && g_lockCount.load() == 0) ? S_OK
                                                                   : S_FALSE;
}

extern "C" HRESULT __stdcall DllRegisterServer() {
    wchar_t modulePath[MAX_PATH];
    if (GetModuleFileNameW(g_instance, modulePath, MAX_PATH) == 0)
        return HRESULT_FROM_WIN32(GetLastError());

    HRESULT hr = RegisterComServer(modulePath);
    if (FAILED(hr))
        return hr;

    // IFilterMapper2 precisa de COM inicializado; se o processo chamador já
    // inicializou (inclusive com outro modelo), usa como está.
    const HRESULT initHr =
        CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    hr = RegisterInCaptureCategory();
    if (SUCCEEDED(initHr))
        CoUninitialize();
    return hr;
}

extern "C" HRESULT __stdcall DllUnregisterServer() {
    const HRESULT initHr =
        CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    HRESULT hr = UnregisterFromCaptureCategory();
    if (SUCCEEDED(initHr))
        CoUninitialize();

    std::wstring clsidKey = L"CLSID\\";
    clsidKey += taycam::shared::kFilterClsidString;
    const LSTATUS status = RegDeleteTreeW(HKEY_CLASSES_ROOT, clsidKey.c_str());
    if (status != ERROR_SUCCESS && status != ERROR_FILE_NOT_FOUND &&
        SUCCEEDED(hr))
        hr = HRESULT_FROM_WIN32(status);
    return hr;
}
