using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ChatTwo.Http;

/// <summary>網頁介面設定頁列給手機用的這台區網位址。不引用 Dalamud（離線測試直接編這個檔）。</summary>
internal readonly record struct LanAddress(string Address, string InterfaceName, bool LikelyVirtual);

internal static class LanAddresses
{
    // Names of virtual adapters (hypervisors, containers, VPN/overlay tunnels) whose addresses a phone on the home network cannot reach.
    private static readonly string[] VirtualMarkers =
    [
        "virtual", "hyper-v", "vethernet", "vmware", "virtualbox", "vbox", "wsl", "docker", "container",
        "tap-", "tap adapter", "wintun", "wireguard", "tailscale", "zerotier", "hamachi", "openvpn",
        "npcap", "loopback", "pseudo", "teredo", "isatap", "bluetooth",
    ];

    /// <summary>只認 RFC1918 的 IPv4（10/8、172.16/12、192.168/16）：迴路、APIPA（169.254）、IPv6 都不算。</summary>
    internal static bool IsLanIPv4(IPAddress? address)
    {
        if (address == null)
            return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = address.GetAddressBytes();
        return b[0] == 10
               || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
               || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>猜這張網卡是不是虛擬的：名稱或描述含已知字樣、通道類型，或沒有 IPv4 預設閘道（Hyper-V／WSL 內部交換器的典型樣子）。</summary>
    internal static bool LooksVirtual(string name, string description, NetworkInterfaceType type, bool hasIPv4Gateway)
    {
        if (type is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Loopback or NetworkInterfaceType.Ppp)
            return true;
        if (!hasIPv4Gateway)
            return true;
        var text = $"{name} {description}".ToLowerInvariant();
        foreach (var marker in VirtualMarkers)
            if (text.Contains(marker, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>實體網卡排前面；只有虛擬網卡時照樣回傳（由呼叫端標示），免得整份清單是空的。</summary>
    internal static List<LanAddress> ForDisplay(IEnumerable<LanAddress> all)
    {
        var list = all.ToList();
        var real = list.Where(a => !a.LikelyVirtual).ToList();
        return real.Count > 0 ? real : list;
    }

    /// <summary>列舉這台啟用中網卡的區網 IPv4。系統呼叫，在執行緒池上跑。</summary>
    internal static List<LanAddress> Find()
    {
        var result = new List<LanAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
                continue;

            IPInterfaceProperties props;
            try
            {
                props = nic.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            var hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            var isVirtual = LooksVirtual(nic.Name, nic.Description, nic.NetworkInterfaceType, hasGateway);
            foreach (var unicast in props.UnicastAddresses)
                if (IsLanIPv4(unicast.Address))
                    result.Add(new LanAddress(unicast.Address.ToString(), nic.Name, isVirtual));
        }

        return result.OrderBy(a => a.LikelyVirtual).ToList();
    }
}
