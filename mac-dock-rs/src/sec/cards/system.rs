//! Storage (C# StorageCard.cs), Screen Time (ScreenTime.cs), batteries, system and network cards.
use super::*;
use crate::util::{from_wide, pw, wide};
use std::collections::{BTreeMap, HashMap};
use std::sync::atomic::{AtomicBool, Ordering::SeqCst};
use std::sync::Mutex;
use std::time::{Duration, Instant};
use windows::core::PCWSTR;
use windows::Win32::Storage::FileSystem::*;

pub fn make(id: &str) -> Option<Box<dyn Card>> {
    Some(match id {
        "storage" => Box::new(Storage { hits: Hits::default(), list: false }),
        "screentime" => Box::new(ScreenCard { hits: Hits::default(), week: false }),
        "battery" => Box::new(Battery),
        "system" => Box::new(System),
        "network" => Box::new(Network),
        _ => return None,
    })
}

const ALL: &[TileSize] = &[TileSize::Small, TileSize::Medium, TileSize::Large];

// ---------- volumes ----------

#[derive(Clone)]
struct Volume {
    root: String,
    title: String,
    free: u64,
    total: u64,
    system: bool,
}
impl Volume {
    fn fraction(&self) -> f32 {
        if self.total == 0 {
            0.0
        } else {
            (self.total.saturating_sub(self.free) as f32 / self.total as f32).clamp(0.0, 1.0)
        }
    }
}
static VOLUMES: Mutex<(Vec<Volume>, Option<Instant>, bool)> = Mutex::new((Vec::new(), None, false));

/// Every ready drive, system drive first; read on a worker at most every 30 s.
fn volumes() -> Vec<Volume> {
    let mut v = VOLUMES.lock().unwrap();
    if !v.2 && v.1.map_or(true, |t| t.elapsed() > Duration::from_secs(30)) {
        v.2 = true;
        std::thread::spawn(|| {
            let rows = read_volumes();
            *VOLUMES.lock().unwrap() = (rows, Some(Instant::now()), false);
        });
    }
    v.0.clone()
}

fn read_volumes() -> Vec<Volume> {
    let system = std::env::var("SystemDrive").unwrap_or_else(|_| "C:".into()) + "\\";
    let mut rows: Vec<Volume> = vec![];
    let mask = unsafe { GetLogicalDrives() };
    for i in 0..26u8 {
        if mask & (1 << i) == 0 {
            continue;
        }
        let root = format!("{}:\\", (b'A' + i) as char);
        let w = wide(&root);
        unsafe {
            // 2 removable, 3 fixed, 4 network
            let kind = GetDriveTypeW(pw(&w));
            if !(2..=4).contains(&kind) {
                continue;
            }
            let (mut free, mut total) = (0u64, 0u64);
            if GetDiskFreeSpaceExW(pw(&w), Some(&mut free), Some(&mut total), None).is_err() || total == 0 {
                continue;
            }
            let mut label = [0u16; 64];
            let _ = GetVolumeInformationW(pw(&w), Some(&mut label), None, None, None, None);
            let label = from_wide(&label);
            let name = if !label.is_empty() { label } else if kind == 4 { "Network Drive".into() } else if kind == 2 { "USB Drive".into() } else { "Local Disk".into() };
            let sys = root.eq_ignore_ascii_case(&system);
            let row = Volume { title: format!("{} ({})", name, root.trim_end_matches('\\')), root, free, total, system: sys };
            if sys {
                rows.insert(0, row);
            } else {
                rows.push(row);
            }
        }
    }
    rows
}

/// C# StorageInfo.Size.
pub fn size_text(bytes: u64) -> String {
    let units = ["bytes", "KB", "MB", "GB", "TB"];
    let (mut v, mut i) = (bytes as f64, 0);
    while v >= 1000.0 && i < units.len() - 1 {
        v /= 1024.0;
        i += 1;
    }
    let t = if v >= 100.0 || i == 0 { format!("{v:.0}") } else { format!("{v:.1}").trim_end_matches(".0").to_string() };
    format!("{} {}", t, units[i])
}

// ---------- storage categories (same cache file format as C#; kept next to our own settings) ----------

const CATS: [&str; 4] = ["Apps", "Documents", "Media", "System"];
const CAT_COLORS: [u32; 4] = [RED, ORANGE, INDIGO, 0xFF8E8E93];
static SIZES: Mutex<Option<[u64; 4]>> = Mutex::new(None);
static SCANNING: AtomicBool = AtomicBool::new(false);
static NEXT_SCAN: Mutex<Option<Instant>> = Mutex::new(None);

