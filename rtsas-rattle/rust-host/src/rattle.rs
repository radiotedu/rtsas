use crate::model::ServerType;
use std::collections::VecDeque;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};
use wasmtime::{Caller, Engine, Extern, Linker, Module, Store};

pub const RATTLE_WASM: &[u8] =
    include_bytes!("../../src/RtsasRattle.Core/dist/rtsas-rattle-core.wasm");

#[derive(Default)]
struct Shared {
    input: VecDeque<u8>,
    output: VecDeque<String>,
    pending_output: Vec<u8>,
    stderr: Vec<u8>,
    stop: bool,
    completed: bool,
    faulted: bool,
    failure: Option<String>,
}

struct Host {
    shared: Arc<(Mutex<Shared>, Condvar)>,
}

pub struct RattleCore {
    shared: Arc<(Mutex<Shared>, Condvar)>,
    request_lock: Mutex<()>,
    thread: Option<JoinHandle<()>>,
}

impl RattleCore {
    pub fn new(wasm: &[u8]) -> Result<Self, String> {
        let shared: Arc<(Mutex<Shared>, Condvar)> = Arc::new((Mutex::new(Shared::default()), Condvar::new()));
        let worker_shared = shared.clone();
        let wasm = wasm.to_vec();
        let thread = thread::Builder::new()
            .name("rattle-core".into())
            .spawn(move || {
                let result: Result<(), String> = (|| {
                    let engine = Engine::default();
                    let module = Module::from_binary(&engine, &wasm)
                        .map_err(|e| format!("Rattle module error: {e}"))?;
                    let mut linker = Linker::new(&engine);
                    let host = Host {
                        shared: worker_shared.clone(),
                    };
                    linker
                        .func_wrap(
                            "sys",
                            "write",
                            |mut caller: Caller<'_, Host>, fd: i64, ptr: i64, size: i64| -> i64 {
                                if size < 0 || size > 4 * 1024 * 1024 {
                                    return -22;
                                }
                                let Some(bytes) = read_memory(&mut caller, ptr, size) else {
                                    return -22;
                                };
                                let shared = caller.data().shared.clone();
                                let (lock, cvar) = &*shared;
                                let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
                                if fd == 1 {
                                    for b in bytes {
                                        if b == b'\n' {
                                            let mut line = String::from_utf8_lossy(&state.pending_output)
                                                .trim_end_matches('\r')
                                                .to_string();
                                            line.shrink_to_fit();
                                            state.output.push_back(line);
                                            state.pending_output.clear();
                                        } else {
                                            state.pending_output.push(b);
                                        }
                                    }
                                    cvar.notify_all();
                                } else {
                                    state.stderr.extend_from_slice(&bytes);
                                    if state.stderr.len() > 65536 {
                                        let drop = state.stderr.len() - 32768;
                                        state.stderr.drain(..drop);
                                    }
                                }
                                size
                            },
                        )
                        .map_err(|e| e.to_string())?;
                    linker
                        .func_wrap(
                            "sys",
                            "report",
                            |mut caller: Caller<'_, Host>, ptr: i64, size: i64| -> i64 {
                                if size < 0 || size > 4 * 1024 * 1024 {
                                    return -22;
                                }
                                let Some(bytes) = read_memory(&mut caller, ptr, size) else {
                                    return -22;
                                };
                                let shared = caller.data().shared.clone();
                                let (lock, _) = &*shared;
                                let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
                                state.stderr.extend_from_slice(&bytes);
                                if state.stderr.len() > 65536 {
                                    let drop = state.stderr.len() - 32768;
                                    state.stderr.drain(..drop);
                                }
                                size
                            },
                        )
                        .map_err(|e| e.to_string())?;
                    linker
                        .func_wrap(
                            "sys",
                            "read",
                            |mut caller: Caller<'_, Host>, fd: i64, ptr: i64, size: i64| -> i64 {
                                if fd != 0 {
                                    return -9;
                                }
                                if size <= 0 || ptr < 0 {
                                    return if size == 0 { 0 } else { -22 };
                                }
                                let Some(memory) = caller_memory(&mut caller) else {
                                    return -22;
                                };
                                let shared = caller.data().shared.clone();
                                let (lock, cvar) = &*shared;
                                let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
                                while state.input.is_empty() && !state.stop && !state.completed {
                                    state = cvar.wait(state).unwrap_or_else(|e| e.into_inner());
                                }
                                if state.input.is_empty() {
                                    return 0;
                                }
                                let count = (size as usize).min(state.input.len());
                                let bytes: Vec<u8> = state.input.drain(..count).collect();
                                drop(state);
                                let data = memory.data_mut(&mut caller);
                                let start = ptr as usize;
                                let Some(slice) = data.get_mut(start..start + count) else {
                                    return -22;
                                };
                                slice.copy_from_slice(&bytes);
                                count as i64
                            },
                        )
                        .map_err(|e| e.to_string())?;
                    linker
                        .func_wrap("rattle", "abort", |_caller: Caller<'_, Host>, _kind: i32| {})
                        .map_err(|e| e.to_string())?;
                    linker
                        .func_wrap("rattle", "trap", |_caller: Caller<'_, Host>, _ptr: i32, _size: i32| {})
                        .map_err(|e| e.to_string())?;
                    linker
                        .func_wrap(
                            "rattle",
                            "remainder",
                            |_caller: Caller<'_, Host>, a: f64, b: f64| -> f64 { a % b },
                        )
                        .map_err(|e| e.to_string())?;
                    let mut store = Store::new(&engine, host);
                    let instance = linker
                        .instantiate(&mut store, &module)
                        .map_err(|e| format!("Rattle instantiate error: {e}"))?;
                    let start = instance
                        .get_typed_func::<(), i32>(&mut store, "_start")
                        .map_err(|e| format!("Rattle _start export error: {e}"))?;
                    start
                        .call(&mut store, ())
                        .map_err(|e| format!("Rattle core exited with an error: {e}"))?;
                    Ok(())
                })();
                let (lock, cvar) = &*worker_shared;
                let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
                state.completed = true;
                if let Err(error) = result {
                    state.failure = Some(error);
                }
                cvar.notify_all();
            })
            .map_err(|e| e.to_string())?;
        Ok(Self {
            shared,
            request_lock: Mutex::new(()),
            thread: Some(thread),
        })
    }

    pub fn invoke(&self, request: &str, timeout_ms: u64) -> Result<String, String> {
        let _request = self.request_lock.lock().unwrap_or_else(|e| e.into_inner());
        let (lock, cvar) = &*self.shared;
        let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
        if state.faulted {
            return Err("Rattle core was reset after a timeout".into());
        }
        if state.completed {
            return Err(format!(
                "Rattle core stopped{}",
                state
                    .failure
                    .as_deref()
                    .map(|e| format!(": {e}"))
                    .unwrap_or_default()
            ));
        }
        state.input.extend(request.as_bytes());
        state.input.push_back(b'\n');
        cvar.notify_all();
        let deadline = Instant::now() + Duration::from_millis(timeout_ms);
        loop {
            if let Some(line) = state.output.pop_front() {
                return Ok(line);
            }
            if state.completed {
                return Err(format!(
                    "Rattle core stopped{}",
                    state
                        .failure
                        .as_deref()
                        .map(|e| format!(": {e}"))
                        .unwrap_or_default()
                ));
            }
            let now = Instant::now();
            if now >= deadline {
                state.faulted = true;
                return Err("Rattle core request timed out".into());
            }
            let (next, timeout) = cvar
                .wait_timeout(state, deadline.saturating_duration_since(now))
                .unwrap_or_else(|e| e.into_inner());
            state = next;
            if timeout.timed_out() {
                state.faulted = true;
                return Err("Rattle core request timed out".into());
            }
        }
    }

    pub fn stderr(&self) -> String {
        let (lock, _) = &*self.shared;
        let state = lock.lock().unwrap_or_else(|e| e.into_inner());
        String::from_utf8_lossy(&state.stderr).to_string()
    }
}

