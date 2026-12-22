use crate::app::{AppState, Page};
use crate::model::{
    AuditLogEntry, ListenerInfo, RemotePermissions, RemoteUser, ServerType, StreamChannel,
    StreamSnapshotLog,
};
use crate::monitor;
use chrono::{DateTime, Local};
use eframe::egui::{self, Align, Align2, Color32, FontId, Layout, RichText, Stroke};
use std::collections::HashMap;
use std::fs;
use std::path::PathBuf;
use std::time::{Duration, Instant};
use uuid::Uuid;

const VERSION: &str = "0.1.0";

#[derive(Clone)]
struct ChannelDialog {
    editing: Option<Uuid>,
    name: String,
    host: String,
    port: u16,
    mount_path: String,
    server_type: ServerType,
    use_default_password: bool,
    custom_password: String,
    enabled: bool,
}

impl ChannelDialog {
    fn blank() -> Self {
        Self {
            editing: None,
            name: String::new(),
            host: "127.0.0.1".into(),
            port: 8000,
            mount_path: "/stream".into(),
            server_type: ServerType::Auto,
            use_default_password: true,
            custom_password: String::new(),
            enabled: true,
        }
    }

    fn from_channel(channel: &StreamChannel) -> Self {
        Self {
            editing: Some(channel.id),
            name: channel.name.clone(),
            host: channel.host.clone(),
            port: channel.port,
            mount_path: channel.mount_path.clone(),
            server_type: channel.server_type,
            use_default_password: channel.use_default_password,
            custom_password: channel.custom_password.clone(),
            enabled: channel.enabled,
        }
    }

    fn into_channel(&self) -> StreamChannel {
        StreamChannel {
            name: self.name.trim().to_string(),
            host: self.host.trim().to_string(),
            port: self.port,
            mount_path: self.mount_path.trim().to_string(),
            server_type: self.server_type,
            use_default_password: self.use_default_password,
            custom_password: self.custom_password.clone(),
            enabled: self.enabled,
            ..Default::default()
        }
    }
}

pub struct RustHostApp {
    state: AppState,
    channel_dialog: Option<ChannelDialog>,
    listeners: HashMap<Uuid, Vec<ListenerInfo>>,
    listeners_channel: Option<Uuid>,
    listeners_message: String,
    audit_filter: String,
    status_message: Option<String>,
    settings_message: Option<String>,
}

impl RustHostApp {
    pub fn new(cc: &eframe::CreationContext<'_>, data_dir: Option<PathBuf>) -> Self {
        apply_theme(&cc.egui_ctx, true);
        let mut state = AppState::new(data_dir);
        if std::env::args().any(|a| a.eq_ignore_ascii_case("--demo")) {
            if let Err(error) = state.start_demo() {
                eprintln!("Demo feed error: {error}");
            }
        }
        if let Some(index) = std::env::args().position(|a| a.eq_ignore_ascii_case("--page")) {
            if let Some(name) = std::env::args().nth(index + 1) {
                state.page = match name.to_ascii_lowercase().as_str() {
                    "overview" => Page::Overview,
                    "channels" => Page::Channels,
                    "listeners" => Page::Listeners,
                    "analytics" => Page::Analytics,
                    "remote-api" | "remoteapi" => Page::RemoteApi,
                    "audit" => Page::Audit,
                    "settings" => Page::Settings,
                    "about" => Page::About,
                    _ => Page::Overview,
                };
            }
        }
        Self {
            state,
            channel_dialog: None,
            listeners: HashMap::new(),
            listeners_channel: None,
            listeners_message: String::new(),
            audit_filter: String::new(),
            status_message: None,
            settings_message: None,
        }
    }

    fn draw_sidebar(&mut self, ui: &mut egui::Ui) {
        ui.add_space(8.0);
        ui.label(RichText::new("RTSAS").size(25.0).strong());
        ui.label(
            RichText::new("RATTLE EDITION · RUST HOST")
                .size(10.0)
                .color(ui.visuals().weak_text_color()),
        );
        ui.add_space(18.0);
        for page in Page::ALL {
            let selected = self.state.page == page;
            let fill = if selected {
                ui.visuals().selection.bg_fill
            } else {
                Color32::TRANSPARENT
            };
            let button = egui::Button::new(RichText::new(page.label()).size(15.0)).fill(fill);
            if ui.add_sized([ui.available_width(), 30.0], button).clicked() {
                self.state.page = page;
            }
            ui.add_space(2.0);
        }
        ui.add_space(16.0);
        ui.separator();
        ui.label(
            RichText::new(if self.state.rattle.core_in_use() {
                format!("Rattle core · {}", self.state.rattle.core_version())
            } else {
                "Rattle core · fallback".into()
            })
            .size(11.0)
            .color(ui.visuals().weak_text_color()),
        );
        ui.label(
            RichText::new(format!("Rust host · {VERSION}"))
                .size(11.0)
                .color(ui.visuals().weak_text_color()),
        );
        ui.add_space(6.0);
        let theme_label = if self.state.settings.dark_mode_enabled {
            "Light theme"
        } else {
            "Dark theme"
        };
        if ui
            .add_sized([ui.available_width(), 30.0], egui::Button::new(theme_label))
            .clicked()
        {
            self.state.settings.dark_mode_enabled = !self.state.settings.dark_mode_enabled;
            apply_theme(ui.ctx(), self.state.settings.dark_mode_enabled);
            let _ = self.state.save_settings();
        }
        ui.label(
            RichText::new(format!("Data: {}", self.state.config.data_dir.display()))
                .size(9.0)
                .color(ui.visuals().weak_text_color()),
        );
    }

