using System.IO;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using TayCam.Core.Diagnostics;
using TayCam.Core.Models;
using TayCam.Core.Protocol;
using TayCam.Core.VirtualCamera;

namespace TayCam.Windows.Services;

public sealed record DecodedFrame(byte[] Bgra, int Width, int Height, long PtsMicroseconds);

/// <summary>Frame NV12 contíguo (Y + UV) já com rotação/espelhamento, para a câmera virtual.</summary>
public sealed record Nv12Frame(byte[] Data, int Width, int Height, double Fps, long PtsMicroseconds);

/// <summary>
/// Decoder H.264/HEVC Annex B via FFmpeg com aceleração por hardware
/// (d3d11va → cuda/NVDEC → dxva2 → software). Fila limitada de 3 frames:
/// atrasou, descarta em vez de acumular latência. Saída BGRA para o preview,
/// com rotação/espelhamento dos metadados aplicados na conversão.
/// </summary>
public sealed unsafe class FfmpegDecoder : IDisposable
{
    private const int MaxQueuedFrames = 3;

    private readonly FileLogger _log;
    private readonly BlockingCollection<WireFrame> _queue = new(MaxQueuedFrames);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;
    private VideoConfigMessage? _pendingConfig;
    private readonly object _configLock = new();
    private bool _needsKeyframe = true;
    private string _activePath = "—";

    public FfmpegDecoder(FileLogger log)
    {
        _log = log;
        _worker = Task.Run(WorkerLoop);
    }

    public event Action<DecodedFrame>? FrameDecoded;
    /// <summary>Frame NV12 para a câmera virtual (só quando PublishNv12 está ligado).</summary>
    public event Action<Nv12Frame>? Nv12FrameDecoded;

    /// <summary>
    /// Liga a produção do NV12 (antes da conversão BGRA do preview, depois da
    /// transferência GPU→CPU). Desligado, o decoder não gasta CPU com isso.
    /// </summary>
    public volatile bool PublishNv12;
    public event Action<string>? ActivePathChanged;
    public event Action<string>? DecoderError;
    /// <summary>Disparado quando um frame é descartado ou a sincronia se perde.</summary>
    public event Action? KeyframeNeeded;

    public string ActivePath => _activePath;
    public long DroppedFrames { get; private set; }
    public bool IsFfmpegAvailable => FfmpegLoader.IsAvailable;
    public string? FfmpegError => FfmpegLoader.Error;

    /// <summary>Novo VIDEO_CONFIG: reinicia o decoder no próximo frame e pede keyframe.</summary>
    public void Configure(VideoConfigMessage config)
    {
        lock (_configLock)
            _pendingConfig = config;
        _needsKeyframe = true;
        KeyframeNeeded?.Invoke();
    }

    public void Enqueue(WireFrame frame)
    {
        if (_needsKeyframe && !frame.Flags.HasFlag(FrameFlags.Keyframe))
        {
            DroppedFrames++;
            return;
        }
        if (!_queue.TryAdd(frame))
        {
            // Fila cheia = estamos atrasados. Descarta o frame novo e, se ele
            // era referência (P-frame), o próximo precisa ser keyframe.
            DroppedFrames++;
            if (!frame.Flags.HasFlag(FrameFlags.Keyframe))
            {
                _needsKeyframe = true;
                KeyframeNeeded?.Invoke();
            }
        }
    }

