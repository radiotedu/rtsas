use crate::model::{AppSettings, ListenerInfo, StreamChannel};
use crate::rattle::RattleDecisions;
use crate::security;
use base64::Engine as _;
use chrono::{DateTime, Local};
use serde_json::{json, Value};
use std::collections::{HashMap, VecDeque};
use std::io::{Read, Write};
use std::net::{Shutdown, TcpListener, TcpStream};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::mpsc::{self, RecvTimeoutError, SyncSender, TrySendError};
use std::sync::{Arc, Mutex, RwLock};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

const META_INTERVAL: usize = 8192;
const BURST_LIMIT: usize = 262_144;
const OGG_CAPTURE_LIMIT: usize = 65_536;
const HEADER_LIMIT: usize = 32_768;
const MAX_HEADERS: usize = 64;

#[derive(Clone)]
pub struct StreamingConfig {
    pub port: u16,
    pub default_source_password: String,
    pub admin_password: String,
    pub monitor_password: String,
    pub hostname: String,
    pub public_protocol: String,
    pub admin_user: String,
    pub max_listeners_per_mount: i32,
    pub trusted_proxies: Vec<String>,
    pub channels: Vec<StreamChannel>,
}

impl StreamingConfig {
    pub fn from_settings(settings: &AppSettings) -> Self {
        Self {
            port: settings.streaming_server_port,
            default_source_password: settings.default_source_password.clone(),
            admin_password: settings.master_admin_password.clone(),
            monitor_password: settings.default_password.clone(),
            hostname: if settings.public_domain.trim().is_empty() {
                "stream.radiotedu.com".into()
            } else {
                settings.public_domain.trim().to_string()
            },
            public_protocol: if settings.public_protocol.trim().is_empty() {
                "https".into()
            } else {
                settings.public_protocol.trim().to_string()
            },
            admin_user: "radiotedu".into(),
            max_listeners_per_mount: settings.max_listeners_per_mount,
            trusted_proxies: settings.trusted_proxies.clone(),
            channels: settings.channels.clone(),
        }
    }
}

struct StreamingShared {
    config: RwLock<StreamingConfig>,
    mounts: Mutex<HashMap<String, Arc<Mount>>>,
    rattle: Arc<RattleDecisions>,
    stop: AtomicBool,
    started_at: DateTime<Local>,
}

impl StreamingShared {
    fn ensure_mount(&self, raw_path: &str, password: &str, enabled: bool) -> Result<Arc<Mount>, String> {
        let path = normalize_mount(&self.rattle, raw_path)?;
        let key = path.to_ascii_lowercase();
        let mut mounts = self.mounts.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(mount) = mounts.get(&key) {
            mount.set_password(password);
            mount.set_enabled(enabled);
            return Ok(mount.clone());
        }
        let mount = Arc::new(Mount::new(path, password, enabled, self.rattle.clone()));
        mounts.insert(key, mount.clone());
        Ok(mount)
    }

    fn get_mount(&self, raw_path: &str) -> Option<Arc<Mount>> {
        let path = normalize_mount(&self.rattle, raw_path).ok()?;
        let key = path.to_ascii_lowercase();
        let mounts = self.mounts.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(mount) = mounts.get(&key) {
            return Some(mount.clone());
        }
        for extension in [".mp3", ".ogg", ".opus", ".aac", ".flac", ".wav"] {
            if let Some(stripped) = key.strip_suffix(extension) {
                if let Some(mount) = mounts.get(stripped) {
                    return Some(mount.clone());
                }
            }
            for (mount_key, mount) in mounts.iter() {
                if let Some(stripped) = mount_key.strip_suffix(extension) {
                    if stripped == key {
                        return Some(mount.clone());
                    }
                }
            }
        }
        None
    }

    fn online_mounts(&self) -> Vec<Arc<Mount>> {
        let mounts = self.mounts.lock().unwrap_or_else(|e| e.into_inner());
        mounts.values().filter(|mount| mount.is_online()).cloned().collect()
    }

    fn all_mounts(&self) -> Vec<Arc<Mount>> {
        self.mounts
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .values()
            .cloned()
            .collect()
    }

    fn stop_all(&self) {
        for mount in self.all_mounts() {
            mount.stop_all();
        }
    }
}

pub struct StreamingServer {
    stop: Arc<AtomicBool>,
    thread: Option<JoinHandle<()>>,
    shared: Arc<StreamingShared>,
    pub port: u16,
}

impl StreamingServer {
    pub fn start(
        port: u16,
        config: StreamingConfig,
        rattle: Arc<RattleDecisions>,
    ) -> Result<Self, String> {
        let listener = TcpListener::bind(("0.0.0.0", port))
            .map_err(|e| format!("Streaming server bind on port {port} failed: {e}"))?;
        let actual_port = listener.local_addr().map(|a| a.port()).unwrap_or(port);
        listener
            .set_nonblocking(true)
            .map_err(|e| format!("Streaming listener setup failed: {e}"))?;
        let shared = Arc::new(StreamingShared {
            config: RwLock::new(config.clone()),
            mounts: Mutex::new(HashMap::new()),
            rattle,
            stop: AtomicBool::new(false),
            started_at: Local::now(),
        });
        for channel in &config.channels {
            let password = if channel.use_default_password {
                config.default_source_password.clone()
            } else {
                channel.custom_password.clone()
            };
            let _ = shared.ensure_mount(&channel.mount_path, &password, channel.enabled);
        }
        let stop = Arc::new(AtomicBool::new(false));
        let stop_thread = stop.clone();
        let shared_thread = shared.clone();
        let thread = thread::Builder::new()
            .name("streaming-server".into())
            .spawn(move || {
                while !stop_thread.load(Ordering::SeqCst) {
                    match listener.accept() {
                        Ok((stream, peer)) => {
                            let _ = stream.set_nonblocking(false);
                            let _ = stream.set_nodelay(true);
                            let handler_shared = shared_thread.clone();
                            let _ = thread::Builder::new()
                                .name("streaming-connection".into())
                                .spawn(move || handle_connection(stream, peer, handler_shared));
                        }
                        Err(error) if error.kind() == std::io::ErrorKind::WouldBlock => {
                            thread::sleep(Duration::from_millis(50));
                        }
                        Err(_) => thread::sleep(Duration::from_millis(100)),
                    }
                }
            })
            .map_err(|e| format!("Streaming thread failed: {e}"))?;
        Ok(Self {
            stop,
            thread: Some(thread),
            shared,
            port: actual_port,
        })
    }

