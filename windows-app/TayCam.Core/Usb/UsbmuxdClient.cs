using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using TayCam.Core.Models;

namespace TayCam.Core.Usb;

public sealed record UsbDevice(int DeviceId, string SerialNumber, string ConnectionType)
{
    /// <summary>Serial mascarado para exibição (não expõe o identificador inteiro).</summary>
    public string MaskedSerial =>
        SerialNumber.Length <= 6
            ? SerialNumber
            : $"{SerialNumber[..3]}…{SerialNumber[^3..]}";

    public override string ToString() => $"iPhone USB ({MaskedSerial})";
}

/// <summary>
/// Cliente do protocolo usbmuxd (Apple Mobile Device Service em
/// 127.0.0.1:27015). Formato plist: header de 16 bytes little-endian
/// (length, version=1, type=8/plist, tag) + plist XML.
/// Listen lista aparelhos (Attached/Detached); Connect abre o túnel TCP
/// para a porta do aparelho e o stream vira o protocolo TayCam puro.
/// </summary>
public static class UsbmuxdClient
{
    private const uint ProtocolVersionPlist = 1;
    private const uint MessageTypePlist = 8;

    /// <summary>Porta em network byte order, como o usbmuxd espera no Connect.</summary>
    public static int PortToNetworkOrder(int port) => ((port & 0xFF) << 8) | (port >> 8 & 0xFF);

    public static async Task<IReadOnlyList<UsbDevice>> ListDevicesAsync(
        TimeSpan listenWindow, CancellationToken cancellationToken = default)
    {
        using var tcp = await ConnectToServiceAsync(cancellationToken);
        var stream = tcp.GetStream();
        await SendPlistAsync(stream, BuildPlist(("MessageType", "Listen")), cancellationToken);

        var devices = new Dictionary<int, UsbDevice>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(listenWindow);
        try
        {
            while (true)
            {
                var plist = await ReadPlistAsync(stream, deadline.Token);
                var messageType = GetString(plist, "MessageType");
                var properties = plist.Element("dict")?.Elements()
                    .SkipWhile(e => e.Name != "key" || e.Value != "Properties")
                    .Skip(1).FirstOrDefault();
                if (properties is null)
                    continue;
                var deviceId = GetInt(properties, "DeviceID");
                if (deviceId is null)
                    continue;
                if (messageType == "Attached")
                {
                    var serial = GetString(properties, "SerialNumber") ?? "";
                    var connection = GetString(properties, "ConnectionType") ?? "USB";
                    if (connection.Equals("USB", StringComparison.OrdinalIgnoreCase))
                        devices[deviceId.Value] = new UsbDevice(deviceId.Value, serial, connection);
                }
                else if (messageType == "Detached")
                {
                    devices.Remove(deviceId.Value);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Fim da janela de escuta.
        }
        return devices.Values.ToList();
    }

    /// <summary>
    /// Abre o túnel usbmuxd para <paramref name="devicePort"/> do aparelho.
    /// O TcpClient retornado já está falando com o app no iPhone.
    /// </summary>
    public static async Task<TcpClient> ConnectToDeviceAsync(
        int deviceId, int devicePort, CancellationToken cancellationToken = default)
    {
        var tcp = await ConnectToServiceAsync(cancellationToken);
        try
        {
            var stream = tcp.GetStream();
            var plist = BuildPlist(
                ("MessageType", "Connect"),
                ("DeviceID", deviceId),
                ("PortNumber", PortToNetworkOrder(devicePort)));
            await SendPlistAsync(stream, plist, cancellationToken);

            var response = await ReadPlistAsync(stream, cancellationToken);
            var result = GetInt(response, "Number") ?? -1;
            if (result != 0)
            {
                throw new IOException(
                    $"O serviço USB da Apple recusou a conexão com o iPhone (código {result}). " +
                    "Desbloqueie o iPhone, toque em Confiar neste computador e confira se o TayCam está aberto.");
            }
            tcp.NoDelay = true;
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>Testa se algo responde na porta do usbmuxd.</summary>
    public static async Task<bool> IsServicePortRespondingAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var tcp = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(800));
            await tcp.ConnectAsync("127.0.0.1", TayCamConstants.UsbmuxdPort, timeout.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<TcpClient> ConnectToServiceAsync(CancellationToken cancellationToken)
    {
        var tcp = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync("127.0.0.1", TayCamConstants.UsbmuxdPort, timeout.Token);
            return tcp;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            tcp.Dispose();
            throw new IOException(
                "Não foi possível falar com o serviço USB da Apple (127.0.0.1:27015). " +
                "Instale o app oficial Dispositivos Apple (Apple Devices) ou o iTunes e tente de novo.", ex);
        }
    }

    // ---- plist XML ----

    internal static string BuildPlist(params (string Key, object Value)[] entries)
    {
        var dict = new XElement("dict");
        foreach (var (key, value) in entries)
        {
            dict.Add(new XElement("key", key));
            dict.Add(value switch
            {
                int i => new XElement("integer", i),
                bool b => new XElement(b ? "true" : "false"),
                _ => new XElement("string", value.ToString()),
            });
        }
        var document = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN",
                "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist", new XAttribute("version", "1.0"), dict));
        return document.Declaration + document.ToString(SaveOptions.DisableFormatting);
    }

    internal static XDocument ParsePlist(string xml) => XDocument.Parse(xml);

    internal static string? GetString(XContainer container, string key)
    {
        var dict = container is XDocument doc ? doc.Root?.Element("dict") : container as XElement;
        if (dict is null)
            return null;
        var value = dict.Elements()
            .SkipWhile(e => e.Name != "key" || e.Value != key)
            .Skip(1).FirstOrDefault();
        return value?.Value;
    }

    internal static int? GetInt(XContainer container, string key) =>
        int.TryParse(GetString(container, key), out var value) ? value : null;

    private static async Task SendPlistAsync(NetworkStream stream, string plistXml, CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(plistXml);
        var frame = new byte[16 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0), (uint)frame.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), ProtocolVersionPlist);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), MessageTypePlist);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), 0); // tag
        payload.CopyTo(frame.AsSpan(16));
        await stream.WriteAsync(frame, cancellationToken);
    }

    private static async Task<XDocument> ReadPlistAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var header = new byte[16];
        await ReadExactAsync(stream, header, cancellationToken);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0));
        if (length < 16 || length > 1024 * 1024)
            throw new IOException($"Resposta inválida do serviço USB da Apple (tamanho {length}).");
        var payload = new byte[length - 16];
        await ReadExactAsync(stream, payload, cancellationToken);
        return ParsePlist(Encoding.UTF8.GetString(payload));
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken);
            if (read == 0)
                throw new IOException("O serviço USB da Apple encerrou a conexão.");
            offset += read;
        }
    }
}
