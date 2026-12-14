// SPDX-License-Identifier: Apache-2.0
use rune::{Color, Drag, El, Key, KeyEvent, Phase, Tx, dom_key, el};

use crate::{State, engine::Command};

pub fn viewport(s: &State, width: f32, height: f32) -> El {
    let page = el()
        .key("page")
        .role("region")
        .label("Web page")
        .size(width, height)
        .fill(Color::WHITE)
        .focusable(true)
        .on_key(page_key)
        .touch_drags_at_once()
        .on_drag(page_drag)
        .on_wheel(|s: &mut State, wheel, tx| {
            tx.live_only();
            if !wheel.cancelled {
                scroll(s, wheel.x, wheel.y, wheel.dx, wheel.dy);
            }
            true
        });
    match &s.pixels {
        Some(pixels) => page.pixels(pixels),
        None => page,
    }
}

fn scroll(s: &State, x: f32, y: f32, dx: f32, dy: f32) {
    // Rune reports content movement in points. Starling takes the opposite offset in CSS pixels.
    if dx != 0.0 || dy != 0.0 {
        s.engine.send(Command::Scroll {
            x: x.into(),
            y: y.into(),
            dx: (-dx).into(),
            dy: (-dy).into(),
        });
    }
}

fn page_drag(s: &mut State, drag: &mut Drag, tx: &mut Tx) {
    if drag.phase == Phase::Down {
        tx.focus("page", false);
        return;
    }
    tx.live_only();
    if drag.cancelled() {
        return;
    }

    // Once the gesture scrolls, returning to the starting point must not activate a link.
    if drag.data == 0.0 && drag.dx.hypot(drag.dy) < 6.0 {
        if drag.phase == Phase::Up
            && (0.0..drag.w).contains(&drag.x)
            && (0.0..drag.h).contains(&drag.y)
        {
            s.engine.send(Command::Tap {
                x: drag.x.into(),
                y: drag.y.into(),
            });
        }
        return;
    }
    drag.data = 1.0;
    let [dx, dy] = drag.data_xy();
    scroll(s, drag.start_x, drag.start_y, drag.dx - dx, drag.dy - dy);
    drag.set_data_xy([drag.dx, drag.dy]);
}

fn page_key(s: &mut State, event: &KeyEvent, tx: &mut Tx) -> bool {
    let mods = event.mods;
    if mods.cmd && !matches!(event.key, Key::Command('a' | 'c' | 'v' | 'x' | 'z')) {
        return false;
    }
    let Some(key) = dom_key(&event.key) else {
        return false;
    };
    tx.live_only();
    // The C key API inserts only a single character and suppresses insertion with Alt.
    if matches!(event.key, Key::Text(_))
        && !mods.ctrl
        && !mods.logo
        && (mods.alt || key.chars().count() != 1)
    {
        s.engine.send(Command::Text(key.into_owned()));
    } else {
        let modifiers = u32::from(mods.shift)
            | (u32::from(mods.ctrl) << 1)
            | (u32::from(mods.alt) << 2)
            | (u32::from(mods.logo) << 3);
        s.engine.send(Command::Key {
            key: key.into_owned(),
            modifiers,
        });
    }
    true
}
