pub const DEFAULT_META_INTERVAL: usize = 8192;

/// Encodes a song title into standard ICY metadata frame bytes: `StreamTitle='...';`
/// The frame length byte is `(length / 16)`, padded with null bytes.
pub fn create_metadata_frame(stream_title: &str, stream_url: Option<&str>) -> Vec<u8> {
    let clean_title = if stream_title.is_empty() {
        "Live Broadcast Feed".to_string()
    } else {
        stream_title.replace('\'', "")
    };

    let mut meta_string = format!("StreamTitle='{}';", clean_title);
    if let Some(url) = stream_url {
        if !url.is_empty() {
            meta_string.push_str(&format!("StreamUrl='{}';", url));
        }
    }

    let meta_bytes = meta_string.as_bytes();
    let length = meta_bytes.len();
    let padding = (16 - (length % 16)) % 16;
    let total_body_length = length + padding;
    let num_blocks = (total_body_length / 16).min(255);

    let mut frame = vec![0u8; 1 + num_blocks * 16];
    frame[0] = num_blocks as u8;
    let copy_len = length.min(num_blocks * 16);
    frame[1..1 + copy_len].copy_from_slice(&meta_bytes[..copy_len]);
    frame
}

pub fn create_empty_metadata_frame() -> Vec<u8> {
    vec![0u8]
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_metadata_frame_alignment() {
        let frame = create_metadata_frame("RadioTEDU - Live", None);
        assert_eq!((frame.len() - 1) % 16, 0);
        assert_eq!(frame[0] as usize * 16, frame.len() - 1);
        assert!(std::str::from_utf8(&frame[1..])
            .unwrap()
            .starts_with("StreamTitle='RadioTEDU - Live';"));
    }

    #[test]
    fn test_empty_metadata_frame() {
        assert_eq!(create_empty_metadata_frame(), vec![0u8]);
    }
}
