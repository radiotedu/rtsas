use crate::audio_format::{normalize_audio_format, parse_bitrate_string};
use crate::icy::{create_empty_metadata_frame, create_metadata_frame, DEFAULT_META_INTERVAL};
use crate::models::{ListenerInfo, StreamStatus};
use crate::webhook::WebhookService;
use base64::{engine::general_purpose::STANDARD as BASE64, Engine as _};
use bytes::Bytes;
use chrono::{DateTime, Utc};
use std::collections::{HashMap, HashSet};
use std::fmt::Write as _;
use std::net::SocketAddr;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, RwLock};
use std::time::{Duration, Instant};
use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::broadcast;
use tracing::{info, warn};
use uuid::Uuid;

const MAX_REQUEST_LINE_BYTES: usize = 4096;
const MAX_HEADER_LINE_BYTES: usize = 8192;
const MAX_HEADER_COUNT: usize = 64;
const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(10);

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DeadAirEvent {
    Detected(u64),
    Recovered,
}

#[derive(Debug, Clone)]
pub struct ActiveListener {
    pub id: u64,
    pub ip_address: String,
    pub user_agent: String,
    pub connected_at: DateTime<Utc>,
    pub bytes_sent: Arc<AtomicU64>,
}

pub struct MountPoint {
    pub mount_path: String,
    pub source_password: String,
    pub enabled: bool,
    pub is_live: bool,
    pub is_in_grace_period: bool,
    pub reconnect_grace_period_seconds: u64,
    pub grace_generation: u64,
    pub dead_air_detection_enabled: bool,
    pub dead_air_timeout_seconds: u64,
    pub is_dead_air: bool,
    pub consecutive_silent_bytes: u64,
    pub total_bytes_transferred: u64,
    pub content_type: String,
    pub stream_title: String,
    pub server_name: String,
    pub server_description: String,
    pub bit_rate_kbps: i32,
    pub sample_rate_hz: i32,
    pub channels: i32,
    pub peak_listeners: i32,
    pub listeners: HashMap<u64, ActiveListener>,
    pub tx: broadcast::Sender<Bytes>,
}

impl MountPoint {
    pub fn new(mount_path: String, source_password: String, enabled: bool) -> Self {
        let (tx, _) = broadcast::channel(256);
        Self {
            mount_path,
            source_password,
            enabled,
            is_live: false,
            is_in_grace_period: false,
            reconnect_grace_period_seconds: 15,
            grace_generation: 0,
            dead_air_detection_enabled: true,
            dead_air_timeout_seconds: 20,
            is_dead_air: false,
            consecutive_silent_bytes: 0,
            total_bytes_transferred: 0,
            content_type: "audio/mpeg".to_string(),
            stream_title: "Live Broadcast Feed".to_string(),
            server_name: "RADIOTEDU Stream Audio Server".to_string(),
            server_description: "Pure Rust Audio Stream Server".to_string(),
            bit_rate_kbps: 128,
            sample_rate_hz: 44100,
            channels: 2,
            peak_listeners: 0,
            listeners: HashMap::new(),
            tx,
        }
    }

    pub fn process_audio_chunk(&mut self, chunk: &[u8]) -> Option<DeadAirEvent> {
        if chunk.is_empty() {
            return None;
        }
        self.total_bytes_transferred += chunk.len() as u64;

        if !self.dead_air_detection_enabled || self.is_in_grace_period {
            return None;
        }

        let step = (chunk.len() / 64).max(1);
        let mut non_zero = 0usize;
        let mut samples = 0usize;
        for &b in chunk.iter().step_by(step) {
            samples += 1;
            if b != 0 {
                non_zero += 1;
            }
        }
        let is_silent = if samples >= 10 {
            non_zero < samples / 10
        } else {
            non_zero == 0
        };

        let bytes_per_sec =
            (if self.bit_rate_kbps > 0 { self.bit_rate_kbps as u64 } else { 128 }) * 1024 / 8;
        let threshold_bytes = bytes_per_sec.saturating_mul(self.dead_air_timeout_seconds.max(1));

        if is_silent {
            self.consecutive_silent_bytes += chunk.len() as u64;
            if !self.is_dead_air && self.consecutive_silent_bytes >= threshold_bytes {
                self.is_dead_air = true;
                return Some(DeadAirEvent::Detected(self.dead_air_timeout_seconds));
            }
        } else {
            self.consecutive_silent_bytes = 0;
            if self.is_dead_air {
                self.is_dead_air = false;
                return Some(DeadAirEvent::Recovered);
            }
        }
        None
    }
}

