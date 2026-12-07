// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using AwesomeAssertions;
using Starling.Common.Image;

namespace Starling.Common.Tests;

[TestClass]
public sealed class DecodedImageTests
{
    [TestMethod]
    public void A_reader_uses_the_transferred_buffer_and_excludes_padding()
    {
        byte[] buffer = [10, 20, 30, 255, 99];
        using var image = DecodedImage.FromBuffer(1, 1, buffer);
        using var reader = image.BorrowPixels();
        image.Dispose();

        MemoryMarshal.TryGetArray(reader.Pixels, out var pixels).Should().BeTrue();
        pixels.Array.Should().BeSameAs(buffer);
        pixels.Count.Should().Be(4);
        reader.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = reader.Pixels);
    }

    [TestMethod]
    public void Active_readers_keep_pooled_pixels_when_the_image_is_disposed()
    {
        using var image = DecodedImage.CreatePooled(8, 8, span => span.Fill(17));
        using var first = image.BorrowPixels();
        using var second = image.BorrowPixels();

        image.Dispose();
        first.Dispose();
        first.Dispose();
        using var other = DecodedImage.CreatePooled(8, 8, span => span.Fill(31));

        second.Pixels.Span[0].Should().Be(17);
        Assert.ThrowsExactly<ObjectDisposedException>(() => image.BorrowPixels());
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = image.Pixels);
    }
}
