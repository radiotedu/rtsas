use crate::models::{AppSettings, RemotePermissions, RemoteUser, ServerType, StreamChannel};
use crate::security::hash_password;
use chrono::Utc;
use std::fs;
use std::path::PathBuf;
use uuid::Uuid;

pub struct ConfigStorageService {
    config_path: PathBuf,
}

impl ConfigStorageService {
    pub fn new(config_path: PathBuf) -> Self {
        Self { config_path }
    }

    pub fn default_path() -> PathBuf {
        if let Ok(p) = std::env::var("RTSAS_CONFIG") {
            return PathBuf::from(p);
        }
        PathBuf::from("settings.json")
    }

    pub fn load_settings(&self) -> AppSettings {
        let mut settings = if self.config_path.exists() {
            match fs::read_to_string(&self.config_path) {
                Ok(content) => serde_json::from_str::<AppSettings>(&content).unwrap_or_default(),
                Err(_) => AppSettings::default(),
            }
        } else {
            AppSettings::default()
        };

        // Ensure at least one default admin user exists for Web UI & Remote API
        if settings.remote_users.is_empty() {
            let admin_pass = if settings.master_admin_password.is_empty() {
                "hackme".to_string()
            } else {
                settings.master_admin_password.clone()
            };
            settings.remote_users.push(RemoteUser {
                id: Uuid::new_v4(),
                username: "admin".to_string(),
                password_hash: hash_password(&admin_pass),
                role_name: "SuperAdmin".to_string(),
                is_active: true,
                permissions: RemotePermissions::super_admin(),
                created_at: Utc::now(),
            });
        }

        // Ensure at least one default mount channel exists if empty
        if settings.channels.is_empty() {
            settings.channels.push(StreamChannel {
                id: Uuid::new_v4(),
                name: "Main Stream".to_string(),
                host: "127.0.0.1".to_string(),
                port: settings.streaming_server_port,
                mount_path: "/stream".to_string(),
                server_type: ServerType::Auto,
                use_default_password: true,
                custom_password: String::new(),
                enabled: true,
                created_at: Utc::now(),
            });
        }

        settings
    }

    pub fn save_settings(&self, settings: &AppSettings) -> Result<(), String> {
        if let Some(parent) = self.config_path.parent() {
            if !parent.as_os_str().is_empty() {
                fs::create_dir_all(parent).map_err(|e| e.to_string())?;
            }
        }
        let json = serde_json::to_string_pretty(settings).map_err(|e| e.to_string())?;
        fs::write(&self.config_path, json).map_err(|e| e.to_string())
    }
}