pub struct AudioStreamServer {
    pub mounts: RwLock<HashMap<String, Arc<RwLock<MountPoint>>>>,
    pub default_source_password: RwLock<String>,
    pub admin_password: RwLock<String>,
    pub trusted_proxies: RwLock<HashSet<String>>,
    pub reconnect_grace_period_seconds: RwLock<u64>,
    pub dead_air_detection_enabled: RwLock<bool>,
    pub dead_air_timeout_seconds: RwLock<u64>,
    pub webhook: RwLock<Option<Arc<WebhookService>>>,
    started_at: Instant,
    next_listener_id: AtomicU64,
}

impl AudioStreamServer {
    pub fn new(
        default_source_password: String,
        admin_password: String,
        trusted_proxies: Vec<String>,
    ) -> Arc<Self> {
        let set: HashSet<String> = trusted_proxies
            .into_iter()
            .map(|p| p.trim().to_string())
            .filter(|p| !p.is_empty())
            .collect();
        Arc::new(Self {
            mounts: RwLock::new(HashMap::new()),
            default_source_password: RwLock::new(default_source_password),
            admin_password: RwLock::new(admin_password),
            trusted_proxies: RwLock::new(set),
            reconnect_grace_period_seconds: RwLock::new(15),
            dead_air_detection_enabled: RwLock::new(true),
            dead_air_timeout_seconds: RwLock::new(20),
            webhook: RwLock::new(None),
            started_at: Instant::now(),
            next_listener_id: AtomicU64::new(1),
        })
    }

    pub fn configure_broadcast_engine(
        &self,
        grace_secs: u64,
        dead_air_enabled: bool,
        dead_air_timeout_secs: u64,
        webhook: Option<Arc<WebhookService>>,
    ) {
        *self.reconnect_grace_period_seconds.write().unwrap() = grace_secs;
        *self.dead_air_detection_enabled.write().unwrap() = dead_air_enabled;
        *self.dead_air_timeout_seconds.write().unwrap() = dead_air_timeout_secs.max(1);
        *self.webhook.write().unwrap() = webhook;

        let mounts = self.mounts.read().unwrap();
        for mp_arc in mounts.values() {
            let mut mp = mp_arc.write().unwrap();
            mp.reconnect_grace_period_seconds = grace_secs;
            mp.dead_air_detection_enabled = dead_air_enabled;
            mp.dead_air_timeout_seconds = dead_air_timeout_secs.max(1);
        }
    }

    pub fn ensure_mount(&self, mount_path: &str, password: &str, enabled: bool) {
        let path = normalize_mount(mount_path);
        let grace_secs = *self.reconnect_grace_period_seconds.read().unwrap();
        let dead_air_enabled = *self.dead_air_detection_enabled.read().unwrap();
        let dead_air_timeout = *self.dead_air_timeout_seconds.read().unwrap();

        let mut mounts = self.mounts.write().unwrap();
        if let Some(existing) = mounts.get(&path) {
            let mut mp = existing.write().unwrap();
            mp.source_password = password.to_string();
            mp.enabled = enabled;
            mp.reconnect_grace_period_seconds = grace_secs;
            mp.dead_air_detection_enabled = dead_air_enabled;
            mp.dead_air_timeout_seconds = dead_air_timeout;
        } else {
            let mut mp = MountPoint::new(path.clone(), password.to_string(), enabled);
            mp.reconnect_grace_period_seconds = grace_secs;
            mp.dead_air_detection_enabled = dead_air_enabled;
            mp.dead_air_timeout_seconds = dead_air_timeout;
            mounts.insert(path, Arc::new(RwLock::new(mp)));
        }
    }

    pub fn remove_mount(&self, mount_path: &str) -> bool {
        let path = normalize_mount(mount_path);
        let removed = self.mounts.write().unwrap().remove(&path);
        if let Some(mp_arc) = removed {
            let mut mp = mp_arc.write().unwrap();
            mp.is_live = false;
            mp.is_in_grace_period = false;
            mp.grace_generation = mp.grace_generation.wrapping_add(1);
            mp.listeners.clear();
            let (new_tx, _) = broadcast::channel(256);
            mp.tx = new_tx;
            true
        } else {
            false
        }
    }

