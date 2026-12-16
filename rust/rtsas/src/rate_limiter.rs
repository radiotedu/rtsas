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
            if list.is_empty() {
                map.remove(ip);
                return false;
            }
            return list.len() >= self.max_attempts;
        }
        false
    }

    pub fn record_failure(&self, ip: &str) {
        let mut map = self.attempts.lock().unwrap();
        let now = Instant::now();
        if map.len() >= 1024 {
            map.retain(|_, v| {
                v.retain(|&t| now.duration_since(t) < self.window);
                !v.is_empty()
            });
        }
        let list = map.entry(ip.to_string()).or_default();
        list.retain(|&t| now.duration_since(t) < self.window);
        list.push(now);
    }

    pub fn record_success(&self, ip: &str) {
        let mut map = self.attempts.lock().unwrap();
        map.remove(ip);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_rate_limiter_blocks_and_resets() {
        let rl = RateLimiterService::new(2, 60);
        assert!(!rl.is_blocked("198.51.100.1"));
        rl.record_failure("198.51.100.1");
        assert!(!rl.is_blocked("198.51.100.1"));
        rl.record_failure("198.51.100.1");
        assert!(rl.is_blocked("198.51.100.1"));
        rl.record_success("198.51.100.1");
        assert!(!rl.is_blocked("198.51.100.1"));
    }

    #[test]
    fn test_rate_limiter_evicts_expired_keys() {
        let rl = RateLimiterService::new(2, 0);
        rl.record_failure("198.51.100.2");
        assert!(!rl.is_blocked("198.51.100.2"));
        assert!(rl.attempts.lock().unwrap().is_empty());
    }
}
