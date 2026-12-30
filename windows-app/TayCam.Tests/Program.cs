using System.Net;
using System.Text;
using TayCam.Core.Discovery;
using TayCam.Core.Models;
using TayCam.Core.Profiles;
using TayCam.Core.Protocol;
using TayCam.Core.Usb;
using TayCam.Core.VirtualCamera;

// Runner de testes simples (sem framework): cada Check imprime PASS/FAIL e o
// processo sai com código != 0 se algo falhar. Cobre framing, modelos JSON
// contra protocol/examples/, parser mDNS, plist usbmuxd e seleção de formato.

var failures = 0;
var total = 0;

void Check(string name, bool condition, string? detail = null)
{
    total++;
    if (condition)
    {
        Console.WriteLine($"PASS {name}");
    }
    else
    {
        failures++;
        Console.WriteLine($"FAIL {name}{(detail is null ? "" : $" :: {detail}")}");
    }
}

string FindExamplesDir()
{
    // Sobe a partir do diretório atual e do executável procurando protocol/examples.
    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "protocol", "examples");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
    }
    throw new DirectoryNotFoundException("protocol/examples não encontrado a partir do diretório atual.");
}

var examples = FindExamplesDir();
byte[] Example(string name) => File.ReadAllBytes(Path.Combine(examples, name));

// ---- Framing: encode/decode do header de 32 bytes ----
{
    var payload = Encoding.UTF8.GetBytes("{\"zoom\":2.0}");
    var encoded = WireProtocol.Encode(
        MessageType.Command, FrameFlags.Keyframe | FrameFlagsExtensions.WithRotation(90),
        sequence: 42, ptsMicroseconds: -12345, payload);
    Check("header tem 32 bytes + payload", encoded.Length == 32 + payload.Length);
    Check("magic TCAM", Encoding.ASCII.GetString(encoded, 0, 4) == "TCAM");
    Check("version=1 type=0x03", encoded[4] == 1 && encoded[5] == 0x03);

    var reader = new FrameReader();
    // Alimenta em pedaços irregulares, como recv()s reais.
    reader.Append(encoded.AsSpan(0, 5));
    Check("frame incompleto não entrega", !reader.TryReadFrame(out _));
    reader.Append(encoded.AsSpan(5, 20));
    Check("header completo sem payload não entrega", !reader.TryReadFrame(out _));
    reader.Append(encoded.AsSpan(25));
    Check("frame completo entrega", reader.TryReadFrame(out var frame));
    Check("campos do frame", frame.Type == MessageType.Command
        && frame.Sequence == 42
        && frame.PtsMicroseconds == -12345
        && frame.Flags.HasFlag(FrameFlags.Keyframe)
        && frame.Flags.RotationDegrees() == 90
        && frame.Payload.SequenceEqual(payload));
}

{
    // Dois frames colados num único recv.
    var a = WireProtocol.Encode(MessageType.Ping, FrameFlags.None, 0, 0, "{}"u8);
    var b = WireProtocol.Encode(MessageType.Bye, FrameFlags.None, 1, 0, ReadOnlySpan<byte>.Empty);
    var reader = new FrameReader();
    reader.Append(a.Concat(b).ToArray());
    Check("dois frames colados", reader.TryReadFrame(out var f1) && f1.Type == MessageType.Ping
        && reader.TryReadFrame(out var f2) && f2.Type == MessageType.Bye
        && !reader.TryReadFrame(out _));
}

{
    var bad = WireProtocol.Encode(MessageType.Ping, FrameFlags.None, 0, 0, "{}"u8);
    bad[0] = (byte)'X';
    var reader = new FrameReader();
    reader.Append(bad);
    var threw = false;
    try { reader.TryReadFrame(out _); } catch (WireProtocolException) { threw = true; }
    Check("magic inválido lança", threw);
}

