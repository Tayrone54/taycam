using System.Diagnostics;
using System.Net.Sockets;
using TayCam.Core.Models;

namespace TayCam.Core.Protocol;

public sealed class SessionStats
{
    public double ReceivedFps { get; internal set; }
    public double ReceivedBitrateBps { get; internal set; }
    public long VideoFramesReceived { get; internal set; }
    public long BytesReceived { get; internal set; }
    public double? RoundTripMilliseconds { get; internal set; }
}

/// <summary>
/// Sessão TayCam sobre um stream já conectado (Wi-Fi direto ou túnel usbmuxd;
/// o protocolo é idêntico). Faz handshake, distribui mensagens por eventos,
/// mede FPS/bitrate/RTT e envia PING a cada segundo.
/// </summary>
public sealed class TayCamSession : IAsyncDisposable
{
    private readonly NetworkStream _stream;
    private readonly TcpClient? _tcpClient;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private ulong _sequence;
    private long _commandCounter;
    private Task? _receiveTask;
    private Task? _pingTask;
    private bool _byeSent;

    // Janela de medição de 1 s para FPS/bitrate recebidos.
    private long _windowStartTimestamp = Stopwatch.GetTimestamp();
    private long _windowFrames;
    private long _windowBytes;

    public TayCamSession(NetworkStream stream, TcpClient? tcpClient = null)
    {
        _stream = stream;
        _tcpClient = tcpClient;
    }

    public HelloIos? Hello { get; private set; }
    public CameraState? State { get; private set; }
    public SessionStats Stats { get; } = new();
    public bool IsConnected => Hello is not null && !_cts.IsCancellationRequested;

    public event Action<HelloIos>? HandshakeCompleted;
    public event Action<CameraState>? StateReceived;
    public event Action<AckMessage>? AckReceived;
    public event Action<ErrorMessage>? ErrorReceived;
    public event Action<VideoConfigMessage>? VideoConfigReceived;
    public event Action<WireFrame>? VideoFrameReceived;
    public event Action<AudioConfigMessage>? AudioConfigReceived;
    public event Action<WireFrame>? AudioFrameReceived;
    public event Action<double>? RoundTripMeasured; // RTT em ms
    public event Action<string?>? Disconnected; // motivo, se houver

