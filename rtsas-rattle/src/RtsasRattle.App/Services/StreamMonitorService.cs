using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using RtsasRattle.Models;

namespace RtsasRattle.Services;

public interface IStreamMonitorService
{
    Task<StreamStatus> CheckStreamAsync(StreamChannel channel, string defaultPassword, TimeSpan timeout, CancellationToken cancellationToken = default);
}

public sealed class StreamMonitorService : IStreamMonitorService, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly RattleDecisions _rattle;

    public Streaming.AudioStreamServer? LocalServer { get; set; }
    public Action<string>? Trace { get; set; }

    public StreamMonitorService(RattleDecisions rattle, HttpClient? httpClient = null)
    {
        _rattle = rattle;
        if (httpClient != null)
        {
            _httpClient = httpClient;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 3,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                ConnectTimeout = TimeSpan.FromSeconds(5)
            };
            _httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("RTSAS-Rattle/1.0 (Windows)");
        }
    }

    private bool IsLocalChannel(StreamChannel channel)
    {
        if (LocalServer == null || !LocalServer.IsRunning || channel.Port != LocalServer.Port)
            return false;
        var host = string.IsNullOrWhiteSpace(channel.Host) ? "127.0.0.1" : channel.Host.Trim();
        return host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<StreamStatus> CheckStreamAsync(
        StreamChannel channel,
        string defaultPassword,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (IsLocalChannel(channel))
        {
            var mount = LocalServer!.GetMount(channel.MountPath);
            if (mount != null)
                return mount.GetStatusSnapshot(channel.Id);
        }

        string[] plan;
        try
        {
            plan = _rattle.ProbePlan(channel.ServerType).Split(',', StringSplitOptions.RemoveEmptyEntries);
        }
        catch
        {
            plan = RattleReference.ProbePlan(channel.ServerType).Split(',', StringSplitOptions.RemoveEmptyEntries);
        }
        if (plan.Length == 0)
            plan = new[] { "direct" };
        Trace?.Invoke($"{channel.Name}: plan={string.Join(",", plan)}");

        var effectivePassword = channel.UseDefaultPassword ? defaultPassword : channel.CustomPassword;
        var stopwatch = Stopwatch.StartNew();
        StreamStatus? last = null;
        var totalMs = Math.Max(500, timeout.TotalMilliseconds);
        foreach (var probe in plan)
        {
            var remaining = totalMs - stopwatch.ElapsedMilliseconds;
            if (remaining <= 0)
                break;
            var perAttempt = Math.Max(800, totalMs / plan.Length);
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(perAttempt, remaining)));
            try
            {
                var status = await RunProbeAsync(probe, channel, effectivePassword, stopwatch, attemptCts.Token).ConfigureAwait(false);
                Trace?.Invoke($"{channel.Name}: {probe} -> {(status == null ? "null" : status.IsOnline ? "online" : "offline: " + status.StatusMessage)}");
                if (status != null)
                {
                    last = status;
                    if (status.IsOnline)
                        return status;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                last = StreamStatus.Offline(channel.Id, "Request timed out", stopwatch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                last = StreamStatus.Offline(channel.Id, ex.Message, stopwatch.ElapsedMilliseconds);
            }
        }

        return last ?? StreamStatus.Offline(channel.Id, "No monitoring probe returned a result", stopwatch.ElapsedMilliseconds);
    }

    private async Task<StreamStatus?> RunProbeAsync(
        string probe,
        StreamChannel channel,
        string password,
        Stopwatch stopwatch,
        CancellationToken ct)
    {
        return probe switch
        {
            "icecast-json" => await QueryIcecastJsonAsync(channel, stopwatch, ct).ConfigureAwait(false),
            "icecast-admin-xml" => await QueryIcecastAdminXmlAsync(channel, password, stopwatch, ct).ConfigureAwait(false),
            "shoutcast-v2" => await QueryShoutcastV2Async(channel, password, stopwatch, ct).ConfigureAwait(false),
            "shoutcast-v1" => await QueryShoutcastV1Async(channel, stopwatch, ct).ConfigureAwait(false),
            "direct" => await ProbeDirectStreamAsync(channel, stopwatch, ct).ConfigureAwait(false),
            _ => null
        };
    }

    private static string BuildBaseUrl(StreamChannel channel)
    {
        var host = string.IsNullOrWhiteSpace(channel.Host) ? "127.0.0.1" : channel.Host.Trim();
        if (host.Contains(':') && !host.StartsWith('['))
            host = "[" + host + "]";
        return $"http://{host}:{channel.Port}";
    }

    private static string NormalizeMount(string? mount)
    {
        if (string.IsNullOrWhiteSpace(mount))
            return "/";
        var trimmed = mount.Trim();
        return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
    }

    public async Task<StreamStatus?> QueryIcecastJsonAsync(StreamChannel channel, Stopwatch stopwatch, CancellationToken ct)
    {
        var targetMount = NormalizeMount(channel.MountPath);
        var url = BuildBaseUrl(channel) + "/status-json.xsl";
        try
        {
            using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return StreamStatus.Offline(channel.Id, $"Icecast status JSON returned HTTP {(int)response.StatusCode}", stopwatch.ElapsedMilliseconds);
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseIcecastJson(json, targetMount, channel.Id, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return StreamStatus.Offline(channel.Id, ex.Message, stopwatch.ElapsedMilliseconds);
        }
    }

    public async Task<StreamStatus?> QueryIcecastAdminXmlAsync(StreamChannel channel, string password, Stopwatch stopwatch, CancellationToken ct)
    {
        var targetMount = NormalizeMount(channel.MountPath);
        var url = BuildBaseUrl(channel) + "/admin/stats.xml";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(password))
            {
                var auth = Encoding.UTF8.GetBytes($"admin:{password}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(auth));
            }
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return StreamStatus.Offline(channel.Id, $"Icecast admin XML returned HTTP {(int)response.StatusCode}", stopwatch.ElapsedMilliseconds);
            var xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseIcecastAdminXml(xml, targetMount, channel.Id, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return StreamStatus.Offline(channel.Id, ex.Message, stopwatch.ElapsedMilliseconds);
        }
    }

    public StreamStatus? ParseIcecastJson(string json, string targetMount, Guid channelId, long latencyMs)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("icestats", out var iceStats) ||
                !iceStats.TryGetProperty("source", out var sourceProp))
                return null;

            var sources = new List<JsonElement>();
            if (sourceProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in sourceProp.EnumerateArray())
                    sources.Add(element);
            }
            else if (sourceProp.ValueKind == JsonValueKind.Object)
            {
                sources.Add(sourceProp);
            }

            var singleSource = sources.Count == 1;
            foreach (var src in sources)
            {
                var listenUrl = GetJsonString(src, "listenurl") ?? string.Empty;
                var mount = GetJsonString(src, "mount") ?? string.Empty;
                bool matches;
                try { matches = _rattle.IcecastSourceMatch(listenUrl, mount, targetMount, singleSource); }
                catch { matches = RattleReference.IcecastSourceMatch(listenUrl, mount, targetMount, singleSource); }
                if (!matches)
                    continue;

                var listeners = GetJsonInt(src, "listeners");
                var peak = GetJsonInt(src, "listener_peak");
                var max = GetJsonInt(src, "max_listeners");
                var serverType = GetJsonString(src, "server_type");
                var audioInfo = GetJsonString(src, "audio_info") ?? string.Empty;
                var title = GetJsonString(src, "title") ?? GetJsonString(src, "server_name") ?? string.Empty;
                var desc = GetJsonString(src, "server_description") ?? string.Empty;

                (int bitrate, int samplerate, int channels) ai;
                try { ai = _rattle.ParseAudioInfo(audioInfo); }
                catch { ai = RattleReference.ParseAudioInfo(audioInfo); }
                var directBitrate = GetJsonInt(src, "bitrate");
                var bitrate = directBitrate > 0 ? directBitrate : ai.bitrate;
                string format;
                try { format = _rattle.FormatFromMime(serverType ?? string.Empty, audioInfo); }
                catch { format = RattleReference.FormatFromMime(serverType ?? string.Empty, audioInfo); }

                return new StreamStatus
                {
                    ChannelId = channelId,
                    IsOnline = true,
                    ConcurrentListeners = listeners,
                    PeakListeners = peak,
                    MaxListeners = max,
                    AudioFormat = format,
                    BitRateKbps = bitrate,
                    SampleRateHz = ai.samplerate,
                    Channels = ai.channels,
                    StreamTitle = title,
                    ServerDescription = desc,
                    LatencyMs = latencyMs,
                    LastChecked = DateTime.Now,
                    StatusMessage = $"Online ({latencyMs}ms)",
                    RawContentType = serverType ?? string.Empty
                };
            }
        }
        catch
        {
            // Malformed stats JSON is treated as a failed probe, never as a crash.
        }
        return null;
    }

    public StreamStatus? ParseIcecastAdminXml(string xml, string targetMount, Guid channelId, long latencyMs)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            foreach (var src in doc.Descendants("source"))
            {
                var mount = src.Attribute("mount")?.Value;
                if (mount == null || !NormalizeMount(mount).Equals(NormalizeMount(targetMount), StringComparison.OrdinalIgnoreCase))
                    continue;
                int listeners = ParseInt(src.Element("listeners")?.Value);
                int peak = ParseInt(src.Element("listener_peak")?.Value);
                int max = ParseInt(src.Element("max_listeners")?.Value);
                var serverType = src.Element("server_type")?.Value;
                var audioInfo = src.Element("audio_info")?.Value ?? string.Empty;
                var title = src.Element("title")?.Value ?? src.Element("server_name")?.Value ?? string.Empty;
                var desc = src.Element("server_description")?.Value ?? string.Empty;

                (int bitrate, int samplerate, int channels) ai;
                try { ai = _rattle.ParseAudioInfo(audioInfo); }
                catch { ai = RattleReference.ParseAudioInfo(audioInfo); }
                int directBitrate = ParseInt(src.Element("bitrate")?.Value);
                var bitrate = directBitrate > 0 ? directBitrate : ai.bitrate;
                string format;
                try { format = _rattle.FormatFromMime(serverType ?? string.Empty, audioInfo); }
                catch { format = RattleReference.FormatFromMime(serverType ?? string.Empty, audioInfo); }

                return new StreamStatus
                {
                    ChannelId = channelId,
                    IsOnline = true,
                    ConcurrentListeners = listeners,
                    PeakListeners = peak,
                    MaxListeners = max,
                    AudioFormat = format,
                    BitRateKbps = bitrate,
                    SampleRateHz = ai.samplerate,
                    Channels = ai.channels,
                    StreamTitle = title,
                    ServerDescription = desc,
                    LatencyMs = latencyMs,
                    LastChecked = DateTime.Now,
                    StatusMessage = $"Online ({latencyMs}ms)",
                    RawContentType = serverType ?? string.Empty
                };
            }
        }
        catch { }
        return null;
    }

    public async Task<StreamStatus?> QueryShoutcastV2Async(StreamChannel channel, string password, Stopwatch stopwatch, CancellationToken ct)
    {
        var sid = ExtractSid(channel.MountPath);
        var url = BuildBaseUrl(channel) + $"/stats?sid={sid}&json=1";
        if (!string.IsNullOrEmpty(password))
            url += $"&pass={Uri.EscapeDataString(password)}";
        try
        {
            using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return StreamStatus.Offline(channel.Id, $"SHOUTcast v2 stats returned HTTP {(int)response.StatusCode}", stopwatch.ElapsedMilliseconds);
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseShoutcastV2Json(json, channel.Id, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return StreamStatus.Offline(channel.Id, ex.Message, stopwatch.ElapsedMilliseconds);
        }
    }

    public StreamStatus? ParseShoutcastV2Json(string json, Guid channelId, long latencyMs)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("streamstatus", out _) && GetJsonInt(root, "streamstatus") == 0)
                return StreamStatus.Offline(channelId, "SHOUTcast stream inactive", latencyMs);

            int listeners = GetJsonInt(root, "currentlisteners");
            int peak = GetJsonInt(root, "peaklisteners");
            int max = GetJsonInt(root, "maxlisteners");
            int bitrate = GetJsonInt(root, "bitrate");
            int samplerate = GetJsonInt(root, "samprate");
            var songTitle = GetJsonString(root, "songtitle") ?? string.Empty;
            var serverTitle = GetJsonString(root, "servertitle") ?? string.Empty;
            var content = GetJsonString(root, "content") ?? string.Empty;
            string format;
            try { format = _rattle.FormatFromMime(content); }
            catch { format = RattleReference.FormatFromMime(content); }
            return new StreamStatus
            {
                ChannelId = channelId,
                IsOnline = true,
                ConcurrentListeners = listeners,
                PeakListeners = peak,
                MaxListeners = max,
                AudioFormat = format,
                BitRateKbps = bitrate,
                SampleRateHz = samplerate,
                StreamTitle = songTitle,
                ServerDescription = serverTitle,
                LatencyMs = latencyMs,
                LastChecked = DateTime.Now,
                StatusMessage = $"Online ({latencyMs}ms)",
                RawContentType = content
            };
        }
        catch { return null; }
    }

    public async Task<StreamStatus?> QueryShoutcastV1Async(StreamChannel channel, Stopwatch stopwatch, CancellationToken ct)
    {
        var url = BuildBaseUrl(channel) + "/7.html";
        try
        {
            using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return StreamStatus.Offline(channel.Id, $"SHOUTcast v1 stats returned HTTP {(int)response.StatusCode}", stopwatch.ElapsedMilliseconds);
            var html = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseShoutcastV1Html(html, channel.Id, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return StreamStatus.Offline(channel.Id, ex.Message, stopwatch.ElapsedMilliseconds);
        }
    }

    public StreamStatus? ParseShoutcastV1Html(string html, Guid channelId, long latencyMs)
    {
        try
        {
            var bodyStart = html.IndexOf("<body>", StringComparison.OrdinalIgnoreCase);
            var bodyEnd = html.IndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            var content = bodyStart >= 0 && bodyEnd > bodyStart
                ? html[(bodyStart + 6)..bodyEnd].Trim()
                : html.Trim();
            var parts = content.Split(',', 7);
            if (parts.Length < 6)
                return null;
            int current = ParseInt(parts[0]);
            int status = ParseInt(parts[1]);
            int peak = ParseInt(parts[2]);
            int max = ParseInt(parts[3]);
            int bitrate = ParseInt(parts[5]);
            var title = parts.Length > 6 ? parts[6] : string.Empty;
            if (status == 0)
                return StreamStatus.Offline(channelId, "Stream offline", latencyMs);
            return new StreamStatus
            {
                ChannelId = channelId,
                IsOnline = true,
                ConcurrentListeners = current,
                PeakListeners = peak,
                MaxListeners = max,
                AudioFormat = "MP3",
                BitRateKbps = bitrate,
                StreamTitle = title,
                LatencyMs = latencyMs,
                LastChecked = DateTime.Now,
                StatusMessage = $"Online ({latencyMs}ms)"
            };
        }
        catch { return null; }
    }

    public async Task<StreamStatus?> ProbeDirectStreamAsync(StreamChannel channel, Stopwatch stopwatch, CancellationToken ct)
    {
        var url = channel.FormattedUrl;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Icy-MetaData", "1");
            request.Headers.Range = new RangeHeaderValue(0, 1024);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            stopwatch.Stop();
            var latency = stopwatch.ElapsedMilliseconds;
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.PartialContent)
                return StreamStatus.Offline(channel.Id, $"HTTP {(int)response.StatusCode} {response.StatusCode}", latency);

            var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var icyBr = GetHeaderValue(response, "icy-br");
            var icyName = GetHeaderValue(response, "icy-name");
            var icyGenre = GetHeaderValue(response, "icy-genre");
            int bitrate;
            try { bitrate = _rattle.ParseBitrate(icyBr ?? string.Empty); }
            catch { bitrate = RattleReference.ParseBitrate(icyBr ?? string.Empty); }
            string format;
            try { format = _rattle.FormatFromMime(contentType); }
            catch { format = RattleReference.FormatFromMime(contentType); }
            return new StreamStatus
            {
                ChannelId = channel.Id,
                IsOnline = true,
                ConcurrentListeners = 0,
                AudioFormat = format,
                BitRateKbps = bitrate,
                StreamTitle = icyName ?? channel.Name,
                ServerDescription = icyGenre ?? string.Empty,
                LatencyMs = latency,
                LastChecked = DateTime.Now,
                StatusMessage = $"Online ({latency}ms)",
                RawContentType = contentType
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return StreamStatus.Offline(channel.Id, "Connection timed out", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return StreamStatus.Offline(channel.Id, ex.Message, stopwatch.ElapsedMilliseconds);
        }
    }

    public async Task<Dictionary<Guid, StreamStatus>> CheckAllStreamsAsync(
        IEnumerable<StreamChannel> channels,
        string defaultPassword,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var channelList = channels.Where(c => c.Enabled).ToList();
        var results = new Dictionary<Guid, StreamStatus>();
        using var semaphore = new SemaphoreSlim(16);
        var tasks = channelList.Select(async channel =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                StreamStatus status;
                try
                {
                    status = await CheckStreamAsync(channel, defaultPassword, timeout, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    status = StreamStatus.Offline(channel.Id, ex.Message);
                }
                return (channel.Id, status);
            }
            finally
            {
                semaphore.Release();
            }
        }).ToList();
        var completed = await Task.WhenAll(tasks).ConfigureAwait(false);
        foreach (var (id, status) in completed)
            results[id] = status;
        return results;
    }

    public async Task<List<ListenerInfo>> GetListenersAsync(
        StreamChannel channel,
        string defaultPassword,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (IsLocalChannel(channel))
        {
            var mount = LocalServer!.GetMount(channel.MountPath);
            if (mount != null)
                return mount.GetConnectedListeners();
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        var effectivePassword = channel.UseDefaultPassword ? defaultPassword : channel.CustomPassword;
        var baseUrl = BuildBaseUrl(channel);
        var cleanMount = NormalizeMount(channel.MountPath);
        var sid = ExtractSid(channel.MountPath);

        foreach (var url in new[]
                 {
                     $"{baseUrl}/admin/listclients?mount={Uri.EscapeDataString(cleanMount)}",
                     $"{baseUrl}/admin/listclients.xsl?mount={Uri.EscapeDataString(cleanMount)}"
                 })
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrEmpty(effectivePassword))
                {
                    var auth = Encoding.UTF8.GetBytes($"admin:{effectivePassword}");
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(auth));
                }
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    continue;
                var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var list = ParseIcecastListenersXml(body);
                if (list.Count > 0)
                    return list;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }
        }

        try
        {
            var url = $"{baseUrl}/admin.cgi?mode=viewxml&page=3&sid={sid}";
            if (!string.IsNullOrEmpty(effectivePassword))
                url += $"&pass={Uri.EscapeDataString(effectivePassword)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(effectivePassword))
            {
                var auth = Encoding.UTF8.GetBytes($"admin:{effectivePassword}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(auth));
            }
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                return ParseShoutcastListenersXml(body);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { }
        return new List<ListenerInfo>();
    }

    public List<ListenerInfo> ParseIcecastListenersXml(string xmlOrHtml)
    {
        var result = new List<ListenerInfo>();
        try
        {
            var doc = XDocument.Parse(xmlOrHtml);
            var index = 1;
            foreach (var node in doc.Descendants("listener"))
            {
                var ip = node.Element("IP")?.Value ?? node.Element("ip")?.Value ?? string.Empty;
                var ua = node.Element("UserAgent")?.Value ?? node.Element("useragent")?.Value ?? string.Empty;
                var connected = ParseInt(node.Element("Connected")?.Value ?? node.Element("connected")?.Value);
                var id = long.TryParse(node.Element("ID")?.Value ?? node.Element("id")?.Value, out var parsedId) ? parsedId : index++;
                if (!string.IsNullOrWhiteSpace(ip))
                    result.Add(new ListenerInfo
                    {
                        Id = id,
                        IpAddress = ip.Trim(),
                        UserAgent = string.IsNullOrWhiteSpace(ua) ? "Unknown Player" : ua.Trim(),
                        ConnectedSeconds = connected,
                        Location = IpLocation(ip.Trim())
                    });
            }
            if (result.Count > 0)
                return result;
        }
        catch
        {
            // HTML admin page fallback below.
        }

        foreach (Match match in Regex.Matches(xmlOrHtml, @"(?:IP|ip)[\s:>]+([0-9a-fA-F\.:]+)", RegexOptions.IgnoreCase))
        {
            if (match.Groups.Count > 1 && IPAddress.TryParse(match.Groups[1].Value, out _))
            {
                var ip = match.Groups[1].Value;
                result.Add(new ListenerInfo
                {
                    Id = result.Count + 1,
                    IpAddress = ip,
                    UserAgent = "Web Player / Stream Client",
                    ConnectedSeconds = 60,
                    Location = IpLocation(ip)
                });
            }
        }
        return result;
    }

    public List<ListenerInfo> ParseShoutcastListenersXml(string xml)
    {
        var result = new List<ListenerInfo>();
        try
        {
            var doc = XDocument.Parse(xml);
            var index = 1;
            foreach (var node in doc.Descendants("LISTENER"))
            {
                var ip = node.Element("HOSTNAME")?.Value ?? node.Element("IP")?.Value ?? string.Empty;
                var ua = node.Element("USERAGENT")?.Value ?? string.Empty;
                var connected = ParseInt(node.Element("CONNECTTIME")?.Value);
                var id = long.TryParse(node.Element("UID")?.Value ?? node.Element("POINTER")?.Value, out var parsedId) ? parsedId : index++;
                if (!string.IsNullOrWhiteSpace(ip))
                    result.Add(new ListenerInfo
                    {
                        Id = id,
                        IpAddress = ip.Trim(),
                        UserAgent = string.IsNullOrWhiteSpace(ua) ? "SHOUTcast Client" : ua.Trim(),
                        ConnectedSeconds = connected,
                        Location = IpLocation(ip.Trim())
                    });
            }
        }
        catch { }
        return result;
    }

    private string IpLocation(string ip)
    {
        try { return _rattle.IpLocation(ip); }
        catch { return RattleReference.IpLocation(ip); }
    }

    private static string? GetHeaderValue(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out var values))
            return values.FirstOrDefault();
        if (response.Content.Headers.TryGetValues(name, out var contentValues))
            return contentValues.FirstOrDefault();
        return null;
    }

    private static int ExtractSid(string mount)
    {
        var cleaned = mount.Trim().TrimStart('/');
        return int.TryParse(cleaned, out var sid) ? sid : 1;
    }

    private static string? GetJsonString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var prop))
            return null;
        if (prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        if (prop.ValueKind == JsonValueKind.Number)
            return prop.ToString();
        return null;
    }

    private static int GetJsonInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var prop))
            return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var number))
            return number;
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out var parsed))
            return parsed;
        return 0;
    }

    private static int ParseInt(string? value) => int.TryParse(value, out var result) ? result : 0;

    public void Dispose() => _httpClient.Dispose();
}