    pub fn update_config(&self, config: StreamingConfig) {
        *self.shared.config.write().unwrap_or_else(|e| e.into_inner()) = config.clone();
        for channel in &config.channels {
            let password = if channel.use_default_password {
                config.default_source_password.clone()
            } else {
                channel.custom_password.clone()
            };
            let _ = self
                .shared
                .ensure_mount(&channel.mount_path, &password, channel.enabled);
        }
        let configured: Vec<String> = config
            .channels
            .iter()
            .filter_map(|channel| normalize_mount(&self.shared.rattle, &channel.mount_path).ok())
            .map(|path| path.to_ascii_lowercase())
            .collect();
        let mut removed = Vec::new();
        {
            let mut mounts = self.shared.mounts.lock().unwrap_or_else(|e| e.into_inner());
            let keys: Vec<String> = mounts.keys().cloned().collect();
            for key in keys {
                if !configured.iter().any(|path| path == &key) {
                    if let Some(mount) = mounts.remove(&key) {
                        removed.push(mount);
                    }
                }
            }
        }
        for mount in removed {
            mount.stop_all();
        }
    }

    pub fn stop(&mut self) {
        self.stop.store(true, Ordering::SeqCst);
        self.shared.stop.store(true, Ordering::SeqCst);
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
        self.shared.stop_all();
    }
}

impl Drop for StreamingServer {
    fn drop(&mut self) {
        self.stop();
    }
}

struct Mount {
    path: String,
    rattle: Arc<RattleDecisions>,
    password: Mutex<String>,
    enabled: AtomicBool,
    state: Mutex<MountState>,
    total_bytes_sent: AtomicU64,
}

struct MountState {
    online: bool,
    source_id: u64,
    next_source_id: u64,
    source_connected_at: Option<DateTime<Local>>,
    content_type: String,
    is_ogg: bool,
    stream_name: String,
    stream_genre: String,
    stream_description: String,
    title: String,
    bitrate: i32,
    sample_rate: i32,
    channels: i32,
    audio_info: String,
    burst: VecDeque<u8>,
    ogg_capture: Vec<u8>,
    ogg_headers: Option<Vec<u8>>,
    metadata_frame: Vec<u8>,
    metadata_version: u64,
    listeners: HashMap<u64, Arc<ListenerHandle>>,
    next_listener_id: u64,
    peak_listeners: i32,
}

struct ListenerHandle {
    id: u64,
    ip_address: String,
    user_agent: String,
    connected_at: Instant,
    supports_icy: bool,
    sender: SyncSender<Vec<u8>>,
    stream: TcpStream,
    stop: AtomicBool,
    bytes_sent: AtomicU64,
}

impl Mount {
    fn new(
        path: String,
        password: &str,
        enabled: bool,
        rattle: Arc<RattleDecisions>,
    ) -> Self {
        let title = "RadioTEDU Live Broadcast".to_string();
        let frame = rattle.create_icy_frame(&title, "");
        Self {
            path,
            rattle,
            password: Mutex::new(password.to_string()),
            enabled: AtomicBool::new(enabled),
            total_bytes_sent: AtomicU64::new(0),
            state: Mutex::new(MountState {
                online: false,
                source_id: 0,
                next_source_id: 1,
                source_connected_at: None,
                content_type: "audio/mpeg".into(),
                is_ogg: false,
                stream_name: "RadioTEDU Station".into(),
                stream_genre: "Various".into(),
                stream_description: "High Quality Live Audio Stream".into(),
                title,
                bitrate: 320,
                sample_rate: 44100,
                channels: 2,
                audio_info: String::new(),
                burst: VecDeque::new(),
                ogg_capture: Vec::new(),
                ogg_headers: None,
                metadata_frame: frame,
                metadata_version: 1,
                listeners: HashMap::new(),
                next_listener_id: 1,
                peak_listeners: 0,
            }),
        }
    }

    fn set_password(&self, password: &str) {
        *self.password.lock().unwrap_or_else(|e| e.into_inner()) = password.to_string();
    }

    fn set_enabled(&self, enabled: bool) {
        self.enabled.store(enabled, Ordering::SeqCst);
    }

    fn password(&self) -> String {
        self.password.lock().unwrap_or_else(|e| e.into_inner()).clone()
    }

    fn is_online(&self) -> bool {
        self.state.lock().unwrap_or_else(|e| e.into_inner()).online
    }

    fn is_ogg(&self) -> bool {
        self.state.lock().unwrap_or_else(|e| e.into_inner()).is_ogg
    }

    fn listener_count(&self) -> i32 {
        self.state
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .listeners
            .len() as i32
    }

    fn header_info(&self) -> (String, String, String, i32, String) {
        let state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        (
            state.content_type.clone(),
            state.stream_name.clone(),
            state.stream_genre.clone(),
            state.bitrate,
            state.stream_description.clone(),
        )
    }

    fn metadata(&self) -> (u64, Vec<u8>) {
        let state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        (state.metadata_version, state.metadata_frame.clone())
    }