    /// <summary>
    /// Envia HELLO_WINDOWS e aguarda HELLO_IOS (ou ERROR) por até
    /// <paramref name="timeout"/>. Depois mantém os loops de recepção e PING.
    /// </summary>
    public async Task<HelloIos> ConnectAsync(
        string transport, string pairingCode, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var hello = new HelloWindows { Transport = transport, PairingCode = pairingCode };
        await SendFrameAsync(MessageType.HelloWindows, FrameFlags.None, TayCamJson.Serialize(hello), cancellationToken);

        var handshake = new TaskCompletionSource<HelloIos>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handshakeCompletion = handshake;
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token), CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            var result = await handshake.Task.WaitAsync(timeoutCts.Token);
            _pingTask = Task.Run(() => PingLoopAsync(_cts.Token), CancellationToken.None);
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await DisposeAsync();
            throw new TimeoutException(
                "O iPhone não respondeu ao handshake. Confira se o TayCam está aberto, " +
                "o código de pareamento e se os dois estão na mesma rede (Wi-Fi) ou o cabo (USB).");
        }
    }

    private TaskCompletionSource<HelloIos>? _handshakeCompletion;

    public async Task<string> SendCommandAsync(CameraStatePatch patch, CancellationToken cancellationToken = default)
    {
        var commandId = $"win-{Interlocked.Increment(ref _commandCounter):D4}";
        var message = new CommandMessage { CommandId = commandId, Origin = "windows", Patch = patch };
        await SendFrameAsync(MessageType.Command, FrameFlags.None, TayCamJson.Serialize(message), cancellationToken);
        return commandId;
    }

    public Task RequestKeyframeAsync(CancellationToken cancellationToken = default) =>
        SendFrameAsync(MessageType.RequestKeyframe, FrameFlags.None, ReadOnlyMemory<byte>.Empty, cancellationToken);

    public async Task SendByeAsync(string reason)
    {
        if (_byeSent)
            return;
        _byeSent = true;
        try
        {
            var payload = TayCamJson.Serialize(new ByeMessage { Reason = reason });
            await SendFrameAsync(MessageType.Bye, FrameFlags.None, payload, CancellationToken.None);
        }
        catch
        {
            // Encerramento é best-effort; o socket fecha em seguida de qualquer forma.
        }
    }

    private async Task SendFrameAsync(
        MessageType type, FrameFlags flags, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var frame = WireProtocol.Encode(type, flags, Interlocked.Increment(ref _sequence) - 1, 0, payload.Span);
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await _stream.WriteAsync(frame, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task PingLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(1000, cancellationToken);
                var ping = new PingMessage { SentAtMicroseconds = NowMicroseconds() };
                await SendFrameAsync(MessageType.Ping, FrameFlags.None, TayCamJson.Serialize(ping), cancellationToken);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            // Falha de envio aparece no loop de recepção como desconexão.
        }
    }

    private static long NowMicroseconds() =>
        Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency;

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var reader = new FrameReader();
        var buffer = new byte[256 * 1024];
        string? disconnectReason = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await _stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    disconnectReason = "O iPhone encerrou a conexão.";
                    break;
                }
                Stats.BytesReceived += read;
                reader.Append(buffer.AsSpan(0, read));
                while (reader.TryReadFrame(out var frame))
                    Dispatch(frame);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            disconnectReason = ex.Message;
            _handshakeCompletion?.TrySetException(ex);
        }
        finally
        {
            if (Hello is null)
                _handshakeCompletion?.TrySetException(
                    new IOException(disconnectReason ?? "Conexão encerrada antes do handshake."));
            Disconnected?.Invoke(disconnectReason);
        }
    }

    private void Dispatch(WireFrame frame)
    {
        switch (frame.Type)
        {
            case MessageType.HelloIos:
            {
                var hello = TayCamJson.Deserialize<HelloIos>(frame.Payload)
                    ?? throw new WireProtocolException("HELLO_IOS inválido.");
                if (hello.ProtocolVersion != TayCamConstants.ProtocolVersion)
                    throw new WireProtocolException(
                        $"Versão de protocolo incompatível: iPhone v{hello.ProtocolVersion}, Windows v{TayCamConstants.ProtocolVersion}.");
                Hello = hello;
                State = hello.State;
                _handshakeCompletion?.TrySetResult(hello);
                HandshakeCompleted?.Invoke(hello);
                StateReceived?.Invoke(hello.State);
                break;
            }
            case MessageType.State:
            {
                var state = TayCamJson.Deserialize<CameraState>(frame.Payload);
                if (state is not null)
                {
                    State = state;
                    StateReceived?.Invoke(state);
                }
                break;
            }
            case MessageType.Ack:
            {
                var ack = TayCamJson.Deserialize<AckMessage>(frame.Payload);
                if (ack is not null)
                    AckReceived?.Invoke(ack);
                break;
            }
            case MessageType.Error:
            {
                var error = TayCamJson.Deserialize<ErrorMessage>(frame.Payload)
                    ?? new ErrorMessage { Code = "internal", Message = "Erro desconhecido do iPhone." };
                ErrorReceived?.Invoke(error);
                if (Hello is null)
                {
                    _handshakeCompletion?.TrySetException(new TayCamRemoteException(error));
                    _cts.Cancel();
                }
                break;
            }
            case MessageType.VideoConfig:
            {
                var config = TayCamJson.Deserialize<VideoConfigMessage>(frame.Payload);
                if (config is not null)
                    VideoConfigReceived?.Invoke(config);
                break;
            }
            case MessageType.VideoFrame:
                Stats.VideoFramesReceived++;
                MeasureIncoming(frame.Payload.Length + WireProtocol.HeaderLength);
                VideoFrameReceived?.Invoke(frame);
                break;
            case MessageType.AudioConfig:
            {
                var config = TayCamJson.Deserialize<AudioConfigMessage>(frame.Payload);
                if (config is not null)
                    AudioConfigReceived?.Invoke(config);
                break;
            }
            case MessageType.AudioFrame:
                AudioFrameReceived?.Invoke(frame);
                break;
            case MessageType.Ping:
                // Ecoa o payload como PONG (PROTOCOL.md 5.7).
                _ = SendFrameAsync(MessageType.Pong, FrameFlags.None, frame.Payload, CancellationToken.None);
                break;
            case MessageType.Pong:
            {
                var pong = TayCamJson.Deserialize<PingMessage>(frame.Payload);
                if (pong is not null)
                {
                    var rttMs = (NowMicroseconds() - pong.SentAtMicroseconds) / 1000.0;
                    if (rttMs >= 0)
                    {
                        Stats.RoundTripMilliseconds = rttMs;
                        RoundTripMeasured?.Invoke(rttMs);
                    }
                }
                break;
            }
            case MessageType.Bye:
                _cts.Cancel();
                break;
            default:
                // HELLO_WINDOWS/COMMAND/REQUEST_KEYFRAME não chegam ao Windows.
                break;
        }
    }

    private void MeasureIncoming(int bytes)
    {
        _windowFrames++;
        _windowBytes += bytes;
        var now = Stopwatch.GetTimestamp();
        var elapsed = (now - _windowStartTimestamp) / (double)Stopwatch.Frequency;
        if (elapsed >= 1.0)
        {
            Stats.ReceivedFps = _windowFrames / elapsed;
            Stats.ReceivedBitrateBps = _windowBytes * 8.0 / elapsed;
            _windowFrames = 0;
            _windowBytes = 0;
            _windowStartTimestamp = now;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _stream.Dispose(); } catch { /* fechamento best-effort */ }
        try { _tcpClient?.Dispose(); } catch { /* idem */ }
        if (_receiveTask is not null)
        {
            try { await _receiveTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* idem */ }
        }
        if (_pingTask is not null)
        {
            try { await _pingTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* idem */ }
        }
        _sendLock.Dispose();
        _cts.Dispose();
    }
}

/// <summary>ERROR recebido do iPhone, com código estável do protocolo.</summary>
public sealed class TayCamRemoteException(ErrorMessage error)
    : Exception(FriendlyMessage(error))
{
    public ErrorMessage Error { get; } = error;

    private static string FriendlyMessage(ErrorMessage error) => error.Code switch
    {
        "invalid_pairing_code" => "Código de pareamento incorreto. Confira os 6 dígitos na tela do iPhone.",
        "busy" => "Outro computador já está conectado a este iPhone. Desconecte lá primeiro.",
        "handshake_required" => "O iPhone recusou a conexão (handshake). Feche e abra o TayCam no iPhone e tente de novo.",
        "camera_unavailable" => "A câmera do iPhone está indisponível no momento.",
        _ => error.Message,
    };
}
