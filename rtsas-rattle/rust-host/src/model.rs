use chrono::{DateTime, Local};
use serde::{Deserialize, Serialize};
use serde_repr::{Deserialize_repr, Serialize_repr};
use uuid::Uuid;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize_repr, Deserialize_repr)]
#[repr(i32)]
pub enum ServerType {
    #[default]
    Auto = 0,
    Icecast = 1,
    ShoutcastV1 = 2,
    ShoutcastV2 = 3,
    DirectStream = 4,
}

impl ServerType {
    pub fn label(self) -> &'static str {
        match self {
            Self::Auto => "Auto",
            Self::Icecast => "Icecast",
            Self::ShoutcastV1 => "SHOUTCAST v1",
            Self::ShoutcastV2 => "SHOUTCAST v2",
            Self::DirectStream => "Direct stream",
        }
    }

    pub const ALL: [Self; 5] = [
        Self::Auto,
        Self::Icecast,
        Self::ShoutcastV1,
        Self::ShoutcastV2,
        Self::DirectStream,
    ];
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct StreamChannel {
    pub id: Uuid,
    pub name: String,
    pub host: String,
    pub port: u16,
    pub mount_path: String,
    pub server_type: ServerType,
    pub use_default_password: bool,
    pub custom_password: String,
    pub enabled: bool,
    pub created_at: DateTime<Local>,
}

impl Default for StreamChannel {
    fn default() -> Self {
        Self {
            id: Uuid::new_v4(),
            name: String::new(),
            host: "127.0.0.1".into(),
            port: 8000,
            mount_path: "/stream".into(),
            server_type: ServerType::Auto,
            use_default_password: true,
            custom_password: String::new(),
            enabled: true,
            created_at: Local::now(),
        }
    }
}

impl StreamChannel {
    pub fn formatted_url(&self) -> String {
        let host = if self.host.trim().is_empty() { "localhost" } else { self.host.trim() };
        let path = if self.mount_path.starts_with('/') {
            self.mount_path.clone()
        } else {
            format!("/{}", self.mount_path)
        };
        format!("http://{}:{}{}", host, self.port, path)
    }

