use crate::model::{ensure_default_remote_users, AppSettings};
use crate::security;
use rand::RngCore;
use std::fs;
use std::path::{Path, PathBuf};

pub struct ConfigStore {
    pub data_dir: PathBuf,
    pub config_path: PathBuf,
    pub warnings: Vec<String>,
}

impl ConfigStore {
    pub fn new(data_dir: Option<PathBuf>) -> Self {
        let dir = data_dir.unwrap_or_else(default_data_dir);
        let _ = fs::create_dir_all(&dir);
        let config_path = dir.join("config.json");
        Self {
            data_dir: dir,
            config_path,
            warnings: Vec::new(),
        }
    }

    pub fn load(&mut self) -> AppSettings {
        self.warnings.clear();
        if !self.config_path.exists() {
            return default_settings();
        }
        let json = match fs::read_to_string(&self.config_path) {
            Ok(value) => value,
            Err(error) => {
                self.warnings.push(format!("Configuration could not be read: {error}"));
                return default_settings();
            }
        };
        let mut settings: AppSettings = match serde_json::from_str(&json) {
            Ok(value) => value,
            Err(error) => {
                self.warnings.push(format!("Configuration could not be read: {error}"));
                self.backup_corrupt_config();
                return default_settings();
            }
        };

        settings.default_password = self.try_decrypt(
            &settings.default_password,
            "default password",
            &settings.default_password,
        );
        settings.master_admin_password = self.try_decrypt(
            &settings.master_admin_password,
            "master admin password",
            "",
        );
        settings.default_source_password = self.try_decrypt(
            &settings.default_source_password,
            "default source password",
            "",
        );
        if settings.default_source_password.is_empty() {
            settings.default_source_password = settings.default_password.clone();
        }

        if settings.master_admin_password_hash.is_empty() {
            if !settings.master_admin_password.is_empty() {
                settings.master_admin_password_hash =
                    security::hash_password(&settings.master_admin_password);
            } else {
                let mut random = [0u8; 32];
                rand::thread_rng().fill_bytes(&mut random);
                let encoded: String = random.iter().map(|b| format!("{b:02X}")).collect();
                settings.master_admin_password_hash = security::hash_password(&encoded);
                self.warnings.push(
                    "Master admin password was unreadable. Existing remote users remain usable; reset the admin password from a legacy copy if needed."
                        .into(),
                );
            }
        }

        for channel in &mut settings.channels {
            if channel.id.is_nil() {
                channel.id = uuid::Uuid::new_v4();
            }
            if !channel.custom_password.is_empty() {
                let fallback = String::new();
                channel.custom_password = self.try_decrypt(
                    &channel.custom_password,
                    &format!("password for channel '{}'", channel.name),
                    &fallback,
                );
            }
        }

        for user in &mut settings.remote_users {
            if !user.plain_password.is_empty() {
                let fallback = String::new();
                user.plain_password = self.try_decrypt(
                    &user.plain_password,
                    &format!("password for remote user '{}'", user.username),
                    &fallback,
                );
            }
            if user.password_hash.is_empty() && !user.plain_password.is_empty() {
                user.password_hash = security::hash_password(&user.plain_password);
            }
            if user.password_hash.is_empty() {
                user.is_active = false;
                self.warnings.push(format!(
                    "Remote user '{}' has no usable password and was disabled.",
                    user.username
                ));
            }
        }
        if settings.remote_users.is_empty() {
            ensure_default_remote_users(&mut settings);
        }

        settings.max_listeners_per_mount = settings.max_listeners_per_mount.clamp(0, 1_000_000);
        settings.polling_interval_seconds = settings.polling_interval_seconds.clamp(1, 300);
        settings.request_timeout_seconds = settings.request_timeout_seconds.clamp(1, 30);
        settings.streaming_server_port = settings.streaming_server_port.clamp(1, 65535);
        settings.remote_server_port = settings.remote_server_port.clamp(1, 65535);
        settings.public_protocol = if settings.public_protocol.trim().is_empty() {
            "https".into()
        } else {
            settings.public_protocol.trim().to_lowercase()
        };
        settings.public_domain = if settings.public_domain.trim().is_empty() {
            "stream.radiotedu.com".into()
        } else {
            settings.public_domain.trim().to_string()
        };
        settings
    }