fn unix() -> u64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0)
}
fn power_limited() -> bool {
    power().map_or(false, |p| p.saver || (p.percent.is_some() && !p.ac && !p.charging))
}

/// One low-priority thread, bounded in time and file count, at most every 6 hours, never on battery.
fn categories_want() {
    if !on("island-storage-categories") {
        return;
    }
    {
        let mut n = NEXT_SCAN.lock().unwrap();
        if n.map_or(false, |t| Instant::now() < t) || SCANNING.load(SeqCst) {
            return;
        }
        *n = Some(Instant::now() + Duration::from_secs(120));
    }
    let cache = crate::util::data_dir().join("storage-categories-rs.txt");
    SCANNING.store(true, SeqCst);
    std::thread::spawn(move || {
        let text = std::fs::read_to_string(&cache).unwrap_or_default();
        let p: Vec<u64> = text.split('|').filter_map(|v| v.trim().parse().ok()).collect();
        let fresh = p.len() == 5 && unix().saturating_sub(p[0]) < 6 * 3600;
        if p.len() == 5 {
            *SIZES.lock().unwrap() = Some([p[1], p[2], p[3], p[4]]);
        }
        if !fresh && !power_limited() {
            unsafe {
                use windows::Win32::System::Threading::*;
                let _ = SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_BEGIN);
            }
            let env = |k: &str| std::env::var(k).unwrap_or_default();
            let user = env("USERPROFILE");
            let win = env("SystemRoot");
            let under = |names: &[&str]| names.iter().map(|n| format!("{user}\\{n}")).collect::<Vec<_>>();
            let groups: [Vec<String>; 4] = [
                vec![env("ProgramFiles"), env("ProgramFiles(x86)"), format!("{}\\Programs", env("LOCALAPPDATA"))],
                under(&["Documents", "Desktop", "Downloads"]),
                under(&["Pictures", "Videos", "Music"]),
                vec![win.clone()],
            ];
            let mut skip: Vec<String> = groups.iter().flatten().map(|s| s.to_lowercase()).collect();
            skip.push(format!("{win}\\WinSxS").to_lowercase());
            let mut sizes = [0u64; 4];
            for (i, g) in groups.iter().enumerate() {
                let deadline = Instant::now() + Duration::from_secs(60);
                let mut left = 200_000u32;
                for f in g.iter().filter(|f| !f.is_empty()) {
                    sizes[i] += measure(f, &skip, deadline, &mut left);
                }
            }
            if let Ok(rd) = std::fs::read_dir(format!("{}\\", env("SystemDrive"))) {
                for e in rd.flatten().filter(|e| e.path().extension().map_or(false, |x| x.eq_ignore_ascii_case("sys"))) {
                    sizes[3] += e.metadata().map(|m| m.len()).unwrap_or(0);
                }
            }
            if !power_limited() {
                *SIZES.lock().unwrap() = Some(sizes);
                let _ = std::fs::write(&cache, format!("{}|{}|{}|{}|{}", unix(), sizes[0], sizes[1], sizes[2], sizes[3]));
            }
        }
        *NEXT_SCAN.lock().unwrap() = Some(Instant::now() + Duration::from_secs(1800));
        SCANNING.store(false, SeqCst);
    });
}

/// Bytes stored locally under a folder. Links and online-only cloud files are left out.
fn measure(folder: &str, skip: &[String], deadline: Instant, left: &mut u32) -> u64 {
    use std::os::windows::fs::MetadataExt;
    let mut total = 0;
    let mut stack = vec![(std::path::PathBuf::from(folder), 0u32)];
    let mut seen = 0u32;
    while let Some((dir, depth)) = stack.pop() {
        if *left == 0 || Instant::now() >= deadline {
            break;
        }
        let Ok(rd) = std::fs::read_dir(&dir) else { continue };
        for e in rd.flatten() {
            if *left <= 1 {
                *left = 0;
                break;
            }
            *left -= 1;
            seen += 1;
            if seen % 500 == 0 {
                std::thread::sleep(Duration::from_millis(10));
                if Instant::now() >= deadline || power_limited() {
                    return total;
                }
            }
            let Ok(m) = e.metadata() else { continue };
            let a = m.file_attributes();
            if m.is_dir() {
                if a & 0x400 == 0 && depth < 24 && !skip.contains(&e.path().to_string_lossy().to_lowercase()) {
                    stack.push((e.path(), depth + 1));
                }
            } else if !m.file_type().is_symlink() && a & 0x401000 == 0 {
                total += m.len();
            }
        }
    }
    total
}

