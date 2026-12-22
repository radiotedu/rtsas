use crate::model::{ListenerInfo, StreamChannel, StreamStatus};
use crate::rattle::RattleDecisions;
use base64::Engine as _;
use chrono::Local;
use roxmltree::Node;
use serde_json::Value;
use std::time::{Duration, Instant};
use ureq::Agent;

fn agent(timeout_secs: u64) -> Agent {
    Agent::config_builder()
        .timeout_global(Some(Duration::from_secs(timeout_secs.max(1))))
        .build()
        .into()
}

fn base_url(channel: &StreamChannel) -> String {
    let host = if channel.host.trim().is_empty() {
        "127.0.0.1"
    } else {
        channel.host.trim()
    };
    let host = if host.contains(':') && !host.starts_with('[') {
        format!("[{host}]")
    } else {
        host.to_string()
    };
    format!("http://{host}:{}", channel.port)
}

pub fn check_stream(
    rattle: &RattleDecisions,
    channel: &StreamChannel,
    default_password: &str,
    timeout_secs: u64,
) -> StreamStatus {
    let plan = rattle.probe_plan(channel.server_type);
    let password = if channel.use_default_password {
        default_password.to_string()
    } else {
        channel.custom_password.clone()
    };
    let mut last: Option<StreamStatus> = None;
    for probe in plan.split(',').map(str::trim).filter(|p| !p.is_empty()) {
        let result = match probe {
            "icecast-json" => query_icecast_json(rattle, channel, timeout_secs),
            "icecast-admin-xml" => query_icecast_admin_xml(rattle, channel, &password, timeout_secs),
            "shoutcast-v2" => query_shoutcast_v2(rattle, channel, &password, timeout_secs),
            "shoutcast-v1" => query_shoutcast_v1(channel, timeout_secs),
            "direct" => probe_direct(rattle, channel, timeout_secs),
            _ => None,
        };
        if let Some(status) = result {
            if status.is_online {
                return status;
            }
            last = Some(status);
        }
    }
    last.unwrap_or_else(|| {
        StreamStatus::offline(
            channel.id,
            "No monitoring probe returned a result",
            0,
        )
    })
}

fn query_icecast_json(
    rattle: &RattleDecisions,
    channel: &StreamChannel,
    timeout_secs: u64,
) -> Option<StreamStatus> {
    let started = Instant::now();
    let url = format!("{}/status-json.xsl", base_url(channel));
    let response = match agent(timeout_secs).get(&url).call() {
        Ok(response) => response,
        Err(error) => {
            return Some(StreamStatus::offline(
                channel.id,
                format!("Icecast status JSON request failed: {error}"),
                started.elapsed().as_millis() as i64,
            ))
        }
    };
    let status = response.status().as_u16();
    if !(200..300).contains(&status) {
        return Some(StreamStatus::offline(
            channel.id,
            format!("Icecast status JSON returned HTTP {status}"),
            started.elapsed().as_millis() as i64,
        ));
    }
    let mut response = response;
    let json = match response.body_mut().read_to_string() {
        Ok(body) => body,
        Err(error) => {
            return Some(StreamStatus::offline(
                channel.id,
                format!("Icecast status JSON could not be read: {error}"),
                started.elapsed().as_millis() as i64,
            ))
        }
    };
    parse_icecast_json(
        rattle,
        &json,
        &channel.mount_path,
        channel.id,
        started.elapsed().as_millis() as i64,
    )
}

