use rand::Rng;
use serde_json::json;
use std::io::{Read, Write};
use std::net::{TcpListener, TcpStream};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::thread::{self, JoinHandle};
use std::time::Duration;

pub struct MockServer {
    port: u16,
    stop: Arc<AtomicBool>,
    handle: Option<JoinHandle<()>>,
}

impl MockServer {
    pub fn start(port: u16) -> Result<Self, String> {
        let listener = TcpListener::bind(("127.0.0.1", port))
            .map_err(|e| format!("Demo feed could not listen on 127.0.0.1:{port}: {e}"))?;
        listener
            .set_nonblocking(true)
            .map_err(|e| format!("Demo feed listener setup failed: {e}"))?;
        let stop = Arc::new(AtomicBool::new(false));
        let stop_thread = stop.clone();
        let handle = thread::Builder::new()
            .name("demo-feed".into())
            .spawn(move || {
                while !stop_thread.load(Ordering::SeqCst) {
                    match listener.accept() {
                        Ok((mut stream, _)) => {
                            let _ = handle_connection(&mut stream, port);
                        }
                        Err(error) if error.kind() == std::io::ErrorKind::WouldBlock => {
                            thread::sleep(Duration::from_millis(8));
                        }
                        Err(_) => break,
                    }
                }
            })
            .map_err(|e| e.to_string())?;
        Ok(Self {
            port,
            stop,
            handle: Some(handle),
        })
    }

    pub fn port(&self) -> u16 {
        self.port
    }

    pub fn stop(&mut self) {
        self.stop.store(true, Ordering::SeqCst);
        if let Some(handle) = self.handle.take() {
            let _ = handle.join();
        }
    }
}

impl Drop for MockServer {
    fn drop(&mut self) {
        self.stop();
    }
}

