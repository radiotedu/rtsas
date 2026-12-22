use crate::model::{
    AuditCategory, AuditLogEntry, RemoteUser, ServerType, Stream24HourMetrics, StreamChannel,
    StreamSnapshotLog, StreamStatus,
};
use crate::monitor;
use crate::rattle::RattleDecisions;
use crate::security;
use rand::RngCore;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::io::{Read, Write};
use std::net::{IpAddr, TcpListener, TcpStream};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{mpsc, Arc, Mutex, RwLock};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};
use uuid::Uuid;

const VIEW_STATUS: i32 = 1;
const VIEW_LOGS: i32 = 2;
const VIEW_LISTENER_IPS: i32 = 4;
const REFRESH_STREAMS: i32 = 8;
const MANAGE_CHANNELS: i32 = 16;
const VIEW_AUDIT_LOGS: i32 = 32;

#[derive(Clone, Default)]
pub struct RemoteSnapshot {
    pub users: Vec<RemoteUser>,
    pub channels: Vec<StreamChannel>,
    pub statuses: HashMap<Uuid, StreamStatus>,
    pub history: HashMap<Uuid, Vec<StreamSnapshotLog>>,
    pub metrics: HashMap<Uuid, Stream24HourMetrics>,
    pub audit: Vec<AuditLogEntry>,
    pub default_password: String,
}

pub enum RemoteCommand {
    AddChannel {
        channel: StreamChannel,
        reply: mpsc::Sender<Result<StreamChannel, (u16, String)>>,
    },
    DeleteChannel {
        id: Uuid,
        reply: mpsc::Sender<Result<(), (u16, String)>>,
    },
    Audit {
        category: AuditCategory,
        channel_name: String,
        action: String,
        details: String,
    },
    Refresh {
        username: String,
    },
}

pub struct RemoteBridge {
    snapshot: RwLock<RemoteSnapshot>,
    commands: Mutex<Vec<RemoteCommand>>,
    pub rattle: Arc<RattleDecisions>,
}

impl RemoteBridge {
    pub fn new(rattle: Arc<RattleDecisions>) -> Self {
        Self {
            snapshot: RwLock::new(RemoteSnapshot::default()),
            commands: Mutex::new(Vec::new()),
            rattle,
        }
    }

    pub fn publish(&self, snapshot: RemoteSnapshot) {
        *self.snapshot.write().unwrap_or_else(|e| e.into_inner()) = snapshot;
    }

    pub fn snapshot(&self) -> RemoteSnapshot {
        self.snapshot.read().unwrap_or_else(|e| e.into_inner()).clone()
    }

    pub fn queue(&self, command: RemoteCommand) {
        self.commands.lock().unwrap_or_else(|e| e.into_inner()).push(command);
    }

    pub fn take_commands(&self) -> Vec<RemoteCommand> {
        let mut queue = self.commands.lock().unwrap_or_else(|e| e.into_inner());
        std::mem::take(&mut *queue)
    }
}

#[derive(Clone)]
struct Session {
    expiry: Instant,
    username: String,
    mask: i32,
}

struct LoginAttempt {
    failures: u32,
    window_start: Instant,
}

struct ServerState {
    bridge: Arc<RemoteBridge>,
    sessions: Mutex<HashMap<String, Session>>,
    attempts: Mutex<HashMap<IpAddr, LoginAttempt>>,
}

impl ServerState {
    fn new(bridge: Arc<RemoteBridge>) -> Self {
        Self {
            bridge,
            sessions: Mutex::new(HashMap::new()),
            attempts: Mutex::new(HashMap::new()),
        }
    }
}

pub struct RemoteApiServer {
    stop: Arc<AtomicBool>,
    thread: Option<JoinHandle<()>>,
    state: Option<Arc<ServerState>>,
    pub port: u16,
}

