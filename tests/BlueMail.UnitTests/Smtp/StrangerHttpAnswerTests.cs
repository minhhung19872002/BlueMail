using System.Net;
using System.Net.Sockets;
using System.Text;
using BlueMail.Dns;
using BlueMail.Outbound;

namespace BlueMail.UnitTests.Smtp;

/// <summary>Answers of servers a recipient's domain names (MTA-STS) are read only as far as needed (BUG-302).</summary>
[Collection(BlueMail.UnitTests.Security.TimingCollection.Name)]
public class StrangerHttpAnswerTests
{
    /// <summary>A body without Content-Length that never ends, counting what was read of it.</summary>
    private sealed class Endless : Stream
    {
        public long Taken;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'x', offset, count);
            Taken += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Answer(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
    }

    [Fact]
    public async Task An_endless_policy_answer_is_read_only_to_the_policy_limit()
    {
        var endless = new Endless();
        using var http = new HttpClient(new Answer(() =>
        {
            var c = new StreamContent(endless);
            c.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
            return c;
        })) { MaxResponseContentBufferSize = 8 * 1024 * 1024 }; // the reader must not rely on it; it bounds a reader that buffers
        (await MtaStsResolver.FetchPolicyAsync(http, "evil.test", "1", default)).Should().BeNull("x… is no policy");
        endless.Taken.Should().BeLessThanOrEqualTo(MtaStsResolver.MaxPolicyBytes + 81920, "the rest is never read");
    }

    [Fact]
    public async Task A_policy_is_still_read()
    {
        using var http = new HttpClient(new Answer(() =>
        {
            var c = new StringContent("version: STSv1\r\nmode: enforce\r\nmx: mx.good.test\r\nmax_age: 86400\r\n", Encoding.UTF8);
            c.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
            return c;
        }));
        var policy = await MtaStsResolver.FetchPolicyAsync(http, "good.test", "1", default);
        policy.Should().NotBeNull();
        policy!.Mx.Should().Equal("mx.good.test");
    }

    /// <summary>The headers and part of the body, then the end of the connection.</summary>
    private sealed class CutOff : MemoryStream
    {
        public bool Broke { get; private set; }

        public CutOff() : base("version: STSv1\r\nmode: enf"u8.ToArray())
        {
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await base.ReadAsync(buffer, cancellationToken);
            Broke = n == 0;
            return Broke ? throw new HttpIOException(HttpRequestError.ResponseEnded) : n;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_policy_that_is_cut_off_is_like_one_that_cannot_be_fetched(bool known)
    {
        // It ended the whole attempt, each time: no mail reached the domain. RFC 8461 5.1: go on with the policy known, or none.
        using var dns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var answer = Task.Run(async () =>
        {
            var q = await dns.ReceiveAsync();
            var end = Array.IndexOf(q.Buffer, (byte)0, 12) + 5; // the question: name, type, class
            byte[] txt = [.. "v=STSv1; id=2"u8];
            byte[] reply = [.. q.Buffer[..2], 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0, .. q.Buffer[12..end],
                0xC0, 12, 0, 16, 0, 1, 0, 0, 0, 60, 0, (byte)(txt.Length + 1), (byte)txt.Length, .. txt];
            await dns.SendAsync(reply, q.RemoteEndPoint);
        });
        var cut = new CutOff();
        using var http = new HttpClient(new Answer(() =>
        {
            var c = new StreamContent(cut);
            c.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
            return c;
        }));
        var sts = new MtaStsResolver(new DnsClient(new DnsClientOptions { Servers = [(IPEndPoint)dns.Client.LocalEndPoint!], Timeout = TimeSpan.FromSeconds(5), Attempts = 1 }), http);
        var old = new StsPolicy(StsMode.Enforce, ["mx.cut.test"], TimeSpan.FromDays(1), "1");
        if (known)
        {
            sts.Keep("cut.test", old);
        }

        (await sts.GetAsync("cut.test", default)).Should().Be(known ? old : null);
        await answer;
        cut.Broke.Should().BeTrue("the new policy was asked for");
    }
}
