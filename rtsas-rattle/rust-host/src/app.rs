use crate::config::ConfigStore;
use crate::demo::MockServer;
use crate::model::{
    AuditCategory, AppSettings, ServerType, StreamChannel, StreamStatus,
};
use crate::monitor;
use crate::rattle::{RattleDecisions, RATTLE_WASM};
use crate::remote_api::{RemoteApiServer, RemoteBridge, RemoteCommand, RemoteSnapshot};
use crate::streaming::{StreamingConfig, StreamingServer};
use crate::storage::{AuditStore, HistoryStore};
use chrono::{DateTime, Local};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::mpsc::{self, Receiver};
use std::sync::Arc;
use std::thread;
use std::time::{Duration, Instant};
use uuid::Uuid;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Page {
    #[default]
    Overview,
    Channels,
    Listeners,
    Analytics,
    RemoteApi,
    Audit,
    Settings,
    About,
}

impl Page {
    pub const ALL: [Self; 8] = [
        Self::Overview,
        Self::Channels,
        Self::Listeners,
        Self::Analytics,
        Self::RemoteApi,
        Self::Audit,
        Self::Settings,
        Self::About,
    ];

    pub fn label(self) -> &'static str {
        match self {
            Self::Overview => "Overview",
            Self::Channels => "Channels",
            Self::Listeners => "Listeners",
            Self::Analytics => "Analytics",
            Self::RemoteApi => "Remote API",
            Self::Audit => "Audit",
            Self::Settings => "Settings",
            Self::About => "About",
        }
    }
}

pub struct RefreshResult {
    pub statuses: Vec<(Uuid, StreamStatus)>,
    pub duration_ms: i64,
    pub finished: DateTime<Local>,
}

pub struct AppState {
    pub config: ConfigStore,
    pub settings: AppSettings,
    pub statuses: HashMap<Uuid, StreamStatus>,
    pub history: HistoryStore,
    pub audit: AuditStore,
    pub rattle: Arc<RattleDecisions>,
    pub remote: Option<RemoteApiServer>,
    pub remote_bridge: Arc<RemoteBridge>,
    pub remote_error: Option<String>,
    pub streaming: Option<StreamingServer>,
    pub streaming_error: Option<String>,
    pub demo: Option<MockServer>,
    pub selected_channel: Option<Uuid>,
    pub page: Page,
    pub refresh_rx: Option<Receiver<RefreshResult>>,
    pub refreshing: bool,
    pub last_refresh: Option<DateTime<Local>>,
    pub last_refresh_ms: i64,
    pub refresh_count: u32,
    pub next_refresh_at: Instant,
    pub startup_warnings: Vec<String>,
}

impl AppState {
    pub fn new(data_dir: Option<PathBuf>) -> Self {
        let mut config = ConfigStore::new(data_dir);
        let settings = config.load();
        let warnings = config.warnings.clone();
        let history = HistoryStore::new(&config.data_dir);
        let audit = AuditStore::new(&config.data_dir);
        let rattle = Arc::new(RattleDecisions::new(RATTLE_WASM));
        if !rattle.core_in_use() {
            eprintln!("Rattle core unavailable: {}", rattle.core_error());
        }
        let selected_channel = settings.channels.first().map(|c| c.id);
        let remote_bridge = Arc::new(RemoteBridge::new(rattle.clone()));
        let mut state = Self {
            config,
            settings,
            statuses: HashMap::new(),
            history,
            audit,
            rattle,
            remote: None,
            remote_bridge,
            remote_error: None,
            streaming: None,
            streaming_error: None,
            demo: None,
            selected_channel,
            page: Page::Overview,
            refresh_rx: None,
            refreshing: false,
            last_refresh: None,
            last_refresh_ms: 0,
            refresh_count: 0,
            next_refresh_at: Instant::now(),
            startup_warnings: warnings,
        };
        state.publish_remote_snapshot();
        state.sync_services();
        state
    }

    pub fn save_settings(&mut self) -> Result<(), String> {
        self.config.save(&self.settings)?;
        self.sync_services();
        self.publish_remote_snapshot();
        Ok(())
    }

