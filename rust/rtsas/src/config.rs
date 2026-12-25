use crate::models::{AppSettings, RemotePermissions, RemoteUser, ServerType, StreamChannel};
use crate::security::{generate_random_password, hash_password};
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
        let existed = self.config_path.exists();
        let mut settings = if existed {
            match fs::read_to_string(&self.config_path) {
                Ok(content) => serde_json::from_str::<AppSettings>(&content).unwrap_or_default(),
                Err(_) => AppSettings::default(),
            }
        } else {
            AppSettings::default()
        };

        let mut needs_save = !existed;

        // Ensure at least one default admin user exists for Web UI & Remote API
        if settings.remote_users.is_empty() {
            let env_admin = std::env::var("RTSAS_ADMIN_PASSWORD")
                .ok()
                .filter(|s| !s.trim().is_empty());

            let admin_hash = if let Some(pw) = env_admin {
                hash_password(&pw)
            } else if !settings.master_admin_password_hash.is_empty() {
                settings.master_admin_password_hash.clone()
            } else if !settings.master_admin_password.is_empty() {
                if settings.master_admin_password.starts_with("PBKDF2:") {
                    settings.master_admin_password.clone()
                } else {
                    hash_password(&settings.master_admin_password)
                }
            } else {
                let generated = generate_random_password();
                tracing::warn!(
                    "Generated initial admin password for user 'admin': {} (set RTSAS_ADMIN_PASSWORD to override)",
                    generated
                );
                hash_password(&generated)
            };

            settings.master_admin_password_hash = admin_hash.clone();
            settings.master_admin_password.clear();
            settings.remote_users.push(RemoteUser {
                id: Uuid::new_v4(),
                username: "admin".to_string(),
                password_hash: admin_hash,
                role_name: "SuperAdmin".to_string(),
                is_active: true,
                permissions: RemotePermissions::super_admin(),
                created_at: Utc::now(),
            });
            needs_save = true;
        }

        // Ensure default_source_password is initialized and hashed at rest
        let env_source = std::env::var("RTSAS_SOURCE_PASSWORD")
            .ok()
            .filter(|s| !s.trim().is_empty());
        if let Some(pw) = env_source {
            settings.default_source_password = hash_password(&pw);
        } else if settings.default_source_password.is_empty() {
            let generated = generate_random_password();
            tracing::warn!(
                "Generated initial source password: {} (set RTSAS_SOURCE_PASSWORD to override)",
                generated
            );
            settings.default_source_password = hash_password(&generated);
            needs_save = true;
        } else if !settings.default_source_password.starts_with("PBKDF2:") {
            settings.default_source_password = hash_password(&settings.default_source_password);
            needs_save = true;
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
            needs_save = true;
        }

        if needs_save {
            let _ = self.save_settings(&settings);
        }

        settings
    }

    pub fn save_settings(&self, settings: &AppSettings) -> Result<(), String> {
        if let Some(parent) = self.config_path.parent() {
            if !parent.as_os_str().is_empty() {
                fs::create_dir_all(parent).map_err(|e| e.to_string())?;
            }
        }

        let mut sanitized = settings.clone();
        if !sanitized.default_password.is_empty() && !sanitized.default_password.starts_with("PBKDF2:") {
            sanitized.default_password = hash_password(&sanitized.default_password);
        }
        if !sanitized.default_source_password.is_empty()
            && !sanitized.default_source_password.starts_with("PBKDF2:")
        {
            sanitized.default_source_password = hash_password(&sanitized.default_source_password);
        }
        if !sanitized.master_admin_password.is_empty() {
            if sanitized.master_admin_password_hash.is_empty() {
                sanitized.master_admin_password_hash = if sanitized.master_admin_password.starts_with("PBKDF2:") {
                    sanitized.master_admin_password.clone()
                } else {
                    hash_password(&sanitized.master_admin_password)
                };
            }
            sanitized.master_admin_password.clear();
        }
        for ch in &mut sanitized.channels {
            if !ch.custom_password.is_empty() && !ch.custom_password.starts_with("PBKDF2:") {
                ch.custom_password = hash_password(&ch.custom_password);
            }
        }

        let json = serde_json::to_string_pretty(&sanitized).map_err(|e| e.to_string())?;
        let file_name = self
            .config_path
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("settings.json");
        let tmp_path = self.config_path.with_file_name(format!("{}.tmp", file_name));
        fs::write(&tmp_path, json).map_err(|e| e.to_string())?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let _ = fs::set_permissions(&tmp_path, fs::Permissions::from_mode(0o600));
        }
        fs::rename(&tmp_path, &self.config_path).map_err(|e| e.to_string())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_save_settings_hashes_all_secrets() {
        let dir = std::env::temp_dir().join(format!("rtsas_cfg_test_{}", Uuid::new_v4()));
        let path = dir.join("settings.json");
        let svc = ConfigStorageService::new(path.clone());

        let mut settings = AppSettings {
            default_password: "plain_default_pw".to_string(),
            default_source_password: "plain_source_pw".to_string(),
            master_admin_password: "plain_admin_pw".to_string(),
            ..Default::default()
        };
        settings.channels.push(StreamChannel {
            id: Uuid::new_v4(),
            name: "Test".to_string(),
            host: "127.0.0.1".to_string(),
            port: 8000,
            mount_path: "/live".to_string(),
            server_type: ServerType::Icecast,
            use_default_password: false,
            custom_password: "plain_channel_pw".to_string(),
            enabled: true,
            created_at: Utc::now(),
        });

        svc.save_settings(&settings).expect("save_settings");
        let raw = fs::read_to_string(&path).expect("read saved config");
        assert!(!raw.contains("plain_default_pw"));
        assert!(!raw.contains("plain_source_pw"));
        assert!(!raw.contains("plain_admin_pw"));
        assert!(!raw.contains("plain_channel_pw"));
        assert!(raw.contains("PBKDF2:"));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn test_load_missing_config_never_seeds_hackme() {
        let dir = std::env::temp_dir().join(format!("rtsas_cfg_missing_{}", Uuid::new_v4()));
        let path = dir.join("settings.json");
        let svc = ConfigStorageService::new(path);

        let loaded = svc.load_settings();
        assert!(!loaded.remote_users.is_empty());
        assert!(loaded.remote_users[0].password_hash.starts_with("PBKDF2:"));
        assert!(!crate::security::verify_password(
            "hackme",
            &loaded.remote_users[0].password_hash
        ));
        assert!(loaded.default_source_password.starts_with("PBKDF2:"));
        assert!(!crate::security::verify_password(
            "hackme",
            &loaded.default_source_password
        ));

        let _ = fs::remove_dir_all(&dir);
    }
}