    pub fn render_prometheus_metrics(&self) -> String {
        let uptime_seconds = self.started_at.elapsed().as_secs();
        let snapshots: Vec<(String, bool, usize, i32, u64, i32, bool)> = {
            let mounts = self.mounts.read().unwrap();
            mounts
                .values()
                .map(|mp_arc| {
                    let mp = mp_arc.read().unwrap();
                    (
                        mp.mount_path.clone(),
                        mp.is_live,
                        mp.listeners.len(),
                        mp.peak_listeners,
                        mp.total_bytes_transferred,
                        mp.bit_rate_kbps,
                        mp.is_dead_air,
                    )
                })
                .collect()
        };

        let mut out = String::new();
        let _ = writeln!(out, "# HELP rtsas_server_uptime_seconds Total runtime of RTSAS streaming server in seconds");
        let _ = writeln!(out, "# TYPE rtsas_server_uptime_seconds gauge");
        let _ = writeln!(out, "rtsas_server_uptime_seconds {}", uptime_seconds);
        out.push('\n');

        let _ = writeln!(out, "# HELP rtsas_stream_online Indicates whether the stream mount is actively receiving audio (1) or offline (0)");
        let _ = writeln!(out, "# TYPE rtsas_stream_online gauge");
        for (mount, is_live, ..) in &snapshots {
            let label = escape_prom_label(mount);
            let _ = writeln!(out, "rtsas_stream_online{{mount=\"{}\"}} {}", label, if *is_live { 1 } else { 0 });
        }
        out.push('\n');

        let _ = writeln!(out, "# HELP rtsas_stream_listeners Current concurrent listeners connected to this mount");
        let _ = writeln!(out, "# TYPE rtsas_stream_listeners gauge");
        for (mount, _, listeners, ..) in &snapshots {
            let label = escape_prom_label(mount);
            let _ = writeln!(out, "rtsas_stream_listeners{{mount=\"{}\"}} {}", label, listeners);
        }
        out.push('\n');

        let _ = writeln!(out, "# HELP rtsas_stream_peak_listeners Peak concurrent listeners recorded on this mount");
        let _ = writeln!(out, "# TYPE rtsas_stream_peak_listeners counter");
        for (mount, _, _, peak, ..) in &snapshots {
            let label = escape_prom_label(mount);
            let _ = writeln!(out, "rtsas_stream_peak_listeners{{mount=\"{}\"}} {}", label, peak);
        }
        out.push('\n');

        let _ = writeln!(out, "# HELP rtsas_stream_bytes_transferred_total Total audio payload bytes delivered to listeners");
        let _ = writeln!(out, "# TYPE rtsas_stream_bytes_transferred_total counter");
        for (mount, _, _, _, bytes, ..) in &snapshots {
            let label = escape_prom_label(mount);
            let _ = writeln!(out, "rtsas_stream_bytes_transferred_total{{mount=\"{}\"}} {}", label, bytes);
        }
        out.push('\n');

        let _ = writeln!(out, "# HELP rtsas_stream_bitrate_kbps Ingest stream bitrate in kbps");
        let _ = writeln!(out, "# TYPE rtsas_stream_bitrate_kbps gauge");
        for (mount, _, _, _, _, bitrate, _) in &snapshots {
            let label = escape_prom_label(mount);
            let _ = writeln!(out, "rtsas_stream_bitrate_kbps{{mount=\"{}\"}} {}", label, bitrate);
        }
        out.push('\n');

        let _ = writeln!(out, "# HELP rtsas_stream_dead_air Indicates whether prolonged silence (dead air) is currently detected (1) or normal (0)");
        let _ = writeln!(out, "# TYPE rtsas_stream_dead_air gauge");
        for (mount, _, _, _, _, _, dead_air) in &snapshots {
            let label = escape_prom_label(mount);
            let _ = writeln!(out, "rtsas_stream_dead_air{{mount=\"{}\"}} {}", label, if *dead_air { 1 } else { 0 });
        }

        out
    }

    pub fn get_mount_status(&self, channel_id: Uuid, mount_path: &str) -> Option<StreamStatus> {
        let path = normalize_mount(mount_path);
        let mounts = self.mounts.read().unwrap();
        let mp_arc = mounts.get(&path)?;
        let mp = mp_arc.read().unwrap();
        let current_listeners = mp.listeners.len() as i32;
        let status_message = if mp.is_dead_air {
            "Dead Air Detected".to_string()
        } else if mp.is_live {
            "Online (Local Rust Server)".to_string()
        } else if mp.is_in_grace_period {
            "Grace Period (Reconnecting)".to_string()
        } else {
            "Waiting for source".to_string()
        };
        Some(StreamStatus {
            channel_id,
            is_online: mp.is_live,
            concurrent_listeners: current_listeners,
            peak_listeners: mp.peak_listeners.max(current_listeners),
            max_listeners: 0,
            audio_format: normalize_audio_format(Some(&mp.content_type), None),
            bit_rate_kbps: mp.bit_rate_kbps,
            sample_rate_hz: mp.sample_rate_hz,
            channels: mp.channels,
            stream_title: mp.stream_title.clone(),
            server_description: mp.server_description.clone(),
            latency_ms: 0,
            last_checked: Utc::now(),
            status_message,
            raw_content_type: mp.content_type.clone(),
        })
    }

