//! LocalSend (protocol v2): multicast discovery, an HTTP receive server on 53317, sending to nearby devices
//! (HTTPS with self-signed certs accepted, like LocalSend itself), a device picker popup and the Explorer
//! "Send with LocalSend" verb. All networking runs on worker threads; the UI only reads the device list.
use crate::gfx::*;
use crate::sys::*;
use crate::util::*;
use crate::win;
use crate::*;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{Ipv4Addr, SocketAddr, TcpListener, TcpStream, UdpSocket};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

const PORT: u16 = 53317;
const GROUP: Ipv4Addr = Ipv4Addr::new(224, 0, 0, 167);

#[derive(Clone)]
pub struct Dev {
    pub fp: String,
    pub alias: String,
    pub ip: String,
    pub port: u16,
    pub https: bool,
    pub seen: Instant,
}

pub static NOTES: Mutex<Vec<(String, String)>> = Mutex::new(Vec::new());
static MSG: std::sync::atomic::AtomicIsize = std::sync::atomic::AtomicIsize::new(0);
pub const WM_LS_NOTE: u32 = WM_APP + 6;

pub fn post_note(title: &str, body: &str) {
    NOTES.lock().unwrap().push((title.to_string(), body.to_string()));
    unsafe {
        let _ = PostMessageW(Some(HWND(MSG.load(std::sync::atomic::Ordering::SeqCst) as *mut _)), WM_LS_NOTE, WPARAM(0), LPARAM(0));
    }
}

fn agent() -> ureq::Agent {
    let tls = ureq::tls::TlsConfig::builder().disable_verification(true).build();
    let cfg = ureq::Agent::config_builder().tls_config(tls).timeout_global(Some(Duration::from_secs(3600))).http_status_as_error(false).build();
    ureq::Agent::new_with_config(cfg)
}

fn me(fp: &str) -> Value {
    json!({
        "alias": std::env::var("COMPUTERNAME").unwrap_or_else(|_| "Windows PC".into()),
        "version": "2.0", "deviceModel": "Windows", "deviceType": "desktop",
        "fingerprint": fp, "port": PORT, "protocol": "http", "download": false
    })
}

pub struct LocalSend {
    pub devices: Arc<Mutex<Vec<Dev>>>,
    fp: String,
    started: bool,
}

impl LocalSend {
    pub fn new() -> LocalSend {
        let t = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(1);
        LocalSend { devices: Arc::new(Mutex::new(vec![])), fp: format!("{:016x}{:016x}", t as u64, (t >> 64) as u64 ^ (std::process::id() as u64) << 20), started: false }
    }
    pub fn start(&mut self, msg: isize) {
        if self.started {
            return;
        }
        self.started = true;
        MSG.store(msg, std::sync::atomic::Ordering::SeqCst);
        let (devs, fp) = (self.devices.clone(), self.fp.clone());
        std::thread::spawn({
            let (devs, fp) = (devs.clone(), fp.clone());
            move || discovery(devs, fp)
        });
        std::thread::spawn(move || server(fp));
        ensure_verb();
    }
    pub fn list(&self) -> Vec<Dev> {
        let mut v: Vec<Dev> = self.devices.lock().unwrap().iter().filter(|d| d.seen.elapsed().as_secs() < 90).cloned().collect();
        v.sort_by(|a, b| a.alias.to_lowercase().cmp(&b.alias.to_lowercase()));
        v
    }
    pub fn announce_now(&self) {
        let fp = self.fp.clone();
        std::thread::spawn(move || {
            if let Ok(s) = UdpSocket::bind("0.0.0.0:0") {
                let mut m = me(&fp);
                m["announce"] = json!(true);
                let _ = s.send_to(m.to_string().as_bytes(), (GROUP, PORT));
            }
        });
    }
    pub fn send(&self, dev: Dev, files: Vec<String>) {
        let fp = self.fp.clone();
        std::thread::spawn(move || {
            let n = files.len();
            match do_send(&fp, &dev, &files) {
                Ok(()) => post_note("Sent", &format!("{} file{} to {}", n, if n == 1 { "" } else { "s" }, dev.alias)),
                Err(e) => post_note("LocalSend failed", &e),
            }
        });
    }
}

fn learn(devs: &Arc<Mutex<Vec<Dev>>>, v: &Value, ip: String, my_fp: &str) -> bool {
    let fp = v["fingerprint"].as_str().unwrap_or("").to_string();
    if fp.is_empty() || fp == my_fp {
        return false;
    }
    let d = Dev { fp: fp.clone(), alias: v["alias"].as_str().unwrap_or("Device").to_string(), ip, port: v["port"].as_u64().unwrap_or(PORT as u64) as u16, https: v["protocol"].as_str().unwrap_or("https") == "https", seen: Instant::now() };
    let mut g = devs.lock().unwrap();
    g.retain(|x| x.fp != fp);
    g.push(d);
    true
}

