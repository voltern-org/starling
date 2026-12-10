// The hero frame: Starling, compiled to WebAssembly, lays out and paints this
// page onto the canvas. The module cannot fetch, so this script hands it the
// page's markup, style sheets, fonts and images.
import { openEngine, claim, startMs } from "./engine.js";

const figure = document.querySelector(".live");
const frame = figure.querySelector(".live-frame");
const stage = figure.querySelector(".live-stage");
const canvas = figure.querySelector("canvas");
const status = figure.querySelector(".live-status");
const state = figure.querySelector(".live-state");
const size = figure.querySelector(".live-size");
const grip = figure.querySelector(".live-grip");
const bar = figure.querySelector(".live-scroll");
const thumb = bar.querySelector("i");
const readout = Object.fromEntries([...figure.querySelectorAll("[data-m]")].map((dd) => [dd.dataset.m, dd]));
const context = canvas.getContext("2d");
const me = Symbol("hero");
const fmt = (ms) => `${ms.toFixed(1)} ms`;

// A wide stage shows the desktop layout in miniature; a phone-sized one shows the phone layout.
const DESKTOP = 1280;
const PHONE = 390;
const MIN_VIEWPORT = 320;

let engine = null;
let sheets = [];
let chosenWidth = null;
let documentHeight = 0;
let scrollY = 0;
let layoutStale = true;
let frameQueued = false;
let paints = 0;
let nested = false;

// A drawn page is its own running state, so the bar names a state only while there is none.
const setState = (name, text) => {
  state.dataset.state = name;
  state.textContent = text;
  state.hidden = text === "";
};

const fail = (reason) => {
  engine = null;
  setState("stopped", "Stopped");
  status.textContent = `${reason?.message ?? reason}`;
  status.hidden = false;
};

const geometry = () => {
  const room = Math.floor(stage.clientWidth);
  const zoom = room / (room >= 480 ? DESKTOP : PHONE);
  const least = Math.ceil(MIN_VIEWPORT * zoom);
  const width = chosenWidth === null ? room : Math.max(least, Math.min(room, chosenWidth));
  return {
    room, zoom, least, width,
    viewportWidth: Math.round(width / zoom),
    viewportHeight: Math.round(canvas.clientHeight / zoom),
  };
};

// The document Starling draws: this page as it is now, with its style sheets
// inline and each canvas carrying its current pixels as a background image.
const snapshot = () => {
  const liveCanvases = [...document.querySelectorAll("canvas")];
  const copy = document.documentElement.cloneNode(true);
  // The Inspect overlay is positioned for this window's layout, not for the drawn viewport's.
  copy.querySelectorAll("script, .inspector").forEach((node) => node.remove());
  copy.querySelectorAll("link[rel='stylesheet']").forEach((link, index) => {
    const style = document.createElement("style");
    style.textContent = sheets[index] ?? "";
    link.replaceWith(style);
  });
  // This frame's width is in this window's pixels; the drawn copy takes the width of its own stage.
  copy.querySelector(".live-frame").style.width = "";
  copy.querySelectorAll("canvas").forEach((node, index) => {
    const live = liveCanvases[index];
    if (!live || live.width === 0 || live.height === 0) {
      return;
    }
    const pixels = live.getContext("2d").getImageData(0, 0, live.width, live.height);
    const url = `canvas:${index}`;
    engine.addPixels(url, new Uint8Array(pixels.data.buffer), live.width, live.height);
    node.style.backgroundImage = `url("${url}")`;
    node.style.backgroundSize = "100% 100%";
  });
  return `<!DOCTYPE html>${copy.outerHTML}`;
};

