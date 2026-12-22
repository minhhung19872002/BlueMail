using System.Net;
using BlueMail.Application.Features.Migration.Cloud;
using Microsoft.Extensions.Configuration;

namespace BlueMail.UnitTests.Security;

/// <summary>A source that sends the start of an answer and then nothing (BUG-445).</summary>
public class CloudSilenceTests
{
    private sealed class Stalling : Stream
    {
        private bool _started;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_started)
            {
                _started = true;
                buffer.Span[0] = (byte)'{';
                return 1;
            }

            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
    }

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Stalling()) });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_that_stops_in_the_middle_ends_the_call(bool json)
    {
        var http = new CloudHttp(new ConfigurationBuilder().Build()) { Handler = new Handler(), MaxSilence = TimeSpan.FromMilliseconds(100) };
        using var api = new CloudApi(http, _ => Task.FromResult<(string, DateTimeOffset)?>(("t", DateTimeOffset.UtcNow.AddHours(1))), "https://a.test");
        Func<Task> call = json ? () => api.JsonAsync("https://a.test/x", default) : () => api.DownloadAsync("https://a.test/x", 1000, default);
        await call.Should().ThrowAsync<HttpRequestException>().WaitAsync(TimeSpan.FromSeconds(20));
    }
}
