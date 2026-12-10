// Shows the latest version of the Starling tool on NuGet in the hero line.

const feed = "https://api.nuget.org/v3-flatcontainer/starling/index.json";
const key = "starling-nuget-version";
const maxAge = 15 * 60 * 1000;
const slot = document.querySelector(".version");
const link = slot?.querySelector("a");

const show = (version) => {
  link.textContent = `v${version}`;
  slot.hidden = false;
};

// Storage can be blocked. The page then asks NuGet on each load.
const cached = () => {
  try {
    const { version, at } = JSON.parse(localStorage.getItem(key));
    return Date.now() - at < maxAge ? version : null;
  } catch {
    return null;
  }
};

const latest = async () => {
  const response = await fetch(feed);
  if (!response.ok) {
    return null;
  }
  const { versions } = await response.json();
  const stable = versions.filter((version) => /^\d+\.\d+\.\d+$/.test(version));
  return stable.at(-1) ?? null;
};

if (slot && link) {
  const version = cached();
  if (version) {
    show(version);
  } else {
    latest().then((found) => {
      if (!found) {
        return;
      }
      show(found);
      try {
        localStorage.setItem(key, JSON.stringify({ version: found, at: Date.now() }));
      } catch {
        // The version still shows; the next load asks again.
      }
    }, () => {});
  }
}
