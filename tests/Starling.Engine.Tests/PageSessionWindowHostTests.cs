// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

[TestClass]
public sealed class PageSessionWindowHostTests
{
    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#evaluate-media-queries-and-report-changes", "report changes")]
    public async Task Resizing_the_viewport_fires_media_query_and_visual_viewport_events()
    {
        using var files = new Pages();
        var url = files.Write("mql.html", """
            <script>
            var log = [];
            var mql = matchMedia('(min-width: 500px)');
            mql.onchange = e => { log.push('change:' + e.matches); document.title = log.join(' '); };
            visualViewport.addEventListener('resize', () => { log.push('vv:' + visualViewport.width); document.title = log.join(' '); });
            document.title = String(mql.matches);
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(600, 400), 16));
        (await session.NavigateLoadedAsync(url)).Value.Title.Should().Be("true");

        (await session.ResizeAsync(new ViewportSize(400, 400))).Title.Should().Be("vv:400 change:false");
        (await session.ResizeAsync(new ViewportSize(450, 300))).Title.Should().Be("vv:400 change:false vv:450");
        (await session.ResizeAsync(new ViewportSize(700, 300))).Title.Should().Be("vv:400 change:false vv:450 vv:700 change:true");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#evaluate-media-queries-and-report-changes", "report changes")]
    public async Task A_device_scale_change_fires_change_at_a_resolution_media_query()
    {
        using var files = new Pages();
        var url = files.Write("dpr.html", """
            <script>
            var log = [];
            var mql = matchMedia('(min-resolution: 2dppx)');
            mql.onchange = e => { log.push(e.matches); document.title = log.join(' '); };
            document.title = 'loaded ' + mql.matches;
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).Value.Title.Should().Be("loaded false");

        (await session.SetDeviceScaleAsync(2)).Title.Should().Be("true");
        (await session.SetDeviceScaleAsync(1)).Title.Should().Be("true false");
    }

    // The database stores what localStorage held when it was created, so the
    // reload reads "null" from it only if the first load's database survived.
    [SpecFact]
    [Spec("storage", "https://storage.spec.whatwg.org/#obtain-a-storage-key", "obtain a storage key")]
    public async Task A_file_page_reads_its_storage_back_after_a_reload()
    {
        using var files = new Pages();
        var url = files.Write("store.html", """
            <script>
            var before = localStorage.getItem('k');
            localStorage.setItem('k', 'kept');
            var request = indexedDB.open('db', 1);
            request.onupgradeneeded = () => request.result.createObjectStore('s').put(String(before), 'k');
            request.onsuccess = () => {
              request.result.transaction('s').objectStore('s').get('k').onsuccess = e => { document.title = before + ',' + e.target.result; };
            };
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        (await session.NavigateLoadedAsync(url)).Value.Title.Should().Be("null,null");
        (await session.ReloadLoadedAsync()).Value.Title.Should().Be("kept,null");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#the-location-interface", "ancestor origins list")]
    public async Task A_frame_lists_its_parent_origin_and_cannot_close_itself()
    {
        using var files = new Pages();
        // Two file: pages are cross-origin, so the frame reports by postMessage.
        files.Write("child.html", """
            <script>parent.postMessage([location.ancestorOrigins.length, location.ancestorOrigins.item(0)].join(), '*');</script>
            """);
        var url = files.Write("parent.html", """
            <script>
            window.onmessage = (e) => {
              var w = document.querySelector('iframe').contentWindow;
              w.close();
              document.title = [e.data, w.closed].join();
            };
            </script>
            <iframe src="child.html"></iframe>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        (await session.NavigateLoadedAsync(url)).Value.Title.Should().Be("1,null,false");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#user-activation-data-model", "user activation")]
    public async Task A_click_gives_the_page_transient_activation()
    {
        using var files = new Pages();
        var url = files.Write("activation.html", """
            <div style="height:100px"></div>
            <script>
            function show() { document.title = [navigator.userActivation.hasBeenActive, navigator.userActivation.isActive].join(); }
            show();
            document.addEventListener('click', show);
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).Value.Title.Should().Be("false,false");

        (await session.ClickAsync(10, 10)).Value.Title.Should().Be("true,true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#activation-triggering-input-event", "activation triggering input event")]
    public async Task A_mouse_pointerdown_activates_before_its_listeners_even_when_cancelled()
    {
        using var files = new Pages();
        var url = files.Write("pointer-activation.html", """
            <div style="height:100px"></div>
            <script>
            var log = [];
            document.addEventListener('pointerdown', function (e) {
              log.push('pointerdown:' + navigator.userActivation.isActive);
              e.preventDefault();
            });
            document.addEventListener('mousedown', function () { log.push('mousedown'); });
            document.addEventListener('pointerup', function () { document.title = log.join(); });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.ClickAsync(10, 10)).Value.Title.Should().Be("pointerdown:true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#activation-triggering-input-event", "activation triggering input event")]
    public async Task A_session_keydown_gives_the_page_transient_activation()
    {
        using var files = new Pages();
        var url = files.Write("key-activation.html", """
            <script>
            document.addEventListener('keydown', function (e) {
              document.title = [e.isTrusted, navigator.userActivation.isActive].join();
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.PressKeyAsync("a")).Title.Should().Be("true,true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#activation-triggering-input-event", "activation triggering input event")]
    public async Task Script_dispatched_input_does_not_activate_a_live_page()
    {
        using var files = new Pages();
        var url = files.Write("synthetic.html", """
            <script>
            document.body.dispatchEvent(new PointerEvent('pointerdown', { pointerType: 'mouse', bubbles: true }));
            document.body.dispatchEvent(new PointerEvent('pointerup', { pointerType: 'touch', bubbles: true }));
            document.body.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
            document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'a', bubbles: true }));
            document.body.click();
            document.title = [navigator.userActivation.hasBeenActive, navigator.userActivation.isActive].join();
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        (await session.NavigateLoadedAsync(url)).Value.Title.Should().Be("false,false");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-window-host-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><head></head><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
