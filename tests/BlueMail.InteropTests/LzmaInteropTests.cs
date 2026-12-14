using BlueMail.Scanner;

namespace BlueMail.InteropTests;

/// <summary>
/// BlueMail.Scanner's LZMA/LZMA2 decoder against liblzma (Python's lzma module in the tools container,
/// tests/interop/lzma_vectors.py): every literal/position setting, the extreme preset, stored chunks of incompressible data,
/// multi-chunk LZMA2 with state resets, the empty stream. Damaged streams give null, never an exception.
/// </summary>
public sealed class LzmaInteropTests
{
    private static readonly string Out = Path.Combine(ToolsContainer.RepoRoot, "tests", "interop", "out", "lzma");

    [Fact]
    public void Decodes_what_liblzma_encodes()
    {
        var (code, stdout, stderr) = ToolsContainer.Exec("python3", ToolsContainer.InContainer("tests/interop/lzma_vectors.py"));
        code.Should().Be(0, stdout + stderr);

        var cases = File.ReadAllLines(Path.Combine(Out, "cases.txt")).Select(l => l.Split(' ')).ToList();
        cases.Should().HaveCountGreaterThanOrEqualTo(8);
        foreach (var c in cases)
        {
            var (name, kind, props) = (c[0], c[1], c[2]);
            var stream = File.ReadAllBytes(Path.Combine(Out, name + ".lzma"));
            var original = File.ReadAllBytes(Path.Combine(Out, name + ".bin"));
            var decoded = kind == "lzma1" ? Lzma.Decode(stream, Convert.FromHexString(props), original.Length) : Lzma.DecodeLzma2(stream, original.Length);
            decoded.Should().NotBeNull(name);
            decoded!.AsSpan().SequenceEqual(original).Should().BeTrue(name);

            if (original.Length > 0)
            {
                // Damage: a size that does not fit, a cut stream, flipped bits.
                (kind == "lzma1" ? Lzma.Decode(stream, Convert.FromHexString(props), original.Length + 1) : Lzma.DecodeLzma2(stream, original.Length - 1))
                    .Should().BeNull(name + " with the wrong size");
                var cut = stream[..(stream.Length / 2)];
                (kind == "lzma1" ? Lzma.Decode(cut, Convert.FromHexString(props), original.Length) : Lzma.DecodeLzma2(cut, original.Length))
                    .Should().BeNull(name + " cut short");
                var rng = new Random(name.Length);
                for (var i = 0; i < 20; i++)
                {
                    var bad = stream.ToArray();
                    bad[rng.Next(bad.Length)] ^= (byte)(1 << rng.Next(8));
                    var act = () => kind == "lzma1" ? Lzma.Decode(bad, Convert.FromHexString(props), original.Length) : Lzma.DecodeLzma2(bad, original.Length);
                    act.Should().NotThrow(name + " damaged");
                }
            }
        }
    }
}