    #[allow(clippy::too_many_arguments)]
    fn begin_source(
        &self,
        content_type: String,
        is_ogg: bool,
        bitrate: i32,
        sample_rate: i32,
        channels: i32,
        stream_name: String,
        stream_genre: String,
        stream_description: String,
        audio_info: String,
    ) -> (u64, Vec<Arc<ListenerHandle>>) {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state.next_source_id = state.next_source_id.wrapping_add(1).max(1);
        let source_id = state.next_source_id;
        state.source_id = source_id;
        state.online = true;
        state.source_connected_at = Some(Local::now());
        state.content_type = content_type;
        state.is_ogg = is_ogg;
        state.bitrate = bitrate;
        state.sample_rate = sample_rate;
        state.channels = channels;
        state.audio_info = audio_info;
        if !stream_name.is_empty() {
            state.stream_name = stream_name;
        }
        if !stream_genre.is_empty() {
            state.stream_genre = stream_genre;
        }
        if !stream_description.is_empty() {
            state.stream_description = stream_description;
        }
        state.burst.clear();
        state.ogg_capture.clear();
        state.ogg_headers = None;
        let frame = self.rattle.create_icy_frame(&state.title, "");
        state.metadata_frame = frame;
        state.metadata_version = state.metadata_version.wrapping_add(1).max(1);
        let old = std::mem::take(&mut state.listeners);
        (source_id, old.into_values().collect())
    }

    fn end_source(&self, source_id: u64) -> Vec<Arc<ListenerHandle>> {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        if state.online && state.source_id == source_id {
            state.online = false;
            state.source_connected_at = None;
            return std::mem::take(&mut state.listeners).into_values().collect();
        }
        Vec::new()
    }

    fn publish(&self, source_id: u64, chunk: Vec<u8>) -> bool {
        let mut failed = Vec::new();
        {
            let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
            if !state.online || state.source_id != source_id {
                return false;
            }
            for byte in &chunk {
                state.burst.push_back(*byte);
            }
            while state.burst.len() > BURST_LIMIT {
                state.burst.pop_front();
            }
            if state.is_ogg && state.ogg_headers.is_none() {
                state.ogg_capture.extend_from_slice(&chunk);
                if let Some(length) = ogg_header_length(&state.ogg_capture) {
                    state.ogg_headers = Some(state.ogg_capture[..length.min(state.ogg_capture.len())].to_vec());
                    state.ogg_capture.clear();
                } else if state.ogg_capture.len() > OGG_CAPTURE_LIMIT {
                    state.ogg_headers = Some(state.ogg_capture.clone());
                    state.ogg_capture.clear();
                }
            }
            let mut remove_ids = Vec::new();
            for (id, listener) in state.listeners.iter() {
                match listener.sender.try_send(chunk.clone()) {
                    Ok(()) => {}
                    Err(TrySendError::Full(_)) | Err(TrySendError::Disconnected(_)) => {
                        remove_ids.push(*id);
                    }
                }
            }
            for id in remove_ids {
                if let Some(listener) = state.listeners.remove(&id) {
                    failed.push(listener);
                }
            }
        }
        for listener in failed {
            listener.stop.store(true, Ordering::SeqCst);
            let _ = listener.stream.shutdown(Shutdown::Both);
        }
        true
    }

    fn register_listener(
        self: &Arc<Self>,
        ip_address: &str,
        user_agent: &str,
        supports_icy: bool,
        stream: TcpStream,
        max_listeners: i32,
    ) -> Option<Arc<ListenerHandle>> {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        if !state.online {
            return None;
        }
        if max_listeners > 0 && state.listeners.len() >= max_listeners as usize {
            return None;
        }
        let (sender, receiver) = mpsc::sync_channel::<Vec<u8>>(32);
        let mut initial = Vec::new();
        if let Some(headers) = &state.ogg_headers {
            initial.extend_from_slice(headers);
        }
        initial.extend(state.burst.iter().copied());
        if !initial.is_empty() {
            let _ = sender.try_send(initial);
        }
        let id = state.next_listener_id;
        state.next_listener_id = state.next_listener_id.wrapping_add(1);
        let handle = Arc::new(ListenerHandle {
            id,
            ip_address: ip_address.to_string(),
            user_agent: user_agent.to_string(),
            connected_at: Instant::now(),
            supports_icy,
            sender,
            stream,
            stop: AtomicBool::new(false),
            bytes_sent: AtomicU64::new(0),
        });
        state.listeners.insert(id, handle.clone());
        state.peak_listeners = state.peak_listeners.max(state.listeners.len() as i32);
        drop(state);
        let mount = self.clone();
        let handle_for_writer = handle.clone();
        let _ = thread::Builder::new()
            .name(format!("stream-writer-{id}"))
            .spawn(move || listener_writer(mount, handle_for_writer, receiver));
        Some(handle)
    }

    fn remove_listener(&self, id: u64) {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state.listeners.remove(&id);
    }

    fn kick(&self, id: u64) -> bool {
        let listener = {
            let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
            state.listeners.remove(&id)
        };
        if let Some(listener) = listener {
            listener.stop.store(true, Ordering::SeqCst);
            let _ = listener.stream.shutdown(Shutdown::Both);
            true
        } else {
            false
        }
    }

    fn stop_all(&self) {
        let listeners = {
            let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
            state.online = false;
            state.source_connected_at = None;
            state.source_id = 0;
            std::mem::take(&mut state.listeners).into_values().collect::<Vec<_>>()
        };
        for listener in listeners {
            listener.stop.store(true, Ordering::SeqCst);
            let _ = listener.stream.shutdown(Shutdown::Both);
        }
    }

    fn update_title(&self, song: &str) {
        let sanitized = self.rattle.sanitize_header(song, 512);
        if sanitized.trim().is_empty() {
            return;
        }
        let frame = self.rattle.create_icy_frame(&sanitized, "");
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state.title = sanitized;
        state.metadata_frame = frame;
        state.metadata_version = state.metadata_version.wrapping_add(1).max(1);
    }

