using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BlueMail.Dns;

namespace BlueMail.UnitTests.Dns;

/// <summary>
/// Answers a man in the middle or a hostile zone could give the validator, built from really signed zones: two secure ones
/// (victim.test, thief.test) and an unsigned one (plain.test). Bugs BUG-456, BUG-457.
/// </summary>
public sealed class DnssecAttackTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private readonly Zone _victim = new("victim.test.");
    private readonly Zone _thief = new("thief.test.");
    private readonly Dictionary<(string, DnsType), DnsMessage> _answers = [];

    public void Dispose()
    {
        _victim.Dispose();
        _thief.Dispose();
    }

    private sealed class Zone : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public Zone(string name)
        {
            Name = name;
            var q = _key.ExportParameters(false).Q;
            byte[] pub = [.. q.X!, .. q.Y!];
            Key = new DnsRecord(name, DnsType.DNSKEY, 1, 300, new DnskeyData(257, 3, 13, pub)) { RawRdata = [1, 1, 3, 13, .. pub] };
        }

        public string Name { get; }
        public DnsRecord Key { get; }
        public DsData Ds => new(DnssecValidator.KeyTag(Key), 13, 2, SHA256.HashData([.. DnsWire.CanonicalName(Name), .. Key.RawRdata]));

        /// <summary>The records (one RRset) with their signature.</summary>
        public DnsRecord[] Sign(params DnsRecord[] set)
        {
            var labels = (byte)set[0].Name.TrimEnd('.').Split('.').Length;
            var sig = new RrsigData(set[0].Type, 13, labels, 300, (uint)Now.AddDays(1).ToUnixTimeSeconds(), (uint)Now.AddDays(-1).ToUnixTimeSeconds(),
                DnssecValidator.KeyTag(Key), Name, []);
            var data = new List<byte>();
            void U16(int v) => data.AddRange([(byte)(v >> 8), (byte)v]);
            void U32(uint v)
            {
                var b = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(b, v);
                data.AddRange(b);
            }

            U16((int)sig.TypeCovered);
            data.AddRange([sig.Algorithm, sig.Labels]);
            U32(sig.OriginalTtl);
            U32(sig.Expiration);
            U32(sig.Inception);
            U16(sig.KeyTag);
            data.AddRange(DnsWire.CanonicalName(Name));
            foreach (var rdata in set.Select(DnsWire.CanonicalRdata).OrderBy(Convert.ToHexString, StringComparer.Ordinal))
            {
                data.AddRange(DnsWire.CanonicalName(set[0].Name));
                U16((int)set[0].Type);
                U16(1);
                U32(300);
                U16(rdata.Length);
                data.AddRange(rdata);
            }

            var signature = _key.SignData(data.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return [.. set, new DnsRecord(set[0].Name, DnsType.RRSIG, 1, 300, sig with { Signature = signature })];
        }

        public void Dispose() => _key.Dispose();
    }

    private static DnsRecord Tlsa(string name, byte b) =>
        new(name, DnsType.TLSA, 1, 300, new TlsaData(3, 1, 1, [b])) { RawRdata = [3, 1, 1, b] };

    private static DnsRecord Txt(string name, string text) =>
        new(name, DnsType.TXT, 1, 300, new TxtData([Encoding.ASCII.GetBytes(text)])) { RawRdata = [(byte)text.Length, .. Encoding.ASCII.GetBytes(text)] };

    private static DnsRecord Cname(string name, string target) => new(name, DnsType.CNAME, 1, 300, target);

    private static DnsRecord Nsec(string name, string next, params DnsType[] types) =>
        new(name, DnsType.NSEC, 1, 300, new NsecData(next, types.ToHashSet())) { RawRdata = [.. DnsWire.CanonicalName(next), .. types.Select(t => (byte)t)] };

    private static DnsRecord Nsec3(string zone, byte[] owner, ushort iterations) =>
        new(Hex32(owner) + "." + zone, DnsType.NSEC3, 1, 300, new Nsec3Data(1, 0, iterations, [], owner, new HashSet<DnsType> { DnsType.NS }))
        {
            RawRdata = [1, 0, (byte)(iterations >> 8), (byte)iterations, 0, 20, .. owner],
        };

    private static string Hex32(byte[] b)
    {
        const string alphabet = "0123456789abcdefghijklmnopqrstuv";
        var bits = string.Concat(b.Select(x => Convert.ToString(x, 2).PadLeft(8, '0')));
        return string.Concat(bits.Chunk(5).Select(c => alphabet[Convert.ToInt32(new string(c), 2)]));
    }

    private void Answer(string name, DnsType type, IEnumerable<DnsRecord> answers, IEnumerable<DnsRecord>? authority = null) =>
        _answers[(name, type)] = new DnsMessage { IsResponse = true, Answers = answers.ToList(), Authority = (authority ?? []).ToList() };

    private DnssecValidator Validator()
    {
        foreach (var z in new[] { _victim, _thief })
        {
            Answer(z.Name, DnsType.DNSKEY, z.Sign(z.Key));
        }

        // Names below the apex are ordinary names of the zone (no cut), unless a test says otherwise.
        return new DnssecValidator((name, type, _) => Task.FromResult(_answers.TryGetValue((name, type), out var m) ? m
            : type == DnsType.DS && ZoneOf(name) is { } z ? new DnsMessage { IsResponse = true, Authority = z.Sign(Nsec(name, "\\000." + name, DnsType.A)) }
            : null), () => Now)
        {
            ExtraAnchors = new Dictionary<string, IReadOnlyList<DsData>> { ["victim.test."] = [_victim.Ds], ["thief.test."] = [_thief.Ds] },
        };
    }

    private Zone? ZoneOf(string name) => name.EndsWith("victim.test.", StringComparison.Ordinal) ? _victim : name.EndsWith("thief.test.", StringComparison.Ordinal) ? _thief : null;

    private const string Name = "_25._tcp.mx.victim.test.";

    [Fact]
    public async Task Signed_records_of_the_name_asked_are_secure()
    {
        Answer(Name, DnsType.TLSA, _victim.Sign(Tlsa(Name, 1), Tlsa(Name, 2)));
        var r = await Validator().ResolveAsync(Name, DnsType.TLSA);
        r.Status.Should().Be(DnssecStatus.Secure, r.Reason);
        r.Records.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_alias_is_followed_through_its_signed_records()
    {
        const string target = "_dane.thief.test.";
        Answer(Name, DnsType.TLSA, [.. _victim.Sign(Cname(Name, target)), .. _thief.Sign(Tlsa(target, 7))]);
        var r = await Validator().ResolveAsync(Name, DnsType.TLSA);
        r.Status.Should().Be(DnssecStatus.Secure, r.Reason);
        r.Records.Should().ContainSingle();

        // A server that gives only the alias: the target is asked for.
        Answer(Name, DnsType.TLSA, _victim.Sign(Cname(Name, target)));
        Answer(target, DnsType.TLSA, _thief.Sign(Tlsa(target, 7)));
        (await Validator().ResolveAsync(Name, DnsType.TLSA)).Records.Should().ContainSingle();
    }

    [Fact]
    public async Task Records_of_another_secure_zone_are_no_answer()
    {
        Answer(Name, DnsType.TLSA, _thief.Sign(Tlsa("_25._tcp.mx.thief.test.", 9)));
        (await Validator().ResolveAsync(Name, DnsType.TLSA)).Status.Should().Be(DnssecStatus.Bogus);
    }

    [Fact]
    public async Task Another_signed_record_of_the_zone_does_not_prove_absence()
    {
        Answer(Name, DnsType.TLSA, _victim.Sign(Txt("victim.test.", "hello")));
        (await Validator().ResolveAsync(Name, DnsType.TLSA)).Status.Should().Be(DnssecStatus.Bogus);
    }

    [Fact]
    public async Task A_record_added_from_an_unsigned_zone_does_not_lower_the_result()
    {
        Answer("test.", DnsType.DS, []);
        Answer(Name, DnsType.TLSA, [Txt("a.plain.test.", "x"), .. _victim.Sign(Tlsa(Name, 1))]);
        var r = await Validator().ResolveAsync(Name, DnsType.TLSA);
        r.Status.Should().Be(DnssecStatus.Secure, r.Reason);
        r.Records.Should().ContainSingle();
    }

    [Fact]
    public async Task Absence_proven_by_the_zone_is_secure()
    {
        Answer(Name, DnsType.TLSA, [], _victim.Sign(Nsec(Name, "z.victim.test.", DnsType.A)));
        var r = await Validator().ResolveAsync(Name, DnsType.TLSA);
        r.Status.Should().Be(DnssecStatus.Secure, r.Reason);
        r.Records.Should().BeEmpty();
    }

    [Fact]
    public async Task A_zone_with_costly_nsec3_hashes_is_insecure_and_quick()
    {
        var name = string.Concat(Enumerable.Repeat("a.", 60)) + "victim.test.";
        var owners = Enumerable.Range(0, 12).Select(i => SHA256.HashData([(byte)i])[..20]).ToList();
        Answer(name, DnsType.TLSA, [], owners.SelectMany(o => _victim.Sign(Nsec3("victim.test.", o, 65535))));
        var clock = Stopwatch.StartNew();
        (await Validator().ResolveAsync(name, DnsType.TLSA)).Status.Should().Be(DnssecStatus.Insecure);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    private static byte[] Shift(byte[] hash, int by)
    {
        var h = (byte[])hash.Clone();
        h[^1] = (byte)(h[^1] + by);
        return h;
    }

    /// <summary>The NSEC3 of a name that exists, or (covers) one around the hash of a name that does not.</summary>
    private DnsRecord[] Nsec3Of(string name, bool covers, bool optOut = false, params DnsType[] types)
    {
        var hash = DnssecValidator.Nsec3Hash(name, [], 0);
        var (owner, next) = covers ? (Shift(hash, -1), Shift(hash, 1)) : (hash, Shift(hash, 1));
        var bitmap = new byte[32];
        foreach (var t in types)
        {
            bitmap[(int)t / 8] |= (byte)(0x80 >> ((int)t % 8));
        }

        var flags = (byte)(optOut ? 1 : 0);
        return _victim.Sign(new DnsRecord(Hex32(owner) + ".victim.test.", DnsType.NSEC3, 1, 300, new Nsec3Data(1, flags, 0, [], next, types.ToHashSet()))
        {
            RawRdata = [1, flags, 0, 0, 0, 20, .. next, .. types.Length == 0 ? (byte[])[] : [0, 32, .. bitmap]],
        });
    }

    [Theory]
    [InlineData(false, false, DnssecStatus.Secure)]
    [InlineData(true, false, DnssecStatus.Insecure)] // an unsigned delegation may hide under opt-out
    [InlineData(false, true, DnssecStatus.Bogus)] // a delegation is no closest encloser: what is below it is not the zone's to deny
    public async Task A_mail_host_without_tlsa_in_an_nsec3_zone_is_proven_to_have_none(bool optOut, bool delegation, DnssecStatus expected)
    {
        // _tcp.mx does not exist: every denial below mx proves only that (RFC 5155 8.3), not _25._tcp.mx itself.
        DnsRecord[] host = Nsec3Of("mx.victim.test.", covers: false, false, delegation ? [DnsType.NS] : [DnsType.A, DnsType.RRSIG]);
        DnsRecord[] below = [.. host, .. Nsec3Of("_tcp.mx.victim.test.", covers: true, optOut)];
        Answer("mx.victim.test.", DnsType.DS, [], Nsec3Of("mx.victim.test.", covers: false, false, DnsType.A, DnsType.RRSIG));
        Answer("_tcp.mx.victim.test.", DnsType.DS, [], Nsec3Of("_tcp.mx.victim.test.", covers: true, optOut));
        Answer(Name, DnsType.DS, [], below);
        Answer(Name, DnsType.TLSA, [], below);
        var r = await Validator().ResolveAsync(Name, DnsType.TLSA);
        r.Status.Should().Be(expected, r.Reason);
        r.Records.Should().BeEmpty();
    }

    [Fact]
    public async Task Many_signatures_and_keys_with_one_tag_are_not_all_tried()
    {
        // KeyTrap (CVE-2023-50387): every signature fits every key by its tag.
        var good = _victim.Sign(Tlsa(Name, 1));
        var sig = (RrsigData)good[1].Data;
        var bad = Enumerable.Range(0, 400).Select(i => good[1] with { Data = sig with { Signature = SHA512.HashData(BitConverter.GetBytes(i)) } });
        Answer(Name, DnsType.TLSA, [good[0], .. bad]);
        var v = Validator();
        var keys = Enumerable.Repeat(_victim.Key, 400).ToArray();
        Answer("victim.test.", DnsType.DNSKEY, _victim.Sign([_victim.Key]).Concat(keys));
        var clock = Stopwatch.StartNew();
        (await v.ResolveAsync(Name, DnsType.TLSA)).Status.Should().Be(DnssecStatus.Bogus);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData("")]
    [InlineData("00")]
    [InlineData("FF01")]
    public async Task A_broken_rsa_key_makes_the_zone_bogus(string hex)
    {
        var pub = Convert.FromHexString(hex);
        var key = new DnsRecord("victim.test.", DnsType.DNSKEY, 1, 300, new DnskeyData(257, 3, 8, pub)) { RawRdata = [1, 1, 3, 8, .. pub] };
        var ds = new DsData(DnssecValidator.KeyTag(key), 8, 2, SHA256.HashData([.. DnsWire.CanonicalName("victim.test."), .. key.RawRdata]));
        var sig = (RrsigData)_victim.Sign(key)[1].Data;
        var message = new DnsMessage
        {
            IsResponse = true,
            Answers = [key, new DnsRecord("victim.test.", DnsType.RRSIG, 1, 300, sig with { Algorithm = 8, KeyTag = ds.KeyTag })],
        };
        var v = new DnssecValidator((_, _, _) => Task.FromResult<DnsMessage?>(message), () => Now)
        {
            ExtraAnchors = new Dictionary<string, IReadOnlyList<DsData>> { ["victim.test."] = [ds] },
        };
        (await v.ResolveAsync("victim.test.", DnsType.MX)).Status.Should().Be(DnssecStatus.Bogus);
    }
}
