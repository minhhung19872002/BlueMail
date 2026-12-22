using System.Net;
using BlueMail.Application.Scanning;
using BlueMail.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlueMail.UnitTests.Security;

public class FeedDownloadLimitTests
{
    [Fact]
    public async Task A_suffix_list_without_a_length_is_read_up_to_the_limit()
    {
        using var server = new Endless();
        var feed = new PublicSuffixFeed(null!, new ConfigurationBuilder().Build(), NullLogger<PublicSuffixFeed>.Instance);
        var act = () => feed.UpdateAsync("https://psl.test/list", default, server);
        await act.Should().ThrowAsync<HttpRequestException>("the caller logs it and keeps the list in use");
        server.Sent.Should().BeLessThan(2 * PublicSuffixList.MaxBytes);
    }

    private sealed class Endless : HttpMessageHandler
    {
        public long Sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Body(this)) });

        private sealed class Body(Endless owner) : MemoryStream
        {
            public override bool CanSeek => false; // no Content-Length

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (owner.Sent > 50_000_000)
                {
                    throw new InvalidOperationException("read far past the limit"); // instead of filling the test's memory
                }

                buffer.Span.Fill((byte)'a');
                owner.Sent += buffer.Length;
                return ValueTask.FromResult(buffer.Length);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
            {
                var buffer = new byte[bufferSize];
                int n;
                while ((n = await ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, n), cancellationToken);
                }
            }
        }
    }
}