struct Storage {
    hits: Hits,
    list: bool,
}
impl Card for Storage {
    fn id(&self) -> &'static str {
        "storage"
    }
    fn title(&self) -> String {
        "Storage".into()
    }
    fn sizes(&self) -> &'static [TileSize] {
        ALL
    }
    fn draw(&mut self, g: &mut Gfx, r: Rf, size: TileSize, ctx: &CardCtx) {
        let rows = volumes();
        categories_want();
        self.hits.clear();
        let mut u = Ui { g, r, s: ctx.s };
        let s = ctx.s;
        u.header("Storage", 0xFF8E8E93);
        let (x, w) = (u.left(), u.inner());
        let Some(sys) = rows.iter().find(|v| v.system).or(rows.first()).cloned() else {
            u.text("Reading drives…", x, r.1 + 36.0 * s, w, 20.0 * s, 12.0, false, 0, SECONDARY);
            return;
        };
        if size == TileSize::Large && rows.len() > 1 {
            u.button(&mut self.hits, 1, u.right() - 70.0 * s, r.1 + 6.0 * s, 70.0 * s, 20.0 * s, if self.list { "Overview" } else { "Drives" }, false);
        }
        if size == TileSize::Large && self.list {
            let mut y = r.1 + 34.0 * s;
            for (i, v) in rows.iter().enumerate() {
                if y + 36.0 * s > r.1 + r.3 {
                    break;
                }
                u.text(&v.title, x, y, w * 0.6, 18.0 * s, 12.0, false, 0, WHITE);
                u.text(&format!("{} free", size_text(v.free)), x + w * 0.5, y, w * 0.5, 18.0 * s, 11.0, false, 2, SECONDARY);
                u.bar(x, y + 22.0 * s, w, 6.0 * s, v.fraction(), if v.fraction() > 0.9 { RED } else { BLUE });
                self.hits.add(100 + i as u32, (x, y, w, 34.0 * s));
                y += 38.0 * s;
            }
            return;
        }
        let used = sys.total.saturating_sub(sys.free);
        let mut y = r.1 + 27.0 * s;
        if size == TileSize::Small {
            u.text(&size_text(sys.free), x, y, w, 30.0 * s, 22.0, true, 0, WHITE);
            u.text(&format!("free of {}", size_text(sys.total)), x, y + 30.0 * s, w, 18.0 * s, 11.0, false, 0, SECONDARY);
            u.bar(x, y + 53.0 * s, w, 7.0 * s, sys.fraction(), if sys.fraction() > 0.9 { RED } else { BLUE });
        } else {
            u.text(&sys.title, x, y, w * 0.55, 20.0 * s, 13.0, true, 0, WHITE);
            u.text(&format!("{} of {} used", size_text(used), size_text(sys.total)), x + w * 0.4, y, w * 0.6, 20.0 * s, 11.0, false, 2, SECONDARY);
            y += 26.0 * s;
            let cats = *SIZES.lock().unwrap();
            let cats = cats.filter(|_| on("island-storage-categories"));
            u.g.fill_round(x, y, w, 12.0 * s, 4.0 * s, TRACK);
            if let Some(c) = cats {
                let mut px = x;
                let total_f64 = sys.total.max(1) as f64;
                for i in 0..4 {
                    let part = if sys.total == 0 {
                        0.0
                    } else {
                        (w * (c[i].min(used) as f64 / total_f64) as f32).min(x + w * sys.fraction() - px)
                    };
                    if part >= 1.0 {
                        u.g.fill_rect(px, y, part, 12.0 * s, CAT_COLORS[i]);
                        px += part;
                    }
                }
                if x + w * sys.fraction() - px >= 1.0 {
                    u.g.fill_rect(px, y, x + w * sys.fraction() - px, 12.0 * s, 0xFF55555A);
                }
            } else {
                u.g.fill_round(x, y, w * sys.fraction(), 12.0 * s, 4.0 * s, if sys.fraction() > 0.9 { RED } else { BLUE });
            }
            y += 18.0 * s;
            if let Some(c) = cats {
                for i in 0..4 {
                    let (lx, ly) = if size == TileSize::Large { (x, y + i as f32 * 19.0 * s) } else { (x + i as f32 * w / 4.0, y) };
                    u.g.fill_circle(lx + 4.0 * s, ly + 9.0 * s, 3.5 * s, CAT_COLORS[i]);
                    u.text(CATS[i], lx + 11.0 * s, ly, w / 4.0 - 11.0 * s, 18.0 * s, 10.5, false, 0, SECONDARY);
                    if size == TileSize::Large {
                        u.text(&size_text(c[i]), x, ly, w, 18.0 * s, 11.0, false, 2, WHITE);
                    }
                }
            } else {
                let note = if SCANNING.load(SeqCst) { format!("{} free · measuring…", size_text(sys.free)) } else { format!("{} free", size_text(sys.free)) };
                u.text(&note, x, y, w, 18.0 * s, 11.0, false, 0, SECONDARY);
            }
        }
    }
    fn click(&mut self, x: f32, y: f32, _r: Rf, _size: TileSize) -> bool {
        match self.hits.at(x, y) {
            Some((1, _)) => self.list = !self.list,
            Some((i, _)) if i >= 100 => {
                if let Some(v) = volumes().get(i as usize - 100) {
                    crate::sys::shell_open(&v.root);
                }
            }
            _ => crate::sys::shell_open("ms-settings:storagesense"),
        }
        true
    }
    fn tick(&mut self) -> bool {
        SCANNING.load(SeqCst)
    }
}