    fn listeners_info(&self) -> Vec<ListenerInfo> {
        let handles: Vec<Arc<ListenerHandle>> = {
            let state = self.state.lock().unwrap_or_else(|e| e.into_inner());
            state.listeners.values().cloned().collect()
        };
        let mut listeners: Vec<ListenerInfo> = handles
            .iter()
            .map(|listener| ListenerInfo {
                id: listener.id as i64,
                ip_address: listener.ip_address.clone(),
                user_agent: listener.user_agent.clone(),
                connected_seconds: listener.connected_at.elapsed().as_secs().min(i32::MAX as u64) as i32,
                bytes_sent: listener.bytes_sent.load(Ordering::SeqCst) as i64,
                location: self.rattle.ip_location(&listener.ip_address),
            })
            .collect();
        listeners.sort_by_key(|listener| listener.id);
        listeners
    }

    fn json_source(&self, config: &StreamingConfig) -> Value {
        let state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        json!({
            "listenurl": format!("{}://{}{}", config.public_protocol, config.hostname, self.path),
            "mount": self.path,
            "listeners": state.listeners.len() as i64,
            "listener_peak": state.peak_listeners as i64,
            "max_listeners": config.max_listeners_per_mount,
            "bitrate": state.bitrate,
            "audio_info": state.audio_info,
            "title": state.title,
            "genre": state.stream_genre,
            "server_name": state.stream_name,
            "server_description": state.stream_description,
            "server_type": state.content_type,
            "stream_start": state.source_connected_at.map(|t| t.format("%Y-%m-%dT%H:%M:%S").to_string()).unwrap_or_default(),
            "total_bytes": self.total_bytes_sent.load(Ordering::SeqCst) as i64,
        })
    }

    fn xml_source(&self, config: &StreamingConfig) -> String {
        let state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        format!(
            "  <source mount=\"{}\">\n    <listeners>{}</listeners>\n    <listener_peak>{}</listener_peak>\n    <max_listeners>{}</max_listeners>\n    <bitrate>{}</bitrate>\n    <audio_info>{}</audio_info>\n    <title>{}</title>\n    <genre>{}</genre>\n    <server_name>{}</server_name>\n    <server_description>{}</server_description>\n    <server_type>{}</server_type>\n  </source>\n",
            xml_escape(&self.path),
            state.listeners.len(),
            state.peak_listeners,
            config.max_listeners_per_mount,
            state.bitrate,
            xml_escape(&state.audio_info),
            xml_escape(&state.title),
            xml_escape(&state.stream_genre),
            xml_escape(&state.stream_name),
            xml_escape(&state.stream_description),
            xml_escape(&state.content_type)
        )
    }

}

fn listener_writer(mount: Arc<Mount>, listener: Arc<ListenerHandle>, receiver: mpsc::Receiver<Vec<u8>>) {
    let mut stream = match listener.stream.try_clone() {
        Ok(stream) => stream,
        Err(_) => {
            mount.remove_listener(listener.id);
            return;
        }
    };
    let mut bytes_until_metadata = META_INTERVAL;
    let mut last_metadata_version = u64::MAX;
    loop {
        if listener.stop.load(Ordering::SeqCst) {
            break;
        }
        match receiver.recv_timeout(Duration::from_millis(500)) {
            Ok(chunk) => {
                let mut offset = 0usize;
                while offset < chunk.len() {
                    if listener.stop.load(Ordering::SeqCst) {
                        break;
                    }
                    if listener.supports_icy {
                        let take = (chunk.len() - offset).min(bytes_until_metadata);
                        if stream.write_all(&chunk[offset..offset + take]).is_err() {
                            offset = chunk.len();
                            break;
                        }
                        listener.bytes_sent.fetch_add(take as u64, Ordering::SeqCst);
                        mount.total_bytes_sent.fetch_add(take as u64, Ordering::SeqCst);
                        offset += take;
                        bytes_until_metadata -= take;
                        if bytes_until_metadata == 0 {
                            let (version, frame) = mount.metadata();
                            if version != last_metadata_version {
                                if stream.write_all(&frame).is_err() {
                                    offset = chunk.len();
                                    break;
                                }
                                listener.bytes_sent.fetch_add(frame.len() as u64, Ordering::SeqCst);
                                mount.total_bytes_sent.fetch_add(frame.len() as u64, Ordering::SeqCst);
                                last_metadata_version = version;
                            }
                            bytes_until_metadata = META_INTERVAL;
                        }
                    } else {
                        if stream.write_all(&chunk[offset..]).is_err() {
                            break;
                        }
                        listener.bytes_sent.fetch_add((chunk.len() - offset) as u64, Ordering::SeqCst);
                        mount.total_bytes_sent.fetch_add((chunk.len() - offset) as u64, Ordering::SeqCst);
                        break;
                    }
                }
            }
            Err(RecvTimeoutError::Timeout) => continue,
            Err(RecvTimeoutError::Disconnected) => break,
        }
    }
    let _ = stream.shutdown(Shutdown::Both);
    mount.remove_listener(listener.id);
}

fn handle_connection(mut stream: TcpStream, peer: std::net::SocketAddr, shared: Arc<StreamingShared>) {
    let request = match read_request(&mut stream) {
        Ok(request) => request,
        Err((status, message)) => {
            let _ = send_text(&mut stream, status, message, false, &[]);
            return;
        }
    };
    let method = request.method.to_ascii_uppercase();
    if method == "OPTIONS" {
        let _ = send_text(&mut stream, 204, "", true, &["Access-Control-Allow-Headers: Content-Type, Authorization, Icy-MetaData"]);
        return;
    }
    if method == "SOURCE" || method == "PUT" {
        handle_source(&mut stream, peer, shared, request);
        return;
    }
    let lower_path = request.path.to_ascii_lowercase();
    if lower_path == "/status-json.xsl" || lower_path == "/stats.json" {
        let _ = send_json(&mut stream, 200, &stats_json(&shared));
        return;
    }
    if lower_path == "/admin/stats.xml" || lower_path == "/stats" || lower_path == "/stats.xml" {
        let _ = send_xml(&mut stream, 200, &stats_xml(&shared));
        return;
    }
    if lower_path.starts_with("/admin/metadata") {
        handle_metadata(&mut stream, &shared, &request);
        return;
    }
    if lower_path.starts_with("/admin/listclients") {
        handle_listclients(&mut stream, &shared, &request);
        return;
    }
    if lower_path.starts_with("/admin/killclient") {
        handle_killclient(&mut stream, &shared, &request);
        return;
    }
    if method == "GET" || method == "HEAD" {
        handle_listener(&mut stream, peer, shared, request);
        return;
    }
    let _ = send_text(&mut stream, 404, "404 Endpoint Not Found\r\n", false, &[]);
}