impl Drop for RattleCore {
    fn drop(&mut self) {
        let (lock, cvar) = &*self.shared;
        {
            let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
            state.stop = true;
            cvar.notify_all();
        }
        if let Some(handle) = self.thread.take() {
            let _ = handle.join();
        }
    }
}

fn caller_memory(caller: &mut Caller<'_, Host>) -> Option<wasmtime::Memory> {
    match caller.get_export("memory") {
        Some(Extern::Memory(memory)) => Some(memory),
        _ => None,
    }
}

fn read_memory(caller: &mut Caller<'_, Host>, ptr: i64, size: i64) -> Option<Vec<u8>> {
    if ptr < 0 || size < 0 {
        return None;
    }
    let memory = caller_memory(caller)?;
    let start = ptr as usize;
    let end = start.checked_add(size as usize)?;
    let data = memory.data(caller);
    data.get(start..end).map(|s| s.to_vec())
}

pub struct RattleDecisions {
    wasm: &'static [u8],
    core: Mutex<Option<Arc<RattleCore>>>,
    core_error: Mutex<String>,
    core_version: Mutex<String>,
    fallback_count: AtomicUsize,
    restart_lock: Mutex<()>,
}

impl RattleDecisions {
    pub fn new(wasm: &'static [u8]) -> Self {
        let decisions = Self {
            wasm,
            core: Mutex::new(None),
            core_error: Mutex::new(String::new()),
            core_version: Mutex::new("managed-reference".into()),
            fallback_count: AtomicUsize::new(0),
            restart_lock: Mutex::new(()),
        };
        decisions.try_restart_core();
        decisions
    }