// ---------- power, system, network ----------

#[derive(Clone, Copy)]
struct Power {
    percent: Option<u8>,
    ac: bool,
    charging: bool,
    saver: bool,
}
fn power() -> Option<Power> {
    unsafe {
        use windows::Win32::System::Power::*;
        let mut p = SYSTEM_POWER_STATUS::default();
        GetSystemPowerStatus(&mut p).ok()?;
        let has = p.BatteryFlag != 128 && p.BatteryLifePercent <= 100;
        Some(Power { percent: has.then_some(p.BatteryLifePercent), ac: p.ACLineStatus == 1, charging: p.BatteryFlag != 255 && p.BatteryFlag & 8 != 0, saver: p.SystemStatusFlag == 1 })
    }
}

struct Battery;
impl Card for Battery {
    fn id(&self) -> &'static str {
        "battery"
    }
    fn title(&self) -> String {
        "Batteries".into()
    }
    fn draw(&mut self, g: &mut Gfx, r: Rf, _size: TileSize, ctx: &CardCtx) {
        let mut u = Ui { g, r, s: ctx.s };
        let s = ctx.s;
        u.header("Batteries", GREEN);
        let Some((p, pct)) = power().and_then(|p| p.percent.map(|v| (p, v))) else {
            let (x, w) = (u.left(), u.inner());
            u.text("No battery devices", x, r.1 + 40.0 * s, w, 20.0 * s, 12.0, false, 0, SECONDARY);
            return;
        };
        let (cx, cy) = (r.0 + r.2 / 2.0, r.1 + 50.0 * s);
        let col = if p.saver { YELLOW } else if pct <= 20 && !p.ac { RED } else { GREEN };
        u.ring(cx, cy, 20.0 * s, 4.5 * s, pct as f32 / 100.0, col);
        // laptop mark inside the ring
        u.g.stroke_round(cx - 8.0 * s, cy - 6.0 * s, 16.0 * s, 10.0 * s, 1.5 * s, 1.5 * s, WHITE);
        u.g.line(cx - 11.0 * s, cy + 6.5 * s, cx + 11.0 * s, cy + 6.5 * s, 1.5 * s, WHITE);
        let note = if p.charging { " · charging" } else if p.ac { " · plugged in" } else { "" };
        u.text(&format!("{pct}%{note}"), r.0, r.1 + 74.0 * s, r.2, 18.0 * s, 12.0, false, 1, WHITE);
    }
}

/// CPU load between two calls, from GetSystemTimes.
fn cpu_percent() -> f32 {
    static LAST: Mutex<(u64, u64, f32, Option<Instant>)> = Mutex::new((0, 0, 0.0, None));
    let mut l = LAST.lock().unwrap();
    if l.3.map_or(false, |t| t.elapsed() < Duration::from_millis(900)) {
        return l.2;
    }
    unsafe {
        let (mut i, mut k, mut u) = Default::default();
        if windows::Win32::System::Threading::GetSystemTimes(Some(&mut i), Some(&mut k), Some(&mut u)).is_ok() {
            let t = |f: windows::Win32::Foundation::FILETIME| (f.dwHighDateTime as u64) << 32 | f.dwLowDateTime as u64;
            let (idle, total) = (t(i), t(k).saturating_add(t(u)));
            let (di, dt) = (idle.saturating_sub(l.0), total.saturating_sub(l.1));
            if l.1 != 0 && dt > 0 {
                l.2 = (100.0 * (1.0 - di as f32 / dt as f32)).clamp(0.0, 100.0);
            }
            l.0 = idle;
            l.1 = total;
            l.3 = Some(Instant::now());
        }
    }
    l.2
}

