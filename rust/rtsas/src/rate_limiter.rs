use std::collections::HashMap;
use std::sync::Mutex;
use std::time::{Duration, Instant};

pub struct RateLimiterService {
    max_attempts: usize,
    window: Duration,
    attempts: Mutex<HashMap<String, Vec<Instant>>>,
}

impl RateLimiterService {
    pub fn new(max_attempts: usize, window_seconds: u64) -> Self {
        Self {
            max_attempts,
            window: Duration::from_secs(window_seconds),
            attempts: Mutex::new(HashMap::new()),
        }
    }

    pub fn is_blocked(&self, ip: &str) -> bool {
        let mut map = self.attempts.lock().unwrap();
        let now = Instant::now();
        if let Some(list) = map.get_mut(ip) {
            list.retain(|&t| now.duration_since(t) < self.window);
            return list.len() >= self.max_attempts;
        }
        false
    }

    pub fn record_failure(&self, ip: &str) {
        let mut map = self.attempts.lock().unwrap();
        let now = Instant::now();
        let list = map.entry(ip.to_string()).or_default();
        list.retain(|&t| now.duration_since(t) < self.window);
        list.push(now);
    }

    pub fn record_success(&self, ip: &str) {
        let mut map = self.attempts.lock().unwrap();
        map.remove(ip);
    }
}