const draw = () => {
  frameQueued = false;
  const { room, least, width, zoom, viewportWidth, viewportHeight } = geometry();
  frame.style.width = `${width}px`;
  size.textContent = `${viewportWidth} × ${viewportHeight}`;
  grip.setAttribute("aria-valuemin", String(least));
  grip.setAttribute("aria-valuemax", String(room));
  grip.setAttribute("aria-valuenow", String(width));
  if (engine === null || width === 0 || viewportHeight === 0) {
    return;
  }

  try {
    if (claim(me) || layoutStale) {
      const markup = snapshot();
      const began = performance.now();
      documentHeight = engine.load(markup, viewportWidth, viewportHeight);
      readout.load.textContent = fmt(performance.now() - began);
      layoutStale = false;
    }

    const limit = Math.max(0, documentHeight - viewportHeight);
    scrollY = Math.min(Math.max(0, scrollY), limit);
    const began = performance.now();
    const rgba = engine.paint(scrollY, zoom * Math.min(window.devicePixelRatio || 1, 2));
    readout.paint.textContent = fmt(performance.now() - began);
    const pixelWidth = engine.pixelWidth();
    const pixelHeight = engine.pixelHeight();
    if (canvas.width !== pixelWidth || canvas.height !== pixelHeight) {
      canvas.width = pixelWidth;
      canvas.height = pixelHeight;
    }
    context.putImageData(new ImageData(new Uint8ClampedArray(rgba), pixelWidth, pixelHeight), 0, 0);
    readout.start.textContent = fmt(startMs);
    readout.bitmap.textContent = `${pixelWidth} × ${pixelHeight}`;
    readout.paints.textContent = String(++paints);

    bar.hidden = limit === 0;
    thumb.style.height = `${Math.max(8, (viewportHeight / documentHeight) * 100)}%`;
    thumb.style.top = `${limit === 0 ? 0 : (scrollY / documentHeight) * 100}%`;
    bar.setAttribute("aria-valuemax", String(Math.round(limit)));
    bar.setAttribute("aria-valuenow", String(Math.round(scrollY)));
    status.hidden = true;
    setState("running", "");

    // The first frame held an empty frame for itself. One more pass draws this frame inside it.
    if (!nested) {
      nested = true;
      setTimeout(relayout, 400);
    }
  } catch (error) {
    fail(error);
  }
};

const schedule = () => {
  if (!frameQueued) {
    frameQueued = true;
    requestAnimationFrame(draw);
  }
};

function relayout() {
  layoutStale = true;
  schedule();
}

// The first scroll or resize of the frame reveals the links to the other demos.
const next = figure.querySelector(".live-next");
const touched = () => next.classList.add("shown");

// ---------- Viewport width ----------

const setWidth = (width) => {
  touched();
  chosenWidth = Math.round(width);
  relayout();
};

grip.addEventListener("pointerdown", (event) => {
  event.preventDefault();
  grip.setPointerCapture(event.pointerId);
  figure.classList.add("dragging");
  const left = frame.getBoundingClientRect().left;
  const move = (e) => setWidth(e.clientX - left);
  const up = () => {
    figure.classList.remove("dragging");
    grip.removeEventListener("pointermove", move);
    grip.removeEventListener("pointerup", up);
    grip.removeEventListener("pointercancel", up);
  };
  grip.addEventListener("pointermove", move);
  grip.addEventListener("pointerup", up);
  grip.addEventListener("pointercancel", up);
});

grip.addEventListener("keydown", (event) => {
  const { room, least, width } = geometry();
  const next = { ArrowLeft: width - 16, ArrowRight: width + 16, Home: least, End: room }[event.key];
  if (next !== undefined) {
    event.preventDefault();
    setWidth(next);
  }
});

new ResizeObserver(relayout).observe(stage);
// The hero text can change after load, when the published version arrives.
new MutationObserver(relayout).observe(document.querySelector(".hero-copy"), { subtree: true, childList: true, attributes: true });

// ---------- Scrolling the drawn page ----------
// The wheel belongs to the site unless the canvas has focus, so the frame never traps a visitor.

const scrollTo = (next) => {
  const limit = Math.max(0, documentHeight - geometry().viewportHeight);
  const clamped = Math.min(Math.max(0, next), limit);
  if (clamped === scrollY) {
    return false;
  }
  scrollY = clamped;
  touched();
  schedule();
  return true;
};

