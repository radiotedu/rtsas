mod api;
mod audio_format;
mod audit;
mod config;
mod history;
mod icy;
mod models;
mod monitor;
mod rate_limiter;
mod security;
mod streaming;
mod tinyice;
mod webhook;

use crate::api::{build_router, AppState};
use crate::audit::AuditLogService;
use crate::config::ConfigStorageService;
use crate::history::StreamHistoryService;
use crate::models::AuditCategory;
use crate::monitor::StreamMonitorService;
use crate::rate_limiter::RateLimiterService;
use crate::streaming::AudioStreamServer;
use crate::webhook::WebhookService;
use std::collections::HashMap;
use std::net::SocketAddr;
use std::path::Path;
use std::sync::{Arc, RwLock};
use std::time::Duration;
use tracing::info;

#[tokio::main]
async fn main() {
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| tracing_subscriber::EnvFilter::new("info")),
        )
        .init();

    info!("==================================================");
    info!("  RADIOTEDU Stream Audio Server (Pure Rust)");
    info!("==================================================");

    let config_path = ConfigStorageService::default_path();
    let data_dir = config_path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    let history_path = data_dir.join("history_24h.json");
    let audit_path = data_dir.join("audit_logs.json");

    let config_service = ConfigStorageService::new(config_path);
    let settings = config_service.load_settings();

    let admin_pw = if !settings.master_admin_password_hash.is_empty() {
        settings.master_admin_password_hash.clone()
    } else {
        settings.master_admin_password.clone()
    };

    let audio_server = AudioStreamServer::new(
        settings.default_source_password.clone(),
        admin_pw,
        settings.trusted_proxies.clone(),
    );

    let webhook = WebhookService::new(settings.webhook_url.clone());
    audio_server.configure_broadcast_engine(
        settings.reconnect_grace_period_seconds,
        settings.dead_air_detection_enabled,
        settings.dead_air_timeout_seconds,
        Some(webhook),
    );

    for ch in &settings.channels {
        let pw = if ch.use_default_password {
            settings.default_source_password.as_str()
        } else {
            ch.custom_password.as_str()
        };
        audio_server.ensure_mount(&ch.mount_path, pw, ch.enabled);
    }

    if settings.streaming_server_enabled {
        let srv = Arc::clone(&audio_server);
        if let Err(e) = srv.start(settings.streaming_server_port).await {
            tracing::error!(
                "Failed to start Audio Stream Server on port {}: {}",
                settings.streaming_server_port,
                e
            );
        }
    }

    let monitor = Arc::new(StreamMonitorService::new(
        Arc::clone(&audio_server),
        settings.streaming_server_port,
    ));

    let remote_port = settings.remote_server_port;
    let polling_secs = settings.polling_interval_seconds.max(2);
    let max_failed = settings.max_failed_login_attempts.max(1);

    let state = Arc::new(AppState {
        settings: RwLock::new(settings),
        status_cache: RwLock::new(HashMap::new()),
        sessions: RwLock::new(HashMap::new()),
        rate_limiter: RateLimiterService::new(max_failed, 60),
        audit: AuditLogService::with_path(audit_path),
        history: StreamHistoryService::with_path(history_path),
        monitor,
        audio_server,
        config: config_service,
    });

    state.audit.log(
        AuditCategory::System,
        "RTSAS",
        "Server Started",
        format!("Pure Rust server listening on port {}", remote_port),
    );

    // Background polling loop
    let poll_state = Arc::clone(&state);
    tokio::spawn(async move {
        loop {
            poll_state.refresh_all().await;
            tokio::time::sleep(Duration::from_secs(polling_secs)).await;
        }
    });

    let shutdown_state = Arc::clone(&state);
    let app = build_router(state);
    let addr = SocketAddr::from(([0, 0, 0, 0], remote_port));
    info!("Web UI & Remote API listening on http://localhost:{}", remote_port);

    let listener = tokio::net::TcpListener::bind(addr)
        .await
        .expect("bind Web UI / Remote API port");

    axum::serve(
        listener,
        app.into_make_service_with_connect_info::<SocketAddr>(),
    )
    .with_graceful_shutdown(async move {
        let _ = tokio::signal::ctrl_c().await;
        shutdown_state.history.save_history();
        info!("Shutting down RTSAS...");
    })
    .await
    .expect("serve HTTP");
}
