# Service workers

Starling registers, installs and activates service workers, and runs their scripts on worker threads. A service worker does not intercept fetches yet, and it controls no page. Starling follows the [Service Workers Nightly](https://w3c.github.io/ServiceWorker/) draft.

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
- **Activate.** No worker controls a client yet, so a waiting worker activates at once, and `skipWaiting()` changes nothing. The previous active worker stops and becomes `redundant`. The `activate` event can extend its lifetime with `waitUntil()`.
- **Ready.** `navigator.serviceWorker.ready` resolves with the registration that matches the page once it has an active worker.
- **Update.** `registration.update()` and a repeated `register()` fetch the script again. An identical script keeps the current worker. A changed script installs a new one.
- **Unregister.** `unregister()` removes the registration and makes each of its workers `redundant`. It resolves `true`, or `false` when the registration was already gone.

## Service worker global scope

Each running service worker has its own thread and JavaScript runtime, as a dedicated worker does. The global is a `ServiceWorkerGlobalScope` with `registration`, `serviceWorker`, `skipWaiting()`, the `oninstall`, `onactivate`, `onfetch`, `onmessage` and `onmessageerror` handlers, and the dedicated worker APIs listed in [Workers](page-session.md#workers). Its `caches` is the [Cache Storage](cache-storage.md) of the registration's storage key, which the pages of that origin share. It has no DOM.

`importScripts()` fetches and stores each script while the worker is `parsed` or `installing`. Later calls run only stored scripts and throw `NetworkError` for any other URL. A worker that starts again reuses the stored scripts.

`ServiceWorker.postMessage()` starts the worker if it is stopped and fires `message` at its global. A service worker's `console` lines go to every page console of the host. When the host's last page closes, every service worker thread stops. A later page starts the active worker again when it needs it.

## Gaps

- No fetch interception: `fetch` events never fire, and `controller` is always `null`.
- No `clients`, `Client` or `ExtendableMessageEvent`. A service worker cannot post to a page, and `message` events at its global are plain `MessageEvent`s.
- No `navigationPreload`, router rules, update checks after 24 hours, or soft update on navigation. `updateViaCache` is stored but no HTTP cache applies it.
- Dedicated workers have no `navigator.serviceWorker`.
- Registrations live in memory for the life of the host engine.
