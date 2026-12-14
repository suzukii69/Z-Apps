using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using SyncSamurai.Protocol;

namespace SyncSamurai.Receiver;

/// <summary>
/// Answers "where is the SyncSamurai Pro PC?" broadcasts on the local network (UDP, same port number as the receiver),
/// so phones don't need the address typed in and can find the PC again after its address changes.
/// The answer holds only what anyone connecting to the receiver sees anyway. It grants nothing: the phone still
/// has to pair, and a paired phone only talks to the certificate it pinned.
/// </summary>
public sealed class DiscoveryResponder : IDisposable
{
    private readonly UdpClient _udp;
    private readonly byte[] _answer;

    public DiscoveryResponder(int port, string serverName, string fingerprint, bool loopbackOnly = false)
    {
        _answer = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["app"] = "SyncSamurai",
            ["name"] = serverName,
            ["port"] = port,
            ["fingerprint"] = fingerprint,
        }.ToJsonString());
        _udp = new UdpClient(new IPEndPoint(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port));
        _ = ListenAsync();
    }

    private async Task ListenAsync()
    {
        while (true)
        {
            try
            {
                var got = await _udp.ReceiveAsync();
                if (!IsLocal(got.RemoteEndPoint.Address) || Encoding.ASCII.GetString(got.Buffer) != Api.DiscoveryQuery) continue;
                await _udp.SendAsync(_answer, got.RemoteEndPoint);
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted) { return; }
            catch (SocketException) { await Task.Delay(200); } // e.g. the asker closed its port before the answer arrived
        }
    }

    /// <summary>Only home/office networks (and VPNs like Tailscale) get an answer, never a public address.</summary>
    public static bool IsLocal(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
               || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    public void Dispose() => _udp.Dispose();
}

/// <summary>This PC's addresses, the one a phone on Wi-Fi is most likely to reach first.</summary>
public static class LanAddresses
{
    private static readonly string[] VirtualMarks = { "virtual", "hyper-v", "vpn", "tap-", " tap ", "wireguard", "tailscale", "wsl", "vmware", "virtualbox" };

    /// <summary>0 = the real network (has a router), 1 = another real adapter, 2 = VPN or virtual adapter.</summary>
    public static int Rank(string name, string description, bool hasRouter)
    {
        string text = $" {name} {description} ".ToLowerInvariant();
        return VirtualMarks.Any(text.Contains) ? 2 : hasRouter ? 0 : 1;
    }

    public static IEnumerable<string> List() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => (Nic: n, Props: n.GetIPProperties()))
            .OrderBy(x => Rank(x.Nic.Name, x.Nic.Description,
                x.Props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))))
            .SelectMany(x => x.Props.UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !a.ToString().StartsWith("169.254."))
            .Select(a => a.ToString()).Distinct();
}
