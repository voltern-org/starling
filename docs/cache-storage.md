# Cache Storage

A secure window has `caches`, `CacheStorage` and `Cache` from the [Service Workers specification](https://w3c.github.io/ServiceWorker/) §5.3 to §5.5. Script stores real `Request` and `Response` pairs and reads them back as new `Response` objects with their whole body. The store is in memory and belongs to the engine instance. A secure dedicated worker shares its page's caches.

## Storage follows the storage key

- Every window of one `StarlingEngine` with the same storage key shares one set of named caches. [Origins and storage](page-session.md#origins-and-storage) says which key a document gets.
- A window never sees the caches of another storage key. Another host, scheme or port is another key.
- A secure window without a storage key, such as a top-level `about:blank` from the host, still has `caches`. Each `CacheStorage` method rejects with `SecurityError`.
- A non-secure window, such as an `http:` page on a host other than `localhost` or a loopback address, has no `caches`, `Cache` or `CacheStorage`.
- A dedicated worker uses the storage key of the page that creates it, so the page and its workers see the same caches. A `data:` worker has an opaque origin and no storage key, so its methods reject with `SecurityError`. A worker of a non-secure page has no `caches`.
- A [service worker](service-workers.md) shares caches with windows that have its registration's storage key.
- A worker resolves a relative URL against its script URL. For a `blob:` worker, a relative request URL such as `/a` fails to parse and the method rejects with `TypeError`.
- By default nothing persists to disk, and a new engine instance starts with no caches. [A host can keep caches in a directory.](#a-host-can-keep-caches-on-disk)

## A host can keep caches on disk

- Set `StarlingEngine.CachePersistence`, or `RenderOptions.CachePersistence` for a `PageSession`, to `CacheStoragePersistence.Directory(path)`. A later engine with the same path starts with the same caches. `CacheStorageShed.InDirectory(quotaBytes, path)` does the same for a host that builds its own shed. The option covers only Cache Storage. Other stores stay in memory, and `BrowserSession` has no such option.
- Each storage key has its own file, named by a hash of the key. The file repeats the key, and a file with another key is ignored, so one origin never reads another origin's caches.
- Each entry keeps the size it was stored with, including an opaque entry's padding. A reopened key therefore has the same usage and stays under the same quota.
- Every change to a key rewrites that key's whole file through a temporary file, on the calling thread. A crash leaves the old or the new file.
- A `put`, `add`, `addAll`, `delete`, `caches.delete` or `caches.open` of a new name that cannot be written rejects with `UnknownError` and changes nothing. A cache that `caches.delete` failed to remove keeps its place in `caches.keys()`, as it would after a restart.
- A file that cannot be read, or has another format version, gives an empty key. A deleted cache that a `Cache` object still holds is not written.
- Only one engine at a time may use a directory. Nothing enforces this.

## Each storage key has a quota

- All caches of one storage key share one quota: 512 MiB by default. A host that builds its own `CacheStorageShed` passes the quota per storage key.
- A `put`, `add` or `addAll` that would take the key's usage past the quota rejects with `QuotaExceededError`. The error's `quota` is the quota, and its `requested` is the usage that the batch would have reached. The cache stays unchanged.
- A put that replaces entries counts only the growth. A delete frees the entry's bytes at once.
- An entry uses one byte for each character of the request's method, URL and headers, the response's status text, URLs and headers, and its body bytes.
- An opaque entry also counts its hidden headers and body, plus a random padding from 0 to 14,431 KiB, the range Chromium uses. The padding hides the length of a cross-origin body, so one opaque entry can use about 14 MiB of the quota.
- A cache that `caches.delete` removes still counts while a `Cache` object holds it. It stops counting once the garbage collector frees it.
- `navigator.storage.estimate()` reports this usage and quota in a window, a dedicated worker and a service worker. A dedicated worker reads its creator's storage shelf, and a service worker reads its registration's. A `data:` worker has no shelf, so `estimate()` rejects with `TypeError`. It counts only the Cache API. IndexedDB, Web Storage and service worker scripts are not counted and have no quota.

## Cache behavior

| Method | Behavior |
|---|---|
| `caches.open(name)` | Creates the cache when it is absent. Each call returns a new `Cache` object for the same cache. |
| `caches.has`, `caches.delete`, `caches.keys` | Work on cache names. `keys()` lists names in creation order. A `Cache` object keeps working after `caches.delete` removes its name. |
| `caches.match(request, options)` | Searches the caches in creation order, or only the cache named by `cacheName`. |
| `cache.put(request, response)` | Reads the response body to its end, then stores the pair. The response's `bodyUsed` becomes true. |
| `cache.add`, `cache.addAll` | Fetch each request as `fetch()` would, then store every response in one batch. One failed fetch stores nothing and aborts the fetches still running. |
| `cache.match`, `cache.matchAll` | Return new `Response` objects with immutable headers. Each one reads its own copy of the body. |
| `cache.keys` | Returns new `Request` objects with immutable headers and a signal that never aborts. |
| `cache.delete` | Removes every matching entry and resolves `true` when it removed one. |

- A put replaces every entry that matches its request, and the new entry goes to the end of the cache.
- Matching compares the URL without its fragment. `ignoreSearch` also ignores the query. A query `Request` with a method other than `GET` matches nothing unless `ignoreMethod` is set.
- A stored response with `Vary` matches only a request whose named headers have the same values as the stored request's. `ignoreVary` skips the check. `Vary: *` matches nothing.
- `put` and `addAll` reject with `TypeError` for a request that is not an HTTP(S) `GET`, a `206` response, a response with `Vary: *`, or a response whose body is already used. `addAll` also rejects for a network error or a status outside 200 to 299.
- `addAll` with two requests that match each other rejects with `InvalidStateError` and stores nothing.
- `match`, `matchAll` and `caches.match` run the Cross-Origin-Resource-Policy check on each matching opaque response, with the reading page's origin and embedder policy. A failed check rejects the whole call with `TypeError`. Pages of one origin share caches whatever their embedder policies, so a `require-corp` page cannot read an opaque response without a policy header that an `unsafe-none` page stored. A `credentialless` page cannot read one whose request included credentials. `keys` returns only requests, so the check never blocks it.
- An opaque response comes back as script saw it: type `opaque`, status 0, no headers, an empty URL and a null body.
- A `no-cors` `fetch()` resolves at the response headers, as for any other response. The opaque response's hidden body keeps arriving in the background, up to 64 MiB. The cache stores that hidden body and status with the response, so a service worker can serve it to the page. Script never reads them.
- `put` reads the internal status and `Vary` of an opaque response, so a `206` or `Vary: *` behind it rejects with `TypeError`. `put` then waits for the whole hidden body. A body over 64 MiB, one that failed or took longer than the request timeout, or one whose fetch was aborted is not kept, and `put` rejects with `TypeError`. An aborted fetch makes `put` reject with `TypeError`, not with the abort reason.
- A stored request keeps its URL as written, fragment included, so `keys()` can return a URL with a fragment.

## Differences from the specification

- The operations of one cache take effect in the order script called them, as in Chromium. A `match` after a `put` sees that put, and a `put` waits for every earlier operation on its cache. `put` reads its body and `addAll` starts its fetches at once, but each commits in call order. `caches.match` waits for the operations already queued on the caches it reads. The specification runs the storage steps in parallel and does not order calls.
- The order holds within one page or worker. A page and its dedicated workers share caches, but each has its own queue, so an operation in a worker can take effect between two calls of the page.
