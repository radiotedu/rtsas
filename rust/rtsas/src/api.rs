use crate::audit::AuditLogService;
use crate::config::ConfigStorageService;
use crate::history::StreamHistoryService;
use crate::models::{AppSettings, AuditCategory, RemoteUser, StreamChannel, StreamStatus};
use crate::monitor::StreamMonitorService;
use crate::rate_limiter::RateLimiterService;
use crate::security::verify_password;
use crate::streaming::AudioStreamServer;
use crate::tinyice::import_from_tinyice_json;
use axum::extract::{ConnectInfo, Path, State};
use axum::http::{HeaderMap, StatusCode};
use axum::response::{Html, IntoResponse};
use axum::routing::{get, post};
use axum::{Json, Router};
use chrono::{DateTime, Duration, Utc};
use serde::Deserialize;
use std::collections::HashMap;
use std::net::SocketAddr;
use std::sync::{Arc, RwLock};
use tower_http::cors::{Any, CorsLayer};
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
        for ch in channels {
            let status = self.monitor.check_channel(&ch).await;
            self.history.record_snapshot(&status, interval);
            self.status_cache.write().unwrap().insert(ch.id, status);
        }
    }

    fn authenticate(&self, headers: &HeaderMap) -> Option<RemoteUser> {
        let auth = headers.get("authorization")?.to_str().ok()?;
        let token = auth.strip_prefix("Bearer ").unwrap_or(auth).trim();
        let mut sessions = self.sessions.write().unwrap();
        if let Some((user, expiry)) = sessions.get(token) {
            if *expiry > Utc::now() {
                return Some(user.clone());
            }
            sessions.remove(token);
        }
        None
    }

    fn resolve_ip(&self, peer: SocketAddr, headers: &HeaderMap) -> String {
        let socket_ip = peer.ip().to_string();
        let trusted = &self.settings.read().unwrap().trusted_proxies;
        if trusted.contains(&socket_ip) || socket_ip == "127.0.0.1" || socket_ip == "::1" {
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

pub fn build_router(state: Arc<AppState>) -> Router {
    let cors = CorsLayer::new()
        .allow_origin(Any)
        .allow_methods(Any)
        .allow_headers(Any);

    Router::new()
        .route("/", get(serve_web_ui))
        .route("/api/health", get(health))
        .route("/api/auth/login", post(login))
        .route("/api/streams", get(get_streams))
        .route("/api/streams/refresh", post(refresh_streams))
        .route("/api/streams/manage", post(manage_streams))
        .route("/api/streams/:id/history", get(get_stream_history))
        .route("/api/streams/:id/listeners", get(get_stream_listeners))
        .route("/api/audit", get(get_audit_logs))
        .route("/api/import/tinyice", post(import_tinyice))
        .layer(cors)
        .with_state(state)
}

async fn serve_web_ui() -> Html<&'static str> {
    Html(include_str!("web_ui.html"))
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
    let token = Uuid::new_v4().simple().to_string();
    state
        .sessions
        .write()
        .unwrap()
        .insert(token.clone(), (user.clone(), Utc::now() + Duration::hours(12)));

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

    let ch_opt = state
        .settings
        .read()
        .unwrap()
        .channels
        .iter()
        .find(|c| c.id == id)
        .cloned();
    let Some(ch) = ch_opt else {
        return (
            StatusCode::NOT_FOUND,
            Json(serde_json::json!({ "error": "Channel not found." })),
        );
    };

    let listeners = state.monitor.get_listeners(&ch).await;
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
        let pw = {
            let mut settings = state.settings.write().unwrap();
            let pw = if ch.use_default_password {
                settings.default_source_password.clone()
            } else {
                ch.custom_password.clone()
            };
            settings.channels.push(ch.clone());
            let _ = state.config.save_settings(&settings);
            pw
        };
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

    if payload.action == "delete" {
        let Some(target_id) = payload.id else {
            return (
                StatusCode::BAD_REQUEST,
                Json(serde_json::json!({ "error": "Missing channel id." })),
            );
        };
        let removed_name = {
            let mut settings = state.settings.write().unwrap();
            if let Some(pos) = settings.channels.iter().position(|c| c.id == target_id) {
                let removed = settings.channels.remove(pos);
                let _ = state.config.save_settings(&settings);
                Some(removed.name)
            } else {
                None
            }
        };
        if let Some(name) = removed_name {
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
            {
                let mut settings = state.settings.write().unwrap();
                for ch in &res.channels {
                    let pw = settings.default_source_password.clone();
                    state
                        .audio_server
                        .ensure_mount(&ch.mount_path, &pw, ch.enabled);
                    settings.channels.push(ch.clone());
                }
                let _ = state.config.save_settings(&settings);
            }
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
