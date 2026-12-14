using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.Tests;

public class DiscoveryTests
{
    private static int FreePort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public async Task AnswersTheQueryAndNothingElse()
    {
        int port = FreePort();
        using var responder = new DiscoveryResponder(port, "MYPC", "AA:BB", loopbackOnly: true);
        using var phone = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var pc = new IPEndPoint(IPAddress.Loopback, port);

        await phone.SendAsync(Encoding.ASCII.GetBytes("hello"), pc);
        await phone.SendAsync(Encoding.ASCII.GetBytes(Api.DiscoveryQuery), pc);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var got = await phone.ReceiveAsync(timeout.Token);

        using var doc = JsonDocument.Parse(got.Buffer);
        Assert.Equal("SyncSamurai", doc.RootElement.GetProperty("app").GetString());
        Assert.Equal("MYPC", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal(port, doc.RootElement.GetProperty("port").GetInt32());
        Assert.Equal("AA:BB", doc.RootElement.GetProperty("fingerprint").GetString());
        Assert.Equal(0, phone.Available); // "hello" got no answer
    }

    [Theory]
    [InlineData("192.168.1.20", true)]
    [InlineData("172.20.5.9", true)]
    [InlineData("10.0.0.4", true)]
    [InlineData("100.88.1.2", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]
    public void OnlyLocalAddressesGetAnAnswer(string address, bool expected) =>
        Assert.Equal(expected, DiscoveryResponder.IsLocal(IPAddress.Parse(address)));

    [Fact]
    public void TheRealNetworkIsListedBeforeVpnAndVirtualAdapters()
    {
        Assert.Equal(0, LanAddresses.Rank("Ethernet", "Intel(R) Ethernet Network Adapter", hasRouter: true));
        Assert.Equal(1, LanAddresses.Rank("Ethernet 2", "Realtek PCIe GbE", hasRouter: false));
        Assert.Equal(2, LanAddresses.Rank("ProtonVPN", "WireGuard Tunnel", hasRouter: true));
        Assert.Equal(2, LanAddresses.Rank("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", hasRouter: false));
        Assert.Equal(2, LanAddresses.Rank("Tailscale", "Tailscale Tunnel", hasRouter: false));
    }
}
