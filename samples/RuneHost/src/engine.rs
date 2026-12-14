// SPDX-License-Identifier: Apache-2.0
//! One worker owns all blocking session calls. The UI requests at most one pending tick.

use std::collections::VecDeque;
use std::sync::{Arc, Condvar, Mutex};
use std::thread;
use std::time::{Duration, Instant};

use crate::ffi::{Control, Page, Session};

pub use crate::ffi::{Command, Frame};

impl Command {
    fn navigates(&self) -> bool {
        matches!(
            self,
            Self::Navigate(_) | Self::Back | Self::Forward | Self::Reload
        )
    }
}

pub struct Update {
    pub frame: Option<Frame>,
    pub url: String,
    pub title: String,
    pub can_back: bool,
    pub can_forward: bool,
    pub loading: bool,
    pub error: Option<String>,
}

#[derive(Default)]
struct State {
    commands: VecDeque<Command>,
    tick: bool,
    closed: bool,
    changed: bool,
    page: Page,
    loading: bool,
    frame: Option<Frame>,
    spare: Vec<u8>,
    error: Option<String>,
}

impl State {
    fn enqueue(&mut self, command: Command) {
        use Command::*;
        let full = self.commands.len() >= 128;
        match (self.commands.back_mut(), command) {
            (Some(last @ Resize { .. }), resize @ Resize { .. }) => *last = resize,
            (
                Some(Scroll { x, y, dx, dy }),
                Scroll {
                    x: px,
                    y: py,
                    dx: sx,
                    dy: sy,
                },
            ) => {
                (*x, *y) = (px, py);
                *dx += sx;
                *dy += sy;
            }
            (_, command) if !full => self.commands.push_back(command),
            _ => {
                self.error = Some("Page is busy. Input queue is full.".to_owned());
                self.changed = true;
            }
        }
    }
}

#[derive(Default)]
struct Shared {
    state: Mutex<State>,
    wake: Condvar,
    control: Control,
}

impl Shared {
    fn fail(&self, error: String) {
        let mut state = self.state.lock().unwrap();
        state.error = Some(error);
        state.changed = true;
        state.closed = true;
    }
}

#[derive(Default)]
pub struct Engine(Arc<Shared>);

impl Engine {
    pub fn start(&self, url: String, width: u32, height: u32, scale: f64) {
        self.0.state.lock().unwrap().enqueue(Command::Navigate(url));
        let worker = self.0.clone();
        let started = thread::Builder::new()
            .name("starling".into())
            .spawn(move || {
                if let Err(error) = run(&worker, width, height, scale) {
                    worker.fail(error);
                }
            });
        if let Err(error) = started {
            self.0.fail(error.to_string());
        }
    }

    pub fn send(&self, command: Command) {
        let mut state = self.0.state.lock().unwrap();
        if state.closed {
            return;
        }
        if command.navigates() || matches!(command, Command::Stop) {
            // A queued Stop alone cannot interrupt a load blocking the worker.
            state.commands.retain(|pending| !pending.navigates());
            self.0.control.stop();
            // Stop can also remove the initial navigation before the session exists.
            state.changed |= matches!(command, Command::Stop);
        }
        state.enqueue(command);
        self.0.wake.notify_one();
    }

    /// Return the previous pixel buffer after Rune replaces it.
    pub fn recycle(&self, bytes: Vec<u8>) {
        self.0.state.lock().unwrap().spare = bytes;
    }

    /// Call on each UI tick. A clean page with unchanged controls returns None.
    pub fn poll(&self) -> Option<Update> {
        let loading = self.0.control.navigating();
        let mut state = self.0.state.lock().unwrap();
        if !state.closed && !state.tick {
            state.tick = true;
            self.0.wake.notify_one();
        }
        if !state.changed && state.loading == loading {
            return None;
        }
        state.loading = loading;
        state.changed = false;
        Some(Update {
            frame: state.frame.take(),
            url: state.page.url.clone(),
            title: state.page.title.clone(),
            can_back: state.page.can_back,
            can_forward: state.page.can_forward,
            loading,
            error: state.error.clone(),
        })
    }
}

impl Drop for Engine {
    fn drop(&mut self) {
        self.0.state.lock().unwrap().closed = true;
        self.0.control.stop();
        self.0.wake.notify_one();
        // The worker drops Session after the active call returns, off the UI thread.
    }
}

fn run(shared: &Shared, width: u32, height: u32, scale: f64) -> Result<(), String> {
    let mut session = Session::new(&shared.control, width, height, scale)?;
    let mut refresh_at = Instant::now();
    let mut has_page = false;
    let mut inputs = 0;
    loop {
        let state = shared.state.lock().unwrap();
        let mut state = shared
            .wake
            .wait_while(state, |s| !s.closed && s.commands.is_empty() && !s.tick)
            .unwrap();
        if state.closed {
            return Ok(());
        }
        // Continuous input must still leave time to paint.
        if (!state.tick || inputs < 16)
            && let Some(command) = state.commands.pop_front()
        {
            inputs += 1;
            if command.navigates() || matches!(command, Command::Tap { .. }) {
                refresh_at = Instant::now();
                state.changed |= state.error.take().is_some();
            }
            drop(state);
            if let Err(error) = session.apply(command) {
                let mut state = shared.state.lock().unwrap();
                state.error = Some(error);
                state.changed = true;
            }
            continue;
        }
        inputs = 0;
        state.tick = false;
        drop(state);

        // Script can change the URL or title without making pixels dirty.
        if Instant::now() >= refresh_at {
            let page = session.page()?;
            has_page = !page.url.is_empty();
            refresh_at = Instant::now() + Duration::from_millis(200);
            let mut state = shared.state.lock().unwrap();
            if page != state.page {
                state.page = page;
                state.changed = true;
            }
        }
        if has_page {
            match session.advance(|| std::mem::take(&mut shared.state.lock().unwrap().spare)) {
                Ok(None) => {}
                Ok(Some(frame)) => {
                    let mut state = shared.state.lock().unwrap();
                    if let Some(previous) = state.frame.replace(frame) {
                        state.spare = previous.rgba;
                    }
                    state.changed = true;
                }
                Err(error) => {
                    let mut state = shared.state.lock().unwrap();
                    state.changed |= state.error.as_ref() != Some(&error);
                    state.error = Some(error);
                }
            }
        }
    }
}