pub fn parse_icecast_json(
    rattle: &RattleDecisions,
    json: &str,
    target_mount: &str,
    channel_id: uuid::Uuid,
    latency_ms: i64,
) -> Option<StreamStatus> {
    let root: Value = serde_json::from_str(json).ok()?;
    let icestats = root.get("icestats")?;
    let source_value = icestats.get("source")?;
    let sources: Vec<&Value> = if let Some(array) = source_value.as_array() {
        array.iter().collect()
    } else {
        vec![source_value]
    };
    let single_source = sources.len() == 1;
    let target = rattle.normalize_mount(target_mount);
    for source in sources {
        let listen_url = source.get("listenurl").and_then(Value::as_str).unwrap_or("");
        let source_mount = source.get("mount").and_then(Value::as_str).unwrap_or("");
        if !rattle.icecast_source_match(listen_url, source_mount, &target, single_source) {
            continue;
        }
        let listeners = get_i64(source, "listeners") as i32;
        let peak = get_i64(source, "listener_peak") as i32;
        let max = get_i64(source, "max_listeners") as i32;
        let bitrate = get_i64(source, "bitrate") as i32;
        let audio_info = source.get("audio_info").and_then(Value::as_str).unwrap_or("");
        let (info_bitrate, samplerate, channels) = rattle.parse_audio_info(audio_info);
        let server_type = source.get("server_type").and_then(Value::as_str).unwrap_or("");
        let format = rattle.format_from_mime(server_type, audio_info);
        let title = source.get("title").and_then(Value::as_str).unwrap_or("");
        let description = source
            .get("server_description")
            .and_then(Value::as_str)
            .unwrap_or("");
        return Some(StreamStatus {
            channel_id,
            is_online: true,
            concurrent_listeners: listeners,
            peak_listeners: peak,
            max_listeners: max,
            audio_format: format,
            bit_rate_kbps: if bitrate > 0 { bitrate } else { info_bitrate },
            sample_rate_hz: samplerate,
            channels,
            stream_title: title.to_string(),
            server_description: description.to_string(),
            latency_ms,
            last_checked: Local::now(),
            status_message: format!("Online ({latency_ms}ms)"),
            raw_content_type: server_type.to_string(),
        });
    }
    None
}

fn query_icecast_admin_xml(
    rattle: &RattleDecisions,
    channel: &StreamChannel,
    password: &str,
    timeout_secs: u64,
) -> Option<StreamStatus> {
    let started = Instant::now();
    let url = format!("{}/admin/stats.xml", base_url(channel));
    let mut request = agent(timeout_secs).get(&url);
    if !password.is_empty() {
        let auth = base64::engine::general_purpose::STANDARD.encode(format!("admin:{password}"));
        request = request.header("Authorization", format!("Basic {auth}"));
    }
    let response = match request.call() {
        Ok(response) => response,
        Err(error) => {
            return Some(StreamStatus::offline(
                channel.id,
                format!("Icecast admin XML request failed: {error}"),
                started.elapsed().as_millis() as i64,
            ))
        }
    };
    let status = response.status().as_u16();
    if !(200..300).contains(&status) {
        return Some(StreamStatus::offline(
            channel.id,
            format!("Icecast admin XML returned HTTP {status}"),
            started.elapsed().as_millis() as i64,
        ));
    }
    let mut response = response;
    let xml = match response.body_mut().read_to_string() {
        Ok(body) => body,
        Err(error) => {
            return Some(StreamStatus::offline(
                channel.id,
                format!("Icecast admin XML could not be read: {error}"),
                started.elapsed().as_millis() as i64,
            ))
        }
    };
    parse_icecast_admin_xml(
        rattle,
        &xml,
        &channel.mount_path,
        channel.id,
        started.elapsed().as_millis() as i64,
    )
}

pub fn parse_icecast_admin_xml(
    rattle: &RattleDecisions,
    xml: &str,
    target_mount: &str,
    channel_id: uuid::Uuid,
    latency_ms: i64,
) -> Option<StreamStatus> {
    let document = roxmltree::Document::parse(xml).ok()?;
    let target = rattle.normalize_mount(target_mount);
    let source = document
        .descendants()
        .filter(|n| n.is_element() && n.has_tag_name("source"))
        .find(|n| {
            n.attribute("mount")
                .map(|m| rattle.normalize_mount(m) == target)
                .unwrap_or(false)
        })?;
    let listeners = child_text(source, "listeners").and_then(|v| v.parse().ok()).unwrap_or(0);
    let peak = child_text(source, "listener_peak").and_then(|v| v.parse().ok()).unwrap_or(0);
    let max = child_text(source, "max_listeners").and_then(|v| v.parse().ok()).unwrap_or(0);
    let direct_bitrate = child_text(source, "bitrate").and_then(|v| v.parse().ok()).unwrap_or(0);
    let audio_info = child_text(source, "audio_info").unwrap_or_default();
    let (info_bitrate, samplerate, channels) = rattle.parse_audio_info(&audio_info);
    let server_type = child_text(source, "server_type").unwrap_or_default();
    let format = rattle.format_from_mime(&server_type, &audio_info);
    let title = child_text(source, "title").unwrap_or_default();
    let description = child_text(source, "server_description").unwrap_or_default();
    Some(StreamStatus {
        channel_id,
        is_online: true,
        concurrent_listeners: listeners,
        peak_listeners: peak,
        max_listeners: max,
        audio_format: format,
        bit_rate_kbps: if direct_bitrate > 0 { direct_bitrate } else { info_bitrate },
        sample_rate_hz: samplerate,
        channels,
        stream_title: title,
        server_description: description,
        latency_ms,
        last_checked: Local::now(),
        status_message: format!("Online ({latency_ms}ms)"),
        raw_content_type: server_type,
    })
}

