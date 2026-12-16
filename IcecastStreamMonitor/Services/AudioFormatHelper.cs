namespace IcecastStreamMonitor.Services;

public static class AudioFormatHelper
{
    /// <summary>
    /// Delegates to the gated Rust port (`audioformathelper-rs`).
    /// </summary>
    public static string NormalizeAudioFormat(string? mimeType, string? audioInfo = null) =>
        IcecastStreamMonitor.Services.Rust.AudioFormatHelper.NormalizeAudioFormat(mimeType, audioInfo);

    /// <summary>
    /// Delegates to the gated Rust port (`audioformathelper-rs`).
    /// </summary>
    public static (int bitrate, int samplerate, int channels) ParseAudioInfo(string? audioInfo) =>
        IcecastStreamMonitor.Services.Rust.AudioFormatHelper.ParseAudioInfo(audioInfo);

    /// <summary>
    /// Delegates to the gated Rust port (`audioformathelper-rs`).
    /// </summary>
    public static int ParseBitrateString(string? raw) =>
        IcecastStreamMonitor.Services.Rust.AudioFormatHelper.ParseBitrateString(raw);
}
