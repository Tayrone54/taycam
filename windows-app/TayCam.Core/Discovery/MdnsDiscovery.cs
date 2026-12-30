using System.Net;
using System.Net.Sockets;
using System.Text;
using TayCam.Core.Models;

namespace TayCam.Core.Discovery;

public sealed record DiscoveredDevice(
    string InstanceName,
    string HostName,
    IPAddress Address,
    int Port,
    string? DeviceName)
{
    public override string ToString() =>
        $"{DeviceName ?? InstanceName} ({Address}:{Port})";
}

/// <summary>
/// Descoberta mDNS/DNS-SD de _taycam._tcp implementada à mão sobre UDP
/// multicast 224.0.0.251:5353: envia query PTR (com bit unicast-response) e
/// interpreta PTR/SRV/TXT/A das respostas. Sem dependência externa.
/// </summary>
public static class MdnsDiscovery
{
    private static readonly IPAddress MulticastAddress = IPAddress.Parse("224.0.0.251");
    private const int MdnsPort = 5353;
    public const string ServiceName = TayCamConstants.BonjourServiceType + ".local";

    public static async Task<IReadOnlyList<DiscoveredDevice>> DiscoverAsync(
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        udp.JoinMulticastGroup(MulticastAddress);

        var query = DnsMessage.BuildQuery(ServiceName, DnsRecordType.Ptr, unicastResponse: true);
        await udp.SendAsync(query, new IPEndPoint(MulticastAddress, MdnsPort), cancellationToken);

        var found = new Dictionary<string, DiscoveredDevice>(StringComparer.OrdinalIgnoreCase);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var result = await udp.ReceiveAsync(deadline.Token);
                foreach (var device in DnsMessage.ParseDevices(result.Buffer))
                    found[device.InstanceName] = device;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Fim da janela de descoberta: devolve o que achou.
        }
        return found.Values.OrderBy(d => d.DeviceName ?? d.InstanceName).ToList();
    }
}

public enum DnsRecordType : ushort
{
    A = 1,
    Ptr = 12,
    Txt = 16,
    Srv = 33,
}

/// <summary>Parser/builder mínimo de mensagens DNS para o mDNS do TayCam.</summary>
public static class DnsMessage
{
    public static byte[] BuildQuery(string name, DnsRecordType type, bool unicastResponse)
    {
        using var stream = new MemoryStream();
        void U16(ushort v)
        {
            stream.WriteByte((byte)(v >> 8));
            stream.WriteByte((byte)v);
        }

        U16(0); // id (mDNS usa 0)
        U16(0); // flags: query padrão
        U16(1); // qdcount
        U16(0); U16(0); U16(0);
        WriteName(stream, name);
        U16((ushort)type);
        U16((ushort)(unicastResponse ? 0x8001 : 0x0001)); // classe IN + bit QU
        return stream.ToArray();
    }

    private static void WriteName(Stream stream, string name)
    {
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
        stream.WriteByte(0);
    }

    private sealed record SrvRecord(string Target, int Port);
    private sealed record TxtRecord(Dictionary<string, string> Values);