fn discovery(devs: Arc<Mutex<Vec<Dev>>>, fp: String) {
    use socket2::{Domain, Protocol, Socket, Type};
    let Ok(sock) = Socket::new(Domain::IPV4, Type::DGRAM, Some(Protocol::UDP)) else { return };
    let _ = sock.set_reuse_address(true);
    if sock.bind(&SocketAddr::from((Ipv4Addr::UNSPECIFIED, PORT)).into()).is_err() {
        log("localsend: udp bind failed (LocalSend app running?)");
        return;
    }
    let _ = sock.join_multicast_v4(&GROUP, &Ipv4Addr::UNSPECIFIED);
    let udp: UdpSocket = sock.into();
    let _ = udp.set_read_timeout(Some(Duration::from_secs(1)));
    let mut last_announce: Option<Instant> = None;
    let mut buf = [0u8; 4096];
    loop {
        if last_announce.map(|t| t.elapsed().as_secs() >= 15).unwrap_or(true) {
            let mut m = me(&fp);
            m["announce"] = json!(true);
            let _ = udp.send_to(m.to_string().as_bytes(), (GROUP, PORT));
            last_announce = Some(Instant::now());
        }
        if let Ok((n, from)) = udp.recv_from(&mut buf) {
            if let Ok(v) = serde_json::from_slice::<Value>(&buf[..n]) {
                let ip = from.ip().to_string();
                if learn(&devs, &v, ip.clone(), &fp) && v["announce"].as_bool().unwrap_or(false) {
                    // reply so the other side learns about us
                    let (port, https) = (v["port"].as_u64().unwrap_or(PORT as u64), v["protocol"].as_str().unwrap_or("https") == "https");
                    let fp2 = fp.clone();
                    std::thread::spawn(move || {
                        let url = format!("{}://{}:{}/api/localsend/v2/register", if https { "https" } else { "http" }, ip, port);
                        let _ = agent().post(&url).header("Content-Type", "application/json").send(me(&fp2).to_string());
                    });
                }
            }
        }
    }
}

fn base_dir() -> std::path::PathBuf {
    let up = std::env::var("USERPROFILE").unwrap_or_else(|_| ".".into());
    let d = std::path::PathBuf::from(up).join("Downloads").join("LocalSend");
    let _ = std::fs::create_dir_all(&d);
    d
}