impl RemoteApiServer {
    pub fn start(port: u16, bridge: Arc<RemoteBridge>) -> Result<Self, String> {
        let listener = TcpListener::bind(("0.0.0.0", port))
            .map_err(|e| format!("Remote API bind on port {port} failed: {e}"))?;
        listener
            .set_nonblocking(true)
            .map_err(|e| format!("Remote API listener setup failed: {e}"))?;
        let stop = Arc::new(AtomicBool::new(false));
        let stop_thread = stop.clone();
        let state = Arc::new(ServerState::new(bridge));
        let state_thread = state.clone();
        let thread = thread::Builder::new()
            .name("remote-api".into())
            .spawn(move || {
                while !stop_thread.load(Ordering::SeqCst) {
                    match listener.accept() {
                        Ok((stream, _address)) => {
                            let _ = stream.set_nonblocking(false);
                            let handler_state = state_thread.clone();
                            let _ = thread::Builder::new()
                                .name("remote-api-connection".into())
                                .spawn(move || handle_connection(stream, handler_state));
                        }
                        Err(error) if error.kind() == std::io::ErrorKind::WouldBlock => {
                            thread::sleep(Duration::from_millis(50));
                        }
                        Err(_) => thread::sleep(Duration::from_millis(100)),
                    }
                }
            })
            .map_err(|e| format!("Remote API thread failed: {e}"))?;
        Ok(Self {
            stop,
            thread: Some(thread),
            state: Some(state),
            port,
        })
    }

    pub fn stop(&mut self) {
        self.stop.store(true, Ordering::SeqCst);
        if let Some(state) = &self.state {
            state.sessions.lock().unwrap_or_else(|e| e.into_inner()).clear();
            state.attempts.lock().unwrap_or_else(|e| e.into_inner()).clear();
        }
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
        self.state = None;
    }
}

impl Drop for RemoteApiServer {
    fn drop(&mut self) {
        self.stop();
    }
}

struct HttpRequest {
    method: String,
    target: String,
    headers: HashMap<String, String>,
    body: Vec<u8>,
}

fn handle_connection(mut stream: TcpStream, state: Arc<ServerState>) {
    let peer = stream
        .peer_addr()
        .map(|a| a.ip())
        .unwrap_or(IpAddr::from([127, 0, 0, 1]));
    let request = match read_request(&mut stream) {
        Ok(request) => request,
        Err((status, message)) => {
            let _ = send_error(&mut stream, status, message);
            return;
        }
    };
    let method = request.method.to_ascii_uppercase();
    if method == "OPTIONS" {
        let _ = send_response(&mut stream, 204, "No Content", "text/plain; charset=utf-8", b"", true);
        return;
    }
    let path = normalize_path(&request.target);
    if method == "POST" && path.eq_ignore_ascii_case("/auth/login") {
        handle_login(&mut stream, &state, peer, &request);
        return;
    }

    let Some(session) = authenticate(&state, &request.headers) else {
        let _ = send_error(&mut stream, 401, "Unauthorized: Invalid or expired authentication token.");
        return;
    };

    let lower = path.to_ascii_lowercase();
    if method == "GET" && lower == "/streams" {
        handle_streams(&mut stream, &state, &session);
        return;
    }
    if method == "POST" && lower == "/streams/refresh" {
        handle_refresh(&mut stream, &state, &session);
        return;
    }
    if method == "POST" && lower == "/streams/manage" {
        handle_manage(&mut stream, &state, &session, &request);
        return;
    }
    if method == "GET" && lower == "/audit" {
        handle_audit(&mut stream, &state, &session);
        return;
    }
    if method == "GET" && lower.starts_with("/streams/") && lower.ends_with("/history") {
        if !allowed(&session, VIEW_LOGS) {
            let _ = send_error(&mut stream, 403, "Forbidden: You do not have permission to view 24h history logs.");
            return;
        }
        let id_text = path[9..path.len().saturating_sub(8)].trim_matches('/');
        match Uuid::parse_str(id_text) {
            Ok(id) => handle_history(&mut stream, &state, id),
            Err(_) => {
                let _ = send_error(&mut stream, 404, "Endpoint not found.");
            }
        }
        return;
    }
    if method == "GET" && lower.starts_with("/streams/") && lower.ends_with("/listeners") {
        if !allowed(&session, VIEW_LISTENER_IPS) {
            let _ = send_error(&mut stream, 403, "Access Denied: Your user role does not have permission to view connected client IPs.");
            return;
        }
        let id_text = path[9..path.len().saturating_sub(10)].trim_matches('/');
        match Uuid::parse_str(id_text) {
            Ok(id) => handle_listeners(&mut stream, &state, id),
            Err(_) => {
                let _ = send_error(&mut stream, 404, "Endpoint not found.");
            }
        }
        return;
    }
    let _ = send_error(&mut stream, 404, "Endpoint not found.");
}