    /// <summary>Extrai aparelhos TayCam de uma resposta mDNS (PTR+SRV+TXT+A).</summary>
    public static IReadOnlyList<DiscoveredDevice> ParseDevices(byte[] message)
    {
        var devices = new List<DiscoveredDevice>();
        try
        {
            var reader = new Reader(message);
            reader.Skip(2); // id
            var flags = reader.U16();
            if ((flags & 0x8000) == 0)
                return devices; // é query, não resposta
            var questions = reader.U16();
            var answers = reader.U16();
            var authorities = reader.U16();
            var additionals = reader.U16();

            for (var i = 0; i < questions; i++)
            {
                reader.Name();
                reader.Skip(4);
            }

            var instances = new List<string>();
            var srvByInstance = new Dictionary<string, SrvRecord>(StringComparer.OrdinalIgnoreCase);
            var txtByInstance = new Dictionary<string, TxtRecord>(StringComparer.OrdinalIgnoreCase);
            var addressByHost = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);

            var total = answers + authorities + additionals;
            for (var i = 0; i < total; i++)
            {
                var name = reader.Name();
                var type = (DnsRecordType)reader.U16();
                reader.Skip(2); // classe (bit cache-flush ignorado)
                reader.Skip(4); // TTL
                var rdLength = reader.U16();
                var rdStart = reader.Position;
                switch (type)
                {
                    case DnsRecordType.Ptr when name.Equals(MdnsDiscovery.ServiceName, StringComparison.OrdinalIgnoreCase):
                        instances.Add(reader.Name());
                        break;
                    case DnsRecordType.Srv:
                    {
                        reader.Skip(4); // prioridade + peso
                        var port = reader.U16();
                        var target = reader.Name();
                        srvByInstance[name] = new SrvRecord(target, port);
                        break;
                    }
                    case DnsRecordType.Txt:
                    {
                        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        var end = rdStart + rdLength;
                        while (reader.Position < end)
                        {
                            var length = reader.Byte();
                            var text = Encoding.UTF8.GetString(reader.Bytes(length));
                            var eq = text.IndexOf('=');
                            if (eq > 0)
                                values[text[..eq]] = text[(eq + 1)..];
                            else if (text.Length > 0)
                                values[text] = "";
                        }
                        txtByInstance[name] = new TxtRecord(values);
                        break;
                    }
                    case DnsRecordType.A when rdLength == 4:
                        addressByHost[name] = new IPAddress(reader.Bytes(4));
                        break;
                }
                reader.Seek(rdStart + rdLength);
            }

            foreach (var instance in instances)
            {
                if (!srvByInstance.TryGetValue(instance, out var srv))
                    continue;
                if (!addressByHost.TryGetValue(srv.Target, out var address))
                    continue;
                string? deviceName = null;
                if (txtByInstance.TryGetValue(instance, out var txt))
                    txt.Values.TryGetValue("device", out deviceName);
                devices.Add(new DiscoveredDevice(instance, srv.Target, address, srv.Port, deviceName));
            }
        }
        catch (Exception)
        {
            // Pacote mDNS malformado/de outro serviço: ignora.
            return new List<DiscoveredDevice>();
        }
        return devices;
    }

    private sealed class Reader(byte[] data)
    {
        public int Position { get; private set; }

        public void Skip(int count) => Position += count;
        public void Seek(int position) => Position = position;
        public byte Byte() => data[Position++];

        public ushort U16()
        {
            var value = (ushort)(data[Position] << 8 | data[Position + 1]);
            Position += 2;
            return value;
        }

        public byte[] Bytes(int count)
        {
            var bytes = data.AsSpan(Position, count).ToArray();
            Position += count;
            return bytes;
        }

        /// <summary>Lê um nome DNS, seguindo ponteiros de compressão.</summary>
        public string Name()
        {
            var labels = new List<string>();
            var position = Position;
            var jumped = false;
            while (true)
            {
                var length = data[position++];
                if (length == 0)
                    break;
                if ((length & 0xC0) == 0xC0)
                {
                    var pointer = (length & 0x3F) << 8 | data[position++];
                    if (!jumped)
                        Position = position;
                    jumped = true;
                    position = pointer;
                    continue;
                }
                labels.Add(Encoding.UTF8.GetString(data, position, length));
                position += length;
            }
            if (!jumped)
                Position = position;
            return string.Join(".", labels);
        }
    }
}

/// <summary>URI do QR Code: taycam://connect?host=&amp;port=&amp;code=</summary>
public sealed record TayCamConnectUri(string Host, int Port, string Code)
{
    public static bool TryParse(string? text, out TayCamConnectUri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var parsed))
            return false;
        if (!parsed.Scheme.Equals("taycam", StringComparison.OrdinalIgnoreCase))
            return false;

        string? host = null, code = null;
        var port = TayCamConstants.IPhoneTcpPort;
        foreach (var pair in parsed.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = Uri.UnescapeDataString(pair[..eq]);
            var value = Uri.UnescapeDataString(pair[(eq + 1)..]);
            switch (key.ToLowerInvariant())
            {
                case "host": host = value; break;
                case "code": code = value; break;
                case "port": int.TryParse(value, out port); break;
            }
        }
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(code))
            return false;
        uri = new TayCamConnectUri(host, port, code);
        return true;
    }
}
