use crate::audio_format::{normalize_audio_format, parse_audio_info, parse_bitrate_string};
use crate::models::{ListenerInfo, StreamChannel, StreamStatus};
use crate::streaming::AudioStreamServer;
use chrono::Utc;
use std::sync::Arc;
use std::time::{Duration, Instant};

pub struct StreamMonitorService {
    client: reqwest::Client,
    local_server: Arc<AudioStreamServer>,
    local_port: u16,
}

impl StreamMonitorService {
    pub fn new(local_server: Arc<AudioStreamServer>, local_port: u16) -> Self {
        let client = reqwest::Client::builder()
            .timeout(Duration::from_secs(4))
            .build()
            .expect("reqwest client");
        Self {
            client,
            local_server,
            local_port,
        }
    }

    fn is_local_channel(&self, ch: &StreamChannel) -> bool {
        let h = ch.host.trim().to_ascii_lowercase();
        (h == "127.0.0.1" || h == "localhost" || h == "::1") && ch.port == self.local_port
    }

    pub async fn check_channel(&self, ch: &StreamChannel) -> StreamStatus {
        if !ch.enabled {
            return StreamStatus::offline(ch.id, "Disabled", 0);
        }

        if self.is_local_channel(ch) {
            if let Some(status) = self
                .local_server
                .get_mount_status(ch.id, &ch.normalized_mount())
            {
                return status;
            }
        }

        let start = Instant::now();
        let status_url = format!("http://{}:{}/status-json.xsl", ch.host.trim(), ch.port);
        match self.client.get(&status_url).send().await {
            Ok(resp) if resp.status().is_success() => {
                let latency_ms = start.elapsed().as_millis() as i64;
                if let Ok(json) = resp.json::<serde_json::Value>().await {
                    if let Some(status) = parse_icecast_json(ch, &json, latency_ms) {
                        return status;
                    }
                }
                StreamStatus::offline(ch.id, "Mount not found on Icecast", latency_ms)
            }
            Ok(resp) => StreamStatus::offline(
                ch.id,
                format!("HTTP {}", resp.status().as_u16()),
                start.elapsed().as_millis() as i64,
            ),
            Err(e) => StreamStatus::offline(
                ch.id,
                format!("Unreachable: {}", e),
                start.elapsed().as_millis() as i64,
            ),
        }
    }

    pub async fn get_listeners(&self, ch: &StreamChannel, default_password: &str) -> Vec<ListenerInfo> {
        if self.is_local_channel(ch) {
            return self.local_server.get_mount_listeners(&ch.normalized_mount());
        }

        let clean_mount = ch.normalized_mount();
        let url = format!(
            "http://{}:{}/admin/listclients?mount={}",
            ch.host.trim(),
            ch.port,
            percent_encode_query(&clean_mount)
        );

        let effective_pw = if ch.use_default_password {
            default_password
        } else {
            ch.custom_password.as_str()
        };

        let mut req = self.client.get(&url);
        if !effective_pw.is_empty() && !effective_pw.starts_with("PBKDF2:") {
            req = req.basic_auth("admin", Some(effective_pw));
        }

        if let Ok(resp) = req.send().await {
            if resp.status().is_success() {
                if let Ok(xml) = resp.text().await {
                    return parse_icecast_listeners_xml(&xml);
                }
            }
        }

        Vec::new()
    }
}

pub fn parse_icecast_listeners_xml(xml: &str) -> Vec<ListenerInfo> {
    let listener_re = regex::Regex::new(r"(?is)<listener\b[^>]*>(.*?)</listener>").unwrap();
    let ip_re = regex::Regex::new(r"(?is)<IP>(.*?)</IP>").unwrap();
    let ua_re = regex::Regex::new(r"(?is)<UserAgent>(.*?)</UserAgent>").unwrap();
    let conn_re = regex::Regex::new(r"(?is)<Connected>(.*?)</Connected>").unwrap();
    let id_re = regex::Regex::new(r"(?is)<ID>(.*?)</ID>").unwrap();

    let mut list = Vec::new();
    for (idx, cap) in listener_re.captures_iter(xml).enumerate() {
        let block = &cap[1];
        let ip = ip_re
            .captures(block)
            .map(|c| c[1].trim().to_string())
            .unwrap_or_default();
        if ip.is_empty() {
            continue;
        }
        let user_agent = ua_re
            .captures(block)
            .map(|c| c[1].trim().to_string())
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| "Unknown Player".to_string());
        let connected_seconds = conn_re
            .captures(block)
            .and_then(|c| c[1].trim().parse::<u64>().ok())
            .unwrap_or(0);
        let id = id_re
            .captures(block)
            .and_then(|c| c[1].trim().parse::<u64>().ok())
            .unwrap_or((idx + 1) as u64);

        let location = classify_ip_location(&ip);
        list.push(ListenerInfo {
            id,
            ip_address: ip,
            user_agent,
            connected_seconds,
            bytes_sent: 0,
            location,
        });
    }
    list
}

fn classify_ip_location(ip: &str) -> String {
    if ip == "127.0.0.1"
        || ip == "::1"
        || ip.starts_with("10.")
        || ip.starts_with("192.168.")
    {
        return "Local / LAN".to_string();
    }
    if let Some(rest) = ip.strip_prefix("172.") {
        if let Some((second, _)) = rest.split_once('.') {
            if let Ok(octet) = second.parse::<u8>() {
                if (16..=31).contains(&octet) {
                    return "Local / LAN".to_string();
                }
            }
        }
    }
    "Remote Client".to_string()
}

