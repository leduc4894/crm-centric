using System.Net;
using System.Net.Sockets;
using Network = System.Net.IPNetwork;

namespace Platform.Infrastructure.Integrations;

public sealed partial class EndpointPolicy
{
    private sealed record PrivateRoute(string Host, int Port, Network Subnet);
    private static readonly Network[] PrivateIPv4 =
        [Network.Parse("10.0.0.0/8"), Network.Parse("172.16.0.0/12"), Network.Parse("192.168.0.0/16")];
    private readonly PrivateRoute[] privateRoutes;

    public static EndpointPolicy ForInstallationWorker(string? privateNetworks) =>
        new(Dns.GetHostAddressesAsync, DialAsync, privateNetworks: privateNetworks);

    private static PrivateRoute[] ParsePrivateRoutes(string? setting)
    {
        if (setting is null) return [];
        var routes = new List<PrivateRoute>();
        foreach (var entry in setting.Split(';'))
        {
            var parts = entry.Split(' ');
            if (parts.Length != 2 || !Uri.TryCreate(parts[0], UriKind.Absolute, out var origin)
                || origin.Scheme != Uri.UriSchemeHttps || origin.HostNameType != UriHostNameType.Dns
                || origin.IdnHost.EndsWith('.') || CanonicalOrigin(origin) != parts[0]
                || !Network.TryParse(parts[1], out var subnet) || subnet.ToString() != parts[1]
                || subnet.BaseAddress.AddressFamily != AddressFamily.InterNetwork
                || !PrivateIPv4.Any(parent => parent.PrefixLength <= subnet.PrefixLength && parent.Contains(subnet.BaseAddress)))
                throw new ArgumentException("INSTALLATION_PRIVATE_NETWORK_CONFIG_INVALID");
            routes.Add(new(origin.IdnHost, origin.Port, subnet));
        }
        return routes.ToArray();
    }

    private bool Permits(DnsEndPoint target, IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.ScopeId == 0 && GlobalIPv6.Contains(address) && !Reserved.Any(network => network.Contains(address));
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        if (!Reserved.Any(network => network.Contains(address))) return true;
        return privateRoutes.Any(route => route.Port == target.Port &&
            string.Equals(route.Host, target.Host, StringComparison.OrdinalIgnoreCase) && route.Subnet.Contains(address));
    }
}