    fn draw_page(&mut self, ui: &mut egui::Ui) {
        if let Some(message) = self.status_message.clone() {
            egui::Frame::group(ui.style())
                .fill(ui.visuals().error_fg_color.gamma_multiply(0.15))
                .show(ui, |ui| {
                    ui.horizontal(|ui| {
                        ui.label(RichText::new(message).color(ui.visuals().error_fg_color));
                        if ui.small_button("Dismiss").clicked() {
                            self.status_message = None;
                        }
                    });
                });
            ui.add_space(6.0);
        }
        match self.state.page {
            Page::Overview => self.draw_overview(ui),
            Page::Channels => self.draw_channels(ui),
            Page::Listeners => self.draw_listeners(ui),
            Page::Analytics => self.draw_analytics(ui),
            Page::RemoteApi => self.draw_remote_api(ui),
            Page::Audit => self.draw_audit(ui),
            Page::Settings => self.draw_settings(ui),
            Page::About => self.draw_about(ui),
        }
    }

    fn page_header(&mut self, ui: &mut egui::Ui, title: &str, subtitle: &str) {
        ui.horizontal(|ui| {
            ui.vertical(|ui| {
                ui.label(RichText::new(title).size(24.0).strong());
                ui.label(
                    RichText::new(subtitle)
                        .size(12.5)
                        .color(ui.visuals().weak_text_color()),
                );
            });
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                if ui.button("Refresh").clicked() {
                    self.status_message = None;
                    self.state.request_refresh();
                }
            });
        });
        ui.add_space(10.0);
    }

    fn metric_card(ui: &mut egui::Ui, title: &str, value: &str, subtitle: &str) {
        ui.scope(|ui| {
            ui.set_width(170.0);
            egui::Frame::group(ui.style()).inner_margin(10.0).show(ui, |ui| {
                ui.set_width(150.0);
                ui.label(
                    RichText::new(title.to_uppercase())
                        .size(10.5)
                        .strong()
                        .color(ui.visuals().weak_text_color()),
                );
                ui.label(RichText::new(value).size(25.0).strong());
                ui.label(
                    RichText::new(subtitle)
                        .size(10.5)
                        .color(ui.visuals().weak_text_color()),
                );
            });
        });
    }

    fn draw_overview(&mut self, ui: &mut egui::Ui) {
        self.page_header(
            ui,
            "Station overview",
            "Live status of your streams, listeners and local services.",
        );
        if self.state.startup_warnings.len() > 0 {
            for warning in &self.state.startup_warnings {
                ui.label(RichText::new(warning).color(ui.visuals().warn_fg_color));
            }
            ui.add_space(4.0);
        }
        let channels = self.state.settings.channels.clone();
        let enabled = channels.iter().filter(|c| c.enabled).count();
        let online = channels
            .iter()
            .filter(|c| {
                c.enabled
                    && self
                        .state
                        .statuses
                        .get(&c.id)
                        .map(|s| s.is_online)
                        .unwrap_or(false)
            })
            .count();
        let listeners: i32 = self
            .state
            .statuses
            .values()
            .filter(|s| s.is_online)
            .map(|s| s.concurrent_listeners)
            .sum();
        let total_mb: f64 = channels
            .iter()
            .map(|c| self.state.history.metrics(c.id).total_mega_bytes_transferred)
            .sum();
        let uptime = if enabled == 0 {
            0.0
        } else {
            channels
                .iter()
                .filter(|c| c.enabled)
                .map(|c| self.state.history.metrics(c.id).uptime_percentage)
                .sum::<f64>()
                / enabled as f64
        };
        ui.horizontal_wrapped(|ui| {
            Self::metric_card(ui, "Channels online", &format!("{online}/{enabled}"), "online / active monitoring targets");
            Self::metric_card(ui, "Listeners now", &format!("{listeners}"), &format!("{enabled} enabled channel(s)"));
            Self::metric_card(ui, "24h traffic", &format!("{total_mb:.1} MB"), "24-hour estimate");
            Self::metric_card(ui, "24h uptime", &format!("{uptime:.1}%"), "average across channels");
        });
        ui.add_space(10.0);
        ui.horizontal(|ui| {
            if ui.button("Add channel").clicked() {
                self.channel_dialog = Some(ChannelDialog::blank());
                self.state.page = Page::Channels;
            }
            let demo_label = if self.state.demo.is_some() {
                "Stop demo"
            } else {
                "Start demo"
            };
            if ui.button(demo_label).clicked() {
                if self.state.demo.is_some() {
                    self.state.stop_demo();
                } else if let Err(error) = self.state.start_demo() {
                    self.status_message = Some(format!("Demo feed error: {error}"));
                }
            }
            if ui.button("Refresh").clicked() {
                self.state.request_refresh();
            }
            if let Some(last) = self.state.last_refresh {
                ui.label(
                    RichText::new(format!(
                        "Last refresh {} · {} ms · {} cycle(s)",
                        last.format("%H:%M:%S"),
                        self.state.last_refresh_ms,
                        self.state.refresh_count
                    ))
                    .color(ui.visuals().weak_text_color())
                    .size(11.0),
                );
            }
        });
        ui.add_space(8.0);
        ui.columns(2, |columns| {
            columns[0].vertical(|ui| {
                ui.label(RichText::new(format!("Live channels · {}", channels.len())).size(18.0).strong());
                ui.add_space(4.0);
                if channels.is_empty() {
                    ui.label(
                        RichText::new(
                            "No channels yet.\n\nUse Add channel, or press Start demo to explore the monitoring protocols.",
                        )
                        .color(ui.visuals().weak_text_color()),
                    );
                }
                egui::ScrollArea::vertical().max_height(470.0).show(ui, |ui| {
                    for channel in &channels {
                        let status = self.state.statuses.get(&channel.id);
                        egui::Frame::group(ui.style()).inner_margin(10.0).show(ui, |ui| {
                            ui.horizontal(|ui| {
                                let (label, color) = if status.map(|s| s.is_online).unwrap_or(false) {
                                    ("ONLINE", ui.visuals().selection.bg_fill)
                                } else if !channel.enabled {
                                    ("PAUSED", ui.visuals().weak_text_color())
                                } else {
                                    ("OFFLINE", ui.visuals().error_fg_color)
                                };
                                egui::Frame::new()
                                    .fill(color)
                                    .corner_radius(6.0)
                                    .inner_margin(egui::Margin::symmetric(6, 2))
                                    .show(ui, |ui| {
                                        ui.label(RichText::new(label).size(10.0).strong());
                                    });
                                ui.vertical(|ui| {
                                    ui.label(RichText::new(&channel.name).strong());
                                    ui.label(
                                        RichText::new(format!("{} · {}", channel.formatted_url(), channel.server_type.label()))
                                            .size(10.5)
                                            .color(ui.visuals().weak_text_color()),
                                    );
                                });
                                ui.with_layout(Layout::right_to_left(Align::TOP), |ui| {
                                    if let Some(status) = status {
                                        ui.label(
                                            RichText::new(format!(
                                                "{} listeners · {} · {} kbps",
                                                status.concurrent_listeners,
                                                status.audio_format,
                                                status.bit_rate_kbps
                                            ))
                                            .size(11.0),
                                        );
                                    }
                                });
                            });
                            if let Some(status) = status {
                                if !status.stream_title.is_empty() {
                                    ui.label(
                                        RichText::new(&status.stream_title)
                                            .size(11.0)
                                            .color(ui.visuals().weak_text_color()),
                                    );
                                }
                            }
                            ui.horizontal(|ui| {
                                if ui.small_button("Listeners").clicked() {
                                    self.state.selected_channel = Some(channel.id);
                                    self.state.page = Page::Listeners;
                                    self.listeners_channel = None;
                                }
                                if ui.small_button("Analytics").clicked() {
                                    self.state.selected_channel = Some(channel.id);
                                    self.state.page = Page::Analytics;
                                }
                                if ui.small_button("Edit").clicked() {
                                    self.channel_dialog = Some(ChannelDialog::from_channel(channel));
                                    self.state.page = Page::Channels;
                                }
                            });
                        });
                        ui.add_space(6.0);
                    }
                });
            });
            columns[1].vertical(|ui| {
                egui::Frame::group(ui.style()).inner_margin(12.0).show(ui, |ui| {
                    ui.label(RichText::new("Local services").size(17.0).strong());
                    ui.add_space(4.0);
                    let streaming_running = self.state.streaming.is_some();
                    let remote_running = self.state.remote.is_some();
                    ui.label(format!(
                        "{} Streaming · {} (port {})",
                        if streaming_running { "●" } else { "○" },
                        if streaming_running { "running" } else { "stopped" },
                        self.state.settings.streaming_server_port
                    ));
                    ui.label(format!(
                        "{} Remote API · {} (port {})",
                        if remote_running { "●" } else { "○" },
                        if remote_running { "running" } else { "stopped" },
                        self.state.settings.remote_server_port
                    ));
                    if let Some(error) = &self.state.streaming_error {
                        ui.label(RichText::new(error).color(ui.visuals().error_fg_color).size(11.0));
                    }
                    if let Some(error) = &self.state.remote_error {
                        ui.label(RichText::new(error).color(ui.visuals().error_fg_color).size(11.0));
                    }
                    ui.label(format!(
                        "{} Rattle core · {}",
                        if self.state.rattle.core_in_use() { "●" } else { "▲" },
                        self.state.rattle.core_version()
                    ));
                    if let Some(last) = self.state.last_refresh {
                        ui.label(
                            RichText::new(format!("Last refresh {}", last.format("%H:%M:%S")))
                                .color(ui.visuals().weak_text_color())
                                .size(11.0),
                        );
                    }
                });
                ui.add_space(8.0);
                egui::Frame::group(ui.style()).inner_margin(12.0).show(ui, |ui| {
                    ui.label(RichText::new("Recent activity").size(17.0).strong());
                    for entry in self.state.audit.entries_desc().into_iter().take(6) {
                        ui.label(
                            RichText::new(format!(
                                "{}  {}  {}",
                                entry.timestamp.format("%H:%M:%S"),
                                entry.category.display_name(),
                                entry.action
                            ))
                            .size(11.0)
                            .color(ui.visuals().weak_text_color()),
                        );
                    }
                });
            });
        });
    }

    fn draw_channels(&mut self, ui: &mut egui::Ui) {
        self.page_header(
            ui,
            "Channels & mounts",
            "Manage monitoring targets and embedded streaming mounts.",
        );
        if let Some(mut dialog) = self.channel_dialog.take() {
            let mut keep = true;
            self.draw_channel_dialog(ui, &mut dialog, &mut keep);
            if keep {
                self.channel_dialog = Some(dialog);
            }
        }
        let channels = self.state.settings.channels.clone();
        let selected = self.state.selected_channel;
        ui.horizontal_wrapped(|ui| {
            if ui.button("Add channel").clicked() {
                self.channel_dialog = Some(ChannelDialog::blank());
            }
            if ui.button("Edit").clicked() {
                if let Some(channel) = channels.iter().find(|c| Some(c.id) == selected) {
                    self.channel_dialog = Some(ChannelDialog::from_channel(channel));
                }
            }
            if ui.button("Duplicate").clicked() {
                if let Some(id) = selected {
                    if let Err(error) = self.state.duplicate_channel(id) {
                        self.status_message = Some(error);
                    }
                }
            }
            if ui.button("Delete").clicked() {
                if let Some(id) = selected {
                    if let Err(error) = self.state.delete_channel(id) {
                        self.status_message = Some(error);
                    }
                }
            }
            if ui.button("Pause").clicked() {
                if let Some(id) = selected {
                    if let Err(error) = self.state.toggle_channel(id) {
                        self.status_message = Some(error);
                    }
                }
            }
            if ui.button("Refresh").clicked() {
                self.state.request_refresh();
            }
        });
        ui.add_space(8.0);
        if channels.is_empty() {
            ui.label("No channels configured. Add one or start the demo feed from Overview.");
            return;
        }
        egui::ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
            egui::Grid::new("channels_grid")
                .num_columns(10)
                .striped(true)
                .spacing([10.0, 6.0])
                .show(ui, |ui| {
                    for header in ["On", "Channel", "Mount", "Server", "Type", "Auth", "State", "Live", "Format", "kbps"] {
                        ui.label(RichText::new(header).strong());
                    }
                    ui.end_row();
                    let mut clicked = None;
                    for channel in &channels {
                        let status = self.state.statuses.get(&channel.id);
                        ui.label(if channel.enabled { "Yes" } else { "No" });
                        if ui.selectable_label(selected == Some(channel.id), &channel.name).clicked() {
                            clicked = Some(channel.id);
                        }
                        ui.label(&channel.mount_path);
                        ui.label(format!("{}:{}", channel.host, channel.port));
                        ui.label(channel.server_type.label());
                        ui.label(if channel.use_default_password { "Default" } else { "Custom" });
                        ui.label(if !channel.enabled {
                            "Paused"
                        } else if status.map(|s| s.is_online).unwrap_or(false) {
                            "Online"
                        } else {
                            "Offline"
                        });
                        ui.label(status.map(|s| s.concurrent_listeners.to_string()).unwrap_or_else(|| "-".into()));
                        ui.label(status.map(|s| s.audio_format.clone()).unwrap_or_else(|| "-".into()));
                        ui.label(status.map(|s| s.bit_rate_kbps.to_string()).unwrap_or_else(|| "-".into()));
                        ui.end_row();
                    }
                    if let Some(id) = clicked {
                        self.state.selected_channel = Some(id);
                    }
                });
        });
    }

    fn draw_channel_dialog(&mut self, ui: &mut egui::Ui, dialog: &mut ChannelDialog, keep: &mut bool) {
        egui::Frame::group(ui.style()).inner_margin(12.0).show(ui, |ui| {
            ui.label(
                RichText::new(if dialog.editing.is_some() {
                    "Edit channel"
                } else {
                    "Add channel"
                })
                .size(17.0)
                .strong(),
            );
            egui::Grid::new("channel_dialog_grid")
                .num_columns(2)
                .spacing([10.0, 6.0])
                .show(ui, |ui| {
                    ui.label("Name");
                    ui.text_edit_singleline(&mut dialog.name);
                    ui.end_row();
                    ui.label("Host");
                    ui.text_edit_singleline(&mut dialog.host);
                    ui.end_row();
                    ui.label("Port");
                    ui.add(egui::DragValue::new(&mut dialog.port).range(1..=65535));
                    ui.end_row();
                    ui.label("Mount path");
                    ui.text_edit_singleline(&mut dialog.mount_path);
                    ui.end_row();
                    ui.label("Server type");
                    egui::ComboBox::from_id_salt("server_type_combo")
                        .selected_text(dialog.server_type.label())
                        .show_ui(ui, |ui| {
                            for server_type in ServerType::ALL {
                                ui.selectable_value(
                                    &mut dialog.server_type,
                                    server_type,
                                    server_type.label(),
                                );
                            }
                        });
                    ui.end_row();
                    ui.label("Authentication");
                    ui.checkbox(&mut dialog.use_default_password, "Use default password");
                    ui.end_row();
                    if !dialog.use_default_password {
                        ui.label("Custom password");
                        ui.add(egui::TextEdit::singleline(&mut dialog.custom_password).password(true));
                        ui.end_row();
                    }
                    ui.label("Monitoring");
                    ui.checkbox(&mut dialog.enabled, "Enabled");
                    ui.end_row();
                });
            ui.horizontal(|ui| {
                if ui.button("Save channel").clicked() {
                    let channel = dialog.into_channel();
                    match self.state.upsert_channel(channel, dialog.editing) {
                        Ok(_) => {
                            *keep = false;
                            self.status_message = None;
                        }
                        Err(error) => self.status_message = Some(error),
                    }
                }
                if ui.button("Cancel").clicked() {
                    *keep = false;
                }
            });
        });
        ui.add_space(8.0);
    }

    fn draw_listeners(&mut self, ui: &mut egui::Ui) {
        self.page_header(
            ui,
            "Connected listeners",
            "Inspect connected client sessions from the selected channel's admin endpoint.",
        );
        let channels = self.state.settings.channels.clone();
        if channels.is_empty() {
            ui.label("No channels configured. Add a channel first.");
            return;
        }
        let mut selected = self
            .state
            .selected_channel
            .filter(|id| channels.iter().any(|c| c.id == *id))
            .unwrap_or(channels[0].id);
        ui.horizontal(|ui| {
            ui.label("Channel");
            egui::ComboBox::from_id_salt("listeners_channel")
                .selected_text(
                    channels
                        .iter()
                        .find(|c| c.id == selected)
                        .map(|c| format!("{} ({})", c.name, c.mount_path))
                        .unwrap_or_default(),
                )
                .show_ui(ui, |ui| {
                    for channel in &channels {
                        ui.selectable_value(
                            &mut selected,
                            channel.id,
                            format!("{} ({})", channel.name, channel.mount_path),
                        );
                    }
                });
            if ui.button("Refresh listeners").clicked() {
                self.listeners_channel = None;
            }
            if ui.button("Disconnect selected").clicked() {
                self.status_message = Some(
                    "Disconnect is not available in the Rust host yet (remote admin kick is pending)."
                        .into(),
                );
            }
        });
        self.state.selected_channel = Some(selected);
        if self.listeners_channel != Some(selected) {
            self.refresh_listeners(selected);
        }
        ui.add_space(4.0);
        if !self.listeners_message.is_empty() {
            ui.label(RichText::new(&self.listeners_message).color(ui.visuals().weak_text_color()));
        }
        let listeners = self.listeners.get(&selected).cloned().unwrap_or_default();
        egui::ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
            egui::Grid::new("listeners_grid")
                .num_columns(6)
                .striped(true)
                .spacing([10.0, 6.0])
                .show(ui, |ui| {
                    for header in ["ID", "IP address", "Location", "Connected", "Bytes sent", "Player / User-Agent"] {
                        ui.label(RichText::new(header).strong());
                    }
                    ui.end_row();
                    for listener in &listeners {
                        ui.label(listener.id.to_string());
                        ui.label(&listener.ip_address);
                        ui.label(&listener.location);
                        ui.label(listener.formatted_connected_time());
                        ui.label(format!("{} B", listener.bytes_sent));
                        ui.label(if listener.user_agent.trim().is_empty() {
                            "Unknown Player"
                        } else {
                            listener.user_agent.trim()
                        });
                        ui.end_row();
                    }
                });
        });
    }

    fn refresh_listeners(&mut self, channel_id: Uuid) {
        self.listeners_channel = Some(channel_id);
        let Some(channel) = self
            .state
            .settings
            .channels
            .iter()
            .find(|c| c.id == channel_id)
            .cloned()
        else {
            return;
        };
        let password = self.state.settings.default_password.clone();
        let timeout = self.state.settings.request_timeout_seconds.max(1) as u64;
        match monitor::fetch_listeners(&self.state.rattle, &channel, &password, timeout) {
            Ok(listeners) => {
                self.listeners_message = format!(
                    "Found {} connected listener(s).",
                    listeners.len()
                );
                self.listeners.insert(channel_id, listeners);
            }
            Err(error) => {
                self.listeners_message = format!("Listener list error: {error}");
                self.listeners.remove(&channel_id);
            }
        }
    }

    fn draw_analytics(&mut self, ui: &mut egui::Ui) {
        self.page_header(
            ui,
            "24-hour analytics",
            "Listener, bandwidth and latency history with CSV export.",
        );
        let channels = self.state.settings.channels.clone();
        if channels.is_empty() {
            ui.label("No channels configured. Add a channel first.");
            return;
        }
        let mut selected = self
            .state
            .selected_channel
            .filter(|id| channels.iter().any(|c| c.id == *id))
            .unwrap_or(channels[0].id);
        ui.horizontal(|ui| {
            ui.label("Channel");
            egui::ComboBox::from_id_salt("analytics_channel")
                .selected_text(
                    channels
                        .iter()
                        .find(|c| c.id == selected)
                        .map(|c| format!("{} ({})", c.name, c.mount_path))
                        .unwrap_or_default(),
                )
                .show_ui(ui, |ui| {
                    for channel in &channels {
                        ui.selectable_value(
                            &mut selected,
                            channel.id,
                            format!("{} ({})", channel.name, channel.mount_path),
                        );
                    }
                });
            if ui.button("Export CSV").clicked() {
                self.export_analytics_csv(selected);
            }
        });
        self.state.selected_channel = Some(selected);
        let metrics = self.state.history.metrics(selected);
        let history = self.state.history.get_24h(selected);
        ui.label(
            RichText::new(format!(
                "{} snapshot(s) in the last 24 hours.",
                history.len()
            ))
            .color(ui.visuals().weak_text_color())
            .size(11.0),
        );
        ui.add_space(4.0);
        ui.horizontal_wrapped(|ui| {
            Self::metric_card(ui, "Peak listeners", &metrics.peak_listeners.to_string(), "24-hour high");
            Self::metric_card(ui, "Average listeners", &format!("{:.1}", metrics.average_listeners), "while online");
            Self::metric_card(ui, "Data transfer", &format!("{:.1} MB", metrics.total_mega_bytes_transferred), "estimated over 24h");
            Self::metric_card(ui, "Uptime", &format!("{:.1}%", metrics.uptime_percentage), "of recorded snapshots");
            Self::metric_card(ui, "Average latency", &format!("{:.0} ms", metrics.average_latency_ms), "online probes");
        });
        ui.add_space(8.0);
        let listener_points: Vec<(f64, f64)> = history
            .iter()
            .enumerate()
            .map(|(i, p)| (i as f64, p.listeners as f64))
            .collect();
        let data_points: Vec<(f64, f64)> = history
            .iter()
            .scan(0.0, |acc, p| {
                *acc += p.mega_bytes_transferred;
                Some(*acc)
            })
            .enumerate()
            .map(|(i, v)| (i as f64, v))
            .collect();
        let latency_points: Vec<(f64, f64)> = history
            .iter()
            .enumerate()
            .map(|(i, p)| (i as f64, p.latency_ms as f64))
            .collect();
        ui.columns(2, |columns| {
            columns[0].vertical(|ui| {
                chart(ui, "Concurrent listeners (24h)", "listeners", ui.visuals().selection.bg_fill, &listener_points, &history);
            });
            columns[1].vertical(|ui| {
                chart(ui, "Data transfer (cumulative MB)", "MB", Color32::from_rgb(70, 150, 255), &data_points, &history);
            });
        });
        ui.add_space(6.0);
        chart(ui, "Probe latency (24h)", "ms", Color32::from_rgb(230, 180, 70), &latency_points, &history);
        ui.add_space(8.0);
        egui::ScrollArea::vertical().max_height(180.0).show(ui, |ui| {
            egui::Grid::new("history_grid")
                .num_columns(7)
                .striped(true)
                .spacing([10.0, 4.0])
                .show(ui, |ui| {
                    for header in ["Time", "Status", "Live", "Bitrate", "Data MB", "Latency", "Title / Status"] {
                        ui.label(RichText::new(header).strong());
                    }
                    ui.end_row();
                    for row in history.iter().rev() {
                        ui.label(row.timestamp.format("%Y-%m-%d %H:%M:%S").to_string());
                        ui.label(if row.is_online { "Online" } else { "Offline" });
                        ui.label(row.listeners.to_string());
                        ui.label(format!("{} kbps", row.bit_rate_kbps));
                        ui.label(format!("{:.2} MB", row.mega_bytes_transferred));
                        ui.label(format!("{} ms", row.latency_ms));
                        ui.label(&row.song_title);
                        ui.end_row();
                    }
                });
        });
    }

    fn export_analytics_csv(&mut self, channel_id: Uuid) {
        let history = self.state.history.get_24h(channel_id);
        let Some(path) = rfd::FileDialog::new()
            .add_filter("CSV", &["csv"])
            .set_file_name("rtsas-rust-analytics.csv")
            .save_file()
        else {
            return;
        };
        let mut csv = String::from("Timestamp,Online,Listeners,BitrateKbps,DataMB,LatencyMs,Title\n");
        for row in history {
            let title = row.song_title.replace('"', "\"\"");
            csv.push_str(&format!(
                "{},{},{},{},{:.3},{},\"{}\"\n",
                row.timestamp.format("%Y-%m-%d %H:%M:%S"),
                row.is_online,
                row.listeners,
                row.bit_rate_kbps,
                row.mega_bytes_transferred,
                row.latency_ms,
                title
            ));
        }
        match fs::write(&path, csv) {
            Ok(()) => self.status_message = Some(format!("CSV exported: {}", path.display())),
            Err(error) => self.status_message = Some(format!("CSV export failed: {error}")),
        }
    }

    fn draw_remote_api(&mut self, ui: &mut egui::Ui) {
        self.page_header(
            ui,
            "Remote API",
            "LAN/WAN remote control, users and granular permissions.",
        );
        egui::Frame::group(ui.style()).inner_margin(12.0).show(ui, |ui| {
            ui.horizontal(|ui| {
                ui.checkbox(&mut self.state.settings.remote_server_enabled, "Enable remote API");
                ui.label("PORT");
                ui.add(egui::DragValue::new(&mut self.state.settings.remote_server_port).range(1..=65535));
                if ui.button("Save settings").clicked() {
                    match self.state.save_settings() {
                        Ok(()) => self.status_message = Some("Remote API settings saved.".into()),
                        Err(error) => self.status_message = Some(error),
                    }
                }
            });
            ui.label(
                RichText::new(format!(
                    "{} Remote API server · {} (port {})",
                    if self.state.remote.is_some() { "●" } else { "○" },
                    if self.state.remote.is_some() { "running" } else { "stopped" },
                    self.state.settings.remote_server_port
                ))
                .color(ui.visuals().weak_text_color()),
            );
        });
        ui.add_space(8.0);
        let users = self.state.settings.remote_users.clone();
        egui::Frame::group(ui.style()).inner_margin(12.0).show(ui, |ui| {
            ui.label(RichText::new("Remote users").size(17.0).strong());
            egui::Grid::new("remote_users_grid")
                .num_columns(4)
                .striped(true)
                .spacing([12.0, 5.0])
                .show(ui, |ui| {
                    for header in ["Username", "Role", "On", "Permissions"] {
                        ui.label(RichText::new(header).strong());
                    }
                    ui.end_row();
                    for user in &users {
                        ui.label(&user.username);
                        ui.label(&user.role_name);
                        ui.label(if user.is_active { "Yes" } else { "No" });
                        ui.label(permission_summary(&user.permissions));
                        ui.end_row();
                    }
                });
        });
    }

    fn draw_audit(&mut self, ui: &mut egui::Ui) {
        self.page_header(ui, "Audit log", "Configuration, authentication, channel and system events.");
        ui.horizontal(|ui| {
            ui.label("Filter");
            ui.text_edit_singleline(&mut self.audit_filter);
            if ui.button("Clear logs").clicked() {
                self.state.audit.clear();
            }
        });
        ui.add_space(6.0);
        let filter = self.audit_filter.to_lowercase();
        let entries: Vec<AuditLogEntry> = self
            .state
            .audit
            .entries_desc()
            .into_iter()
            .filter(|e| {
                filter.is_empty()
                    || e.action.to_lowercase().contains(&filter)
                    || e.details.to_lowercase().contains(&filter)
                    || e.channel_name.to_lowercase().contains(&filter)
            })
            .collect();
        egui::ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
            egui::Grid::new("audit_grid")
                .num_columns(5)
                .striped(true)
                .spacing([10.0, 5.0])
                .show(ui, |ui| {
                    for header in ["Time", "Category", "Channel", "Action", "Details"] {
                        ui.label(RichText::new(header).strong());
                    }
                    ui.end_row();
                    for entry in &entries {
                        ui.label(entry.timestamp.format("%Y-%m-%d %H:%M:%S").to_string());
                        ui.label(entry.category.display_name());
                        ui.label(&entry.channel_name);
                        ui.label(&entry.action);
                        ui.label(&entry.details);
                        ui.end_row();
                    }
                });
        });
    }

    fn draw_settings(&mut self, ui: &mut egui::Ui) {
        self.page_header(ui, "Settings", "Monitoring, streaming, remote API, security and appearance.");
        if let Some(message) = self.settings_message.clone() {
            ui.label(RichText::new(message).color(ui.visuals().weak_text_color()));
            ui.add_space(4.0);
        }
        let mut proxies = self.state.settings.trusted_proxies.join(", ");
        egui::Frame::group(ui.style()).inner_margin(12.0).show(ui, |ui| {
            egui::Grid::new("settings_grid")
                .num_columns(2)
                .spacing([12.0, 6.0])
                .show(ui, |ui| {
                    ui.label("Polling interval (seconds)");
                    ui.add(egui::DragValue::new(&mut self.state.settings.polling_interval_seconds).range(1..=300));
                    ui.end_row();
                    ui.label("Request timeout (seconds)");
                    ui.add(egui::DragValue::new(&mut self.state.settings.request_timeout_seconds).range(1..=30));
                    ui.end_row();
                    ui.label("Auto refresh");
                    ui.checkbox(&mut self.state.settings.auto_refresh_enabled, "Enabled");
                    ui.end_row();
                    ui.label("Streaming server");
                    ui.horizontal(|ui| {
                        ui.checkbox(&mut self.state.settings.streaming_server_enabled, "Enabled");
                        ui.label("port");
                        ui.add(egui::DragValue::new(&mut self.state.settings.streaming_server_port).range(1..=65535));
                    });
                    ui.end_row();
                    ui.label("Remote API");
                    ui.horizontal(|ui| {
                        ui.checkbox(&mut self.state.settings.remote_server_enabled, "Enabled");
                        ui.label("port");
                        ui.add(egui::DragValue::new(&mut self.state.settings.remote_server_port).range(1..=65535));
                    });
                    ui.end_row();
                    ui.label("Max listeners per mount");
                    ui.add(egui::DragValue::new(&mut self.state.settings.max_listeners_per_mount).range(0..=1_000_000));
                    ui.end_row();
                    ui.label("Default monitoring password");
                    ui.add(egui::TextEdit::singleline(&mut self.state.settings.default_password).password(true));
                    ui.end_row();
                    ui.label("Default source password");
                    ui.add(egui::TextEdit::singleline(&mut self.state.settings.default_source_password).password(true));
                    ui.end_row();
                    ui.label("Master admin password");
                    ui.add(egui::TextEdit::singleline(&mut self.state.settings.master_admin_password).password(true));
                    ui.end_row();
                    ui.label("Public domain");
                    ui.text_edit_singleline(&mut self.state.settings.public_domain);
                    ui.end_row();
                    ui.label("Public protocol");
                    ui.text_edit_singleline(&mut self.state.settings.public_protocol);
                    ui.end_row();
                    ui.label("Trusted proxies (comma separated)");
                    ui.text_edit_singleline(&mut proxies);
                    ui.end_row();
                    ui.label("Theme");
                    ui.checkbox(&mut self.state.settings.dark_mode_enabled, "Dark mode");
                    ui.end_row();
                });
            ui.add_space(8.0);
            ui.horizontal(|ui| {
                if ui.button("Save settings").clicked() {
                    self.state.settings.trusted_proxies = proxies
                        .split(',')
                        .map(|s| s.trim().to_string())
                        .filter(|s| !s.is_empty())
                        .collect();
                    self.state.settings.master_admin_password_hash.clear();
                    apply_theme(ui.ctx(), self.state.settings.dark_mode_enabled);
                    match self.state.save_settings() {
                        Ok(()) => self.settings_message = Some("Settings saved.".into()),
                        Err(error) => self.settings_message = Some(format!("Could not save: {error}")),
                    }
                }
            });
        });
    }

    fn draw_about(&mut self, ui: &mut egui::Ui) {
        self.page_header(
            ui,
            "About RTSAS Rattle",
            "Version, Rattle core status, diagnostics and data folder.",
        );
        egui::Frame::group(ui.style()).inner_margin(12.0).show(ui, |ui| {
            ui.label(RichText::new("RTSAS Rattle Rust Host").size(22.0).strong());
            ui.label(format!("Version {VERSION} · native Rust host with the Rattle WebAssembly policy core"));
            ui.add_space(6.0);
            ui.label(
                RichText::new(if self.state.rattle.core_in_use() {
                    format!("Active · {}", self.state.rattle.core_version())
                } else {
                    "Fallback · managed reference".into()
                })
                .strong()
                .color(if self.state.rattle.core_in_use() {
                    ui.visuals().selection.bg_fill
                } else {
                    ui.visuals().warn_fg_color
                }),
            );
            ui.label(format!(
                "Fallback count: {} · Core errors: {}",
                self.state.rattle.fallback_count(),
                if self.state.rattle.core_error().is_empty() {
                    "none".into()
                } else {
                    self.state.rattle.core_error()
                }
            ));
            ui.label(
                RichText::new(
                    "The Rattle core owns pure policy: mount normalization, audio profiles, ICY framing, listener admission, RBAC, validation, probe order, CSV/header safety and TinyIce naming. The Rust host owns the UI, embedded streaming server, remote API, sockets, DPAPI, persistence and lifecycle.",
                )
                .color(ui.visuals().weak_text_color()),
            );
            ui.add_space(6.0);
            ui.horizontal(|ui| {
                if ui.button("Restart Rattle core").clicked() {
                    self.state.restart_rattle();
                }
                if ui.button("Copy diagnostics").clicked() {
                    let diagnostics = format!(
                        "RTSAS Rattle Rust Host {VERSION}\nRattle: {} ({})\nFallback: {}\nError: {}\nData: {}",
                        self.state.rattle.core_version(),
                        if self.state.rattle.core_in_use() { "active" } else { "fallback" },
                        self.state.rattle.fallback_count(),
                        self.state.rattle.core_error(),
                        self.state.config.data_dir.display()
                    );
                    ui.ctx().copy_text(diagnostics);
                }
                if ui.button("Open data folder").clicked() {
                    let _ = std::process::Command::new("explorer")
                        .arg(&self.state.config.data_dir)
                        .spawn();
                }
            });
        });
        ui.add_space(8.0);
        egui::Frame::group(ui.style()).inner_margin(12.0).show(ui, |ui| {
            ui.label(RichText::new("Data folder").size(17.0).strong());
            ui.label(self.state.config.data_dir.display().to_string());
            ui.label(
                RichText::new(
                    "Configuration, audit logs and 24-hour history stay in this folder. The original RTSAS data folder is never modified.",
                )
                .color(ui.visuals().weak_text_color()),
            );
        });
        ui.add_space(8.0);
        ui.label(
            RichText::new(
                "MIT License · RTSAS original © RadioTEDU · Rattle language and toolchain © Anthropic PBC (Apache-2.0, research preview, not security audited). This Rust host is an independent port and is not an official Anthropic product.",
            )
            .color(ui.visuals().weak_text_color()),
        );
    }
}

