use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
pub enum ServerType {
    #[default]
    Auto = 0,
    Icecast = 1,
    ShoutcastV1 = 2,
    ShoutcastV2 = 3,
    DirectStream = 4,
}

impl std::fmt::Display for ServerType {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            ServerType::Auto => write!(f, "Auto"),
            ServerType::Icecast => write!(f, "Icecast"),
            ServerType::ShoutcastV1 => write!(f, "ShoutcastV1"),
            ServerType::ShoutcastV2 => write!(f, "ShoutcastV2"),
            ServerType::DirectStream => write!(f, "DirectStream"),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StreamChannel {
    #[serde(default = "Uuid::new_v4")]
    pub id: Uuid,
    #[serde(default)]
    pub name: String,
    #[serde(default = "default_host")]
    pub host: String,
    #[serde(default = "default_port")]
    pub port: u16,
    #[serde(default = "default_mount")]
    pub mount_path: String,
    #[serde(default)]
    pub server_type: ServerType,
    #[serde(default = "default_true")]
    pub use_default_password: bool,
    #[serde(default)]
    pub custom_password: String,
    #[serde(default = "default_true")]
    pub enabled: bool,
    #[serde(default = "Utc::now")]
    pub created_at: DateTime<Utc>,
}

impl StreamChannel {
    pub fn normalized_mount(&self) -> String {
        if self.mount_path.starts_with('/') {
            self.mount_path.clone()
        } else {
            format!("/{}", self.mount_path)
        }
    }