struct System;
impl Card for System {
    fn id(&self) -> &'static str {
        "system"
    }
    fn title(&self) -> String {
        "System".into()
    }
    fn draw(&mut self, g: &mut Gfx, r: Rf, _size: TileSize, ctx: &CardCtx) {
        let mut u = Ui { g, r, s: ctx.s };
        let s = ctx.s;
        u.header("System", TEAL);
        let mut mem = windows::Win32::System::SystemInformation::MEMORYSTATUSEX { dwLength: std::mem::size_of::<windows::Win32::System::SystemInformation::MEMORYSTATUSEX>() as u32, ..Default::default() };
        unsafe {
            let _ = windows::Win32::System::SystemInformation::GlobalMemoryStatusEx(&mut mem);
        }
        let disk = volumes().iter().find(|v| v.system).map(|v| v.fraction()).unwrap_or(0.0);
        let rows = [("CPU", cpu_percent() / 100.0, BLUE), ("Memory", mem.dwMemoryLoad as f32 / 100.0, GREEN), ("Disk", disk, ORANGE)];
        let (x, w) = (u.left(), u.inner());
        for (i, (name, v, c)) in rows.iter().enumerate() {
            let y = r.1 + 29.0 * s + i as f32 * 19.0 * s;
            u.text(name, x, y, 54.0 * s, 18.0 * s, 11.0, false, 0, WHITE);
            u.bar(x + 58.0 * s, y + 6.0 * s, w - 58.0 * s - 44.0 * s, 6.0 * s, *v, *c);
            u.text(&format!("{:.0}%", v * 100.0), u.right() - 40.0 * s, y, 40.0 * s, 18.0 * s, 11.0, false, 2, SECONDARY);
        }
    }
    fn tick(&mut self) -> bool {
        true
    }
}

/// Bytes received and sent on the physical adapters that are up.
fn net_totals() -> (u64, u64) {
    unsafe {
        use windows::Win32::NetworkManagement::IpHelper::*;
        let mut t: *mut MIB_IF_TABLE2 = std::ptr::null_mut();
        if GetIfTable2(&mut t).0 != 0 || t.is_null() {
            return (0, 0);
        }
        let rows = std::slice::from_raw_parts((*t).Table.as_ptr(), (*t).NumEntries as usize);
        let mut sum = (0u64, 0u64);
        for r in rows {
            // hardware interface bit: skips filter drivers and virtual adapters that repeat the same bytes
            if r.InterfaceAndOperStatusFlags._bitfield & 1 != 0 && r.OperStatus.0 == 1 {
                sum.0 = sum.0.saturating_add(r.InOctets);
                sum.1 = sum.1.saturating_add(r.OutOctets);
            }
        }
        FreeMibTable(t as *const _);
        sum
    }
}

struct Network;
static RATE: Mutex<(u64, u64, f64, f64, Option<Instant>)> = Mutex::new((0, 0, 0.0, 0.0, None));
impl Card for Network {
    fn id(&self) -> &'static str {
        "network"
    }
    fn title(&self) -> String {
        "Network".into()
    }
    fn draw(&mut self, g: &mut Gfx, r: Rf, _size: TileSize, ctx: &CardCtx) {
        let (down, up) = {
            let mut l = RATE.lock().unwrap();
            let dt = l.4.map(|t| t.elapsed().as_secs_f64());
            if dt.map_or(true, |d| d >= 0.9) {
                let (i, o) = net_totals();
                if let Some(d) = dt {
                    if d > 0.0 {
                        l.2 = i.saturating_sub(l.0) as f64 / d;
                        l.3 = o.saturating_sub(l.1) as f64 / d;
                    }
                }
                (l.0, l.1, l.4) = (i, o, Some(Instant::now()));
            }
            (l.2, l.3)
        };
        let mut u = Ui { g, r, s: ctx.s };
        let s = ctx.s;
        u.header("Network", BLUE);
        let (x, half) = (u.left(), u.inner() / 2.0);
        for (i, (name, v, c)) in [("Download", down, BLUE), ("Upload", up, GREEN)].iter().enumerate() {
            let px = x + i as f32 * half;
            u.text(&format!("{}/s", size_text(*v as u64)), px, r.1 + 32.0 * s, half, 28.0 * s, 18.0, true, 0, WHITE);
            u.g.fill_circle(px + 4.0 * s, r.1 + 70.0 * s, 3.5 * s, *c);
            u.text(name, px + 12.0 * s, r.1 + 61.0 * s, half - 12.0 * s, 18.0 * s, 11.0, false, 0, SECONDARY);
        }
    }
    fn tick(&mut self) -> bool {
        true
    }
}

// ---------- Screen Time ----------
// One sample every 5 s of the foreground window; nothing is counted when idle or locked. No hooks, no network.
// File (%APPDATA%\MacDock\screentime.txt): "p|app|path", "h|day|24 hourly seconds", "a|day|app|seconds".