    pub fn get_mount_listeners(&self, mount_path: &str) -> Vec<ListenerInfo> {
        let path = normalize_mount(mount_path);
        let mounts = self.mounts.read().unwrap();
        let Some(mp_arc) = mounts.get(&path) else {
            return Vec::new();
        };
        let mp = mp_arc.read().unwrap();
        let now = Utc::now();
        mp.listeners
            .values()
            .map(|l| ListenerInfo {
                id: l.id,
                ip_address: l.ip_address.clone(),
                user_agent: l.user_agent.clone(),
                connected_seconds: (now - l.connected_at).num_seconds().max(0) as u64,
                bytes_sent: l.bytes_sent.load(Ordering::Relaxed),
                location: "Local".to_string(),
            })
            .collect()
    }

    pub fn resolve_client_ip(&self, peer: SocketAddr, headers: &HashMap<String, String>) -> String {
        let socket_ip = peer.ip().to_string();
        let trusted = self.trusted_proxies.read().unwrap();
        if trusted.contains(&socket_ip) || socket_ip == "127.0.0.1" || socket_ip == "::1" {
            if let Some(xff) = headers.get("x-forwarded-for") {
                if let Some(first) = xff.split(',').next() {
                    let trimmed = first.trim();
                    if !trimmed.is_empty() {
                        return trimmed.to_string();
                    }
                }
            }
            if let Some(xrip) = headers.get("x-real-ip") {
                let trimmed = xrip.trim();
                if !trimmed.is_empty() {
                    return trimmed.to_string();
                }
            }
        }
        socket_ip
    }

    pub async fn start(self: Arc<Self>, port: u16) -> std::io::Result<()> {
        let addr = format!("0.0.0.0:{}", port);
        let listener = TcpListener::bind(&addr).await?;
        info!("Audio Stream Server listening on {}", addr);

        tokio::spawn(async move {
            loop {
                match listener.accept().await {
                    Ok((stream, peer)) => {
                        let srv = Arc::clone(&self);
                        tokio::spawn(async move {
                            if let Err(e) = srv.handle_connection(stream, peer).await {
                                warn!("Stream connection error ({}): {}", peer, e);
                            }
                        });
                    }
                    Err(e) => {
                        warn!("AudioStreamServer accept error: {}", e);
                    }
                }
            }
        });

        Ok(())
    }

    async fn handle_connection(
        self: Arc<Self>,
        stream: TcpStream,
        peer: SocketAddr,
    ) -> std::io::Result<()> {
        let mut reader = BufReader::new(stream);
        let handshake = tokio::time::timeout(HANDSHAKE_TIMEOUT, async {
            let Some(request_line) = read_bounded_line(&mut reader, MAX_REQUEST_LINE_BYTES).await?
            else {
                return Ok::<_, std::io::Error>(None);
            };
            let parts: Vec<&str> = request_line.split_whitespace().collect();
            if parts.len() < 2 {
                return Ok(None);
            }
            let method = parts[0].to_ascii_uppercase();
            let raw_path = parts[1].to_string();

            let mut headers = HashMap::new();
            for _ in 0..MAX_HEADER_COUNT {
                let Some(line) = read_bounded_line(&mut reader, MAX_HEADER_LINE_BYTES).await?
                else {
                    break;
                };
                if line == "\r\n" || line == "\n" {
                    return Ok(Some((method, raw_path, headers)));
                }
                if let Some((k, v)) = line.split_once(':') {
                    headers.insert(k.trim().to_ascii_lowercase(), v.trim().to_string());
                }
            }
            if headers.len() >= MAX_HEADER_COUNT {
                return Err(std::io::Error::new(
                    std::io::ErrorKind::InvalidData,
                    "Too many headers",
                ));
            }
            Ok(Some((method, raw_path, headers)))
        })
        .await;

        let parsed = match handshake {
            Ok(Ok(Some(v))) => v,
            Ok(Ok(None)) => return Ok(()),
            Ok(Err(e)) if e.kind() == std::io::ErrorKind::InvalidData => {
                let mut sock = reader.into_inner();
                let _ = sock
                    .write_all(
                        b"HTTP/1.1 431 Request Header Fields Too Large\r\nContent-Length: 0\r\n\r\n",
                    )
                    .await;
                return Ok(());
            }
            Ok(Err(e)) => return Err(e),
            Err(_) => {
                let mut sock = reader.into_inner();
                let _ = sock
                    .write_all(b"HTTP/1.1 408 Request Timeout\r\nContent-Length: 0\r\n\r\n")
                    .await;
                return Ok(());
            }
        };

        let (method, raw_path, headers) = parsed;
        let (path_only, query) = raw_path.split_once('?').unwrap_or((&raw_path, ""));

        let client_ip = self.resolve_client_ip(peer, &headers);

        if method == "SOURCE" || method == "PUT" {
            self.handle_source(reader, path_only, &headers, &client_ip)
                .await
        } else if method == "GET" && path_only == "/status-json.xsl" {
            self.handle_status_json(reader.into_inner()).await
        } else if method == "GET" && path_only == "/metrics" {
            self.handle_metrics(reader.into_inner()).await
        } else if method == "GET" && path_only == "/admin/metadata" {
            self.handle_admin_metadata(reader.into_inner(), query, &headers)
                .await
        } else if method == "GET" {
            self.handle_listener(reader.into_inner(), path_only, &headers, &client_ip)
                .await
        } else {
            let mut sock = reader.into_inner();
            let _ = sock
                .write_all(b"HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\n\r\n")
                .await;
            Ok(())
        }
    }