fn handle_source(
    stream: &mut TcpStream,
    peer: std::net::SocketAddr,
    shared: Arc<StreamingShared>,
    request: StreamRequest,
) {
    let config = shared.config.read().unwrap_or_else(|e| e.into_inner()).clone();
    let Ok(mount) = shared.ensure_mount(&request.path, &config.default_source_password, true) else {
        let _ = send_text(stream, 400, "Invalid mount path\r\n", false, &[]);
        return;
    };
    let target = {
        let password = mount.password();
        if password.is_empty() {
            config.default_source_password.clone()
        } else {
            password
        }
    };
    if !source_authorized(&request.headers, &target, &config) {
        let _ = send_text(stream, 401, "401 Unauthorized: Invalid Source Password\r\n", false, &["WWW-Authenticate: Basic realm=\"RTSAS Source\""]);
        return;
    }
    let user_agent = request.headers.get("user-agent").cloned().unwrap_or_else(|| "Encoder".into());
    let xff = request.headers.get("x-forwarded-for").cloned().unwrap_or_default();
    let xrip = request.headers.get("x-real-ip").cloned().unwrap_or_default();
    let peer_ip = peer.ip().to_string();
    let trusted = config.trusted_proxies.join(",");
    let (_, resolved_ip, _, _) = shared.rattle.listener_decision(&peer_ip, &trusted, &xff, &xrip, &user_agent, false, 0, 0);
    let raw_content_type = request.headers.get("content-type").cloned().unwrap_or_default();
    let content_type = if raw_content_type.trim().is_empty() {
        detect_content_type(&request.path)
    } else {
        shared.rattle.sanitize_header(&raw_content_type, 200)
    };
    let content_type = if content_type.trim().is_empty() {
        detect_content_type(&request.path)
    } else {
        content_type
    };
    let lower_type = content_type.to_ascii_lowercase();
    let lower_path = request.path.to_ascii_lowercase();
    let is_ogg = lower_type.contains("ogg")
        || lower_type.contains("opus")
        || lower_type.contains("vorbis")
        || lower_path.ends_with(".ogg")
        || lower_path.ends_with(".opus");
    let audio_info = request
        .headers
        .get("ice-audio-info")
        .or_else(|| request.headers.get("icy-audio-info"))
        .cloned()
        .unwrap_or_default();
    let (info_bitrate, sample_rate, channels) = shared.rattle.parse_audio_info(&audio_info);
    let mut bitrate = request
        .headers
        .get("ice-bitrate")
        .or_else(|| request.headers.get("icy-br"))
        .map(|value| shared.rattle.parse_bitrate(value))
        .unwrap_or(0);
    if bitrate <= 0 {
        bitrate = info_bitrate;
    }
    if bitrate <= 0 {
        bitrate = 320;
    }
    let name = request
        .headers
        .get("ice-name")
        .or_else(|| request.headers.get("icy-name"))
        .map(|value| shared.rattle.sanitize_header(value, 200))
        .unwrap_or_default();
    let genre = request
        .headers
        .get("ice-genre")
        .or_else(|| request.headers.get("icy-genre"))
        .map(|value| shared.rattle.sanitize_header(value, 120))
        .unwrap_or_default();
    let description = request
        .headers
        .get("ice-description")
        .map(|value| shared.rattle.sanitize_header(value, 400))
        .unwrap_or_default();
    let (source_id, old_listeners) = mount.begin_source(
        content_type,
        is_ogg,
        bitrate,
        sample_rate,
        channels,
        name,
        genre,
        description,
        audio_info,
    );
    for listener in old_listeners {
        listener.stop.store(true, Ordering::SeqCst);
        let _ = listener.stream.shutdown(Shutdown::Both);
    }
    if request
        .headers
        .get("expect")
        .map(|value| value.to_ascii_lowercase().contains("100-continue"))
        .unwrap_or(false)
    {
        let _ = stream.write_all(b"HTTP/1.1 100 Continue\r\n\r\n");
    }
    if stream
        .write_all(b"HTTP/1.0 200 OK\r\nServer: RTSAS-Rattle/1.0\r\nConnection: Keep-Alive\r\n\r\n")
        .is_err()
    {
        let old = mount.end_source(source_id);
        for listener in old {
            listener.stop.store(true, Ordering::SeqCst);
            let _ = listener.stream.shutdown(Shutdown::Both);
        }
        return;
    }
    let _ = stream.set_read_timeout(None);
    if !request.leftover.is_empty() {
        mount.publish(source_id, request.leftover);
    }
    let mut buffer = [0u8; 16_384];
    loop {
        if shared.stop.load(Ordering::SeqCst) {
            break;
        }
        match stream.read(&mut buffer) {
            Ok(0) => break,
            Ok(count) => {
                if !mount.publish(source_id, buffer[..count].to_vec()) {
                    break;
                }
            }
            Err(_) => break,
        }
    }
    let old = mount.end_source(source_id);
    for listener in old {
        listener.stop.store(true, Ordering::SeqCst);
        let _ = listener.stream.shutdown(Shutdown::Both);
    }
    let _ = resolved_ip;
}

