// SPDX-License-Identifier: Apache-2.0
mod engine;
mod ffi;
mod toolbar;
mod viewport;

use std::cell::Cell;

use engine::{Command, Engine};
use rune::{AppSpec, Cx, El, Key, KeyEvent, Pixels, TextEdit, Tx, col, el, text, tok};

const MOBILE: bool = cfg!(target_os = "ios");
const BAR: f32 = if MOBILE { 64.0 } else { 56.0 };
const SIZE: (f32, f32) = if MOBILE {
    (393.0, 852.0)
} else {
    (1100.0, 760.0)
};

struct State {
    engine: Engine,
    size: Cell<Option<(u32, u32, f64)>>,
    pixels: Option<Pixels>,
    address: TextEdit,
    url: String,
    title: String,
    can_back: bool,
    can_forward: bool,
    loading: bool,
    error: Option<String>,
    next_tick: f64,
}

impl State {
    fn new() -> Self {
        let url = std::env::args()
            .nth(1)
            .filter(|arg| !arg.starts_with('-'))
            .unwrap_or_else(|| "https://example.com/".into());
        Self {
            engine: Engine::default(),
            size: Cell::new(None),
            pixels: None,
            address: TextEdit::new(&url),
            url,
            title: String::new(),
            can_back: false,
            can_forward: false,
            loading: true,
            error: None,
            next_tick: 0.0,
        }
    }

    fn navigate(&mut self, tx: &mut Tx) {
        let input = self.address.text.trim();
        if input.is_empty() {
            return;
        }
        let url = if input.contains("://") {
            input.to_owned()
        } else {
            format!("https://{input}")
        };
        self.address = TextEdit::new(&url);
        self.loading = true;
        self.engine.send(Command::Navigate(url));
        tx.focus("page", false);
    }

    fn shortcut(&mut self, event: &KeyEvent, tx: &mut Tx) -> bool {
        match event.key {
            Key::Command('l') => {
                tx.focus("address", false);
                self.address.set_selection(0, self.address.text.len());
            }
            Key::Command('r') => self.engine.send(Command::Reload),
            Key::Command('[') if self.can_back => self.engine.send(Command::Back),
            Key::Command(']') if self.can_forward => self.engine.send(Command::Forward),
            Key::Escape if self.address.focused => {
                self.address = TextEdit::new(&self.url);
                tx.focus("page", false);
            }
            Key::Escape if self.loading => self.engine.send(Command::Stop),
            _ => return false,
        }
        true
    }

    fn poll(&mut self, now: f64, tx: &mut Tx) -> bool {
        if now < self.next_tick {
            tx.wake_at(self.next_tick);
            return false;
        }
        self.next_tick = now + 1.0 / 30.0;
        tx.wake_at(self.next_tick);
        let Some(update) = self.engine.poll() else {
            return self.sync_address();
        };
        if let Some(frame) = update.frame {
            let pixels = self.pixels.get_or_insert_with(Pixels::new);
            let previous = pixels.replace(frame.width, frame.height, frame.rgba);
            self.engine.recycle(previous);
        }
        if !update.url.is_empty() {
            self.url = update.url;
        }
        if self.title != update.title {
            self.title = update.title;
            tx.set_title(if self.title.is_empty() {
                "Starling"
            } else {
                &self.title
            });
        }
        self.can_back = update.can_back;
        self.can_forward = update.can_forward;
        self.loading = update.loading;
        self.error = update.error;
        self.sync_address();
        true
    }

    // A discarded edit must not leave the address of a different page on screen.
    fn sync_address(&mut self) -> bool {
        if self.address.focused || self.loading || self.address.text == self.url {
            return false;
        }
        self.address = TextEdit::new(&self.url);
        true
    }
}

fn view(s: &State, cx: &mut Cx<State>) -> El {
    let theme = tok::theme(cx.system_dark());
    let [top, right, bottom, left] = cx.safe_area();
    let bottom = bottom.max(cx.keyboard_inset());
    let (w, h) = cx.window_size();
    let width = (w - left - right).max(1.0);
    let mut height = h - top - bottom - BAR;
    let root = col()
        .w_full()
        .h_full()
        .pt(top)
        .pl(left)
        .pr(right)
        .pb(bottom)
        .fill(theme.bg);
    let controls = toolbar::toolbar(s, cx.system_dark());
    let divider = el().w_full().h(1.0).fill(if s.loading {
        tok::accent(0, cx.system_dark())
    } else {
        theme.separator
    });
    let mut page = col().w_full();
    if let Some(error) = &s.error {
        height -= 36.0;
        page = page.child(
            text(error.clone())
                .w_full()
                .h(36.0)
                .px(12.0)
                .py(8.0)
                .single_line()
                .color(theme.text)
                .help(error),
        );
    }
    let height = height.max(1.0);
    // Resize in CSS pixels. The renderer applies the display scale to the output only.
    let size = (
        width.round() as u32,
        height.round() as u32,
        f64::from(cx.env().scale),
    );
    // Page scripts must see the actual viewport and device scale on their first run.
    match s.size.replace(Some(size)) {
        None => s.engine.start(s.url.clone(), size.0, size.1, size.2),
        Some(previous) if previous != size => s.engine.send(Command::Resize {
            width: size.0,
            height: size.1,
            scale: size.2,
        }),
        _ => {}
    }
    let page = page.child(viewport::viewport(s, width, height));
    if MOBILE {
        root.child(page).child(divider).child(controls)
    } else {
        root.child(controls).child(divider).child(page)
    }
}

fn main() {
    let mut app = AppSpec::new("Starling", SIZE, State::new, view);
    app.poll = Some(State::poll);
    app.on_key = Some(State::shortcut);
    rune::run(app);
}
