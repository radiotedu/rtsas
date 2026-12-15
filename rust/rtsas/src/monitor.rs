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

    pub async fn get_listeners(&self, ch: &StreamChannel) -> Vec<ListenerInfo> {
        if self.is_local_channel(ch) {
            return self.local_server.get_mount_listeners(&ch.normalized_mount());
        }
        Vec::new()
    }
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
