// SPDX-License-Identifier: Apache-2.0
using Godot;
using Starling.Engine;

namespace Starling.Hosting.Godot;

internal sealed class GpuHost : IBrowserGpuHost<Texture2Drd>
{
    private GpuTarget _target;

    private GpuHost(GpuTarget target) => _target = target;

    internal static async Task<GpuHost> CreateAsync(int width, int height) =>
        new(await GpuTarget.CreateAsync(width, height));

    public Texture2Drd Texture => _target.Texture;
    public void VerifyAccess() => RenderingServerExtensions.EnsureMainThread();
    public bool IsLost => _target.IsLost;

    public ValueTask SubmitAsync(BrowserGpuFrame frame) => _target.SubmitAsync(frame);

    public async ValueTask ResetAsync(int width, int height)
    {
        var previous = _target;
        _target = await GpuTarget.CreateAsync(width, height);
        await previous.DisposeAsync();
    }

    public ValueTask DisposeAsync() => _target.DisposeAsync();
}