fn handle_connection(stream: &mut TcpStream, port: u16) -> std::io::Result<()> {
    stream.set_read_timeout(Some(Duration::from_secs(2)))?;
    let mut buffer = vec![0u8; 16384];
    let mut request = Vec::new();
    loop {
        let read = stream.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        request.extend_from_slice(&buffer[..read]);
        if request.windows(4).any(|w| w == b"\r\n\r\n") || request.len() > 32768 {
            break;
        }
    }
    let text = String::from_utf8_lossy(&request);
    let Some(first_line) = text.lines().next() else {
        return Ok(());
    };
    let mut parts = first_line.split_whitespace();
    let method = parts.next().unwrap_or("");
    let target = parts.next().unwrap_or("/");
    if method != "GET" && method != "HEAD" {
        return write_response(stream, 405, "text/plain", b"Method not allowed");
    }
    let (path, query) = target.split_once('?').unwrap_or((target, ""));
    let path = path.to_lowercase();
    let query = query.to_lowercase();

    if path == "/status-json.xsl" {
        let live = 140 + rand::thread_rng().gen_range(-5..8);
        let mobile = 85 + rand::thread_rng().gen_range(-3..4);
        let studio = 12 + rand::thread_rng().gen_range(-1..2);
        let json = json!({
            "icestats": {
                "admin": "admin@radio.example",
                "host": "127.0.0.1",
                "location": "Local Demo Feed",
                "server_id": "RTSAS-Rattle-Rust Demo Mock/1.0",
                "source": [
                    {
                        "audio_info": "channels=2;samplerate=44100;bitrate=320",
                        "bitrate": 320,
                        "genre": "Rock / Alternative",
                        "listener_peak": 250,
                        "listeners": live,
                        "listenurl": format!("http://127.0.0.1:{port}/live"),
                        "server_description": "Main High-Quality Studio Live Broadcast",
                        "server_name": "RTSAS Demo FM - Live Main",
                        "server_type": "audio/mpeg",
                        "title": "Demo Track - Bohemian Rhapsody"
                    },
                    {
                        "audio_info": "channels=2;samplerate=44100;bitrate=64",
                        "bitrate": 64,
                        "genre": "Pop / Hits",
                        "listener_peak": 120,
                        "listeners": mobile,
                        "listenurl": format!("http://127.0.0.1:{port}/mobile.aac"),
                        "server_description": "Low Bandwidth Mobile Stream",
                        "server_name": "RTSAS Demo FM - Mobile",
                        "server_type": "audio/aacp",
                        "title": "Demo Track - Get Lucky"
                    },
                    {
                        "audio_info": "channels=2;samplerate=96000;bitrate=1411",
                        "bitrate": 1411,
                        "genre": "Audiophile FLAC",
                        "listener_peak": 30,
                        "listeners": studio,
                        "listenurl": format!("http://127.0.0.1:{port}/studio.flac"),
                        "server_description": "Master Lossless Feed",
                        "server_name": "RTSAS Demo FM - Studio Master",
                        "server_type": "audio/flac",
                        "title": "Demo Track - Sultans of Swing"
                    }
                ]
            }
        });
        return write_response(stream, 200, "application/json", json.to_string().as_bytes());
    }

    if path == "/admin/stats.xml" || path == "/admin/stats" {
        let live = 140 + rand::thread_rng().gen_range(1..10);
        let mobile = 80 + rand::thread_rng().gen_range(1..10);
        let studio = 12 + rand::thread_rng().gen_range(0..3);
        let xml = format!(
            "<icestats><source mount=\"/live\"><listeners>{live}</listeners><listener_peak>250</listener_peak><max_listeners>500</max_listeners><bitrate>320</bitrate><server_type>audio/mpeg</server_type><audio_info>channels=2;samplerate=44100;bitrate=320</audio_info><title>Demo Track - Time</title><server_name>RTSAS Demo FM - Live Main</server_name></source><source mount=\"/mobile.aac\"><listeners>{mobile}</listeners><listener_peak>120</listener_peak><max_listeners>300</max_listeners><bitrate>64</bitrate><server_type>audio/aacp</server_type><audio_info>channels=2;samplerate=44100;bitrate=64</audio_info><title>Demo Track - Time</title><server_name>RTSAS Demo FM - Mobile</server_name></source><source mount=\"/studio.flac\"><listeners>{studio}</listeners><listener_peak>30</listener_peak><max_listeners>50</max_listeners><bitrate>1411</bitrate><server_type>audio/flac</server_type><audio_info>channels=2;samplerate=96000;bitrate=1411</audio_info><title>Demo Track - Sultans of Swing</title><server_name>RTSAS Demo FM - Studio Master</server_name></source></icestats>"
        );
        return write_response(stream, 200, "application/xml", xml.as_bytes());
    }

    if path == "/admin/listclients" || path == "/admin/listclients.xsl" {
        let xml = "<icestats><source mount=\"/live\"><Listeners>5</Listeners><listener><IP>192.168.1.105</IP><UserAgent>VLC/3.0.18 LibVLC/3.0.18</UserAgent><Connected>2450</Connected><ID>1001</ID></listener><listener><IP>88.241.15.22</IP><UserAgent>Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/122.0.0.0</UserAgent><Connected>1340</Connected><ID>1002</ID></listener><listener><IP>178.233.19.84</IP><UserAgent>WinampMPEG/5.66</UserAgent><Connected>890</Connected><ID>1003</ID></listener><listener><IP>212.156.40.11</IP><UserAgent>Foobar2000/1.6.11</UserAgent><Connected>420</Connected><ID>1004</ID></listener><listener><IP>95.70.182.33</IP><UserAgent>AIMP/5.11</UserAgent><Connected>150</Connected><ID>1005</ID></listener></source></icestats>";
        return write_response(stream, 200, "application/xml", xml.as_bytes());
    }

    if path == "/stats" && query.contains("json=1") {
        let current = 64 + rand::thread_rng().gen_range(-2..3);
        let json = json!({
            "currentlisteners": current,
            "peaklisteners": 110,
            "maxlisteners": 250,
            "uniquelisteners": 60,
            "bitrate": 192,
            "samprate": 44100,
            "streamstatus": 1,
            "songtitle": "Demo Track - Every Breath You Take",
            "servertitle": "RTSAS Demo SHOUTcast Stream",
            "content": "audio/mpeg"
        });
        return write_response(stream, 200, "application/json", json.to_string().as_bytes());
    }

    if path == "/7.html" {
        let current = 55 + rand::thread_rng().gen_range(-2..3);
        let html = format!(
            "<html><body>{current},1,95,200,52,128,Demo Track - Heroes</body></html>"
        );
        return write_response(stream, 200, "text/html", html.as_bytes());
    }

    if path == "/live" || path == "/mobile.aac" || path == "/studio.flac" {
        let (bitrate, name, genre, content_type) = match path.as_str() {
            "/mobile.aac" => ("64", "RTSAS Demo FM - Mobile", "Pop", "audio/aacp"),
            "/studio.flac" => ("1411", "RTSAS Demo FM - Studio Master", "Audiophile FLAC", "audio/flac"),
            _ => ("320", "RTSAS Demo FM - Live Main", "Rock", "audio/mpeg"),
        };
        let headers = format!(
            "HTTP/1.1 200 OK\r\nContent-Type: {content_type}\r\nContent-Length: 512\r\nicy-br: {bitrate}\r\nicy-name: {name}\r\nicy-genre: {genre}\r\nConnection: close\r\n\r\n"
        );
        stream.write_all(headers.as_bytes())?;
        if method == "GET" {
            stream.write_all(&[0u8; 512])?;
        }
        return Ok(());
    }

    write_response(stream, 404, "text/plain", b"Demo endpoint not found")
}

fn write_response(
    stream: &mut TcpStream,
    status: u16,
    content_type: &str,
    body: &[u8],
) -> std::io::Result<()> {
    let reason = match status {
        200 => "OK",
        404 => "Not Found",
        405 => "Method Not Allowed",
        _ => "Error",
    };
    let headers = format!(
        "HTTP/1.1 {status} {reason}\r\nContent-Type: {content_type}; charset=utf-8\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    );
    stream.write_all(headers.as_bytes())?;
    stream.write_all(body)?;
    stream.flush()
}
