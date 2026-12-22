using System.Text;
using RtsasRattle.Models;

namespace RtsasRattle.Services;

public sealed record ListenerDecision(string Decision, string ResolvedIp, string Location, string Reason);
public sealed record ContentProfile(string ContentType, string Format, bool IsOgg);
public sealed record ChannelValidation(string Name, string Host, string Mount);

/// <summary>
/// The host-facing facade over the Rattle core. Every deterministic policy is
/// evaluated by the compiled Rattle program first. If the core is missing,
/// trapped or times out, the same policy is evaluated by a managed reference
/// implementation so monitoring and listener admission never stop working.
/// </summary>
public sealed class RattleDecisions : IDisposable
{
    private readonly byte[]? _wasm;
    private readonly Action<string>? _onIssue;
    private readonly object _gate = new();
    private readonly List<RattleCore> _retired = new();
    private RattleCore? _core;
    private bool _coreInUse;
    private string _coreError = string.Empty;
    private int _fallbackCount;

    public bool CoreInUse { get { lock (_gate) return _coreInUse; } }
    public string CoreVersion { get; private set; } = "managed-reference";
    public string CoreError { get { lock (_gate) return _coreError; } }
    public int FallbackCount => Volatile.Read(ref _fallbackCount);
    public event Action? StatusChanged;

    public RattleDecisions(byte[]? wasm, Action<string>? onIssue = null)
    {
        _wasm = wasm;
        _onIssue = onIssue;
        if (wasm != null)
            TryRestartCore();
        else
            MarkUnavailable("Rattle core resource was not embedded");
    }

    public bool TryRestartCore()
    {
        RattleCore? fresh = null;
        string version = "managed-reference";
        string error = string.Empty;
        if (_wasm == null)
        {
            error = "Rattle core resource was not embedded";
        }
        else
        {
            try
            {
                fresh = new RattleCore(_wasm);
                var health = fresh.Invoke("health");
                if (!health.StartsWith("ok\t", StringComparison.Ordinal))
                    throw new RattleTransportException("Rattle core health check failed: " + health);
                version = health[3..];
            }
            catch (Exception ex)
            {
                error = ex.Message;
                try { fresh?.Dispose(); } catch { }
                fresh = null;
            }
        }

        RattleCore? old;
        lock (_gate)
        {
            old = _core;
            _core = fresh;
            _coreInUse = fresh != null;
            _coreError = error;
            if (fresh != null)
            {
                CoreVersion = version;
                _fallbackCount = 0;
            }
        }
        if (old != null)
        {
            lock (_gate) _retired.Add(old);
        }
        if (error.Length > 0)
            _onIssue?.Invoke("Rattle core unavailable; using managed reference policy. " + error);
        StatusChanged?.Invoke();
        return fresh != null;
    }

    private void MarkUnavailable(string message)
    {
        lock (_gate)
        {
            _coreInUse = false;
            _coreError = message;
        }
        _onIssue?.Invoke(message);
    }

    private void MarkCoreFailed(RattleCore core, RattleTransportException error)
    {
        var changed = false;
        lock (_gate)
        {
            if (ReferenceEquals(_core, core))
            {
                _core = null;
                _coreInUse = false;
                _coreError = error.Message;
                _retired.Add(core);
                changed = true;
            }
        }
        if (changed)
        {
            _onIssue?.Invoke("Rattle core faulted; switched to managed reference policy. " + error.Message);
            StatusChanged?.Invoke();
        }
    }

    private string Execute(string request, Func<string> fallback)
    {
        RattleCore? core;
        lock (_gate)
            core = _core;

        if (core != null)
        {
            try
            {
                var response = core.Invoke(request);
                if (response.StartsWith("ok\t", StringComparison.Ordinal))
                    return response[3..];
                if (response.StartsWith("error\t", StringComparison.Ordinal))
                    throw new RattleRuleException(response[6..]);
                throw new RattleTransportException("Unexpected Rattle core response");
            }
            catch (RattleTransportException ex)
            {
                MarkCoreFailed(core, ex);
            }
        }

        Interlocked.Increment(ref _fallbackCount);
        return fallback();
    }

    private static string Hex(string value) =>
        Convert.ToHexString(Encoding.UTF8.GetBytes(value)).ToLowerInvariant();

    private static string Text(string hex) =>
        Encoding.UTF8.GetString(Convert.FromHexString(hex));

    private string ExecuteHex(string request, Func<string> fallback) =>
        Execute(request, () => Hex(fallback()));

    public string NormalizeMount(string raw)
    {
        var payload = ExecuteHex("normalize-mount\t" + Hex(raw), () => RattleReference.NormalizeMount(raw));
        return Text(payload);
    }

    public bool MountAlias(string requestMount, string configuredMount)
    {
        var payload = Execute(
            "mount-alias\t" + Hex(requestMount) + "\t" + Hex(configuredMount),
            () => RattleReference.MountAlias(requestMount, configuredMount) ? "1" : "0");
        return payload == "1";
    }

    public ContentProfile ContentProfile(string mount, string contentType)
    {
        var payload = Execute(
            "content-profile\t" + Hex(mount) + "\t" + Hex(contentType),
            () =>
            {
                var profile = RattleReference.ContentProfile(mount, contentType);
                return Hex(profile.ContentType) + "\t" + profile.Format + "\t" + (profile.IsOgg ? "1" : "0");
            });
        var parts = payload.Split('\t');
        if (parts.Length != 3)
            throw new RattleTransportException("Malformed content-profile response");
        return new ContentProfile(Text(parts[0]), parts[1], parts[2] == "1");
    }

    public string FormatFromMime(string mime, string audioInfo = "")
    {
        return Execute(
            "format-from-mime\t" + Hex(mime) + "\t" + Hex(audioInfo),
            () => RattleReference.FormatFromMime(mime, audioInfo));
    }

