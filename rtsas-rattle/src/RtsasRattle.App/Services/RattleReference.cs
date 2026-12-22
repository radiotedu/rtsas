using System.Text;
using RtsasRattle.Models;

namespace RtsasRattle.Services;

/// <summary>
/// Managed reference implementation of the pure Rattle policies. It is used
/// only when the Rattle WASM core is unavailable or faults, and it is kept in
/// parity with the Rattle source by the test suite.
/// </summary>
public static class RattleReference
{
    private const int MaxMountLen = 255;
    private const int MaxHeaderLen = 200;
    private const int MaxTitleBytes = 4080;

    private static char AsciiLowerChar(char c) => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
    private static char AsciiUpperChar(char c) => c is >= 'a' and <= 'z' ? (char)(c - 32) : c;
    private static bool IsAsciiControl(char c) => c < 0x20 || c == 0x7F;
    private static bool IsAsciiWhitespace(char c) => c is ' ' or '\t' or '\r' or '\n' or '\f' or '\v';

    private static string AsciiLower(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
            builder.Append(AsciiLowerChar(c));
        return builder.ToString();
    }

    private static string AsciiUpper(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
            builder.Append(AsciiUpperChar(c));
        return builder.ToString();
    }

    private static string TitleCase(string value)
    {
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
            builder.Append(i == 0 ? AsciiUpperChar(value[i]) : AsciiLowerChar(value[i]));
        return builder.ToString();
    }

    private static string StripSingleQuotes(string value) => value.Replace("'", string.Empty);

    public static string NormalizeMount(string raw)
    {
        var basePath = raw.Trim().Split('?')[0];
        basePath = basePath.Split('#')[0];
        if (basePath.Length == 0)
            return "/live";
        if (basePath.Length > MaxMountLen)
            throw new RattleRuleException("mount path is too long");

        var builder = new StringBuilder();
        var lastSlash = false;
        foreach (var c in basePath)
        {
            if (c == '?' || c == '#')
                break;
            if (IsAsciiControl(c) || IsAsciiWhitespace(c))
                throw new RattleRuleException("mount path contains whitespace or control characters");
            if (c == '/')
            {
                if (!lastSlash)
                    builder.Append('/');
                lastSlash = true;
            }
            else
            {
                builder.Append(c);
                lastSlash = false;
            }
        }

        var output = builder.ToString();
        if (!output.StartsWith('/'))
            output = "/" + output;
        if (output.Length > 1 && output.EndsWith('/'))
            output = output.TrimEnd('/');
        if (output.Length == 0)
            output = "/";
        return output;
    }

    public static string StripAudioExtension(string path)
    {
        var lower = AsciiLower(path);
        foreach (var ext in new[] { ".mp3", ".ogg", ".opus", ".aac", ".flac", ".wav" })
        {
            if (lower.EndsWith(ext, StringComparison.Ordinal))
                return path[..^ext.Length];
        }
        return path;
    }