    pub fn try_restart_core(&self) -> bool {
        let _restart = self.restart_lock.lock().unwrap_or_else(|e| e.into_inner());
        let mut fresh: Option<Arc<RattleCore>> = None;
        let mut version = "managed-reference".to_string();
        let mut error = String::new();
        match RattleCore::new(self.wasm) {
            Ok(core) => {
                let core = Arc::new(core);
                match core.invoke("health", 30000) {
                    Ok(response) if response.starts_with("ok\t") => {
                        version = response[3..].to_string();
                        fresh = Some(core);
                    }
                    Ok(response) => error = format!("Rattle core health check failed: {response}"),
                    Err(err) => error = err,
                }
            }
            Err(err) => error = err,
        }
        let old = {
            let mut slot = self.core.lock().unwrap_or_else(|e| e.into_inner());
            let old = slot.take();
            *slot = fresh.clone();
            old
        };
        *self.core_error.lock().unwrap_or_else(|e| e.into_inner()) = error.clone();
        if fresh.is_some() {
            *self.core_version.lock().unwrap_or_else(|e| e.into_inner()) = version;
            self.fallback_count.store(0, Ordering::SeqCst);
        }
        drop(old);
        fresh.is_some()
    }

    pub fn core_in_use(&self) -> bool {
        self.core.lock().unwrap_or_else(|e| e.into_inner()).is_some()
    }

    pub fn core_version(&self) -> String {
        self.core_version.lock().unwrap_or_else(|e| e.into_inner()).clone()
    }

    pub fn core_error(&self) -> String {
        self.core_error.lock().unwrap_or_else(|e| e.into_inner()).clone()
    }

    pub fn fallback_count(&self) -> usize {
        self.fallback_count.load(Ordering::SeqCst)
    }

    fn execute(&self, request: &str, fallback: impl FnOnce() -> String) -> String {
        let core = self.core.lock().unwrap_or_else(|e| e.into_inner()).clone();
        if let Some(core) = core {
            match core.invoke(request, 10000) {
                Ok(response) => {
                    if let Some(payload) = response.strip_prefix("ok\t") {
                        return payload.to_string();
                    }
                    self.mark_core_failed(&core, &response);
                }
                Err(error) => self.mark_core_failed(&core, &error),
            }
        }
        self.fallback_count.fetch_add(1, Ordering::SeqCst);
        fallback()
    }