    async fn handle_source(
        &self,
        mut reader: BufReader<TcpStream>,
        mount_path: &str,
        headers: &HashMap<String, String>,
        client_ip: &str,
    ) -> std::io::Result<()> {
        let path = normalize_mount(mount_path);
        let default_pw = self.default_source_password.read().unwrap().clone();

        let mp_arc = {
            let mut mounts = self.mounts.write().unwrap();
            mounts
                .entry(path.clone())
                .or_insert_with(|| Arc::new(RwLock::new(MountPoint::new(path.clone(), default_pw, true))))
                .clone()
        };

        let expected_pw = mp_arc.read().unwrap().source_password.clone();
        if !check_basic_auth(headers.get("authorization"), &expected_pw) {
            let mut sock = reader.into_inner();
            sock.write_all(b"HTTP/1.0 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"Icecast\"\r\n\r\n")
                .await?;
            return Ok(());
        }

        {
            let mut mp = mp_arc.write().unwrap();
            mp.grace_generation = mp.grace_generation.wrapping_add(1);
            mp.is_in_grace_period = false;
            mp.is_live = true;
            mp.is_dead_air = false;
            mp.consecutive_silent_bytes = 0;
            if let Some(ct) = headers.get("content-type") {
                mp.content_type = ct.clone();
            }
            if let Some(br) = headers.get("ice-bitrate").or_else(|| headers.get("icy-br")) {
                let parsed = parse_bitrate_string(Some(br));
                if parsed > 0 {
                    mp.bit_rate_kbps = parsed;
                }
            }
            if let Some(name) = headers.get("ice-name").or_else(|| headers.get("icy-name")) {
                mp.server_name = name.clone();
            }
            if let Some(desc) = headers
                .get("ice-description")
                .or_else(|| headers.get("icy-description"))
            {
                mp.server_description = desc.clone();
            }
        }

        let webhook_opt = self.webhook.read().unwrap().clone();
        if let Some(ref w) = webhook_opt {
            w.dispatch_event(
                "source.connected",
                serde_json::json!({ "mount": path, "ip": client_ip }),
            );
        }

        info!("[SOURCE CONNECTED] Mount: {} from IP: {}", path, client_ip);
        reader
            .get_mut()
            .write_all(b"HTTP/1.0 200 OK\r\n\r\n")
            .await?;

        let tx = mp_arc.read().unwrap().tx.clone();
        let mut buf = vec![0u8; 4096];
        loop {
            match reader.read(&mut buf).await {
                Ok(0) => break,
                Ok(n) => {
                    let event = mp_arc.write().unwrap().process_audio_chunk(&buf[..n]);
                    if let Some(ev) = event {
                        match ev {
                            DeadAirEvent::Detected(secs) => {
                                warn!("[DEAD AIR DETECTED] Mount: {} ({}s)", path, secs);
                                if let Some(ref w) = webhook_opt {
                                    w.dispatch_event(
                                        "stream.dead_air",
                                        serde_json::json!({ "mount": path, "timeoutSeconds": secs }),
                                    );
                                }
                            }
                            DeadAirEvent::Recovered => {
                                info!("[DEAD AIR RECOVERED] Mount: {}", path);
                                if let Some(ref w) = webhook_opt {
                                    w.dispatch_event(
                                        "stream.dead_air_recovered",
                                        serde_json::json!({ "mount": path }),
                                    );
                                }
                            }
                        }
                    }
                    let _ = tx.send(Bytes::copy_from_slice(&buf[..n]));
                }
                Err(_) => break,
            }
        }

        let grace_info: Option<(u64, u64)> = {
            let mut mp = mp_arc.write().unwrap();
            mp.is_live = false;
            if mp.reconnect_grace_period_seconds > 0 && !mp.listeners.is_empty() {
                mp.grace_generation = mp.grace_generation.wrapping_add(1);
                mp.is_in_grace_period = true;
                Some((mp.reconnect_grace_period_seconds, mp.grace_generation))
            } else {
                mp.is_in_grace_period = false;
                mp.listeners.clear();
                let (new_tx, _) = broadcast::channel(256);
                mp.tx = new_tx;
                None
            }
        };

        if let Some(ref w) = webhook_opt {
            w.dispatch_event(
                "source.disconnected",
                serde_json::json!({ "mount": path, "gracePeriod": grace_info.is_some() }),
            );
        }

        if let Some((grace_secs, expected_gen)) = grace_info {
            let mp_clone = Arc::clone(&mp_arc);
            let path_clone = path.clone();
            tokio::spawn(async move {
                tokio::time::sleep(Duration::from_secs(grace_secs)).await;
                let mut mp = mp_clone.write().unwrap();
                if mp.grace_generation == expected_gen && mp.is_in_grace_period {
                    mp.is_in_grace_period = false;
                    mp.listeners.clear();
                    let (new_tx, _) = broadcast::channel(256);
                    mp.tx = new_tx;
                    info!("[GRACE PERIOD EXPIRED] Mount: {}", path_clone);
                }
            });
        }

        info!("[SOURCE DISCONNECTED] Mount: {}", path);
        Ok(())
    }

