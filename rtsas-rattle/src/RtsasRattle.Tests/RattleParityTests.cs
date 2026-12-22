using System.Text;
using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle.Tests;

public sealed class RattleParityTests
{
    private static byte[] LoadWasm()
    {
        using var stream = typeof(AppServices).Assembly.GetManifestResourceStream("RtsasRattle.Core.rtsas-rattle-core.wasm")
            ?? throw new InvalidOperationException("Rattle core resource missing");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static (RattleDecisions Core, RattleDecisions Fallback) Pair()
    {
        return (new RattleDecisions(LoadWasm()), new RattleDecisions(null));
    }

    [Fact]
    public void Compiled_Rattle_Core_Is_Active()
    {
        using var core = new RattleDecisions(LoadWasm());
        Assert.True(core.CoreInUse);
        Assert.Contains("rtsas-rattle-core", core.CoreVersion);
        Assert.Equal("/rock", core.NormalizeMount("/rock/?x=1"));
        Assert.True(core.MountAlias("/rock.mp3", "/rock"));
        Assert.Equal(0, core.FallbackCount);
    }

    [Fact]
    public void Missing_Core_Falls_Back_To_Reference()
    {
        using var fallback = new RattleDecisions(null);
        Assert.False(fallback.CoreInUse);
        Assert.Equal("/live", fallback.NormalizeMount(""));
        Assert.Contains("Rattle core resource was not embedded", fallback.CoreError, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("/rock/?x=1", "/rock")]
    [InlineData("rock", "/rock")]
    [InlineData("//a///b/", "/a/b")]
    [InlineData("", "/live")]
    [InlineData("/cazz-flac", "/cazz-flac")]
    public void NormalizeMount_Matches_Reference(string input, string expected)
    {
        var (core, fallback) = Pair();
        using var _ = core;
        using var __ = fallback;
        var a = core.NormalizeMount(input);
        var b = fallback.NormalizeMount(input);
        Assert.Equal(expected, a);
        Assert.Equal(b, a);
    }

    [Fact]
    public void Invalid_Mount_Rejected_By_Both()
    {
        var (core, fallback) = Pair();
        using var _ = core;
        using var __ = fallback;
        Assert.Throws<RattleRuleException>(() => core.NormalizeMount("/bad mount"));
        Assert.Throws<RattleRuleException>(() => fallback.NormalizeMount("/bad mount"));
    }

    [Theory]
    [InlineData("/rock.mp3", "/rock", true)]
    [InlineData("/rock", "/rock.mp3", true)]
    [InlineData("/rock", "/ROCK", true)]
    [InlineData("/jazz", "/rock", false)]
    [InlineData("/rock?x=1", "/rock", true)]
    public void MountAlias_Matches_Reference(string request, string mount, bool expected)
    {
        var (core, fallback) = Pair();
        using var _ = core;
        using var __ = fallback;
        Assert.Equal(expected, core.MountAlias(request, mount));
        Assert.Equal(expected, fallback.MountAlias(request, mount));
    }

    [Theory]
    [InlineData("/rock", "", "audio/mpeg", "MP3", false)]
    [InlineData("/rock.ogg", "", "audio/ogg", "OGG Vorbis", true)]
    [InlineData("/rock", "audio/ogg; codecs=opus", "audio/ogg; codecs=opus", "OGG Vorbis", true)]
    [InlineData("/rock", "audio/aacp", "audio/aacp", "AAC+", false)]
    [InlineData("/rock", "audio/flac", "audio/flac", "FLAC", false)]
    public void ContentProfile_Matches_Reference(string mount, string header, string expectedType, string expectedFormat, bool expectedOgg)
    {
        var (core, fallback) = Pair();
        using var _ = core;
        using var __ = fallback;
        var a = core.ContentProfile(mount, header);
        var b = fallback.ContentProfile(mount, header);
        Assert.Equal(expectedType, a.ContentType);
        Assert.Equal(expectedFormat, a.Format);
        Assert.Equal(expectedOgg, a.IsOgg);
        Assert.Equal(b, a);
    }

    [Theory]
    [InlineData("audio/mpeg", "", "MP3")]
    [InlineData("audio/aacp", "", "AAC+")]
    [InlineData("audio/ogg", "", "OGG Vorbis")]
    [InlineData("application/ogg", "channels=2;samplerate=48000;bitrate=160;opus=1", "Opus")]
    [InlineData("audio/flac", "", "FLAC")]
    [InlineData("", "", "Unknown")]
    public void FormatFromMime_Matches_Reference(string mime, string info, string expected)
    {
        var (core, fallback) = Pair();
        using var _ = core;
        using var __ = fallback;
        Assert.Equal(expected, core.FormatFromMime(mime, info));
        Assert.Equal(expected, fallback.FormatFromMime(mime, info));
    }

    [Fact]
    public void AudioInfo_And_Bitrate_Match_Reference()
    {
        var (core, fallback) = Pair();
        using var _ = core;
        using var __ = fallback;
        Assert.Equal((320, 44100, 2), core.ParseAudioInfo("channels=2;samplerate=44100;bitrate=320"));
        Assert.Equal((320, 44100, 2), fallback.ParseAudioInfo("channels=2;samplerate=44100;bitrate=320"));
        foreach (var raw in new[] { "128", "320 kbps", "128000", "192, 192", "" })
            Assert.Equal(fallback.ParseBitrate(raw), core.ParseBitrate(raw));
    }

    [Theory]
    [InlineData("Daft Punk - One More Time", "")]
    [InlineData("Artist's Song", "https://stream.radiotedu.com")]
    [InlineData("", "")]
    public void IcyFrame_Matches_Reference(string title, string url)
    {
        var (core, fallback) = Pair();
        using var _ = core;
        using var __ = fallback;
        Assert.Equal(fallback.CreateIcyFrame(title, url), core.CreateIcyFrame(title, url));
    }

    [Fact]
    public void IcyFrame_Is_Valid_16Byte_Blocks()
    {
        using var core = new RattleDecisions(LoadWasm());
        var frame = core.CreateIcyFrame("RadioTEDU - Great Music", "https://stream.radiotedu.com");
        Assert.True(frame.Length > 1);
        Assert.Equal((frame.Length - 1) / 16, frame[0]);
        var body = Encoding.UTF8.GetString(frame, 1, frame.Length - 1);
        Assert.Contains("StreamTitle='RadioTEDU - Great Music';", body);
        Assert.Contains("StreamUrl='https://stream.radiotedu.com';", body);
    }

    [Fact]
    public void ListenerAdmission_TrustedProxy_Probe_Limit_And_Local_Are_Consistent()
    {
        var (core, fallback) = Pair();
        using var _ = core;
        using var __ = fallback;
        var trusted = new[] { "127.0.0.1", "::1" };
        var inputs = new (string socket, string xff, string ua, bool head, int current, int max)[]
        {
            ("127.0.0.1", "203.0.113.7, 10.0.0.1", "VLC/3.0", false, 0, 2000),
            ("198.51.100.2", "203.0.113.7", "VLC/3.0", false, 0, 2000),
            ("127.0.0.1", "", "curl/8.0", false, 0, 2000),
            ("127.0.0.1", "10.0.0.4", "Mozilla", true, 0, 2000),
            ("127.0.0.1", "192.168.1.5", "Mozilla", false, 10, 10)
        };
        var cases = inputs.Select(i => core.DecideListener(i.socket, trusted, i.xff, "", i.ua, i.head, i.current, i.max)).ToArray();
        var reference = inputs.Select(i => fallback.DecideListener(i.socket, trusted, i.xff, "", i.ua, i.head, i.current, i.max)).ToArray();
        Assert.Equal("register", cases[0].Decision);
        Assert.Equal("203.0.113.7", cases[0].ResolvedIp);
        Assert.Equal("Remote Client", cases[0].Location);
        Assert.Equal("198.51.100.2", cases[1].ResolvedIp);
        Assert.Equal("probe", cases[2].Decision);
        Assert.Equal("probe", cases[3].Decision);
        Assert.Equal("reject", cases[4].Decision);
        Assert.Equal("Local / LAN", cases[4].Location);
        for (var i = 0; i < cases.Length; i++)
            Assert.Equal(reference[i], cases[i]);
    }

    [Fact]
    public void Rbac_And_RoleMasks_Are_Consistent()
    {
        var (core, fallback) = Pair();
        using var _ = core;
        using var __ = fallback;
        Assert.Equal(63, core.RoleMask("SuperAdmin"));
        Assert.Equal(15, core.RoleMask("Operator"));
        Assert.Equal(11, core.RoleMask("Standard Viewer"));
        Assert.Equal(0, core.RoleMask("Custom Role"));
        Assert.Equal(fallback.RoleMask("Standard Viewer"), core.RoleMask("Standard Viewer"));
        Assert.True(core.IsAllowed("view-listener-ips", 63));
        Assert.False(core.IsAllowed("manage-channels", 11));
        Assert.False(core.IsAllowed("view-audit-logs", 15));
        Assert.Equal(fallback.IsAllowed("refresh-streams", 11), core.IsAllowed("refresh-streams", 11));
    }

    [Fact]
    public void ChannelValidation_Matches_Reference()
    {
        var (core, fallback) = Pair();
        using var _ = core;
        using var __ = fallback;
        var a = core.ValidateChannel("  Rock Station ", " 127.0.0.1 ", 8000, "rock?x=1", ServerType.Icecast);
        var b = fallback.ValidateChannel("  Rock Station ", " 127.0.0.1 ", 8000, "rock?x=1", ServerType.Icecast);
        Assert.Equal(a, b);
        Assert.Equal("Rock Station", a.Name);
        Assert.Equal("127.0.0.1", a.Host);
        Assert.Equal("/rock", a.Mount);
        var fallbackName = core.ValidateChannel("", "127.0.0.1", 8000, "/live", ServerType.Auto);
        Assert.Equal("/live", fallbackName.Name);
        Assert.Throws<RattleRuleException>(() => core.ValidateChannel("x", "bad host", 8000, "/live", ServerType.Auto));
        Assert.Throws<RattleRuleException>(() => fallback.ValidateChannel("x", "bad host", 8000, "/live", ServerType.Auto));
        Assert.Throws<RattleRuleException>(() => core.ValidateChannel("x", "127.0.0.1", 70000, "/live", ServerType.Auto));
    }

    [Fact]
    public void ProbePlan_Duration_SourceMatch_Csv_Header_And_TinyIceName_Match()
    {
        var (core, fallback) = Pair();
        using var _ = core;
        using var __ = fallback;
        foreach (var type in Enum.GetValues<ServerType>())
            Assert.Equal(fallback.ProbePlan(type), core.ProbePlan(type));
        Assert.Equal("01:02:05", core.FormatDuration(3725));
        Assert.Equal(fallback.FormatDuration(3725), core.FormatDuration(3725));
        Assert.True(core.IcecastSourceMatch("http://127.0.0.1:8000/rock.mp3", "/rock.mp3", "/rock.mp3", false));
        Assert.True(core.IcecastSourceMatch("http://127.0.0.1:8000/rock", "", "/rock", true));
        Assert.False(core.IcecastSourceMatch("http://127.0.0.1:8000/jazz", "", "/rock", true));
        Assert.Equal(fallback.IcecastSourceMatch("http://127.0.0.1:8000/rock", "", "/rock", true),
            core.IcecastSourceMatch("http://127.0.0.1:8000/rock", "", "/rock", true));
        Assert.Equal("'\"=SUM(A1)\"", core.CsvField("=SUM(A1)"));
        Assert.Equal(fallback.CsvField("=SUM(A1)"), core.CsvField("=SUM(A1)"));
        Assert.Equal("abc", core.SanitizeHeader(" a\r\nb\tc ", 20).Replace(" ", ""));
        Assert.Equal(fallback.SanitizeHeader("a\r\nb\tc", 20), core.SanitizeHeader("a\r\nb\tc", 20));
        Assert.Equal("Cazz (FLAC)", core.TinyIceName("/cazz-flac"));
        Assert.Equal(fallback.TinyIceName("/radio-high"), core.TinyIceName("/radio-high"));
        Assert.Equal("Main Stream", core.TinyIceName("/"));
    }
}