    pub fn formatted_url(&self) -> String {
        let host = if self.host.trim().is_empty() {
            "localhost"
        } else {
            self.host.trim()
        };
        format!("http://{}:{}{}", host, self.port, self.normalized_mount())
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StreamStatus {
    pub channel_id: Uuid,
    pub is_online: bool,
    pub concurrent_listeners: i32,
    pub peak_listeners: i32,
    pub max_listeners: i32,
    pub audio_format: String,
    pub bit_rate_kbps: i32,
    pub sample_rate_hz: i32,
    pub channels: i32,
    pub stream_title: String,
    pub server_description: String,
    pub latency_ms: i64,
    pub last_checked: DateTime<Utc>,
    pub status_message: String,
    pub raw_content_type: String,
}

impl StreamStatus {
    pub fn offline(channel_id: Uuid, message: impl Into<String>, latency_ms: i64) -> Self {
        Self {
            channel_id,
            is_online: false,
            concurrent_listeners: 0,
            peak_listeners: 0,
            max_listeners: 0,
            audio_format: "-".to_string(),
            bit_rate_kbps: 0,
            sample_rate_hz: 0,
            channels: 0,
            stream_title: String::new(),
            server_description: String::new(),
            latency_ms,
            last_checked: Utc::now(),
            status_message: message.into(),
            raw_content_type: String::new(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ListenerInfo {
    pub id: u64,
    pub ip_address: String,
    pub user_agent: String,
    pub connected_seconds: u64,
    pub bytes_sent: u64,
    pub location: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RemotePermissions {
    #[serde(default = "default_true")]
    pub can_view_status: bool,
    #[serde(default = "default_true")]
    pub can_view_logs: bool,
    #[serde(default)]
    pub can_view_listener_ips: bool,
    #[serde(default = "default_true")]
    pub can_refresh_streams: bool,
    #[serde(default)]
    pub can_manage_channels: bool,
    #[serde(default)]
    pub can_view_audit_logs: bool,
}

impl Default for RemotePermissions {
    fn default() -> Self {
        Self {
            can_view_status: true,
            can_view_logs: true,
            can_view_listener_ips: false,
            can_refresh_streams: true,
            can_manage_channels: false,
            can_view_audit_logs: false,
        }
    }
}

impl RemotePermissions {
    pub fn super_admin() -> Self {
        Self {
            can_view_status: true,
            can_view_logs: true,
            can_view_listener_ips: true,
            can_refresh_streams: true,
            can_manage_channels: true,
            can_view_audit_logs: true,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RemoteUser {
    #[serde(default = "Uuid::new_v4")]
    pub id: Uuid,
    pub username: String,
    #[serde(default)]
    pub password_hash: String,
    #[serde(default)]
    pub role_name: String,
    #[serde(default = "default_true")]
    pub is_active: bool,
    #[serde(default)]
    pub permissions: RemotePermissions,
    #[serde(default = "Utc::now")]
    pub created_at: DateTime<Utc>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum AuditCategory {
    ConfigChange,
    AuthChange,
    ChannelManagement,
    StreamAlert,
    System,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AuditLogEntry {
    pub id: Uuid,
    pub timestamp: DateTime<Utc>,
    pub category: AuditCategory,
    pub channel_name: String,
    pub action: String,
    pub details: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StreamSnapshotLog {
    pub timestamp: DateTime<Utc>,
    pub channel_id: Uuid,
    pub is_online: bool,
    pub listeners: i32,
    pub bit_rate_kbps: i32,
    pub latency_ms: i64,
    pub mega_bytes_transferred: f64,
    pub song_title: String,
    pub status_message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct Stream24HourMetrics {
    pub peak_listeners: i32,
    pub average_listeners: f64,
    pub min_listeners: i32,
    pub total_mega_bytes_transferred: f64,
    pub uptime_percentage: f64,
    pub average_latency_ms: f64,
    pub total_snapshots: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppSettings {
    #[serde(default = "default_password")]
    pub default_password: String,
    #[serde(default)]
    pub master_admin_password_hash: String,
    #[serde(default = "default_password")]
    pub master_admin_password: String,
    #[serde(default = "default_polling_interval")]
    pub polling_interval_seconds: u64,
    #[serde(default = "default_timeout")]
    pub request_timeout_seconds: u64,
    #[serde(default = "default_true")]
    pub remote_server_enabled: bool,
    #[serde(default = "default_remote_port")]
    pub remote_server_port: u16,
    #[serde(default = "default_true")]
    pub streaming_server_enabled: bool,
    #[serde(default = "default_streaming_port")]
    pub streaming_server_port: u16,
    #[serde(default = "default_password")]
    pub default_source_password: String,
    #[serde(default = "default_trusted_proxies")]
    pub trusted_proxies: Vec<String>,
    #[serde(default)]
    pub remote_users: Vec<RemoteUser>,
    #[serde(default)]
    pub channels: Vec<StreamChannel>,
    #[serde(default = "default_public_domain")]
    pub public_domain: String,
    #[serde(default = "default_public_protocol")]
    pub public_protocol: String,
    #[serde(default = "default_grace_period")]
    pub reconnect_grace_period_seconds: u64,
    #[serde(default)]
    pub webhook_url: String,
    #[serde(default = "default_true")]
    pub dead_air_detection_enabled: bool,
    #[serde(default = "default_dead_air_timeout")]
    pub dead_air_timeout_seconds: u64,
    #[serde(default = "default_max_failed_logins")]
    pub max_failed_login_attempts: usize,
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            default_password: default_password(),
            master_admin_password_hash: String::new(),
            master_admin_password: default_password(),
            polling_interval_seconds: default_polling_interval(),
            request_timeout_seconds: default_timeout(),
            remote_server_enabled: true,
            remote_server_port: default_remote_port(),
            streaming_server_enabled: true,
            streaming_server_port: default_streaming_port(),
            default_source_password: default_password(),
            trusted_proxies: default_trusted_proxies(),
            remote_users: Vec::new(),
            channels: Vec::new(),
            public_domain: default_public_domain(),
            public_protocol: default_public_protocol(),
            reconnect_grace_period_seconds: default_grace_period(),
            webhook_url: String::new(),
            dead_air_detection_enabled: true,
            dead_air_timeout_seconds: default_dead_air_timeout(),
            max_failed_login_attempts: default_max_failed_logins(),
        }
    }
}

fn default_host() -> String {
    "127.0.0.1".to_string()
}
fn default_port() -> u16 {
    8000
}
fn default_mount() -> String {
    "/stream".to_string()
}
fn default_true() -> bool {
    true
}
fn default_password() -> String {
    "hackme".to_string()
}
fn default_polling_interval() -> u64 {
    5
}
fn default_timeout() -> u64 {
    4
}
fn default_remote_port() -> u16 {
    8080
}
fn default_streaming_port() -> u16 {
    11154
}
fn default_trusted_proxies() -> Vec<String> {
    vec![
        "127.0.0.1".to_string(),
        "::1".to_string(),
        "localhost".to_string(),
    ]
}
fn default_public_domain() -> String {
    "stream.radiotedu.com".to_string()
}
fn default_public_protocol() -> String {
    "https".to_string()
}
fn default_grace_period() -> u64 {
    15
}
fn default_dead_air_timeout() -> u64 {
    20
}
fn default_max_failed_logins() -> usize {
    5
}
