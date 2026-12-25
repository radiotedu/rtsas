//! The Rust port of `IcecastStreamMonitor/Services/StreamMonitorService.cs`.

#![forbid(unsafe_code)]

use std::net::IpAddr;
use std::sync::OnceLock;

use regex::Regex;
use roxmltree::{Document, Node, ParsingOptions};

fn parse_dotnet_xml(input: &str) -> Option<Document<'_>> {
    // .NET XDocument.Parse(string) reads via StringReader and rejects a leading BOM,
    // while allowing DTDs and internal entity expansion.
    if input.starts_with('\u{FEFF}') {
        return None;
    }
    Document::parse_with_options(
        input,
        ParsingOptions {
            allow_dtd: true,
            ..Default::default()
        },
    )
    .ok()
}

fn is_dotnet_number_ws(c: char) -> bool {
    matches!(c, ' ' | '\t' | '\n' | '\x0B' | '\x0C' | '\r')
}

fn parse_dotnet_i32(s: &str) -> Option<i32> {
    let trimmed = s.trim_end_matches('\0').trim_matches(is_dotnet_number_ws);
    if trimmed.is_empty() {
        return None;
    }
    trimmed.parse::<i32>().ok()
}

fn child_element_value(node: Node<'_, '_>, name: &str) -> Option<String> {
    let child = node.children().find(|n| {
        n.is_element() && n.tag_name().namespace().is_none() && n.tag_name().name() == name
    })?;
    let mut text = String::new();
    for desc in child.descendants() {
        if desc.is_text()
            && let Some(t) = desc.text()
        {
            text.push_str(t);
        }
    }
    Some(text)
}

fn resolve_ip_location(ip: &str) -> &'static str {
    if ip == "127.0.0.1"
        || ip == "::1"
        || ip.starts_with("192.168.")
        || ip.starts_with("10.")
        || ip.starts_with("172.16.")
    {
        "Local / LAN"
    } else {
        "Remote Client"
    }
}

fn listener_json(
    id: i32,
    ip_address: &str,
    user_agent: &str,
    connected_seconds: i32,
) -> serde_json::Value {
    serde_json::json!({
        "Id": id,
        "IpAddress": ip_address,
        "UserAgent": user_agent,
        "ConnectedSeconds": connected_seconds,
        "BytesSent": 0i64,
        "Location": resolve_ip_location(ip_address),
    })
}

fn is_dotnet_ip_address(s: &str) -> bool {
    if s.parse::<IpAddr>().is_ok() {
        return true;
    }
    // .NET IPAddress.TryParse also accepts 1..=4 part IPv4 shorthand (decimal/octal/0x hex)
    if s.contains(':') || s.is_empty() {
        return false;
    }
    let parts: Vec<&str> = s.split('.').collect();
    if parts.is_empty() || parts.len() > 4 || parts.iter().any(|p| p.is_empty()) {
        return false;
    }
    let parse_part = |p: &str| -> Option<u32> {
        if let Some(hex) = p.strip_prefix("0x").or_else(|| p.strip_prefix("0X")) {
            if hex.is_empty() {
                return None;
            }
            u32::from_str_radix(hex, 16).ok()
        } else if p.len() > 1 && p.starts_with('0') {
            u32::from_str_radix(p, 8).ok()
        } else {
            p.parse::<u32>().ok()
        }
    };
    let mut vals = Vec::with_capacity(parts.len());
    for p in parts {
        let Some(v) = parse_part(p) else {
            return false;
        };
        vals.push(v);
    }
    match vals.as_slice() {
        [_] => true,
        [a, b] => *a <= 255 && *b <= 0xFF_FFFF,
        [a, b, c] => *a <= 255 && *b <= 255 && *c <= 0xFFFF,
        [a, b, c, d] => *a <= 255 && *b <= 255 && *c <= 255 && *d <= 255,
        _ => false,
    }
}

fn html_ip_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        // INFALLIBLE: static valid regex pattern matching `(?:IP|ip)[\s:>]+([0-9a-fA-F\.:]+)`.
        Regex::new(r"(?:[Ii][Pp])[\s:>]+([0-9a-fA-F\.:]+)").expect("static regex is valid")
    })
}

/// Port of `ParseIcecastListenersXml` (`IcecastStreamMonitor/Services/StreamMonitorService.cs:713`).
pub fn parse_icecast_listeners_xml(xml_or_html: String) -> Result<Vec<serde_json::Value>, String> {
    let mut result = Vec::new();
    if let Some(doc) = parse_dotnet_xml(&xml_or_html) {
        let mut idx: i32 = 1;
        for node in doc.descendants().filter(|n| {
            n.is_element()
                && n.tag_name().namespace().is_none()
                && n.tag_name().name() == "listener"
        }) {
            let ip = child_element_value(node, "IP")
                .or_else(|| child_element_value(node, "ip"))
                .unwrap_or_default();
            let ua = child_element_value(node, "UserAgent")
                .or_else(|| child_element_value(node, "useragent"))
                .unwrap_or_default();
            let connected = child_element_value(node, "Connected")
                .or_else(|| child_element_value(node, "connected"))
                .as_deref()
                .and_then(parse_dotnet_i32)
                .unwrap_or(0);
            let id = match child_element_value(node, "ID")
                .or_else(|| child_element_value(node, "id"))
                .as_deref()
                .and_then(parse_dotnet_i32)
            {
                Some(i) => i,
                None => {
                    let cur = idx;
                    idx = idx.wrapping_add(1);
                    cur
                }
            };

            if !ip.chars().all(char::is_whitespace) {
                let ip_trimmed = ip.trim();
                let ua_clean = if ua.chars().all(char::is_whitespace) {
                    "Unknown Player"
                } else {
                    ua.trim()
                };
                result.push(listener_json(id, ip_trimmed, ua_clean, connected));
            }
        }
    } else {
        let mut id: i32 = 1;
        for caps in html_ip_regex().captures_iter(&xml_or_html) {
            if let Some(m) = caps.get(1) {
                let ip = m.as_str();
                if is_dotnet_ip_address(ip) {
                    let cur = id;
                    id = id.wrapping_add(1);
                    result.push(listener_json(cur, ip, "Web Player / Stream Client", 60));
                }
            }
        }
    }

    Ok(result)
}

