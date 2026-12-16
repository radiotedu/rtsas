use crate::models::{Stream24HourMetrics, StreamSnapshotLog, StreamStatus};
use chrono::{Duration, Utc};
use std::collections::{HashMap, VecDeque};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use uuid::Uuid;

const MAX_SNAPSHOTS_PER_CHANNEL: usize = 2000;

pub struct StreamHistoryService {
    snapshots: Mutex<HashMap<Uuid, VecDeque<StreamSnapshotLog>>>,
    storage_path: Option<PathBuf>,
}

impl Default for StreamHistoryService {
    fn default() -> Self {
        Self::new()
    }
}

impl StreamHistoryService {
    pub fn new() -> Self {
        Self {
            snapshots: Mutex::new(HashMap::new()),
            storage_path: None,
        }
    }

    pub fn with_path(path: PathBuf) -> Self {
        let mut loaded: HashMap<Uuid, VecDeque<StreamSnapshotLog>> = HashMap::new();
        let cutoff = Utc::now() - Duration::hours(24);
        if path.exists() {
            if let Ok(raw) = fs::read_to_string(&path) {
                if let Ok(parsed) =
                    serde_json::from_str::<HashMap<Uuid, Vec<StreamSnapshotLog>>>(&raw)
                {
                    for (id, list) in parsed {
                        let mut queue: VecDeque<StreamSnapshotLog> =
                            list.into_iter().filter(|s| s.timestamp >= cutoff).collect();
                        while queue.len() > MAX_SNAPSHOTS_PER_CHANNEL {
                            queue.pop_front();
                        }
                        if !queue.is_empty() {
                            loaded.insert(id, queue);
                        }
                    }
                }
            }
        }
        Self {
            snapshots: Mutex::new(loaded),
            storage_path: Some(path),
        }
    }

    pub fn record_snapshot(&self, status: &StreamStatus, polling_interval_secs: u64) {
        let mb_transferred =
            if status.is_online && status.bit_rate_kbps > 0 && status.concurrent_listeners > 0 {
                let bytes_per_sec = (status.bit_rate_kbps as f64 * 1000.0) / 8.0;
                (bytes_per_sec * polling_interval_secs as f64 * status.concurrent_listeners as f64)
                    / (1024.0 * 1024.0)
            } else {
                0.0
            };

        let log = StreamSnapshotLog {
            timestamp: Utc::now(),
            channel_id: status.channel_id,
            is_online: status.is_online,
            listeners: status.concurrent_listeners,
            bit_rate_kbps: status.bit_rate_kbps,
            latency_ms: status.latency_ms,
            mega_bytes_transferred: mb_transferred,
            song_title: status.stream_title.clone(),
            status_message: status.status_message.clone(),
        };

        let cutoff = Utc::now() - Duration::hours(24);
        let mut map = self.snapshots.lock().unwrap();
        let queue = map.entry(status.channel_id).or_default();
        while queue
            .front()
            .map(|front| front.timestamp < cutoff)
            .unwrap_or(false)
        {
            queue.pop_front();
        }
        if queue.len() >= MAX_SNAPSHOTS_PER_CHANNEL {
            queue.pop_front();
        }
        queue.push_back(log);
    }

    pub fn remove_channel(&self, channel_id: Uuid) {
        self.snapshots.lock().unwrap().remove(&channel_id);
        self.save_history();
    }

    pub fn save_history(&self) {
        let Some(ref path) = self.storage_path else {
            return;
        };
        let cutoff = Utc::now() - Duration::hours(24);
        let serializable: HashMap<Uuid, Vec<StreamSnapshotLog>> = {
            let map = self.snapshots.lock().unwrap();
            map.iter()
                .map(|(k, v)| {
                    let filtered: Vec<StreamSnapshotLog> =
                        v.iter().filter(|s| s.timestamp >= cutoff).cloned().collect();
                    (*k, filtered)
                })
                .filter(|(_, v)| !v.is_empty())
                .collect()
        };
        if let Ok(json) = serde_json::to_string_pretty(&serializable) {
            let _ = write_atomic(path, &json);
        }
    }

