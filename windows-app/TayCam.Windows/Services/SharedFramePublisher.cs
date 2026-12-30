using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using TayCam.Core.Diagnostics;
using TayCam.Core.VirtualCamera;

namespace TayCam.Windows.Services;

/// <summary>
/// Publica o frame NV12 mais recente na memória compartilhada que o filtro
/// DirectShow "TayCam" lê em cada aplicativo consumidor
/// (Local\TayCam.SharedFrame.v1 + evento Local\TayCam.FrameReady.v1;
/// layout em virtual-camera/shared/TayCamSharedFrame.h).
///
/// Um escritor, múltiplos leitores, sem fila: cada Publish sobrescreve o
/// frame anterior usando sequence-lock (sequence ímpar = escrevendo,
/// par = pronto). Se o TayCam fechar ou parar de publicar, o heartbeat
/// (QueryPerformanceCounter) envelhece e os consumidores mostram o quadro
/// de espera em vez de travar.
/// </summary>
public sealed class SharedFramePublisher : IDisposable
{
    private readonly FileLogger _log;
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private readonly EventWaitHandle _frameReady;
    private ulong _sequence;
    private bool _disposed;

    public SharedFramePublisher(FileLogger log)
    {
        _log = log;
        _mapping = MemoryMappedFile.CreateOrOpen(
            SharedFrameLayout.MappingName, SharedFrameLayout.MappingBytes);
        _view = _mapping.CreateViewAccessor(
            0, SharedFrameLayout.MappingBytes, MemoryMappedFileAccess.ReadWrite);
        _frameReady = new EventWaitHandle(
            initialState: false, EventResetMode.AutoReset,
            SharedFrameLayout.FrameReadyEventName);
        WriteHeader(width: 0, height: 0, fps: 0, ptsMicroseconds: 0,
            payloadBytes: 0, hasFrame: false);
        _log.Info("Publicador da câmera virtual criado (memória compartilhada).");
    }

    /// <summary>Publica um frame NV12 contíguo (Y + UV, strides = largura).</summary>
    public void Publish(byte[] nv12, int width, int height, double fps,
        long ptsMicroseconds)
    {
        if (_disposed || !SharedFrameLayout.IsValidSize(width, height))
            return;
        var payloadBytes = SharedFrameLayout.PayloadBytes(width, height);
        if (nv12.Length < payloadBytes)
            return;

        // Sequence ímpar: leitores esperam/descartam cópias em andamento.
        _sequence++;
        _view.Write(SharedFrameLayout.OffsetSequence, _sequence);
        Thread.MemoryBarrier();

        _view.WriteArray(SharedFrameLayout.OffsetPayload, nv12, 0, payloadBytes);
        WriteHeader(width, height, fps, ptsMicroseconds, payloadBytes,
            hasFrame: true);

        // Sequence par: frame consistente disponível.
        Thread.MemoryBarrier();
        _sequence++;
        _view.Write(SharedFrameLayout.OffsetSequence, _sequence);
        Thread.MemoryBarrier();
        _frameReady.Set();
    }

    private void WriteHeader(int width, int height, double fps,
        long ptsMicroseconds, int payloadBytes, bool hasFrame)
    {
        var (fpsNum, fpsDen) = FpsToRational(fps);
        _view.Write(SharedFrameLayout.OffsetMagic, SharedFrameLayout.Magic);
        _view.Write(SharedFrameLayout.OffsetVersion, SharedFrameLayout.Version);
        _view.Write(SharedFrameLayout.OffsetHeaderBytes,
            (uint)SharedFrameLayout.HeaderBytes);
        _view.Write(SharedFrameLayout.OffsetWidth, (uint)width);
        _view.Write(SharedFrameLayout.OffsetHeight, (uint)height);
        _view.Write(SharedFrameLayout.OffsetFpsNum, fpsNum);
        _view.Write(SharedFrameLayout.OffsetFpsDen, fpsDen);
        _view.Write(SharedFrameLayout.OffsetPixelFormat,
            SharedFrameLayout.PixelFormatNv12);
        _view.Write(SharedFrameLayout.OffsetPtsMicroseconds, ptsMicroseconds);
        _view.Write(SharedFrameLayout.OffsetPayloadBytes, (uint)payloadBytes);
        _view.Write(SharedFrameLayout.OffsetStrideY, (uint)width);
        _view.Write(SharedFrameLayout.OffsetStrideUV, (uint)width);
        _view.Write(SharedFrameLayout.OffsetReserved0, 0u);
        // Stopwatch.GetTimestamp() é o QueryPerformanceCounter no Windows:
        // o mesmo relógio que o filtro C++ usa para medir o heartbeat.
        _view.Write(SharedFrameLayout.OffsetWriterHeartbeatQpc,
            hasFrame ? Stopwatch.GetTimestamp() : 0L);
        _view.Write(SharedFrameLayout.OffsetWriterPid,
            (uint)Environment.ProcessId);
        _view.Write(SharedFrameLayout.OffsetFlags,
            hasFrame ? SharedFrameLayout.FlagHasFrame : 0u);
    }

    private static (uint Num, uint Den) FpsToRational(double fps)
    {
        if (fps <= 0 || double.IsNaN(fps))
            return (30, 1);
        // fps do iPhone são inteiros ou frações simples (ex.: 29.97).
        var num = (uint)Math.Round(fps * 1001);
        return (num, 1001);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            // Sinaliza "sem frame" para os consumidores irem direto ao
            // quadro de espera, sem esperar o heartbeat envelhecer.
            _sequence++;
            _view.Write(SharedFrameLayout.OffsetSequence, _sequence);
            Thread.MemoryBarrier();
            WriteHeader(0, 0, 0, 0, 0, hasFrame: false);
            Thread.MemoryBarrier();
            _sequence++;
            _view.Write(SharedFrameLayout.OffsetSequence, _sequence);
            _frameReady.Set();
        }
        catch
        {
            // Encerramento best-effort: o heartbeat velho cobre o resto.
        }
        _frameReady.Dispose();
        _view.Dispose();
        _mapping.Dispose();
    }
}