fn normalize_path(target: &str) -> String {
    let mut path = target.split('?').next().unwrap_or("").to_string();
    if path.to_ascii_lowercase().starts_with("/api") {
        path = path[4..].to_string();
    }
    while path.len() > 1 && path.ends_with('/') {
        path.pop();
    }
    if path.is_empty() {
        path.push('/');
    }
    path
}

fn authenticate(state: &ServerState, headers: &HashMap<String, String>) -> Option<Session> {
    let header = headers.get("authorization")?;
    if !header.to_ascii_lowercase().starts_with("bearer ") {
        return None;
    }
    let token = header[7..].trim();
    let mut sessions = state.sessions.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(session) = sessions.get(token) {
        if session.expiry > Instant::now() {
            return Some(session.clone());
        }
        sessions.remove(token);
    }
    None
}

fn allowed(session: &Session, bit: i32) -> bool {
    (session.mask & bit) != 0
}

fn handle_login(stream: &mut TcpStream, state: &ServerState, peer: IpAddr, request: &HttpRequest) {
    {
        let mut attempts = state.attempts.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(attempt) = attempts.get(&peer) {
            if attempt.window_start.elapsed() >= Duration::from_secs(60) {
                attempts.remove(&peer);
            } else if attempt.failures >= 5 {
                let _ = send_error(stream, 429, "Too many login attempts. Try again in a minute.");
                return;
            }
        }
    }
    let value: Value = match serde_json::from_slice(&request.body) {
        Ok(value) => value,
        Err(_) => {
            let _ = send_error(stream, 400, "Malformed login request.");
            return;
        }
    };
    let Some(object) = value.as_object() else {
        let _ = send_error(stream, 400, "Malformed login request.");
        return;
    };
    let username = match optional_string(object, "username") {
        Ok(value) => value.unwrap_or_default(),
        Err(()) => {
            let _ = send_error(stream, 400, "Malformed login request.");
            return;
        }
    };
    let password = match optional_string(object, "password") {
        Ok(value) => value.unwrap_or_default(),
        Err(()) => {
            let _ = send_error(stream, 400, "Malformed login request.");
            return;
        }
    };
    let snapshot = state.bridge.snapshot();
    let user = snapshot
        .users
        .iter()
        .find(|user| user.is_active && user.username.eq_ignore_ascii_case(&username));
    let valid = user
        .map(|user| security::verify_password(&password, &user.password_hash))
        .unwrap_or(false);
    if !valid {
        let mut attempts = state.attempts.lock().unwrap_or_else(|e| e.into_inner());
        let attempt = attempts.entry(peer).or_insert(LoginAttempt {
            failures: 0,
            window_start: Instant::now(),
        });
        attempt.failures = attempt.failures.saturating_add(1);
        drop(attempts);
        state.bridge.queue(RemoteCommand::Audit {
            category: AuditCategory::AuthChange,
            channel_name: username.clone(),
            action: "Remote Login Failed".into(),
            details: format!("Failed remote login from {peer}"),
        });
        let _ = send_error(stream, 401, "Invalid username or password.");
        return;
    }
    let Some(user) = user else {
        return;
    };
    state.attempts.lock().unwrap_or_else(|e| e.into_inner()).remove(&peer);
    let token = random_token();
    let session = Session {
        expiry: Instant::now() + Duration::from_secs(12 * 3600),
        username: user.username.clone(),
        mask: user.permissions.to_mask(),
    };
    state
        .sessions
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .insert(token.clone(), session);
    state.bridge.queue(RemoteCommand::Audit {
        category: AuditCategory::AuthChange,
        channel_name: user.username.clone(),
        action: "Remote Login".into(),
        details: format!("Remote login from {peer} as {}", user.role_name),
    });
    let response = json!({
        "token": token,
        "username": user.username,
        "role": user.role_name,
        "permissions": {
            "canViewStatus": user.permissions.can_view_status,
            "canViewLogs": user.permissions.can_view_logs,
            "canViewListenerIps": user.permissions.can_view_listener_ips,
            "canRefreshStreams": user.permissions.can_refresh_streams,
            "canManageChannels": user.permissions.can_manage_channels,
            "canViewAuditLogs": user.permissions.can_view_audit_logs,
        }
    });
    let _ = send_json(stream, 200, &response);
}

