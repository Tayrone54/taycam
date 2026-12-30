using System.Buffers.Binary;

namespace TayCam.Core.Protocol;

/// <summary>Tipos de mensagem do protocolo TayCam v1 (PROTOCOL.md seção 3).</summary>
public enum MessageType : byte
{
    HelloWindows = 0x01,
    HelloIos = 0x02,
    Command = 0x03,
    State = 0x04,
    Ack = 0x05,
    Error = 0x06,
    VideoConfig = 0x07,
    VideoFrame = 0x08,
    AudioConfig = 0x09,
    AudioFrame = 0x0A,
    Ping = 0x0B,
    Pong = 0x0C,
    RequestKeyframe = 0x0D,
    Bye = 0x0E,
}

/// <summary>Flags do header (PROTOCOL.md seção 4).</summary>
[Flags]
public enum FrameFlags : ushort
{
    None = 0,
    Keyframe = 1 << 0,
    Mirrored = 1 << 1,
    // Bits 2-3: rotação (0=0°, 1=90°, 2=180°, 3=270° horário).
    Rotation90 = 1 << 2,
    Rotation180 = 2 << 2,
    Rotation270 = 3 << 2,
    Hdr = 1 << 4,
}

public static class FrameFlagsExtensions
{
    public static int RotationDegrees(this FrameFlags flags) =>
        ((ushort)flags >> 2 & 0b11) switch
        {
            1 => 90,
            2 => 180,
            3 => 270,
            _ => 0,
        };

    public static FrameFlags WithRotation(int degrees) =>
        ((degrees % 360 + 360) % 360) switch
        {
            90 => FrameFlags.Rotation90,
            180 => FrameFlags.Rotation180,
            270 => FrameFlags.Rotation270,
            _ => FrameFlags.None,
        };
}

public sealed record WireFrame(
    MessageType Type,
    FrameFlags Flags,
    ulong Sequence,
    long PtsMicroseconds,
    byte[] Payload);

public sealed class WireProtocolException(string message) : Exception(message);

/// <summary>
/// Frame binário TayCam v1: header fixo de 32 bytes big-endian.
/// magic 0..4 "TCAM", version 4, type 5, flags 6..8, headerLength 8..10 (=32),
/// reserved 10..12, payloadLength 12..16, sequence 16..24, ptsMicroseconds 24..32.
/// </summary>
public static class WireProtocol
{
    public const int HeaderLength = 32;
    private static ReadOnlySpan<byte> Magic => "TCAM"u8;

    public static byte[] Encode(
        MessageType type,
        FrameFlags flags,
        ulong sequence,
        long ptsMicroseconds,
        ReadOnlySpan<byte> payload)
    {
        if (payload.Length > Models.TayCamConstants.MaxPayloadLength)
            throw new WireProtocolException($"Payload acima do limite: {payload.Length} bytes.");

        var data = new byte[HeaderLength + payload.Length];
        Magic.CopyTo(data);
        data[4] = (byte)Models.TayCamConstants.ProtocolVersion;
        data[5] = (byte)type;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(6), (ushort)flags);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(8), HeaderLength);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(10), 0); // reserved
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12), (uint)payload.Length);
        BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(16), sequence);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(24), ptsMicroseconds);
        payload.CopyTo(data.AsSpan(HeaderLength));
        return data;
    }
}

/// <summary>
/// Leitor incremental: acumula bytes de recv()s arbitrários e entrega frames
/// completos. Nunca assume que um recv equivale a um frame.
/// </summary>
public sealed class FrameReader
{
    private byte[] _buffer = new byte[64 * 1024];
    private int _start;
    private int _length; // bytes válidos a partir de _start

    public void Append(ReadOnlySpan<byte> data)
    {
        EnsureCapacity(_length + data.Length);
        data.CopyTo(_buffer.AsSpan(_start + _length));
        _length += data.Length;
    }

    /// <summary>Tenta extrair um frame; false = faltam bytes. Lança se o header for inválido.</summary>
    public bool TryReadFrame(out WireFrame frame)
    {
        frame = null!;
        if (_length < WireProtocol.HeaderLength)
            return false;

        var header = _buffer.AsSpan(_start, WireProtocol.HeaderLength);
        if (!header[..4].SequenceEqual("TCAM"u8))
            throw new WireProtocolException("Frame com magic inválido.");
        var version = header[4];
        if (version != Models.TayCamConstants.ProtocolVersion)
            throw new WireProtocolException($"Versão de protocolo não suportada: {version}.");
        var typeByte = header[5];
        if (!Enum.IsDefined(typeof(MessageType), typeByte))
            throw new WireProtocolException($"Tipo de mensagem desconhecido: {typeByte}.");
        var flags = (FrameFlags)BinaryPrimitives.ReadUInt16BigEndian(header[6..]);
        var declaredHeaderLength = BinaryPrimitives.ReadUInt16BigEndian(header[8..]);
        if (declaredHeaderLength != WireProtocol.HeaderLength)
            throw new WireProtocolException($"headerLength inválido: {declaredHeaderLength}.");
        var payloadLength = BinaryPrimitives.ReadUInt32BigEndian(header[12..]);
        if (payloadLength > Models.TayCamConstants.MaxPayloadLength)
            throw new WireProtocolException($"Payload acima do limite defensivo: {payloadLength} bytes.");

        var total = WireProtocol.HeaderLength + (int)payloadLength;
        if (_length < total)
            return false;

        var sequence = BinaryPrimitives.ReadUInt64BigEndian(header[16..]);
        var pts = BinaryPrimitives.ReadInt64BigEndian(header[24..]);
        var payload = _buffer.AsSpan(_start + WireProtocol.HeaderLength, (int)payloadLength).ToArray();

        _start += total;
        _length -= total;
        if (_length == 0)
            _start = 0;

        frame = new WireFrame((MessageType)typeByte, flags, sequence, pts, payload);
        return true;
    }

    private void EnsureCapacity(int needed)
    {
        if (_start + needed <= _buffer.Length)
            return;
        if (needed <= _buffer.Length)
        {
            // Compacta em vez de crescer.
            _buffer.AsSpan(_start, _length).CopyTo(_buffer);
            _start = 0;
            return;
        }
        var grown = new byte[Math.Max(needed, _buffer.Length * 2)];
        _buffer.AsSpan(_start, _length).CopyTo(grown);
        _buffer = grown;
        _start = 0;
    }
}