const STEP: u64 = 5;

#[derive(Default)]
struct Day {
    hours: [u32; 24],
    apps: HashMap<String, u32>,
}
#[derive(Default)]
struct Use {
    days: BTreeMap<String, Day>,
    paths: HashMap<String, String>,
    names: HashMap<String, String>,
}
static USE: Mutex<Option<Use>> = Mutex::new(None);
static SAMPLING: AtomicBool = AtomicBool::new(false);

fn day_key(back: i64) -> String {
    let n = now();
    let (y, m, d) = date(days(n.wYear as i32, n.wMonth as u32, n.wDay as u32) - back);
    format!("{y:04}{m:02}{d:02}")
}

fn parse(text: &str) -> Use {
    let mut u = Use::default();
    for line in text.lines() {
        let x: Vec<&str> = line.trim_start_matches('\u{feff}').split('|').collect();
        match (x.first().copied(), x.len()) {
            (Some("p"), 3) => {
                u.paths.insert(x[1].to_lowercase(), x[2].into());
            }
            (Some("h"), 3) => {
                let d = u.days.entry(x[1].into()).or_default();
                for (i, v) in x[2].split(',').take(24).enumerate() {
                    d.hours[i] = v.parse().unwrap_or(0);
                }
            }
            (Some("a"), 4) => {
                if let Ok(n) = x[3].parse() {
                    u.days.entry(x[1].into()).or_default().apps.insert(x[2].to_lowercase(), n);
                }
            }
            _ => {}
        }
    }
    u
}

fn save(u: &mut Use) {
    let oldest = day_key(13);
    u.days.retain(|k, _| *k >= oldest);
    let mut out = String::new();
    for (k, p) in &u.paths {
        if u.days.values().any(|d| d.apps.contains_key(k)) {
            out += &format!("p|{k}|{p}\r\n");
        }
    }
    for (day, d) in &u.days {
        out += &format!("h|{day}|{}\r\n", d.hours.map(|v| v.to_string()).join(","));
        for (a, s) in &d.apps {
            out += &format!("a|{day}|{a}|{s}\r\n");
        }
    }
    share_write("screentime.txt", &out);
}

/// The app's own name from its file description.
fn describe(key: &str, path: &str) -> String {
    match key {
        "applicationframehost" => return "Windows apps".into(),
        "explorer" => return "File Explorer".into(),
        _ => {}
    }
    if let Some(n) = file_description(path) {
        let n = n.trim().to_string();
        if !n.is_empty() && n.chars().count() <= 40 {
            return n;
        }
    }
    let stem = std::path::Path::new(path).file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_else(|| key.into());
    let mut c = stem.chars();
    c.next().map(|f| f.to_uppercase().collect::<String>() + c.as_str()).unwrap_or_default()
}

fn file_description(path: &str) -> Option<String> {
    unsafe {
        let p = wide(path);
        let n = GetFileVersionInfoSizeW(pw(&p), None);
        if n == 0 {
            return None;
        }
        let mut buf = vec![0u8; n as usize];
        GetFileVersionInfoW(pw(&p), None, n, buf.as_mut_ptr() as _).ok()?;
        let base = buf.as_ptr() as usize;
        let buf_len = buf.len();
        let query = |q: &str| -> Option<(*const u8, usize, usize)> {
            let q = wide(q);
            let mut v: *mut core::ffi::c_void = std::ptr::null_mut();
            let mut len = 0u32;
            if !VerQueryValueW(buf.as_ptr() as _, PCWSTR(q.as_ptr()), &mut v, &mut len).as_bool() || v.is_null() || len == 0 {
                return None;
            }
            let addr = v as usize;
            if addr < base || addr > base.saturating_add(buf_len) {
                return None;
            }
            let avail = buf_len - (addr - base);
            Some((v as *const u8, len as usize, avail))
        };
        let (t, t_bytes, t_avail) = query("\\VarFileInfo\\Translation")?;
        if t_bytes < 4 || t_avail < 4 {
            return None;
        }
        let lang = std::ptr::read_unaligned(t as *const u16);
        let page = std::ptr::read_unaligned(t.add(2) as *const u16);
        let (v, chars, v_avail) = query(&format!("\\StringFileInfo\\{lang:04x}{page:04x}\\FileDescription"))?;
        let count = chars.min(v_avail / 2);
        let mut w16 = Vec::with_capacity(count);
        for i in 0..count {
            w16.push(std::ptr::read_unaligned(v.add(i * 2) as *const u16));
        }
        Some(from_wide(&w16))
    }
}

