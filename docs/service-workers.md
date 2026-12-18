# Service workers

Starling registers, installs and activates service workers, and runs their scripts on worker threads. An active service worker controls the pages in its scope and answers their `fetch()` calls, so a page can read cached responses while the network is down. Starling follows the [Service Workers Nightly](https://w3c.github.io/ServiceWorker/) draft.

## Register a service worker

`navigator.serviceWorker` exists only in a secure context, such as an `https:` page or a loopback `http:` page. Dedicated workers and service workers also have this container. A service worker can read its registration through the container, but its `controller` stays `null` and `clients.matchAll()` does not list it.

`register(scriptURL, { scope, type, updateViaCache })` queues a register job and returns its promise. Each host runs register, update and unregister jobs one at a time in submission order.

| Check | Result when it fails |
|---|---|
| The script and scope URLs are `http:` or `https:`, without an escaped `/` or `\` in the path | `TypeError` |
| The script and the scope are same-origin with the page, and the script origin is potentially trustworthy | `SecurityError` |
| The script response is ok and arrives without a redirect | `TypeError` |
| The response has a JavaScript MIME type | `SecurityError` |
| The scope is inside the script's directory, or inside the path that `Service-Worker-Allowed` names | `SecurityError` |
| The script runs without an exception. For a module worker, every static import also loads, parses and runs. | `TypeError` |

The script request carries `Service-Worker: script` and follows the page's `worker-src` policy. A failed first registration is removed. `getRegistration(clientURL)` returns the registration with the longest scope that is a prefix of the URL. `getRegistrations()` returns every registration of the page's storage key.

## Lifecycle

A registration's workers move through `parsed`, `installing`, `installed`, `activating` and `activated`. Each change is a task in every window and service worker that holds the objects: it updates `installing`, `waiting`, `active` and `state`, then fires `statechange`. A new worker also fires `updatefound` at the registration.

- **Install.** The worker receives an `InstallEvent`. If a promise passed to `waitUntil()` rejects, the worker becomes `redundant`. A first registration is then removed.
- **Activate.** A waiting worker activates when no page or dedicated worker uses the active worker, or at once after `skipWaiting()`. It then takes over the pages of the previous worker, which stops and becomes `redundant`. The `activate` event can extend its lifetime with `waitUntil()`.
- **Ready.** `navigator.serviceWorker.ready` resolves with the registration that matches the page once it has an active worker.
- **Update.** After a navigation in scope that the active worker handles, a soft update runs the same check with no page promise. A soft update also follows any other request that the worker handles when its last successful check is more than 24 hours old, by the clock of the page's HTTP client. `registration.update()` and a repeated `register()` fetch the script again, and every script the worker stored from `importScripts()` or a module import. When all are identical, the current worker stays. Otherwise a new worker installs, and an import that no longer loads makes that install fail.
- **Update requests and `updateViaCache`.** Worker script downloads use the transport directly, outside the [page HTTP cache](page-session.md#reuse-http-responses-across-navigations). The registration's `updateViaCache` and its staleness choose which requests carry `Cache-Control: max-age=0`. "Imports" are the `importScripts()` and static module imports that a new worker fetches while it installs, and the stored imports that an update check compares:

  | `updateViaCache` | Main script | Imports |
  |---|---|---|
  | `imports` (default) | `max-age=0` | No header |
  | `all` | No header | No header |
  | `none` | `max-age=0` | `max-age=0` |
  | Any, more than 24 hours after the last check | `max-age=0` | `max-age=0` |
- **Unregister.** `unregister()` removes the registration and resolves `true`, or `false` when the registration was already gone. Its workers become `redundant` once no page or dedicated worker uses the active worker.

## Control and fetch interception

A page is controlled from creation when a registration matches its URL and has an active worker. `clients.claim()` in an active worker controls the matching pages of its storage key now. Each change of controller updates `navigator.serviceWorker.controller` and fires `controllerchange`.

`InstallEvent.addRoutes()` registers one rule or a sequence of rules. Starling checks the rules in order before starting the worker or a navigation preload. A condition can combine `urlPattern`, `requestMethod`, `requestDestination`, `requestMode` and `runningStatus`. Use `or` or `not` alone to combine or negate conditions. An invalid batch rejects with `TypeError` and adds no rules.

`urlPattern` accepts a string or a [URLPatternInit dictionary](https://urlpattern.spec.whatwg.org/#dictdef-urlpatterninit). A relative pattern such as `items/:id` matches one segment under `items/` in the worker script's directory. The dictionary can override that base with an absolute `baseURL`. Service Workers prohibits custom regular expression groups.

| First matching source | Result |
|---|---|
| `network` | Fetch directly from the network. |
| `cache` or `{ cacheName }` | Search all caches in creation order or just the named cache. A miss goes to the network. |
| `race-network-and-fetch-handler` | For `GET`, race the handler against the network without a navigation preload. Only a 2xx network response can win before the handler settles. If the handler falls back, use the same network request. Other methods use the handler alone. |
| `fetch-event` or no match | Use the normal fetch event path below. |

Starling records whether a fetch listener exists when the worker script first finishes evaluation. Without a listener at that point, `fetch-event` and race rules reject. Unmatched requests then go to the network without starting the worker or a preload.

A controlled page's requests to `http:` or `https:` URLs fire a `FetchEvent` at the controller: `fetch()`, `XMLHttpRequest`, `sendBeacon()`, `EventSource`, and the images, scripts, module scripts, style sheets and fonts of the page and its frames. The worker starts first if it is stopped, and the event waits until the worker is `activated`.

A top-level or frame navigation fires a `FetchEvent` at the active worker of the registration whose scope matches the new URL. The engine can start the worker before it opens a window. It keeps the worker and its update alive between the outgoing and incoming documents.

A dedicated worker's script request goes to the active worker of the registration whose scope matches the script URL. That service worker then controls the dedicated worker: its `fetch()`, `XMLHttpRequest`, `EventSource`, `importScripts()` and module imports fire `FetchEvent`s with the dedicated worker's own `clientId`. A `blob:` worker keeps the controller of the page that creates it.

A dedicated worker of a secure page has its own `navigator.serviceWorker`. Its `controller` is the worker's controller, and `clients.claim()` and the activation of a new worker change it and fire `controllerchange` there. `register()`, `getRegistration()`, `getRegistrations()` and `ready` work as in a page, with the worker's URL as the client URL. `Client.postMessage()` to the worker's `Client` fires `message` at that container. The queue opens once the worker's script has run, or earlier when the worker sets `onmessage` or calls `startMessages()`. A message from the worker's `controller.postMessage()` has the worker's `Client` as `source`.

`registration.navigationPreload` turns navigation preload on and off and sets its header value, which is `true` by default. `enable()`, `disable()` and `setHeaderValue()` reject with `InvalidStateError` while the registration has no active worker.

When preload is on, Starling starts a copy of the `GET` navigation before starting the worker. The copy keeps the navigation's destination, credentials and policies. It bypasses service workers and adds `Service-Worker-Navigation-Preload`. `FetchEvent.preloadResponse` resolves with the network response, including an opaque redirect for a redirect. A network error rejects it with `TypeError`. Without a preload it resolves with `undefined`.

| Handler action | What `fetch()` gets |
|---|---|
| No `respondWith()` call | The network response |
| `respondWith()` with a `Response` | The response headers, then the body as its chunks arrive. Integrity checks require the whole body first. |
| `preventDefault()` without `respondWith()`, a rejected promise, or a value that is not a `Response` | `TypeError` |
| `Response.error()`, an opaque response to a request that is not `no-cors`, an opaque redirect without `redirect: 'manual'`, or a redirected response without `redirect: 'follow'` | `TypeError` |
| An opaque response that the `Cross-Origin-Resource-Policy` header blocks for the page | `TypeError` |

`FetchEvent.request.destination` names what the request is for, such as `image`, `script`, `style`, `font`, `document`, `iframe`, `worker`, or the empty string for `fetch()` and `XMLHttpRequest`. A navigation's or worker script's `FetchEvent` has an empty `clientId` and a `resultingClientId` that names the window or worker it creates. That client takes the id, so `clients.get(resultingClientId)` finds it once it exists.

For a navigation, `replacesClientId` names the outgoing window in the tab or frame. It is empty when there is no previous client and for requests other than navigations.

Worker redirects follow the [Fetch Standard, §§4.4–4.5](https://fetch.spec.whatwg.org/#http-fetch). With `redirect: 'follow'`, the worker can intercept the target of its own redirect. Once the request goes to the network, further redirects bypass the worker. With `redirect: 'error'`, `fetch()` rejects with `TypeError`. With `redirect: 'manual'`, it returns an opaque redirect.

A response without a URL takes the request URL after redirect processing. Images, scripts and documents resolve relative URLs against the response URL. A script or style sheet response also passes the `X-Content-Type-Options: nosniff` check, and a request with integrity metadata rejects an opaque or mismatched response. `respondWith(caches.match(request))` gives the page the stored response, including an opaque one, without a network request.

## Clients and messages

`self.clients` lists the pages of the worker's storage key as `WindowClient` objects, and their running dedicated workers as `Client` objects of type `worker` and frame type `none`. `get(id)` and `matchAll({ includeUncontrolled, type })` resolve with them. `matchAll()` lists window clients unless `type` is `worker` or `all`. `FetchEvent.clientId` is the id of the page that called `fetch()`. `Client.postMessage()` queues a `message` event at the client's `navigator.serviceWorker`, with the sending worker's `ServiceWorker` object as `source`. The queue opens after `DOMContentLoaded`, or earlier if the page sets `onmessage` or calls `startMessages()`.

A page's `ServiceWorker.postMessage()` fires an `ExtendableMessageEvent` at the worker global. Its `source` is the page's `WindowClient`, and its `origin` is the page origin.

Each `WindowClient` reports the window's `visibilityState` and `focused` state when Starling creates the client object. Call `clients.get(id)` for a new snapshot. `ancestorOrigins` lists the containing frames' origins nearest first. A top-level window has an empty list.

`WindowClient.navigate(url)` navigates a controlled page or frame. It resolves relative URLs against the worker script. The promise returns the new window client for a same-origin document in the same storage partition, even outside the worker's scope. It returns `null` for another origin or a document without a service worker container. An inactive or uncontrolled client, an unsupported URL, or a host refusal gives `TypeError`. Starling currently supports HTTP and HTTPS targets only.

## Service worker global scope

Each running service worker has its own thread and JavaScript runtime. The global is a `ServiceWorkerGlobalScope` with `registration`, `serviceWorker`, `skipWaiting()`, the `oninstall`, `onactivate`, `onfetch`, `onmessage` and `onmessageerror` handlers, and the APIs listed in [Workers](page-session.md#workers) except `XMLHttpRequest` and `navigator.serviceWorker`. Its `caches` is the [Cache Storage](cache-storage.md) of the registration's storage key, which the pages of that origin share. It has no DOM.

`importScripts()` fetches and stores each script while the worker is `parsed` or `installing`. Later calls run only stored scripts and throw `NetworkError` for any other URL. A worker that starts again reuses the stored scripts.

A worker registered with `type: 'module'` runs its script as a module. Its static imports are fetched as module scripts while it installs and are stored with the worker, and a worker that starts again loads them only from there. `importScripts()` throws `TypeError`. In every service worker, `import()` rejects with `TypeError`.

`ServiceWorker.postMessage()` starts the worker if it is stopped and fires `message` at its global. A service worker's `console` lines go to every page console of the host.

When the host's last page closes outside a navigation, a waiting update can run its `activate` handler. Starling waits up to five seconds for activation, including `waitUntil()` promises, before it stops the worker threads. A later page starts the active worker again when it needs it.

## A host can keep registrations on disk

- Set `StarlingEngine.ServiceWorkerPersistence`, `RenderOptions.ServiceWorkerPersistence` for a `PageSession`, or `BrowserSession.ServiceWorkerPersistence` to `ServiceWorkerPersistence.Directory(path)`. Set [`CachePersistence`](cache-storage.md#a-host-can-keep-caches-on-disk) as well, so the worker's caches survive with it.
- The registry writes every registration whose active worker is activated: its scope, `updateViaCache`, navigation preload state, last update check time, router rules, whether the worker handles fetch, script URL and type, script source, CSP policies, every `importScripts()` script and a module worker's static imports. It writes again after each activation, registration, removal, update check and navigation preload change. A write goes through a temporary file. A failed write keeps the old file, and the registry keeps working in memory.
- A later engine with the same path starts with those registrations, each with an activated worker. Installing and waiting workers are not kept. An entry whose storage key does not match its scope is skipped.
- A navigation into a saved scope goes to the saved worker before any page of the engine is open. The worker then starts with the engine's HTTP client and caches, so a page whose worker answers from Cache Storage loads with no network.
- A worker started this way stops 30 seconds after its navigation's fetch ends if no window has become its client, for example when the navigation fails or the worker answers with an error. Disposing the `PageSession` or `BrowserSession` stops it at once.
- Only one engine at a time may use a directory. Nothing enforces this.

## Gaps

- Starling has no shared workers and no nested dedicated workers, so neither is controlled.
- `clients.openWindow()` and `WindowClient.focus()` reject because the worker has no transient activation.
- In a race, a handler's own `fetch(event.request)` starts another request. A dedicated worker script can win from the network only after its bounded download completes. URL patterns that exceed the non-backtracking matcher’s size limit reject.
- A soft update uses no policies of the navigating page.
- By default registrations live in memory for the life of the host engine.