/// Port of `ParseShoutcastListenersXml` (`IcecastStreamMonitor/Services/StreamMonitorService.cs:767`).
pub fn parse_shoutcast_listeners_xml(
    xml: Option<String>,
) -> Result<Vec<serde_json::Value>, String> {
    let Some(xml) = xml else {
        return Ok(Vec::new());
    };
    let mut result = Vec::new();
    if let Some(doc) = parse_dotnet_xml(&xml) {
        let mut idx: i32 = 1;
        for node in doc.descendants().filter(|n| {
            n.is_element()
                && n.tag_name().namespace().is_none()
                && n.tag_name().name() == "LISTENER"
        }) {
            let ip = child_element_value(node, "HOSTNAME")
                .or_else(|| child_element_value(node, "IP"))
                .unwrap_or_default();
            let ua = child_element_value(node, "USERAGENT").unwrap_or_default();
            let connected = child_element_value(node, "CONNECTTIME")
                .as_deref()
                .and_then(parse_dotnet_i32)
                .unwrap_or(0);
            let id = match child_element_value(node, "UID")
                .or_else(|| child_element_value(node, "POINTER"))
                .as_deref()
                .and_then(parse_dotnet_i32)
            {
                Some(i) => i,
                None => {
                    let cur = idx;
                    idx = idx.wrapping_add(1);
                    cur
                }
            };

            if !ip.chars().all(char::is_whitespace) {
                let ip_trimmed = ip.trim();
                let ua_clean = if ua.chars().all(char::is_whitespace) {
                    "SHOUTcast Client"
                } else {
                    ua.trim()
                };
                result.push(listener_json(id, ip_trimmed, ua_clean, connected));
            }
        }
    }

    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_icecast_xml_and_html_fallback() {
        let xml = "<icestats><listener><IP>127.0.0.1</IP><UserAgent>VLC</UserAgent><Connected>125</Connected><ID>42</ID></listener></icestats>";
        let list = parse_icecast_listeners_xml(xml.into()).unwrap();
        assert_eq!(list.len(), 1);
        assert_eq!(list[0]["Id"], 42);
        assert_eq!(list[0]["IpAddress"], "127.0.0.1");
        assert_eq!(list[0]["Location"], "Local / LAN");

        let html = "<html><td>IP: 8.8.8.8</td><td>ip> 2001:db8::1</td><td>IP: ::1";
        let list2 = parse_icecast_listeners_xml(html.into()).unwrap();
        assert_eq!(list2.len(), 3);
        assert_eq!(list2[0]["IpAddress"], "8.8.8.8");
        assert_eq!(list2[0]["Location"], "Remote Client");
        assert_eq!(list2[1]["IpAddress"], "2001:db8::1");
        assert_eq!(list2[1]["Location"], "Remote Client");
        // Greedy `[\s:>]+` consumes `: ::`, leaving `"1"`, which .NET IPAddress.TryParse accepts.
        assert_eq!(list2[2]["IpAddress"], "1");
    }

    #[test]
    fn parses_shoutcast_xml_and_ignores_invalid() {
        let xml = "<SHOUTCASTSERVER><LISTENER><HOSTNAME>10.0.0.5</HOSTNAME><USERAGENT>Winamp</USERAGENT><CONNECTTIME>3661</CONNECTTIME><UID>7</UID></LISTENER></SHOUTCASTSERVER>";
        let list = parse_shoutcast_listeners_xml(Some(xml.into())).unwrap();
        assert_eq!(list.len(), 1);
        assert_eq!(list[0]["Id"], 7);
        assert_eq!(list[0]["UserAgent"], "Winamp");
        assert_eq!(list[0]["ConnectedSeconds"], 3661);

        assert!(
            parse_shoutcast_listeners_xml(Some("<broken".into()))
                .unwrap()
                .is_empty()
        );
        assert!(parse_shoutcast_listeners_xml(None).unwrap().is_empty());
        assert!(
            parse_shoutcast_listeners_xml(Some("\u{FEFF}<SHOUTCASTSERVER><LISTENER><HOSTNAME>1.2.3.4</HOSTNAME></LISTENER></SHOUTCASTSERVER>".into()))
                .unwrap()
                .is_empty()
        );
    }
}