/// The foreground app as (key, path); None when idle or on the lock screen.
fn foreground_app() -> Option<(String, String)> {
    unsafe {
        use windows::Win32::UI::Input::KeyboardAndMouse::{GetLastInputInfo, LASTINPUTINFO};
        let mut i = LASTINPUTINFO { cbSize: 8, dwTime: 0 };
        if GetLastInputInfo(&mut i).as_bool() && (windows::Win32::System::SystemInformation::GetTickCount64() as u32).wrapping_sub(i.dwTime) > 120_000 {
            return None;
        }
        let h = GetForegroundWindow();
        let mut pid = 0u32;
        if h.is_invalid() || GetWindowThreadProcessId(h, Some(&mut pid)) == 0 {
            return None;
        }
        let mut path = crate::sys::exe_of_pid(pid);
        // Store apps sit inside a host window: count the app in it, not the host.
        if path.to_lowercase().ends_with("\\applicationframehost.exe") {
            let mut inner: (u32, u32) = (pid, 0);
            let _ = EnumChildWindows(Some(h), Some(child), LPARAM(&mut inner as *mut _ as isize));
            if inner.1 != 0 {
                path = crate::sys::exe_of_pid(inner.1);
            }
        }
        let key = std::path::Path::new(&path).file_stem()?.to_string_lossy().to_lowercase().replace('|', " ");
        (!matches!(key.as_str(), "lockapp" | "logonui" | "macdock" | "macdock-rs" | "cards")).then_some((key, path))
    }
}
unsafe extern "system" fn child(h: HWND, lp: LPARAM) -> windows::core::BOOL {
    let v = &mut *(lp.0 as *mut (u32, u32));
    let mut p = 0u32;
    GetWindowThreadProcessId(h, Some(&mut p));
    if p != 0 && p != v.0 {
        v.1 = p;
        return false.into();
    }
    true.into()
}

pub fn screentime_start() {
    if SAMPLING.swap(true, SeqCst) {
        return;
    }
    std::thread::spawn(|| {
        let mut u = parse(&share_read("screentime.txt"));
        for (k, p) in u.paths.clone() {
            u.names.insert(k.clone(), describe(&k, &p));
        }
        *USE.lock().unwrap() = Some(u);
        let (mut last, mut saved, mut dirty) = (Instant::now(), Instant::now(), false);
        // app switched off: the thread stays asleep and counts nothing
        loop {
            std::thread::sleep(Duration::from_secs(STEP));
            let gap = last.elapsed().as_secs_f64();
            last = Instant::now();
            // a long gap means the PC slept: never credit more than one step
            let add = gap.round().min((STEP + 1) as f64) as u32;
            let enabled = crate::config::Config::load().ob("screentime-on", true);
            if let Some((key, path)) = enabled.then(foreground_app).flatten() {
                let known = USE.lock().unwrap().as_ref().and_then(|u| u.names.get(&key).cloned());
                let name = known.unwrap_or_else(|| describe(&key, &path));
                let n = now();
                let day = day_key(0);
                if let Some(u) = USE.lock().unwrap().as_mut() {
                    u.names.insert(key.clone(), name);
                    u.paths.insert(key.clone(), path);
                    let d = u.days.entry(day).or_default();
                    d.hours[(n.wHour as usize).min(23)] += add;
                    *d.apps.entry(key).or_default() += add;
                    dirty = true;
                }
            }
            if dirty && saved.elapsed() >= Duration::from_secs(60) {
                if let Some(u) = USE.lock().unwrap().as_mut() {
                    save(u);
                }
                (saved, dirty) = (Instant::now(), false);
            }
        }
    });
}

struct Period {
    total: u32,
    days: u32,
    bars: Vec<u32>,
    apps: Vec<(String, String, u32)>, // key, name, seconds
}
fn read(week: bool) -> Period {
    let mut p = Period { total: 0, days: 0, bars: vec![0; if week { 7 } else { 24 }], apps: vec![] };
    let mut sum: HashMap<String, u32> = HashMap::new();
    let lock = USE.lock().unwrap();
    let Some(u) = lock.as_ref() else { return p };
    for i in 0..if week { 7 } else { 1 } {
        let Some(d) = u.days.get(&day_key(i)) else { continue };
        let total: u32 = d.apps.values().sum();
        if total == 0 {
            continue;
        }
        for (k, v) in &d.apps {
            *sum.entry(k.clone()).or_default() += v;
        }
        p.total += total;
        p.days += 1;
        if week {
            p.bars[6 - i as usize] = total;
        } else {
            p.bars.copy_from_slice(&d.hours);
        }
    }
    p.apps = sum.into_iter().map(|(k, v)| (k.clone(), u.names.get(&k).cloned().unwrap_or(k), v)).collect();
    p.apps.sort_by(|a, b| b.2.cmp(&a.2).then_with(|| a.1.cmp(&b.1)));
    p
}
fn span(s: u32) -> String {
    match s {
        0 => "0m".into(),
        1..=59 => "<1m".into(),
        60..=3599 => format!("{}m", s / 60),
        _ => format!("{}h {}m", s / 3600, s / 60 % 60),
    }
}