impl eframe::App for RustHostApp {
    fn ui(&mut self, ui: &mut egui::Ui, _frame: &mut eframe::Frame) {
        let ctx = ui.ctx().clone();
        self.state.auto_tick();
        ctx.request_repaint_after(Duration::from_millis(500));
        egui::Panel::left("sidebar")
            .resizable(false)
            .exact_size(205.0)
            .show_inside(ui, |ui| {
                egui::ScrollArea::vertical()
                    .auto_shrink([false, false])
                    .show(ui, |ui| {
                        self.draw_sidebar(ui);
                    });
            });
        egui::CentralPanel::default().show(ui, |ui| {
            egui::ScrollArea::vertical()
                .auto_shrink([false, false])
                .show(ui, |ui| {
                    self.draw_page(ui);
                });
        });
    }
}

fn apply_theme(ctx: &egui::Context, dark: bool) {
    let mut visuals = if dark {
        egui::Visuals::dark()
    } else {
        egui::Visuals::light()
    };
    if dark {
        visuals.panel_fill = Color32::from_rgb(16, 18, 22);
        visuals.window_fill = Color32::from_rgb(24, 27, 33);
        visuals.extreme_bg_color = Color32::from_rgb(12, 14, 18);
        visuals.widgets.noninteractive.bg_fill = Color32::from_rgb(28, 31, 38);
        visuals.widgets.inactive.bg_fill = Color32::from_rgb(38, 42, 50);
        visuals.selection.bg_fill = Color32::from_rgb(190, 96, 55);
    }
    ctx.set_visuals(visuals);
    ctx.all_styles_mut(|style| {
        style.spacing.item_spacing = egui::vec2(8.0, 6.0);
    });
}

