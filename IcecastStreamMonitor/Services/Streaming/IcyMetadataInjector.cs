namespace IcecastStreamMonitor.Services.Streaming;

/// <summary>
/// Handles ICY metadata frame generation and interval chunking for MP3/AAC/OGG streaming clients.
/// </summary>
public static class IcyMetadataInjector
{
    public const int DefaultMetaInterval = 8192; // 8 KB chunks

    /// <summary>
    /// Encodes a song title into standard ICY metadata frame bytes: StreamTitle='...';
    /// The frame length byte is (length / 16), padded with null bytes.
    /// Delegates to the gated Rust port (`streaming-rs`).
    /// </summary>
    public static byte[] CreateMetadataFrame(string streamTitle, string? streamUrl = null) =>
        IcecastStreamMonitor.Services.Streaming.Rust.IcyMetadataInjector.CreateMetadataFrame(streamTitle, streamUrl);

    /// <summary>
    /// Creates an empty 1-byte metadata frame (0x00) indicating no title change.
    /// Delegates to the gated Rust port (`streaming-rs`).
    /// </summary>
    public static byte[] CreateEmptyMetadataFrame() =>
        IcecastStreamMonitor.Services.Streaming.Rust.IcyMetadataInjector.CreateEmptyMetadataFrame();
}