fn handle_streams(stream: &mut TcpStream, state: &ServerState, session: &Session) {
    if !allowed(session, VIEW_STATUS) {
        let _ = send_error(stream, 403, "Forbidden: You do not have permission to view stream status.");
        return;
    }
    let snapshot = state.bridge.snapshot();
    let streams: Vec<Value> = snapshot
        .channels
        .iter()
        .map(|channel| {
            let status = snapshot.statuses.get(&channel.id);
            json!({
                "id": channel.id,
                "name": channel.name,
                "mountPath": channel.mount_path,
                "host": channel.host,
                "port": channel.port,
                "serverType": server_type_name(channel.server_type),
                "enabled": channel.enabled,
                "isOnline": status.map(|s| s.is_online).unwrap_or(false),
                "concurrentListeners": status.map(|s| s.concurrent_listeners).unwrap_or(0),
                "peakListeners": status.map(|s| s.peak_listeners).unwrap_or(0),
                "bitRateKbps": status.map(|s| s.bit_rate_kbps).unwrap_or(0),
                "audioFormat": status.map(|s| s.audio_format.clone()).unwrap_or_default(),
                "streamTitle": status.map(|s| s.stream_title.clone()).unwrap_or_default(),
                "latencyMs": status.map(|s| s.latency_ms).unwrap_or(0),
                "lastChecked": status.map(|s| s.last_checked.to_rfc3339()),
            })
        })
        .collect();
    let _ = send_json(stream, 200, &json!({ "streams": streams }));
}

fn handle_history(stream: &mut TcpStream, state: &ServerState, id: Uuid) {
    let snapshot = state.bridge.snapshot();
    let metrics = snapshot.metrics.get(&id).cloned().unwrap_or_default();
    let mut history = snapshot.history.get(&id).cloned().unwrap_or_default();
    history.sort_by(|a, b| a.timestamp.cmp(&b.timestamp));
    let entries: Vec<Value> = history
        .iter()
        .map(|entry| {
            json!({
                "timestamp": entry.timestamp.to_rfc3339(),
                "channelId": entry.channel_id,
                "isOnline": entry.is_online,
                "listeners": entry.listeners,
                "bitRateKbps": entry.bit_rate_kbps,
                "latencyMs": entry.latency_ms,
                "megaBytesTransferred": entry.mega_bytes_transferred,
                "songTitle": entry.song_title,
                "statusMessage": entry.status_message,
            })
        })
        .collect();
    let _ = send_json(
        stream,
        200,
        &json!({
            "metrics": {
                "peakListeners": metrics.peak_listeners,
                "averageListeners": metrics.average_listeners,
                "minListeners": metrics.min_listeners,
                "totalMegaBytesTransferred": metrics.total_mega_bytes_transferred,
                "uptimePercentage": metrics.uptime_percentage,
                "averageLatencyMs": metrics.average_latency_ms,
                "totalSnapshots": metrics.total_snapshots,
            },
            "history": entries,
        }),
    );
}

fn handle_listeners(stream: &mut TcpStream, state: &ServerState, id: Uuid) {
    let snapshot = state.bridge.snapshot();
    let Some(channel) = snapshot.channels.iter().find(|c| c.id == id) else {
        let _ = send_error(stream, 404, "Channel not found.");
        return;
    };
    let listeners = monitor::fetch_listeners(
        &state.bridge.rattle,
        channel,
        &snapshot.default_password,
        5,
    )
    .unwrap_or_default();
    let items: Vec<Value> = listeners
        .iter()
        .map(|listener| {
            let clean = listener.user_agent.trim();
            json!({
                "id": listener.id,
                "ipAddress": listener.ip_address,
                "userAgent": listener.user_agent,
                "connectedSeconds": listener.connected_seconds,
                "bytesSent": listener.bytes_sent,
                "location": listener.location,
                "formattedConnectedTime": listener.formatted_connected_time(),
                "cleanUserAgent": if clean.is_empty() { "Unknown Player" } else { clean },
            })
        })
        .collect();
    let _ = send_json(
        stream,
        200,
        &json!({
            "channelName": channel.name,
            "mountPath": channel.mount_path,
            "listeners": items,
        }),
    );
}