fn query_shoutcast_v2(
    rattle: &RattleDecisions,
    channel: &StreamChannel,
    password: &str,
    timeout_secs: u64,
) -> Option<StreamStatus> {
    let started = Instant::now();
    let sid: String = channel
        .mount_path
        .trim_matches('/')
        .chars()
        .take_while(|c| c.is_ascii_digit())
        .collect();
    let sid = if sid.is_empty() { "1".to_string() } else { sid };
    let mut url = format!("{}/stats?sid={sid}&json=1", base_url(channel));
    if !password.is_empty() {
        url.push_str(&format!("&pass={}", urlencoding(password)));
    }
    let response = match agent(timeout_secs).get(&url).call() {
        Ok(response) => response,
        Err(error) => {
            return Some(StreamStatus::offline(
                channel.id,
                format!("SHOUTcast v2 request failed: {error}"),
                started.elapsed().as_millis() as i64,
            ))
        }
    };
    let status = response.status().as_u16();
    if !(200..300).contains(&status) {
        return Some(StreamStatus::offline(
            channel.id,
            format!("SHOUTcast v2 returned HTTP {status}"),
            started.elapsed().as_millis() as i64,
        ));
    }
    let mut response = response;
    let body = response.body_mut().read_to_string().unwrap_or_default();
    parse_shoutcast_v2_json(
        rattle,
        &body,
        channel.id,
        started.elapsed().as_millis() as i64,
    )
}

pub fn parse_shoutcast_v2_json(
    rattle: &RattleDecisions,
    json: &str,
    channel_id: uuid::Uuid,
    latency_ms: i64,
) -> Option<StreamStatus> {
    let root: Value = serde_json::from_str(json).ok()?;
    if root.get("streamstatus").and_then(Value::as_i64).unwrap_or(1) == 0 {
        return Some(StreamStatus::offline(channel_id, "SHOUTcast stream inactive", latency_ms));
    }
    let content = root.get("content").and_then(Value::as_str).unwrap_or("");
    let format = rattle.format_from_mime(content, "");
    Some(StreamStatus {
        channel_id,
        is_online: true,
        concurrent_listeners: get_i64(&root, "currentlisteners") as i32,
        peak_listeners: get_i64(&root, "peaklisteners") as i32,
        max_listeners: get_i64(&root, "maxlisteners") as i32,
        audio_format: format,
        bit_rate_kbps: get_i64(&root, "bitrate") as i32,
        sample_rate_hz: get_i64(&root, "samprate") as i32,
        channels: 0,
        stream_title: root.get("songtitle").and_then(Value::as_str).unwrap_or("").to_string(),
        server_description: root.get("servertitle").and_then(Value::as_str).unwrap_or("").to_string(),
        latency_ms,
        last_checked: Local::now(),
        status_message: format!("Online ({latency_ms}ms)"),
        raw_content_type: content.to_string(),
    })
}

fn query_shoutcast_v1(channel: &StreamChannel, timeout_secs: u64) -> Option<StreamStatus> {
    let started = Instant::now();
    let url = format!("{}/7.html", base_url(channel));
    let response = match agent(timeout_secs).get(&url).call() {
        Ok(response) => response,
        Err(error) => {
            return Some(StreamStatus::offline(
                channel.id,
                format!("SHOUTcast v1 request failed: {error}"),
                started.elapsed().as_millis() as i64,
            ))
        }
    };
    let status = response.status().as_u16();
    if !(200..300).contains(&status) {
        return Some(StreamStatus::offline(
            channel.id,
            format!("SHOUTcast v1 returned HTTP {status}"),
            started.elapsed().as_millis() as i64,
        ));
    }
    let mut response = response;
    let body = response.body_mut().read_to_string().unwrap_or_default();
    parse_shoutcast_v1_html(
        &body,
        channel.id,
        started.elapsed().as_millis() as i64,
    )
}