// ---- Modelos JSON contra os exemplos do protocolo ----
{
    var helloWin = TayCamJson.Deserialize<HelloWindows>(Example("hello-windows.json"));
    Check("hello-windows.json", helloWin is { ProtocolVersion: 1, Transport: "wifi", PairingCode: "483920" });

    var helloIos = TayCamJson.Deserialize<HelloIos>(Example("hello-ios.json"));
    Check("hello-ios.json device", helloIos?.Device.Name == "iPhone de Tayrone");
    Check("hello-ios.json capabilities", helloIos?.Capabilities.Lenses.Count == 1
        && helloIos.Capabilities.Lenses[0].Formats.Any(f => f.Width == 3840 && f.MaxFps == 60 && f.HdrSupported));
    Check("hello-ios.json state", helloIos?.State is { Revision: 42, Codec: "h264", Fps: 30 });

    var state = TayCamJson.Deserialize<CameraState>(Example("state.json"));
    Check("state.json", state is { Width: 3840, Height: 2160, BitrateBps: 20_000_000, Mirrored: false });

    var command = TayCamJson.Deserialize<CommandMessage>(Example("command.json"));
    Check("command.json patch", command?.Patch is { Zoom: 2.0, BitrateBps: 24_000_000, Fps: null });

    var videoConfig = TayCamJson.Deserialize<VideoConfigMessage>(Example("video-config.json"));
    Check("video-config.json", videoConfig is { Codec: "h264", Width: 3840 }
        && videoConfig.ParameterSets.Count == 2
        && Convert.FromBase64String(videoConfig.ParameterSets[1]).Length == 4);

    var audioConfig = TayCamJson.Deserialize<AudioConfigMessage>(Example("audio-config.json"));
    Check("audio-config.json", audioConfig is { Encoding: "pcm_s16le", SampleRate: 48000, Channels: 1 });

    var error = TayCamJson.Deserialize<ErrorMessage>(Example("error.json"));
    Check("error.json", error is { Code: "invalid_pairing_code", CommandId: null });

    // Patch serializado não inclui campos nulos (patch parcial de verdade).
    var patchJson = Encoding.UTF8.GetString(TayCamJson.Serialize(
        new CommandMessage { CommandId = "win-0001", Patch = new CameraStatePatch { Zoom = 2.0 } }));
    Check("patch omite nulos", patchJson.Contains("\"zoom\":2") && !patchJson.Contains("fps"));
}

// ---- URI do QR Code ----
{
    Check("QR uri válida",
        TayCamConnectUri.TryParse("taycam://connect?host=192.168.0.10&port=27016&code=483920", out var uri)
        && uri.Host == "192.168.0.10" && uri.Port == 27016 && uri.Code == "483920");
    Check("QR uri inválida recusada", !TayCamConnectUri.TryParse("https://example.com", out _));
}

// ---- Parser mDNS com resposta sintética (PTR+SRV+TXT+A, com compressão) ----
{
    var response = BuildMdnsResponse();
    var devices = DnsMessage.ParseDevices(response);
    Check("mDNS encontra aparelho", devices.Count == 1
        && devices[0].Address.Equals(IPAddress.Parse("192.168.0.10"))
        && devices[0].Port == 27016
        && devices[0].DeviceName == "iPhone de Tayrone",
        devices.Count == 0 ? "nenhum" : devices[0].ToString());

    var query = DnsMessage.BuildQuery(MdnsDiscovery.ServiceName, DnsRecordType.Ptr, unicastResponse: true);
    Check("mDNS query bem-formada", query.Length > 12 && (query[2] & 0x80) == 0);
}

