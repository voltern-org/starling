// SPDX-License-Identifier: Apache-2.0
//! Starling's blocking C API. Only the two operations on Control can cross threads.

use std::ffi::{CStr, CString, c_char, c_void};
use std::ptr::NonNull;
use std::sync::atomic::{AtomicPtr, Ordering};

type Handle = *mut c_void;
type ReadText = unsafe extern "C" fn(Handle, *mut c_char, usize, *mut usize) -> i32;

unsafe extern "C" {
    fn starling_session_create(width: i32, height: i32) -> Handle;
    fn starling_session_destroy(session: Handle);
    fn starling_navigate(session: Handle, url: *const c_char) -> i32;
    fn starling_back(session: Handle) -> i32;
    fn starling_forward(session: Handle) -> i32;
    fn starling_reload(session: Handle) -> i32;
    fn starling_stop(session: Handle);
    fn starling_navigating(session: Handle) -> i32;
    fn starling_can_go_back(session: Handle) -> i32;
    fn starling_can_go_forward(session: Handle) -> i32;
    fn starling_url(session: Handle, text: *mut c_char, capacity: usize, length: *mut usize)
    -> i32;
    fn starling_title(
        session: Handle,
        text: *mut c_char,
        capacity: usize,
        length: *mut usize,
    ) -> i32;
    fn starling_click(session: Handle, x: f64, y: f64) -> i32;
    fn starling_scroll(session: Handle, x: f64, y: f64, dx: f64, dy: f64) -> i32;
    fn starling_type_text(session: Handle, text: *const c_char) -> i32;
    fn starling_press_key_with_modifiers(
        session: Handle,
        key: *const c_char,
        modifiers: u32,
    ) -> i32;
    fn starling_resize(session: Handle, width: i32, height: i32) -> i32;
    fn starling_set_device_scale(session: Handle, scale: f64) -> i32;
    fn starling_advance(session: Handle) -> i32;
    fn starling_needs_render(session: Handle) -> i32;
    fn starling_frame_size(session: Handle, width: *mut i32, height: *mut i32) -> i32;
    fn starling_render(
        session: Handle,
        rgba: *mut u8,
        capacity: usize,
        width: *mut i32,
        height: *mut i32,
    ) -> i32;
    fn starling_session_error_code(session: Handle) -> i32;
    fn starling_last_error() -> *const c_char;
}

const STOPPED: i32 = 2;
const NO_TEXT_FOCUS: i32 = 4;

#[derive(Default)]
pub struct Control(AtomicPtr<c_void>);

impl Control {
    pub fn stop(&self) {
        // The native handle is never reused. A late stop is safe even after destroy.
        unsafe { starling_stop(self.0.load(Ordering::Acquire)) }
    }

    pub fn navigating(&self) -> bool {
        let raw = self.0.load(Ordering::Acquire);
        !raw.is_null() && unsafe { starling_navigating(raw) == 1 }
    }
}

#[derive(Default, PartialEq)]
pub struct Page {
    pub url: String,
    pub title: String,
    pub can_back: bool,
    pub can_forward: bool,
}

/// Coordinates, sizes and scroll deltas use CSS pixels.
pub enum Command {
    Navigate(String),
    Back,
    Forward,
    Reload,
    Stop,
    Resize { width: u32, height: u32, scale: f64 },
    Tap { x: f64, y: f64 },
    Scroll { x: f64, y: f64, dx: f64, dy: f64 },
    Key { key: String, modifiers: u32 },
    Text(String),
}

pub struct Frame {
    pub width: u32,
    pub height: u32,
    /// Top-down, straight-alpha RGBA in device pixels.
    pub rgba: Vec<u8>,
}

// NonNull keeps ownership of the session on the worker thread.
pub struct Session<'a> {
    raw: NonNull<c_void>,
    control: &'a Control,
}

impl<'a> Session<'a> {
    pub fn new(control: &'a Control, width: u32, height: u32, scale: f64) -> Result<Self, String> {
        let raw = unsafe { starling_session_create(width as i32, height as i32) };
        let raw = NonNull::new(raw).ok_or_else(last_error)?;
        let session = Self { raw, control };
        check(unsafe { starling_set_device_scale(raw.as_ptr(), scale) })?;
        control.0.store(raw.as_ptr(), Ordering::Release);
        Ok(session)
    }

