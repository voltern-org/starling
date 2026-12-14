// SPDX-License-Identifier: Apache-2.0
export function create() {
    // Only the document has Blazor's import map for fingerprinted runtime files.
    const runtime = import.meta.resolve(new URL('_framework/dotnet.js', document.baseURI).href);
    const worker = new Worker(new URL('./worker.js', import.meta.url), { type: 'module' });
    let pending;
    let failure;

    worker.onerror = event => {
        failure = new Error(event.message || 'Starling worker failed to start.');
        pending?.reject(failure);
        pending = null;
    };
    worker.onmessage = ({ data }) => {
        const request = pending;
        pending = null;
        if (data.error) return request.reject(new Error(data.error));
        try {
            if (data.bitmap) {
                const canvas = document.createElement('canvas');
                canvas.width = data.bitmap.width;
                canvas.height = data.bitmap.height;
                const context = canvas.getContext('bitmaprenderer');
                if (context) {
                    context.transferFromImageBitmap(data.bitmap);
                } else {
                    canvas.getContext('2d').drawImage(data.bitmap, 0, 0);
                    data.bitmap.close();
                }
                request.resolve({ title: data.title, canvas });
            } else {
                request.resolve(data);
            }
        } catch (error) {
            request.reject(error);
        }
    };

    // StarlingView serializes loads and clicks, so only one reply can be pending.
    return {
        render(method, ...args) {
            if (failure) throw failure;
            return new Promise((resolve, reject) => {
                pending = { resolve, reject };
                worker.postMessage({ runtime, method, args });
            });
        },
        stop() {
            worker.terminate();
            pending?.resolve(null);
            pending = null;
        }
    };
}

export function load(client, html, width, height) {
    return client.render('Load', html, width, height);
}

export function click(client, x, y) {
    return client.render('Click', x, y);
}

export function stop(client) {
    client.stop();
}

export function present(id, frame) {
    // A retained snapshot owns its canvas, so later frames never overwrite it.
    const canvas = frame.canvas ?? document.createElement('canvas');
    if (frame.pixels) {
        canvas.width = frame.width;
        canvas.height = frame.height;
        const pixels = new Uint8ClampedArray(frame.pixels.buffer);
        canvas.getContext('2d').putImageData(new ImageData(pixels, frame.width, frame.height), 0, 0);
    }
    canvas.style.cssText = 'display:block;width:100%;height:auto';
    document.getElementById(id).replaceChildren(canvas);
}

export function encode(frame) {
    return frame.canvas.toDataURL();
}