pub fn parse_shoutcast_v1_html(html: &str, channel_id: uuid::Uuid, latency_ms: i64) -> Option<StreamStatus> {
    let lower = html.to_lowercase();
    let content = if let (Some(start), Some(end)) = (lower.find("<body>"), lower.find("</body>")) {
        if end > start {
            html[start + 6..end].trim()
        } else {
            html.trim()
        }
    } else {
        html.trim()
    };
    let parts: Vec<&str> = content.splitn(7, ',').collect();
    if parts.len() < 6 {
        return None;
    }
    let current = parts[0].trim().parse().unwrap_or(0);
    let status = parts[1].trim().parse().unwrap_or(0);
    let peak = parts[2].trim().parse().unwrap_or(0);
    let max = parts[3].trim().parse().unwrap_or(0);
    let bitrate = parts[5].trim().parse().unwrap_or(0);
    let title = parts.get(6).copied().unwrap_or("").trim().to_string();
    if status == 0 {
        return Some(StreamStatus::offline(channel_id, "Stream offline", latency_ms));
    }
    Some(StreamStatus {
        channel_id,
        is_online: true,
        concurrent_listeners: current,
        peak_listeners: peak,
        max_listeners: max,
        audio_format: "MP3".into(),
        bit_rate_kbps: bitrate,
        stream_title: title,
        latency_ms,
        last_checked: Local::now(),
        status_message: format!("Online ({latency_ms}ms)"),
        ..Default::default()
    })
}

fn probe_direct(
    rattle: &RattleDecisions,
    channel: &StreamChannel,
    timeout_secs: u64,
) -> Option<StreamStatus> {
    let started = Instant::now();
    let response = match agent(timeout_secs)
        .get(&channel.formatted_url())
        .header("Icy-MetaData", "1")
        .header("Range", "bytes=0-1024")
        .call()
    {
        Ok(response) => response,
        Err(error) => {
            return Some(StreamStatus::offline(
                channel.id,
                format!("Direct stream request failed: {error}"),
                started.elapsed().as_millis() as i64,
            ))
        }
    };
    let status = response.status().as_u16();
    if !(200..300).contains(&status) {
        return Some(StreamStatus::offline(
            channel.id,
            format!("Direct stream returned HTTP {status}"),
            started.elapsed().as_millis() as i64,
        ));
    }
    let latency = started.elapsed().as_millis() as i64;
    let headers = response.headers();
    let icy_br = headers.get("icy-br").and_then(|v| v.to_str().ok()).unwrap_or("");
    let icy_name = headers.get("icy-name").and_then(|v| v.to_str().ok()).unwrap_or("");
    let icy_genre = headers.get("icy-genre").and_then(|v| v.to_str().ok()).unwrap_or("");
    let content_type = headers
        .get("content-type")
        .and_then(|v| v.to_str().ok())
        .unwrap_or("");
    let format = rattle.format_from_mime(content_type, "");
    Some(StreamStatus {
        channel_id: channel.id,
        is_online: true,
        concurrent_listeners: 0,
        audio_format: format,
        bit_rate_kbps: rattle.parse_bitrate(icy_br),
        stream_title: if icy_name.is_empty() { channel.name.clone() } else { icy_name.to_string() },
        server_description: icy_genre.to_string(),
        latency_ms: latency,
        last_checked: Local::now(),
        status_message: format!("Online ({latency}ms)"),
        raw_content_type: content_type.to_string(),
        ..Default::default()
    })
}

