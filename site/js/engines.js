// One HTML document, drawn twice: by the visitor's browser in an iframe and by
// Starling, compiled to WebAssembly, on a canvas.
import { samples } from "./samples.js";
import { openEngine, claim, startMs } from "./engine.js";

const section = document.querySelector("#engines");
const stage = section.querySelector(".stage");
const frame = section.querySelector(".pane-browser iframe");
const canvas = section.querySelector(".pane-starling canvas");
const context = canvas.getContext("2d");
const me = Symbol("engines");
const status = section.querySelector(".stage-status");
const handle = section.querySelector(".split");
const editor = section.querySelector(".editor");
const source = editor.querySelector("textarea");
const editToggle = section.querySelector(".edit-toggle");
const sampleButtons = [...section.querySelectorAll("[data-sample]")];
const modeButtons = [...section.querySelectorAll("[data-mode]")];
const out = (name) => section.querySelector(`[data-out="${name}"]`);
const inside = document.querySelector("#inside");
const reduceMotion = matchMedia("(prefers-reduced-motion: reduce)").matches;

// ---------- The visitor's browser ----------

const browser = (() => {
  const ua = navigator.userAgent;
  const version = (pattern) => ua.match(pattern)?.[1] ?? "";
  const ios = /iPhone|iPad|iPod/.test(ua);
  let name = "This browser";
  let number = "";
  if (/Edg(A|iOS)?\//.test(ua)) { name = "Edge"; number = version(/Edg(?:A|iOS)?\/(\d+)/); }
  else if (/OPR\//.test(ua)) { name = "Opera"; number = version(/OPR\/(\d+)/); }
  else if (/Firefox\/|FxiOS\//.test(ua)) { name = "Firefox"; number = version(/(?:Firefox|FxiOS)\/(\d+)/); }
  else if (/Chrome\/|CriOS\//.test(ua)) { name = "Chrome"; number = version(/(?:Chrome|CriOS)\/(\d+)/); }
  else if (/Safari\//.test(ua)) { name = "Safari"; number = version(/Version\/(\d+(?:\.\d+)?)/); }
  // Every iOS browser draws with WebKit.
  const engine = ios || name === "Safari" ? "WebKit"
    : name === "Firefox" ? "Gecko"
    : name === "This browser" ? "" : "Blink";
  return { label: number ? `${name} ${number}` : name, engine };
})();

section.querySelector("[data-browser]").textContent = browser.label;
section.querySelector("[data-browser-engine]").textContent = browser.engine;
frame.title = `Sample page, drawn by ${browser.label}`;

// The iframe gets the same three fonts the Starling module carries.
const fontFace = (family, file, weight) =>
  `@font-face{font-family:"${family}";src:url("${new URL(`../fonts/${file}`, import.meta.url)}") format("truetype");font-weight:${weight};}`;
const prelude = "<style>"
  + fontFace("Geist", "Geist-Variable.ttf", "100 900")
  + fontFace("Geist Mono", "GeistMono-Variable.ttf", "100 900")
  + fontFace("Open Sans", "OpenSans-Regular.ttf", "400")
  + "html{scrollbar-width:none}html::-webkit-scrollbar{display:none}</style>";

const withPrelude = (html) => {
  const doctype = html.match(/^\s*<!doctype[^>]*>/i);
  return doctype ? doctype[0] + prelude + html.slice(doctype[0].length) : prelude + html;
};

let html = samples.ticket;
let scrollY = 0;
let frameTimer = 0;

const scrollFrame = () => frame.contentWindow?.scrollTo(0, scrollY);
frame.addEventListener("load", scrollFrame);

const updateFrame = (delay) => {
  clearTimeout(frameTimer);
  frameTimer = setTimeout(() => { frame.srcdoc = withPrelude(html); }, delay);
};

// ---------- Starling ----------

let engine = null;
let documentHeight = 0;
let layoutStale = true;
let queued = false;
let frames = 0;
let revealed = false;

const ms = (value) => value < 1000 ? `${value.toFixed(1)} ms` : `${(value / 1000).toFixed(2)} s`;
const mb = (bytes) => `${(bytes / 1e6).toFixed(1)} MB`;

const fail = (reason) => {
  engine = null;
  section.dataset.engine = "failed";
  status.textContent = `Starling stopped: ${reason?.message ?? reason}`;
  status.hidden = false;
};

const tick = section.querySelector(".tick");

const draw = () => {
  queued = false;
  const width = canvas.clientWidth;
  const height = canvas.clientHeight;
  if (engine === null || width === 0 || height === 0) {
    return;
  }

  try {
    if (claim(me) || layoutStale) {
      const start = performance.now();
      documentHeight = engine.load(html, width, height);
      out("load").textContent = ms(performance.now() - start);
      layoutStale = false;
    }

    const visibleY = Math.min(Math.max(0, scrollY), Math.max(0, documentHeight - height));
    const start = performance.now();
    const rgba = engine.paint(visibleY, Math.min(window.devicePixelRatio || 1, 2));
    const paintTime = performance.now() - start;
    const pixelWidth = engine.pixelWidth();
    const pixelHeight = engine.pixelHeight();
    if (canvas.width !== pixelWidth || canvas.height !== pixelHeight) {
      canvas.width = pixelWidth;
      canvas.height = pixelHeight;
    }
    context.putImageData(new ImageData(new Uint8ClampedArray(rgba), pixelWidth, pixelHeight), 0, 0);

    frames += 1;
    out("paint").textContent = ms(paintTime);
    out("bitmap").textContent = `${pixelWidth} × ${pixelHeight}`;
    out("bytes").textContent = mb(rgba.length);
    out("frames").textContent = String(frames);
    out("height").textContent = `${Math.round(documentHeight)} px`;
    status.hidden = true;
    section.dataset.engine = "running";
    inside?.classList.add("ran-live");
    tick.classList.remove("on");
    void tick.offsetWidth;
    tick.classList.add("on");

    if (!revealed) {
      revealed = true;
      sweep();
    }
  } catch (error) {
    fail(error);
  }
};

const schedule = () => {
  if (!queued) {
    queued = true;
    requestAnimationFrame(draw);
  }
};

const relayout = () => {
  layoutStale = true;
  schedule();
};

new ResizeObserver(relayout).observe(canvas);

const start = async () => {
  section.dataset.engine = "loading";
  try {
    const opened = await openEngine();
    out("start").textContent = ms(startMs);
    const module = performance.getEntriesByType("resource").find((entry) => entry.name.endsWith("/StarlingDemo.wasm"));
    if (module?.decodedBodySize) {
      out("module").textContent = mb(module.decodedBodySize);
    }
    opened.failure.then(fail);
    engine = opened;
    relayout();
  } catch (error) {
    fail(error);
  }
};

// The hero frame has already asked for the module, so this section starts with the page.
start();

// ---------- Divider ----------

let split = 50;
const setSplit = (value) => {
  split = Math.min(100, Math.max(0, value));
  stage.style.setProperty("--split", `${split}%`);
  handle.setAttribute("aria-valuenow", String(Math.round(split)));
};

let sweepFrame = 0;
// After the first paint, the divider crosses the stage once, so the two
// drawings trade places in front of the visitor.
const sweep = () => {
  if (reduceMotion || stage.dataset.mode !== "wipe") {
    return;
  }
  const keys = [50, 8, 92, 50];
  const segment = 700;
  const began = performance.now();
  const ease = (t) => (1 - Math.cos(Math.PI * t)) / 2;
  const step = (now) => {
    const t = (now - began) / segment;
    const index = Math.floor(t);
    if (index >= keys.length - 1) {
      setSplit(keys[keys.length - 1]);
      return;
    }
    setSplit(keys[index] + (keys[index + 1] - keys[index]) * ease(t - index));
    sweepFrame = requestAnimationFrame(step);
  };
  const run = () => { sweepFrame = requestAnimationFrame(step); };
  // Wait until the stage is in view, so the motion is seen.
  const seen = new IntersectionObserver((entries) => {
    if (entries.some((entry) => entry.intersectionRatio >= 0.6)) {
      seen.disconnect();
      setTimeout(run, 300);
    }
  }, { threshold: [0.6] });
  seen.observe(stage);
};

const splitAt = (clientX) => {
  const rect = stage.getBoundingClientRect();
  setSplit(((clientX - rect.left) / rect.width) * 100);
};

let dragging = null;
stage.addEventListener("pointerdown", (event) => {
  const onHandle = handle.contains(event.target);
  if (stage.dataset.mode !== "wipe" || (event.pointerType !== "mouse" && !onHandle)) {
    return;
  }
  cancelAnimationFrame(sweepFrame);
  dragging = event.pointerId;
  stage.classList.add("dragging");
  try {
    stage.setPointerCapture(event.pointerId);
  } catch {
    // A pointer that is no longer active cannot be captured; the drag still follows it.
  }
  splitAt(event.clientX);
  event.preventDefault();
});
stage.addEventListener("pointermove", (event) => {
  if (event.pointerId === dragging) {
    splitAt(event.clientX);
  }
});
const release = (event) => {
  if (event.pointerId === dragging) {
    dragging = null;
    stage.classList.remove("dragging");
  }
};
stage.addEventListener("pointerup", release);
stage.addEventListener("pointercancel", release);

handle.addEventListener("keydown", (event) => {
  const steps = { ArrowLeft: -5, ArrowRight: 5, Home: -100, End: 100 };
  if (event.key in steps) {
    cancelAnimationFrame(sweepFrame);
    setSplit(split + steps[event.key]);
    event.preventDefault();
  }
});

// ---------- Scroll both drawings together ----------

stage.addEventListener("wheel", (event) => {
  const frameHeight = frame.contentDocument?.documentElement.scrollHeight ?? 0;
  const limit = Math.max(documentHeight, frameHeight) - canvas.clientHeight;
  const next = Math.min(Math.max(0, scrollY + event.deltaY), Math.max(0, limit));
  if (next !== scrollY) {
    event.preventDefault();
    scrollY = next;
    scrollFrame();
    schedule();
  }
}, { passive: false });

// ---------- Controls ----------

const press = (buttons, active) => {
  for (const button of buttons) {
    button.setAttribute("aria-pressed", String(button === active));
  }
};

const show = (next) => {
  html = next;
  scrollY = 0;
  updateFrame(0);
  relayout();
};

for (const button of sampleButtons) {
  button.addEventListener("click", () => {
    press(sampleButtons, button);
    source.value = samples[button.dataset.sample];
    show(source.value);
  });
}

for (const button of modeButtons) {
  button.addEventListener("click", () => {
    press(modeButtons, button);
    cancelAnimationFrame(sweepFrame);
    stage.dataset.mode = button.dataset.mode;
  });
}

editToggle.addEventListener("click", () => {
  const open = editToggle.getAttribute("aria-expanded") !== "true";
  editToggle.setAttribute("aria-expanded", String(open));
  editor.hidden = !open;
  if (open) {
    source.focus({ preventScroll: true });
  }
});

source.value = html;
source.addEventListener("input", () => {
  press(sampleButtons, null);
  html = source.value;
  updateFrame(150);
  relayout();
});

updateFrame(0);