    public static bool MountAlias(string requestMount, string configuredMount)
    {
        var request = NormalizeMount(requestMount);
        var mount = NormalizeMount(configuredMount);
        if (request.Equals(mount, StringComparison.OrdinalIgnoreCase))
            return true;
        if (StripAudioExtension(request).Equals(mount, StringComparison.OrdinalIgnoreCase))
            return true;
        if (StripAudioExtension(mount).Equals(request, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    public static string DetectContentType(string mount)
    {
        var lower = AsciiLower(mount);
        if (lower.EndsWith(".ogg", StringComparison.Ordinal)) return "audio/ogg";
        if (lower.EndsWith(".opus", StringComparison.Ordinal)) return "audio/ogg";
        if (lower.EndsWith(".flac", StringComparison.Ordinal)) return "audio/flac";
        if (lower.EndsWith(".aac", StringComparison.Ordinal)) return "audio/aac";
        return "audio/mpeg";
    }

    private static string BaseMime(string value)
    {
        var first = value.Trim().Split(';')[0];
        return AsciiLower(first.Trim());
    }

    public static string FormatFromMime(string mime, string audioInfo = "")
    {
        var info = AsciiLower(audioInfo);
        if (!string.IsNullOrWhiteSpace(audioInfo))
        {
            if (info.Contains("opus", StringComparison.Ordinal)) return "Opus";
            if (info.Contains("vorbis", StringComparison.Ordinal)) return "OGG Vorbis";
            if (info.Contains("flac", StringComparison.Ordinal)) return "FLAC";
            if (info.Contains("aacp", StringComparison.Ordinal) || info.Contains("aac+", StringComparison.Ordinal)) return "AAC+";
            if (info.Contains("aac", StringComparison.Ordinal)) return "AAC";
            if (info.Contains("mp3", StringComparison.Ordinal) || info.Contains("mpeg", StringComparison.Ordinal)) return "MP3";
        }

        var mimeBase = BaseMime(mime);
        if (mimeBase.Length == 0)
            return "Unknown";
        switch (mimeBase)
        {
            case "audio/mpeg":
            case "audio/mp3":
            case "audio/x-mpeg":
            case "audio/x-mp3":
                return "MP3";
            case "audio/aac":
            case "audio/x-aac":
            case "audio/mp4":
            case "audio/m4a":
                return "AAC";
            case "audio/aacp":
            case "audio/x-aacp":
            case "audio/aac+":
                return "AAC+";
            case "audio/ogg":
            case "application/ogg":
            case "application/x-ogg":
                return "OGG Vorbis";
            case "audio/opus":
                return "Opus";
            case "audio/flac":
            case "audio/x-flac":
                return "FLAC";
            case "audio/wav":
            case "audio/x-wav":
                return "WAV";
            case "audio/x-ms-wma":
                return "WMA";
        }
        if (mimeBase.StartsWith("audio/", StringComparison.Ordinal))
            return AsciiUpper(mimeBase[6..]);
        return mimeBase;
    }

    public static (int bitrate, int samplerate, int channels) ParseAudioInfo(string audioInfo)
    {
        var bitrate = 0;
        var samplerate = 0;
        var channels = 0;
        foreach (var part in audioInfo.Split(';'))
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0)
                continue;
            var pieces = trimmed.Split('=');
            if (pieces.Length != 2)
                continue;
            var key = AsciiLower(pieces[0].Trim());
            if (!int.TryParse(pieces[1].Trim(), out var value))
                continue;
            switch (key)
            {
                case "bitrate": bitrate = value; break;
                case "samplerate": samplerate = value; break;
                case "channels": channels = value; break;
            }
        }
        return (bitrate, samplerate, channels);
    }

    public static int ParseBitrate(string raw)
    {
        var found = false;
        long number = 0;
        foreach (var c in raw)
        {
            if (c >= '0' && c <= '9')
            {
                found = true;
                number = number * 10 + (c - '0');
            }
            else if (found)
            {
                break;
            }
        }
        if (!found)
            return 0;
        if (number > 1000)
            number /= 1000;
        return (int)Math.Min(number, int.MaxValue);
    }

    public static byte[] CreateIcyFrame(string title, string url = "")
    {
        var cleanTitle = StripSingleQuotes(title);
        var meta = $"StreamTitle='{cleanTitle}';";
        if (url.Length > 0)
            meta += $"StreamUrl='{StripSingleQuotes(url)}';";
        var bytes = Encoding.UTF8.GetBytes(meta);
        if (bytes.Length > MaxTitleBytes)
        {
            var truncated = cleanTitle;
            while (Encoding.UTF8.GetByteCount(truncated) > MaxTitleBytes / 2 && truncated.Length > 0)
                truncated = truncated[..^1];
            return CreateIcyFrame(truncated, string.Empty);
        }
        var padding = 16 - (bytes.Length % 16);
        if (padding == 16) padding = 0;
        var total = bytes.Length + padding;
        var blocks = total / 16;
        if (blocks > 255) blocks = 255;
        var frame = new byte[1 + blocks * 16];
        frame[0] = (byte)blocks;
        var copyLen = Math.Min(bytes.Length, blocks * 16);
        Array.Copy(bytes, 0, frame, 1, copyLen);
        return frame;
    }

    public static string SanitizeHeader(string value, int maxLength)
    {
        var builder = new StringBuilder();
        foreach (var c in value)
        {
            if (builder.Length >= maxLength)
                break;
            if (c == '\r' || c == '\n' || c == '\t' || IsAsciiControl(c))
                builder.Append(' ');
            else
                builder.Append(c);
        }
        return builder.ToString().Trim();
    }

    private static bool IsLocalIp(string ip)
    {
        var lower = AsciiLower(ip.Trim());
        if (lower is "127.0.0.1" or "::1" or "localhost")
            return true;
        if (lower.StartsWith("127.", StringComparison.Ordinal) ||
            lower.StartsWith("10.", StringComparison.Ordinal) ||
            lower.StartsWith("192.168.", StringComparison.Ordinal))
            return true;
        for (var octet = 16; octet <= 31; octet++)
        {
            if (lower.StartsWith($"172.{octet}.", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static string IpLocation(string ip) => IsLocalIp(ip) ? "Local / LAN" : "Remote Client";

    private static bool IsTrustedProxy(string ip, string trustedCsv)
    {
        foreach (var entry in trustedCsv.Split(','))
        {
            var trimmed = entry.Trim();
            if (trimmed.Length > 0 && trimmed.Equals(ip.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string ResolveClientIp(string socketIp, string trustedCsv, string forwardedFor, string realIp)
    {
        var socket = socketIp.Trim();
        if (IsTrustedProxy(socket, trustedCsv))
        {
            var first = forwardedFor.Split(',')[0].Trim();
            if (first.Length > 0)
                return first;
            var real = realIp.Trim();
            if (real.Length > 0)
                return real;
        }
        return socket;
    }

    private static bool IsMonitoringProbe(string userAgent)
    {
        var lower = AsciiLower(userAgent);
        if (lower.Length == 0)
            return false;
        return lower.Contains("verifier", StringComparison.Ordinal) ||
               lower.Contains("healthcheck", StringComparison.Ordinal) ||
               lower.Contains("uptime", StringComparison.Ordinal) ||
               lower.Contains("probe", StringComparison.Ordinal) ||
               lower.Contains("ping", StringComparison.Ordinal) ||
               lower.Contains("go-http-client", StringComparison.Ordinal) ||
               lower.Contains("curl", StringComparison.Ordinal) ||
               lower.Contains("wget", StringComparison.Ordinal);
    }

    public static ListenerDecision DecideListener(
        string socketIp,
        string trustedCsv,
        string forwardedFor,
        string realIp,
        string userAgent,
        bool isHead,
        int currentListeners,
        int maxListeners)
    {
        if (currentListeners < 0 || maxListeners < 0)
            throw new RattleRuleException("listener counts must be nonnegative");
        var resolved = ResolveClientIp(socketIp, trustedCsv, forwardedFor, realIp);
        var probe = isHead || IsMonitoringProbe(userAgent);
        var location = IpLocation(resolved);
        var decision = probe ? "probe" : (maxListeners > 0 && currentListeners >= maxListeners ? "reject" : "register");
        var reason = decision == "reject" ? "Listener limit reached for this mount" : string.Empty;
        return new ListenerDecision(decision, resolved, location, reason);
    }

    public static bool IsAllowed(string permission, int permissionMask)
    {
        var bit = AsciiLower(permission) switch
        {
            "view-status" => 1,
            "view-logs" => 2,
            "view-listener-ips" => 4,
            "refresh-streams" => 8,
            "manage-channels" => 16,
            "view-audit-logs" => 32,
            _ => throw new RattleRuleException($"unknown permission: {permission}")
        };
        return (permissionMask & bit) != 0;
    }

    public static int RoleMask(string role)
    {
        return AsciiLower(role) switch
        {
            "superadmin" => 63,
            "operator" => 15,
            "standard viewer" => 11,
            "custom role" or "custom" => 0,
            _ => throw new RattleRuleException($"unknown role: {role}")
        };
    }

    public static ChannelValidation ValidateChannel(string name, string host, int port, string mount, ServerType serverType)
    {
        if (port < 1 || port > 65535)
            throw new RattleRuleException("port must be between 1 and 65535");
        if ((int)serverType < 0 || (int)serverType > 4)
            throw new RattleRuleException("server type must be 0..4");
        var cleanMount = NormalizeMount(mount);
        var cleanHost = host.Trim();
        if (cleanHost.Length == 0)
            throw new RattleRuleException("host cannot be empty");
        if (cleanHost.Length > 253)
            throw new RattleRuleException("host is too long");
        foreach (var c in cleanHost)
        {
            if (IsAsciiWhitespace(c) || IsAsciiControl(c) || c == '/')
                throw new RattleRuleException("host contains invalid characters");
        }
        var cleanName = name.Trim();
        if (cleanName.Length == 0)
            cleanName = cleanMount;
        if (cleanName.Length > 120)
            throw new RattleRuleException("channel name is too long");
        foreach (var c in cleanName)
        {
            if (IsAsciiControl(c) || c == '\t' || c == '\r' || c == '\n')
                throw new RattleRuleException("channel name contains control characters");
        }
        return new ChannelValidation(cleanName, cleanHost, cleanMount);
    }

    public static string ProbePlan(ServerType serverType)
    {
        return serverType switch
        {
            ServerType.Auto => "icecast-json,icecast-admin-xml,shoutcast-v2,shoutcast-v1,direct",
            ServerType.Icecast => "icecast-json,icecast-admin-xml,direct",
            ServerType.ShoutcastV1 => "shoutcast-v1,direct",
            ServerType.ShoutcastV2 => "shoutcast-v2,direct",
            ServerType.DirectStream => "direct",
            _ => throw new RattleRuleException("server type must be 0..4")
        };
    }

    public static string FormatDuration(long seconds)
    {
        if (seconds < 0)
            throw new RattleRuleException("seconds must be nonnegative");
        var hours = seconds / 3600;
        var minutes = (seconds % 3600) / 60;
        var secs = seconds % 60;
        return hours > 0 ? $"{hours:D2}:{minutes:D2}:{secs:D2}" : $"{minutes:D2}:{secs:D2}";
    }

    public static bool IcecastSourceMatch(string listenUrl, string sourceMount, string targetMount, bool singleSource)
    {
        var targetRaw = targetMount.Trim();
        var target = targetRaw.Length == 0 ? "/" : NormalizeMount(targetRaw);
        var matched = false;
        if (!string.IsNullOrWhiteSpace(sourceMount))
        {
            var source = NormalizeMount(sourceMount);
            if (source.Equals(target, StringComparison.OrdinalIgnoreCase))
                matched = true;
        }
        if (!matched && target != "/")
        {
            var url = AsciiLower(listenUrl.Trim());
            var targetLower = AsciiLower(target);
            if (url.EndsWith(targetLower, StringComparison.Ordinal) ||
                url.EndsWith("/" + targetLower.TrimStart('/'), StringComparison.Ordinal))
                matched = true;
        }
        if (!matched && singleSource && (targetRaw.Length == 0 || target == "/"))
            matched = true;
        return matched;
    }

    public static string CsvField(string value)
    {
        var trimmed = value.TrimStart();
        var dangerous = false;
        if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@')
            dangerous = true;
        if (value.Length > 0 && value[0] is '\t' or '\r' or '\n')
            dangerous = true;
        var builder = new StringBuilder();
        if (dangerous)
            builder.Append('\'');
        builder.Append('"');
        builder.Append(value.Replace("\"", "\"\""));
        builder.Append('"');
        return builder.ToString();
    }

    public static string TinyIceName(string mount)
    {
        var cleanMount = NormalizeMount(mount);
        var trimmed = cleanMount.TrimStart('/');
        var clean = StripAudioExtension(trimmed);
        var tokens = clean.Split(new[] { '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return "Main Stream";
        var parts = new List<string>();
        foreach (var token in tokens)
        {
            var upper = AsciiUpper(token);
            if (upper is "FLAC" or "AAC" or "MP3" or "OGG" or "OPUS" or "WAV" or "AI" or "EN" or "FR")
                parts.Add($"({upper})");
            else if (upper is "HIGH" or "LOW" or "NORMAL" or "320K" or "128K" or "64K" or "32K")
                parts.Add($"({TitleCase(token)})");
            else
                parts.Add(TitleCase(token));
        }
        return string.Join(" ", parts);
    }

    public static ContentProfile ContentProfile(string mount, string contentType)
    {
        var cleanMount = NormalizeMount(mount);
        var cleanContent = SanitizeHeader(contentType, MaxHeaderLen);
        if (cleanContent.Length == 0)
            cleanContent = DetectContentType(cleanMount);
        var lowerMount = AsciiLower(cleanMount);
        var lowerType = AsciiLower(cleanContent);
        var isOgg = lowerType.Contains("ogg", StringComparison.Ordinal) ||
                    lowerType.Contains("opus", StringComparison.Ordinal) ||
                    lowerType.Contains("vorbis", StringComparison.Ordinal) ||
                    lowerMount.EndsWith(".ogg", StringComparison.Ordinal) ||
                    lowerMount.EndsWith(".opus", StringComparison.Ordinal);
        return new ContentProfile(cleanContent, FormatFromMime(cleanContent), isOgg);
    }
}