    async fn handle_listener(
        &self,
        mut sock: TcpStream,
        mount_path: &str,
        headers: &HashMap<String, String>,
        client_ip: &str,
    ) -> std::io::Result<()> {
        let path = normalize_mount(mount_path);
        let mp_arc = {
            let mounts = self.mounts.read().unwrap();
            mounts.get(&path).cloned()
        };

        let Some(mp_arc) = mp_arc else {
            sock.write_all(b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n")
                .await?;
            return Ok(());
        };

        let wants_icy = headers
            .get("icy-metadata")
            .map(|v| v.trim() == "1")
            .unwrap_or(false);
        let user_agent = headers
            .get("user-agent")
            .cloned()
            .unwrap_or_else(|| "Unknown Player".to_string());

        let listener_id = self.next_listener_id.fetch_add(1, Ordering::Relaxed);
        let bytes_sent = Arc::new(AtomicU64::new(0));

        let (mut rx, content_type, server_name, bit_rate) = {
            let mut mp = mp_arc.write().unwrap();
            mp.listeners.insert(
                listener_id,
                ActiveListener {
                    id: listener_id,
                    ip_address: client_ip.to_string(),
                    user_agent,
                    connected_at: Utc::now(),
                    bytes_sent: Arc::clone(&bytes_sent),
                },
            );
            let count = mp.listeners.len() as i32;
            if count > mp.peak_listeners {
                mp.peak_listeners = count;
            }
            (
                mp.tx.subscribe(),
                mp.content_type.clone(),
                mp.server_name.clone(),
                mp.bit_rate_kbps,
            )
        };

        let mut resp = format!(
            "HTTP/1.0 200 OK\r\nContent-Type: {}\r\nicy-name: {}\r\nicy-br: {}\r\nCache-Control: no-cache\r\n",
            content_type, server_name, bit_rate
        );
        if wants_icy {
            resp.push_str(&format!("icy-metaint: {}\r\n", DEFAULT_META_INTERVAL));
        }
        resp.push_str("\r\n");
        if sock.write_all(resp.as_bytes()).await.is_err() {
            mp_arc.write().unwrap().listeners.remove(&listener_id);
            return Ok(());
        }

        let mut bytes_since_meta = 0usize;
        let mut last_sent_title = String::new();

        loop {
            match rx.recv().await {
                Ok(chunk) => {
                    if !wants_icy {
                        if sock.write_all(&chunk).await.is_err() {
                            break;
                        }
                        bytes_sent.fetch_add(chunk.len() as u64, Ordering::Relaxed);
                    } else {
                        let mut offset = 0usize;
                        let mut failed = false;
                        while offset < chunk.len() {
                            let remaining_until_meta = DEFAULT_META_INTERVAL - bytes_since_meta;
                            let to_write = (chunk.len() - offset).min(remaining_until_meta);
                            if sock.write_all(&chunk[offset..offset + to_write]).await.is_err() {
                                failed = true;
                                break;
                            }
                            bytes_sent.fetch_add(to_write as u64, Ordering::Relaxed);
                            offset += to_write;
                            bytes_since_meta += to_write;

                            if bytes_since_meta >= DEFAULT_META_INTERVAL {
                                bytes_since_meta = 0;
                                let current_title = mp_arc.read().unwrap().stream_title.clone();
                                let meta = if current_title != last_sent_title {
                                    last_sent_title = current_title.clone();
                                    create_metadata_frame(&current_title, None)
                                } else {
                                    create_empty_metadata_frame()
                                };
                                if sock.write_all(&meta).await.is_err() {
                                    failed = true;
                                    break;
                                }
                            }
                        }
                        if failed {
                            break;
                        }
                    }
                }
                Err(broadcast::error::RecvError::Lagged(_)) => continue,
                Err(broadcast::error::RecvError::Closed) => break,
            }
        }

        mp_arc.write().unwrap().listeners.remove(&listener_id);
        Ok(())
    }

    async fn handle_metrics(&self, mut sock: TcpStream) -> std::io::Result<()> {
        let body = self.render_prometheus_metrics();
        let resp = format!(
            "HTTP/1.1 200 OK\r\nContent-Type: text/plain; version=0.0.4; charset=utf-8\r\nContent-Length: {}\r\n\r\n{}",
            body.len(),
            body
        );
        sock.write_all(resp.as_bytes()).await
    }

    async fn handle_status_json(&self, mut sock: TcpStream) -> std::io::Result<()> {
        let sources: Vec<serde_json::Value> = {
            let mounts = self.mounts.read().unwrap();
            mounts
                .values()
                .map(|mp_arc| {
                    let mp = mp_arc.read().unwrap();
                    serde_json::json!({
                        "listenurl": format!("http://localhost{}", mp.mount_path),
                        "listeners": mp.listeners.len(),
                        "listener_peak": mp.peak_listeners,
                        "bitrate": mp.bit_rate_kbps,
                        "server_type": mp.content_type,
                        "server_name": mp.server_name,
                        "server_description": mp.server_description,
                        "title": mp.stream_title,
                        "is_live": mp.is_live
                    })
                })
                .collect()
        };

        let body = serde_json::json!({
            "icestats": {
                "server_id": "RTSAS-Rust/1.2.0",
                "source": sources
            }
        })
        .to_string();

        let resp = format!(
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: {}\r\n\r\n{}",
            body.len(),
            body
        );
        sock.write_all(resp.as_bytes()).await
    }

    async fn handle_admin_metadata(
        &self,
        mut sock: TcpStream,
        query: &str,
        headers: &HashMap<String, String>,
    ) -> std::io::Result<()> {
        let admin_pw = self.admin_password.read().unwrap().clone();
        if !check_basic_auth(headers.get("authorization"), &admin_pw) {
            sock.write_all(b"HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\n\r\n")
                .await?;
            return Ok(());
        }

        let mut mount = String::new();
        let mut song = String::new();
        for pair in query.split('&') {
            if let Some((k, v)) = pair.split_once('=') {
                if k == "mount" {
                    mount = url_decode(v);
                } else if k == "song" {
                    song = url_decode(v);
                }
            }
        }

        let path = normalize_mount(&mount);
        let mp_opt = self.mounts.read().unwrap().get(&path).cloned();
        if let Some(mp_arc) = mp_opt {
            mp_arc.write().unwrap().stream_title = song;
            sock.write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK")
                .await?;
        } else {
            sock.write_all(b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n")
                .await?;
        }
        Ok(())
    }
}

async fn read_bounded_line<R: AsyncBufReadExt + Unpin>(
    reader: &mut R,
    max_bytes: usize,
) -> std::io::Result<Option<String>> {
    let mut buf = Vec::new();
    let n = reader
        .take((max_bytes + 1) as u64)
        .read_until(b'\n', &mut buf)
        .await?;
    if n == 0 {
        return Ok(None);
    }
    if buf.len() > max_bytes || (buf.len() == max_bytes && !buf.ends_with(b"\n")) {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidData,
            "Header or request line exceeds maximum length",
        ));
    }
    Ok(Some(String::from_utf8_lossy(&buf).into_owned()))
}