    pub fn get_24h_history(&self, channel_id: Uuid) -> Vec<StreamSnapshotLog> {
        let cutoff = Utc::now() - Duration::hours(24);
        let map = self.snapshots.lock().unwrap();
        let Some(queue) = map.get(&channel_id) else {
            return Vec::new();
        };
        queue
            .iter()
            .filter(|s| s.timestamp >= cutoff)
            .cloned()
            .collect()
    }

    pub fn get_metrics_summary(&self, channel_id: Uuid) -> Stream24HourMetrics {
        let history = self.get_24h_history(channel_id);
        if history.is_empty() {
            return Stream24HourMetrics::default();
        }

        let total = history.len();
        let online_logs: Vec<&StreamSnapshotLog> = history.iter().filter(|s| s.is_online).collect();
        let online_count = online_logs.len();
        let peak_listeners = history.iter().map(|s| s.listeners).max().unwrap_or(0);
        let min_listeners = online_logs.iter().map(|s| s.listeners).min().unwrap_or(0);
        let avg_listeners = if online_logs.is_empty() {
            0.0
        } else {
            online_logs.iter().map(|s| s.listeners as f64).sum::<f64>() / online_logs.len() as f64
        };
        let total_mb = history.iter().map(|s| s.mega_bytes_transferred).sum::<f64>();
        let avg_latency = if online_logs.is_empty() {
            0.0
        } else {
            online_logs
                .iter()
                .map(|s| s.latency_ms as f64)
                .sum::<f64>()
                / online_logs.len() as f64
        };

        Stream24HourMetrics {
            peak_listeners,
            average_listeners: (avg_listeners * 100.0).round() / 100.0,
            min_listeners,
            total_mega_bytes_transferred: (total_mb * 100.0).round() / 100.0,
            uptime_percentage: ((online_count as f64 / total as f64) * 10000.0).round() / 100.0,
            average_latency_ms: (avg_latency * 100.0).round() / 100.0,
            total_snapshots: total,
        }
    }
}

fn write_atomic(path: &Path, content: &str) -> std::io::Result<()> {
    if let Some(parent) = path.parent() {
        if !parent.as_os_str().is_empty() {
            fs::create_dir_all(parent)?;
        }
    }
    let file_name = path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("history_24h.json");
    let tmp_path = path.with_file_name(format!("{}.tmp", file_name));
    fs::write(&tmp_path, content)?;
    fs::rename(&tmp_path, path)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_history_persistence_and_online_only_metrics() {
        let dir = std::env::temp_dir().join(format!("rtsas_hist_test_{}", Uuid::new_v4()));
        let path = dir.join("history_24h.json");
        let ch_id = Uuid::new_v4();

        {
            let svc = StreamHistoryService::with_path(path.clone());
            let mut online_low = StreamStatus::offline(ch_id, "Online", 20);
            online_low.is_online = true;
            online_low.concurrent_listeners = 10;
            online_low.bit_rate_kbps = 128;

            let mut online_high = StreamStatus::offline(ch_id, "Online", 40);
            online_high.is_online = true;
            online_high.concurrent_listeners = 30;
            online_high.bit_rate_kbps = 128;

            let offline = StreamStatus::offline(ch_id, "Offline", 100);

            svc.record_snapshot(&online_low, 5);
            svc.record_snapshot(&online_high, 5);
            svc.record_snapshot(&offline, 5);
            svc.save_history();

            let metrics = svc.get_metrics_summary(ch_id);
            assert_eq!(metrics.min_listeners, 10);
            assert_eq!(metrics.peak_listeners, 30);
            assert!((metrics.average_listeners - 20.0).abs() < 0.01);
            assert!((metrics.average_latency_ms - 30.0).abs() < 0.01);
            assert_eq!(metrics.total_snapshots, 3);
        }

        let reloaded = StreamHistoryService::with_path(path);
        assert_eq!(reloaded.get_24h_history(ch_id).len(), 3);

        let _ = fs::remove_dir_all(&dir);
    }
}