    pub fn sync_services(&mut self) {
        if self.settings.remote_server_enabled {
            let restart = match &self.remote {
                None => true,
                Some(server) => server.port != self.settings.remote_server_port,
            };
            if restart {
                if let Some(mut server) = self.remote.take() {
                    server.stop();
                }
                match RemoteApiServer::start(self.settings.remote_server_port, self.remote_bridge.clone()) {
                    Ok(server) => {
                        self.remote = Some(server);
                        self.remote_error = None;
                    }
                    Err(error) => {
                        self.remote_error = Some(error.clone());
                        eprintln!("{error}");
                    }
                }
            }
        } else if let Some(mut server) = self.remote.take() {
            server.stop();
        }
        let streaming_config = StreamingConfig::from_settings(&self.settings);
        if self.settings.streaming_server_enabled {
            let restart = match &self.streaming {
                None => true,
                Some(server) => server.port != self.settings.streaming_server_port,
            };
            if restart {
                if let Some(mut server) = self.streaming.take() {
                    server.stop();
                }
                match StreamingServer::start(
                    self.settings.streaming_server_port,
                    streaming_config,
                    self.rattle.clone(),
                ) {
                    Ok(server) => {
                        self.streaming = Some(server);
                        self.streaming_error = None;
                    }
                    Err(error) => {
                        self.streaming_error = Some(error.clone());
                        eprintln!("{error}");
                    }
                }
            } else if let Some(server) = &self.streaming {
                server.update_config(streaming_config);
            }
        } else if let Some(mut server) = self.streaming.take() {
            server.stop();
        }
    }

    pub fn publish_remote_snapshot(&self) {
        let mut history = HashMap::new();
        let mut metrics = HashMap::new();
        for channel in &self.settings.channels {
            history.insert(channel.id, self.history.get_24h(channel.id));
            metrics.insert(channel.id, self.history.metrics(channel.id));
        }
        self.remote_bridge.publish(RemoteSnapshot {
            users: self.settings.remote_users.clone(),
            channels: self.settings.channels.clone(),
            statuses: self.statuses.clone(),
            history,
            metrics,
            audit: self.audit.entries_desc(),
            default_password: self.settings.default_password.clone(),
        });
    }

    pub fn spawn_refresh(&mut self) -> bool {
        if self.refreshing {
            return false;
        }
        let channels = self.settings.channels.clone();
        let default_password = self.settings.default_password.clone();
        let timeout = self.settings.request_timeout_seconds.max(1) as u64;
        let rattle = self.rattle.clone();
        let (tx, rx) = mpsc::channel();
        thread::Builder::new()
            .name("monitor-refresh".into())
            .spawn(move || {
                let started = Instant::now();
                let mut statuses = Vec::new();
                for channel in channels {
                    let status =
                        monitor::check_stream(&rattle, &channel, &default_password, timeout);
                    statuses.push((channel.id, status));
                }
                let _ = tx.send(RefreshResult {
                    statuses,
                    duration_ms: started.elapsed().as_millis() as i64,
                    finished: Local::now(),
                });
            })
            .ok();
        self.refresh_rx = Some(rx);
        self.refreshing = true;
        true
    }

    pub fn request_refresh(&mut self) {
        self.next_refresh_at = Instant::now();
        if !self.refreshing {
            self.spawn_refresh();
        }
    }

    pub fn poll_refresh(&mut self) -> bool {
        let result = match self.refresh_rx.as_ref().map(|rx| rx.try_recv()) {
            Some(Ok(result)) => Some(result),
            Some(Err(mpsc::TryRecvError::Disconnected)) => {
                self.refreshing = false;
                self.refresh_rx = None;
                None
            }
            _ => None,
        };
        if let Some(result) = result {
            self.refreshing = false;
            self.refresh_rx = None;
            self.apply_refresh(result);
            true
        } else {
            false
        }
    }

    fn apply_refresh(&mut self, result: RefreshResult) {
        let interval = self.settings.polling_interval_seconds.max(1);
        for (id, status) in result.statuses {
            let previous = self.statuses.get(&id).cloned();
            if let Some(prev) = previous {
                let name = self
                    .settings
                    .channels
                    .iter()
                    .find(|c| c.id == id)
                    .map(|c| c.name.clone())
                    .unwrap_or_default();
                let mount = self
                    .settings
                    .channels
                    .iter()
                    .find(|c| c.id == id)
                    .map(|c| c.mount_path.clone())
                    .unwrap_or_default();
                if prev.is_online && !status.is_online {
                    self.audit.log(
                        AuditCategory::StreamAlert,
                        &name,
                        "STREAM ALERT",
                        &format!("Mount '{mount}': Went OFFLINE ({})", status.status_message),
                    );
                } else if !prev.is_online && status.is_online {
                    self.audit.log(
                        AuditCategory::StreamAlert,
                        &name,
                        "Stream Restored",
                        &format!(
                            "Back ONLINE ({} @ {}k, {} listeners)",
                            status.audio_format,
                            status.bit_rate_kbps,
                            status.concurrent_listeners
                        ),
                    );
                }
            }
            self.statuses.insert(id, status.clone());
            self.history.record(id, &status, interval);
        }
        self.history.save();
        self.last_refresh = Some(result.finished);
        self.last_refresh_ms = result.duration_ms;
        self.refresh_count = self.refresh_count.saturating_add(1);
        self.next_refresh_at =
            Instant::now() + Duration::from_secs(interval.max(1) as u64);
        self.publish_remote_snapshot();
    }