fn permission_summary(permissions: &RemotePermissions) -> String {
    let mut parts = Vec::new();
    if permissions.can_view_status { parts.push("Status"); }
    if permissions.can_view_logs { parts.push("Logs"); }
    if permissions.can_view_listener_ips { parts.push("IPs"); }
    if permissions.can_refresh_streams { parts.push("Refresh"); }
    if permissions.can_manage_channels { parts.push("Manage"); }
    if permissions.can_view_audit_logs { parts.push("Audit"); }
    parts.join(", ")
}

fn chart(
    ui: &mut egui::Ui,
    title: &str,
    unit: &str,
    color: Color32,
    points: &[(f64, f64)],
    history: &[StreamSnapshotLog],
) {
    let (response, painter) = ui.allocate_painter(
        egui::vec2(ui.available_width(), 155.0),
        egui::Sense::hover(),
    );
    let rect = response.rect;
    let bg = ui.visuals().extreme_bg_color;
    let border = ui.visuals().widgets.noninteractive.bg_stroke.color;
    let muted = ui.visuals().weak_text_color();
    let text = ui.visuals().text_color();
    painter.rect_filled(rect, 6.0, bg);
    painter.rect_stroke(rect, 6.0, Stroke::new(1.0, border), egui::StrokeKind::Inside);
    painter.text(
        rect.left_top() + egui::vec2(10.0, 8.0),
        Align2::LEFT_TOP,
        title,
        FontId::proportional(12.5),
        text,
    );
    if points.is_empty() {
        painter.text(
            rect.center(),
            Align2::CENTER_CENTER,
            "No history yet — data appears after the first refreshes.",
            FontId::proportional(11.0),
            muted,
        );
        return;
    }
    let left = rect.left() + 42.0;
    let right = rect.right() - 12.0;
    let top = rect.top() + 32.0;
    let bottom = rect.bottom() - 18.0;
    if right <= left || bottom <= top {
        return;
    }
    let max_value = points
        .iter()
        .map(|(_, y)| *y)
        .fold(0.0_f64, f64::max)
        .max(1.0);
    let max_x = points
        .iter()
        .map(|(x, _)| *x)
        .fold(0.0_f64, f64::max)
        .max(1.0);
    for step in 0..=2 {
        let frac = step as f32 / 2.0;
        let y = bottom - (bottom - top) * frac;
        painter.line_segment(
            [egui::pos2(left, y), egui::pos2(right, y)],
            Stroke::new(1.0, border.gamma_multiply(0.55)),
        );
        let label = format!("{:.0}", max_value * frac as f64);
        painter.text(
            egui::pos2(left - 6.0, y),
            Align2::RIGHT_CENTER,
            label,
            FontId::proportional(9.0),
            muted,
        );
    }
    let mut previous: Option<egui::Pos2> = None;
    for (x, y) in points {
        let px = left + (right - left) * (*x / max_x) as f32;
        let py = bottom - (bottom - top) * (*y / max_value) as f32;
        let current = egui::pos2(px, py);
        if let Some(prev) = previous {
            painter.line_segment([prev, current], Stroke::new(2.0, color));
        }
        previous = Some(current);
    }
    if let (Some(first), Some(last)) = (history.first(), history.last()) {
        painter.text(
            egui::pos2(left, rect.bottom() - 4.0),
            Align2::LEFT_BOTTOM,
            first.timestamp.format("%H:%M").to_string(),
            FontId::proportional(9.0),
            muted,
        );
        painter.text(
            egui::pos2(right, rect.bottom() - 4.0),
            Align2::RIGHT_BOTTOM,
            last.timestamp.format("%H:%M").to_string(),
            FontId::proportional(9.0),
            muted,
        );
    }
    painter.text(
        egui::pos2(rect.left() + 10.0, rect.bottom() - 4.0),
        Align2::LEFT_BOTTOM,
        unit,
        FontId::proportional(9.0),
        muted,
    );
}