fn unique(dir: &std::path::Path, name: &str) -> std::path::PathBuf {
    let clean: String = name.chars().map(|c| if r#"<>:"/\|?*"#.contains(c) { '_' } else { c }).collect();
    let p = dir.join(&clean);
    if !p.exists() {
        return p;
    }
    let (stem, ext) = match clean.rsplit_once('.') {
        Some((a, b)) => (a.to_string(), format!(".{}", b)),
        None => (clean.clone(), String::new()),
    };
    for i in 1..1000 {
        let c = dir.join(format!("{} ({}){}", stem, i, ext));
        if !c.exists() {
            return c;
        }
    }
    p
}

struct Session {
    files: HashMap<String, (String, String)>, // id -> (token, name)
}

fn server(fp: String) {
    let Ok(l) = TcpListener::bind(("0.0.0.0", PORT)) else {
        log("localsend: tcp bind failed");
        return;
    };
    let sessions: Arc<Mutex<HashMap<String, Session>>> = Arc::new(Mutex::new(HashMap::new()));
    for c in l.incoming().flatten() {
        let (fp, sessions) = (fp.clone(), sessions.clone());
        std::thread::spawn(move || {
            let _ = handle(c, &fp, &sessions);
        });
    }
}

fn respond(s: &mut TcpStream, code: u16, body: &str) {
    let text = match code {
        200 => "OK",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        413 => "Payload Too Large",
        500 => "Internal Server Error",
        _ => "Error",
    };
    let _ = write!(s, "HTTP/1.1 {} {}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}", code, text, body.len(), body);
}

const MAX_HEADER_LINES: usize = 128;
const MAX_HEADER_LINE_LEN: usize = 8192;
const MAX_TRAILER_LINES: usize = 64;
const MAX_UPLOAD_BYTES: u64 = 64 * 1024 * 1024 * 1024;
static UPLOAD_SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(1);

#[derive(Debug, PartialEq, Eq)]
enum BodyFraming {
    Chunked,
    ContentLength(u64),
    None,
}

#[derive(Debug, PartialEq, Eq)]
enum BodyError {
    BadRequest,
    Incomplete,
    PayloadTooLarge,
    Io,
}

impl BodyError {
    fn http_status(&self) -> u16 {
        match self {
            BodyError::BadRequest | BodyError::Incomplete => 400,
            BodyError::PayloadTooLarge => 413,
            BodyError::Io => 500,
        }
    }
}

/// 读取一行（以 `\n` 结尾），限制单行最大字节数，遇到纯 EOF 返回 Ok(None)。
fn read_line_limited<R: BufRead>(r: &mut R, max_len: usize) -> Result<Option<String>, BodyError> {
    let mut out = Vec::new();
    loop {
        let avail = match r.fill_buf() {
            Ok(b) => b,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(_) => return Err(BodyError::Io),
        };
        if avail.is_empty() {
            if out.is_empty() {
                return Ok(None);
            }
            return String::from_utf8(out).map(Some).map_err(|_| BodyError::BadRequest);
        }
        if let Some(pos) = avail.iter().position(|&b| b == b'\n') {
            let take = pos + 1;
            if out.len().saturating_add(take) > max_len {
                return Err(BodyError::BadRequest);
            }
            out.extend_from_slice(&avail[..take]);
            r.consume(take);
            return String::from_utf8(out).map(Some).map_err(|_| BodyError::BadRequest);
        }
        if out.len().saturating_add(avail.len()) > max_len {
            return Err(BodyError::BadRequest);
        }
        let n = avail.len();
        out.extend_from_slice(avail);
        r.consume(n);
    }
}

fn parse_headers<R: BufRead>(r: &mut R) -> Result<BodyFraming, u16> {
    let mut content_length: Option<u64> = None;
    let mut transfer_codings: Vec<String> = Vec::new();
    for _ in 0..MAX_HEADER_LINES {
        let Some(line) = read_line_limited(r, MAX_HEADER_LINE_LEN).map_err(|e| e.http_status())? else {
            return Err(400);
        };
        let trimmed = line.trim_end_matches(&['\r', '\n'][..]);
        if trimmed.is_empty() {
            if !transfer_codings.is_empty() {
                if transfer_codings.len() == 1 && transfer_codings[0] == "chunked" {
                    return Ok(BodyFraming::Chunked);
                }
                return Err(400);
            }
            return Ok(match content_length {
                Some(n) => BodyFraming::ContentLength(n),
                None => BodyFraming::None,
            });
        }
        if let Some((name, val)) = trimmed.split_once(':') {
            let key = name.trim();
            if key.eq_ignore_ascii_case("transfer-encoding") {
                for part in val.split(',') {
                    let c = part.trim().to_ascii_lowercase();
                    if !c.is_empty() {
                        transfer_codings.push(c);
                    }
                }
            } else if key.eq_ignore_ascii_case("content-length") {
                let parsed = val.trim().parse::<u64>().map_err(|_| 400u16)?;
                if let Some(prev) = content_length {
                    if prev != parsed {
                        return Err(400);
                    }
                } else {
                    content_length = Some(parsed);
                }
            }
        }
    }
    Err(400)
}

fn read_exact_checked<R: Read>(r: &mut R, mut dst: &mut [u8]) -> Result<(), BodyError> {
    while !dst.is_empty() {
        match r.read(dst) {
            Ok(0) => return Err(BodyError::Incomplete),
            Ok(n) => dst = &mut dst[n..],
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(_) => return Err(BodyError::Io),
        }
    }
    Ok(())
}

/// 严格按 RFC 9112 解析 HTTP/1.1 Transfer-Encoding: chunked，校验块头、块数据完整性、块尾 CRLF 及 0\r\n\r\n 终止块。
fn read_chunked_body<R: BufRead, W: Write>(r: &mut R, w: &mut W, max_bytes: Option<u64>) -> Result<u64, BodyError> {
    let mut total: u64 = 0;
    let mut buf = vec![0u8; 64 * 1024];
    loop {
        let Some(line) = read_line_limited(r, 4096)? else {
            return Err(BodyError::Incomplete);
        };
        if !line.ends_with('\n') {
            return Err(BodyError::Incomplete);
        }
        let Some(no_crlf) = line.strip_suffix("\r\n") else {
            return Err(BodyError::BadRequest);
        };
        let size_part = no_crlf.split_once(';').map(|(s, _)| s).unwrap_or(no_crlf).trim();
        if size_part.is_empty() || !size_part.bytes().all(|b| b.is_ascii_hexdigit()) {
            return Err(BodyError::BadRequest);
        }
        let chunk_size = u64::from_str_radix(size_part, 16).map_err(|_| BodyError::BadRequest)?;
        if chunk_size == 0 {
            for _ in 0..=MAX_TRAILER_LINES {
                let Some(tline) = read_line_limited(r, MAX_HEADER_LINE_LEN)? else {
                    return Err(BodyError::Incomplete);
                };
                if !tline.ends_with('\n') {
                    return Err(BodyError::Incomplete);
                }
                let Some(t_no_crlf) = tline.strip_suffix("\r\n") else {
                    return Err(BodyError::BadRequest);
                };
                if t_no_crlf.is_empty() {
                    return Ok(total);
                }
            }
            return Err(BodyError::BadRequest);
        }
        let next_total = total.checked_add(chunk_size).ok_or(BodyError::PayloadTooLarge)?;
        if max_bytes.is_some_and(|m| next_total > m) {
            return Err(BodyError::PayloadTooLarge);
        }
        let mut left = chunk_size;
        while left > 0 {
            let cap = (left as usize).min(buf.len());
            match r.read(&mut buf[..cap]) {
                Ok(0) => return Err(BodyError::Incomplete),
                Ok(n) => {
                    w.write_all(&buf[..n]).map_err(|_| BodyError::Io)?;
                    left -= n as u64;
                    total += n as u64;
                }
                Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
                Err(_) => return Err(BodyError::Io),
            }
        }
        let mut crlf = [0u8; 2];
        read_exact_checked(r, &mut crlf)?;
        if crlf != *b"\r\n" {
            return Err(BodyError::BadRequest);
        }
    }
}

/// 严格按 Content-Length 读满指定字节数，若中途断连则返回 BodyError::Incomplete。
fn read_exact_body<R: Read, W: Write>(r: &mut R, w: &mut W, len: u64, max_bytes: Option<u64>) -> Result<u64, BodyError> {
    if max_bytes.is_some_and(|m| len > m) {
        return Err(BodyError::PayloadTooLarge);
    }
    let mut buf = vec![0u8; 64 * 1024];
    let mut left = len;
    while left > 0 {
        let cap = (left as usize).min(buf.len());
        match r.read(&mut buf[..cap]) {
            Ok(0) => return Err(BodyError::Incomplete),
            Ok(n) => {
                w.write_all(&buf[..n]).map_err(|_| BodyError::Io)?;
                left -= n as u64;
            }
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(_) => return Err(BodyError::Io),
        }
    }
    Ok(len)
}

fn read_body_to_writer<R: BufRead, W: Write>(
    r: &mut R,
    framing: &BodyFraming,
    w: &mut W,
    max_bytes: Option<u64>,
) -> Result<u64, BodyError> {
    match framing {
        BodyFraming::Chunked => read_chunked_body(r, w, max_bytes),
        BodyFraming::ContentLength(n) => read_exact_body(r, w, *n, max_bytes),
        BodyFraming::None => Ok(0),
    }
}

fn read_body_to_vec<R: BufRead>(r: &mut R, framing: &BodyFraming, max_bytes: usize) -> Result<Vec<u8>, BodyError> {
    let mut out = Vec::new();
    read_body_to_writer(r, framing, &mut out, Some(max_bytes as u64))?;
    Ok(out)
}

fn handle(stream: TcpStream, fp: &str, sessions: &Arc<Mutex<HashMap<String, Session>>>) -> std::io::Result<()> {
    let _ = stream.set_read_timeout(Some(Duration::from_secs(60)));
    let mut out = stream.try_clone()?;
    let mut r = BufReader::new(stream);
    let Ok(Some(line)) = read_line_limited(&mut r, MAX_HEADER_LINE_LEN) else {
        return Ok(());
    };
    let mut parts = line.split_whitespace();
    let (method, target) = (parts.next().unwrap_or("").to_string(), parts.next().unwrap_or("").to_string());
    let framing = match parse_headers(&mut r) {
        Ok(f) => f,
        Err(code) => {
            respond(&mut out, code, "{}");
            return Ok(());
        }
    };
    let (path, query) = target.split_once('?').unwrap_or((&target, ""));
    let q: HashMap<String, String> = query.split('&').filter_map(|kv| kv.split_once('=')).map(|(k, v)| (k.to_string(), v.to_string())).collect();
    match (method.as_str(), path) {
        (_, "/api/localsend/v2/register") | (_, "/api/localsend/v2/info") => {
            let _ = read_body_to_vec(&mut r, &framing, 65536);
            respond(&mut out, 200, &me(fp).to_string());
        }
        ("POST", "/api/localsend/v2/prepare-upload") => {
            let body = match read_body_to_vec(&mut r, &framing, 4 * 1024 * 1024) {
                Ok(b) => b,
                Err(e) => {
                    respond(&mut out, e.http_status(), "{}");
                    return Ok(());
                }
            };
            let v: Value = serde_json::from_slice(&body).unwrap_or(Value::Null);
            let alias = v["info"]["alias"].as_str().unwrap_or("A device").to_string();
            let Some(files) = v["files"].as_object() else {
                respond(&mut out, 400, "{}");
                return Ok(());
            };
            let names: Vec<String> = files.values().filter_map(|f| f["fileName"].as_str().map(|s| s.to_string())).collect();
            let preview = names.iter().take(6).cloned().collect::<Vec<_>>().join("\n");
            let more = if names.len() > 6 { format!("\n... and {} more", names.len() - 6) } else { String::new() };
            let ok = ask(&format!("{} wants to send you {} file{}:\n\n{}{}\n\nAccept? (saved to Downloads\\LocalSend)", alias, names.len(), if names.len() == 1 { "" } else { "s" }, preview, more));
            if !ok {
                respond(&mut out, 403, "{}");
                return Ok(());
            }
            let sid = format!("{:x}", Instant::now().elapsed().as_nanos() ^ (std::process::id() as u128) << 40 ^ std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0));
            let mut map = serde_json::Map::new();
            let mut sess = Session { files: HashMap::new() };
            for (id, f) in files {
                let token = format!("{:x}", std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0) ^ (id.len() as u128 * 7919));
                sess.files.insert(id.clone(), (token.clone(), f["fileName"].as_str().unwrap_or("file").to_string()));
                map.insert(id.clone(), json!(token));
            }
            sessions.lock().unwrap().insert(sid.clone(), sess);
            respond(&mut out, 200, &json!({"sessionId": sid, "files": map}).to_string());
        }
        ("POST", "/api/localsend/v2/upload") => {
            let (sid, fid, tok) = (q.get("sessionId").cloned().unwrap_or_default(), q.get("fileId").cloned().unwrap_or_default(), q.get("token").cloned().unwrap_or_default());
            let name = sessions.lock().unwrap().get(&sid).and_then(|s| s.files.get(&fid)).filter(|f| f.0 == tok).map(|f| f.1.clone());
            let Some(name) = name else {
                respond(&mut out, 403, "{}");
                return Ok(());
            };
            if matches!(framing, BodyFraming::None) {
                respond(&mut out, 400, "{}");
                return Ok(());
            }
            let dir = base_dir();
            let seq = UPLOAD_SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
            let tmp = dir.join(format!(".localsend-{}-{}.part", std::process::id(), seq));
            let mut f = match std::fs::File::create(&tmp) {
                Ok(f) => f,
                Err(_) => {
                    respond(&mut out, 500, "{}");
                    return Ok(());
                }
            };
            let write_res = read_body_to_writer(&mut r, &framing, &mut f, Some(MAX_UPLOAD_BYTES))
                .and_then(|_| f.flush().map_err(|_| BodyError::Io));
            drop(f);
            if let Err(e) = write_res {
                let _ = std::fs::remove_file(&tmp);
                respond(&mut out, e.http_status(), "{}");
                return Ok(());
            }
            let dest = unique(&dir, std::path::Path::new(&name).file_name().and_then(|s| s.to_str()).unwrap_or("file"));
            if std::fs::rename(&tmp, &dest).is_err() {
                let _ = std::fs::remove_file(&tmp);
                respond(&mut out, 500, "{}");
                return Ok(());
            }
            respond(&mut out, 200, "{}");
            let done = {
                let mut g = sessions.lock().unwrap();
                if let Some(s) = g.get_mut(&sid) {
                    s.files.remove(&fid);
                    s.files.is_empty()
                } else {
                    false
                }
            };
            post_note("Received", &dest.file_name().map(|s| s.to_string_lossy().to_string()).unwrap_or_default());
            if done {
                sessions.lock().unwrap().remove(&sid);
            }
        }
        (_, "/api/localsend/v2/cancel") => {
            if let Some(sid) = q.get("sessionId") {
                sessions.lock().unwrap().remove(sid);
            }
            respond(&mut out, 200, "{}");
        }
        _ => respond(&mut out, 404, "{}"),
    }
    Ok(())
}

