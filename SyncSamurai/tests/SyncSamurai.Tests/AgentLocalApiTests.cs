using System.Net;
using System.Net.Sockets;
using SyncSamurai.Agent;

namespace SyncSamurai.Tests;

/// <summary>What the agent's window relies on: only holders of the current secret get in, and runs are listed file by file.</summary>
[Collection("agent-folders")]
public sealed class AgentLocalApiTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "ss-api-" + Guid.NewGuid().ToString("N"));

    public AgentLocalApiTests() => Environment.SetEnvironmentVariable("SSAGENT_HOME", _home);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SSAGENT_HOME", null);
        try { Directory.Delete(_home, true); } catch (IOException) { }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task<HttpStatusCode> Ask(int port, string? token, string? host = null)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var r = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/notices");
        if (token is not null) r.Headers.Add("X-SS-Token", token);
        if (host is not null) r.Headers.Host = host;
        using var answer = await http.SendAsync(r);
        return answer.StatusCode;
    }

    [Fact]
    public async Task OnlyTheCurrentSecretFromThisMachineGetsIn()
    {
        int port = FreePort();
        string file = Path.Combine(_home, "ui-token"), first;
        await using (var api = await LocalApi.StartAsync(port, CancellationToken.None))
        {
            first = File.ReadAllText(file);
            Assert.Equal(HttpStatusCode.OK, await Ask(port, first));
            Assert.Equal(HttpStatusCode.Forbidden, await Ask(port, null));
            Assert.Equal(HttpStatusCode.Forbidden, await Ask(port, "wrong"));
            Assert.Equal(HttpStatusCode.Forbidden, await Ask(port, first, "pc.example"));
            await api.StopAsync();
        }
        int next = FreePort();
        await using var again = await LocalApi.StartAsync(next, CancellationToken.None);
        string second = File.ReadAllText(file);
        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(next, first));
        Assert.Equal(HttpStatusCode.OK, await Ask(next, second));
    }

    [Fact]
    public void ARunListsItsFilesAndOnlySendsWhatChanged()
    {
        RunMonitor.Start(null!, CancellationToken.None);
        RunMonitor.Plan("Docs", new[] { ("a.txt", 100L, 0L, "send"), ("b.txt", 0L, 0L, "send") });
        var all = RunMonitor.View("", 0);
        Assert.Equal(2, all.Items.Count);
        Assert.All(all.Items, i => Assert.Equal(RunItem.Waiting, i.State));

        RunMonitor.Copying("Docs", "a.txt", 40);
        var changed = RunMonitor.View(all.RunId, all.Seq);
        Assert.Equal(("a.txt", RunItem.Copying, 40), (changed.Items.Single().Path, changed.Items[0].State, changed.Items[0].Percent));

        RunMonitor.Finished("Docs", "a.txt", true);
        RunMonitor.Finished("Docs", "b.txt", false, "in use");
        var end = RunMonitor.View(all.RunId, changed.Seq);
        Assert.Equal(new[] { RunItem.Done, RunItem.Failed }, end.Items.Select(i => i.State));
        Assert.Empty(RunMonitor.View(all.RunId, end.Seq).Items);

        // A new run starts the list over, whatever the window had already seen.
        var token = RunMonitor.Start(null!, CancellationToken.None);
        Assert.Empty(RunMonitor.View(all.RunId, end.Seq).Items);
        RunMonitor.Stop();
        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public void NoticesAreHandedOutOnce()
    {
        long before = RunMonitor.LastNotice;
        RunMonitor.Notify(Notice.Problem, "Backup failed", "no connection");
        var fresh = RunMonitor.Notices(before);
        Assert.Equal("Backup failed", fresh.Single().Title);
        Assert.Empty(RunMonitor.Notices(RunMonitor.LastNotice));
    }
}
