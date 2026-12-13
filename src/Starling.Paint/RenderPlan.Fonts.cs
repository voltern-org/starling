// SPDX-License-Identifier: Apache-2.0
namespace Starling.Paint;

public sealed partial class FontFaceRegistry
{
    private FontFaceRegistry? _paintSnapshot;

    // Selector holds the resolved face handles and records requests on the original
    // document. Keep one cache identity per generation, even after navigation.
    internal FontFaceRegistry SnapshotForPaint()
    {
        lock (_selectorLock)
        {
            if (_paintSnapshot?.Version != Version)
            {
                _paintSnapshot = new FontFaceRegistry
                {
                    Version = Version,
                    _selectorVersion = Version,
                    _selector = Selector,
                };
            }

            return _paintSnapshot;
        }
    }
}
