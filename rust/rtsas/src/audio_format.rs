use regex::Regex;
use std::sync::OnceLock;

pub fn normalize_audio_format(mime_type: Option<&str>, audio_info: Option<&str>) -> String {
    if let Some(info) = audio_info {
        if !info.trim().is_empty() {
            let lower = info.to_ascii_lowercase();
            if lower.contains("opus") {
                return "Opus".to_string();
            }
            if lower.contains("vorbis") {
                return "OGG Vorbis".to_string();
            }
            if lower.contains("flac") {
                return "FLAC".to_string();
            }
            if lower.contains("aacp") || lower.contains("aac+") {
                return "AAC+".to_string();
            }
            if lower.contains("aac") {
                return "AAC".to_string();
            }
            if lower.contains("mp3") || lower.contains("mpeg") {
                return "MP3".to_string();
            }
        }
    }

    let Some(raw_mime) = mime_type else {
        return "Unknown".to_string();
    };
    if raw_mime.trim().is_empty() {
        return "Unknown".to_string();
    }

    let mut mime = raw_mime.trim().to_ascii_lowercase();
    if let Some(idx) = mime.find(';') {
        mime = mime[..idx].trim().to_string();
    }

    match mime.as_str() {
        "audio/mpeg" | "audio/mp3" | "audio/x-mpeg" | "audio/x-mp3" => "MP3".to_string(),
        "audio/aac" | "audio/x-aac" | "audio/mp4" | "audio/m4a" => "AAC".to_string(),
        "audio/aacp" | "audio/x-aacp" | "audio/aac+" => "AAC+".to_string(),
        "audio/ogg" | "application/ogg" | "application/x-ogg" => "OGG Vorbis".to_string(),
        "audio/opus" => "Opus".to_string(),
        "audio/flac" | "audio/x-flac" => "FLAC".to_string(),
        "audio/wav" | "audio/x-wav" => "WAV".to_string(),
        "audio/x-ms-wma" => "WMA".to_string(),
        _ => {
            if let Some(rest) = mime.strip_prefix("audio/") {
                rest.to_ascii_uppercase()
            } else {
                mime
            }
        }
    }
}

pub fn parse_audio_info(audio_info: Option<&str>) -> (i32, i32, i32) {
    let mut bitrate = 0;
    let mut samplerate = 0;
    let mut channels = 0;

    let Some(info) = audio_info else {
        return (bitrate, samplerate, channels);
    };
    if info.trim().is_empty() {
        return (bitrate, samplerate, channels);
    }

    for part in info.split(';') {
        let part = part.trim();
        if part.is_empty() {
            continue;
        }
        let Some((k, v)) = part.split_once('=') else {
            continue;
        };
        let key = k.trim().to_ascii_lowercase();
        let val = v.trim();
        match key.as_str() {
            "bitrate" => {
                if let Ok(br) = val.parse::<i32>() {
                    bitrate = br;
                }
            }
            "samplerate" => {
                if let Ok(sr) = val.parse::<i32>() {
                    samplerate = sr;
                }
            }
            "channels" => {
                if let Ok(ch) = val.parse::<i32>() {
                    channels = ch;
                }
            }
            _ => {}
        }
    }

    (bitrate, samplerate, channels)
}

pub fn parse_bitrate_string(raw: Option<&str>) -> i32 {
    let Some(s) = raw else {
        return 0;
    };
    if s.trim().is_empty() {
        return 0;
    }
    static RE: OnceLock<Regex> = OnceLock::new();
    let re = RE.get_or_init(|| Regex::new(r"\d+").expect("valid regex"));
    if let Some(m) = re.find(s) {
        if let Ok(mut num) = m.as_str().parse::<i32>() {
            if num > 1000 {
                num /= 1000;
            }
            return num;
        }
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_audio_format_normalization() {
        assert_eq!(normalize_audio_format(Some("audio/mpeg"), None), "MP3");
        assert_eq!(normalize_audio_format(Some("audio/aacp"), None), "AAC+");
        assert_eq!(
            normalize_audio_format(Some("audio/ogg"), Some("codec=opus")),
            "Opus"
        );
        assert_eq!(normalize_audio_format(None, None), "Unknown");
    }

    #[test]
    fn test_parse_audio_info() {
        assert_eq!(
            parse_audio_info(Some("channels=2;samplerate=44100;bitrate=128")),
            (128, 44100, 2)
        );
    }

    #[test]
    fn test_parse_bitrate() {
        assert_eq!(parse_bitrate_string(Some("128000")), 128);
        assert_eq!(parse_bitrate_string(Some("320 kbps")), 320);
        assert_eq!(parse_bitrate_string(None), 0);
    }
}
