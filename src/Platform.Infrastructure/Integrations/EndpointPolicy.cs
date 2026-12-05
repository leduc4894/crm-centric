using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Platform.Infrastructure.Integrations;

public sealed partial class EndpointPolicy
{
    private readonly X509Certificate2Collection authorities = [];
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolve;
    private readonly Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connect;
    private static readonly System.Net.IPNetwork[] Reserved = """
        0.0.0.0/8 10.0.0.0/8 100.64.0.0/10 127.0.0.0/8 169.254.0.0/16
        172.16.0.0/12 192.0.0.0/24 192.0.2.0/24 192.88.99.0/24 192.168.0.0/16
        168.63.129.16/32 198.18.0.0/15 198.51.100.0/24 203.0.113.0/24 224.0.0.0/4 240.0.0.0/4
        2001::/23 2001:db8::/32 2002::/16 3fff::/20
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(System.Net.IPNetwork.Parse).ToArray();
    private static readonly System.Net.IPNetwork GlobalIPv6 = System.Net.IPNetwork.Parse("2000::/3");

    public EndpointPolicy() : this(Dns.GetHostAddressesAsync, DialAsync) { }

    internal EndpointPolicy(Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connect, X509Certificate2? authority = null, string? privateNetworks = null, X509Certificate2? additionalAuthority = null)
    {
        privateRoutes = ParsePrivateRoutes(privateNetworks);
        if (authority is not null) authorities.Add(authority);
        if (additionalAuthority is not null) authorities.Add(additionalAuthority);
        this.resolve = resolve;
        this.connect = connect;
    }

    internal static string CanonicalOrigin(Uri uri)
    {
        var host = uri.IdnHost.ToLowerInvariant();
        if (uri.HostNameType == UriHostNameType.IPv6) host = "[" + host + "]";
        return uri.Scheme + "://" + host + (uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    internal void RequireOrigin(Uri uri, IReadOnlyCollection<Uri> origins)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 || !origins.Any(o => CanonicalOrigin(o) == CanonicalOrigin(uri)))
            throw new HttpRequestException("ENDPOINT_ORIGIN_DENIED");
    }

    internal async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, CancellationToken cancellation)
    {
        var addresses = await resolve(endpoint.Host, cancellation);
        if (addresses.Length == 0 || addresses.Any(a => !Permits(endpoint, a)))
            throw new HttpRequestException("ENDPOINT_ADDRESS_DENIED");
        return await connect(new IPEndPoint(addresses[0], endpoint.Port), cancellation);
    }

    public Task<byte[]> FetchAsync(Uri uri, IReadOnlyCollection<Uri> origins, int limit, CancellationToken cancellation) =>
        FetchWithPolicyAsync(uri, origins, limit, cancellation, allowRedirects: true);

    internal Task<byte[]> FetchDiscoveryAsync(Uri uri, IReadOnlyCollection<Uri> origins, int limit, CancellationToken cancellation) =>
        FetchWithPolicyAsync(uri, origins, limit, cancellation, allowRedirects: false);

    private async Task<byte[]> FetchWithPolicyAsync(Uri uri, IReadOnlyCollection<Uri> origins, int limit,
        CancellationToken cancellation, bool allowRedirects)
    {
        using var handler = CreateHandler();
        var certificateRejected = false;
        if (!allowRedirects)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, errors) =>
            {
                certificateRejected = errors != SslPolicyErrors.None;
                return !certificateRejected;
            };
        }
        using var client = new HttpClient(handler);
        try
        {
            return await FetchAsync(uri, origins, limit, client, cancellation, allowRedirects);
        }
        catch (HttpRequestException error) when (certificateRejected && error.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new HttpRequestException("INSTALLATION_TLS_CERTIFICATE_INVALID", error);
        }
    }

    internal SocketsHttpHandler CreateHandler()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = (context, token) => ConnectAsync(context.DnsEndPoint, token)
        };
        var policy = new X509ChainPolicy
        {
            RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true
        };
        if (authorities.Count != 0)
        {
            policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.AddRange(authorities);
        }
        handler.SslOptions.CertificateChainPolicy = policy;
        return handler;
    }

    internal async Task<byte[]> FetchAsync(Uri uri, IReadOnlyCollection<Uri> origins, int limit, HttpClient client,
        CancellationToken cancellation, bool allowRedirects = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        for (int hop = 0; hop <= 5; hop++)
        {
            RequireOrigin(uri, origins);
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!allowRedirects && (int)response.StatusCode is >= 300 and < 400)
                throw new HttpRequestException("INSTALLATION_REDIRECT_DENIED");
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } next)
            {
                uri = new Uri(uri, next);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > limit) throw new HttpRequestException("ENDPOINT_RESPONSE_TOO_LARGE");
            using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var bytes = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await body.ReadAsync(chunk, deadline.Token)) > 0)
            {
                if (bytes.Length + read > limit) throw new HttpRequestException("ENDPOINT_RESPONSE_TOO_LARGE");
                bytes.Write(chunk, 0, read);
            }
            return bytes.ToArray();
        }
        throw new HttpRequestException("ENDPOINT_REDIRECT_LIMIT");
    }

    private static async ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken cancellation)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endpoint, cancellation);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