fn escape_prom_label(input: &str) -> String {
    input.replace('\\', "\\\\").replace('"', "\\\"")
}

fn normalize_mount(mount: &str) -> String {
    if mount.starts_with('/') {
        mount.to_string()
    } else {
        format!("/{}", mount)
    }
}

fn check_basic_auth(auth_header: Option<&String>, expected_password: &str) -> bool {
    let Some(header) = auth_header else {
        return false;
    };
    let Some(b64) = header.strip_prefix("Basic ") else {
        return false;
    };
    let Ok(decoded) = BASE64.decode(b64.trim()) else {
        return false;
    };
    let Ok(creds) = String::from_utf8(decoded) else {
        return false;
    };
    let Some((_, pass)) = creds.split_once(':') else {
        return false;
    };
    crate::security::verify_password(pass, expected_password)
}

fn url_decode(input: &str) -> String {
    let mut out = Vec::with_capacity(input.len());
    let bytes = input.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'+' {
            out.push(b' ');
            i += 1;
        } else if bytes[i] == b'%' && i + 2 < bytes.len() {
            if let Ok(hex) = std::str::from_utf8(&bytes[i + 1..i + 3]) {
                if let Ok(val) = u8::from_str_radix(hex, 16) {
                    out.push(val);
                    i += 3;
                    continue;
                }
            }
            out.push(bytes[i]);
            i += 1;
        } else {
            out.push(bytes[i]);
            i += 1;
        }
    }
    String::from_utf8_lossy(&out).into_owned()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::security::hash_password;

    #[test]
    fn test_check_basic_auth_supports_pbkdf2_and_rejects_wrong() {
        let hashed = hash_password("secret-dj-pass");
        let valid_header = format!("Basic {}", BASE64.encode("source:secret-dj-pass"));
        let wrong_header = format!("Basic {}", BASE64.encode("source:wrong-pass"));

        assert!(check_basic_auth(Some(&valid_header), &hashed));
        assert!(!check_basic_auth(Some(&wrong_header), &hashed));
        assert!(!check_basic_auth(None, &hashed));
    }

    #[tokio::test]
    async fn test_read_bounded_line_rejects_oversized_lines() {
        let ok_data = b"GET /stream HTTP/1.1\r\n";
        let mut ok_reader = BufReader::new(&ok_data[..]);
        let line = read_bounded_line(&mut ok_reader, 64).await.unwrap();
        assert_eq!(line.as_deref(), Some("GET /stream HTTP/1.1\r\n"));

        let huge_data = [b'A'; 128];
        let mut bad_reader = BufReader::new(&huge_data[..]);
        let err = read_bounded_line(&mut bad_reader, 64).await.unwrap_err();
        assert_eq!(err.kind(), std::io::ErrorKind::InvalidData);
    }

    #[test]
    fn test_dead_air_detection_and_recovery() {
        let mut mp = MountPoint::new("/deadair".to_string(), "pw".to_string(), true);
        mp.bit_rate_kbps = 128;
        mp.dead_air_detection_enabled = true;
        mp.dead_air_timeout_seconds = 1;

        let silent = vec![0u8; 20_000];
        let ev = mp.process_audio_chunk(&silent);
        assert_eq!(ev, Some(DeadAirEvent::Detected(1)));
        assert!(mp.is_dead_air);

        let active = vec![0xAAu8; 20_000];
        let ev2 = mp.process_audio_chunk(&active);
        assert_eq!(ev2, Some(DeadAirEvent::Recovered));
        assert!(!mp.is_dead_air);
    }

    #[test]
    fn test_remove_mount_and_prometheus_metrics() {
        let srv = AudioStreamServer::new("pw".to_string(), "admin".to_string(), vec![]);
        srv.ensure_mount("/lofi", "pw", true);
        let metrics = srv.render_prometheus_metrics();
        assert!(metrics.contains("rtsas_server_uptime_seconds"));
        assert!(metrics.contains("rtsas_stream_online{mount=\"/lofi\"} 0"));
        assert!(metrics.contains("rtsas_stream_dead_air{mount=\"/lofi\"} 0"));

        assert!(srv.remove_mount("/lofi"));
        assert!(!srv.remove_mount("/lofi"));
        assert!(srv.get_mount_status(Uuid::new_v4(), "/lofi").is_none());
    }

    #[test]
    fn test_grace_period_and_dead_air_status_messages() {
        let srv = AudioStreamServer::new("pw".to_string(), "admin".to_string(), vec![]);
        let id = Uuid::new_v4();
        srv.ensure_mount("/status", "pw", true);

        assert_eq!(
            srv.get_mount_status(id, "/status").unwrap().status_message,
            "Waiting for source"
        );

        {
            let mounts = srv.mounts.read().unwrap();
            let mut mp = mounts.get("/status").unwrap().write().unwrap();
            mp.is_live = true;
        }
        assert_eq!(
            srv.get_mount_status(id, "/status").unwrap().status_message,
            "Online (Local Rust Server)"
        );

        {
            let mounts = srv.mounts.read().unwrap();
            let mut mp = mounts.get("/status").unwrap().write().unwrap();
            mp.is_dead_air = true;
        }
        assert_eq!(
            srv.get_mount_status(id, "/status").unwrap().status_message,
            "Dead Air Detected"
        );

        {
            let mounts = srv.mounts.read().unwrap();
            let mut mp = mounts.get("/status").unwrap().write().unwrap();
            mp.is_dead_air = false;
            mp.is_live = false;
            mp.is_in_grace_period = true;
        }
        assert_eq!(
            srv.get_mount_status(id, "/status").unwrap().status_message,
            "Grace Period (Reconnecting)"
        );
    }
}
