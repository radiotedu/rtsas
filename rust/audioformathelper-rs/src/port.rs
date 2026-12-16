//! The Rust port of `IcecastStreamMonitor/Services/AudioFormatHelper.cs`.

#![forbid(unsafe_code)]

use std::sync::OnceLock;

use regex::Regex;

/// Case-insensitive substring check matching .NET `StringComparison.OrdinalIgnoreCase` for an
/// ASCII lowercase needle (never folds non-ASCII characters such as `İ`, `ı`, or `ſ` to ASCII).
fn contains_ascii_ignore_case(haystack: &str, ascii_lower_needle: &str) -> bool {
    let h = haystack.as_bytes();
    let n = ascii_lower_needle.as_bytes();
    if n.is_empty() {
        return true;
    }
    if n.len() > h.len() {
        return false;
    }
    h.windows(n.len()).any(|w| w.eq_ignore_ascii_case(n))
}

/// 1-to-1 invariant lowercase matching .NET's `string.ToLowerInvariant`.
fn dotnet_to_lower_invariant(s: &str) -> String {
    s.chars()
        .map(|c| {
            if c == '\u{0130}' {
                return c;
            }
            if c == '\u{03A3}' {
                return '\u{03C3}';
            }
            let mut lower = c.to_lowercase();
            match (lower.next(), lower.next()) {
                (Some(l), None) => l,
                _ => c,
            }
        })
        .collect()
}

/// 1-to-1 invariant uppercase matching .NET's `string.ToUpperInvariant`.
fn dotnet_to_upper_invariant(s: &str) -> String {
    s.chars()
        .map(|c| match c as u32 {
            0x0131 => c,
            0x1F80..=0x1F87 | 0x1F90..=0x1F97 | 0x1FA0..=0x1FA7 => {
                char::from_u32(c as u32 + 8).unwrap_or(c)
            }
            0x1FB3 => '\u{1FBC}',
            0x1FC3 => '\u{1FCC}',
            0x1FF3 => '\u{1FFC}',
            _ => {
                let mut upper = c.to_uppercase();
                match (upper.next(), upper.next()) {
                    (Some(u), None) => u,
                    _ => c,
                }
            }
        })
        .collect()
}

/// Port of `NormalizeAudioFormat` (`IcecastStreamMonitor/Services/AudioFormatHelper.cs:7`).
///
/// `audio_info` defaults to `null` in the source.
pub fn normalize_audio_format(
    mime_type: Option<String>,
    audio_info: Option<String>,
) -> Result<String, String> {
    if let Some(info) = audio_info.as_deref()
        && !info.chars().all(char::is_whitespace)
    {
        if contains_ascii_ignore_case(info, "opus") {
            return Ok("Opus".to_string());
        }
        if contains_ascii_ignore_case(info, "vorbis") {
            return Ok("OGG Vorbis".to_string());
        }
        if contains_ascii_ignore_case(info, "flac") {
            return Ok("FLAC".to_string());
        }
        if contains_ascii_ignore_case(info, "aacp") || contains_ascii_ignore_case(info, "aac+") {
            return Ok("AAC+".to_string());
        }
        if contains_ascii_ignore_case(info, "aac") {
            return Ok("AAC".to_string());
        }
        if contains_ascii_ignore_case(info, "mp3") || contains_ascii_ignore_case(info, "mpeg") {
            return Ok("MP3".to_string());
        }
    }

    let Some(raw_mime) = mime_type.as_deref() else {
        return Ok("Unknown".to_string());
    };
    if raw_mime.chars().all(char::is_whitespace) {
        return Ok("Unknown".to_string());
    }

    let lowered = dotnet_to_lower_invariant(raw_mime.trim());
    let mime = match lowered.split_once(';') {
        Some((head, _)) => head.trim(),
        None => lowered.as_str(),
    };

    let result = match mime {
        "audio/mpeg" | "audio/mp3" | "audio/x-mpeg" | "audio/x-mp3" => "MP3".to_string(),
        "audio/aac" | "audio/x-aac" | "audio/mp4" | "audio/m4a" => "AAC".to_string(),
        "audio/aacp" | "audio/x-aacp" | "audio/aac+" => "AAC+".to_string(),
        "audio/ogg" | "application/ogg" | "application/x-ogg" => "OGG Vorbis".to_string(),
        "audio/opus" => "Opus".to_string(),
        "audio/flac" | "audio/x-flac" => "FLAC".to_string(),
        "audio/wav" | "audio/x-wav" => "WAV".to_string(),
        "audio/x-ms-wma" => "WMA".to_string(),
        other => match other.strip_prefix("audio/") {
            Some(rest) => dotnet_to_upper_invariant(rest),
            None => other.to_string(),
        },
    };

    Ok(result)
}

