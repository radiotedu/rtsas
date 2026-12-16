use crate::models::{ServerType, StreamChannel};
use chrono::Utc;
use serde::{Deserialize, Serialize};
use uuid::Uuid;

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct TinyIceImportResult {
    pub port: u16,
    pub source_password: String,
    pub admin_password: String,
    pub trusted_proxies: Vec<String>,
    pub channels: Vec<StreamChannel>,
}

pub fn format_friendly_channel_name(mount_path: &str) -> String {
    let clean = mount_path
        .trim_start_matches('/')
        .replace(".mp3", "")
        .replace(".aac", "")
        .replace(".ogg", "")
        .replace(".flac", "");

    if clean.trim().is_empty() {
        return "Main Stream".to_string();
    }

    let parts: Vec<String> = clean
        .split(['-', '_'])
        .filter(|p| !p.is_empty())
        .map(|p| {
            let upper = p.to_ascii_uppercase();
            if matches!(
                upper.as_str(),
                "FLAC" | "AAC" | "MP3" | "OGG" | "OPUS" | "WAV" | "AI" | "EN" | "FR"
            ) {
                return format!("({})", upper);
            }
            if matches!(
                upper.as_str(),
                "HIGH" | "LOW" | "NORMAL" | "320K" | "128K" | "64K" | "32K"
            ) {
                let mut chars = p.chars();
                let formatted = match chars.next() {
                    Some(first) => format!(
                        "{}{}",
                        first.to_uppercase(),
                        chars.as_str().to_ascii_lowercase()
                    ),
                    None => String::new(),
                };
                return format!("({})", formatted);
            }
            let mut chars = p.chars();
            match chars.next() {
                Some(first) => format!(
                    "{}{}",
                    first.to_uppercase(),
                    chars.as_str().to_ascii_lowercase()
                ),
                None => String::new(),
            }
        })
        .collect();

    parts.join(" ")
}

pub fn import_from_tinyice_json(json_str: &str, default_host: &str) -> Result<TinyIceImportResult, String> {
    let root: serde_json::Value =
        serde_json::from_str(json_str).map_err(|e| format!("Invalid TinyIce JSON: {e}"))?;

    let mut result = TinyIceImportResult {
        port: 11154,
        ..Default::default()
    };

    if let Some(port) = root.get("port").and_then(|v| v.as_u64()) {
        if port > 0 && port <= 65535 {
            result.port = port as u16;
        }
    }

    if let Some(sp) = root.get("source_password").and_then(|v| v.as_str()) {
        result.source_password = sp.to_string();
    }

    if let Some(ap) = root.get("admin_password").and_then(|v| v.as_str()) {
        result.admin_password = ap.to_string();
    }

    if let Some(proxies) = root.get("trusted_proxies").and_then(|v| v.as_array()) {
        for p in proxies {
            if let Some(s) = p.as_str() {
                let trimmed = s.trim();
                if !trimmed.is_empty() {
                    result.trusted_proxies.push(trimmed.to_string());
                }
            }
        }
    }

    if let Some(mounts) = root.get("mounts").and_then(|v| v.as_array()) {
        for m in mounts {
            let raw_mount = m
                .as_str()
                .or_else(|| m.get("mount").and_then(|v| v.as_str()))
                .or_else(|| m.get("path").and_then(|v| v.as_str()));
            let Some(raw_mount) = raw_mount else {
                continue;
            };
            if raw_mount.is_empty() {
                continue;
            }
            let mount_path = if raw_mount.starts_with('/') {
                raw_mount.to_string()
            } else {
                format!("/{}", raw_mount)
            };
            let name = format_friendly_channel_name(&mount_path);
            result.channels.push(StreamChannel {
                id: Uuid::new_v4(),
                name,
                host: default_host.to_string(),
                port: result.port,
                mount_path,
                server_type: ServerType::Auto,
                use_default_password: true,
                custom_password: String::new(),
                enabled: true,
                created_at: Utc::now(),
            });
        }
    }

    result.channels.sort_by(|a, b| a.mount_path.cmp(&b.mount_path));
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_format_friendly_channel_name() {
        assert_eq!(format_friendly_channel_name("/cazz-flac.flac"), "Cazz (FLAC)");
        assert_eq!(format_friendly_channel_name("/radio-high.mp3"), "Radio (High)");
        assert_eq!(format_friendly_channel_name("/"), "Main Stream");
    }
}
