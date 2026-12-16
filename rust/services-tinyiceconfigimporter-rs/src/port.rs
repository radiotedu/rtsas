//! The Rust port of `IcecastStreamMonitor/Services/TinyIceConfigImporter.cs`.

#![forbid(unsafe_code)]

/// 1-to-1 invariant uppercase matching .NET's `string.ToUpperInvariant`.
fn dotnet_to_upper_invariant_char(c: char) -> char {
    if c == '\u{0131}' {
        return c;
    }
    dotnet_simple_upper_char(c)
}

/// 1-to-1 Unicode simple uppercase matching .NET's `char.ToUpper(char)` (non-Turkish culture).
fn dotnet_simple_upper_char(c: char) -> char {
    match c as u32 {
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
    }
}

/// 1-to-1 UTF-16 code-unit uppercase matching .NET's `char.ToUpper(p[0])` (surrogates are unchanged).
fn dotnet_first_utf16_to_upper(c: char) -> char {
    if (c as u32) > 0xFFFF {
        return c;
    }
    dotnet_simple_upper_char(c)
}

/// 1-to-1 invariant lowercase matching .NET's `string.ToLowerInvariant`.
/// Notably leaves U+0130 (`İ`) unchanged and maps `Σ` to `σ` without final-sigma context.
fn dotnet_to_lower_invariant_char(c: char) -> char {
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
}

fn dotnet_to_upper_invariant(s: &str) -> String {
    s.chars().map(dotnet_to_upper_invariant_char).collect()
}

fn capitalize_part(part: &str) -> String {
    let mut chars = part.chars();
    let Some(first) = chars.next() else {
        return String::new();
    };
    let mut out = String::with_capacity(part.len());
    out.push(dotnet_first_utf16_to_upper(first));
    for c in chars {
        out.push(dotnet_to_lower_invariant_char(c));
    }
    out
}

/// Port of `FormatFriendlyChannelName` (`IcecastStreamMonitor/Services/TinyIceConfigImporter.cs:109`).
pub fn format_friendly_channel_name(mount_path: String) -> Result<String, String> {
    let clean = mount_path
        .trim_start_matches('/')
        .replace(".mp3", "")
        .replace(".aac", "")
        .replace(".ogg", "")
        .replace(".flac", "");

    if clean.chars().all(char::is_whitespace) {
        return Ok("Main Stream".to_string());
    }

    let formatted: Vec<String> = clean
        .split(['-', '_'])
        .filter(|p| !p.is_empty())
        .map(|p| {
            let upper = dotnet_to_upper_invariant(p);
            if matches!(
                upper.as_str(),
                "FLAC" | "AAC" | "MP3" | "OGG" | "OPUS" | "WAV" | "AI" | "EN" | "FR"
            ) {
                return format!("({upper})");
            }
            if matches!(
                upper.as_str(),
                "HIGH" | "LOW" | "NORMAL" | "320K" | "128K" | "64K" | "32K"
            ) {
                return format!("({})", capitalize_part(p));
            }
            capitalize_part(p)
        })
        .collect();

    Ok(formatted.join(" "))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn formats_typical_mount_paths() {
        assert_eq!(
            format_friendly_channel_name("/stream.mp3".into()).unwrap(),
            "Stream"
        );
        assert_eq!(
            format_friendly_channel_name("/radio-tedu_high.flac".into()).unwrap(),
            "Radio Tedu (High)"
        );
        assert_eq!(
            format_friendly_channel_name("/live_en_320k.aac".into()).unwrap(),
            "Live (EN) (320k)"
        );
    }

    #[test]
    fn empty_or_whitespace_returns_main_stream() {
        assert_eq!(
            format_friendly_channel_name("/".into()).unwrap(),
            "Main Stream"
        );
        assert_eq!(
            format_friendly_channel_name("/.mp3".into()).unwrap(),
            "Main Stream"
        );
        assert_eq!(
            format_friendly_channel_name("/   ".into()).unwrap(),
            "Main Stream"
        );
    }

    #[test]
    fn separators_only_returns_empty_string() {
        assert_eq!(format_friendly_channel_name("/---___".into()).unwrap(), "");
    }

    #[test]
    fn invariant_casing_matches_dotnet_edge_cases() {
        assert_eq!(
            format_friendly_channel_name("/ΣΑΣ-test".into()).unwrap(),
            "Σασ Test"
        );
        assert_eq!(
            format_friendly_channel_name("/😀stream-mp3".into()).unwrap(),
            "😀stream (MP3)"
        );
        assert_eq!(
            format_friendly_channel_name("a\u{10400}b".into()).unwrap(),
            "A\u{10428}b"
        );
        assert_eq!(
            format_friendly_channel_name("/\u{1F80}test".into()).unwrap(),
            "\u{1F88}test"
        );
        assert_eq!(
            format_friendly_channel_name("/\u{1FB3}test".into()).unwrap(),
            "\u{1FBC}test"
        );
    }
}
