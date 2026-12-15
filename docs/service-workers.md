# Service workers

Starling registers, installs and activates service workers, and runs their scripts on worker threads. An active service worker controls the pages in its scope and answers their `fetch()` calls, so a page can read cached responses while the network is down. Starling follows the [Service Workers Nightly](https://w3c.github.io/ServiceWorker/) draft.

## Register a service worker

`navigator.serviceWorker` exists only in a secure context, such as an `https:` page or a loopback `http:` page. `register(scriptURL, { scope, updateViaCache })` queues a register job and returns its promise. Jobs of one host run one at a time.

| Check | Result when it fails |
|---|---|
| The script and scope URLs are `http:` or `https:`, without an escaped `/` or `\` in the path | `TypeError` |
| The script and the scope are same-origin with the page, and the script origin is potentially trustworthy | `SecurityError` |
| `type` is `classic` | `TypeError`. Module service workers are not supported. |
| The script response is ok and arrives without a redirect | `TypeError` |
| The response has a JavaScript MIME type | `SecurityError` |
| The scope is inside the script's directory, or inside the path that `Service-Worker-Allowed` names | `SecurityError` |
| The script runs without an exception | `TypeError` |

The script request carries `Service-Worker: script` and follows the page's `worker-src` policy. A failed first registration is removed. `getRegistration(clientURL)` returns the registration with the longest scope that is a prefix of the URL. `getRegistrations()` returns every registration of the page's storage key.

## Lifecycle

A registration's workers move through `parsed`, `installing`, `installed`, `activating` and `activated`. Each change is a task in every window and service worker that holds the objects: it updates `installing`, `waiting`, `active` and `state`, then fires `statechange`. A new worker also fires `updatefound` at the registration.

- **Install.** The worker receives an `install` `ExtendableEvent`. If a promise passed to `waitUntil()` rejects, the worker becomes `redundant`. A first registration is then removed.
- **Activate.** A waiting worker activates when no page or dedicated worker uses the active worker, or at once after `skipWaiting()`. It then takes over the pages of the previous worker, which stops and becomes `redundant`. The `activate` event can extend its lifetime with `waitUntil()`.
- **Ready.** `navigator.serviceWorker.ready` resolves with the registration that matches the page once it has an active worker.
- **Update.** `registration.update()` and a repeated `register()` fetch the script again. An identical script keeps the current worker. A changed script installs a new one.
- **Unregister.** `unregister()` removes the registration and resolves `true`, or `false` when the registration was already gone. Its workers become `redundant` once no page or dedicated worker uses the active worker.

## Control and fetch interception

A page is controlled from creation when a registration matches its URL and has an active worker. `clients.claim()` in an active worker controls the matching pages of its storage key now. Each change of controller updates `navigator.serviceWorker.controller` and fires `controllerchange`.

A controlled page's requests to `http:` or `https:` URLs fire a `FetchEvent` at the controller: `fetch()`, `XMLHttpRequest`, `sendBeacon()`, `EventSource`, and the images, scripts, module scripts, style sheets and fonts of the page and its frames. The worker starts first if it is stopped, and the event waits until the worker is `activated`.

A top-level or frame navigation fires a `FetchEvent` at the active worker of the registration whose scope matches the new URL, and the document shows the response. The worker must already run or the host must have an open page that can start it. Otherwise the navigation goes to the network.

A dedicated worker's script request goes to the active worker of the registration whose scope matches the script URL. That service worker then controls the dedicated worker: its `fetch()`, `XMLHttpRequest`, `EventSource`, `importScripts()` and module imports fire `FetchEvent`s with the dedicated worker's own `clientId`. A `blob:` worker keeps the controller of the page that creates it.

A dedicated worker of a secure page has its own `navigator.serviceWorker`. Its `controller` is the worker's controller, and `clients.claim()` and the activation of a new worker change it and fire `controllerchange` there. `register()`, `getRegistration()`, `getRegistrations()` and `ready` work as in a page, with the worker's URL as the client URL. `Client.postMessage()` to the worker's `Client` fires `message` at that container. The queue opens once the worker's script has run, or earlier when the worker sets `onmessage` or calls `startMessages()`. A message from the worker's `controller.postMessage()` has the worker's `Client` as `source`.

| Handler action | What `fetch()` gets |
|---|---|
| No `respondWith()` call | The network response |
| `respondWith()` with a `Response` | That response, with its whole body |
| `preventDefault()` without `respondWith()`, a rejected promise, or a value that is not a `Response` | `TypeError` |
| `Response.error()`, an opaque response to a request that is not `no-cors`, an opaque redirect without `redirect: 'manual'`, or a redirected response without `redirect: 'follow'` | `TypeError` |
| An opaque response that the `Cross-Origin-Resource-Policy` header blocks for the page | `TypeError` |

`FetchEvent.request.destination` names what the request is for, such as `image`, `script`, `style`, `font`, `document`, `iframe`, `worker`, or the empty string for `fetch()` and `XMLHttpRequest`. A navigation's or worker script's `FetchEvent` has an empty `clientId` and a `resultingClientId` that names the window or worker it creates. That client takes the id, so `clients.get(resultingClientId)` finds it once it exists.

The checks follow the Fetch Standard "HTTP fetch" step 5. A response without a URL takes the request URL. Images, scripts and documents resolve relative URLs against the response URL. A script or style sheet response also passes the `X-Content-Type-Options: nosniff` check, and a request with integrity metadata rejects an opaque or mismatched response. `respondWith(caches.match(request))` gives the page the stored response, including an opaque one, without a network request.

## Clients and messages

`self.clients` lists the pages of the worker's storage key as `WindowClient` objects, and their running dedicated workers as `Client` objects of type `worker` and frame type `none`. `get(id)` and `matchAll({ includeUncontrolled, type })` resolve with them. `matchAll()` lists window clients unless `type` is `worker` or `all`. `FetchEvent.clientId` is the id of the page that called `fetch()`. `Client.postMessage()` queues a `message` event at the client's `navigator.serviceWorker`, with the sending worker's `ServiceWorker` object as `source`. Messages wait until the page sets `onmessage` or calls `startMessages()`.

A page's `ServiceWorker.postMessage()` fires an `ExtendableMessageEvent` at the worker global. Its `source` is the page's `WindowClient`, and its `origin` is the page origin.

Each `WindowClient` reports the window's `visibilityState` and `focused` state when Starling creates the client object. Call `clients.get(id)` for a new snapshot. `ancestorOrigins` lists the containing frames' origins nearest first. A top-level window has an empty list.

## Service worker global scope

Each running service worker has its own thread and JavaScript runtime. The global is a `ServiceWorkerGlobalScope` with `registration`, `serviceWorker`, `skipWaiting()`, the `oninstall`, `onactivate`, `onfetch`, `onmessage` and `onmessageerror` handlers, and the APIs listed in [Workers](page-session.md#workers) except `XMLHttpRequest` and `navigator.serviceWorker`. Its `caches` is the [Cache Storage](cache-storage.md) of the registration's storage key, which the pages of that origin share. It has no DOM.

`importScripts()` fetches and stores each script while the worker is `parsed` or `installing`. Later calls run only stored scripts and throw `NetworkError` for any other URL. A worker that starts again reuses the stored scripts.

`ServiceWorker.postMessage()` starts the worker if it is stopped and fires `message` at its global. A service worker's `console` lines go to every page console of the host. When the host's last page closes, every service worker thread stops. A later page starts the active worker again when it needs it.

## Gaps

- Starling has no shared workers and no nested dedicated workers, so neither is controlled.
- `clients.openWindow()`, `WindowClient.focus()` and `WindowClient.navigate()` reject. `preloadResponse` resolves `undefined`.
- An element that gets an opaque response from a service worker gets an empty body.
- A `respondWith()` response body is read in full before the page gets it. Streamed bodies are not passed through.
- No `navigationPreload`, router rules, update checks after 24 hours, or soft update on navigation. `updateViaCache` is stored but no HTTP cache applies it.
- A service worker global has no `navigator.serviceWorker`.
- Registrations live in memory for the life of the host engine.