fn ask(text: &str) -> bool {
    use windows::Win32::UI::WindowsAndMessaging::*;
    let (t, c) = (wide(text), wide("LocalSend"));
    unsafe { MessageBoxW(None, pw(&t), pw(&c), MB_YESNO | MB_ICONQUESTION | MB_TOPMOST | MB_SETFOREGROUND).0 == 6 }
}

fn do_send(fp: &str, dev: &Dev, files: &[String]) -> Result<(), String> {
    let proto = if dev.https { "https" } else { "http" };
    let base = format!("{}://{}:{}/api/localsend/v2", proto, dev.ip, dev.port);
    let ag = agent();
    let mut map = serde_json::Map::new();
    for (i, f) in files.iter().enumerate() {
        let md = std::fs::metadata(f).map_err(|e| e.to_string())?;
        if !md.is_file() {
            continue;
        }
        let name = std::path::Path::new(f).file_name().map(|s| s.to_string_lossy().to_string()).unwrap_or_default();
        map.insert(format!("f{}", i), json!({"id": format!("f{}", i), "fileName": name, "size": md.len(), "fileType": "application/octet-stream"}));
    }
    if map.is_empty() {
        return Err("Nothing to send".into());
    }
    post_note("LocalSend", &format!("Waiting for {} to accept...", dev.alias));
    let body = json!({"info": me(fp), "files": map}).to_string();
    let mut resp = ag.post(&format!("{}/prepare-upload", base)).header("Content-Type", "application/json").send(body).map_err(|e| e.to_string())?;
    let code = resp.status().as_u16();
    if code == 403 {
        return Err(format!("{} declined", dev.alias));
    }
    if code != 200 {
        return Err(format!("{} answered {}", dev.alias, code));
    }
    let text = resp.body_mut().read_to_string().map_err(|e| e.to_string())?;
    let v: Value = serde_json::from_str(&text).map_err(|e| e.to_string())?;
    let sid = v["sessionId"].as_str().unwrap_or("").to_string();
    for (i, f) in files.iter().enumerate() {
        let id = format!("f{}", i);
        let Some(tok) = v["files"][&id].as_str() else { continue };
        let mut file = std::fs::File::open(f).map_err(|e| e.to_string())?;
        let url = format!("{}/upload?sessionId={}&fileId={}&token={}", base, sid, id, tok);
        let r = ag.post(&url).header("Content-Type", "application/octet-stream").send(ureq::SendBody::from_reader(&mut file)).map_err(|e| e.to_string())?;
        if r.status().as_u16() != 200 {
            return Err(format!("Upload failed ({})", r.status().as_u16()));
        }
    }
    Ok(())
}

