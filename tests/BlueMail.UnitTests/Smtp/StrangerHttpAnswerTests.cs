using System.Net;
using System.Text;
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
}
