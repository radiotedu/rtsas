use chrono::Utc;
use std::net::IpAddr;
use std::sync::{Arc, RwLock};
use std::time::Duration;

pub struct WebhookService {
    client: reqwest::Client,
    url: RwLock<String>,
}

impl WebhookService {
    pub fn new(url: String) -> Arc<Self> {
        let client = reqwest::Client::builder()
            .redirect(reqwest::redirect::Policy::none())
            .timeout(Duration::from_secs(5))
            .build()
            .expect("webhook reqwest client");
        Arc::new(Self {
            client,
            url: RwLock::new(url),
        })
    }

    pub fn dispatch_event(self: &Arc<Self>, event_type: &str, data: serde_json::Value) {
        let raw_url = self.url.read().unwrap().trim().to_string();
        if raw_url.is_empty() {
            return;
        }

        let parsed = match validate_webhook_url(&raw_url) {
            Ok(u) => u,
            Err(reason) => {
                tracing::warn!("Blocked webhook URL: {}", reason);
                return;
            }
        };

        let svc = Arc::clone(self);
        let ev = event_type.to_string();
        tokio::spawn(async move {
            let Some(host) = parsed.host_str() else {
                tracing::warn!("Blocked webhook without host");
                return;
            };
            let clean_host = host.trim_matches(|c| c == '[' || c == ']');
            if clean_host.parse::<IpAddr>().is_err() {
                let port = parsed.port_or_known_default().unwrap_or(443);
                match tokio::net::lookup_host((clean_host, port)).await {
                    Ok(addrs) => {
                        let resolved: Vec<IpAddr> = addrs.map(|a| a.ip()).collect();
                        if resolved.is_empty()
                            || resolved.iter().any(|ip| is_private_or_restricted_ip(*ip))
                        {
                            tracing::warn!(
                                "Blocked webhook DNS resolution for '{}'",
                                clean_host
                            );
                            return;
                        }
                    }
                    Err(e) => {
                        tracing::warn!("Webhook DNS lookup failed for '{}': {}", clean_host, e);
                        return;
                    }
                }
            }

            let payload = serde_json::json!({
                "event": ev,
                "timestamp": Utc::now().to_rfc3339(),
                "server": "RTSAS",
                "data": data
            });

            let retry_delays_ms = [250u64, 500u64];
            for attempt in 0..=retry_delays_ms.len() {
                match svc.client.post(parsed.clone()).json(&payload).send().await {
                    Ok(resp) if !resp.status().is_server_error() => {
                        if !resp.status().is_success() {
                            tracing::warn!(
                                "Webhook returned HTTP {}",
                                resp.status().as_u16()
                            );
                        }
                        return;
                    }
                    Ok(resp) => {
                        if attempt == retry_delays_ms.len() {
                            tracing::warn!(
                                "Webhook failed after retries with HTTP {}",
                                resp.status().as_u16()
                            );
                            return;
                        }
                    }
                    Err(e) => {
                        if attempt == retry_delays_ms.len() {
                            tracing::warn!("Webhook request failed after retries: {}", e);
                            return;
                        }
                    }
                }

                tokio::time::sleep(Duration::from_millis(retry_delays_ms[attempt])).await;
            }
        });
    }
}

pub fn validate_webhook_url(raw: &str) -> Result<reqwest::Url, String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err("Webhook URL is empty.".to_string());
    }
    let parsed =
        reqwest::Url::parse(trimmed).map_err(|e| format!("Webhook URL is malformed: {}", e))?;
    if parsed.scheme() != "http" && parsed.scheme() != "https" {
        return Err("Webhook URL must use http or https.".to_string());
    }
    if !parsed.username().is_empty() || parsed.password().is_some() {
        return Err("Webhook URL must not contain embedded credentials.".to_string());
    }
    let host = parsed
        .host_str()
        .ok_or_else(|| "Webhook URL host is missing.".to_string())?;
    let lower = host.to_ascii_lowercase();
    if lower == "localhost"
        || lower.ends_with(".localhost")
        || lower.ends_with(".local")
        || lower.ends_with(".internal")
    {
        return Err("Webhook URL cannot target local or internal hostnames.".to_string());
    }
    let clean_host = host.trim_matches(|c| c == '[' || c == ']');
    if let Ok(ip) = clean_host.parse::<IpAddr>() {
        if is_private_or_restricted_ip(ip) {
            return Err(
                "Webhook URL cannot target private, loopback, or link-local IP addresses."
                    .to_string(),
            );
        }
    }
    Ok(parsed)
}

pub fn is_private_or_restricted_ip(ip: IpAddr) -> bool {
    match ip {
        IpAddr::V4(v4) => is_private_or_restricted_v4(v4),
        IpAddr::V6(v6) => {
            if let Some(mapped) = v6.to_ipv4_mapped() {
                return is_private_or_restricted_v4(mapped);
            }
            if v6.is_loopback() || v6.is_unspecified() || v6.is_multicast() {
                return true;
            }
            let segs = v6.segments();
            (segs[0] & 0xfe00) == 0xfc00 || (segs[0] & 0xffc0) == 0xfe80
        }
    }
}

fn is_private_or_restricted_v4(v4: std::net::Ipv4Addr) -> bool {
    let b = v4.octets();
    b[0] == 0
        || b[0] == 10
        || (b[0] == 100 && (64..=127).contains(&b[1]))
        || b[0] == 127
        || (b[0] == 169 && b[1] == 254)
        || (b[0] == 172 && (16..=31).contains(&b[1]))
        || (b[0] == 192 && b[1] == 168)
        || b[0] >= 224
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_validate_webhook_url_blocks_ssrf_and_allows_public() {
        for bad in [
            "file:///etc/passwd",
            "ftp://example.com/hook",
            "http://127.0.0.1/hook",
            "http://169.254.169.254/latest/meta-data",
            "http://10.0.0.1/hook",
            "http://localhost:8080/api",
            "http://[::1]/hook",
            "https://user:pass@example.com/hook",
        ] {
            assert!(validate_webhook_url(bad).is_err(), "Expected block for {}", bad);
        }

        assert!(validate_webhook_url("https://hooks.example.com/webhook").is_ok());
    }

    #[test]
    fn test_is_private_or_restricted_ip_blocks_internal_and_mapped_ipv6() {
        assert!(is_private_or_restricted_ip("127.0.0.1".parse().unwrap()));
        assert!(is_private_or_restricted_ip("169.254.169.254".parse().unwrap()));
        assert!(is_private_or_restricted_ip("::1".parse().unwrap()));
        assert!(is_private_or_restricted_ip("fe80::1".parse().unwrap()));
        assert!(is_private_or_restricted_ip("::ffff:169.254.169.254".parse().unwrap()));
        assert!(!is_private_or_restricted_ip("93.184.216.34".parse().unwrap()));
    }
}
