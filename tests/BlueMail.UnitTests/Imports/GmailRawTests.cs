using System.Net;
using System.Security.Cryptography;
using System.Text;
using BlueMail.Application.Features.Migration;
using BlueMail.Application.Features.Migration.Cloud;
using Microsoft.Extensions.Configuration;

namespace BlueMail.UnitTests.Imports;

/// <summary>Gmail messages (format=raw) for the cloud migration (BUG-283).</summary>
public class GmailRawTests
{
    private static string B64Url(byte[] data, bool pad) =>
        Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_') is var s && pad ? s : s.TrimEnd('=');

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(100, false)]
    [InlineData(200_003, true)]
    [InlineData(200_005, false)]
    public async Task The_raw_message_is_decoded_whatever_its_length_and_padding(int length, bool pad)
    {
        var data = RandomNumberGenerator.GetBytes(length);
        var json = $"{{\"id\":\"g1\",\"labelIds\":[\"raw\"],\"raw\" :\n \"{B64Url(data, pad)}\",\"sizeEstimate\":{length}}}";
        await using var decoded = await GoogleSource.RawMessageAsync(new MemoryStream(Encoding.ASCII.GetBytes(json)), default);
        using var copy = new MemoryStream();
        await decoded.CopyToAsync(copy);
        copy.ToArray().Should().Equal(data);
    }

    [Fact]
    public async Task An_answer_without_a_raw_message_is_refused()
    {
        await FluentActions.Awaiting(() => GoogleSource.RawMessageAsync(new MemoryStream("{\"id\":\"g1\"}"u8.ToArray()), default))
            .Should().ThrowAsync<FormatException>();
        await FluentActions.Awaiting(() => GoogleSource.RawMessageAsync(new MemoryStream("{\"raw\":\"ab$d\"}"u8.ToArray()), default))
            .Should().ThrowAsync<FormatException>();
    }

    [Fact]
    public async Task A_message_too_large_is_refused_before_it_is_downloaded()
    {
        // The size came with the raw message itself: a message of any size was downloaded and decoded in memory first.
        var google = new FakeGoogle(MailImporter.MaxMessageBytes + 1);
        var http = new CloudHttp(new ConfigurationBuilder().Build()) { Handler = google };
        using var rsa = RSA.Create(2048);
        var source = new GoogleSource(http, "sa@project.iam.gserviceaccount.com", rsa.ExportPkcs8PrivateKeyPem(), "binh@workspace.test");
        var refs = new List<CloudMailRef>();
        await foreach (var r in source.MailAsync(null, default))
        {
            refs.Add(r);
        }

        refs.Should().ContainSingle();
        await FluentActions.Awaiting(() => refs[0].LoadAsync(default)).Should().ThrowAsync<CloudTooLargeException>();
        google.Requests.Should().NotContain(r => r.Contains("format=raw", StringComparison.Ordinal), "the raw message is never asked for");
    }

    private sealed class FakeGoogle(long size) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            lock (Requests)
            {
                Requests.Add(uri.PathAndQuery);
            }

            var json = request.Method == HttpMethod.Post
                ? "{\"access_token\":\"t\",\"expires_in\":3599,\"token_type\":\"Bearer\"}"
                : uri.AbsolutePath switch
                {
                    var p when p.EndsWith("/labels", StringComparison.Ordinal) => "{\"labels\":[]}",
                    var p when p.EndsWith("/messages", StringComparison.Ordinal) => "{\"messages\":[{\"id\":\"big\",\"threadId\":\"t\"}]}",
                    _ => $"{{\"id\":\"big\",\"labelIds\":[\"INBOX\"],\"internalDate\":\"1796608800000\",\"sizeEstimate\":{size},\"raw\":\"QUJD\"}}",
                };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}

/// <summary>Measures allocations: with no other test running at the same time.</summary>
[Collection(BlueMail.UnitTests.Security.TimingCollection.Name)]
public class GmailRawMemoryTests
{
    [Fact]
    public async Task A_large_raw_message_is_not_held_in_memory()
    {
        var data = new byte[40 * 1024 * 1024];
        new Random(5).NextBytes(data);
        var json = Encoding.ASCII.GetBytes("{\"raw\":\"" + Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_') + "\"}");
        using var input = new MemoryStream(json, writable: false);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        await using var decoded = await GoogleSource.RawMessageAsync(input, default);
        (GC.GetTotalAllocatedBytes(precise: true) - before).Should().BeLessThan(8L * 1024 * 1024);
        decoded.Length.Should().Be(data.Length);
    }
}
