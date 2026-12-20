using System.Security.Cryptography;
using BlueMail.Dkim;

namespace BlueMail.UnitTests.Mime;

/// <summary>The streamed body hash (BUG-300) gives what the line-buffered one gave.</summary>
public class BodyHasherStreamingTests
{
    /// <summary>The line-buffered canonicalization BodyHasher used before BUG-300 (RFC 6376 3.4.3, 3.4.4), as the reference.</summary>
    private static byte[] Reference(byte[] body, Canon canon, long? limit)
    {
        var output = new List<byte>();
        var line = new List<byte>();
        var pendingEmpty = 0;
        var any = false;
        void End()
        {
            var content = line;
            if (canon == Canon.Relaxed)
            {
                content = [];
                var ws = false;
                foreach (var b in line)
                {
                    if (b is (byte)' ' or (byte)'\t')
                    {
                        ws = true;
                        continue;
                    }

                    if (ws)
                    {
                        content.Add((byte)' ');
                    }

                    ws = false;
                    content.Add(b);
                }
            }

            if (content.Count == 0)
            {
                pendingEmpty++;
            }
            else
            {
                for (var i = 0; i < pendingEmpty; i++)
                {
                    output.AddRange("\r\n"u8.ToArray());
                }

                pendingEmpty = 0;
                output.AddRange(content);
                output.AddRange("\r\n"u8.ToArray());
                any = true;
            }

            line.Clear();
        }

        foreach (var b in body)
        {
            if (b == '\n')
            {
                if (line.Count > 0 && line[^1] == '\r')
                {
                    line.RemoveAt(line.Count - 1);
                }

                End();
                continue;
            }

            line.Add(b);
        }

        if (line.Count > 0)
        {
            End();
        }

        if (!any && canon == Canon.Simple)
        {
            output.AddRange("\r\n"u8.ToArray());
        }

        var bytes = output.ToArray();
        return SHA256.HashData(limit is { } l && l < bytes.Length ? bytes.AsSpan(0, (int)l) : bytes);
    }

    [Fact]
    public void Random_bodies_hash_as_before_in_any_chunks()
    {
        var rng = new Random(300);
        var alphabet = "a b\t\r\n"u8.ToArray();
        for (var round = 0; round < 5000; round++)
        {
            var body = new byte[rng.Next(0, 120)];
            for (var i = 0; i < body.Length; i++)
            {
                body[i] = alphabet[rng.Next(alphabet.Length)];
            }

            foreach (var canon in new[] { Canon.Simple, Canon.Relaxed })
            {
                long? limit = rng.Next(4) == 0 ? rng.Next(0, 60) : null;
                using var h = new BodyHasher(canon, HashAlgorithmName.SHA256) { Limit = limit };
                var at = 0;
                while (at < body.Length)
                {
                    var n = Math.Min(body.Length - at, rng.Next(1, 9));
                    h.Append(body.AsSpan(at, n));
                    at += n;
                }

                h.Finish().Should().Equal(Reference(body, canon, limit), $"{canon} of [{Convert.ToHexString(body)}] limit {limit}");
            }
        }
    }
}

/// <summary>Allocations: with no other test running at the same time.</summary>
[Collection(BlueMail.UnitTests.Security.TimingCollection.Name)]
public class BodyHasherMemoryTests
{
    [Fact]
    public void A_body_of_one_long_line_is_hashed_without_holding_the_line()
    {
        var body = new byte[30 * 1024 * 1024];
        Array.Fill(body, (byte)'a');
        foreach (var canon in new[] { Canon.Simple, Canon.Relaxed })
        {
            GC.Collect();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            BodyHasher.Compute(new MemoryStream(body), canon, HashAlgorithmName.SHA256);
            (GC.GetTotalAllocatedBytes(precise: true) - before).Should().BeLessThan(1024 * 1024, canon + " streams");
        }
    }
}
