using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BlueMail.IntegrationTests;

/// <summary>
/// A tiny authoritative DNS server on 127.0.0.1 (UDP) for tests that need answers a real zone would give: MX, A and TXT records
/// set by the test, NXDOMAIN for every other name. Questions are echoed byte for byte, so the client's checks pass.
/// </summary>
internal sealed class FakeUdpDns : IAsyncDisposable
{
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public ConcurrentDictionary<string, List<(ushort Preference, string Exchange)>> Mx { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, List<IPAddress>> A { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, string> Txt { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IPEndPoint EndPoint => (IPEndPoint)_udp.Client.LocalEndPoint!;

    public FakeUdpDns() => _loop = Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            UdpReceiveResult q;
            try
            {
                q = await _udp.ReceiveAsync(_stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            var answer = Answer(q.Buffer);
            if (answer is not null)
            {
                await _udp.SendAsync(answer, q.RemoteEndPoint);
            }
        }
    }

    private byte[]? Answer(byte[] query)
    {
        if (query.Length < 17)
        {
            return null;
        }

        var labels = new List<string>();
        var at = 12;
        while (at < query.Length && query[at] != 0)
        {
            var len = query[at];
            labels.Add(Encoding.ASCII.GetString(query, at + 1, len));
            at += len + 1;
        }

        var questionEnd = at + 5;
        if (questionEnd > query.Length)
        {
            return null;
        }

        var name = string.Join('.', labels);
        var type = BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(at + 1));
        var records = new List<(ushort Type, byte[] Data)>();
        var known = Mx.ContainsKey(name) || A.ContainsKey(name) || Txt.ContainsKey(name);
        if (type == 15 && Mx.TryGetValue(name, out var mx))
        {
            records.AddRange(mx.Select(m => ((ushort)15, (byte[])[(byte)(m.Preference >> 8), (byte)m.Preference, .. EncodeName(m.Exchange)])));
        }
        else if (type == 1 && A.TryGetValue(name, out var a))
        {
            records.AddRange(a.Select(ip => ((ushort)1, ip.GetAddressBytes())));
        }
        else if (type == 16 && Txt.TryGetValue(name, out var text))
        {
            records.Add((16, [.. text.Chunk(255).SelectMany(s => (byte[])[(byte)s.Length, .. Encoding.ASCII.GetBytes(s)])]));
        }

        var r = new List<byte>(512);
        r.AddRange(query.AsSpan(0, 2).ToArray());
        r.AddRange([0x84, (byte)(known ? 0x00 : 0x03)]); // QR AA, NOERROR or NXDOMAIN
        r.AddRange([0, 1, (byte)(records.Count >> 8), (byte)records.Count, 0, 0, 0, 0]);
        r.AddRange(query.AsSpan(12, questionEnd - 12).ToArray());
        foreach (var (t, data) in records)
        {
            r.AddRange([0xC0, 0x0C, (byte)(t >> 8), (byte)t, 0, 1, 0, 0, 0, 60, (byte)(data.Length >> 8), (byte)data.Length]);
            r.AddRange(data);
        }

        return [.. r];
    }

    private static byte[] EncodeName(string name)
    {
        var b = new List<byte>();
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            b.Add((byte)label.Length);
            b.AddRange(Encoding.ASCII.GetBytes(label));
        }

        b.Add(0);
        return [.. b];
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _udp.Dispose();
        await _loop;
        _stop.Dispose();
    }
}