    fn mark_core_failed(&self, core: &Arc<RattleCore>, error: &str) {
        eprintln!("Rattle core failed: {error}");
        let mut slot = self.core.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(current) = slot.as_ref() {
            if Arc::ptr_eq(current, core) {
                *slot = None;
                *self.core_error.lock().unwrap_or_else(|e| e.into_inner()) = error.to_string();
            }
        }
    }

    pub fn normalize_mount(&self, raw: &str) -> String {
        let payload = self.execute(
            &format!("normalize-mount\t{}", hex(raw)),
            || hex(&fallback_normalize_mount(raw)),
        );
        text(&payload)
    }

    pub fn format_from_mime(&self, mime: &str, audio_info: &str) -> String {
        self.execute(
            &format!("format-from-mime\t{}\t{}", hex(mime), hex(audio_info)),
            || fallback_format_from_mime(mime, audio_info),
        )
    }

    pub fn parse_audio_info(&self, info: &str) -> (i32, i32, i32) {
        let payload = self.execute(
            &format!("audio-info\t{}", hex(info)),
            || {
                let (bitrate, samplerate, channels) = fallback_audio_info(info);
                format!("{bitrate}\t{samplerate}\t{channels}")
            },
        );
        let parts: Vec<&str> = payload.split('\t').collect();
        if parts.len() == 3 {
            if let (Ok(b), Ok(s), Ok(c)) = (
                parts[0].parse::<i32>(),
                parts[1].parse::<i32>(),
                parts[2].parse::<i32>(),
            ) {
                return (b, s, c);
            }
        }
        fallback_audio_info(info)
    }

    pub fn parse_bitrate(&self, raw: &str) -> i32 {
        let payload = self.execute(
            &format!("bitrate-parse\t{}", hex(raw)),
            || fallback_parse_bitrate(raw).to_string(),
        );
        payload.parse().unwrap_or(0)
    }

    pub fn probe_plan(&self, server_type: ServerType) -> String {
        self.execute(
            &format!("probe-plan\t{}", server_type as i32),
            || fallback_probe_plan(server_type).to_string(),
        )
    }

    pub fn icecast_source_match(
        &self,
        listen_url: &str,
        source_mount: &str,
        target_mount: &str,
        single_source: bool,
    ) -> bool {
        let payload = self.execute(
            &format!(
                "icecast-source-match\t{}\t{}\t{}\t{}",
                hex(listen_url),
                hex(source_mount),
                hex(target_mount),
                if single_source { 1 } else { 0 }
            ),
            || {
                if fallback_icecast_source_match(listen_url, source_mount, target_mount, single_source) {
                    "1".into()
                } else {
                    "0".into()
                }
            },
        );
        payload == "1"
    }

    pub fn format_duration(&self, seconds: i64) -> String {
        self.execute(
            &format!("format-duration\t{seconds}"),
            || fallback_format_duration(seconds),
        )
    }

    pub fn csv_field(&self, value: &str) -> String {
        let payload = self.execute(
            &format!("csv-field-hex\t{}", hex(value)),
            || hex(&fallback_csv_field(value)),
        );
        text(&payload)
    }

    pub fn sanitize_header(&self, value: &str, max_length: i32) -> String {
        let payload = self.execute(
            &format!("sanitize-header-hex\t{}\t{max_length}", hex(value)),
            || hex(&fallback_sanitize_header(value, max_length)),
        );
        text(&payload)
    }

    pub fn tinyice_name(&self, mount: &str) -> String {
        self.execute(
            &format!("tinyice-name\t{}", hex(mount)),
            || fallback_tinyice_name(mount),
        )
    }

