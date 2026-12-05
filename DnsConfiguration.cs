using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace NetworkLens;

internal sealed record AdapterDns(string Name, string[] Servers, bool HasGateway)
{
    public string DisplayAddresses => string.Join("    ", Servers);
}

internal sealed record DnsConfiguration(AdapterDns[] Adapters, bool Incomplete)
{
    public string[] Servers => Adapters.SelectMany(adapter => adapter.Servers).Distinct().ToArray();

    public string Summary
    {
        get
        {
            var addresses = Servers;
            if (addresses.Length == 0) return Incomplete ? "读取失败" : "未发现已配置的地址";
            return string.Join("    ", addresses.Take(2)) + (addresses.Length > 2 ? $"    +{addresses.Length - 2}" : "");
        }
    }

    internal static DnsConfiguration Read()
    {
        var adapters = new List<AdapterDns>();
        var incomplete = false;
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up ||
                        adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var properties = adapter.GetIPProperties();
                    var servers = properties.DnsAddresses
                        .Where(address => address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                        .Where(address => !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
                        .Select(address => address.ToString()).Distinct().ToArray();
                    if (servers.Length > 0)
                        adapters.Add(new(adapter.Name, servers, properties.GatewayAddresses.Count > 0));
                }
                catch (NetworkInformationException) { incomplete = true; }
            }
        }
        catch (NetworkInformationException) { incomplete = true; }

        return new(adapters.OrderByDescending(adapter => adapter.HasGateway)
                           .ThenBy(adapter => adapter.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(), incomplete);
    }
}