    pub fn process_remote_commands(&mut self) {
        let commands = self.remote_bridge.take_commands();
        if commands.is_empty() {
            return;
        }
        for command in commands {
            match command {
                RemoteCommand::AddChannel { channel, reply } => {
                    let result = self
                        .upsert_channel(channel, None)
                        .map_err(|error| (400u16, error));
                    let _ = reply.send(result);
                }
                RemoteCommand::DeleteChannel { id, reply } => {
                    if !self.settings.channels.iter().any(|c| c.id == id) {
                        let _ = reply.send(Err((404, "Channel not found.".into())));
                    } else {
                        let result = self
                            .delete_channel(id)
                            .map_err(|error| (404u16, error));
                        let _ = reply.send(result);
                    }
                }
                RemoteCommand::Audit {
                    category,
                    channel_name,
                    action,
                    details,
                } => {
                    self.audit.log(category, &channel_name, &action, &details);
                }
                RemoteCommand::Refresh { username } => {
                    self.audit.log(
                        AuditCategory::System,
                        &username,
                        "Remote Refresh",
                        "Triggered live refresh from Remote Control client.",
                    );
                    self.request_refresh();
                }
            }
        }
        self.publish_remote_snapshot();
    }

    pub fn auto_tick(&mut self) {
        self.process_remote_commands();
        self.poll_refresh();
        if self.settings.auto_refresh_enabled
            && !self.refreshing
            && Instant::now() >= self.next_refresh_at
        {
            self.spawn_refresh();
        }
    }

    pub fn start_demo(&mut self) -> Result<(), String> {
        if self.demo.is_some() {
            return Ok(());
        }
        let server = MockServer::start(8000)?;
        self.demo = Some(server);
        let mut added = 0;
        let demos = [
            ("Demo Main · MP3 320", "/live", ServerType::Icecast),
            ("Demo Mobile · AAC+ 64", "/mobile.aac", ServerType::Icecast),
            ("Demo Studio · FLAC", "/studio.flac", ServerType::Icecast),
            ("Demo SHOUTcast v2", "/shoutcast-v2", ServerType::ShoutcastV2),
            ("Demo SHOUTcast v1", "/shoutcast-v1", ServerType::ShoutcastV1),
        ];
        for (name, mount, server_type) in demos {
            if self
                .settings
                .channels
                .iter()
                .any(|c| c.mount_path.eq_ignore_ascii_case(mount))
            {
                continue;
            }
            self.settings.channels.push(StreamChannel {
                name: name.into(),
                host: "127.0.0.1".into(),
                port: 8000,
                mount_path: mount.into(),
                server_type,
                use_default_password: true,
                enabled: true,
                ..Default::default()
            });
            added += 1;
        }
        if let Err(error) = self.save_settings() {
            self.stop_demo();
            return Err(format!("Could not save demo channels: {error}"));
        }
        self.audit.log(
            AuditCategory::System,
            "Demo Feed",
            "Started",
            &format!(
                "Local demo feed started on 127.0.0.1:8000 ({added} new demo channel(s))."
            ),
        );
        self.publish_remote_snapshot();
        self.request_refresh();
        Ok(())
    }

    pub fn stop_demo(&mut self) {
        if let Some(mut demo) = self.demo.take() {
            demo.stop();
            self.audit.log(
                AuditCategory::System,
                "Demo Feed",
                "Stopped",
                "Local demo feed on 127.0.0.1:8000 was stopped.",
            );
            self.publish_remote_snapshot();
        }
    }