    pub fn ip_location(&self, ip: &str) -> String {
        let payload = self.execute(&format!("ip-location\t{}", hex(ip)), || {
            hex(&fallback_ip_location(ip))
        });
        text(&payload)
    }

    pub fn role_mask(&self, role: &str) -> i32 {
        let payload = self.execute(&format!("role-mask\t{}", hex(role)), || {
            fallback_role_mask(role).to_string()
        });
        payload.parse().unwrap_or(0)
    }

    pub fn is_allowed(&self, permission: &str, mask: i32) -> bool {
        let payload = self.execute(
            &format!("rbac\t{}\t{mask}", hex(permission)),
            || {
                if fallback_is_allowed(permission, mask) {
                    "1".into()
                } else {
                    "0".into()
                }
            },
        );
        payload == "1"
    }

    pub fn validate_channel(
        &self,
        name: &str,
        host: &str,
        port: u16,
        mount: &str,
        server_type: ServerType,
    ) -> Result<(String, String, String), String> {
        let payload = self.execute(
            &format!(
                "channel-validate\t{}\t{}\t{}\t{}\t{}",
                hex(name),
                hex(host),
                port,
                hex(mount),
                server_type as i32
            ),
            || {
                let (n, h, m) = fallback_validate_channel(name, host, mount);
                format!("ok\t{}\t{}\t{}", hex(&n), hex(&h), hex(&m))
            },
        );
        let parts: Vec<&str> = payload.split('\t').collect();
        if parts.len() == 4 && parts[0] == "ok" {
            Ok((text(parts[1]), text(parts[2]), text(parts[3])))
        } else {
            Err("Malformed channel-validate response".into())
        }
    }

    pub fn create_icy_frame(&self, title: &str, url: &str) -> Vec<u8> {
        let payload = self.execute(
            &format!("icy-frame\t{}\t{}", hex(title), hex(url)),
            || hex_bytes(&fallback_icy_frame(title, url)),
        );
        from_hex(&payload).unwrap_or_default()
    }

    pub fn listener_decision(
        &self,
        socket_ip: &str,
        trusted_proxies: &str,
        forwarded_for: &str,
        real_ip: &str,
        user_agent: &str,
        is_head: bool,
        current: i32,
        max: i32,
    ) -> (String, String, String, String) {
        let payload = self.execute(
            &format!(
                "listener-admission\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}",
                hex(socket_ip),
                hex(trusted_proxies),
                hex(forwarded_for),
                hex(real_ip),
                hex(user_agent),
                if is_head { 1 } else { 0 },
                current,
                max
            ),
            || {
                let lower = user_agent.to_ascii_lowercase();
                let probe = is_head
                    || ["verifier", "healthcheck", "uptime", "probe", "ping", "go-http-client", "curl", "wget"]
                        .iter()
                        .any(|needle| lower.contains(needle));
                let (decision, reason) = if probe {
                    ("probe", "")
                } else if max > 0 && current >= max {
                    ("reject", "Listener limit reached for this mount")
                } else {
                    ("register", "")
                };
                let location = fallback_ip_location(socket_ip);
                format!(
                    "{}\t{}\t{}\t{}",
                    decision,
                    hex(socket_ip),
                    hex(&location),
                    hex(reason)
                )
            },
        );
        let parts: Vec<&str> = payload.split('\t').collect();
        if parts.len() == 4 {
            (
                parts[0].to_string(),
                text(parts[1]),
                text(parts[2]),
                text(parts[3]),
            )
        } else {
            ("deny".into(), socket_ip.to_string(), "Unknown".into(), "Malformed listener decision".into())
        }
    }
}

fn hex(value: &str) -> String {
    value.as_bytes().iter().map(|b| format!("{b:02x}")).collect()
}

fn hex_bytes(value: &[u8]) -> String {
    value.iter().map(|b| format!("{b:02x}")).collect()
}