struct ScreenCard {
    hits: Hits,
    week: bool,
}
impl Card for ScreenCard {
    fn id(&self) -> &'static str {
        "screentime"
    }
    fn title(&self) -> String {
        "Screen Time".into()
    }
    fn sizes(&self) -> &'static [TileSize] {
        ALL
    }
    fn draw(&mut self, g: &mut Gfx, r: Rf, size: TileSize, ctx: &CardCtx) {
        let large = size == TileSize::Large;
        let p = read(large && self.week);
        let paths: Vec<(String, String)> = {
            let l = USE.lock().unwrap();
            p.apps.iter().take(6).filter_map(|a| l.as_ref()?.paths.get(&a.0).map(|x| (a.0.clone(), x.clone()))).collect()
        };
        self.hits.clear();
        let mut u = Ui { g, r, s: ctx.s };
        let s = ctx.s;
        u.header("Screen Time", INDIGO);
        let (x, w) = (u.left(), u.inner());
        if size == TileSize::Small {
            u.text(&span(p.total), x, r.1 + 32.0 * s, w, 30.0 * s, 22.0, true, 0, WHITE);
            u.text("today", x, r.1 + 62.0 * s, w, 18.0 * s, 11.0, false, 0, SECONDARY);
            return;
        }
        let mut y = r.1 + 29.0 * s;
        if large {
            u.button(&mut self.hits, 1, u.right() - 62.0 * s, r.1 + 6.0 * s, 62.0 * s, 20.0 * s, if self.week { "Day" } else { "Week" }, false);
            let avg = if self.week { format!("{} a day", span(p.total / p.days.max(1))) } else { format!("{} today", span(p.total)) };
            u.text(&avg, x, y, w, 24.0 * s, 17.0, true, 0, WHITE);
            y += 28.0 * s;
            let max = p.bars.iter().copied().max().unwrap_or(0).max(1) as f32;
            let (n, h) = (p.bars.len() as f32, 52.0 * s);
            for (i, v) in p.bars.iter().enumerate() {
                let bw = w / n;
                let bh = (h * *v as f32 / max).max(2.0 * s);
                u.g.fill_round(x + i as f32 * bw + bw * 0.15, y + h - bh, bw * 0.7, bh, (bw * 0.25).min(3.0 * s), if *v > 0 { INDIGO } else { TRACK });
            }
            y += h + 8.0 * s;
        } else {
            u.text(&format!("{} today", span(p.total)), u.right() - 130.0 * s, r.1 + 6.0 * s, 130.0 * s, 18.0 * s, 13.0, true, 2, WHITE);
        }
        if p.apps.is_empty() {
            u.text("Counting app use…", x, r.1 + r.3 - 40.0 * s, w, 20.0 * s, 12.0, false, 0, SECONDARY);
            return;
        }
        let rows = (((r.1 + r.3 - y) / (20.0 * s)) as usize).clamp(1, if large { 5 } else { 3 });
        let top = p.apps[0].2.max(1) as f32;
        let (icon, name_w, time_w) = (16.0 * s, r.2 * 0.42, 56.0 * s);
        let nx = x + icon + 8.0 * s;
        let bx = nx + name_w + 8.0 * s;
        for (key, name, secs) in p.apps.iter().take(rows) {
            let path = paths.iter().find(|a| a.0 == *key).map(|a| a.1.as_str()).unwrap_or("");
            super::apps::icon(&mut u, path, name, x, y + 1.5 * s, icon, INDIGO);
            u.text(name, nx, y, name_w, 19.0 * s, 11.5, false, 0, WHITE);
            u.bar(bx, y + 7.0 * s, u.right() - time_w - 8.0 * s - bx, 5.0 * s, *secs as f32 / top, INDIGO);
            u.text(&span(*secs), u.right() - time_w, y, time_w, 19.0 * s, 11.0, false, 2, SECONDARY);
            y += 20.0 * s;
        }
    }
    fn click(&mut self, x: f32, y: f32, _r: Rf, _size: TileSize) -> bool {
        if self.hits.at(x, y).is_some() {
            self.week = !self.week;
            return true;
        }
        false
    }
    fn tick(&mut self) -> bool {
        SAMPLING.load(SeqCst)
    }
}
