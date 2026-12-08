// SPDX-License-Identifier: Apache-2.0
const storageKey = "starling.bookmarks";
const form = document.querySelector("#add");
const title = document.querySelector("#title");
const address = document.querySelector("#address");
const error = document.querySelector("#error");
const list = document.querySelector("#list");
let opened = 0;

function render(plugin) {
  const pairs = plugin.list();
  list.replaceChildren();
  for (let i = 0; i < pairs.length; i += 2) {
    const href = pairs[i + 1];
    const item = document.createElement("li");
    const link = document.createElement("a");
    link.href = href;
    for (const [text, name] of [[pairs[i], "title"], [href, "href"]]) {
      const line = document.createElement("span");
      line.className = name;
      line.textContent = text;
      link.append(line);
    }
    // The host reads the fragment to open the address in the main page. The count makes a repeat click a new address.
    link.addEventListener("click", event => {
      event.preventDefault();
      location.hash = `open=${++opened}:${encodeURIComponent(href)}`;
    });
    const remove = document.createElement("button");
    remove.textContent = "Remove";
    remove.addEventListener("click", () => {
      plugin.remove(href);
      store(plugin);
    });
    item.append(link, remove);
    list.append(item);
  }
}

function store(plugin) {
  localStorage.setItem(storageKey, plugin.save());
  render(plugin);
}

try {
  const { open } = await import("./browser/NetWasmPlugin.mjs");
  const plugin = await open();
  plugin.failure.then(reason => { error.textContent = String(reason); });
  plugin.load(localStorage.getItem(storageKey) ?? "");
  render(plugin);
  form.querySelector("button").disabled = false;
  form.addEventListener("submit", event => {
    event.preventDefault();
    error.textContent = plugin.add(title.value, address.value);
    if (error.textContent === "") {
      title.value = "";
      address.value = "";
      store(plugin);
    }
  });
} catch (reason) {
  error.textContent = String(reason?.stack ?? reason);
}
