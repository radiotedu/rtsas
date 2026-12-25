//! The Rust port of `IcecastStreamMonitor/Services/UpdateService.cs`.

#![forbid(unsafe_code)]

fn is_dotnet_number_ws(c: char) -> bool {
    matches!(c, ' ' | '\t' | '\n' | '\x0B' | '\x0C' | '\r')
}

/// Parses a single `System.Version` component (`NumberStyles.Integer`, `InvariantCulture`, `>= 0`).
fn parse_version_component(part: &str) -> Option<i32> {
    let trimmed = part
        .trim_end_matches('\0')
        .trim_matches(is_dotnet_number_ws);
    if trimmed.is_empty() {
        return None;
    }
    let digits = if let Some(rest) = trimmed.strip_prefix('+') {
        rest
    } else if let Some(rest) = trimmed.strip_prefix('-') {
        // `-0` parses as `0` under `NumberStyles.Integer`; any non-zero negative fails `< 0`.
        if rest.is_empty() || !rest.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }
        return if rest.bytes().all(|b| b == b'0') {
            Some(0)
        } else {
            None
        };
    } else {
        trimmed
    };
    if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    digits.parse::<i32>().ok()
}

/// Parses a .NET `System.Version` (`major.minor[.build[.revision]]`) into `(major, minor, build, revision)`
/// where absent `build` / `revision` are `-1` (matching `Version.CompareTo`).
fn parse_dotnet_version(input: &str) -> Option<(i32, i32, i32, i32)> {
    let mut parts = input.split('.');
    let major = parse_version_component(parts.next()?)?;
    let minor = parse_version_component(parts.next()?)?;
    let build = match parts.next() {
        Some(s) => parse_version_component(s)?,
        None => -1,
    };
    let revision = match parts.next() {
        Some(s) => parse_version_component(s)?,
        None => -1,
    };
    if parts.next().is_some() {
        return None;
    }
    Some((major, minor, build, revision))
}

/// Port of `IsNewerVersion` (`IcecastStreamMonitor/Services/UpdateService.cs:108`).
pub fn is_newer_version(
    current_str: Option<String>,
    latest_str: Option<String>,
) -> Result<bool, String> {
    let Some(latest) = latest_str.as_deref() else {
        return Ok(false);
    };
    if latest.chars().all(char::is_whitespace) {
        return Ok(false);
    }
    let Some(current) = current_str.as_deref() else {
        return Ok(false);
    };

    match (parse_dotnet_version(current), parse_dotnet_version(latest)) {
        (Some(cur), Some(lat)) => Ok(lat > cur),
        _ => Ok(false),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn compares_versions_and_missing_components() {
        assert!(is_newer_version(Some("1.0.0".into()), Some("1.0.1".into())).unwrap());
        assert!(!is_newer_version(Some("1.2.0".into()), Some("1.2.0".into())).unwrap());
        assert!(!is_newer_version(Some("1.2.1".into()), Some("1.2.0".into())).unwrap());
        // In .NET System.Version, absent build/revision is -1, so 1.2.0 > 1.2 and 1.2.0.0 > 1.2.0
        assert!(is_newer_version(Some("1.2".into()), Some("1.2.0".into())).unwrap());
        assert!(!is_newer_version(Some("1.2.0".into()), Some("1.2".into())).unwrap());
        assert!(is_newer_version(Some("1.2.0".into()), Some("1.2.0.0".into())).unwrap());
    }

    #[test]
    fn handles_whitespace_plus_sign_and_invalid_inputs() {
        assert!(is_newer_version(Some(" 1 . 2 ".into()), Some(" 1 . 3 ".into())).unwrap());
        assert!(is_newer_version(Some("+1.+2".into()), Some("1.3".into())).unwrap());
        assert!(!is_newer_version(Some("-1.2".into()), Some("1.3".into())).unwrap());
        assert!(!is_newer_version(Some("1".into()), Some("2".into())).unwrap());
        assert!(!is_newer_version(Some("1.2.3.4".into()), Some("1.2.3.4.5".into())).unwrap());
        assert!(!is_newer_version(None, Some("1.0".into())).unwrap());
        assert!(!is_newer_version(Some("1.0".into()), None).unwrap());
        assert!(is_newer_version(Some("1.0".into()), Some("1.1\0".into())).unwrap());
        assert!(!is_newer_version(Some("1.0".into()), Some("1.1\0 ".into())).unwrap());
    }
}
