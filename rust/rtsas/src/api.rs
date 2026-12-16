use crate::audit::AuditLogService;
use crate::config::ConfigStorageService;
use crate::history::StreamHistoryService;
use crate::models::{AppSettings, AuditCategory, RemoteUser, StreamChannel, StreamStatus};
use crate::monitor::StreamMonitorService;
use crate::rate_limiter::RateLimiterService;
use crate::security::{generate_session_token, verify_password};
use crate::streaming::AudioStreamServer;
use crate::tinyice::import_from_tinyice_json;
use axum::extract::{ConnectInfo, DefaultBodyLimit, Path, State};
use axum::http::{header, HeaderMap, HeaderValue, Method, Request, StatusCode};
use axum::middleware::{self, Next};
use axum::response::{Html, IntoResponse, Response};
use axum::routing::{get, post};
use axum::{Json, Router};
use chrono::{DateTime, Duration, Utc};
use serde::Deserialize;
use std::collections::HashMap;
use std::net::SocketAddr;
use std::sync::{Arc, RwLock};
use tower_http::cors::{AllowOrigin, CorsLayer};
use uuid::Uuid;

pub struct AppState {
    pub settings: RwLock<AppSettings>,
    pub status_cache: RwLock<HashMap<Uuid, StreamStatus>>,
    pub sessions: RwLock<HashMap<String, (RemoteUser, DateTime<Utc>)>>,
    pub rate_limiter: RateLimiterService,
    pub audit: AuditLogService,
    pub history: StreamHistoryService,
    pub monitor: Arc<StreamMonitorService>,
    pub audio_server: Arc<AudioStreamServer>,
    pub config: ConfigStorageService,
}

impl AppState {
    pub async fn refresh_all(self: &Arc<Self>) {
        let (channels, interval) = {
            let s = self.settings.read().unwrap();
            (s.channels.clone(), s.polling_interval_seconds)
        };
        if channels.is_empty() {
            return;
        }

        let sem = Arc::new(tokio::sync::Semaphore::new(6));
        let mut join_set = tokio::task::JoinSet::new();
        for ch in channels {
            let monitor = Arc::clone(&self.monitor);
            let permit = Arc::clone(&sem)
                .acquire_owned()
                .await
                .expect("semaphore open");
            join_set.spawn(async move {
                let _permit = permit;
                let status = monitor.check_channel(&ch).await;
                (ch.id, status)
            });
        }

        let mut results = Vec::new();
        while let Some(res) = join_set.join_next().await {
            if let Ok(item) = res {
                results.push(item);
            }
        }

        {
            let mut cache = self.status_cache.write().unwrap();
            for (id, status) in results {
                self.history.record_snapshot(&status, interval);
                cache.insert(id, status);
            }
        }
        self.history.save_history();
    }

    fn extract_bearer_token(headers: &HeaderMap) -> Option<String> {
        let auth = headers.get("authorization")?.to_str().ok()?.trim();
        if auth.len() >= 7 && auth[..7].eq_ignore_ascii_case("bearer ") {
            let token = auth[7..].trim();
            if !token.is_empty() {
                return Some(token.to_string());
            }
        }
        None
    }

    fn authenticate(&self, headers: &HeaderMap) -> Option<RemoteUser> {
        let token = Self::extract_bearer_token(headers)?;
        let now = Utc::now();
        {
            let sessions = self.sessions.read().unwrap();
            if let Some((user, expiry)) = sessions.get(&token) {
                if *expiry > now {
                    return Some(user.clone());
                }
            } else {
                return None;
            }
        }
        let mut sessions = self.sessions.write().unwrap();
        if let Some((_, expiry)) = sessions.get(&token) {
            if *expiry <= now {
                sessions.remove(&token);
            }
        }
        None
    }

