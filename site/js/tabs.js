// Tabs follow the WAI-ARIA Authoring Practices tabs pattern with automatic activation.
// Panels stay visible until this runs, so the page still reads without scripts.
(() => {
  const list = document.querySelector('[role="tablist"]');
  if (!list) return;
  const tabs = [...list.querySelectorAll('[role="tab"]')];
  const panelOf = (tab) => document.getElementById(tab.getAttribute("aria-controls"));

  const select = (tab, focus) => {
    for (const t of tabs) {
      const on = t === tab;
      t.setAttribute("aria-selected", String(on));
      t.tabIndex = on ? 0 : -1;
      panelOf(t).hidden = !on;
    }
    if (focus) tab.focus();
  };

  // A link to a panel, or to anything inside one, opens that panel's tab.
  const fromHash = () => {
    const id = decodeURIComponent(location.hash.slice(1));
    const target = id && document.getElementById(id);
    const tab = target && tabs.find((t) => panelOf(t).contains(target));
    select(tab || tabs.find((t) => t.getAttribute("aria-selected") === "true") || tabs[0], false);
    if (tab && target !== panelOf(tab)) target.scrollIntoView();
  };

  list.addEventListener("click", (e) => {
    const tab = e.target.closest('[role="tab"]');
    if (!tab) return;
    select(tab, false);
    history.replaceState(null, "", "#" + panelOf(tab).id);
  });

  list.addEventListener("keydown", (e) => {
    const i = tabs.indexOf(document.activeElement);
    if (i < 0) return;
    const next = { ArrowRight: i + 1, ArrowLeft: i - 1, Home: 0, End: tabs.length - 1 }[e.key];
    if (next === undefined) return;
    e.preventDefault();
    const tab = tabs[(next + tabs.length) % tabs.length];
    select(tab, true);
    history.replaceState(null, "", "#" + panelOf(tab).id);
  });

  window.addEventListener("hashchange", fromHash);
  fromHash();
})();