/// Port of `ParseAudioInfo` (`IcecastStreamMonitor/Services/AudioFormatHelper.cs:46`).
pub fn parse_audio_info(audio_info: Option<String>) -> Result<serde_json::Value, String> {
    let mut bitrate: i32 = 0;
    let mut samplerate: i32 = 0;
    let mut channels: i32 = 0;

    let Some(info) = audio_info.as_deref() else {
        return Ok(serde_json::json!([bitrate, samplerate, channels]));
    };
    if info.chars().all(char::is_whitespace) {
        return Ok(serde_json::json!([bitrate, samplerate, channels]));
    }

    for part in info.split(';').map(str::trim).filter(|p| !p.is_empty()) {
        let Some((raw_key, raw_val)) = part.split_once('=') else {
            continue;
        };
        let key = dotnet_to_lower_invariant(raw_key.trim());
        let val = raw_val.trim();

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

    Ok(serde_json::json!([bitrate, samplerate, channels]))
}

fn digits_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        // INFALLIBLE: static valid regex pattern matching .NET BMP UTF-16 `\d+`.
        Regex::new(r"[\p{Nd}&&[\u0000-\uFFFF]]+").expect("static regex is valid")
    })
}

/// Port of `ParseBitrateString` (`IcecastStreamMonitor/Services/AudioFormatHelper.cs:82`).
pub fn parse_bitrate_string(raw: Option<String>) -> Result<i64, String> {
    let Some(text) = raw.as_deref() else {
        return Ok(0);
    };
    if text.chars().all(char::is_whitespace) {
        return Ok(0);
    }

    if let Some(m) = digits_regex().find(text)
        && let Ok(mut num) = m.as_str().parse::<i32>()
    {
        if num > 1000 {
            num /= 1000;
        }
        return Ok(i64::from(num));
    }

    Ok(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalizes_audio_info_and_mime_types() {
        assert_eq!(
            normalize_audio_format(Some("audio/mpeg".into()), Some("codec=OPUS".into())).unwrap(),
            "Opus"
        );
        assert_eq!(
            normalize_audio_format(Some("audio/x-mp3; charset=utf-8".into()), None).unwrap(),
            "MP3"
        );
        assert_eq!(
            normalize_audio_format(Some("audio/custom-codec".into()), None).unwrap(),
            "CUSTOM-CODEC"
        );
        assert_eq!(
            normalize_audio_format(Some("audio/\u{0131}stanbul".into()), None).unwrap(),
            "\u{0131}STANBUL"
        );
        assert_eq!(normalize_audio_format(None, None).unwrap(), "Unknown");
    }

    #[test]
    fn parses_audio_info_tuples() {
        assert_eq!(
            parse_audio_info(Some("channels=2;samplerate=44100;bitrate=128".into())).unwrap(),
            serde_json::json!([128, 44100, 2])
        );
        assert_eq!(
            parse_audio_info(Some("bitrate=128;bitrate=bad;channels=+2".into())).unwrap(),
            serde_json::json!([128, 0, 2])
        );
        assert_eq!(
            parse_audio_info(None).unwrap(),
            serde_json::json!([0, 0, 0])
        );
    }

    #[test]
    fn parses_bitrate_strings_including_unicode_digits() {
        assert_eq!(parse_bitrate_string(Some("128 kbps".into())).unwrap(), 128);
        assert_eq!(parse_bitrate_string(Some("128000".into())).unwrap(), 128);
        assert_eq!(parse_bitrate_string(Some("1000".into())).unwrap(), 1000);
        assert_eq!(parse_bitrate_string(Some("1001".into())).unwrap(), 1);
        assert_eq!(
            parse_bitrate_string(Some("\u{0661}\u{0662}\u{0663} 128".into())).unwrap(),
            0
        );
        assert_eq!(
            parse_bitrate_string(Some("\u{1D7CE}\u{1D7CF} 128".into())).unwrap(),
            128
        );
        assert_eq!(
            parse_bitrate_string(Some("128\u{1D7CE}".into())).unwrap(),
            128
        );
    }
}