fn from_hex(value: &str) -> Result<Vec<u8>, String> {
    if value.len() % 2 != 0 {
        return Err("Odd hex length".into());
    }
    let bytes = value.as_bytes();
    let mut out = Vec::with_capacity(bytes.len() / 2);
    for pair in bytes.chunks(2) {
        let high = hex_nibble(pair[0]).ok_or("Bad hex")?;
        let low = hex_nibble(pair[1]).ok_or("Bad hex")?;
        out.push(high << 4 | low);
    }
    Ok(out)
}

fn hex_nibble(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

fn text(value: &str) -> String {
    from_hex(value)
        .ok()
        .and_then(|b| String::from_utf8(b).ok())
        .unwrap_or_default()
}

fn fallback_normalize_mount(raw: &str) -> String {
    let mut mount = raw.trim().to_lowercase().replace('\\', "/");
    while mount.contains("//") {
        mount = mount.replace("//", "/");
    }
    if !mount.starts_with('/') {
        mount.insert(0, '/');
    }
    if mount.len() > 1 {
        mount = mount.trim_end_matches('/').to_string();
    }
    if mount.is_empty() { "/".into() } else { mount }
}

fn fallback_format_from_mime(mime: &str, info: &str) -> String {
    let lower_mime = mime.to_lowercase();
    let lower_info = info.to_lowercase();
    let has = |needle: &str| lower_info.contains(needle) || lower_mime.contains(needle);
    if has("opus") { return "Opus".into(); }
    if has("vorbis") { return "Ogg Vorbis".into(); }
    if has("flac") { return "FLAC".into(); }
    if has("aacp") || has("aac+") { return "AAC+".into(); }
    if has("aac") { return "AAC".into(); }
    if has("mpeg") || has("mp3") { return "MP3".into(); }
    if has("ogg") { return "Ogg".into(); }
    "Unknown".into()
}

fn fallback_audio_info(info: &str) -> (i32, i32, i32) {
    let mut bitrate = 0;
    let mut samplerate = 0;
    let mut channels = 0;
    for part in info.split(|c| c == ';' || c == ',') {
        if let Some((key, value)) = part.split_once('=') {
            let key = key.trim().to_lowercase();
            let value = value.trim().parse::<i32>().unwrap_or(0);
            match key.as_str() {
                "bitrate" => bitrate = value,
                "samplerate" => samplerate = value,
                "channels" => channels = value,
                _ => {}
            }
        }
    }
    (bitrate, samplerate, channels)
}

fn fallback_parse_bitrate(raw: &str) -> i32 {
    let digits: String = raw.chars().filter(|c| c.is_ascii_digit()).collect();
    digits.parse().unwrap_or(0)
}

fn fallback_probe_plan(server_type: ServerType) -> &'static str {
    match server_type {
        ServerType::Auto => "icecast-json,icecast-admin-xml,shoutcast-v2,shoutcast-v1,direct",
        ServerType::Icecast => "icecast-json,icecast-admin-xml,direct",
        ServerType::ShoutcastV1 => "shoutcast-v1,direct",
        ServerType::ShoutcastV2 => "shoutcast-v2,direct",
        ServerType::DirectStream => "direct",
    }
}

fn fallback_icecast_source_match(
    listen_url: &str,
    source_mount: &str,
    target_mount: &str,
    single_source: bool,
) -> bool {
    let url = listen_url.to_lowercase();
    let target = fallback_normalize_mount(target_mount);
    let source = fallback_normalize_mount(source_mount);
    if !source_mount.trim().is_empty() && source == target {
        return true;
    }
    if target != "/" && url.ends_with(&target) {
        return true;
    }
    single_source && target == "/"
}

fn fallback_format_duration(seconds: i64) -> String {
    let seconds = seconds.max(0);
    let hours = seconds / 3600;
    let minutes = (seconds % 3600) / 60;
    let secs = seconds % 60;
    if hours > 0 {
        format!("{hours:02}:{minutes:02}:{secs:02}")
    } else {
        format!("{minutes:02}:{secs:02}")
    }
}