    public (int bitrate, int samplerate, int channels) ParseAudioInfo(string audioInfo)
    {
        var payload = Execute("audio-info\t" + Hex(audioInfo), () =>
        {
            var value = RattleReference.ParseAudioInfo(audioInfo);
            return $"{value.bitrate}\t{value.samplerate}\t{value.channels}";
        });
        var parts = payload.Split('\t');
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], out var bitrate) ||
            !int.TryParse(parts[1], out var samplerate) ||
            !int.TryParse(parts[2], out var channels))
            throw new RattleTransportException("Malformed audio-info response");
        return (bitrate, samplerate, channels);
    }

    public int ParseBitrate(string raw)
    {
        var payload = Execute("bitrate-parse\t" + Hex(raw), () => RattleReference.ParseBitrate(raw).ToString());
        return int.TryParse(payload, out var value) ? value : 0;
    }

    public byte[] CreateIcyFrame(string title, string url = "")
    {
        var payload = Execute("icy-frame\t" + Hex(title) + "\t" + Hex(url),
            () => Convert.ToHexString(RattleReference.CreateIcyFrame(title, url)).ToLowerInvariant());
        return Convert.FromHexString(payload);
    }

    public ListenerDecision DecideListener(
        string socketIp,
        IEnumerable<string> trustedProxies,
        string forwardedFor,
        string realIp,
        string userAgent,
        bool isHead,
        int currentListeners,
        int maxListeners)
    {
        var trusted = string.Join(",", trustedProxies);
        var payload = Execute(
            "listener-admission\t" + Hex(socketIp) + "\t" + Hex(trusted) + "\t" + Hex(forwardedFor) +
            "\t" + Hex(realIp) + "\t" + Hex(userAgent) + "\t" + (isHead ? "1" : "0") +
            "\t" + currentListeners + "\t" + maxListeners,
            () =>
            {
                var value = RattleReference.DecideListener(socketIp, trusted, forwardedFor, realIp, userAgent, isHead, currentListeners, maxListeners);
                return value.Decision + "\t" + Hex(value.ResolvedIp) + "\t" + Hex(value.Location) + "\t" + Hex(value.Reason);
            });
        var parts = payload.Split('\t');
        if (parts.Length != 4)
            throw new RattleTransportException("Malformed listener-admission response");
        return new ListenerDecision(parts[0], Text(parts[1]), Text(parts[2]), Text(parts[3]));
    }

    public string IpLocation(string ip)
    {
        var payload = ExecuteHex("ip-location\t" + Hex(ip), () => RattleReference.IpLocation(ip));
        return Text(payload);
    }

    public bool IsAllowed(string permission, int permissionMask)
    {
        var payload = Execute(
            "rbac\t" + Hex(permission) + "\t" + permissionMask,
            () => RattleReference.IsAllowed(permission, permissionMask) ? "1" : "0");
        return payload == "1";
    }

    public int RoleMask(string role)
    {
        var payload = Execute("role-mask\t" + Hex(role), () => RattleReference.RoleMask(role).ToString());
        return int.TryParse(payload, out var mask) ? mask : 0;
    }

    public ChannelValidation ValidateChannel(string name, string host, int port, string mount, ServerType serverType)
    {
        var payload = Execute(
            "channel-validate\t" + Hex(name) + "\t" + Hex(host) + "\t" + port + "\t" + Hex(mount) + "\t" + (int)serverType,
            () =>
            {
                var value = RattleReference.ValidateChannel(name, host, port, mount, serverType);
                return "ok\t" + Hex(value.Name) + "\t" + Hex(value.Host) + "\t" + Hex(value.Mount);
            });
        var parts = payload.Split('\t');
        if (parts.Length != 4 || parts[0] != "ok")
            throw new RattleTransportException("Malformed channel-validate response");
        return new ChannelValidation(Text(parts[1]), Text(parts[2]), Text(parts[3]));
    }

    public string ProbePlan(ServerType serverType)
    {
        return Execute("probe-plan\t" + (int)serverType, () => RattleReference.ProbePlan(serverType));
    }

    public string FormatDuration(long seconds)
    {
        return Execute("format-duration\t" + seconds, () => RattleReference.FormatDuration(seconds));
    }

    public bool IcecastSourceMatch(string listenUrl, string sourceMount, string targetMount, bool singleSource)
    {
        var payload = Execute(
            "icecast-source-match\t" + Hex(listenUrl) + "\t" + Hex(sourceMount) + "\t" + Hex(targetMount) + "\t" + (singleSource ? "1" : "0"),
            () => RattleReference.IcecastSourceMatch(listenUrl, sourceMount, targetMount, singleSource) ? "1" : "0");
        return payload == "1";
    }

    public string CsvField(string value)
    {
        var payload = ExecuteHex("csv-field-hex\t" + Hex(value), () => RattleReference.CsvField(value));
        return Text(payload);
    }

    public string SanitizeHeader(string value, int maxLength)
    {
        var payload = ExecuteHex("sanitize-header-hex\t" + Hex(value) + "\t" + maxLength,
            () => RattleReference.SanitizeHeader(value, maxLength));
        return Text(payload);
    }

    public string TinyIceName(string mount)
    {
        return Execute("tinyice-name\t" + Hex(mount), () => RattleReference.TinyIceName(mount));
    }

    public void Dispose()
    {
        List<RattleCore> cores;
        lock (_gate)
        {
            cores = new List<RattleCore>();
            if (_core != null) cores.Add(_core);
            cores.AddRange(_retired);
            _core = null;
            _retired.Clear();
            _coreInUse = false;
        }
        foreach (var core in cores)
        {
            try { core.Dispose(); } catch { }
        }
    }
}
