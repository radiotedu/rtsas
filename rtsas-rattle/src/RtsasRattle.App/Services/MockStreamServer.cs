using System.Net;
using System.Text;
using System.Collections.Concurrent;

namespace RtsasRattle.Services;

/// <summary>
/// Local loopback-only mock Icecast/SHOUTcast server used by the optional demo
/// feed. It serves realistic status JSON/XML, listener lists and tiny stream
/// responses so every monitoring protocol can be exercised without a real
/// station or external network connection.
/// </summary>
public sealed class MockStreamServer : IDisposable
{
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _serverTask;
    private readonly int _port;

    public int Port => _port;
    public bool IsRunning => _listener?.IsListening ?? false;
    public ConcurrentQueue<string> Errors { get; } = new();

    public MockStreamServer(int port = 8000) => _port = port;

    public void Start()
    {
        if (IsRunning)
            return;
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            try { listener.Close(); } catch { }
            throw new InvalidOperationException($"Demo feed could not listen on 127.0.0.1:{_port}: {ex.Message}", ex);
        }
        _listener = listener;
        _cts = new CancellationTokenSource();
        _serverTask = Task.Run(() => ListenLoopAsync(listener, _cts.Token));
    }

    private async Task ListenLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (OperationCanceledException) { break; }
            catch { continue; }
            HandleRequest(context);
        }
    }

    private void HandleRequest(HttpListenerContext context)
    {
        try
        {
            var req = context.Request;
            var resp = context.Response;
            var path = req.Url?.AbsolutePath.ToLowerInvariant() ?? "/";
            var query = req.Url?.Query.ToLowerInvariant() ?? string.Empty;

            if (path == "/status-json.xsl")
            {
                var live = 140 + Random.Shared.Next(-5, 8);
                var mobile = 85 + Random.Shared.Next(-3, 4);
                var studio = 12 + Random.Shared.Next(-1, 2);
                var json = $$"""
                {
                  "icestats": {
                    "admin": "admin@radio.example",
                    "host": "127.0.0.1",
                    "location": "Local Demo Feed",
                    "server_id": "RTSAS-Rattle Demo Mock/1.0",
                    "source": [
                      {
                        "audio_info": "channels=2;samplerate=44100;bitrate=320",
                        "bitrate": 320,
                        "genre": "Rock / Alternative",
                        "listener_peak": 250,
                        "listeners": {{live}},
                        "listenurl": "http://127.0.0.1:{{_port}}/live",
                        "server_description": "Main High-Quality Studio Live Broadcast",
                        "server_name": "RTSAS Demo FM - Live Main",
                        "server_type": "audio/mpeg",
                        "title": "Demo Track - Bohemian Rhapsody"
                      },
                      {
                        "audio_info": "channels=2;samplerate=44100;bitrate=64",
                        "bitrate": 64,
                        "genre": "Pop / Hits",
                        "listener_peak": 120,
                        "listeners": {{mobile}},
                        "listenurl": "http://127.0.0.1:{{_port}}/mobile.aac",
                        "server_description": "Low Bandwidth Mobile Stream",
                        "server_name": "RTSAS Demo FM - Mobile",
                        "server_type": "audio/aacp",
                        "title": "Demo Track - Get Lucky"
                      },
                      {
                        "audio_info": "channels=2;samplerate=96000;bitrate=1411",
                        "bitrate": 1411,
                        "genre": "Audiophile FLAC",
                        "listener_peak": 30,
                        "listeners": {{studio}},
                        "listenurl": "http://127.0.0.1:{{_port}}/studio.flac",
                        "server_description": "Master Lossless Feed",
                        "server_name": "RTSAS Demo FM - Studio Master",
                        "server_type": "audio/flac",
                        "title": "Demo Track - Sultans of Swing"
                      }
                    ]
                  }
                }
                """;
                Write(resp, 200, "application/json", json);
                return;
            }

            if (path == "/admin/listclients" || path == "/admin/listclients.xsl")
            {
                var mount = req.QueryString["mount"] ?? "/live";
                var safeMount = System.Security.SecurityElement.Escape(mount) ?? "/live";
                var xml = $$"""
                <icestats>
                  <source mount="{{safeMount}}">
                    <Listeners>5</Listeners>
                    <listener><IP>192.168.1.105</IP><UserAgent>VLC/3.0.18 LibVLC/3.0.18</UserAgent><Connected>2450</Connected><ID>1001</ID></listener>
                    <listener><IP>88.241.15.22</IP><UserAgent>Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/122.0.0.0</UserAgent><Connected>1340</Connected><ID>1002</ID></listener>
                    <listener><IP>178.233.19.84</IP><UserAgent>WinampMPEG/5.66</UserAgent><Connected>890</Connected><ID>1003</ID></listener>
                    <listener><IP>212.156.40.11</IP><UserAgent>Foobar2000/1.6.11</UserAgent><Connected>420</Connected><ID>1004</ID></listener>
                    <listener><IP>95.70.182.33</IP><UserAgent>AIMP/5.11</UserAgent><Connected>150</Connected><ID>1005</ID></listener>
                  </source>
                </icestats>
                """;
                Write(resp, 200, "application/xml", xml);
                return;
            }

            if (path == "/admin/stats.xml" || path == "/admin/stats")
            {
                var xml = $$"""
                <icestats>
                  <source mount="/live">
                    <listeners>{{140 + Random.Shared.Next(1, 10)}}</listeners><listener_peak>250</listener_peak><max_listeners>500</max_listeners>
                    <bitrate>320</bitrate><server_type>audio/mpeg</server_type><audio_info>channels=2;samplerate=44100;bitrate=320</audio_info>
                    <title>Demo Track - Time</title><server_name>RTSAS Demo FM - Live Main</server_name>
                  </source>
                  <source mount="/mobile.aac">
                    <listeners>{{80 + Random.Shared.Next(1, 10)}}</listeners><listener_peak>120</listener_peak><max_listeners>300</max_listeners>
                    <bitrate>64</bitrate><server_type>audio/aacp</server_type><audio_info>channels=2;samplerate=44100;bitrate=64</audio_info>
                    <title>Demo Track - Time</title><server_name>RTSAS Demo FM - Mobile</server_name>
                  </source>
                  <source mount="/studio.flac">
                    <listeners>{{12 + Random.Shared.Next(0, 3)}}</listeners><listener_peak>30</listener_peak><max_listeners>50</max_listeners>
                    <bitrate>1411</bitrate><server_type>audio/flac</server_type><audio_info>channels=2;samplerate=96000;bitrate=1411</audio_info>
                    <title>Demo Track - Sultans of Swing</title><server_name>RTSAS Demo FM - Studio Master</server_name>
                  </source>
                </icestats>
                """;
                Write(resp, 200, "application/xml", xml);
                return;
            }

            if (path == "/stats" && query.Contains("json=1", StringComparison.Ordinal))
            {
                var json = $$"""
                {
                  "currentlisteners": {{64 + Random.Shared.Next(-2, 3)}},
                  "peaklisteners": 110,
                  "maxlisteners": 250,
                  "uniquelisteners": 60,
                  "bitrate": 192,
                  "samprate": 44100,
                  "streamstatus": 1,
                  "songtitle": "Demo Track - Every Breath You Take",
                  "servertitle": "RTSAS Demo SHOUTcast Stream",
                  "content": "audio/mpeg"
                }
                """;
                Write(resp, 200, "application/json", json);
                return;
            }

            if (path == "/7.html")
            {
                var html = $"<html><body>{55 + Random.Shared.Next(-2, 3)},1,95,200,52,128,Demo Track - Heroes</body></html>";
                Write(resp, 200, "text/html", html);
                return;
            }

            if (path is "/live" or "/mobile.aac" or "/studio.flac")
            {
                var (bitrate, name, genre, contentType) = path switch
                {
                    "/mobile.aac" => ("64", "RTSAS Demo FM - Mobile", "Pop", "audio/aacp"),
                    "/studio.flac" => ("1411", "RTSAS Demo FM - Studio Master", "Audiophile FLAC", "audio/flac"),
                    _ => ("320", "RTSAS Demo FM - Live Main", "Rock", "audio/mpeg")
                };
                resp.Headers.Add("icy-br", bitrate);
                resp.Headers.Add("icy-name", name);
                resp.Headers.Add("icy-genre", genre);
                resp.ContentType = contentType;
                resp.StatusCode = 200;
                var dummy = new byte[512];
                resp.ContentLength64 = dummy.Length;
                resp.OutputStream.Write(dummy, 0, dummy.Length);
                resp.OutputStream.Close();
                return;
            }

            resp.StatusCode = 404;
            var notFound = Encoding.UTF8.GetBytes("Demo endpoint not found");
            resp.ContentType = "text/plain";
            resp.ContentLength64 = notFound.Length;
            resp.OutputStream.Write(notFound, 0, notFound.Length);
            resp.OutputStream.Close();
        }
        catch (Exception ex)
        {
            // A probe can disconnect at any time; ignore socket failures in the demo.
            Errors.Enqueue(ex.Message);
        }
    }

    private static void Write(HttpListenerResponse response, int status, string contentType, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = status;
        response.ContentType = contentType + "; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
        response.OutputStream.Close();
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); _listener?.Close(); } catch { }
        try { _serverTask?.Wait(1000); } catch { }
        _listener = null;
        _serverTask = null;
        try { _cts?.Dispose(); } catch { }
        _cts = null;
    }

    public void Dispose() => Stop();
}
