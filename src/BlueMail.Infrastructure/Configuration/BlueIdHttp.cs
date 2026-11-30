using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace BlueMail.Infrastructure.Configuration;

/// <summary>
/// The HTTP handler BlueMail uses to reach BlueID (discovery, JWKS, token, directory, internal API). In development it trusts
/// the configured CA **in addition to** the system roots — certificate checking stays on (BlueID docs/12 section 3) — and can
/// map BlueID's host name to an address when the hosts file has no entry yet.
/// </summary>
public static class BlueIdHttp
{
    public static SocketsHttpHandler CreateHandler(BlueIdSettings settings)
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        if (settings.DevHosts.Count > 0)
        {
            var map = settings.DevHosts.ToDictionary(h => h.Key, h => IPAddress.Parse(h.Value), StringComparer.OrdinalIgnoreCase);
            handler.ConnectCallback = async (ctx, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await (map.TryGetValue(ctx.DnsEndPoint.Host, out var ip)
                        ? socket.ConnectAsync(new IPEndPoint(ip, ctx.DnsEndPoint.Port), ct)
                        : socket.ConnectAsync(ctx.DnsEndPoint, ct));
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }

        if (settings.CaFile is { } file)
        {
            var ca = X509CertificateLoader.LoadCertificateFromFile(file);
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, chain, errors) => Trusted(ca, cert, chain, errors);
        }

        return handler;
    }

    /// <summary>System trust first; otherwise a chain that ends at the configured CA (Caddy signs through an intermediate).</summary>
    public static bool Trusted(X509Certificate2 ca, X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (cert is null || chain is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            return false;
        }

        using var custom = new X509Chain();
        custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        custom.ChainPolicy.CustomTrustStore.Add(ca);
        custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        foreach (var element in chain.ChainElements)
        {
            custom.ChainPolicy.ExtraStore.Add(element.Certificate);
        }

        using var leaf = new X509Certificate2(cert);
        return custom.Build(leaf);
    }
}
