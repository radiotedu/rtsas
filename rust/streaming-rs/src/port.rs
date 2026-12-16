//! The Rust port of `IcecastStreamMonitor/Services/Streaming/`.

#![forbid(unsafe_code)]

/// Port of `CreateMetadataFrame` (`IcecastStreamMonitor/Services/Streaming/IcyMetadataInjector.cs:16`).
///
/// `stream_url` defaults to `null` in the source.
pub fn create_metadata_frame(
    stream_title: Option<String>,
    stream_url: Option<String>,
) -> Result<Vec<i64>, String> {
    let clean_title = stream_title
        .as_deref()
        .unwrap_or("Live Broadcast Feed")
        .replace('\'', "");
    let mut meta_string = format!("StreamTitle='{clean_title}';");
    if let Some(url) = stream_url
        && !url.is_empty()
    {
        meta_string.push_str(&format!("StreamUrl='{url}';"));
    }

    let meta_bytes = meta_string.as_bytes();
    let length = meta_bytes.len();

    let rem = length % 16;
    let padding = if rem == 0 { 0 } else { 16 - rem };
    let total_body_length = length + padding;
    let num_blocks = (total_body_length / 16).min(255);

    let body_len = num_blocks * 16;
    let copy_len = length.min(body_len);

    let mut frame = Vec::with_capacity(1 + body_len);
    frame.push(num_blocks as i64);
    frame.extend(meta_bytes[..copy_len].iter().map(|&b| i64::from(b)));
    frame.resize(1 + body_len, 0);

    Ok(frame)
}

/// Port of `CreateEmptyMetadataFrame` (`IcecastStreamMonitor/Services/Streaming/IcyMetadataInjector.cs:54`).
pub fn create_empty_metadata_frame() -> Result<Vec<i64>, String> {
    Ok(vec![0])
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn empty_frame_is_single_zero_byte() {
        assert_eq!(create_empty_metadata_frame().unwrap(), vec![0]);
    }

    #[test]
    fn exact_16_byte_and_padded_boundaries() {
        // "StreamTitle='';" = 15 bytes -> 1 block (16 bytes + 1 header = 17)
        let f15 = create_metadata_frame(Some(String::new()), None).unwrap();
        assert_eq!(f15[0], 1);
        assert_eq!(f15.len(), 17);
        assert_eq!(f15[16], 0);

        // "StreamTitle='A';" = 16 bytes -> 1 block (no extra padding)
        let f16 = create_metadata_frame(Some("A".into()), None).unwrap();
        assert_eq!(f16[0], 1);
        assert_eq!(f16.len(), 17);

        // "StreamTitle='AB';" = 17 bytes -> 2 blocks (32 bytes + 1 header = 33)
        let f17 = create_metadata_frame(Some("AB".into()), None).unwrap();
        assert_eq!(f17[0], 2);
        assert_eq!(f17.len(), 33);
    }

    #[test]
    fn null_title_defaults_to_live_broadcast_feed() {
        let frame = create_metadata_frame(None, None).unwrap();
        assert_eq!(frame[0], 3);
        assert_eq!(frame.len(), 49);
        let bytes: Vec<u8> = frame[1..]
            .iter()
            .map(|&b| b as u8)
            .take_while(|&b| b != 0)
            .collect();
        assert_eq!(
            String::from_utf8(bytes).unwrap(),
            "StreamTitle='Live Broadcast Feed';"
        );
    }

    #[test]
    fn strips_single_quotes_from_title_only_and_includes_non_empty_url() {
        let frame =
            create_metadata_frame(Some("Don't Stop".into()), Some("https://a'b".into())).unwrap();
        let bytes: Vec<u8> = frame[1..]
            .iter()
            .map(|&b| b as u8)
            .take_while(|&b| b != 0)
            .collect();
        assert_eq!(
            String::from_utf8(bytes).unwrap(),
            "StreamTitle='Dont Stop';StreamUrl='https://a'b';"
        );
    }

    #[test]
    fn caps_frame_at_255_blocks() {
        let frame = create_metadata_frame(Some("x".repeat(4100)), None).unwrap();
        assert_eq!(frame[0], 255);
        assert_eq!(frame.len(), 1 + 255 * 16);
    }
}