canvas.addEventListener("wheel", (event) => {
  if (document.activeElement === canvas && scrollTo(scrollY + event.deltaY / geometry().zoom)) {
    event.preventDefault();
  }
}, { passive: false });

canvas.addEventListener("keydown", (event) => {
  const page = geometry().viewportHeight;
  const next = {
    ArrowDown: scrollY + 80, ArrowUp: scrollY - 80,
    PageDown: scrollY + page * 0.9, PageUp: scrollY - page * 0.9, " ": scrollY + page * 0.9,
    Home: 0, End: documentHeight,
  }[event.key];
  if (next !== undefined) {
    event.preventDefault();
    scrollTo(next);
  } else if (event.key === "Escape") {
    canvas.blur();
  }
});

const dragScroll = (target, pixelsPerPagePixel) => {
  target.addEventListener("pointerdown", (event) => {
    if (event.pointerType === "touch" && target === canvas) {
      return;
    }
    target.setPointerCapture(event.pointerId);
    figure.classList.add("panning");
    let lastY = event.clientY;
    const move = (e) => {
      scrollTo(scrollY + (e.clientY - lastY) * pixelsPerPagePixel());
      lastY = e.clientY;
    };
    const up = () => {
      figure.classList.remove("panning");
      target.removeEventListener("pointermove", move);
      target.removeEventListener("pointerup", up);
      target.removeEventListener("pointercancel", up);
    };
    target.addEventListener("pointermove", move);
    target.addEventListener("pointerup", up);
    target.addEventListener("pointercancel", up);
  });
};

// Dragging the page moves it with the pointer; dragging the thumb moves it the other way, faster.
dragScroll(canvas, () => -1 / geometry().zoom);
dragScroll(thumb, () => documentHeight / bar.clientHeight);

// ---------- What the module cannot fetch ----------

const loadSheets = () => Promise.all(
  [...document.querySelectorAll("link[rel='stylesheet']")].map((link) => fetch(link.href).then((response) => response.text())));

const addFonts = () => {
  const faces = [];
  for (const sheet of document.styleSheets) {
    for (const rule of sheet.cssRules) {
      const source = rule instanceof CSSFontFaceRule && /url\(\s*["']?([^"')]+)/.exec(rule.style.getPropertyValue("src"));
      if (source) {
        faces.push({
          family: rule.style.getPropertyValue("font-family").replace(/["']/g, "").trim(),
          weight: rule.style.getPropertyValue("font-weight") || "normal",
          style: rule.style.getPropertyValue("font-style") || "normal",
          url: new URL(source[1], sheet.href ?? document.baseURI),
        });
      }
    }
  }
  return Promise.all(faces.map(async (face) => {
    const file = new Uint8Array(await (await fetch(face.url)).arrayBuffer());
    engine?.addFont(face.family, face.weight, face.style, file);
  }));
};

// The browser decodes raster images and hands Starling the pixels; Starling parses SVG itself.
const addImages = async () => {
  const urls = new Set([...document.images].map((image) => image.getAttribute("src")).filter(Boolean));
  for (const url of urls) {
    try {
      const response = await fetch(new URL(url, document.baseURI));
      if (/svg/.test(response.headers.get("content-type") ?? "") || url.endsWith(".svg")) {
        engine?.addSvg(url, await response.text());
      } else {
        const bitmap = await createImageBitmap(await response.blob());
        const surface = new OffscreenCanvas(bitmap.width, bitmap.height).getContext("2d");
        surface.drawImage(bitmap, 0, 0);
        const pixels = surface.getImageData(0, 0, bitmap.width, bitmap.height);
        engine?.addPixels(url, new Uint8Array(pixels.data.buffer), bitmap.width, bitmap.height);
      }
    } catch {
      // An image that does not load stays undrawn, as it does in any browser.
    }
  }
  relayout();
};

try {
  [engine, sheets] = await Promise.all([openEngine(), loadSheets()]);
  engine.failure.then(fail);
  await addFonts();
  relayout();
  addImages();
} catch (error) {
  fail(error);
}