fn handle_listener(
    stream: &mut TcpStream,
    peer: std::net::SocketAddr,
    shared: Arc<StreamingShared>,
    request: StreamRequest,
) {
    let config = shared.config.read().unwrap_or_else(|e| e.into_inner()).clone();
    let Some(mount) = shared.get_mount(&request.path) else {
        let _ = send_text(stream, 404, "404 Mount Offline or Not Found\r\n", false, &[]);
        return;
    };
    if !mount.is_online() {
        let _ = send_text(stream, 404, "404 Mount Offline or Not Found\r\n", false, &[]);
        return;
    }
    let user_agent = request.headers.get("user-agent").cloned().unwrap_or_else(|| "Generic Audio Player".into());
    let xff = request.headers.get("x-forwarded-for").cloned().unwrap_or_default();
    let xrip = request.headers.get("x-real-ip").cloned().unwrap_or_default();
    let trusted = config.trusted_proxies.join(",");
    let peer_ip = peer.ip().to_string();
    let is_head = request.method.eq_ignore_ascii_case("HEAD");
    let (decision, resolved_ip, _location, reason) = shared.rattle.listener_decision(
        &peer_ip,
        &trusted,
        &xff,
        &xrip,
        &user_agent,
        is_head,
        mount.listener_count(),
        config.max_listeners_per_mount,
    );
    if decision == "reject" {
        let message = if reason.trim().is_empty() {
            "Listener limit reached for this mount\r\n"
        } else {
            reason.as_str()
        };
        let _ = send_text(stream, 503, message, true, &["Retry-After: 5"]);
        return;
    }
    let supports_icy = !mount.is_ogg()
        && request
            .headers
            .get("icy-metadata")
            .map(|value| value.trim() == "1")
            .unwrap_or(false);
    if write_listener_headers(stream, &mount, supports_icy).is_err() {
        return;
    }
    if decision == "probe" || is_head {
        return;
    }
    let Ok(stream_clone) = stream.try_clone() else {
        return;
    };
    let Some(_handle) = mount.register_listener(
        &resolved_ip,
        &user_agent,
        supports_icy,
        stream_clone,
        config.max_listeners_per_mount,
    ) else {
        return;
    };
}

fn write_listener_headers(stream: &mut TcpStream, mount: &Mount, supports_icy: bool) -> std::io::Result<()> {
    let (content_type, name, genre, bitrate, description) = mount.header_info();
    let mut headers = String::new();
    headers.push_str("HTTP/1.0 200 OK\r\n");
    headers.push_str(&format!("Content-Type: {content_type}\r\n"));
    headers.push_str("Server: RADIOTEDU Stream Audio Server/1.1.0 (RTSAS Rattle Edition)\r\n");
    headers.push_str("Connection: close\r\nPragma: no-cache\r\nCache-Control: no-cache, no-store, no-transform, must-revalidate, max-age=0\r\nExpires: 0\r\nAccept-Ranges: none\r\nX-Content-Type-Options: nosniff\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, HEAD, OPTIONS\r\nAccess-Control-Expose-Headers: *\r\n");
    headers.push_str(&format!("icy-name: {name}\r\n"));
    headers.push_str(&format!("icy-genre: {genre}\r\n"));
    headers.push_str(&format!("icy-br: {bitrate}\r\n"));
    headers.push_str(&format!("icy-description: {description}\r\n"));
    headers.push_str("icy-pub: 1\r\n");
    if supports_icy {
        headers.push_str(&format!("icy-metaint: {META_INTERVAL}\r\n"));
    }
    headers.push_str("\r\n");
    stream.write_all(headers.as_bytes())
}

fn handle_metadata(stream: &mut TcpStream, shared: &StreamingShared, request: &StreamRequest) {
    if !admin_authorized(&request.headers, &shared.config.read().unwrap_or_else(|e| e.into_inner())) {
        let _ = send_text(stream, 401, "401 Unauthorized: Admin credentials required\r\n", false, &["WWW-Authenticate: Basic realm=\"RTSAS Admin\""]);
        return;
    }
    let mount_path = request.query.get("mount").cloned();
    let song = request.query.get("song").cloned();
    let (Some(mount_path), Some(song)) = (mount_path, song) else {
        let _ = send_text(stream, 400, "Missing mount or song parameter\r\n", false, &[]);
        return;
    };
    let Some(mount) = shared.get_mount(&mount_path) else {
        let _ = send_text(stream, 404, "Mount not found\r\n", false, &[]);
        return;
    };
    mount.update_title(&song);
    let _ = send_text(stream, 200, "Metadata updated successfully\r\n", false, &[]);
}

fn handle_listclients(stream: &mut TcpStream, shared: &StreamingShared, request: &StreamRequest) {
    if !admin_authorized(&request.headers, &shared.config.read().unwrap_or_else(|e| e.into_inner())) {
        let _ = send_text(stream, 401, "401 Unauthorized: Admin credentials required\r\n", false, &["WWW-Authenticate: Basic realm=\"RTSAS Admin\""]);
        return;
    }
    let Some(mount_path) = request.query.get("mount") else {
        let _ = send_text(stream, 404, "Mount not found\r\n", false, &[]);
        return;
    };
    let Some(mount) = shared.get_mount(mount_path) else {
        let _ = send_text(stream, 404, "Mount not found\r\n", false, &[]);
        return;
    };
    let listeners: Vec<Value> = mount
        .listeners_info()
        .iter()
        .map(|listener| {
            let clean = listener.user_agent.trim();
            json!({
                "Id": listener.id,
                "IpAddress": listener.ip_address,
                "UserAgent": listener.user_agent,
                "ConnectedSeconds": listener.connected_seconds,
                "BytesSent": listener.bytes_sent,
                "Location": listener.location,
                "FormattedConnectedTime": listener.formatted_connected_time(),
                "CleanUserAgent": if clean.is_empty() { "Unknown Player" } else { clean },
            })
        })
        .collect();
    let _ = send_json(stream, 200, &Value::Array(listeners));
}

