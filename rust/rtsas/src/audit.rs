use crate::models::{AuditCategory, AuditLogEntry};
use chrono::Utc;
use std::collections::VecDeque;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use uuid::Uuid;

const MAX_AUDIT_ENTRIES: usize = 500;

pub struct AuditLogService {
    entries: Mutex<VecDeque<AuditLogEntry>>,
    storage_path: Option<PathBuf>,
}

impl Default for AuditLogService {
    fn default() -> Self {
        Self::new()
    }
}

impl AuditLogService {
    pub fn new() -> Self {
        Self {
            entries: Mutex::new(VecDeque::with_capacity(MAX_AUDIT_ENTRIES)),
            storage_path: None,
        }
    }

    pub fn with_path(path: PathBuf) -> Self {
        let mut queue = VecDeque::with_capacity(MAX_AUDIT_ENTRIES);
        if path.exists() {
            if let Ok(raw) = fs::read_to_string(&path) {
                if let Ok(list) = serde_json::from_str::<Vec<AuditLogEntry>>(&raw) {
                    for entry in list.into_iter().take(MAX_AUDIT_ENTRIES) {
                        queue.push_back(entry);
                    }
                }
            }
        }
        Self {
            entries: Mutex::new(queue),
            storage_path: Some(path),
        }
    }

    pub fn log(
        &self,
        category: AuditCategory,
        channel_name: impl Into<String>,
        action: impl Into<String>,
        details: impl Into<String>,
    ) {
        let entry = AuditLogEntry {
            id: Uuid::new_v4(),
            timestamp: Utc::now(),
            category,
            channel_name: channel_name.into(),
            action: action.into(),
            details: details.into(),
        };
        let snapshot: Option<Vec<AuditLogEntry>> = {
            let mut guard = self.entries.lock().unwrap();
            if guard.len() >= MAX_AUDIT_ENTRIES {
                guard.pop_back();
            }
            guard.push_front(entry);
            self.storage_path
                .as_ref()
                .map(|_| guard.iter().cloned().collect())
        };

        if let (Some(path), Some(entries)) = (&self.storage_path, snapshot) {
            if let Ok(json) = serde_json::to_string_pretty(&entries) {
                let _ = write_atomic(path, &json);
            }
        }
    }

    pub fn get_entries(&self) -> Vec<AuditLogEntry> {
        let guard = self.entries.lock().unwrap();
        guard.iter().cloned().collect()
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
        .unwrap_or("audit_logs.json");
    let tmp_path = path.with_file_name(format!("{}.tmp", file_name));
    fs::write(&tmp_path, content)?;
    fs::rename(&tmp_path, path)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_audit_persistence_roundtrip() {
        let dir = std::env::temp_dir().join(format!("rtsas_audit_test_{}", Uuid::new_v4()));
        let path = dir.join("audit_logs.json");

        {
            let svc = AuditLogService::with_path(path.clone());
            svc.log(
                AuditCategory::ChannelManagement,
                "RadioTEDU",
                "Channel Added",
                "Mount /live",
            );
        }

        let reloaded = AuditLogService::with_path(path);
        let entries = reloaded.get_entries();
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].channel_name, "RadioTEDU");
        assert_eq!(entries[0].action, "Channel Added");

        let _ = fs::remove_dir_all(&dir);
    }
}