static byte[] BuildMdnsResponse()
{
    using var stream = new MemoryStream();
    void U16(ushort v) { stream.WriteByte((byte)(v >> 8)); stream.WriteByte((byte)v); }
    void U32(uint v) { U16((ushort)(v >> 16)); U16((ushort)v); }
    void Name(string name)
    {
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
        stream.WriteByte(0);
    }
    void Record(string name, ushort type, Action writeRdata, int rdLength)
    {
        Name(name);
        U16(type);
        U16(0x8001); // IN + cache-flush
        U32(120);
        U16((ushort)rdLength);
        writeRdata();
    }
    int NameLength(string name) => name.TrimEnd('.').Split('.').Sum(l => Encoding.UTF8.GetByteCount(l) + 1) + 1;

    U16(0); U16(0x8400); // resposta autoritativa
    U16(0); U16(1); U16(0); U16(3); // 1 answer + 3 additionals

    const string instance = "TayCam._taycam._tcp.local";
    const string host = "iphone-de-tayrone.local";
    Record("_taycam._tcp.local", 12, () => Name(instance), NameLength(instance));
    Record(instance, 33, () => { U16(0); U16(0); U16(27016); Name(host); }, 6 + NameLength(host));
    var txt = new[] { "version=1", "device=iPhone de Tayrone" };
    Record(instance, 16, () =>
    {
        foreach (var entry in txt)
        {
            var bytes = Encoding.UTF8.GetBytes(entry);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
    }, txt.Sum(e => Encoding.UTF8.GetByteCount(e) + 1));
    Record(host, 1, () => stream.Write(IPAddress.Parse("192.168.0.10").GetAddressBytes()), 4);
    return stream.ToArray();
}

// ---- usbmuxd: plist e porta em network byte order ----
{
    Check("porta 27016 em network byte order", UsbmuxdClient.PortToNetworkOrder(27016) == 0x8869);

    var plist = UsbmuxdClient.BuildPlist(
        ("MessageType", "Connect"), ("DeviceID", 7), ("PortNumber", UsbmuxdClient.PortToNetworkOrder(27016)));
    var parsed = UsbmuxdClient.ParsePlist(plist);
    Check("plist Connect ida e volta",
        UsbmuxdClient.GetString(parsed, "MessageType") == "Connect"
        && UsbmuxdClient.GetInt(parsed, "DeviceID") == 7
        && UsbmuxdClient.GetInt(parsed, "PortNumber") == 0x8869);

    const string attached = """
        <?xml version="1.0" encoding="UTF-8"?>
        <plist version="1.0"><dict>
          <key>MessageType</key><string>Attached</string>
          <key>Properties</key><dict>
            <key>DeviceID</key><integer>3</integer>
            <key>SerialNumber</key><string>00008110-001A2B3C4D5E6F70</string>
            <key>ConnectionType</key><string>USB</string>
          </dict>
        </dict></plist>
        """;
    var attachedDoc = UsbmuxdClient.ParsePlist(attached);
    Check("plist Attached parseia", UsbmuxdClient.GetString(attachedDoc, "MessageType") == "Attached");
}

// ---- Seleção de formato / perfis com clamp ----
{
    var helloIos = TayCamJson.Deserialize<HelloIos>(Example("hello-ios.json"))!;
    var lens = helloIos.Capabilities.Lenses[0];

    var live = ProfileStore.Presets().First(p => p.Name == "Live 4K60 USB");
    var patch = FormatSelector.PatchForProfile(live, lens);
    Check("perfil Live 4K60 escolhe formato 4K60",
        patch.FormatId == lens.Formats.First(f => f.Width == 3840).Id && patch.Fps == 60);

    var call = ProfileStore.Presets().First(p => p.Name == "Call 1080p Wi-Fi");
    var callPatch = FormatSelector.PatchForProfile(call, lens);
    Check("perfil Call escolhe 1080p30",
        callPatch.FormatId == lens.Formats.First(f => f.Width == 1920).Id && callPatch.Fps == 30);

    // Alvo impossível (8K120) clampa para o melhor formato real, sem inventar.
    var impossible = new CameraProfile { TargetWidth = 7680, TargetHeight = 4320, TargetFps = 120, BitrateBps = 999_000_000 };
    var clamped = FormatSelector.PatchForProfile(impossible, lens);
    Check("alvo impossível clampa ao real",
        clamped.Fps == 60 && clamped.BitrateBps == TayCamConstants.MaxBitrateBps);
}

// ---- Layout da memória compartilhada (espelho de TayCamSharedFrame.h) ----
{
    // Estes valores precisam bater byte a byte com o header C++ em
    // virtual-camera/shared/TayCamSharedFrame.h. Se um lado mudar sem o
    // outro, a câmera virtual lê lixo — por isso o teste fixa cada offset.
    Check("shared: magic 'TCSF'", SharedFrameLayout.Magic == 0x46534354
        && Encoding.ASCII.GetString(BitConverter.GetBytes(SharedFrameLayout.Magic)) == "TCSF");
    Check("shared: versão/header/formato",
        SharedFrameLayout.Version == 1
        && SharedFrameLayout.HeaderBytes == 256
        && SharedFrameLayout.PixelFormatNv12 == 1
        && SharedFrameLayout.FlagHasFrame == 1);
    Check("shared: capacidade 3840x2160 NV12",
        SharedFrameLayout.MaxWidth == 3840 && SharedFrameLayout.MaxHeight == 2160
        && SharedFrameLayout.MaxPayloadBytes == 12_441_600
        && SharedFrameLayout.MappingBytes == 12_441_856
        && SharedFrameLayout.PayloadBytes(3840, 2160) == 12_441_600
        && SharedFrameLayout.PayloadBytes(1920, 1080) == 3_110_400);
    Check("shared: offsets do header",
        SharedFrameLayout.OffsetMagic == 0
        && SharedFrameLayout.OffsetVersion == 4
        && SharedFrameLayout.OffsetHeaderBytes == 8
        && SharedFrameLayout.OffsetWidth == 12
        && SharedFrameLayout.OffsetHeight == 16
        && SharedFrameLayout.OffsetFpsNum == 20
        && SharedFrameLayout.OffsetFpsDen == 24
        && SharedFrameLayout.OffsetPixelFormat == 28
        && SharedFrameLayout.OffsetSequence == 32
        && SharedFrameLayout.OffsetPtsMicroseconds == 40
        && SharedFrameLayout.OffsetPayloadBytes == 48
        && SharedFrameLayout.OffsetStrideY == 52
        && SharedFrameLayout.OffsetStrideUV == 56
        && SharedFrameLayout.OffsetReserved0 == 60
        && SharedFrameLayout.OffsetWriterHeartbeatQpc == 64
        && SharedFrameLayout.OffsetWriterPid == 72
        && SharedFrameLayout.OffsetFlags == 76
        && SharedFrameLayout.OffsetPayload == 256);
    Check("shared: nomes e CLSID",
        SharedFrameLayout.MappingName == @"Local\TayCam.SharedFrame.v1"
        && SharedFrameLayout.FrameReadyEventName == @"Local\TayCam.FrameReady.v1"
        && SharedFrameLayout.FilterClsid == "{A122330F-26AD-472E-AA99-F0A54699F7D5}"
        && SharedFrameLayout.FilterFriendlyName == "TayCam");
    Check("shared: tamanhos válidos/inválidos",
        SharedFrameLayout.IsValidSize(3840, 2160)
        && SharedFrameLayout.IsValidSize(1280, 720)
        && !SharedFrameLayout.IsValidSize(1921, 1080)
        && !SharedFrameLayout.IsValidSize(7680, 4320)
        && !SharedFrameLayout.IsValidSize(0, 1080));
}

// ---- Rotação/espelhamento NV12 (câmera virtual) ----
{
    // Frame 4x2: Y = [1 2 3 4 / 5 6 7 8], UV = [10 11 12 13] (2 amostras).
    var frame = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12, 13 };

    var identity = Nv12Transform.Apply(frame, 4, 2, 0, mirrored: false);
    Check("nv12: identidade não copia", ReferenceEquals(identity.Data, frame)
        && identity.Width == 4 && identity.Height == 2);

    var mirrored = Nv12Transform.Apply(frame, 4, 2, 0, mirrored: true);
    Check("nv12: espelho horizontal",
        mirrored.Data.SequenceEqual(new byte[] { 4, 3, 2, 1, 8, 7, 6, 5, 12, 13, 10, 11 }));

    var rotated180 = Nv12Transform.Apply(frame, 4, 2, 180, mirrored: false);
    Check("nv12: rotação 180",
        rotated180.Data.SequenceEqual(new byte[] { 8, 7, 6, 5, 4, 3, 2, 1, 12, 13, 10, 11 }));

    // 90° horário: vira 2x4. Y esperado: [5 1 / 6 2 / 7 3 / 8 4];
    // UV (grade 2x1 -> 1x2): [10 11 / 12 13].
    var rotated90 = Nv12Transform.Apply(frame, 4, 2, 90, mirrored: false);
    Check("nv12: rotação 90 troca dimensões",
        rotated90.Width == 2 && rotated90.Height == 4
        && rotated90.Data.SequenceEqual(
            new byte[] { 5, 1, 6, 2, 7, 3, 8, 4, 10, 11, 12, 13 }));

    // 270° horário: Y esperado [4 8 / 3 7 / 2 6 / 1 5]; UV [12 13 / 10 11].
    var rotated270 = Nv12Transform.Apply(frame, 4, 2, 270, mirrored: false);
    Check("nv12: rotação 270",
        rotated270.Width == 2 && rotated270.Height == 4
        && rotated270.Data.SequenceEqual(
            new byte[] { 4, 8, 3, 7, 2, 6, 1, 5, 12, 13, 10, 11 }));
}

Console.WriteLine(failures == 0
    ? $"OK: {total}/{total} testes passaram."
    : $"FALHOU: {failures} de {total} testes.");
return failures == 0 ? 0 : 1;