pub fn fetch_listeners(
    rattle: &RattleDecisions,
    channel: &StreamChannel,
    default_password: &str,
    timeout_secs: u64,
) -> Result<Vec<ListenerInfo>, String> {
    let password = if channel.use_default_password {
        default_password.to_string()
    } else {
        channel.custom_password.clone()
    };
    let url = format!(
        "{}/admin/listclients?mount={}",
        base_url(channel),
        urlencoding(&channel.mount_path)
    );
    let mut request = agent(timeout_secs).get(&url);
    if !password.is_empty() {
        let auth = base64::engine::general_purpose::STANDARD.encode(format!("admin:{password}"));
        request = request.header("Authorization", format!("Basic {auth}"));
    }
    let response = request.call().map_err(|e| e.to_string())?;
    let status = response.status().as_u16();
    if !(200..300).contains(&status) {
        return Err(format!("Admin listener list returned HTTP {status}"));
    }
    let mut response = response;
    let body = response.body_mut().read_to_string().map_err(|e| e.to_string())?;
    let trimmed = body.trim_start();
    if trimmed.starts_with('[') || trimmed.starts_with('{') {
        parse_listeners_json(rattle, trimmed)
    } else {
        parse_listeners_xml(rattle, &body)
    }
}

fn parse_listeners_json(rattle: &RattleDecisions, json: &str) -> Result<Vec<ListenerInfo>, String> {
    let value: Value = serde_json::from_str(json).map_err(|e| e.to_string())?;
    let array = if let Some(array) = value.as_array() {
        array
    } else if let Some(array) = value.get("listeners").and_then(Value::as_array) {
        array
    } else {
        return Err("Listener list JSON was not an array".into());
    };
    let mut listeners = Vec::new();
    for item in array {
        let ip = item
            .get("IpAddress")
            .or_else(|| item.get("ipAddress"))
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let user_agent = item
            .get("UserAgent")
            .or_else(|| item.get("userAgent"))
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let connected_seconds = get_i64(item, "ConnectedSeconds")
            .max(get_i64(item, "connectedSeconds"))
            as i32;
        let id = get_i64(item, "Id").max(get_i64(item, "id"));
        let bytes_sent = get_i64(item, "BytesSent").max(get_i64(item, "bytesSent"));
        let location = item
            .get("Location")
            .or_else(|| item.get("location"))
            .and_then(Value::as_str)
            .filter(|value| !value.is_empty())
            .map(str::to_string)
            .unwrap_or_else(|| rattle.ip_location(&ip));
        listeners.push(ListenerInfo {
            id,
            ip_address: ip,
            user_agent,
            connected_seconds,
            bytes_sent,
            location,
        });
    }
    Ok(listeners)
}

pub fn parse_listeners_xml(
    rattle: &RattleDecisions,
    xml: &str,
) -> Result<Vec<ListenerInfo>, String> {
    let document = roxmltree::Document::parse(xml).map_err(|e| e.to_string())?;
    let mut listeners = Vec::new();
    for node in document
        .descendants()
        .filter(|n| n.is_element() && n.has_tag_name("listener"))
    {
        let ip = child_text(node, "IP").unwrap_or_default();
        let user_agent = child_text(node, "UserAgent").unwrap_or_default();
        let connected = child_text(node, "Connected")
            .and_then(|v| v.parse().ok())
            .unwrap_or(0);
        let id = child_text(node, "ID")
            .and_then(|v| v.parse().ok())
            .unwrap_or(0);
        listeners.push(ListenerInfo {
            id,
            location: rattle.ip_location(&ip),
            ip_address: ip,
            user_agent,
            connected_seconds: connected,
            bytes_sent: 0,
        });
    }
    Ok(listeners)
}

fn child_text(node: Node<'_, '_>, name: &str) -> Option<String> {
    node.children()
        .find(|n| n.is_element() && n.has_tag_name(name))
        .and_then(|n| n.text())
        .map(|text| text.trim().to_string())
}

fn get_i64(value: &Value, key: &str) -> i64 {
    value
        .get(key)
        .and_then(|v| v.as_i64().or_else(|| v.as_str().and_then(|s| s.parse().ok())))
        .unwrap_or(0)
}

fn urlencoding(value: &str) -> String {
    let mut out = String::new();
    for byte in value.bytes() {
        if byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_' | b'.' | b'~') {
            out.push(byte as char);
        } else {
            out.push_str(&format!("%{byte:02X}"));
        }
    }
    out
}