fn handle_refresh(stream: &mut TcpStream, state: &ServerState, session: &Session) {
    if !allowed(session, REFRESH_STREAMS) {
        let _ = send_error(stream, 403, "Forbidden: Cannot refresh streams.");
        return;
    }
    state.bridge.queue(RemoteCommand::Refresh {
        username: session.username.clone(),
    });
    let _ = send_json(
        stream,
        200,
        &json!({ "success": true, "message": "Refresh triggered." }),
    );
}

fn handle_audit(stream: &mut TcpStream, state: &ServerState, session: &Session) {
    if !allowed(session, VIEW_AUDIT_LOGS) {
        let _ = send_error(stream, 403, "Forbidden: Cannot view audit logs.");
        return;
    }
    let snapshot = state.bridge.snapshot();
    let logs: Vec<Value> = snapshot
        .audit
        .iter()
        .map(|entry| {
            json!({
                "id": entry.id,
                "timestamp": entry.timestamp.to_rfc3339(),
                "category": entry.category as i32,
                "channelName": entry.channel_name,
                "action": entry.action,
                "details": entry.details,
                "formattedTimestamp": entry.formatted_timestamp(),
                "categoryDisplayName": entry.category.display_name(),
            })
        })
        .collect();
    let _ = send_json(stream, 200, &json!({ "logs": logs }));
}

fn handle_manage(
    stream: &mut TcpStream,
    state: &ServerState,
    session: &Session,
    request: &HttpRequest,
) {
    if !allowed(session, MANAGE_CHANNELS) {
        let _ = send_error(stream, 403, "Forbidden: SuperAdmin privileges required to manage channels remotely.");
        return;
    }
    let value: Value = match serde_json::from_slice(&request.body) {
        Ok(value) => value,
        Err(_) => {
            let _ = send_error(stream, 400, "Malformed channel management request.");
            return;
        }
    };
    let Some(object) = value.as_object() else {
        let _ = send_error(stream, 400, "Malformed channel management request.");
        return;
    };
    let action = match optional_string(object, "action") {
        Ok(value) => value.unwrap_or_default(),
        Err(()) => {
            let _ = send_error(stream, 400, "Malformed channel management request.");
            return;
        }
    };
    match action.as_str() {
        "add" => {
            let Some(channel_value) = object.get("channel") else {
                let _ = send_error(stream, 400, "Unsupported channel management action.");
                return;
            };
            if channel_value.is_null() {
                let _ = send_error(stream, 400, "Channel payload is invalid.");
                return;
            }
            let Some(channel_object) = channel_value.as_object() else {
                let _ = send_error(stream, 400, "Channel payload is invalid.");
                return;
            };
            let channel = match channel_from_remote(channel_object) {
                Ok(channel) => channel,
                Err((status, message)) => {
                    let _ = send_error(stream, status, &message);
                    return;
                }
            };
            let (reply, receiver) = mpsc::channel();
            state.bridge.queue(RemoteCommand::AddChannel { channel, reply });
            match receiver.recv_timeout(Duration::from_secs(10)) {
                Ok(Ok(channel)) => {
                    let _ = send_json(
                        stream,
                        200,
                        &json!({
                            "success": true,
                            "channel": {
                                "id": channel.id,
                                "name": channel.name,
                                "host": channel.host,
                                "port": channel.port,
                                "mountPath": channel.mount_path,
                                "serverType": server_type_number(channel.server_type),
                                "useDefaultPassword": channel.use_default_password,
                                "customPassword": channel.custom_password,
                                "enabled": channel.enabled,
                                "createdAt": channel.created_at.to_rfc3339(),
                                "formattedUrl": channel.formatted_url(),
                            }
                        }),
                    );
                }
                Ok(Err((status, message))) => {
                    let _ = send_error(stream, status, &message);
                }
                Err(_) => {
                    let _ = send_error(stream, 500, "Internal server error.");
                }
            }
        }
        "delete" => {
            let id_text = match optional_string(object, "id") {
                Ok(Some(id)) => id,
                _ => {
                    let _ = send_error(stream, 400, "Unsupported channel management action.");
                    return;
                }
            };
            let Ok(id) = Uuid::parse_str(&id_text) else {
                let _ = send_error(stream, 400, "Unsupported channel management action.");
                return;
            };
            let (reply, receiver) = mpsc::channel();
            state.bridge.queue(RemoteCommand::DeleteChannel { id, reply });
            match receiver.recv_timeout(Duration::from_secs(10)) {
                Ok(Ok(())) => {
                    let _ = send_json(stream, 200, &json!({ "success": true }));
                }
                Ok(Err((status, message))) => {
                    let _ = send_error(stream, status, &message);
                }
                Err(_) => {
                    let _ = send_error(stream, 500, "Internal server error.");
                }
            }
        }
        _ => {
            let _ = send_error(stream, 400, "Unsupported channel management action.");
        }
    }
}

