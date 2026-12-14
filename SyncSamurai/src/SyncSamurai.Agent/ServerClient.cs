using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

public sealed class ServerException(string message, int status = 0) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Talks to the SyncSamurai PC. The connection is only accepted if the PC's certificate matches the fingerprint
/// pinned at pairing; before pairing, <see cref="ProbeAsync"/> reports the fingerprint for the user to compare.
/// </summary>
public sealed class ServerClient : IDisposable
{
    private readonly HttpClient _http;
    private string? _seenFingerprint;

    /// <param name="pinnedFingerprint">null only for the pairing handshake.</param>
    public ServerClient(string server, string? pinnedFingerprint, string? token = null)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    _seenFingerprint = Api.Fingerprint(cert.GetRawCertData());
                    return pinnedFingerprint is null || string.Equals(_seenFingerprint, pinnedFingerprint, StringComparison.OrdinalIgnoreCase);
                },
            },
        };
        if (!Uri.TryCreate($"https://{NormalizeServer(server)}/", UriKind.Absolute, out var address))
            throw new ServerException($"'{server}' isn't an address. Type it as the PC shows it, for example 192.168.1.20:47321");
        _http = new HttpClient(handler) { BaseAddress = address, Timeout = TimeSpan.FromMinutes(10) };
        if (token is not null) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SyncSamuraiPro-Agent/1.0");
    }

    /// <summary>"pc", "pc:47321", "192.168.1.5" → host:port.</summary>
    public static string NormalizeServer(string server)
    {
        server = server.Trim();
        if (server.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) server = server[8..];
        server = server.TrimEnd('/');
        bool hasPort = server.StartsWith('[') ? server.Contains("]:") : server.Count(c => c == ':') == 1;
        return hasPort ? server : $"{server}:{Api.DefaultPort}";
    }

    public static ServerClient ForConfig(AgentConfig c) => new(c.Server, c.Fingerprint, c.GetToken());

    public async Task<ServerInfo> ProbeAsync(CancellationToken ct = default)
    {
        var info = await Call<ServerInfo>(() => _http.GetAsync("api/info", ct), ct);
        return info with { Fingerprint = _seenFingerprint ?? info.Fingerprint };
    }

    public Task<PairResponse> PairAsync(PairRequest req, CancellationToken ct) =>
        Call<PairResponse>(() => _http.PostAsJsonAsync("api/pair", req, Api.Json, ct), ct);

    public Task HelloAsync(HelloRequest req, CancellationToken ct) =>
        Call<object>(() => _http.PostAsJsonAsync("api/v1/hello", req, Api.Json, ct), ct);

    public Task<CheckInResponse> CheckInAsync(CheckInRequest req, CancellationToken ct) =>
        Call<CheckInResponse>(() => _http.PostAsJsonAsync("api/v1/checkin", req, Api.Json, ct), ct);

    public Task<ProgressAnswer> ProgressAsync(BackupProgress p, CancellationToken ct) =>
        Call<ProgressAnswer>(() => _http.PostAsJsonAsync("api/v1/progress", p, Api.Json, ct), ct);

    public Task<ManifestResponse> ManifestAsync(ManifestRequest req, CancellationToken ct) =>
        Call<ManifestResponse>(() => _http.PostAsJsonAsync("api/v1/manifest", req, Api.Json, ct), ct);

    public Task<UploadState> StartUploadAsync(UploadStart req, CancellationToken ct) =>
        Call<UploadState>(() => _http.PostAsJsonAsync("api/v1/upload", req, Api.Json, ct), ct);

    public Task<UploadState> SendChunkAsync(string uploadId, long offset, ReadOnlyMemory<byte> data, CancellationToken ct) =>
        Call<UploadState>(() =>
        {
            var content = new ReadOnlyMemoryContent(data);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return _http.PutAsync($"api/v1/upload/{uploadId}?offset={offset}", content, ct);
        }, ct);

    /// <summary>Free space where this backup is kept on the PC; null when an older PC app can't say.</summary>
    public async Task<PcSpace?> PcSpaceAsync(string resource, CancellationToken ct)
    {
        try { return await Call<PcSpace>(() => _http.GetAsync($"api/v1/space?resource={Uri.EscapeDataString(resource)}", ct), ct); }
        catch (ServerException ex) when (ex.Status == 404) { return null; }
    }

    public async Task BackupSetAsync(string resource, BackupSet set, CancellationToken ct)
    {
        try { await Call<object>(() => _http.PostAsJsonAsync($"api/v1/backup-set?resource={Uri.EscapeDataString(resource)}", set, Api.Json, ct), ct); }
        catch (ServerException ex) when (ex.Status == 404) { /* an older PC app */ }
    }

    public Task<FinishResponse> FinishAsync(FinishRequest req, CancellationToken ct) =>
        Call<FinishResponse>(() => _http.PostAsJsonAsync("api/v1/finish", req, Api.Json, ct), ct);

    public Task<JobListing> JobFilesAsync(string jobId, CancellationToken ct) =>
        Call<JobListing>(() => _http.GetAsync($"api/v1/job/{jobId}/files", ct), ct);

    public async Task JobDownloadAsync(string jobId, string path, Stream to, CancellationToken ct)
    {
        using var resp = await Send(() => _http.GetAsync($"api/v1/job/{jobId}/file?path={Uri.EscapeDataString(path)}", HttpCompletionOption.ResponseHeadersRead, ct));
        await EnsureOk(resp, ct);
        await resp.Content.CopyToAsync(to, ct);
    }

    public Task<UploadState> JobUploadAsync(string jobId, string path, long offset, long size, long mtimeMs, string sha256, ReadOnlyMemory<byte> data, CancellationToken ct) =>
        Call<UploadState>(() =>
        {
            var content = new ReadOnlyMemoryContent(data);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return _http.PutAsync($"api/v1/job/{jobId}/file?path={Uri.EscapeDataString(path)}&offset={offset}&size={size}&mtime={mtimeMs}&sha256={sha256}", content, ct);
        }, ct);

    public Task JobDeleteAsync(string jobId, string path, CancellationToken ct) =>
        Call<object>(() => _http.DeleteAsync($"api/v1/job/{jobId}/file?path={Uri.EscapeDataString(path)}", ct), ct);

    public Task JobDoneAsync(string jobId, JobDone done, CancellationToken ct) =>
        Call<object>(() => _http.PostAsJsonAsync($"api/v1/job/{jobId}/done", done, Api.Json, ct), ct);

    public Task<List<string>> ResourcesAsync(CancellationToken ct) =>
        Call<List<string>>(() => _http.GetAsync("api/v1/resources", ct), ct);

    public Task<List<RemoteFile>> FilesAsync(string resource, CancellationToken ct) =>
        Call<List<RemoteFile>>(() => _http.GetAsync($"api/v1/files?resource={Uri.EscapeDataString(resource)}", ct), ct);

    public async Task DownloadAsync(string resource, string path, Stream to, CancellationToken ct)
    {
        using var resp = await Send(() => _http.GetAsync($"api/v1/file?resource={Uri.EscapeDataString(resource)}&path={Uri.EscapeDataString(path)}",
            HttpCompletionOption.ResponseHeadersRead, ct));
        await EnsureOk(resp, ct);
        await resp.Content.CopyToAsync(to, ct);
    }

    private async Task<T> Call<T>(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        using var resp = await Send(send);
        await EnsureOk(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<T>(Api.Json, ct))!;
    }

    private async Task<HttpResponseMessage> Send(Func<Task<HttpResponseMessage>> send)
    {
        try { return await send(); }
        catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
        {
            throw new ServerException("the PC's certificate doesn't match the one this device paired with. If SyncSamurai Pro was " +
                                      "reinstalled on the PC, pair again; otherwise something may be intercepting the connection.");
        }
        catch (HttpRequestException ex)
        {
            throw new ServerException("can't reach the SyncSamurai Pro PC: " + (ex.InnerException?.Message ?? ex.Message));
        }
        catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            throw new ServerException("the SyncSamurai Pro PC didn't answer. Check the address, that both are on the same network, " +
                                      "and that the PC's firewall allows SyncSamurai Pro.");
        }
    }

    private static async Task EnsureOk(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        string message;
        try { message = (await resp.Content.ReadFromJsonAsync<ErrorBody>(Api.Json, ct))?.Error ?? resp.ReasonPhrase ?? "error"; }
        catch { message = $"{(int)resp.StatusCode} {resp.ReasonPhrase}"; }
        throw new ServerException(message, (int)resp.StatusCode);
    }

    public void Dispose() => _http.Dispose();
}
