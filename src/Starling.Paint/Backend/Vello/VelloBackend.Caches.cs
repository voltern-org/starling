// SPDX-License-Identifier: Apache-2.0
using Starling.Paint.DisplayList;

namespace Starling.Paint.Backend;

internal sealed partial class VelloBackend
{
    private sealed class FrameResources : IDisposable
    {
        /// <summary>The surfaces a backdrop can read, or null when no backdrop
        /// in the render reads past the surface it paints on.</summary>
        public BackdropSurfaces? Backdrops { get; init; }

        /// <summary>The rasterized layer of each split plane, shared by its pieces for this render.</summary>
        public Dictionary<PlaneLayer, PlaneRaster>? PlaneLayers { get; set; }

        public void Dispose()
        {
            if (PlaneLayers is null)
            {
                return;
            }

            foreach (var item in PlaneLayers.Values)
            {
                item.Dispose();
            }
        }
    }
}
