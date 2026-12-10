// Inspect mode: hover any element to see its margin, padding, and content
// boxes, the way an engine's layout pass sees them. Toggle with the button or "i".
(() => {
  const root = document.documentElement;
  const toggle = document.querySelector(".inspect-toggle");
  const layer = document.querySelector(".inspector");
  const margin = layer.querySelector(".ib-margin");
  const padding = layer.querySelector(".ib-padding");
  const content = layer.querySelector(".ib-content");
  const label = layer.querySelector(".ib-label");
  const labelTag = label.querySelector("b");
  const labelSize = label.querySelector("span");
  let on = false;
  let target = null;

  const place = (el, x, y, w, h) => {
    el.style.transform = `translate(${x}px, ${y}px)`;
    el.style.width = `${Math.max(0, w)}px`;
    el.style.height = `${Math.max(0, h)}px`;
  };

  const show = (el) => {
    const r = el.getBoundingClientRect();
    const cs = getComputedStyle(el);
    const px = (v) => parseFloat(v) || 0;
    const m = { t: px(cs.marginTop), r: px(cs.marginRight), b: px(cs.marginBottom), l: px(cs.marginLeft) };
    const p = { t: px(cs.paddingTop), r: px(cs.paddingRight), b: px(cs.paddingBottom), l: px(cs.paddingLeft) };
    const bw = { t: px(cs.borderTopWidth), r: px(cs.borderRightWidth), b: px(cs.borderBottomWidth), l: px(cs.borderLeftWidth) };

    place(margin, r.left - m.l, r.top - m.t, r.width + m.l + m.r, r.height + m.t + m.b);
    place(padding, r.left + bw.l, r.top + bw.t, r.width - bw.l - bw.r, r.height - bw.t - bw.b);
    place(content, r.left + bw.l + p.l, r.top + bw.t + p.t,
      r.width - bw.l - bw.r - p.l - p.r, r.height - bw.t - bw.b - p.t - p.b);

    const cls = el.classList.length ? "." + [...el.classList].join(".") : "";
    labelTag.textContent = el.tagName.toLowerCase() + cls;
    labelSize.textContent = `${Math.round(r.width)} × ${Math.round(r.height)}`;
    const ly = r.top - m.t > 36 ? r.top - m.t - 30 : r.bottom + m.b + 6;
    label.style.transform = `translate(${Math.max(6, Math.min(r.left, innerWidth - 240))}px, ${ly}px)`;
    layer.classList.add("visible");
  };

  const hide = () => {
    layer.classList.remove("visible");
    target = null;
  };

  const setOn = (value) => {
    on = value;
    root.classList.toggle("inspecting", on);
    toggle.setAttribute("aria-pressed", String(on));
    if (!on) {
      hide();
    }
  };

  toggle.addEventListener("click", () => setOn(!on));

  document.addEventListener("keydown", (e) => {
    const typing = e.target.closest("input, textarea, [contenteditable]");
    if (typing || e.metaKey || e.ctrlKey || e.altKey) {
      return;
    }
    if (e.key === "i" || e.key === "I") {
      setOn(!on);
    } else if (e.key === "Escape" && on) {
      setOn(false);
    }
  });

  document.addEventListener("pointermove", (e) => {
    if (!on) {
      return;
    }
    const el = document.elementFromPoint(e.clientX, e.clientY);
    if (!el || el === document.body || el === root || el.closest(".inspect-toggle")) {
      hide();
      return;
    }
    if (el !== target) {
      target = el;
      show(el);
    }
  });

  addEventListener("scroll", () => { if (target) { show(target); } }, { passive: true });
  addEventListener("resize", () => { if (target) { show(target); } });

  // On first load, trace the headline once so the idea is visible without a click.
  const reduce = matchMedia("(prefers-reduced-motion: reduce)").matches;
  const h1 = document.querySelector("h1");
  if (!reduce && h1 && innerWidth > 640) {
    addEventListener("load", () => {
      layer.classList.add("intro");
      target = h1;
      show(h1);
      setTimeout(() => {
        if (!on) {
          hide();
        }
        layer.classList.remove("intro");
      }, 2600);
    }, { once: true });
  }
})();
