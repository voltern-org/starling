// SPDX-License-Identifier: Apache-2.0
let renderer;
let context;

function createFrame(heap, title, width, height, address) {
    const rgba = new Uint8ClampedArray(heap.buffer, address >>> 0, width * height * 4);
    // Canvas premultiplication loses RGB precision for translucent snapshots.
    if (typeof OffscreenCanvas !== 'undefined' && isOpaque(rgba)) {
        if (!context || context.canvas.width !== width || context.canvas.height !== height) {
            context = new OffscreenCanvas(width, height).getContext('2d');
        }
        if (context && !context.isContextLost?.()) {
            context.putImageData(new ImageData(rgba, width, height), 0, 0);
            return { title, bitmap: context.canvas.transferToImageBitmap() };
        }
    }
    return { title, width, height, pixels: new Uint8Array(rgba) };
}

function isOpaque(rgba) {
    for (let i = 3; i < rgba.length; i += 4) {
        if (rgba[i] !== 255) return false;
    }
    return true;
}

self.onmessage = async ({ data: { runtime, method, args } }) => {
    try {
        if (!renderer) {
            const { dotnet } = await import(runtime);
            const app = await dotnet.create();
            app.setModuleImports('starling', {
                createFrame: (...args) => createFrame(app.localHeapViewU8(), ...args)
            });
            const exports = await app.getAssemblyExports('Starling.Blazor.dll');
            renderer = exports.Starling.Blazor.WorkerRenderer;
        }
        const frame = await renderer[method](...args);
        self.postMessage(frame, [frame.bitmap ?? frame.pixels.buffer]);
    } catch (error) {
        self.postMessage({ error: error.message || String(error) });
    }
};
