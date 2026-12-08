// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Bindings;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A host reads a frame window's accessors, such as <c>parent</c>, as the frame's script would.</summary>
[TestClass]
public sealed class FrameWindowHostReadTests
{
    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-parent", "7.2.2.1")]
    public async Task A_host_reads_a_frame_windows_parent_top_and_document()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<iframe srcdoc='<p id=inner>frame</p>'></iframe><script>;</script>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        await session.AdvanceAsync();
        var laidOut = await session.PageAsync();
        var frame = IFrameBinding.TryGetContext(laidOut.Document.GetElementsByTagName("iframe")[0])!;
        var runtime = frame.Runtime!;
        var window = frame.WindowObject!;

        var parent = runtime.GetProperty(window, "parent");
        var top = runtime.GetProperty(window, "top");
        var document = runtime.GetProperty(window, "document");
        var parentOfParent = runtime.GetProperty(parent.AsObject, "parent");

        parent.IsObject.Should().BeTrue();
        ReferenceEquals(top.AsObject, parent.AsObject).Should().BeTrue();
        ReferenceEquals(parentOfParent.AsObject, parent.AsObject).Should().BeTrue("the top-level window is its own parent");
        ReferenceEquals(document.AsObject, DomWrappers.Wrap(runtime.Realm, frame.Document)).Should().BeTrue();
    }
}