fn channel_from_remote(object: &serde_json::Map<String, Value>) -> Result<StreamChannel, (u16, String)> {
    let name = optional_string(object, "name")
        .map_err(|_| (400, "Malformed channel management request.".to_string()))?
        .unwrap_or_default();
    let mount_path = optional_string(object, "mountPath")
        .map_err(|_| (400, "Malformed channel management request.".to_string()))?
        .unwrap_or_else(|| "/stream".into());
    let host = optional_string(object, "host")
        .map_err(|_| (400, "Malformed channel management request.".to_string()))?
        .unwrap_or_else(|| "127.0.0.1".into());
    let port = match object.get("port") {
        None | Some(Value::Null) => 8000,
        Some(Value::Number(number)) => u16::try_from(number.as_u64().unwrap_or(0))
            .map_err(|_| (400, "Port must be between 1 and 65535.".to_string()))?,
        Some(_) => return Err((400, "Malformed channel management request.".to_string())),
    };
    let server_type = match object.get("serverType") {
        None | Some(Value::Null) => ServerType::Auto,
        Some(Value::Number(number)) => match number.as_i64() {
            Some(0) => ServerType::Auto,
            Some(1) => ServerType::Icecast,
            Some(2) => ServerType::ShoutcastV1,
            Some(3) => ServerType::ShoutcastV2,
            Some(4) => ServerType::DirectStream,
            _ => return Err((400, "Malformed channel management request.".to_string())),
        },
        Some(_) => return Err((400, "Malformed channel management request.".to_string())),
    };
    let use_default_password = optional_bool(object, "useDefaultPassword")
        .map_err(|_| (400, "Malformed channel management request.".to_string()))?
        .unwrap_or(true);
    let custom_password = optional_string(object, "customPassword")
        .map_err(|_| (400, "Malformed channel management request.".to_string()))?
        .unwrap_or_default();
    let enabled = optional_bool(object, "enabled")
        .map_err(|_| (400, "Malformed channel management request.".to_string()))?
        .unwrap_or(true);
    Ok(StreamChannel {
        name,
        host,
        port,
        mount_path,
        server_type,
        use_default_password,
        custom_password,
        enabled,
        ..Default::default()
    })
}

fn optional_string(
    object: &serde_json::Map<String, Value>,
    key: &str,
) -> Result<Option<String>, ()> {
    match object.get(key) {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(value)) => Ok(Some(value.clone())),
        Some(_) => Err(()),
    }
}

fn optional_bool(
    object: &serde_json::Map<String, Value>,
    key: &str,
) -> Result<Option<bool>, ()> {
    match object.get(key) {
        None | Some(Value::Null) => Ok(None),
        Some(Value::Bool(value)) => Ok(Some(*value)),
        Some(_) => Err(()),
    }
}

