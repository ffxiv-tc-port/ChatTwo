using System.Net;
using System.Net.NetworkInformation;
using ChatTwo.Http;
using ChatTwo.Util;

// 離線測試：網頁介面設定頁的區網位址判斷與 QR code 產生。
// 執行：先 dotnet build -c Release，再跑 bin/Release/net9.0/WebinterfaceLanTests.exe [<QR 輸出目錄>]
// 回傳碼：0＝全部通過；1＝有情境失敗。
// 給了輸出目錄就把每個 QR 寫成 <n>.txt（第一行是原文，之後每列一行 0/1），交給獨立的解碼器驗內容。
// 這台的實際網卡照印（校準：使用者的 192.168 位址應該出現且不被標成虛擬）。

internal static class Program
{
    private static int failures;
    private static int passes;

    private static int Main(string[] args)
    {
        Run(nameof(Rfc1918Only), Rfc1918Only);
        Run(nameof(VirtualAdapters), VirtualAdapters);
        Run(nameof(DisplayPrefersReal), DisplayPrefersReal);
        Run(nameof(QrSizes), QrSizes);
        Run(nameof(QrFunctionPatterns), QrFunctionPatterns);

        foreach (var a in LanAddresses.Find())
            Console.WriteLine($"this PC: {a.Address} virtual={a.LikelyVirtual}");

        if (args.Length > 0)
            DumpQr(args[0]);

        Console.WriteLine($"passed {passes}, failed {failures}");
        return failures == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            passes++;
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception e)
        {
            failures++;
            Console.WriteLine($"FAIL {name}: {e.Message}");
        }
    }

    private static void Check(bool condition, string what)
    {
        if (!condition)
            throw new Exception(what);
    }

    private static void Rfc1918Only()
    {
        foreach (var s in new[] { "192.168.0.1", "192.168.255.254", "10.0.0.5", "10.255.1.1", "172.16.0.1", "172.31.255.1", "::ffff:192.168.1.2" })
            Check(LanAddresses.IsLanIPv4(IPAddress.Parse(s)), $"{s} should be LAN");
        foreach (var s in new[] { "127.0.0.1", "169.254.10.20", "172.15.0.1", "172.32.0.1", "192.169.0.1", "8.8.8.8", "100.64.0.1", "::1", "fe80::1", "fd00::1" })
            Check(!LanAddresses.IsLanIPv4(IPAddress.Parse(s)), $"{s} should not be LAN");
        Check(!LanAddresses.IsLanIPv4(null), "null");
    }

    private static void VirtualAdapters()
    {
        Check(!LanAddresses.LooksVirtual("Ethernet", "Realtek PCIe GbE Family Controller", NetworkInterfaceType.Ethernet, true), "realtek");
        Check(!LanAddresses.LooksVirtual("Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz", NetworkInterfaceType.Wireless80211, true), "intel wifi");
        Check(LanAddresses.LooksVirtual("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet, false), "hyper-v");
        Check(LanAddresses.LooksVirtual("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter #2", NetworkInterfaceType.Ethernet, true), "wsl with gateway");
        Check(LanAddresses.LooksVirtual("VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter for VMnet8", NetworkInterfaceType.Ethernet, true), "vmware");
        Check(LanAddresses.LooksVirtual("ZeroTier One", "ZeroTier Virtual Port", NetworkInterfaceType.Ethernet, true), "zerotier");
        Check(LanAddresses.LooksVirtual("Ethernet 2", "Realtek USB GbE", NetworkInterfaceType.Ethernet, false), "no gateway counts as virtual");
        Check(LanAddresses.LooksVirtual("x", "y", NetworkInterfaceType.Tunnel, true), "tunnel type");
    }

    private static void DisplayPrefersReal()
    {
        var real = new LanAddress("192.168.1.20", "Wi-Fi", false);
        var virt = new LanAddress("172.20.0.1", "vEthernet", true);
        var shown = LanAddresses.ForDisplay([virt, real]);
        Check(shown.Count == 1 && shown[0] == real, "only the real adapter is shown when one exists");
        var onlyVirtual = LanAddresses.ForDisplay([virt]);
        Check(onlyVirtual.Count == 1 && onlyVirtual[0] == virt, "virtual adapters are shown when nothing else exists");
        Check(LanAddresses.ForDisplay([]).Count == 0, "empty stays empty");
    }

    // Version 1-M holds 14 bytes, 2-M 26, 3-M 42, 10-M 213 (byte mode).
    private static void QrSizes()
    {
        Check(QrCode.Encode("http://192.168.1.2:9000/")!.GetLength(0) == 25, "24 bytes -> version 2");
        Check(QrCode.Encode("http://192.168.100.200:49151/")!.GetLength(0) == 29, "29 bytes -> version 3");
        Check(QrCode.Encode(new string('a', 14))!.GetLength(0) == 21, "14 bytes fit version 1");
        Check(QrCode.Encode(new string('a', 15))!.GetLength(0) == 25, "15 bytes need version 2");
        Check(QrCode.Encode(new string('a', 213))!.GetLength(0) == 57, "213 bytes fit version 10");
        Check(QrCode.Encode(new string('a', 214)) == null, "214 bytes exceed version 10");
    }

    private static void QrFunctionPatterns()
    {
        var m = QrCode.Encode("http://192.168.1.2:9000/")!;
        var size = m.GetLength(0);
        foreach (var (cx, cy) in new[] { (3, 3), (size - 4, 3), (3, size - 4) })
            Check(m[cy, cx] && m[cy - 3, cx - 3] && !m[cy - 2, cx - 2] && m[cy - 1, cx - 1], $"finder at {cx},{cy}");
        Check(m[size - 8, 8], "dark module");
        for (var i = 8; i < size - 8; i++)
            Check(m[6, i] == (i % 2 == 0) && m[i, 6] == (i % 2 == 0), $"timing {i}");
    }

    private static void DumpQr(string dir)
    {
        Directory.CreateDirectory(dir);
        string[] samples =
        [
            "http://192.168.1.2:9000/",
            "http://192.168.100.200:49151/",
            "http://10.0.0.5:9000/",
            "http://172.16.10.200:9000/",
            "http://DESKTOP-ABCDEFG:9000/",
            "台服 http://192.168.0.10:9000/",
            new string('x', 100) + "-v6",
            "http://192.168.1.2:9000/" + new string('q', 150),
            new string('a', 213),
        ];
        var n = 0;
        foreach (var s in samples)
            for (var mask = -1; mask < 8; mask++)
            {
                var m = QrCode.Encode(s, mask)!;
                var size = m.GetLength(0);
                using var w = new StreamWriter(Path.Combine(dir, $"{n++}.txt"));
                w.WriteLine(s);
                for (var y = 0; y < size; y++)
                {
                    var row = new char[size];
                    for (var x = 0; x < size; x++)
                        row[x] = m[y, x] ? '1' : '0';
                    w.WriteLine(new string(row));
                }
            }

        Console.WriteLine($"wrote {n} QR matrices to {dir}");
    }
}
