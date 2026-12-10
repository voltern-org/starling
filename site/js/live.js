import { pages } from "./pages.js";
import { openEngine, claim } from "./engine.js";

const article = document.querySelector("#tab");
const win = article.querySelector(".sw");
const tabList = win.querySelector(".sw-tabs");
const reload = win.querySelector(".sw-reload");
const view = win.querySelector(".sw-view");
const viewport = win.querySelector(".sw-viewport");
const canvas = win.querySelector(".sw-canvas");
const widthTag = win.querySelector(".sw-width");
const status = win.querySelector(".sw-status");
const meter = Object.fromEntries([...win.querySelectorAll("[data-m]")].map((dd) => [dd.dataset.m, dd]));
const widthGroup = article.querySelector(".sw-widths");
const editToggle = article.querySelector(".sw-edit");
const sourcePanel = article.querySelector(".sw-source");
const source = article.querySelector("#sw-html");
const indexState = document.querySelector(".ui-live .ui-state");
const context = canvas.getContext("2d");
const me = Symbol("tab");

const sources = new Map(pages.map((page) => [page.id, page.html]));
let current = pages[0].id;
let engine = null;
let documentHeight = 0;
let scrollY = 0;
let layoutStale = true;
let frameQueued = false;
let frames = 0;

const setState = (state, text) => {
  win.dataset.state = state;
  indexState.dataset.state = state;
  indexState.textContent = text;
};

const show = (name, value) => {
  const dd = meter[name];
  if (dd.textContent === value) return;
  dd.textContent = value;
  dd.classList.remove("tick");
  void dd.offsetWidth;
  dd.classList.add("tick");
};

const fail = (reason) => {
  engine = null;
  reload.disabled = true;
  setState("stopped", "stopped");
  status.textContent = `Starling stopped: ${reason?.message ?? reason}`;
  status.hidden = false;
};