/// Explorer right-click "Send with LocalSend" for every file.
fn ensure_verb() {
    // Registry API directly (no reg.exe child processes).
    std::thread::spawn(|| {
        let Ok(exe) = std::env::current_exe() else { return };
        let cmd = format!("\"{}\" --send \"%1\"", exe.display());
        for key in ["Software\\Classes\\*\\shell\\MacDockLocalSend", "Software\\Classes\\Directory\\shell\\MacDockLocalSend"] {
            crate::sys::reg_set_default(key, "Send with LocalSend");
            crate::sys::reg_set_default(&format!("{}\\command", key), &cmd);
        }
    });
}

// ---------------- device picker popup ----------------
pub struct Picker {
    hwnd: HWND,
    gfx: Option<Gfx>,
    pub visible: bool,
    files: Vec<String>,
    pos: (i32, i32),
    hits: Vec<(f32, f32, f32, f32, usize)>,
    hover: i32,
    devs: Vec<Dev>,
}

impl Picker {
    pub fn new() -> Picker {
        Picker { hwnd: HWND::default(), gfx: None, visible: false, files: vec![], pos: (0, 0), hits: vec![], hover: -1, devs: vec![] }
    }
    /// 延迟到无 App 借用状态下打开设备选择器，避免在持有 &mut Picker 时二次借用 App 或触发同步 WndProc 重入。
    pub fn open(&mut self, files: Vec<String>) {
        crate::post_ui(move || open_picker(files));
    }
    pub fn close(&mut self) {
        if self.visible {
            self.visible = false;
            unsafe {
                let _ = KillTimer(Some(self.hwnd), T_LSP);
            }
            win::hide(self.hwnd);
        }
    }
    fn prepare_refresh(&mut self, devs: Vec<Dev>, s: f32) -> Option<(i32, i32, i32, i32)> {
        self.devs = devs;
        let m = 30.0 * s;
        let rows = self.devs.len().max(1) as f32;
        let (w, h) = ((380.0 * s + 2.0 * m) as i32, ((70.0 + rows * 52.0 + 16.0) * s + 2.0 * m) as i32);
        if self.gfx.is_none() || self.gfx.as_ref().map(|g| (g.w, g.h)) != Some((w, h)) {
            self.gfx = Gfx::new(w, h);
            let scr = screen_rect();
            self.pos = (scr.left + ((scr.right - scr.left) - w) / 2, scr.top + ((scr.bottom - scr.top) - h) / 2);
            Some((self.pos.0, self.pos.1, w, h))
        } else {
            None
        }
    }
    fn draw_with(&mut self, s: f32, dark: bool) {
        let Some(mut g) = self.gfx.take() else { return };
        g.clear(0);
        let m = 30.0 * s;
        let (w, h) = (g.w as f32 - 2.0 * m, g.h as f32 - 2.0 * m);
        g.shadow(m, m, w, h, 18.0 * s, 26.0 * s, 190);
        g.fill_round(m, m, w, h, 18.0 * s, if dark { argb(244, 30, 30, 34) } else { argb(246, 246, 246, 248) });
        g.stroke_round(m + 0.5, m + 0.5, w - 1.0, h - 1.0, 18.0 * s, 1.0, argb(46, 255, 255, 255));
        let fg = if dark { argb(255, 245, 245, 247) } else { argb(255, 28, 28, 32) };
        let dim = if dark { argb(255, 160, 160, 170) } else { argb(255, 110, 110, 120) };
        let what = if self.files.len() == 1 { std::path::Path::new(&self.files[0]).file_name().map(|s| s.to_string_lossy().to_string()).unwrap_or_default() } else { format!("{} files", self.files.len()) };
        g.text("LocalSend", m + 20.0 * s, m + 12.0 * s, w - 40.0 * s, 24.0 * s, 16.0 * s, true, 0, true, false, fg);
        g.text(&format!("Send {} to a nearby device", what), m + 20.0 * s, m + 36.0 * s, w - 40.0 * s, 20.0 * s, 12.0 * s, false, 0, true, false, dim);
        self.hits.clear();
        if self.devs.is_empty() {
            g.text("Looking for devices on your network...", m, m + 80.0 * s, w, 30.0 * s, 13.0 * s, false, 1, true, false, dim);
        }
        for (i, d) in self.devs.iter().enumerate() {
            let y = m + 70.0 * s + i as f32 * 52.0 * s;
            if self.hover == i as i32 {
                g.fill_round(m + 10.0 * s, y, w - 20.0 * s, 48.0 * s, 10.0 * s, argb(255, 10, 132, 255));
            }
            g.fill_circle(m + 38.0 * s, y + 24.0 * s, 16.0 * s, argb(255, 90, 90, 100));
            g.text(&d.alias.chars().next().map(|c| c.to_uppercase().to_string()).unwrap_or_default(), m + 22.0 * s, y + 8.0 * s, 32.0 * s, 32.0 * s, 14.0 * s, true, 1, true, false, argb(255, 255, 255, 255));
            let on = if self.hover == i as i32 { argb(255, 255, 255, 255) } else { fg };
            g.text(&d.alias, m + 64.0 * s, y + 5.0 * s, w - 90.0 * s, 22.0 * s, 14.0 * s, true, 0, true, false, on);
            g.text(&d.ip, m + 64.0 * s, y + 25.0 * s, w - 90.0 * s, 18.0 * s, 11.0 * s, false, 0, true, false, if self.hover == i as i32 { argb(255, 220, 235, 255) } else { dim });
            self.hits.push((m + 10.0 * s, y, w - 20.0 * s, 48.0 * s, i));
        }
        g.present_layered(self.hwnd, self.pos.0, self.pos.1, 255);
        self.gfx = Some(g);
    }
}

