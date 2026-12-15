use crate::audio_format::{normalize_audio_format, parse_bitrate_string};
use crate::icy::{create_empty_metadata_frame, create_metadata_frame, DEFAULT_META_INTERVAL};
use crate::models::{ListenerInfo, StreamStatus};
use base64::{engine::general_purpose::STANDARD as BASE64, Engine as _};
use bytes::Bytes;
use chrono::{DateTime, Utc};
use std::collections::{HashMap, HashSet};
use std::net::SocketAddr;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, RwLock};
use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::broadcast;
use tracing::{info, warn};
use uuid::Uuid;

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
}

pub struct AudioStreamServer {
    pub mounts: RwLock<HashMap<String, Arc<RwLock<MountPoint>>>>,
    pub default_source_password: RwLock<String>,
    pub admin_password: RwLock<String>,
    pub trusted_proxies: RwLock<HashSet<String>>,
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
            next_listener_id: AtomicU64::new(1),
        })
    }

    pub fn ensure_mount(&self, mount_path: &str, password: &str, enabled: bool) {
        let path = normalize_mount(mount_path);
        let mut mounts = self.mounts.write().unwrap();
        if let Some(existing) = mounts.get(&path) {
            let mut mp = existing.write().unwrap();
            mp.source_password = password.to_string();
            mp.enabled = enabled;
        } else {
            mounts.insert(
                path.clone(),
                Arc::new(RwLock::new(MountPoint::new(
                    path,
                    password.to_string(),
                    enabled,
                ))),
            );
        }
    }

    pub fn get_mount_status(&self, channel_id: Uuid, mount_path: &str) -> Option<StreamStatus> {
        let path = normalize_mount(mount_path);
        let mounts = self.mounts.read().unwrap();
        let mp_arc = mounts.get(&path)?;
        let mp = mp_arc.read().unwrap();
        let current_listeners = mp.listeners.len() as i32;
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
            status_message: if mp.is_live {
                "Online (Local Rust Server)".to_string()
            } else {
                "Waiting for source".to_string()
            },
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
        let mut request_line = String::new();
        if reader.read_line(&mut request_line).await? == 0 {
            return Ok(());
        }
        let parts: Vec<&str> = request_line.trim().split_whitespace().collect();
        if parts.len() < 2 {
            return Ok(());
        }
        let method = parts[0].to_ascii_uppercase();
        let raw_path = parts[1];
        let (path_only, query) = raw_path.split_once('?').unwrap_or((raw_path, ""));

        let mut headers = HashMap::new();
        loop {
            let mut line = String::new();
            let n = reader.read_line(&mut line).await?;
            if n == 0 || line == "\r\n" || line == "\n" {
                break;
            }
            if let Some((k, v)) = line.split_once(':') {
                headers.insert(k.trim().to_ascii_lowercase(), v.trim().to_string());
            }
        }

        let client_ip = self.resolve_client_ip(peer, &headers);

        if method == "SOURCE" || method == "PUT" {
            self.handle_source(reader, path_only, &headers, &client_ip)
                .await
        } else if method == "GET" && path_only == "/status-json.xsl" {
            self.handle_status_json(reader.into_inner()).await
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
            mp.is_live = true;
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
                    let _ = tx.send(Bytes::copy_from_slice(&buf[..n]));
                }
                Err(_) => break,
            }
        }

        {
            let mut mp = mp_arc.write().unwrap();
            mp.is_live = false;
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
    pass == expected_password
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