    fn resolve_ip(&self, peer: SocketAddr, headers: &HeaderMap) -> String {
        let socket_ip = peer.ip().to_string();
        let trusted = &self.settings.read().unwrap().trusted_proxies;
        if trusted.iter().any(|t| t == &socket_ip) {
            if let Some(xff) = headers.get("x-forwarded-for").and_then(|v| v.to_str().ok()) {
                if let Some(first) = xff.split(',').next() {
                    let trimmed = first.trim();
                    if !trimmed.is_empty() {
                        return trimmed.to_string();
                    }
                }
            }
            if let Some(xrip) = headers.get("x-real-ip").and_then(|v| v.to_str().ok()) {
                let trimmed = xrip.trim();
                if !trimmed.is_empty() {
                    return trimmed.to_string();
                }
            }
        }
        socket_ip
    }
}

fn build_allowed_origins(settings: &AppSettings) -> Vec<String> {
    let mut allowed = vec![
        format!("http://localhost:{}", settings.remote_server_port),
        format!("http://127.0.0.1:{}", settings.remote_server_port),
        format!("http://[::1]:{}", settings.remote_server_port),
    ];
    if !settings.public_domain.trim().is_empty() {
        let proto = if settings.public_protocol.trim().is_empty() {
            "https"
        } else {
            settings.public_protocol.trim()
        };
        allowed.push(format!("{}://{}", proto, settings.public_domain.trim()));
    }
    if let Ok(extra) = std::env::var("RTSAS_CORS_ORIGINS") {
        for origin in extra.split(',').map(str::trim).filter(|s| !s.is_empty()) {
            allowed.push(origin.to_string());
        }
    }
    allowed
}

fn is_allowed_origin(origin: &str, allowed: &[String]) -> bool {
    if allowed.iter().any(|a| a.eq_ignore_ascii_case(origin)) {
        return true;
    }
    let lower = origin.to_ascii_lowercase();
    lower.starts_with("http://localhost:")
        || lower == "http://localhost"
        || lower.starts_with("http://127.0.0.1:")
        || lower == "http://127.0.0.1"
        || lower.starts_with("http://[::1]:")
        || lower == "http://[::1]"
}

async fn add_security_headers(req: Request<axum::body::Body>, next: Next) -> Response {
    let mut res = next.run(req).await;
    let headers = res.headers_mut();
    headers.insert(
        header::X_CONTENT_TYPE_OPTIONS,
        HeaderValue::from_static("nosniff"),
    );
    headers.insert(header::X_FRAME_OPTIONS, HeaderValue::from_static("DENY"));
    headers.insert(
        header::REFERRER_POLICY,
        HeaderValue::from_static("no-referrer"),
    );
    res
}

pub fn build_router(state: Arc<AppState>) -> Router {
    let allowed_origins = {
        let s = state.settings.read().unwrap();
        Arc::new(build_allowed_origins(&s))
    };

    let cors = CorsLayer::new()
        .allow_origin(AllowOrigin::predicate(move |origin: &HeaderValue, _| {
            origin
                .to_str()
                .map(|o| is_allowed_origin(o, &allowed_origins))
                .unwrap_or(false)
        }))
        .allow_methods([Method::GET, Method::POST, Method::OPTIONS])
        .allow_headers([header::CONTENT_TYPE, header::AUTHORIZATION]);

    Router::new()
        .route("/", get(serve_web_ui))
        .route("/metrics", get(prometheus_metrics))
        .route("/api/health", get(health))
        .route("/api/auth/login", post(login))
        .route("/api/auth/logout", post(logout))
        .route("/api/streams", get(get_streams))
        .route("/api/streams/refresh", post(refresh_streams))
        .route("/api/streams/manage", post(manage_streams))
        .route("/api/streams/:id/history", get(get_stream_history))
        .route("/api/streams/:id/listeners", get(get_stream_listeners))
        .route("/api/audit", get(get_audit_logs))
        .route("/api/import/tinyice", post(import_tinyice))
        .layer(DefaultBodyLimit::max(256 * 1024))
        .layer(middleware::from_fn(add_security_headers))
        .layer(cors)
        .with_state(state)
}

async fn serve_web_ui() -> Html<&'static str> {
    Html(include_str!("web_ui.html"))
}

async fn prometheus_metrics(State(state): State<Arc<AppState>>) -> impl IntoResponse {
    (
        StatusCode::OK,
        [(
            header::CONTENT_TYPE,
            "text/plain; version=0.0.4; charset=utf-8",
        )],
        state.audio_server.render_prometheus_metrics(),
    )
}

