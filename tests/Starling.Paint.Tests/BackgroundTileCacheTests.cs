// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Values;
using Starling.Paint.Backend;

namespace Starling.Paint.Tests;

[TestClass]
public sealed class BackgroundTileCacheTests
{
    // A 64 x 64 tile holds 16 KiB of pixels.
    private const int Side = 64;
    private const long TileBytes = Side * Side * 4;

    private static CssGradient Stripe(byte red)
        => new(CssGradientKind.Linear, Repeating: false,
            [new CssColorStop(new CssColor(red, 0, 0)), new CssColorStop(new CssColor(0, 0, 255))]);

    private static TileSource Get(BackgroundTileCache cache, CssGradient gradient)
        => cache.GetGradient(partition: null, gradient, Side, Side, Side, Side);

    [TestMethod]
    public void Equal_gradients_with_separate_stop_lists_share_a_tile()
    {
        var cache = new BackgroundTileCache(TileBytes * 4);

        var first = Get(cache, Stripe(255));
        var second = Get(cache, Stripe(255));

        second.Should().BeSameAs(first);
        cache.Bytes.Should().Be(TileBytes);
    }

    [TestMethod]
    public void Equal_gradients_of_different_pages_do_not_share_a_tile()
    {
        var cache = new BackgroundTileCache(TileBytes * 4);
        var page = new object();

        var first = cache.GetGradient(page, Stripe(255), Side, Side, Side, Side);

        cache.GetGradient(page, Stripe(255), Side, Side, Side, Side).Should().BeSameAs(first);
        cache.GetGradient(new object(), Stripe(255), Side, Side, Side, Side).Should().NotBeSameAs(first);
    }

    [TestMethod]
    public void A_full_cache_evicts_the_least_recently_used_tile_and_keeps_caching()
    {
        var cache = new BackgroundTileCache(TileBytes * 2);
        var a = Get(cache, Stripe(1));
        var b = Get(cache, Stripe(2));
        Get(cache, Stripe(1)).Should().BeSameAs(a);

        var c = Get(cache, Stripe(3));

        cache.Bytes.Should().Be(TileBytes * 2);
        Get(cache, Stripe(3)).Should().BeSameAs(c, "a new tile is cached once the cache is full");
        Get(cache, Stripe(1)).Should().BeSameAs(a, "the recently used tile stays");
        Get(cache, Stripe(2)).Should().NotBeSameAs(b, "the least recently used tile was evicted");
    }

    [TestMethod]
    public void A_tile_larger_than_the_budget_is_not_kept()
    {
        var cache = new BackgroundTileCache(TileBytes - 1);

        Get(cache, Stripe(1));

        cache.Bytes.Should().Be(0);
    }
}
