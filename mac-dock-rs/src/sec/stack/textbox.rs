//! The island's one single-line text field (C# IslandTextInput.cs `LineInput`): blinking caret, selection, arrows,
//! Home/End, Backspace/Delete, Ctrl+A/C/X/V and click-to-place. The owner feeds it ordinary window messages
//! (`TextBox::message`) while its window has the focus, and redraws about twice a second for the blink.
use crate::gfx::*;
use windows::Win32::Foundation::{HGLOBAL, WPARAM};
use windows::Win32::System::DataExchange::*;
use windows::Win32::System::Memory::*;
use windows::Win32::UI::Input::KeyboardAndMouse::GetKeyState;
use windows::Win32::UI::WindowsAndMessaging::{WM_CHAR, WM_KEYDOWN};

/// Caret visibility right now (530 ms on, 530 ms off).
pub fn blink_on() -> bool {
    unsafe { windows::Win32::System::SystemInformation::GetTickCount64() / 530 % 2 == 0 }
}

pub struct TextBox {
    text: Vec<char>,
    caret: usize,
    anchor: usize, // the selection runs between anchor and caret
    max: usize,
    scroll: f32,
    stops: Vec<f32>, // x of every caret position in the last drawing, for clicks
    left: f32,
}

impl TextBox {
    pub fn new(max: usize) -> TextBox {
        TextBox { text: vec![], caret: 0, anchor: 0, max, scroll: 0.0, stops: vec![], left: 0.0 }
    }
    pub fn text(&self) -> String {
        self.text.iter().collect()
    }
    /// Take a value changed elsewhere; the caret goes to its end.
    pub fn sync(&mut self, v: &str) {
        if self.text() != v {
            self.text = v.chars().take(self.max).collect();
            self.caret = self.text.len();
            self.anchor = self.caret;
        }
    }
    pub fn clear(&mut self) {
        self.text.clear();
        self.caret = 0;
        self.anchor = 0;
        self.scroll = 0.0;
    }
    fn range(&self) -> (usize, usize) {
        (self.caret.min(self.anchor), self.caret.max(self.anchor))
    }
    fn delete_selection(&mut self) {
        let (a, b) = self.range();
        self.text.drain(a..b);
        self.caret = a;
        self.anchor = a;
    }
    pub fn insert(&mut self, add: &str) {
        self.delete_selection();
        let room = self.max.saturating_sub(self.text.len());
        for c in add.chars().filter(|&c| c != '\r').map(|c| if c == '\n' || c == '\t' { ' ' } else { c }).take(room) {
            self.text.insert(self.caret, c);
            self.caret += 1;
        }
        self.anchor = self.caret;
    }
    /// True when the key was an editing key. Return, Escape and Tab are left to the owner.
    pub fn key(&mut self, vk: u32, ctrl: bool, shift: bool) -> bool {
        let n = self.text.len();
        let sel = self.caret != self.anchor;
        match vk {
            0x25 => self.caret = if !shift && sel { self.range().0 } else if ctrl { 0 } else { self.caret.saturating_sub(1) },
            0x27 => self.caret = if !shift && sel { self.range().1 } else if ctrl { n } else { (self.caret + 1).min(n) },
            0x24 => self.caret = 0,
            0x23 => self.caret = n,
            0x08 | 0x2E => {
                if !sel {
                    self.anchor = if vk == 0x08 { if ctrl { 0 } else { self.caret.saturating_sub(1) } } else if ctrl { n } else { (self.caret + 1).min(n) };
                }
                self.delete_selection();
                return true;
            }
            0x41 if ctrl => {
                self.anchor = 0;
                self.caret = n;
                return true;
            }
            0x43 | 0x58 if ctrl => {
                if sel {
                    let (a, b) = self.range();
                    crate::island::set_clipboard_text(&self.text[a..b].iter().collect::<String>());
                    if vk == 0x58 {
                        self.delete_selection();
                    }
                }
                return true;
            }
            0x56 if ctrl => {
                if let Some(t) = clipboard_text() {
                    self.insert(&t);
                }
                return true;
            }
            _ => return false,
        }
        if !shift {
            self.anchor = self.caret;
        }
        true
    }
    /// Feed WM_KEYDOWN / WM_CHAR. True when the box used it (redraw then).
    pub fn message(&mut self, m: u32, wp: WPARAM) -> bool {
        if m == WM_KEYDOWN {
            let down = |k: i32| unsafe { GetKeyState(k) < 0 };
            let ctrl = down(0x11) && !down(0x12); // AltGr types characters
            return self.key(wp.0 as u32, ctrl, down(0x10));
        }
        if m == WM_CHAR {
            if let Some(c) = char::from_u32(wp.0 as u32).filter(|c| !c.is_control()) {
                self.insert(&c.to_string());
                return true;
            }
        }
        false
    }
    /// Draw one line vertically centred in `r` = (x, y, w, h); long text scrolls to keep the caret in view.
    #[allow(clippy::too_many_arguments)]
    pub fn draw(&mut self, g: &mut Gfx, r: (f32, f32, f32, f32), size: f32, ink: u32, accent: u32, hint: &str, hint_ink: u32, focused: bool) {
        let (x, y, w, h) = r;
        let mut stops = Vec::with_capacity(self.text.len() + 1);
        let mut pre = String::new();
        stops.push(0.0);
        for &c in &self.text {
            pre.push(c);
            stops.push(g.measure(&pre, size, false));
        }
        let cx = stops[self.caret];
        if !focused {
            self.scroll = 0.0;
        } else if cx - self.scroll > w - 3.0 {
            self.scroll = cx - w + 3.0;
        } else if cx - self.scroll < 0.0 {
            self.scroll = cx;
        }
        if *stops.last().unwrap_or(&0.0) <= w - 3.0 {
            self.scroll = 0.0;
        }
        let line = h.min(size * 1.5);
        let top = y + (h - line) / 2.0;
        if focused && self.caret != self.anchor {
            let other = stops[self.anchor];
            let a = (cx.min(other) - self.scroll).max(0.0);
            let b = (cx.max(other) - self.scroll).min(w);
            g.fill_rect(x + a, top, (b - a).max(0.0), line, with_alpha(argb(140, 10, 132, 255), (ink >> 24) as f32 / 255.0));
        }
        if self.text.is_empty() {
            g.text(hint, x + if focused { 4.0 } else { 0.0 }, y, w, h, size, false, 0, true, false, hint_ink);
        } else {
            // text drawing ignores the clip: skip the characters scrolled out on the left
            let first = stops.iter().position(|&s| s >= self.scroll - 0.5).unwrap_or(0);
            let shown: String = self.text[first.min(self.text.len())..].iter().collect();
            let off = stops[first] - self.scroll;
            g.text(&shown, x + off, y, (w - off).max(1.0), h, size, false, 0, true, false, ink);
        }
        if focused && blink_on() {
            g.fill_rect(x + cx - self.scroll, top + 1.0, 1.8, line - 2.0, accent);
        }
        self.stops = stops;
        self.left = x;
    }
    /// Place the caret where `x` (same coordinates as the last draw) falls.
    pub fn click(&mut self, x: f32) {
        let want = x - self.left + self.scroll;
        let mut at = 0;
        while at + 1 < self.stops.len() && (self.stops[at] + self.stops[at + 1]) / 2.0 <= want {
            at += 1;
        }
        self.caret = at.min(self.text.len());
        self.anchor = self.caret;
    }
}

fn clipboard_text() -> Option<String> {
    unsafe {
        if OpenClipboard(None).is_err() {
            return None;
        }
        let mut out = None;
        if let Ok(h) = GetClipboardData(13) {
            let g = HGLOBAL(h.0);
            let p = GlobalLock(g) as *const u16;
            if !p.is_null() {
                let max_u16 = (GlobalSize(g) / 2).min(4000);
                let raw = std::slice::from_raw_parts(p, max_u16);
                let n = raw.iter().position(|&c| c == 0).unwrap_or(raw.len());
                out = Some(String::from_utf16_lossy(&raw[..n]));
                let _ = GlobalUnlock(g);
            }
        }
        let _ = CloseClipboard();
        out
    }
}
