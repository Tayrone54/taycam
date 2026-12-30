using System.Runtime.InteropServices;
using TayCam.Core.Diagnostics;
using TayCam.Core.Models;

namespace TayCam.Windows.Services;

/// <summary>
/// Reprodução do PCM s16le do iPhone via winmm waveOut (P/Invoke, sem
/// dependência). Buffer curto de propósito: latência baixa vale mais que
/// sincronia perfeita; o PTS do protocolo é usado só para descartar áudio
/// muito atrasado em relação ao último frame de vídeo.
/// </summary>
public sealed class WaveOutAudio : IDisposable
{
    private const int MaxQueuedBuffers = 8;

    private readonly FileLogger _log;
    private IntPtr _handle;
    private AudioConfigMessage? _config;
    private readonly Queue<(IntPtr Header, GCHandle Pin)> _queued = new();
    private readonly object _lock = new();
    private double _volume = 0.8;
    private bool _muted;

    public WaveOutAudio(FileLogger log) => _log = log;

    public bool IsOpen => _handle != IntPtr.Zero;

    public double Volume
    {
        get => _volume;
        set { _volume = Math.Clamp(value, 0, 1); ApplyVolume(); }
    }

    public bool Muted
    {
        get => _muted;
        set { _muted = value; ApplyVolume(); }
    }

    public void Configure(AudioConfigMessage config)
    {
        lock (_lock)
        {
            if (_config is not null
                && _config.SampleRate == config.SampleRate
                && _config.Channels == config.Channels
                && IsOpen)
                return;
            CloseLocked();
            _config = config;

            var format = new WaveFormatEx
            {
                FormatTag = 1, // WAVE_FORMAT_PCM
                Channels = (ushort)config.Channels,
                SamplesPerSec = (uint)config.SampleRate,
                BitsPerSample = (ushort)config.BitsPerSample,
                BlockAlign = (ushort)(config.Channels * config.BitsPerSample / 8),
            };
            format.AvgBytesPerSec = format.SamplesPerSec * format.BlockAlign;
            format.Size = 0;

            var result = waveOutOpen(out _handle, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0);
            if (result != 0)
            {
                _handle = IntPtr.Zero;
                _log.Warn($"waveOutOpen falhou (código {result}); áudio do iPhone desativado.");
                return;
            }
            ApplyVolumeLocked();
            _log.Info($"Áudio aberto: {config.SampleRate} Hz, {config.Channels} canal(is), PCM s16le.");
        }
    }

    public void Enqueue(byte[] pcm)
    {
        lock (_lock)
        {
            if (!IsOpen || pcm.Length == 0)
                return;
            ReapDoneBuffersLocked();
            if (_queued.Count >= MaxQueuedBuffers)
                return; // atrasado: descarta em vez de acumular

            var pin = GCHandle.Alloc(pcm, GCHandleType.Pinned);
            var header = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHdr>());
            var waveHdr = new WaveHdr
            {
                Data = pin.AddrOfPinnedObject(),
                BufferLength = (uint)pcm.Length,
            };
            Marshal.StructureToPtr(waveHdr, header, false);
            if (waveOutPrepareHeader(_handle, header, (uint)Marshal.SizeOf<WaveHdr>()) != 0
                || waveOutWrite(_handle, header, (uint)Marshal.SizeOf<WaveHdr>()) != 0)
            {
                Marshal.FreeHGlobal(header);
                pin.Free();
                return;
            }
            _queued.Enqueue((header, pin));
        }
    }

    public void Stop()
    {
        lock (_lock)
            CloseLocked();
    }

    private void ReapDoneBuffersLocked()
    {
        while (_queued.Count > 0)
        {
            var (header, pin) = _queued.Peek();
            var waveHdr = Marshal.PtrToStructure<WaveHdr>(header);
            if ((waveHdr.Flags & WhdrDone) == 0)
                break;
            _queued.Dequeue();
            waveOutUnprepareHeader(_handle, header, (uint)Marshal.SizeOf<WaveHdr>());
            Marshal.FreeHGlobal(header);
            pin.Free();
        }
    }

    private void CloseLocked()
    {
        if (!IsOpen)
            return;
        waveOutReset(_handle);
        while (_queued.Count > 0)
        {
            var (header, pin) = _queued.Dequeue();
            waveOutUnprepareHeader(_handle, header, (uint)Marshal.SizeOf<WaveHdr>());
            Marshal.FreeHGlobal(header);
            pin.Free();
        }
        waveOutClose(_handle);
        _handle = IntPtr.Zero;
        _config = null;
    }

    private void ApplyVolume()
    {
        lock (_lock)
            ApplyVolumeLocked();
    }

    private void ApplyVolumeLocked()
    {
        if (!IsOpen)
            return;
        var level = _muted ? 0 : (uint)(_volume * 0xFFFF);
        waveOutSetVolume(_handle, level | level << 16);
    }

    public void Dispose() => Stop();

    // ---- winmm ----
    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint WhdrDone = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveOutOpen(
        out IntPtr handle, uint deviceId, ref WaveFormatEx format,
        IntPtr callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll")]
    private static extern uint waveOutPrepareHeader(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveOutWrite(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveOutReset(IntPtr handle);

    [DllImport("winmm.dll")]
    private static extern uint waveOutClose(IntPtr handle);

    [DllImport("winmm.dll")]
    private static extern uint waveOutSetVolume(IntPtr handle, uint volume);
}