fn handle_killclient(stream: &mut TcpStream, shared: &StreamingShared, request: &StreamRequest) {
    if !admin_authorized(&request.headers, &shared.config.read().unwrap_or_else(|e| e.into_inner())) {
        let _ = send_text(stream, 401, "401 Unauthorized: Admin credentials required\r\n", false, &["WWW-Authenticate: Basic realm=\"RTSAS Admin\""]);
        return;
    }
    let id = request.query.get("id").and_then(|value| value.parse::<i64>().ok());
    if let Some(id) = id {
        for mount in shared.all_mounts() {
            if mount.kick(id as u64) {
                let _ = send_text(stream, 200, "Client disconnected\r\n", false, &[]);
                return;
            }
        }
    }
    let _ = send_text(stream, 404, "Client ID not found\r\n", false, &[]);
}

fn stats_json(shared: &StreamingShared) -> Value {
    let config = shared.config.read().unwrap_or_else(|e| e.into_inner()).clone();
    let sources: Vec<Value> = shared
        .online_mounts()
        .iter()
        .map(|mount| mount.json_source(&config))
        .collect();
    let source = if sources.len() == 1 {
        sources[0].clone()
    } else {
        Value::Array(sources)
    };
    json!({
        "icestats": {
            "admin": format!("{}@{}", config.admin_user, config.hostname),
            "host": config.hostname,
            "location": "RadioTEDU Cloud",
            "server_id": "RTSAS-Rattle/1.0 (Icecast 2.4.4 Compatible)",
            "server_start": shared.started_at.format("%Y-%m-%dT%H:%M:%S").to_string(),
            "source": source,
        }
    })
}

fn stats_xml(shared: &StreamingShared) -> String {
    let config = shared.config.read().unwrap_or_else(|e| e.into_inner()).clone();
    let mut xml = String::new();
    xml.push_str("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<icestats>\n");
    xml.push_str(&format!("  <admin>{}@{}</admin>\n", xml_escape(&config.admin_user), xml_escape(&config.hostname)));
    xml.push_str(&format!("  <host>{}</host>\n", xml_escape(&config.hostname)));
    xml.push_str("  <location>RadioTEDU Cloud</location>\n");
    xml.push_str("  <server_id>RTSAS-Rattle/1.0 (Icecast 2.4.4)</server_id>\n");
    for mount in shared.online_mounts() {
        xml.push_str(&mount.xml_source(&config));
    }
    xml.push_str("</icestats>\n");
    xml
}

fn source_authorized(headers: &HashMap<String, String>, target: &str, config: &StreamingConfig) -> bool {
    if let Some(password) = headers.get("ice-password") {
        if security::fixed_time_eq(password, target) {
            return true;
        }
    }
    let Some(authorization) = headers.get("authorization") else {
        return false;
    };
    let Some(password) = basic_password(authorization) else {
        return false;
    };
    security::fixed_time_eq(&password, target)
        || (!config.admin_password.is_empty() && security::fixed_time_eq(&password, &config.admin_password))
        || (!config.monitor_password.is_empty() && security::fixed_time_eq(&password, &config.monitor_password))
}

fn admin_authorized(headers: &HashMap<String, String>, config: &StreamingConfig) -> bool {
    let Some(authorization) = headers.get("authorization") else {
        return false;
    };
    let Some(password) = basic_password(authorization) else {
        return false;
    };
    (!config.admin_password.is_empty() && security::fixed_time_eq(&password, &config.admin_password))
        || (!config.monitor_password.is_empty() && security::fixed_time_eq(&password, &config.monitor_password))
}

fn basic_password(authorization: &str) -> Option<String> {
    if !authorization.to_ascii_lowercase().starts_with("basic ") {
        return None;
    }
    let decoded = base64::engine::general_purpose::STANDARD
        .decode(authorization[6..].trim())
        .ok()?;
    let credentials = String::from_utf8_lossy(&decoded);
    Some(
        credentials
            .split_once(':')
            .map(|(_, password)| password.to_string())
            .unwrap_or_else(|| credentials.to_string()),
    )
}

fn normalize_mount(rattle: &RattleDecisions, raw: &str) -> Result<String, String> {
    let normalized = rattle.normalize_mount(raw);
    if normalized.is_empty() || !normalized.starts_with('/') || normalized.chars().any(|c| c.is_ascii_control() || c.is_ascii_whitespace()) {
        return Err("Invalid mount path".into());
    }
    Ok(normalized)
}

fn detect_content_type(path: &str) -> String {
    let lower = path.to_ascii_lowercase();
    if lower.ends_with(".ogg") || lower.ends_with(".opus") {
        "audio/ogg".into()
    } else if lower.ends_with(".flac") {
        "audio/flac".into()
    } else if lower.ends_with(".aac") {
        "audio/aac".into()
    } else {
        "audio/mpeg".into()
    }
}

fn ogg_header_length(data: &[u8]) -> Option<usize> {
    let mut offset = 0usize;
    let mut pages = 0usize;
    while offset + 27 <= data.len() && &data[offset..offset + 4] == b"OggS" {
        let segments = data[offset + 26] as usize;
        let header_end = offset + 27 + segments;
        if header_end > data.len() {
            return None;
        }
        let mut body_length = 0usize;
        for index in 0..segments {
            body_length += data[offset + 27 + index] as usize;
        }
        let page_end = header_end + body_length;
        if page_end > data.len() {
            return None;
        }
        let granule = i64::from_le_bytes(data[offset + 6..offset + 14].try_into().ok()?);
        let sequence = i32::from_le_bytes(data[offset + 18..offset + 22].try_into().ok()?);
        offset = page_end;
        pages += 1;
        if pages >= 3 || (pages >= 2 && granule > 0) || sequence >= 2 {
            return Some(offset);
        }
    }
    None
}

struct StreamRequest {
    method: String,
    path: String,
    query: HashMap<String, String>,
    headers: HashMap<String, String>,
    leftover: Vec<u8>,
}