    pub fn apply(&mut self, command: Command) -> Result<(), String> {
        use Command::*;
        let raw = self.raw.as_ptr();
        let status = unsafe {
            match command {
                Navigate(url) => starling_navigate(raw, c_string(url)?.as_ptr()),
                Back => starling_back(raw),
                Forward => starling_forward(raw),
                Reload => starling_reload(raw),
                Stop => {
                    self.control.stop();
                    return Ok(());
                }
                Resize {
                    width,
                    height,
                    scale,
                } => {
                    check(starling_resize(raw, width as i32, height as i32))?;
                    starling_set_device_scale(raw, scale)
                }
                Tap { x, y } => starling_click(raw, x, y),
                Scroll { x, y, dx, dy } => starling_scroll(raw, x, y, dx, dy),
                Key { key, modifiers } => {
                    starling_press_key_with_modifiers(raw, c_string(key)?.as_ptr(), modifiers)
                }
                Text(text) => starling_type_text(raw, c_string(text)?.as_ptr()),
            }
        };
        // Unfocused typing still fires the page's key events.
        if status < 0
            && matches!(
                unsafe { starling_session_error_code(raw) },
                STOPPED | NO_TEXT_FOCUS
            )
        {
            return Ok(());
        }
        check(status)
    }

    pub fn page(&self) -> Result<Page, String> {
        let raw = self.raw.as_ptr();
        Ok(Page {
            url: self.text(starling_url)?,
            title: self.text(starling_title)?,
            can_back: flag(unsafe { starling_can_go_back(raw) })?,
            can_forward: flag(unsafe { starling_can_go_forward(raw) })?,
        })
    }

    fn text(&self, read: ReadText) -> Result<String, String> {
        let mut bytes = vec![0u8; 256];
        loop {
            let mut length = 0;
            let status = unsafe {
                read(
                    self.raw.as_ptr(),
                    bytes.as_mut_ptr().cast(),
                    bytes.len(),
                    &mut length,
                )
            };
            if status == 0 {
                bytes.truncate(length);
                return String::from_utf8(bytes).map_err(|err| err.to_string());
            }
            if length < bytes.len() {
                return Err(last_error());
            }
            bytes.resize(length + 1, 0);
        }
    }

    pub fn advance(&mut self, acquire: impl FnOnce() -> Vec<u8>) -> Result<Option<Frame>, String> {
        let raw = self.raw.as_ptr();
        check(unsafe { starling_advance(raw) })?;
        if !flag(unsafe { starling_needs_render(raw) })? {
            return Ok(None);
        }

        let (mut width, mut height) = (0, 0);
        check(unsafe { starling_frame_size(raw, &mut width, &mut height) })?;
        let mut rgba = acquire();
        rgba.resize(width as usize * height as usize * 4, 0);
        check(unsafe {
            starling_render(raw, rgba.as_mut_ptr(), rgba.len(), &mut width, &mut height)
        })?;
        rgba.truncate(width as usize * height as usize * 4);
        Ok(Some(Frame {
            width: width as u32,
            height: height as u32,
            rgba,
        }))
    }
}

impl Drop for Session<'_> {
    fn drop(&mut self) {
        self.control
            .0
            .store(std::ptr::null_mut(), Ordering::Release);
        unsafe { starling_session_destroy(self.raw.as_ptr()) }
    }
}

fn c_string(text: String) -> Result<CString, String> {
    CString::new(text).map_err(|_| "Text contains a NUL byte.".to_owned())
}

fn flag(status: i32) -> Result<bool, String> {
    match status {
        0 => Ok(false),
        1 => Ok(true),
        _ => Err(last_error()),
    }
}

fn check(status: i32) -> Result<(), String> {
    if status == 0 {
        Ok(())
    } else {
        Err(last_error())
    }
}

fn last_error() -> String {
    let text = unsafe { starling_last_error() };
    if text.is_null() {
        return "Starling call failed.".to_owned();
    }
    unsafe { CStr::from_ptr(text) }
        .to_string_lossy()
        .into_owned()
}
