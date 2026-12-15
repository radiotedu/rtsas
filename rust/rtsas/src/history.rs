use crate::models::{Stream24HourMetrics, StreamSnapshotLog, StreamStatus};
use chrono::{Duration, Utc};
use std::collections::{HashMap, VecDeque};
use std::sync::Mutex;
use uuid::Uuid;

const MAX_SNAPSHOTS_PER_CHANNEL: usize = 2000;

pub struct StreamHistoryService {
    snapshots: Mutex<HashMap<Uuid, VecDeque<StreamSnapshotLog>>>,
}

impl StreamHistoryService {
    pub fn new() -> Self {
        Self {
            snapshots: Mutex::new(HashMap::new()),
        }
    }

    pub fn record_snapshot(&self, status: &StreamStatus, polling_interval_secs: u64) {
        let mb_transferred = if status.is_online && status.bit_rate_kbps > 0 && status.concurrent_listeners > 0 {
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

        let mut map = self.snapshots.lock().unwrap();
        let queue = map.entry(status.channel_id).or_default();
        if queue.len() >= MAX_SNAPSHOTS_PER_CHANNEL {
            queue.pop_front();
        }
        queue.push_back(log);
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
        let online_count = history.iter().filter(|s| s.is_online).count();
        let peak_listeners = history.iter().map(|s| s.listeners).max().unwrap_or(0);
        let min_listeners = history.iter().map(|s| s.listeners).min().unwrap_or(0);
        let avg_listeners =
            history.iter().map(|s| s.listeners as f64).sum::<f64>() / total as f64;
        let total_mb = history.iter().map(|s| s.mega_bytes_transferred).sum::<f64>();
        let avg_latency =
            history.iter().map(|s| s.latency_ms as f64).sum::<f64>() / total as f64;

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
