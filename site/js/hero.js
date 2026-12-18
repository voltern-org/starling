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
// The pages this frame shows, counting the outer one; the innermost page shows an empty frame.
const LEVELS = 3;
// Marks this frame's canvas in the drawn copy so the engine can say where it put it.
const FRAME_ID = "starling-hero-frame";

let engine = null;
let sheets = [];
let chosenWidth = null;
let documentHeight = 0;
let scrollY = 0;
let layoutStale = true;
let frameQueued = false;
let paints = 0;
// Where each page on the canvas draws its frame, outermost first, as fractions of the
// image that holds it. One entry per page, so its length is the nesting depth.
let frames = [];
// The drawn copy's frame from the last load, in CSS pixels, and the frames inside it.
let frameBox = null;
let innerFrames = [];
// Loads in a row at the current canvas size, and the timer for the next one.
let steadyLoads = 0;
let settle = 0;

// The part of an image that `b` names inside the part `a` names.
const compose = (a, b) => ({ x: a.x + b.x * a.w, y: a.y + b.y * a.h, w: a.w * b.w, h: a.h * b.h });

// Makes a part of an image transparent, so it shows as an empty frame.
const clear = ({ data, width, height }, r) => {
  const left = Math.max(0, Math.floor(r.x * width));
  const right = Math.min(width, Math.ceil((r.x + r.w) * width));
  const top = Math.max(0, Math.floor(r.y * height));
  const bottom = Math.min(height, Math.ceil((r.y + r.h) * height));
  for (let y = top; y < bottom && left < right; y++) {
    data.fill(0, (y * width + left) * 4, (y * width + right) * 4);
  }
};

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
// This frame's own canvas carries `inner` or stays empty.
const snapshot = (inner) => {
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
    const url = `canvas:${index}`;
    if (live === canvas) {
      node.id = FRAME_ID;
      if (inner === null) {
        return;
      }
      engine.addPixels(url, inner.rgba, inner.width, inner.height);
    } else if (!live || live.width === 0 || live.height === 0) {
      return;
    } else {
      const pixels = live.getContext("2d").getImageData(0, 0, live.width, live.height);
      engine.addPixels(url, new Uint8Array(pixels.data.buffer), live.width, live.height);
    }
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
    const reload = claim(me) || layoutStale;
    let inner = null;
    if (reload) {
      // Each load puts what this frame shows inside the drawn copy of this frame, one
      // page deeper. At LEVELS pages it first clears the innermost page, so the depth stays there.
      innerFrames = [];
      if (frames.length > 0) {
        const pixels = context.getImageData(0, 0, canvas.width, canvas.height);
        if (frames.length >= LEVELS) {
          clear(pixels, frames.slice(0, LEVELS - 1).reduce(compose));
        }
        inner = { rgba: new Uint8Array(pixels.data.buffer), width: canvas.width, height: canvas.height };
        innerFrames = frames.slice(0, LEVELS - 1);
      }
      const markup = snapshot(inner);
      const began = performance.now();
      documentHeight = engine.load(markup, viewportWidth, viewportHeight);
      readout.load.textContent = fmt(performance.now() - began);
      const box = engine.boxRect(FRAME_ID);
      frameBox = box.length === 4 ? box : null;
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
    frames = frameBox === null ? [] : [{
      x: frameBox[0] / viewportWidth,
      y: (frameBox[1] - scrollY) / viewportHeight,
      w: frameBox[2] / viewportWidth,
      h: frameBox[3] / viewportHeight,
    }, ...innerFrames];
    if (reload) {
      // An inner image from a canvas of another size is stretched to fit. Loading again once
      // the size settles redraws every nested page at this size.
      const sameSize = inner !== null && inner.width === pixelWidth && inner.height === pixelHeight;
      steadyLoads = sameSize ? steadyLoads + 1 : 1;
      clearTimeout(settle);
      if (frameBox !== null && steadyLoads < LEVELS) {
        settle = setTimeout(relayout, 400);
      }
    }

    bar.hidden = limit === 0;
    thumb.style.height = `${Math.max(8, (viewportHeight / documentHeight) * 100)}%`;
    thumb.style.top = `${limit === 0 ? 0 : (scrollY / documentHeight) * 100}%`;
    bar.setAttribute("aria-valuemax", String(Math.round(limit)));
    bar.setAttribute("aria-valuenow", String(Math.round(scrollY)));
    status.hidden = true;
    setState("running", "");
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
// The published version arrives after load and changes the header that this frame draws.
new MutationObserver(relayout).observe(document.querySelector(".version"), { childList: true, attributes: true });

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