pub fn open_picker(files: Vec<String>) {
    let need_create = crate::with_app(|a| {
        if !a.test {
            a.ls.start(a.msg.0 as isize);
        }
        a.ls.announce_now();
        a.lspick.files = files;
        a.lspick.hwnd.is_invalid()
    });
    if need_create {
        let created = win::create(ID_LSPICK, true, true, false, false, 0, 0, 10, 10);
        crate::with_app(|a| a.lspick.hwnd = created);
    }
    let (hwnd, move_to) = crate::with_app(|a| {
        a.lspick.visible = true;
        let devs = a.ls.list();
        let scale = a.scale;
        let mv = a.lspick.prepare_refresh(devs, scale);
        (a.lspick.hwnd, mv)
    });
    if let Some((x, y, w, h)) = move_to {
        win::set_pos(hwnd, x, y, w, h, Some(HWND_TOPMOST), SWP_NOACTIVATE);
    }
    crate::with_app(|a| {
        let (scale, dark) = (a.scale, a.cfg.s.dark);
        a.lspick.draw_with(scale, dark);
    });
    unsafe {
        SetTimer(Some(hwnd), T_LSP, 1000, None);
        let _ = ShowWindow(hwnd, SW_SHOW);
    }
    crate::sys::activate(hv(hwnd));
}

