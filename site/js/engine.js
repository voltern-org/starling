// One Starling module for the whole page. It holds one document at a time, so a
// frame claims it before it paints and loads its document again after another
// frame has had it.
let opening = null;
let owner = null;

/** Milliseconds from the first request for the module until it could draw; null until then. */
export let startMs = null;

export const openEngine = () => {
  opening ??= (async () => {
    const began = performance.now();
    const { open } = await import("../engine/StarlingDemo.mjs");
    const engine = await open();
    startMs = performance.now() - began;
    return engine;
  })();
  return opening;
};

/** Makes `key` the frame whose document the module holds. True when it held another frame's. */
export const claim = (key) => {
  const changed = owner !== key;
  owner = key;
  return changed;
};