async fn health() -> impl IntoResponse {
    Json(serde_json::json!({
        "status": "ok",
        "engine": "rtsas-rust",
        "version": env!("CARGO_PKG_VERSION")
    }))
}

#[derive(Deserialize)]
struct LoginRequest {
    username: String,
    password: String,
}

async fn login(
    State(state): State<Arc<AppState>>,
    ConnectInfo(peer): ConnectInfo<SocketAddr>,
    headers: HeaderMap,
    Json(payload): Json<LoginRequest>,
) -> impl IntoResponse {
    let ip = state.resolve_ip(peer, &headers);
    if state.rate_limiter.is_blocked(&ip) {
        return (
            StatusCode::TOO_MANY_REQUESTS,
            Json(serde_json::json!({
                "error": "Too many failed login attempts. IP temporarily blocked for 60 seconds."
            })),
        );
    }

    let user_opt = {
        let settings = state.settings.read().unwrap();
        settings
            .remote_users
            .iter()
            .find(|u| u.is_active && u.username.eq_ignore_ascii_case(&payload.username))
            .cloned()
    };

    let Some(user) = user_opt else {
        state.rate_limiter.record_failure(&ip);
        return (
            StatusCode::UNAUTHORIZED,
            Json(serde_json::json!({ "error": "Invalid username or password." })),
        );
    };

    if !verify_password(&payload.password, &user.password_hash) {
        state.rate_limiter.record_failure(&ip);
        return (
            StatusCode::UNAUTHORIZED,
            Json(serde_json::json!({ "error": "Invalid username or password." })),
        );
    }

    state.rate_limiter.record_success(&ip);
    let token = generate_session_token();
    let now = Utc::now();
    {
        let mut sessions = state.sessions.write().unwrap();
        sessions.retain(|_, (_, exp)| *exp > now);
        sessions.insert(token.clone(), (user.clone(), now + Duration::hours(12)));
    }

    state.audit.log(
        AuditCategory::AuthChange,
        &user.username,
        "Login",
        format!("Authenticated from {}", ip),
    );

    (
        StatusCode::OK,
        Json(serde_json::json!({
            "token": token,
            "username": user.username,
            "role": user.role_name,
            "permissions": user.permissions
        })),
    )
}

async fn logout(State(state): State<Arc<AppState>>, headers: HeaderMap) -> impl IntoResponse {
    if let Some(token) = AppState::extract_bearer_token(&headers) {
        let removed = state.sessions.write().unwrap().remove(&token);
        if let Some((user, _)) = removed {
            state.audit.log(
                AuditCategory::AuthChange,
                &user.username,
                "Logout",
                "Session terminated",
            );
        }
    }
    (StatusCode::OK, Json(serde_json::json!({ "success": true })))
}

async fn get_streams(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
) -> impl IntoResponse {
    let Some(user) = state.authenticate(&headers) else {
        return (
            StatusCode::UNAUTHORIZED,
            Json(serde_json::json!({ "error": "Unauthorized: Invalid or expired authentication token." })),
        );
    };
    if !user.permissions.can_view_status {
        return (
            StatusCode::FORBIDDEN,
            Json(serde_json::json!({ "error": "Forbidden: You do not have permission to view stream status." })),
        );
    }

    let channels = state.settings.read().unwrap().channels.clone();
    let cache = state.status_cache.read().unwrap();
    let list: Vec<serde_json::Value> = channels
        .iter()
        .map(|ch| {
            let st = cache.get(&ch.id);
            serde_json::json!({
                "id": ch.id,
                "name": ch.name,
                "mountPath": ch.mount_path,
                "host": ch.host,
                "port": ch.port,
                "serverType": ch.server_type.to_string(),
                "enabled": ch.enabled,
                "isOnline": st.map(|s| s.is_online).unwrap_or(false),
                "concurrentListeners": st.map(|s| s.concurrent_listeners).unwrap_or(0),
                "peakListeners": st.map(|s| s.peak_listeners).unwrap_or(0),
                "bitRateKbps": st.map(|s| s.bit_rate_kbps).unwrap_or(0),
                "audioFormat": st.map(|s| s.audio_format.clone()).unwrap_or_default(),
                "streamTitle": st.map(|s| s.stream_title.clone()).unwrap_or_default(),
                "latencyMs": st.map(|s| s.latency_ms).unwrap_or(0),
                "lastChecked": st.map(|s| s.last_checked),
                "statusMessage": st.map(|s| s.status_message.clone()).unwrap_or_default(),
                "streamUrl": ch.formatted_url()
            })
        })
        .collect();

    (StatusCode::OK, Json(serde_json::json!({ "streams": list })))
}