fn read_request(stream: &mut TcpStream) -> Result<StreamRequest, (u16, &'static str)> {
    let _ = stream.set_read_timeout(Some(Duration::from_secs(10)));
    let mut buffer = Vec::new();
    let mut chunk = [0u8; 4096];
    let mut header_end = None;
    while header_end.is_none() {
        match stream.read(&mut chunk) {
            Ok(0) => break,
            Ok(count) => {
                buffer.extend_from_slice(&chunk[..count]);
                if buffer.len() > HEADER_LIMIT {
                    return Err((431, "Request headers are too large"));
                }
                if let Some(position) = find_subslice(&buffer, b"\r\n\r\n") {
                    header_end = Some((position, 4));
                    break;
                }
                if let Some(position) = find_subslice(&buffer, b"\n\n") {
                    header_end = Some((position, 2));
                    break;
                }
            }
            Err(error)
                if error.kind() == std::io::ErrorKind::WouldBlock
                    || error.kind() == std::io::ErrorKind::TimedOut =>
            {
                return Err((408, "Request header timeout"));
            }
            Err(_) => return Err((400, "Bad request")),
        }
    }
    let Some((position, separator)) = header_end else {
        return Err((400, "Bad request"));
    };
    let header_text = String::from_utf8_lossy(&buffer[..position]).to_string();
    let mut lines = header_text.lines();
    let first = lines.next().ok_or((400, "Bad request"))?;
    let mut parts = first.split_whitespace();
    let method = parts.next().ok_or((400, "Bad request"))?.to_string();
    let target = parts.next().ok_or((400, "Bad request"))?.to_string();
    let mut headers: HashMap<String, String> = HashMap::new();
    let mut header_count = 0usize;
    for line in lines {
        let line = line.trim_end_matches('\r');
        if line.is_empty() {
            continue;
        }
        header_count += 1;
        if header_count > MAX_HEADERS {
            return Err((431, "Too many request headers"));
        }
        let Some((name, value)) = line.split_once(':') else {
            return Err((400, "Bad request"));
        };
        let key = name.trim().to_ascii_lowercase();
        if key.is_empty() || key.chars().any(|c| c.is_ascii_control() || c.is_ascii_whitespace()) {
            return Err((400, "Bad request"));
        }
        let value = value.trim();
        headers
            .entry(key)
            .and_modify(|existing| {
                existing.push_str(", ");
                existing.push_str(value);
            })
            .or_insert_with(|| value.to_string());
    }
    let (path, query_string) = target.split_once('?').unwrap_or((target.as_str(), ""));
    let path = path.to_string();
    let query = parse_query(query_string);
    Ok(StreamRequest {
        method,
        path,
        query,
        headers,
        leftover: buffer[position + separator..].to_vec(),
    })
}

fn parse_query(query: &str) -> HashMap<String, String> {
    let mut result = HashMap::new();
    for field in query.split('&') {
        if field.is_empty() {
            continue;
        }
        let (key, value) = field.split_once('=').unwrap_or((field, ""));
        let key = percent_decode(key).replace('+', " ");
        let value = percent_decode(value).replace('+', " ");
        if !key.is_empty() {
            result.insert(key.to_ascii_lowercase(), value);
        }
    }
    result
}

fn percent_decode(value: &str) -> String {
    let bytes = value.as_bytes();
    let mut output = Vec::with_capacity(bytes.len());
    let mut index = 0usize;
    while index < bytes.len() {
        if bytes[index] == b'%' && index + 2 < bytes.len() {
            if let Ok(hex) = std::str::from_utf8(&bytes[index + 1..index + 3]) {
                if let Ok(byte) = u8::from_str_radix(hex, 16) {
                    output.push(byte);
                    index += 3;
                    continue;
                }
            }
        }
        output.push(bytes[index]);
        index += 1;
    }
    String::from_utf8_lossy(&output).to_string()
}

fn find_subslice(haystack: &[u8], needle: &[u8]) -> Option<usize> {
    haystack.windows(needle.len()).position(|window| window == needle)
}

fn xml_escape(value: &str) -> String {
    value
        .replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&apos;")
}

fn send_json(stream: &mut TcpStream, status: u16, payload: &Value) -> std::io::Result<()> {
    let body = serde_json::to_vec_pretty(payload).unwrap_or_else(|_| b"{}".to_vec());
    send_raw_response(stream, status, "application/json; charset=utf-8", &body, true, false, &[])
}

fn send_xml(stream: &mut TcpStream, status: u16, body: &str) -> std::io::Result<()> {
    send_raw_response(stream, status, "application/xml; charset=utf-8", body.as_bytes(), true, false, &[])
}

fn send_text(
    stream: &mut TcpStream,
    status: u16,
    body: &str,
    allow_cors: bool,
    extra_headers: &[&str],
) -> std::io::Result<()> {
    send_raw_response(stream, status, "text/plain; charset=utf-8", body.as_bytes(), false, allow_cors, extra_headers)
}

fn send_raw_response(
    stream: &mut TcpStream,
    status: u16,
    content_type: &str,
    body: &[u8],
    allow_cors: bool,
    _cors: bool,
    extra_headers: &[&str],
) -> std::io::Result<()> {
    let mut headers = format!(
        "HTTP/1.1 {status} {}\r\nContent-Type: {content_type}\r\nContent-Length: {}\r\nConnection: close\r\n",
        status_reason(status),
        body.len()
    );
    if allow_cors {
        headers.push_str("Access-Control-Allow-Origin: *\r\nAccess-Control-Allow-Headers: Content-Type, Authorization, Icy-MetaData\r\nAccess-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n");
    }
    for extra in extra_headers {
        headers.push_str(extra);
        headers.push_str("\r\n");
    }
    headers.push_str("\r\n");
    stream.write_all(headers.as_bytes())?;
    stream.write_all(body)?;
    stream.flush()
}

fn status_reason(status: u16) -> &'static str {
    match status {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        408 => "Error",
        431 => "Error",
        503 => "Service Unavailable",
        _ => "Error",
    }
}