fn fallback_csv_field(value: &str) -> String {
    if value.contains(',') || value.contains('"') || value.contains('\n') || value.contains('\r') {
        format!("\"{}\"", value.replace('"', "\"\""))
    } else {
        value.to_string()
    }
}

fn fallback_sanitize_header(value: &str, max_length: i32) -> String {
    let max = max_length.max(0) as usize;
    value
        .chars()
        .filter(|c| !c.is_control())
        .take(max)
        .collect()
}

fn fallback_tinyice_name(mount: &str) -> String {
    let normalized = fallback_normalize_mount(mount);
    let clean = normalized.trim_start_matches('/');
    if clean.is_empty() { return "Main Stream".into(); }
    let mut words = Vec::new();
    for token in clean.split(|c| c == '/' || c == '_' || c == '-' || c == '.') {
        if token.is_empty() { continue; }
        let lower = token.to_lowercase();
        let word = match lower.as_str() {
            "flac" => "FLAC".to_string(),
            "aac" => "AAC".to_string(),
            "aacp" => "AAC+".to_string(),
            "mp3" => "MP3".to_string(),
            "high" => "High".to_string(),
            "low" => "Low".to_string(),
            "live" => "Live".to_string(),
            _ => {
                let mut chars = lower.chars();
                match chars.next() {
                    Some(first) => format!("{}{}", first.to_uppercase(), chars.as_str()),
                    None => String::new(),
                }
            }
        };
        if !word.is_empty() { words.push(word); }
    }
    if words.is_empty() { "Main Stream".into() } else { words.join(" ") }
}

fn fallback_ip_location(ip: &str) -> String {
    let ip = ip.trim().trim_start_matches("::ffff:");
    if ip == "::1" || ip == "127.0.0.1" || ip.starts_with("127.") {
        return "Local / LAN".into();
    }
    if ip.starts_with("10.") || ip.starts_with("192.168.") || ip.starts_with("172.16.") || ip.starts_with("172.17.") || ip.starts_with("172.18.") || ip.starts_with("172.19.") || ip.starts_with("172.2") || ip.starts_with("172.30.") || ip.starts_with("172.31.") {
        return "Local / LAN".into();
    }
    if ip.is_empty() { "Unknown".into() } else { "Remote Client".into() }
}

fn fallback_role_mask(role: &str) -> i32 {
    match role.to_lowercase().as_str() {
        "superadmin" => 63,
        "standard viewer" | "viewer" => 11,
        _ => 0,
    }
}

fn fallback_is_allowed(permission: &str, mask: i32) -> bool {
    let bit = match permission.to_lowercase().as_str() {
        "view-status" | "canviewstatus" => 1,
        "view-logs" | "canviewlogs" => 2,
        "view-listener-ips" | "canviewlistenerips" => 4,
        "refresh-streams" | "canrefreshstreams" => 8,
        "manage-channels" | "canmanagechannels" => 16,
        "view-audit-logs" | "canviewauditlogs" => 32,
        _ => return false,
    };
    mask & bit != 0
}

fn fallback_validate_channel(name: &str, host: &str, mount: &str) -> (String, String, String) {
    let clean_name = name.trim().to_string();
    let clean_host = if host.trim().is_empty() { "127.0.0.1".into() } else { host.trim().to_string() };
    let clean_mount = fallback_normalize_mount(mount);
    (clean_name, clean_host, clean_mount)
}

fn fallback_icy_frame(title: &str, url: &str) -> Vec<u8> {
    let mut payload = format!("StreamTitle='{}';", title.replace('\'', ""));
    if !url.is_empty() {
        payload.push_str(&format!("StreamUrl='{}';", url.replace('\'', "")));
    }
    let payload_bytes = payload.as_bytes();
    let blocks = (payload_bytes.len() + 15) / 16;
    let mut frame = Vec::with_capacity(1 + blocks * 16);
    frame.push(blocks as u8);
    frame.extend_from_slice(payload_bytes);
    frame.resize(1 + blocks * 16, 0);
    frame
}