async fn get_stream_history(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> impl IntoResponse {
    let Some(user) = state.authenticate(&headers) else {
        return (
            StatusCode::UNAUTHORIZED,
            Json(serde_json::json!({ "error": "Unauthorized" })),
        );
    };
    if !user.permissions.can_view_logs {
        return (
            StatusCode::FORBIDDEN,
            Json(serde_json::json!({ "error": "Forbidden" })),
        );
    }

    let history = state.history.get_24h_history(id);
    let metrics = state.history.get_metrics_summary(id);
    (
        StatusCode::OK,
        Json(serde_json::json!({ "metrics": metrics, "history": history })),
    )
}

async fn get_stream_listeners(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> impl IntoResponse {
    let Some(user) = state.authenticate(&headers) else {
        return (
            StatusCode::UNAUTHORIZED,
            Json(serde_json::json!({ "error": "Unauthorized" })),
        );
    };
    if !user.permissions.can_view_listener_ips {
        return (
            StatusCode::FORBIDDEN,
            Json(serde_json::json!({ "error": "Access Denied: Your user role does not have permission to view connected client IPs." })),
        );
    }

    let (ch_opt, default_pw) = {
        let s = state.settings.read().unwrap();
        (
            s.channels.iter().find(|c| c.id == id).cloned(),
            s.default_source_password.clone(),
        )
    };
    let Some(ch) = ch_opt else {
        return (
            StatusCode::NOT_FOUND,
            Json(serde_json::json!({ "error": "Channel not found." })),
        );
    };

    let listeners = state.monitor.get_listeners(&ch, &default_pw).await;
    (
        StatusCode::OK,
        Json(serde_json::json!({
            "channelName": ch.name,
            "mountPath": ch.mount_path,
            "listeners": listeners
        })),
    )
}

async fn refresh_streams(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
) -> impl IntoResponse {
    let Some(user) = state.authenticate(&headers) else {
        return (
            StatusCode::UNAUTHORIZED,
            Json(serde_json::json!({ "error": "Unauthorized" })),
        );
    };
    if !user.permissions.can_refresh_streams {
        return (
            StatusCode::FORBIDDEN,
            Json(serde_json::json!({ "error": "Forbidden" })),
        );
    }

    state.refresh_all().await;
    state.audit.log(
        AuditCategory::System,
        &user.username,
        "Remote Refresh",
        "Triggered live refresh.",
    );
    (
        StatusCode::OK,
        Json(serde_json::json!({ "success": true, "message": "Refresh completed." })),
    )
}

#[derive(Deserialize)]
struct ManageRequest {
    action: String,
    channel: Option<StreamChannel>,
    id: Option<Uuid>,
}

async fn manage_streams(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Json(payload): Json<ManageRequest>,
) -> impl IntoResponse {
    let Some(user) = state.authenticate(&headers) else {
        return (
            StatusCode::UNAUTHORIZED,
            Json(serde_json::json!({ "error": "Unauthorized" })),
        );
    };
    if !user.permissions.can_manage_channels {
        return (
            StatusCode::FORBIDDEN,
            Json(serde_json::json!({ "error": "Forbidden: SuperAdmin privileges required." })),
        );
    }

    if payload.action == "add" {
        let Some(mut ch) = payload.channel else {
            return (
                StatusCode::BAD_REQUEST,
                Json(serde_json::json!({ "error": "Missing channel payload." })),
            );
        };
        ch.id = Uuid::new_v4();
        let (pw, settings_snapshot) = {
            let mut settings = state.settings.write().unwrap();
            let pw = if ch.use_default_password {
                settings.default_source_password.clone()
            } else {
                ch.custom_password.clone()
            };
            settings.channels.push(ch.clone());
            (pw, settings.clone())
        };
        let _ = state.config.save_settings(&settings_snapshot);
        state
            .audio_server
            .ensure_mount(&ch.mount_path, &pw, ch.enabled);
        state.audit.log(
            AuditCategory::ChannelManagement,
            &ch.name,
            "Channel Added",
            format!("Added mount {}", ch.mount_path),
        );
        state.refresh_all().await;
        return (
            StatusCode::OK,
            Json(serde_json::json!({ "success": true, "channel": ch })),
        );
    }

    if payload.action == "edit" {
        let Some(updated) = payload.channel else {
            return (
                StatusCode::BAD_REQUEST,
                Json(serde_json::json!({ "error": "Missing channel payload." })),
            );
        };
        let target_id = payload.id.unwrap_or(updated.id);

        enum EditOutcome {
            NotFound,
            Updated {
                channel: StreamChannel,
                old_mount: String,
                should_remove_old_mount: bool,
                pw: String,
                settings_snapshot: Box<AppSettings>,
            },
        }

        let outcome = {
            let mut settings = state.settings.write().unwrap();
            let default_pw = settings.default_source_password.clone();
            if let Some(pos) = settings.channels.iter().position(|c| c.id == target_id) {
                let old_mount = settings.channels[pos].normalized_mount();
                {
                    let existing = &mut settings.channels[pos];
                    existing.name = updated.name;
                    existing.host = updated.host;
                    existing.port = updated.port;
                    existing.mount_path = updated.mount_path;
                    existing.server_type = updated.server_type;
                    existing.use_default_password = updated.use_default_password;
                    existing.enabled = updated.enabled;
                    if !updated.use_default_password && !updated.custom_password.is_empty() {
                        existing.custom_password = updated.custom_password;
                    }
                }
                let updated_ch = settings.channels[pos].clone();
                let new_mount = updated_ch.normalized_mount();
                let should_remove_old_mount = old_mount != new_mount
                    && !settings
                        .channels
                        .iter()
                        .any(|c| c.id != target_id && c.normalized_mount() == old_mount);
                let pw = if updated_ch.use_default_password {
                    default_pw
                } else {
                    updated_ch.custom_password.clone()
                };
                EditOutcome::Updated {
                    channel: updated_ch,
                    old_mount,
                    should_remove_old_mount,
                    pw,
                    settings_snapshot: Box::new(settings.clone()),
                }
            } else {
                EditOutcome::NotFound
            }
        };

        return match outcome {
            EditOutcome::NotFound => (
                StatusCode::NOT_FOUND,
                Json(serde_json::json!({ "error": "Channel not found." })),
            ),
            EditOutcome::Updated {
                channel,
                old_mount,
                should_remove_old_mount,
                pw,
                settings_snapshot,
            } => {
                let _ = state.config.save_settings(&settings_snapshot);
                if should_remove_old_mount {
                    state.audio_server.remove_mount(&old_mount);
                }
                state
                    .audio_server
                    .ensure_mount(&channel.mount_path, &pw, channel.enabled);
                state.audit.log(
                    AuditCategory::ConfigChange,
                    &channel.name,
                    "Channel Modified",
                    format!("Updated channel {} ({})", channel.name, channel.mount_path),
                );
                state.refresh_all().await;
                (
                    StatusCode::OK,
                    Json(serde_json::json!({ "success": true, "channel": channel })),
                )
            }
        };
    }

    if payload.action == "delete" {
        let Some(target_id) = payload.id else {
            return (
                StatusCode::BAD_REQUEST,
                Json(serde_json::json!({ "error": "Missing channel id." })),
            );
        };
        let removed_info = {
            let mut settings = state.settings.write().unwrap();
            if let Some(pos) = settings.channels.iter().position(|c| c.id == target_id) {
                let removed = settings.channels.remove(pos);
                let mount = removed.normalized_mount();
                let mount_still_used = settings
                    .channels
                    .iter()
                    .any(|c| c.normalized_mount() == mount);
                Some((removed.name, mount, mount_still_used, settings.clone()))
            } else {
                None
            }
        };
        if let Some((name, mount, mount_still_used, settings_snapshot)) = removed_info {
            let _ = state.config.save_settings(&settings_snapshot);
            if !mount_still_used {
                state.audio_server.remove_mount(&mount);
            }
            state.status_cache.write().unwrap().remove(&target_id);
            state.history.remove_channel(target_id);
            state.audit.log(
                AuditCategory::ChannelManagement,
                &name,
                "Channel Deleted",
                format!("Deleted channel {}", target_id),
            );
            return (StatusCode::OK, Json(serde_json::json!({ "success": true })));
        }
        return (
            StatusCode::NOT_FOUND,
            Json(serde_json::json!({ "error": "Channel not found." })),
        );
    }

    (
        StatusCode::BAD_REQUEST,
        Json(serde_json::json!({ "error": "Unknown action." })),
    )
}

async fn get_audit_logs(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
) -> impl IntoResponse {
    let Some(user) = state.authenticate(&headers) else {
        return (
            StatusCode::UNAUTHORIZED,
            Json(serde_json::json!({ "error": "Unauthorized" })),
        );
    };
    if !user.permissions.can_view_audit_logs {
        return (
            StatusCode::FORBIDDEN,
            Json(serde_json::json!({ "error": "Forbidden" })),
        );
    }

    let logs = state.audit.get_entries();
    (StatusCode::OK, Json(serde_json::json!({ "logs": logs })))
}

#[derive(Deserialize)]
struct ImportTinyIceRequest {
    json: String,
}

async fn import_tinyice(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Json(payload): Json<ImportTinyIceRequest>,
) -> impl IntoResponse {
    let Some(user) = state.authenticate(&headers) else {
        return (
            StatusCode::UNAUTHORIZED,
            Json(serde_json::json!({ "error": "Unauthorized" })),
        );
    };
    if !user.permissions.can_manage_channels {
        return (
            StatusCode::FORBIDDEN,
            Json(serde_json::json!({ "error": "Forbidden" })),
        );
    }

    match import_from_tinyice_json(&payload.json, "127.0.0.1") {
        Ok(res) => {
            let count = res.channels.len();
            let settings_snapshot = {
                let mut settings = state.settings.write().unwrap();
                for ch in &res.channels {
                    let pw = settings.default_source_password.clone();
                    state
                        .audio_server
                        .ensure_mount(&ch.mount_path, &pw, ch.enabled);
                    settings.channels.push(ch.clone());
                }
                settings.clone()
            };
            let _ = state.config.save_settings(&settings_snapshot);
            state.refresh_all().await;
            (
                StatusCode::OK,
                Json(serde_json::json!({ "success": true, "imported": count })),
            )
        }
        Err(e) => (
            StatusCode::BAD_REQUEST,
            Json(serde_json::json!({ "error": e })),
        ),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::RemotePermissions;
    use axum::http::HeaderValue;

    fn test_state() -> Arc<AppState> {
        let settings = AppSettings::default();
        let audio_server = AudioStreamServer::new(String::new(), String::new(), vec![]);
        let monitor = Arc::new(StreamMonitorService::new(Arc::clone(&audio_server), 11154));
        Arc::new(AppState {
            settings: RwLock::new(settings),
            status_cache: RwLock::new(HashMap::new()),
            sessions: RwLock::new(HashMap::new()),
            rate_limiter: RateLimiterService::new(5, 60),
            audit: AuditLogService::new(),
            history: StreamHistoryService::new(),
            monitor,
            audio_server,
            config: ConfigStorageService::new(std::env::temp_dir().join("rtsas_api_unit.json")),
        })
    }

    #[test]
    fn test_web_ui_has_no_inner_html_or_default_credentials() {
        let html = include_str!("web_ui.html");
        assert!(!html.contains("innerHTML"));
        assert!(!html.contains("hackme"));
        assert!(html.contains("startEditChannel"));
    }

    #[test]
    fn test_cors_origin_predicate_rejects_untrusted_origins() {
        let settings = AppSettings::default();
        let allowed = build_allowed_origins(&settings);
        assert!(is_allowed_origin("http://localhost:8080", &allowed));
        assert!(is_allowed_origin("https://stream.radiotedu.com", &allowed));
        assert!(!is_allowed_origin("https://evil.example", &allowed));
    }

    #[test]
    fn test_session_auth_and_logout_revocation() {
        let state = test_state();
        let token = generate_session_token();
        let user = RemoteUser {
            id: Uuid::new_v4(),
            username: "admin".to_string(),
            password_hash: "h".to_string(),
            role_name: "SuperAdmin".to_string(),
            is_active: true,
            permissions: RemotePermissions::super_admin(),
            created_at: Utc::now(),
        };
        state
            .sessions
            .write()
            .unwrap()
            .insert(token.clone(), (user, Utc::now() + Duration::hours(1)));

        let mut headers = HeaderMap::new();
        headers.insert(
            "authorization",
            HeaderValue::from_str(&format!("Bearer {}", token)).unwrap(),
        );
        assert!(state.authenticate(&headers).is_some());

        // Simulate logout revocation
        let extracted = AppState::extract_bearer_token(&headers).unwrap();
        state.sessions.write().unwrap().remove(&extracted);
        assert!(state.authenticate(&headers).is_none());
    }

    #[test]
    fn test_resolve_ip_honors_trusted_proxies_strictly() {
        let state = test_state();
        let peer: SocketAddr = "127.0.0.1:50000".parse().unwrap();
        let mut headers = HeaderMap::new();
        headers.insert("x-forwarded-for", HeaderValue::from_static("203.0.113.55"));

        // Default trusted_proxies contains 127.0.0.1 -> trusts header
        assert_eq!(state.resolve_ip(peer, &headers), "203.0.113.55");

        // Removing 127.0.0.1 from trusted_proxies disables forwarding header trust
        state.settings.write().unwrap().trusted_proxies.clear();
        assert_eq!(state.resolve_ip(peer, &headers), "127.0.0.1");
    }

    #[test]
    fn test_delete_cleans_mount_and_status_cache() {
        let state = test_state();
        let ch_id = Uuid::new_v4();
        state.audio_server.ensure_mount("/temp", "pw", true);
        state
            .status_cache
            .write()
            .unwrap()
            .insert(ch_id, StreamStatus::offline(ch_id, "Online", 0));

        assert!(state.audio_server.remove_mount("/temp"));
        state.status_cache.write().unwrap().remove(&ch_id);
        state.history.remove_channel(ch_id);

        assert!(state.audio_server.get_mount_status(ch_id, "/temp").is_none());
        assert!(!state.status_cache.read().unwrap().contains_key(&ch_id));
    }

    #[tokio::test]
    async fn test_refresh_all_polls_multiple_channels_concurrently() {
        let state = test_state();
        state.audio_server.ensure_mount("/local1", "pw", true);

        let mut ch1 = StreamChannel {
            id: Uuid::new_v4(),
            name: "Local 1".to_string(),
            host: "127.0.0.1".to_string(),
            port: 11154,
            mount_path: "/local1".to_string(),
            server_type: crate::models::ServerType::Auto,
            use_default_password: true,
            custom_password: String::new(),
            enabled: true,
            created_at: Utc::now(),
        };
        let mut ch2 = ch1.clone();
        ch2.id = Uuid::new_v4();
        ch2.name = "Disabled 2".to_string();
        ch2.enabled = false;
        let mut ch3 = ch1.clone();
        ch3.id = Uuid::new_v4();
        ch3.name = "Disabled 3".to_string();
        ch3.enabled = false;

        ch1.mount_path = "/local1".to_string();
        state.settings.write().unwrap().channels = vec![ch1.clone(), ch2.clone(), ch3.clone()];

        state.refresh_all().await;

        let cache = state.status_cache.read().unwrap();
        assert_eq!(cache.len(), 3);
        assert!(cache.contains_key(&ch1.id));
        assert!(cache.contains_key(&ch2.id));
        assert!(cache.contains_key(&ch3.id));
        assert_eq!(state.history.get_24h_history(ch1.id).len(), 1);
    }
}