    private void WorkerLoop()
    {
        AVCodecContext* codecContext = null;
        AVPacket* packet = null;
        AVFrame* frame = null;
        AVFrame* cpuFrame = null;
        SwsContext* sws = null;
        var swsWidth = 0;
        var swsHeight = 0;
        var swsFormat = AVPixelFormat.AV_PIX_FMT_NONE;
        SwsContext* swsNv12 = null;
        var swsNv12Width = 0;
        var swsNv12Height = 0;
        var swsNv12Format = AVPixelFormat.AV_PIX_FMT_NONE;
        VideoConfigMessage? currentConfig = null;
        // Mantém o delegate get_format vivo enquanto o contexto existir.
        AVCodecContext_get_format? getFormat = null;
        var hwPixelFormat = AVPixelFormat.AV_PIX_FMT_NONE;

        void CloseCodec()
        {
            if (sws is not null) { ffmpeg.sws_freeContext(sws); sws = null; }
            if (swsNv12 is not null) { ffmpeg.sws_freeContext(swsNv12); swsNv12 = null; }
            if (cpuFrame is not null) { var f = cpuFrame; ffmpeg.av_frame_free(&f); cpuFrame = null; }
            if (frame is not null) { var f = frame; ffmpeg.av_frame_free(&f); frame = null; }
            if (packet is not null) { var p = packet; ffmpeg.av_packet_free(&p); packet = null; }
            if (codecContext is not null)
            {
                var c = codecContext;
                ffmpeg.avcodec_free_context(&c);
                codecContext = null;
            }
            getFormat = null;
        }

        bool OpenCodec(VideoConfigMessage config)
        {
            CloseCodec();
            var codecId = config.Codec == "hevc" ? AVCodecID.AV_CODEC_ID_HEVC : AVCodecID.AV_CODEC_ID_H264;
            var codec = ffmpeg.avcodec_find_decoder(codecId);
            if (codec is null)
            {
                DecoderError?.Invoke($"FFmpeg sem decoder para {config.Codec}.");
                return false;
            }

            // Tenta hardware nesta ordem; software é o último recurso.
            var attempts = new (AVHWDeviceType Type, AVPixelFormat Format, string Label)[]
            {
                (AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, AVPixelFormat.AV_PIX_FMT_D3D11, "D3D11VA (GPU)"),
                (AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA, AVPixelFormat.AV_PIX_FMT_CUDA, "NVDEC/CUDA (GPU)"),
                (AVHWDeviceType.AV_HWDEVICE_TYPE_DXVA2, AVPixelFormat.AV_PIX_FMT_DXVA2_VLD, "DXVA2 (GPU)"),
            };

            foreach (var attempt in attempts)
            {
                AVBufferRef* hwDevice = null;
                if (ffmpeg.av_hwdevice_ctx_create(&hwDevice, attempt.Type, null, null, 0) < 0)
                    continue;

                codecContext = ffmpeg.avcodec_alloc_context3(codec);
                codecContext->hw_device_ctx = ffmpeg.av_buffer_ref(hwDevice);
                ffmpeg.av_buffer_unref(&hwDevice);
                hwPixelFormat = attempt.Format;
                var wanted = attempt.Format;
                getFormat = (_, formats) =>
                {
                    for (var p = formats; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
                        if (*p == wanted)
                            return wanted;
                    return AVPixelFormat.AV_PIX_FMT_NONE;
                };
                codecContext->get_format = getFormat;
                ApplyLowLatencyAndExtradata(codecContext, config);
                if (ffmpeg.avcodec_open2(codecContext, codec, null) >= 0)
                {
                    SetActivePath(attempt.Label);
                    packet = ffmpeg.av_packet_alloc();
                    frame = ffmpeg.av_frame_alloc();
                    cpuFrame = ffmpeg.av_frame_alloc();
                    return true;
                }
                var failed = codecContext;
                ffmpeg.avcodec_free_context(&failed);
                codecContext = null;
                getFormat = null;
            }

            // Fallback por software.
            codecContext = ffmpeg.avcodec_alloc_context3(codec);
            hwPixelFormat = AVPixelFormat.AV_PIX_FMT_NONE;
            ApplyLowLatencyAndExtradata(codecContext, config);
            if (ffmpeg.avcodec_open2(codecContext, codec, null) < 0)
            {
                var failed = codecContext;
                ffmpeg.avcodec_free_context(&failed);
                codecContext = null;
                DecoderError?.Invoke("FFmpeg não conseguiu abrir o decoder de vídeo.");
                return false;
            }
            SetActivePath("Software (CPU)");
            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            cpuFrame = ffmpeg.av_frame_alloc();
            return true;
        }

        try
        {
            foreach (var wireFrame in _queue.GetConsumingEnumerable(_cts.Token))
            {
                VideoConfigMessage? pending;
                lock (_configLock)
                {
                    pending = _pendingConfig;
                    _pendingConfig = null;
                }
                if (pending is not null)
                {
                    currentConfig = pending;
                    if (!OpenCodec(pending))
                        continue;
                    _needsKeyframe = true;
                }
                if (codecContext is null || currentConfig is null)
                    continue;
                if (_needsKeyframe && !wireFrame.Flags.HasFlag(FrameFlags.Keyframe))
                {
                    DroppedFrames++;
                    continue;
                }

                DecodeOne(wireFrame);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Error("Decoder FFmpeg falhou", ex);
            DecoderError?.Invoke($"Erro no decoder: {ex.Message}");
        }
        finally
        {
            CloseCodec();
        }

        void DecodeOne(WireFrame wireFrame)
        {
            var payload = wireFrame.Payload;
            // AVPacket exige padding de AV_INPUT_BUFFER_PADDING_SIZE após os dados.
            var padded = new byte[payload.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE];
            payload.CopyTo(padded, 0);
            fixed (byte* dataPtr = padded)
            {
                packet->data = dataPtr;
                packet->size = payload.Length;
                packet->pts = wireFrame.PtsMicroseconds;
                packet->dts = wireFrame.PtsMicroseconds;
                packet->flags = wireFrame.Flags.HasFlag(FrameFlags.Keyframe) ? ffmpeg.AV_PKT_FLAG_KEY : 0;

                var sendResult = ffmpeg.avcodec_send_packet(codecContext, packet);
                if (sendResult < 0 && sendResult != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    _needsKeyframe = true;
                    KeyframeNeeded?.Invoke();
                    return;
                }

                while (ffmpeg.avcodec_receive_frame(codecContext, frame) >= 0)
                {
                    _needsKeyframe = false;
                    EmitFrame(frame, wireFrame);
                    ffmpeg.av_frame_unref(frame);
                }
            }
        }

        void EmitFrame(AVFrame* decoded, WireFrame wireFrame)
        {
            AVFrame* source = decoded;
            if (hwPixelFormat != AVPixelFormat.AV_PIX_FMT_NONE
                && decoded->format == (int)hwPixelFormat)
            {
                // Superfície de GPU → memória de CPU para o sws_scale.
                ffmpeg.av_frame_unref(cpuFrame);
                if (ffmpeg.av_hwframe_transfer_data(cpuFrame, decoded, 0) < 0)
                {
                    _needsKeyframe = true;
                    KeyframeNeeded?.Invoke();
                    return;
                }
                cpuFrame->pts = decoded->pts;
                source = cpuFrame;
            }

            var width = source->width;
            var height = source->height;
            if (width <= 0 || height <= 0)
                return;
            var sourceFormat = (AVPixelFormat)source->format;

            if (PublishNv12)
                EmitNv12(source, sourceFormat, width, height, wireFrame);
            if (sws is null || swsWidth != width || swsHeight != height || swsFormat != sourceFormat)
            {
                if (sws is not null)
                    ffmpeg.sws_freeContext(sws);
                sws = ffmpeg.sws_getContext(
                    width, height, sourceFormat,
                    width, height, AVPixelFormat.AV_PIX_FMT_BGRA,
                    ffmpeg.SWS_BILINEAR, null, null, null);
                swsWidth = width;
                swsHeight = height;
                swsFormat = sourceFormat;
            }
            if (sws is null)
                return;

            var stride = width * 4;
            var bgra = new byte[stride * height];
            fixed (byte* dstPtr = bgra)
            {
                var dstData = new byte*[] { dstPtr, null, null, null };
                var dstStride = new[] { stride, 0, 0, 0 };
                var srcData = new byte*[]
                {
                    source->data[0], source->data[1], source->data[2], source->data[3],
                };
                var srcStride = new[]
                {
                    source->linesize[0], source->linesize[1],
                    source->linesize[2], source->linesize[3],
                };
                ffmpeg.sws_scale(sws, srcData, srcStride, 0, height, dstData, dstStride);
            }

            var rotation = wireFrame.Flags.RotationDegrees();
            var mirrored = wireFrame.Flags.HasFlag(FrameFlags.Mirrored);
            if (rotation != 0 || mirrored)
                (bgra, width, height) = Transform(bgra, width, height, rotation, mirrored);

            FrameDecoded?.Invoke(new DecodedFrame(bgra, width, height, wireFrame.PtsMicroseconds));
        }

        void EmitNv12(AVFrame* source, AVPixelFormat sourceFormat,
            int width, int height, WireFrame wireFrame)
        {
            // NV12 exige dimensões pares; o iPhone já entrega pares, o corte
            // de 1 pixel só protege formatos exóticos.
            var evenWidth = width & ~1;
            var evenHeight = height & ~1;
            if (evenWidth <= 0 || evenHeight <= 0)
                return;
            var nv12 = new byte[SharedFrameLayout.PayloadBytes(evenWidth, evenHeight)];

            if (sourceFormat == AVPixelFormat.AV_PIX_FMT_NV12
                && evenWidth == width && evenHeight == height)
            {
                // Caminho comum (hardware entrega NV12): copia os planos
                // respeitando o stride de origem, sem conversão.
                CopyPlane(source->data[0], source->linesize[0], nv12, 0,
                    width, height);
                CopyPlane(source->data[1], source->linesize[1], nv12,
                    width * height, width, height / 2);
            }
            else
            {
                if (swsNv12 is null || swsNv12Width != width
                    || swsNv12Height != height || swsNv12Format != sourceFormat)
                {
                    if (swsNv12 is not null)
                        ffmpeg.sws_freeContext(swsNv12);
                    swsNv12 = ffmpeg.sws_getContext(
                        width, height, sourceFormat,
                        evenWidth, evenHeight, AVPixelFormat.AV_PIX_FMT_NV12,
                        ffmpeg.SWS_BILINEAR, null, null, null);
                    swsNv12Width = width;
                    swsNv12Height = height;
                    swsNv12Format = sourceFormat;
                }
                if (swsNv12 is null)
                    return;
                fixed (byte* dstPtr = nv12)
                {
                    var dstData = new byte*[]
                    {
                        dstPtr, dstPtr + evenWidth * evenHeight, null, null,
                    };
                    var dstStride = new[] { evenWidth, evenWidth, 0, 0 };
                    var srcData = new byte*[]
                    {
                        source->data[0], source->data[1],
                        source->data[2], source->data[3],
                    };
                    var srcStride = new[]
                    {
                        source->linesize[0], source->linesize[1],
                        source->linesize[2], source->linesize[3],
                    };
                    ffmpeg.sws_scale(swsNv12, srcData, srcStride, 0, height,
                        dstData, dstStride);
                }
            }

            var rotation = wireFrame.Flags.RotationDegrees();
            var mirrored = wireFrame.Flags.HasFlag(FrameFlags.Mirrored);
            var (data, outWidth, outHeight) = Nv12Transform.Apply(
                nv12, evenWidth, evenHeight, rotation, mirrored);
            var fps = currentConfig?.Fps is > 0 ? currentConfig.Fps : 30;
            Nv12FrameDecoded?.Invoke(new Nv12Frame(
                data, outWidth, outHeight, fps, wireFrame.PtsMicroseconds));
        }

        static void CopyPlane(byte* source, int sourceStride, byte[] destination,
            int destinationOffset, int rowBytes, int rows)
        {
            for (var row = 0; row < rows; row++)
            {
                Marshal.Copy(
                    (IntPtr)(source + row * sourceStride),
                    destination, destinationOffset + row * rowBytes, rowBytes);
            }
        }
    }

    private void ApplyLowLatencyAndExtradata(AVCodecContext* context, VideoConfigMessage config)
    {
        // Sem buffer de reordenação: o stream não tem B-frames por desenho.
        context->thread_count = 1;
        context->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        context->width = config.Width;
        context->height = config.Height;

        if (config.ParameterSets.Count == 0)
            return;
        // Extradata em Annex B: parameter sets com start codes.
        using var stream = new MemoryStream();
        foreach (var base64 in config.ParameterSets)
        {
            byte[] set;
            try { set = Convert.FromBase64String(base64); }
            catch { continue; }
            stream.Write(new byte[] { 0, 0, 0, 1 });
            stream.Write(set);
        }
        var extradata = stream.ToArray();
        if (extradata.Length == 0)
            return;
        var buffer = (byte*)ffmpeg.av_mallocz(
            (ulong)(extradata.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
        Marshal.Copy(extradata, 0, (IntPtr)buffer, extradata.Length);
        context->extradata = buffer;
        context->extradata_size = extradata.Length;
    }

    /// <summary>Rotação/espelhamento em software (só quando os metadados pedem).</summary>
    private static (byte[] Pixels, int Width, int Height) Transform(
        byte[] bgra, int width, int height, int rotationDegrees, bool mirrored)
    {
        var swap = rotationDegrees is 90 or 270;
        var outWidth = swap ? height : width;
        var outHeight = swap ? width : height;
        var output = new byte[bgra.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var sx = mirrored ? width - 1 - x : x;
                var (dx, dy) = rotationDegrees switch
                {
                    90 => (height - 1 - y, x),
                    180 => (width - 1 - x, height - 1 - y),
                    270 => (y, width - 1 - x),
                    _ => (x, y),
                };
                var src = (y * width + sx) * 4;
                var dst = (dy * outWidth + dx) * 4;
                output[dst] = bgra[src];
                output[dst + 1] = bgra[src + 1];
                output[dst + 2] = bgra[src + 2];
                output[dst + 3] = bgra[src + 3];
            }
        }
        return (output, outWidth, outHeight);
    }

    private void SetActivePath(string label)
    {
        _activePath = label;
        _log.Info($"Decoder ativo: {label}");
        ActivePathChanged?.Invoke(label);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _queue.CompleteAdding();
        try { _worker.Wait(TimeSpan.FromSeconds(3)); } catch { /* encerramento best-effort */ }
        _queue.Dispose();
        _cts.Dispose();
    }
}

/// <summary>
/// Localiza as DLLs nativas do FFmpeg 7.1 nesta ordem: pasta do executável,
/// FFmpeg embutido extraído em %LOCALAPPDATA%\TayCam\ffmpeg\&lt;versão&gt;
/// (build portátil, ver EmbeddedNatives), %LOCALAPPDATA%\TayCam\ffmpeg e
/// variável TAYCAM_FFMPEG_DIR.
/// </summary>
public static class FfmpegLoader
{
    private static readonly Lazy<string?> LoadedError = new(Load);

    public static bool IsAvailable => LoadedError.Value is null;
    public static string? Error => LoadedError.Value;

    public static void EnsureLoaded() => _ = LoadedError.Value;

    private static string? Load()
    {
        var candidates = new List<string> { AppContext.BaseDirectory };
        // Build portátil: extrai (uma vez, com verificação de hash) o
        // FFmpeg embutido e procura nele antes das pastas manuais.
        var extracted = EmbeddedNatives.EnsureFfmpegExtracted(FileLogger.Default());
        if (extracted is not null)
            candidates.Add(extracted);
        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TayCam", "ffmpeg"));
        var fromEnvironment = Environment.GetEnvironmentVariable("TAYCAM_FFMPEG_DIR");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
            candidates.Add(fromEnvironment);

        foreach (var directory in candidates)
        {
            try
            {
                if (!Directory.Exists(directory))
                    continue;
                if (!Directory.EnumerateFiles(directory, "avcodec-*.dll").Any())
                    continue;
                ffmpeg.RootPath = directory;
                // Força o carregamento para validar já na inicialização.
                _ = ffmpeg.avcodec_version();
                return null;
            }
            catch
            {
                // Tenta o próximo candidato.
            }
        }
        return "FFmpeg não encontrado. O TayCam-v0.1.0.exe portátil já embute o " +
               "FFmpeg 7.1; neste build de desenvolvimento, coloque as DLLs do " +
               "FFmpeg 7.1 (build shared, win64) ao lado do executável, em " +
               "%LOCALAPPDATA%\\TayCam\\ffmpeg, ou aponte a variável de " +
               "ambiente TAYCAM_FFMPEG_DIR para a pasta delas.";
    }
}
