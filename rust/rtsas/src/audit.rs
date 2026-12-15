use crate::models::{AuditCategory, AuditLogEntry};
use chrono::Utc;
use std::collections::VecDeque;
use std::sync::Mutex;
use uuid::Uuid;

const MAX_AUDIT_ENTRIES: usize = 500;

pub struct AuditLogService {
    entries: Mutex<VecDeque<AuditLogEntry>>,
}

impl AuditLogService {
    pub fn new() -> Self {
        Self {
            entries: Mutex::new(VecDeque::with_capacity(MAX_AUDIT_ENTRIES)),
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
        let mut guard = self.entries.lock().unwrap();
        if guard.len() >= MAX_AUDIT_ENTRIES {
            guard.pop_back();
        }
        guard.push_front(entry);
    }

    pub fn get_entries(&self) -> Vec<AuditLogEntry> {
        let guard = self.entries.lock().unwrap();
        guard.iter().cloned().collect()
    }
}
