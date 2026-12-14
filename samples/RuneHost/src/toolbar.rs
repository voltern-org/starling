// SPDX-License-Identifier: Apache-2.0
use crate::{BAR, MOBILE, State, engine::Command};
use rune::{El, Icon, Tx, el, icon, row, text_input, tok};

static BACK: Icon = Icon {
    name: "back",
    view: 24.0,
    body: r#"<path d="M15 4L7 12L15 20" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/>"#,
};
static FORWARD: Icon = Icon {
    name: "forward",
    view: 24.0,
    body: r#"<path d="M9 4L17 12L9 20" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/>"#,
};
static RELOAD: Icon = Icon {
    name: "reload",
    view: 24.0,
    body: r#"<path d="M20 10A8 8 0 1 0 19.5 15M20 4V10H14" fill="none" stroke="currentColor" stroke-width="2" stroke-linejoin="round" stroke-linecap="round"/>"#,
};
static STOP: Icon = Icon {
    name: "stop",
    view: 24.0,
    body: r#"<path d="M5 5L19 19M5 19L19 5" stroke="currentColor" stroke-width="2" stroke-linecap="round"/>"#,
};

pub fn toolbar(s: &State, dark: bool) -> El {
    let t = tok::theme(dark);
    let accent = tok::accent(0, dark);
    let button =
        |glyph: &'static Icon, label: &'static str, enabled: bool, action: fn(&mut State)| {
            let control = el()
                .key(glyph.name)
                .role("button")
                .label(label)
                .help(label)
                .size(44.0, 44.0)
                .center()
                .radius(12.0)
                .child(icon(glyph, 21.0).color(if enabled { t.text } else { t.text.alpha(0.3) }));
            if enabled {
                control.focusable(true).hover(t.hover).on_press(action)
            } else {
                control.disabled(true)
            }
        };
    let address = text_input(&s.address, tok::type_::BODY)
        .key("address")
        .label("Address")
        .placeholder("Enter URL", t.text_secondary)
        .spellcheck(false)
        .color(t.text)
        .caret(accent, accent.alpha(0.25))
        .grow(1.0)
        .shrink()
        .min_w(0.0)
        .h(40.0)
        .pl(if MOBILE { 16.0 } else { 12.0 })
        .pr(8.0)
        .py(10.0)
        .on_edit(|s: &mut State| &mut s.address)
        .on_submit(|s: &mut State, tx: &mut Tx| s.navigate(tx));
    let history = row()
        .child(button(&BACK, "Back", s.can_back, |s| {
            s.engine.send(Command::Back)
        }))
        .child(button(&FORWARD, "Forward", s.can_forward, |s| {
            s.engine.send(Command::Forward)
        }));
    let refresh = if s.loading {
        button(&STOP, "Stop", true, |s| s.engine.send(Command::Stop))
    } else {
        button(&RELOAD, "Reload", true, |s| s.engine.send(Command::Reload))
    };
    let border = if s.address.focused {
        accent
    } else {
        t.card_border
    };
    let bar = row().w_full().h(BAR - 1.0).center_y();
    if MOBILE {
        let capsule = row()
            .grow(1.0)
            .shrink()
            .min_w(0.0)
            .h(44.0)
            .center_y()
            .radius(22.0)
            .fill(t.card)
            .border(1.0, border)
            .child(address)
            .child(refresh);
        bar.px(12.0)
            .gap(10.0)
            .child(history.radius(22.0).fill(t.card).border(1.0, t.card_border))
            .child(capsule)
    } else {
        bar.px(6.0)
            .child(history)
            .child(address.fill(t.card).radius(12.0).border(1.0, border))
            .child(refresh)
    }
}
