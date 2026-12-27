using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AMRemote;

/// <summary>
/// 轻量 mDNS 响应器：监听 UDP 5353，响应 "amremote.local" 的 A 记录查询，
/// 把该域名解析到本机当前局域网 IP。
///
/// 作用：手机 Safari 只需固定访问 http://amremote.local:端口，
/// 换网络后 IP 变了也能自动连上（mDNS 是局域网组播，不依赖固定 IP）。
///
/// 实现要点（零外部依赖）：
/// - 加入 IPv4 组播组 224.0.0.251:5353
/// - 解析 DNS 查询报文（只关心 QNAME=amremote.local、QTYPE=A 或 ANY）
/// - 用标志位 0x8400（QR=1 响应 + AA=1 权威）回一个 A 记录应答
/// - 忽略自己发出的应答（避免回环）
/// </summary>
public sealed class MdnsResponder : IDisposable
{
    public const string HostName = "amremote.local";
    private const int MdnsPort = 5353;
    private static readonly IPAddress MdnsGroup = IPAddress.Parse("224.0.0.251");

    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public MdnsResponder()
    {
        _udp = new UdpClient();
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
        // 加入组播组（所有接口），收到 224.0.0.251:5353 的查询
        try
        {
            _udp.JoinMulticastGroup(MdnsGroup);
        }
        catch { }
    }

    public void Start()
    {
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _udp.ReceiveAsync(ct);
                var req = result.Buffer;
                var remote = result.RemoteEndPoint;

                byte[]? response = BuildResponse(req);
                if (response != null)
                {
                    // 单播回给查询者（RFC 6762 允许，且不依赖查询者是否加入组播组）
                    await _udp.SendAsync(response, response.Length, remote);
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    /// <summary>解析查询，若匹配 amremote.local 的 A/ANY 查询则构造应答，否则 null</summary>
    private static byte[]? BuildResponse(byte[] query)
    {
        try
        {
            // DNS 头 12 字节
            if (query.Length < 12) return null;
            ushort flags = (ushort)((query[2] << 8) | query[3]);
            // QR 位（0x8000）为 1 表示这是响应而非查询，忽略（避免回环）
            if ((flags & 0x8000) != 0) return null;

            ushort qdcount = (ushort)((query[4] << 8) | query[5]);
            ushort transactionId = (ushort)((query[0] << 8) | query[1]);

            int pos = 12;
            // 解析 QNAME
            var name = ReadName(query, ref pos);
            if (name == null) return null;

            if (pos + 4 > query.Length) return null;
            ushort qtype = (ushort)((query[pos] << 8) | query[pos + 1]);
            ushort qclass = (ushort)((query[pos + 2] << 8) | query[pos + 3]);

            // 只响应 amremote.local 的 A 或 ANY 查询
            if (!string.Equals(name, HostName, StringComparison.OrdinalIgnoreCase))
                return null;
            if (qtype != 1 && qtype != 255) // A=1, ANY=255
                return null;

            var ip = GetLocalIPv4();
            if (ip == null) return null;

            return BuildAResponse(transactionId, ip);
        }
        catch
        {
            return null;
        }
    }

    private static byte[] BuildAResponse(ushort transactionId, IPAddress ip)
    {
        var bytes = ip.GetAddressBytes(); // 4 字节
        // 正确的 DNS 域名编码：每个 label 前加长度字节，末尾 0x00
        var name = EncodeDnsName(HostName);

        // 头(12) + 问题(1 个，不压缩域名) + 答案(1 个 A 记录)
        int questionLen = name.Length + 4; // 域名(含结尾\0) + QTYPE(2) + QCLASS(2)
        int answerLen = 2 + 2 + 2 + 4 + 2 + 4; // 指针 + TYPE + CLASS + TTL + RDLENGTH + RDATA

        var buf = new byte[12 + questionLen + answerLen];
        int p = 0;

        // ---- 头 ----
        buf[p++] = (byte)(transactionId >> 8);
        buf[p++] = (byte)(transactionId & 0xFF);
        buf[p++] = 0x84; // QR=1, OPCODE=0, AA=1, TC=0, RD=0
        buf[p++] = 0x00; // RA=0, Z=0, RCODE=0
        buf[p++] = 0x00; buf[p++] = 0x01; // QDCOUNT=1
        buf[p++] = 0x00; buf[p++] = 0x01; // ANCOUNT=1
        buf[p++] = 0x00; buf[p++] = 0x00; // NSCOUNT=0
        buf[p++] = 0x00; buf[p++] = 0x00; // ARCOUNT=0

        // ---- 问题段（正确编码的域名，不压缩）----
        Array.Copy(name, 0, buf, p, name.Length); p += name.Length;
        buf[p++] = 0x00; buf[p++] = 0x01; // QTYPE=A
        buf[p++] = 0x00; buf[p++] = 0x01; // QCLASS=IN

        // ---- 答案段 ----
        buf[p++] = 0xC0; buf[p++] = 0x0C; // 指针指向偏移 12（问题段域名）
        buf[p++] = 0x00; buf[p++] = 0x01; // TYPE=A
        buf[p++] = 0x00; buf[p++] = 0x01; // CLASS=IN
        buf[p++] = 0x00; buf[p++] = 0x00; buf[p++] = 0x00; buf[p++] = 0x78; // TTL=120s
        buf[p++] = 0x00; buf[p++] = 0x04; // RDLENGTH=4
        Array.Copy(bytes, 0, buf, p, 4); p += 4;

        return buf;
    }

    /// <summary>把 "amremote.local" 编码成 DNS 格式：\x08amremote\x05local\x00</summary>
    private static byte[] EncodeDnsName(string host)
    {
        var labels = host.Split('.');
        int len = 1; // 结尾 0x00
        foreach (var l in labels) len += 1 + l.Length;
        var buf = new byte[len];
        int p = 0;
        foreach (var l in labels)
        {
            buf[p++] = (byte)l.Length;
            var b = Encoding.ASCII.GetBytes(l);
            Array.Copy(b, 0, buf, p, b.Length);
            p += b.Length;
        }
        buf[p] = 0x00;
        return buf;
    }

    private static string? ReadName(byte[] data, ref int pos)
    {
        var sb = new StringBuilder();
        int jumped = -1;
        int hops = 0;
        while (true)
        {
            if (pos >= data.Length) return null;
            byte len = data[pos];
            if (len == 0) { pos++; break; }
            // 压缩指针（前 2 位 11）
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= data.Length) return null;
                int offset = ((len & 0x3F) << 8) | data[pos + 1];
                if (jumped < 0) jumped = pos + 2;
                pos = offset;
                if (++hops > 10) return null;
                continue;
            }
            pos++;
            if (pos + len > data.Length) return null;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.ASCII.GetString(data, pos, len));
            pos += len;
        }
        if (jumped > 0) pos = jumped;
        return sb.ToString();
    }

    private static IPAddress? GetLocalIPv4()
    {
        return Program.GetLocalIPObject();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _udp.Close(); } catch { }
    }
}