    pub fn clone_for(&self, new_identity: bool) -> Self {
        let mut copy = self.clone();
        if new_identity {
            copy.id = Uuid::new_v4();
            copy.created_at = Local::now();
        }
        copy
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct RemotePermissions {
    pub can_view_status: bool,
    pub can_view_logs: bool,
    pub can_view_listener_ips: bool,
    pub can_refresh_streams: bool,
    pub can_manage_channels: bool,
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
    pub fn to_mask(&self) -> i32 {
        (self.can_view_status as i32)
            | ((self.can_view_logs as i32) << 1)
            | ((self.can_view_listener_ips as i32) << 2)
            | ((self.can_refresh_streams as i32) << 3)
            | ((self.can_manage_channels as i32) << 4)
            | ((self.can_view_audit_logs as i32) << 5)
    }

    pub fn from_mask(mask: i32) -> Self {
        Self {
            can_view_status: mask & 1 != 0,
            can_view_logs: mask & 2 != 0,
            can_view_listener_ips: mask & 4 != 0,
            can_refresh_streams: mask & 8 != 0,
            can_manage_channels: mask & 16 != 0,
            can_view_audit_logs: mask & 32 != 0,
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct RemoteUser {
    pub id: Uuid,
    pub username: String,
    pub password_hash: String,
    pub plain_password: String,
    pub role_name: String,
    pub is_active: bool,
    pub permissions: RemotePermissions,
    pub created_at: DateTime<Local>,
}

impl Default for RemoteUser {
    fn default() -> Self {
        Self {
            id: Uuid::new_v4(),
            username: String::new(),
            password_hash: String::new(),
            plain_password: String::new(),
            role_name: "Standard Viewer".into(),
            is_active: true,
            permissions: RemotePermissions::default(),
            created_at: Local::now(),
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct AppSettings {
    pub default_password: String,
    pub master_admin_password_hash: String,
    pub master_admin_password: String,
    pub polling_interval_seconds: i32,
    pub request_timeout_seconds: i32,
    pub auto_refresh_enabled: bool,
    pub minimize_to_tray: bool,
    pub close_to_tray: bool,
    pub notify_on_stream_offline: bool,
    pub remote_server_enabled: bool,
    pub remote_server_port: u16,
    pub streaming_server_enabled: bool,
    pub streaming_server_port: u16,
    pub default_source_password: String,
    pub trusted_proxies: Vec<String>,
    pub remote_users: Vec<RemoteUser>,
    pub channels: Vec<StreamChannel>,
    pub public_domain: String,
    pub public_protocol: String,
    pub dark_mode_enabled: bool,
    pub max_listeners_per_mount: i32,
    pub window_width: i32,
    pub window_height: i32,
    pub window_left: i32,
    pub window_top: i32,
    pub is_maximized: bool,
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            default_password: "hackme".into(),
            master_admin_password_hash: String::new(),
            master_admin_password: "hackme".into(),
            polling_interval_seconds: 5,
            request_timeout_seconds: 4,
            auto_refresh_enabled: true,
            minimize_to_tray: true,
            close_to_tray: false,
            notify_on_stream_offline: true,
            remote_server_enabled: true,
            remote_server_port: 8080,
            streaming_server_enabled: true,
            streaming_server_port: 11154,
            default_source_password: "hackme".into(),
            trusted_proxies: vec!["127.0.0.1".into(), "::1".into(), "localhost".into()],
            remote_users: Vec::new(),
            channels: Vec::new(),
            public_domain: "stream.radiotedu.com".into(),
            public_protocol: "https".into(),
            dark_mode_enabled: true,
            max_listeners_per_mount: 2000,
            window_width: 1280,
            window_height: 800,
            window_left: -1,
            window_top: -1,
            is_maximized: false,
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase", default)]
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
    pub last_checked: DateTime<Local>,
    pub status_message: String,
    pub raw_content_type: String,
}

impl StreamStatus {
    pub fn offline(channel_id: Uuid, message: impl Into<String>, latency_ms: i64) -> Self {
        Self {
            channel_id,
            is_online: false,
            audio_format: "-".into(),
            latency_ms,
            last_checked: Local::now(),
            status_message: message.into(),
            ..Default::default()
        }
    }

    pub fn online_default(channel_id: Uuid) -> Self {
        Self {
            channel_id,
            is_online: true,
            audio_format: "Unknown".into(),
            last_checked: Local::now(),
            status_message: "Online".into(),
            ..Default::default()
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct ListenerInfo {
    pub id: i64,
    pub ip_address: String,
    pub user_agent: String,
    pub connected_seconds: i32,
    pub bytes_sent: i64,
    pub location: String,
}

impl Default for ListenerInfo {
    fn default() -> Self {
        Self {
            id: 0,
            ip_address: String::new(),
            user_agent: String::new(),
            connected_seconds: 0,
            bytes_sent: 0,
            location: "Unknown".into(),
        }
    }
}

impl ListenerInfo {
    pub fn formatted_connected_time(&self) -> String {
        let seconds = self.connected_seconds.max(0);
        let hours = seconds / 3600;
        let minutes = (seconds % 3600) / 60;
        let secs = seconds % 60;
        if hours > 0 {
            format!("{:02}:{:02}:{:02}", hours, minutes, secs)
        } else {
            format!("{:02}:{:02}", minutes, secs)
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct StreamSnapshotLog {
    pub timestamp: DateTime<Local>,
    pub channel_id: Uuid,
    pub is_online: bool,
    pub listeners: i32,
    pub bit_rate_kbps: i32,
    pub latency_ms: i64,
    pub mega_bytes_transferred: f64,
    pub song_title: String,
    pub status_message: String,
}

impl Default for StreamSnapshotLog {
    fn default() -> Self {
        Self {
            timestamp: Local::now(),
            channel_id: Uuid::nil(),
            is_online: false,
            listeners: 0,
            bit_rate_kbps: 0,
            latency_ms: 0,
            mega_bytes_transferred: 0.0,
            song_title: String::new(),
            status_message: String::new(),
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase", default)]
pub struct Stream24HourMetrics {
    pub peak_listeners: i32,
    pub average_listeners: f64,
    pub min_listeners: i32,
    pub total_mega_bytes_transferred: f64,
    pub uptime_percentage: f64,
    pub average_latency_ms: f64,
    pub total_snapshots: i32,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize_repr, Deserialize_repr)]
#[repr(i32)]
pub enum AuditCategory {
    #[default]
    ConfigChange = 0,
    AuthChange = 1,
    ChannelManagement = 2,
    StreamAlert = 3,
    System = 4,
}

impl AuditCategory {
    pub fn display_name(self) -> &'static str {
        match self {
            Self::ConfigChange => "CONFIG",
            Self::AuthChange => "AUTH",
            Self::ChannelManagement => "CHANNEL",
            Self::StreamAlert => "ALERT",
            Self::System => "SYSTEM",
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct AuditLogEntry {
    pub id: Uuid,
    pub timestamp: DateTime<Local>,
    pub category: AuditCategory,
    pub channel_name: String,
    pub action: String,
    pub details: String,
}

impl Default for AuditLogEntry {
    fn default() -> Self {
        Self {
            id: Uuid::new_v4(),
            timestamp: Local::now(),
            category: AuditCategory::ConfigChange,
            channel_name: String::new(),
            action: String::new(),
            details: String::new(),
        }
    }
}

impl AuditLogEntry {
    pub fn formatted_timestamp(&self) -> String {
        self.timestamp.format("%Y-%m-%d %H:%M:%S").to_string()
    }
}

pub fn ensure_default_remote_users(settings: &mut AppSettings) {
    if !settings.remote_users.is_empty() {
        return;
    }
    let admin_password = if !settings.master_admin_password.is_empty() {
        settings.master_admin_password.clone()
    } else if !settings.default_password.is_empty() {
        settings.default_password.clone()
    } else {
        "hackme".into()
    };
    settings.remote_users.push(RemoteUser {
        username: "admin".into(),
        plain_password: admin_password.clone(),
        password_hash: crate::security::hash_password(&admin_password),
        role_name: "SuperAdmin".into(),
        permissions: RemotePermissions {
            can_view_status: true,
            can_view_logs: true,
            can_view_listener_ips: true,
            can_refresh_streams: true,
            can_manage_channels: true,
            can_view_audit_logs: true,
        },
        ..Default::default()
    });
    settings.remote_users.push(RemoteUser {
        username: "viewer".into(),
        plain_password: "viewer123".into(),
        password_hash: crate::security::hash_password("viewer123"),
        role_name: "Standard Viewer".into(),
        permissions: RemotePermissions {
            can_view_status: true,
            can_view_logs: true,
            can_view_listener_ips: false,
            can_refresh_streams: true,
            can_manage_channels: false,
            can_view_audit_logs: false,
        },
        ..Default::default()
    });
}