    pub fn save(&self, settings: &AppSettings) -> Result<(), String> {
        fs::create_dir_all(&self.data_dir).map_err(|e| e.to_string())?;
        let mut clone = settings.clone();
        clone.default_password = security::encrypt_secret(&settings.default_password)?;
        clone.master_admin_password = security::encrypt_secret(&settings.master_admin_password)?;
        clone.default_source_password =
            security::encrypt_secret(&settings.default_source_password)?;
        if clone.master_admin_password_hash.is_empty() {
            clone.master_admin_password_hash =
                security::hash_password(&settings.master_admin_password);
        }
        for channel in &mut clone.channels {
            channel.custom_password = security::encrypt_secret(&channel.custom_password)?;
        }
        for user in &mut clone.remote_users {
            if user.password_hash.is_empty() {
                user.password_hash = security::hash_password(&user.plain_password);
            }
            user.plain_password = security::encrypt_secret(&user.plain_password)?;
        }
        let json = serde_json::to_string_pretty(&clone).map_err(|e| e.to_string())?;
        let temp = self.config_path.with_extension("json.tmp");
        fs::write(&temp, json).map_err(|e| e.to_string())?;
        if let Err(error) = fs::rename(&temp, &self.config_path) {
            let _ = fs::remove_file(&temp);
            return Err(error.to_string());
        }
        Ok(())
    }

    pub fn try_load_legacy(&mut self) -> Result<AppSettings, String> {
        let Some(appdata) = std::env::var_os("APPDATA") else {
            return Err("No legacy RTSAS configuration was found in the current user's AppData folder.".into());
        };
        let legacy = Path::new(&appdata)
            .join("IcecastStreamMonitor")
            .join("config.json");
        if !legacy.exists() {
            return Err("No legacy RTSAS configuration was found in the current user's AppData folder.".into());
        }
        let json = fs::read_to_string(&legacy).map_err(|e| format!("Legacy configuration could not be read: {e}"))?;
        let mut parsed: AppSettings = serde_json::from_str(&json)
            .map_err(|e| format!("Legacy configuration could not be read: {e}"))?;
        parsed.default_password = security::decrypt_secret(&parsed.default_password)
            .map_err(|e| format!("Legacy configuration could not be read: {e}"))?;
        parsed.master_admin_password = security::decrypt_secret(&parsed.master_admin_password)
            .map_err(|e| format!("Legacy configuration could not be read: {e}"))?;
        parsed.default_source_password = security::decrypt_secret(&parsed.default_source_password)
            .map_err(|e| format!("Legacy configuration could not be read: {e}"))?;
        for channel in &mut parsed.channels {
            if !channel.custom_password.is_empty() {
                channel.custom_password = security::decrypt_secret(&channel.custom_password)
                    .map_err(|e| format!("Legacy configuration could not be read: {e}"))?;
            }
        }
        for user in &mut parsed.remote_users {
            if !user.plain_password.is_empty() {
                user.plain_password = security::decrypt_secret(&user.plain_password)
                    .map_err(|e| format!("Legacy configuration could not be read: {e}"))?;
            }
        }
        Ok(parsed)
    }

    fn try_decrypt(&mut self, value: &str, description: &str, fallback: &str) -> String {
        match security::decrypt_secret(value) {
            Ok(plain) => plain,
            Err(error) => {
                self.warnings
                    .push(format!("Could not decrypt the {description}: {error}"));
                fallback.to_string()
            }
        }
    }

    fn backup_corrupt_config(&mut self) {
        let backup = self
            .data_dir
            .join(format!("config.corrupt.{}.json", chrono::Local::now().format("%Y%m%d-%H%M%S")));
        if fs::copy(&self.config_path, &backup).is_ok() {
            if let Some(name) = backup.file_name().and_then(|n| n.to_str()) {
                self.warnings
                    .push(format!("A copy of the unreadable configuration was saved as {name}."));
            }
        }
    }
}

pub fn default_data_dir() -> PathBuf {
    if let Some(appdata) = std::env::var_os("APPDATA") {
        Path::new(&appdata).join("RTSAS-Rattle")
    } else {
        PathBuf::from("RTSAS-Rattle")
    }
}

pub fn default_settings() -> AppSettings {
    let mut settings = AppSettings::default();
    settings.master_admin_password_hash = security::hash_password(&settings.master_admin_password);
    ensure_default_remote_users(&mut settings);
    settings
}