const draw = () => {
  frameQueued = false;
  const width = Math.round(canvas.clientWidth);
  const height = Math.round(canvas.clientHeight);
  if (engine === null || width === 0 || height === 0) return;

  try {
    if (claim(me) || layoutStale) {
      const start = performance.now();
      documentHeight = engine.load(sources.get(current), width, height);
      show("load", `${(performance.now() - start).toFixed(1)} ms`);
      layoutStale = false;
    }

    scrollY = Math.min(Math.max(0, scrollY), Math.max(0, documentHeight - height));
    const scale = Math.min(window.devicePixelRatio || 1, 2);
    const start = performance.now();
    const rgba = engine.paint(scrollY, scale);
    const paintMs = performance.now() - start;
    const pixelWidth = engine.pixelWidth();
    const pixelHeight = engine.pixelHeight();
    if (canvas.width !== pixelWidth || canvas.height !== pixelHeight) {
      canvas.width = pixelWidth;
      canvas.height = pixelHeight;
    }
    context.putImageData(new ImageData(new Uint8ClampedArray(rgba), pixelWidth, pixelHeight), 0, 0);

    frames += 1;
    show("paint", `${paintMs.toFixed(1)} ms`);
    show("viewport", `${width}×${height} @${scale}x`);
    show("document", `${Math.round(documentHeight)} px`);
    meter.frames.textContent = String(frames);
    status.hidden = true;
    setState("live", `paint ${paintMs.toFixed(1)} ms`);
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

const relayout = () => {
  layoutStale = true;
  schedule();
};

// Pages

const tabs = pages.map((page) => {
  const tab = document.createElement("button");
  tab.type = "button";
  tab.role = "tab";
  tab.textContent = page.label;
  tab.dataset.page = page.id;
  tabList.append(tab);
  return tab;
});

const selectPage = (id, focus) => {
  current = id;
  for (const tab of tabs) {
    const on = tab.dataset.page === id;
    tab.setAttribute("aria-selected", String(on));
    tab.tabIndex = on ? 0 : -1;
    if (on && focus) tab.focus();
  }
  source.value = sources.get(id);
  scrollY = 0;
  relayout();
};

tabList.addEventListener("click", (event) => {
  const tab = event.target.closest('[role="tab"]');
  if (tab) selectPage(tab.dataset.page, false);
});

tabList.addEventListener("keydown", (event) => {
  const i = tabs.indexOf(document.activeElement);
  const next = { ArrowRight: i + 1, ArrowLeft: i - 1, Home: 0, End: tabs.length - 1 }[event.key];
  if (i < 0 || next === undefined) return;
  event.preventDefault();
  selectPage(tabs[(next + tabs.length) % tabs.length].dataset.page, true);
});

reload.addEventListener("click", relayout);

// Viewport width

const presets = [320, 480, 640];
let widthChoice = "fit";
const widthButtons = [];

const applyWidth = () => {
  const available = view.clientWidth;
  const fixed = widthChoice !== "fit" && widthChoice < available;
  viewport.style.width = fixed ? `${widthChoice}px` : "100%";
  view.classList.toggle("narrow", fixed);
  for (const button of widthButtons) {
    const value = button.dataset.width === "fit" ? "fit" : Number(button.dataset.width);
    button.hidden = value !== "fit" && value >= available - 24;
    button.setAttribute("aria-pressed", String(value === widthChoice));
  }
};

for (const value of [...presets, "fit"]) {
  const button = document.createElement("button");
  button.type = "button";
  button.dataset.width = String(value);
  button.textContent = value === "fit" ? "Fit" : String(value);
  widthButtons.push(button);
  widthGroup.append(button);
}

let widthTagTimer = 0;
widthGroup.addEventListener("click", (event) => {
  const button = event.target.closest("button");
  if (!button) return;
  widthChoice = button.dataset.width === "fit" ? "fit" : Number(button.dataset.width);
  applyWidth();
});

new ResizeObserver(applyWidth).observe(view);
new ResizeObserver(() => {
  widthTag.textContent = `${Math.round(canvas.clientWidth)} px`;
  widthTag.classList.add("show");
  clearTimeout(widthTagTimer);
  widthTagTimer = setTimeout(() => widthTag.classList.remove("show"), 1200);
  relayout();
}).observe(canvas);

// Editing

editToggle.addEventListener("click", () => {
  const open = editToggle.getAttribute("aria-expanded") !== "true";
  editToggle.setAttribute("aria-expanded", String(open));
  sourcePanel.hidden = !open;
  if (open) source.focus({ preventScroll: true });
});

source.addEventListener("input", () => {
  sources.set(current, source.value);
  const page = pages.find((p) => p.id === current);
  tabs.find((t) => t.dataset.page === current).classList.toggle("edited", source.value !== page.html);
  relayout();
});

// Scrolling: the wheel scrolls Starling's page until it reaches an end, then the site.

const scrollBy = (event, delta) => {
  const next = Math.min(Math.max(0, scrollY + delta), Math.max(0, documentHeight - canvas.clientHeight));
  if (next === scrollY) return;
  if (event.cancelable) event.preventDefault();
  scrollY = next;
  schedule();
};

canvas.addEventListener("wheel", (event) => scrollBy(event, event.deltaY), { passive: false });

let touchY = null;
canvas.addEventListener("touchstart", (event) => { touchY = event.touches[0].clientY; }, { passive: true });
canvas.addEventListener("touchmove", (event) => {
  if (touchY === null || event.touches.length !== 1) return;
  const y = event.touches[0].clientY;
  scrollBy(event, touchY - y);
  touchY = y;
}, { passive: false });
canvas.addEventListener("touchend", () => { touchY = null; });

selectPage(current, false);

// The hero frame has already asked for the module, so this use starts with the page.

const start = async () => {
  setState("loading", "loading");
  status.textContent = "Loading Starling";
  try {
    engine = await openEngine();
    engine.failure.then(fail);
    reload.disabled = false;
    relayout();
  } catch (error) {
    fail(error);
  }
};
start();