fn close_picker_now() {
    let hwnd = crate::with_app(|a| {
        if a.lspick.visible {
            a.lspick.visible = false;
            Some(a.lspick.hwnd)
        } else {
            None
        }
    });
    if let Some(hwnd) = hwnd {
        unsafe {
            let _ = KillTimer(Some(hwnd), T_LSP);
        }
        win::hide(hwnd);
    }
}

pub unsafe fn proc(h: HWND, m: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    match m {
        WM_TIMER if wp.0 == T_LSP => {
            let (hwnd, move_to) = crate::with_app(|a| {
                let devs = a.ls.list();
                let scale = a.scale;
                let mv = a.lspick.prepare_refresh(devs, scale);
                (a.lspick.hwnd, mv)
            });
            if let Some((x, y, w, h)) = move_to {
                win::set_pos(hwnd, x, y, w, h, Some(HWND_TOPMOST), SWP_NOACTIVATE);
            }
            crate::with_app(|a| {
                let (scale, dark) = (a.scale, a.cfg.s.dark);
                a.lspick.draw_with(scale, dark);
            });
            LRESULT(0)
        }
        WM_MOUSEMOVE => {
            let (x, y) = win::lparam_xy(lp);
            crate::with_app(|a| {
                let i = a
                    .lspick
                    .hits
                    .iter()
                    .find(|h| x as f32 >= h.0 && x as f32 <= h.0 + h.2 && y as f32 >= h.1 && y as f32 <= h.1 + h.3)
                    .map(|h| h.4 as i32)
                    .unwrap_or(-1);
                if i != a.lspick.hover {
                    a.lspick.hover = i;
                    let (scale, dark) = (a.scale, a.cfg.s.dark);
                    a.lspick.draw_with(scale, dark);
                }
            });
            LRESULT(0)
        }
        WM_LBUTTONUP => {
            let selected = crate::with_app(|a| {
                if a.lspick.hover >= 0 {
                    if let Some(d) = a.lspick.devs.get(a.lspick.hover as usize).cloned() {
                        let files = a.lspick.files.clone();
                        return Some((d, files));
                    }
                }
                None
            });
            if let Some((d, files)) = selected {
                close_picker_now();
                crate::with_app(|a| a.ls.send(d, files));
            }
            LRESULT(0)
        }
        WM_KEYDOWN => {
            if wp.0 as u16 == 0x1B {
                close_picker_now();
            }
            LRESULT(0)
        }
        WM_ACTIVATE if (wp.0 & 0xFFFF) == 0 => {
            let should_close = crate::try_with_app(|a| a.lspick.visible).unwrap_or(false);
            if should_close && GetForegroundWindow() != h {
                close_picker_now();
            }
            DefWindowProcW(h, m, wp, lp)
        }
        WM_ERASEBKGND => LRESULT(1),
        _ => DefWindowProcW(h, m, wp, lp),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    #[test]
    fn parse_headers_detects_chunked_and_content_length() {
        let mut r = Cursor::new(b"Host: localhost\r\nTransfer-Encoding: Chunked\r\n\r\n");
        assert_eq!(parse_headers(&mut r), Ok(BodyFraming::Chunked));

        let mut r = Cursor::new(b"Content-Length: 42\r\n\r\n");
        assert_eq!(parse_headers(&mut r), Ok(BodyFraming::ContentLength(42)));

        let mut r = Cursor::new(b"Content-Length: abc\r\n\r\n");
        assert_eq!(parse_headers(&mut r), Err(400));

        let mut r = Cursor::new(b"Host: localhost\r\n");
        assert_eq!(parse_headers(&mut r), Err(400));
    }

    #[test]
    fn chunked_decoder_handles_valid_streams_extensions_and_trailers() {
        let raw = b"5;ext=1\r\nHello\r\n6\r\n World\r\n0\r\nX-Check: ok\r\n\r\n";
        let mut r = Cursor::new(raw);
        let mut out = Vec::new();
        let n = read_chunked_body(&mut r, &mut out, Some(1024)).expect("valid chunked body");
        assert_eq!(n, 11);
        assert_eq!(out, b"Hello World");
    }

    #[test]
    fn chunked_decoder_rejects_truncation_missing_terminator_and_malformed() {
        // 缺少 0\r\n\r\n 终止块（客户端断连）
        let mut out = Vec::new();
        assert_eq!(read_chunked_body(&mut Cursor::new(b"5\r\nHello\r\n"), &mut out, None), Err(BodyError::Incomplete));

        // 0 块后缺少最终 \r\n
        out.clear();
        assert_eq!(read_chunked_body(&mut Cursor::new(b"5\r\nHello\r\n0\r\n"), &mut out, None), Err(BodyError::Incomplete));

        // 数据块中途截断
        out.clear();
        assert_eq!(read_chunked_body(&mut Cursor::new(b"5\r\nHel"), &mut out, None), Err(BodyError::Incomplete));

        // 块尾缺少 CRLF
        out.clear();
        assert_eq!(read_chunked_body(&mut Cursor::new(b"5\r\nHelloXX0\r\n\r\n"), &mut out, None), Err(BodyError::BadRequest));

        // 非法十六进制块大小
        out.clear();
        assert_eq!(read_chunked_body(&mut Cursor::new(b"ZZ\r\n0\r\n\r\n"), &mut out, None), Err(BodyError::BadRequest));
    }

    #[test]
    fn content_length_reader_detects_truncation_and_size_limit() {
        let mut out = Vec::new();
        assert_eq!(read_exact_body(&mut Cursor::new(b"abcdef"), &mut out, 6, Some(10)), Ok(6));
        assert_eq!(out, b"abcdef");

        out.clear();
        assert_eq!(read_exact_body(&mut Cursor::new(b"abc"), &mut out, 6, Some(10)), Err(BodyError::Incomplete));

        out.clear();
        assert_eq!(read_exact_body(&mut Cursor::new(b"abcdef"), &mut out, 6, Some(5)), Err(BodyError::PayloadTooLarge));
    }
}
