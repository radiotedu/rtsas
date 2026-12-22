use crate::model::{
    AuditCategory, AuditLogEntry, Stream24HourMetrics, StreamSnapshotLog, StreamStatus,
};
use chrono::{Duration, Local};
use std::collections::HashMap;
use std::fs;
use std::path::PathBuf;
use uuid::Uuid;

pub struct AuditStore {
    entries: Vec<AuditLogEntry>,
    path: PathBuf,
}

impl AuditStore {
    pub fn new(data_dir: &PathBuf) -> Self {
        let path = data_dir.join("audit_logs.json");
        let mut entries = fs::read_to_string(&path)
            .ok()
            .and_then(|json| serde_json::from_str::<Vec<AuditLogEntry>>(&json).ok())
            .unwrap_or_default();
        if entries.is_empty() {
            entries.push(AuditLogEntry {
                category: AuditCategory::System,
                action: "System Initialized".into(),
                details: "RTSAS Rattle Rust Edition started.".into(),
                ..Default::default()
            });
        }
        let store = Self { entries, path };
        store.save();
        store
    }

    pub fn log(&mut self, category: AuditCategory, channel: &str, action: &str, details: &str) {
        self.entries.push(AuditLogEntry {
            category,
            channel_name: channel.to_string(),
            action: action.to_string(),
            details: details.to_string(),
            ..Default::default()
        });
        if self.entries.len() > 2000 {
            let drop = self.entries.len() - 2000;
            self.entries.drain(..drop);
        }
        self.save();
    }

    pub fn entries_desc(&self) -> Vec<AuditLogEntry> {
        let mut copy = self.entries.clone();
        copy.sort_by(|a, b| b.timestamp.cmp(&a.timestamp));
        copy
    }

    pub fn clear(&mut self) {
        self.entries.clear();
        self.save();
        self.log(
            AuditCategory::System,
            "",
            "Logs Cleared",
            "Audit log console history was cleared by user.",
        );
    }

    fn save(&self) {
        if let Ok(json) = serde_json::to_string_pretty(&self.entries) {
            let temp = self.path.with_extension("json.tmp");
            if fs::write(&temp, json).is_ok() {
                let _ = fs::rename(&temp, &self.path);
            }
        }
    }
}

pub struct HistoryStore {
    history: HashMap<Uuid, Vec<StreamSnapshotLog>>,
    path: PathBuf,
}

impl HistoryStore {
    pub fn new(data_dir: &PathBuf) -> Self {
        let path = data_dir.join("history_24h.json");
        let mut history = fs::read_to_string(&path)
            .ok()
            .and_then(|json| serde_json::from_str::<HashMap<Uuid, Vec<StreamSnapshotLog>>>(&json).ok())
            .unwrap_or_default();
        for logs in history.values_mut() {
            prune(logs);
        }
        Self { history, path }
    }

    pub fn record(&mut self, channel_id: Uuid, status: &StreamStatus, interval_seconds: i32) {
        let logs = self.history.entry(channel_id).or_default();
        let mut mega_bytes = 0.0;
        if status.is_online && status.bit_rate_kbps > 0 && status.concurrent_listeners > 0 {
            let bytes_per_sec = status.bit_rate_kbps as f64 * 1000.0 / 8.0
                * status.concurrent_listeners as f64;
            mega_bytes = bytes_per_sec * interval_seconds.max(0) as f64 / (1024.0 * 1024.0);
        }
        logs.push(StreamSnapshotLog {
            timestamp: Local::now(),
            channel_id,
            is_online: status.is_online,
            listeners: status.concurrent_listeners,
            bit_rate_kbps: status.bit_rate_kbps,
            latency_ms: status.latency_ms,
            mega_bytes_transferred: mega_bytes,
            song_title: status.stream_title.clone(),
            status_message: status.status_message.clone(),
        });
        prune(logs);
    }

    pub fn get_24h(&self, channel_id: Uuid) -> Vec<StreamSnapshotLog> {
        let mut logs = self.history.get(&channel_id).cloned().unwrap_or_default();
        logs.sort_by(|a, b| a.timestamp.cmp(&b.timestamp));
        logs
    }

    pub fn metrics(&self, channel_id: Uuid) -> Stream24HourMetrics {
        let logs = self.get_24h(channel_id);
        if logs.is_empty() {
            return Stream24HourMetrics::default();
        }
        let online: Vec<&StreamSnapshotLog> = logs.iter().filter(|l| l.is_online).collect();
        let peak = logs.iter().map(|l| l.listeners).max().unwrap_or(0);
        let min = online.iter().map(|l| l.listeners).min().unwrap_or(0);
        let average = if online.is_empty() {
            0.0
        } else {
            round1(
                online.iter().map(|l| l.listeners as f64).sum::<f64>() / online.len() as f64,
            )
        };
        let total_mb = round2(logs.iter().map(|l| l.mega_bytes_transferred).sum());
        let uptime = round1(online.len() as f64 / logs.len() as f64 * 100.0);
        let latency = if online.is_empty() {
            0.0
        } else {
            round1(
                online.iter().map(|l| l.latency_ms as f64).sum::<f64>() / online.len() as f64,
            )
        };
        Stream24HourMetrics {
            peak_listeners: peak,
            average_listeners: average,
            min_listeners: min,
            total_mega_bytes_transferred: total_mb,
            uptime_percentage: uptime,
            average_latency_ms: latency,
            total_snapshots: logs.len() as i32,
        }
    }

    pub fn save(&self) {
        if let Ok(json) = serde_json::to_string_pretty(&self.history) {
            let temp = self.path.with_extension("json.tmp");
            if fs::write(&temp, json).is_ok() {
                let _ = fs::rename(&temp, &self.path);
            }
        }
    }
}

fn prune(logs: &mut Vec<StreamSnapshotLog>) {
    let cutoff = Local::now() - Duration::hours(24);
    logs.retain(|l| l.timestamp >= cutoff);
}

fn round1(value: f64) -> f64 {
    (value * 10.0).round() / 10.0
}

fn round2(value: f64) -> f64 {
    (value * 100.0).round() / 100.0
}