    pub fn upsert_channel(
        &mut self,
        mut channel: StreamChannel,
        editing: Option<Uuid>,
    ) -> Result<StreamChannel, String> {
        let (name, host, mount) = self.rattle.validate_channel(
            &channel.name,
            &channel.host,
            channel.port,
            &channel.mount_path,
            channel.server_type,
        )?;
        channel.name = name;
        channel.host = host;
        channel.mount_path = mount;
        if self
            .settings
            .channels
            .iter()
            .any(|c| editing != Some(c.id) && c.mount_path.eq_ignore_ascii_case(&channel.mount_path))
        {
            return Err("A channel with this mount path already exists.".into());
        }
        if let Some(id) = editing {
            let index = self
                .settings
                .channels
                .iter()
                .position(|c| c.id == id)
                .ok_or_else(|| "Channel not found.".to_string())?;
            channel.id = id;
            channel.created_at = self.settings.channels[index].created_at;
            self.settings.channels[index] = channel.clone();
            self.audit.log(
                AuditCategory::ConfigChange,
                &channel.name,
                "Configuration Modified",
                "Channel settings updated from the Rust host.",
            );
        } else {
            channel.id = Uuid::new_v4();
            channel.created_at = Local::now();
            self.settings.channels.push(channel.clone());
            self.audit.log(
                AuditCategory::ChannelManagement,
                &channel.name,
                "Channel Created",
                &format!(
                    "Added new channel '{}' (Mount: {}, Server: {}:{}, Type: {})",
                    channel.name,
                    channel.mount_path,
                    channel.host,
                    channel.port,
                    channel.server_type.label()
                ),
            );
        }
        self.save_settings()?;
        self.selected_channel = Some(channel.id);
        self.publish_remote_snapshot();
        self.request_refresh();
        Ok(channel)
    }

    pub fn delete_channel(&mut self, id: Uuid) -> Result<(), String> {
        let Some(index) = self.settings.channels.iter().position(|c| c.id == id) else {
            return Err("Channel not found.".into());
        };
        let channel = self.settings.channels.remove(index);
        self.statuses.remove(&id);
        self.audit.log(
            AuditCategory::ChannelManagement,
            &channel.name,
            "Channel Deleted",
            &format!("Removed channel '{}' ({})", channel.name, channel.mount_path),
        );
        if self.selected_channel == Some(id) {
            self.selected_channel = self.settings.channels.first().map(|c| c.id);
        }
        self.save_settings()?;
        self.publish_remote_snapshot();
        Ok(())
    }

    pub fn duplicate_channel(&mut self, id: Uuid) -> Result<(), String> {
        let Some(source) = self.settings.channels.iter().find(|c| c.id == id).cloned() else {
            return Err("Channel not found.".into());
        };
        let mut copy = source.clone_for(true);
        copy.name = format!("{} (copy)", copy.name);
        self.settings.channels.push(copy.clone());
        self.audit.log(
            AuditCategory::ChannelManagement,
            &copy.name,
            "Channel Duplicated",
            &format!("Duplicated '{}' as '{}'", source.name, copy.name),
        );
        self.selected_channel = Some(copy.id);
        self.save_settings()?;
        self.publish_remote_snapshot();
        self.request_refresh();
        Ok(())
    }

    pub fn toggle_channel(&mut self, id: Uuid) -> Result<(), String> {
        let Some(channel) = self.settings.channels.iter_mut().find(|c| c.id == id) else {
            return Err("Channel not found.".into());
        };
        channel.enabled = !channel.enabled;
        let name = channel.name.clone();
        let state = if channel.enabled { "ACTIVE" } else { "PAUSED" };
        self.audit.log(
            AuditCategory::ConfigChange,
            &name,
            "Monitoring Toggled",
            &format!("Channel monitoring set to {state}"),
        );
        self.save_settings()?;
        self.publish_remote_snapshot();
        self.request_refresh();
        Ok(())
    }

    pub fn restart_rattle(&mut self) -> bool {
        let ok = self.rattle.try_restart_core();
        let detail = if ok {
            format!("Rattle core active ({})", self.rattle.core_version())
        } else {
            "Rattle core restart failed".to_string()
        };
        self.audit.log(
            AuditCategory::System,
            "Rattle Core",
            "Restart",
            &detail,
        );
        self.publish_remote_snapshot();
        ok
    }

    pub fn shutdown(&mut self) {
        self.stop_demo();
        if let Some(mut server) = self.remote.take() {
            server.stop();
        }
        if let Some(mut server) = self.streaming.take() {
            server.stop();
        }
        self.history.save();
    }
}