fn random_token() -> String {
    let mut bytes = [0u8; 32];
    rand::thread_rng().fill_bytes(&mut bytes);
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

fn server_type_name(server_type: ServerType) -> &'static str {
    match server_type {
        ServerType::Auto => "Auto",
        ServerType::Icecast => "Icecast",
        ServerType::ShoutcastV1 => "ShoutcastV1",
        ServerType::ShoutcastV2 => "ShoutcastV2",
        ServerType::DirectStream => "DirectStream",
    }
}

fn server_type_number(server_type: ServerType) -> i32 {
    match server_type {
        ServerType::Auto => 0,
        ServerType::Icecast => 1,
        ServerType::ShoutcastV1 => 2,
        ServerType::ShoutcastV2 => 3,
        ServerType::DirectStream => 4,
    }
}

fn read_request(stream: &mut TcpStream) -> Result<HttpRequest, (u16, &'static str)> {
    let _ = stream.set_read_timeout(Some(Duration::from_secs(10)));
    let mut buffer = Vec::new();
    let mut chunk = [0u8; 4096];
    let mut header_end = None;
    while header_end.is_none() {
        match stream.read(&mut chunk) {
            Ok(0) => break,
            Ok(count) => {
                buffer.extend_from_slice(&chunk[..count]);
                if buffer.len() > 65_536 {
                    return Err((431, "Request headers are too large"));
                }
                if let Some(position) = find_subslice(&buffer, b"\r\n\r\n") {
                    header_end = Some(position);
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
    let Some(position) = header_end else {
        return Err((400, "Bad request"));
    };
    let header_text = String::from_utf8_lossy(&buffer[..position]).to_string();
    let mut lines = header_text.split("\r\n");
    let first = lines.next().ok_or((400, "Bad request"))?;
    let mut parts = first.split_whitespace();
    let method = parts.next().ok_or((400, "Bad request"))?.to_string();
    let target = parts.next().ok_or((400, "Bad request"))?.to_string();
    let mut headers = HashMap::new();
    for line in lines {
        if let Some((name, value)) = line.split_once(':') {
            headers.insert(name.trim().to_ascii_lowercase(), value.trim().to_string());
        }
    }
    let content_length = match headers.get("content-length") {
        Some(value) => value
            .parse::<usize>()
            .map_err(|_| (413, "Request body is too large or has an invalid length"))?,
        None => 0,
    };
    if content_length > 262_144 {
        return Err((413, "Request body is too large or has an invalid length"));
    }
    let mut body = buffer[position + 4..].to_vec();
    while body.len() < content_length {
        match stream.read(&mut chunk) {
            Ok(0) => return Err((400, "Bad request")),
            Ok(count) => body.extend_from_slice(&chunk[..count]),
            Err(_) => return Err((400, "Bad request")),
        }
    }
    body.truncate(content_length);
    Ok(HttpRequest {
        method,
        target,
        headers,
        body,
    })
}

fn find_subslice(haystack: &[u8], needle: &[u8]) -> Option<usize> {
    haystack.windows(needle.len()).position(|window| window == needle)
}

fn send_json(stream: &mut TcpStream, status: u16, payload: &Value) -> std::io::Result<()> {
    let body = serde_json::to_vec_pretty(payload).unwrap_or_else(|_| b"{}".to_vec());
    send_response(stream, status, status_reason(status), "application/json; charset=utf-8", &body, true)
}

fn send_error(stream: &mut TcpStream, status: u16, message: &str) -> std::io::Result<()> {
    send_json(stream, status, &json!({ "error": message }))
}

fn send_response(
    stream: &mut TcpStream,
    status: u16,
    reason: &str,
    content_type: &str,
    body: &[u8],
    include_body: bool,
) -> std::io::Result<()> {
    let mut headers = format!(
        "HTTP/1.1 {status} {reason}\r\nContent-Type: {content_type}\r\nContent-Length: {}\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Headers: Content-Type, Authorization\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\n\r\n",
        body.len()
    );
    stream.write_all(headers.as_bytes())?;
    if include_body {
        stream.write_all(body)?;
    }
    stream.flush()
}

fn status_reason(status: u16) -> &'static str {
    match status {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        408 => "Error",
        413 => "Payload Too Large",
        429 => "Too Many Requests",
        431 => "Error",
        500 => "Internal Server Error",
        _ => "Error",
    }
}