fn percent_encode_query(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    for b in input.bytes() {
        if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.' | b'~') {
            out.push(b as char);
        } else {
            out.push_str(&format!("%{:02X}", b));
        }
    }
    out
}

fn parse_icecast_json(
    ch: &StreamChannel,
    json: &serde_json::Value,
    latency_ms: i64,
) -> Option<StreamStatus> {
    let source = json.get("icestats")?.get("source")?;
    let target_mount = ch.normalized_mount();

    let matched = if let Some(arr) = source.as_array() {
        arr.iter().find(|s| {
            s.get("listenurl")
                .and_then(|v| v.as_str())
                .map(|u| u.ends_with(&target_mount))
                .unwrap_or(false)
        })
    } else if source.is_object() {
        Some(source)
    } else {
        None
    }?;

    let listeners = matched
        .get("listeners")
        .and_then(|v| v.as_i64())
        .unwrap_or(0) as i32;
    let peak = matched
        .get("listener_peak")
        .and_then(|v| v.as_i64())
        .unwrap_or(0) as i32;
    let raw_ct = matched
        .get("server_type")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let audio_info = matched.get("audio_info").and_then(|v| v.as_str());
    let (info_br, info_sr, info_ch) = parse_audio_info(audio_info);
    let br = matched
        .get("bitrate")
        .and_then(|v| {
            v.as_i64()
                .map(|n| n as i32)
                .or_else(|| v.as_str().map(|s| parse_bitrate_string(Some(s))))
        })
        .unwrap_or(info_br);

    Some(StreamStatus {
        channel_id: ch.id,
        is_online: matched
            .get("is_live")
            .and_then(|v| v.as_bool())
            .unwrap_or(true),
        concurrent_listeners: listeners,
        peak_listeners: peak,
        max_listeners: 0,
        audio_format: normalize_audio_format(Some(raw_ct), audio_info),
        bit_rate_kbps: br,
        sample_rate_hz: info_sr,
        channels: info_ch,
        stream_title: matched
            .get("title")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string(),
        server_description: matched
            .get("server_description")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string(),
        latency_ms,
        last_checked: Utc::now(),
        status_message: "Online".to_string(),
        raw_content_type: raw_ct.to_string(),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_parse_icecast_listeners_xml() {
        let xml = r#"
        <icestats>
          <source mount="/live">
            <listener>
              <IP>192.168.1.55</IP>
              <UserAgent>VLC/3.0.18</UserAgent>
              <Connected>1250</Connected>
              <ID>101</ID>
            </listener>
            <listener>
              <IP>88.241.10.5</IP>
              <UserAgent>Chrome/120.0</UserAgent>
              <Connected>360</Connected>
              <ID>102</ID>
            </listener>
          </source>
        </icestats>"#;

        let list = parse_icecast_listeners_xml(xml);
        assert_eq!(list.len(), 2);
        assert_eq!(list[0].ip_address, "192.168.1.55");
        assert_eq!(list[0].location, "Local / LAN");
        assert_eq!(list[0].connected_seconds, 1250);
        assert_eq!(list[0].id, 101);

        assert_eq!(list[1].ip_address, "88.241.10.5");
        assert_eq!(list[1].location, "Remote Client");
    }

    #[test]
    fn test_parse_icecast_json_single_and_multiple_sources() {
        let ch = StreamChannel {
            id: uuid::Uuid::new_v4(),
            name: "Jazz".to_string(),
            host: "127.0.0.1".to_string(),
            port: 8000,
            mount_path: "/jazz.aac".to_string(),
            server_type: crate::models::ServerType::Icecast,
            use_default_password: true,
            custom_password: String::new(),
            enabled: true,
            created_at: Utc::now(),
        };

        let multi = serde_json::json!({
            "icestats": {
                "source": [
                    {
                        "listenurl": "http://127.0.0.1:8000/rock.mp3",
                        "listeners": 12,
                        "bitrate": 320,
                        "server_type": "audio/mpeg",
                        "title": "Rock"
                    },
                    {
                        "listenurl": "http://127.0.0.1:8000/jazz.aac",
                        "listeners": 34,
                        "listener_peak": 50,
                        "bitrate": 64,
                        "server_type": "audio/aacp",
                        "title": "Miles Davis - So What"
                    }
                ]
            }
        });
        let st = parse_icecast_json(&ch, &multi, 18).unwrap();
        assert_eq!(st.concurrent_listeners, 34);
        assert_eq!(st.peak_listeners, 50);
        assert_eq!(st.audio_format, "AAC+");
        assert_eq!(st.stream_title, "Miles Davis - So What");

        let single = serde_json::json!({
            "icestats": {
                "source": {
                    "listenurl": "http://127.0.0.1:8000/jazz.aac",
                    "listeners": 7,
                    "bitrate": "128",
                    "server_type": "audio/mpeg",
                    "title": "Solo"
                }
            }
        });
        let st_single = parse_icecast_json(&ch, &single, 9).unwrap();
        assert_eq!(st_single.concurrent_listeners, 7);
        assert_eq!(st_single.bit_rate_kbps, 128);

        let missing_mount_ch = StreamChannel {
            mount_path: "/nonexistent".to_string(),
            ..ch
        };
        assert!(parse_icecast_json(&missing_mount_ch, &multi, 5).is_none());
    }
}
