using AwesomeAssertions;

namespace Starling.Engine.Tests;

[TestClass]
[TestCategory("MemoryIntensive")]
[DoNotParallelize]
public class EngineRozTests
{
    [TestMethod]
    public async Task Render_returns_err_when_roz_dom_depth_limit_is_exceeded()
    {
        var fixture = Path.Combine(Path.GetTempPath(), $"starling-roz-{Guid.NewGuid():N}.html");
        var output = Path.Combine(Path.GetTempPath(), $"starling-roz-{Guid.NewGuid():N}.png");
        try
        {
            File.WriteAllText(fixture, BuildDeepDomHtml(depth: 120));
            var engine = new StarlingEngine();
            var result = await engine.RenderAsync(
                "file://" + fixture.Replace('\\', '/'),
                new RenderOptions(new ViewportSize(400, 200), 16f)
                {
                    Roz = RenderRozOptions.Default with
                    {
                        MaxDomDepth = 40,
                        MaxDomNodes = null,
                        MaxRenderWallTimeMs = null,
                        MaxAllocatedBytes = null,
                    },
                },
                output);

            result.IsErr.Should().BeTrue();
            result.Error.LimitExceeded.Should().BeEquivalentTo(
                new RenderLimitExceeded(RenderLimit.DomDepth, RenderStage.ParsedHtml, Measured: 41, Allowed: 40));
            result.Error.Message.Should().Be("Roz limit exceeded (post_parse_html): DOM depth 41 > 40.");
        }
        finally
        {
            if (File.Exists(fixture))
            {
                File.Delete(fixture);
            }

            if (File.Exists(output))
            {
                File.Delete(output);
            }
        }
    }

    [TestMethod]
    public async Task Render_returns_err_when_roz_dom_node_limit_is_exceeded()
    {
        var fixture = Path.Combine(Path.GetTempPath(), $"starling-roz-{Guid.NewGuid():N}.html");
        var output = Path.Combine(Path.GetTempPath(), $"starling-roz-{Guid.NewGuid():N}.png");
        try
        {
            File.WriteAllText(fixture, BuildWideDomHtml(nodeCount: 600));
            var engine = new StarlingEngine();
            var result = await engine.RenderAsync(
                "file://" + fixture.Replace('\\', '/'),
                new RenderOptions(new ViewportSize(400, 200), 16f)
                {
                    Roz = RenderRozOptions.Default with
                    {
                        MaxDomNodes = 120,
                        MaxDomDepth = null,
                        MaxRenderWallTimeMs = null,
                        MaxAllocatedBytes = null,
                    },
                },
                output);

            result.IsErr.Should().BeTrue();
            result.Error.LimitExceeded.Should().BeEquivalentTo(
                new RenderLimitExceeded(RenderLimit.DomNodes, RenderStage.ParsedHtml, Measured: 121, Allowed: 120));
        }
        finally
        {
            if (File.Exists(fixture))
            {
                File.Delete(fixture);
            }

            if (File.Exists(output))
            {
                File.Delete(output);
            }
        }
    }

    [TestMethod]
    public async Task Render_succeeds_after_a_neighbour_page_went_over_its_allocation_limit()
    {
        using var server = RoutedHttpServer.Start();
        var heavy = server.Page("/heavy.html", AllocatingScript);
        var small = server.Page("/small.html", "<p>small</p>");

        var neighbour = await RenderAsync(heavy, AllocationLimit);

        // Another page in the process keeps more than the limit live while the small page renders.
        var held = HoldBytes(AllocationLimit + (16 * 1024 * 1024));
        var result = await RenderAsync(small, AllocationLimit);
        GC.KeepAlive(held);

        neighbour.IsErr.Should().BeTrue();
        neighbour.Error.LimitExceeded!.Limit.Should().Be(RenderLimit.AllocatedBytes);
        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
    }

    [TestMethod]
    public async Task Render_that_allocates_past_its_limit_fails_with_the_allocation_limit()
    {
        using var server = RoutedHttpServer.Start();
        var heavy = server.Page("/heavy.html", AllocatingScript);

        var result = await RenderAsync(heavy, AllocationLimit);

        result.IsErr.Should().BeTrue();
        var exceeded = result.Error.LimitExceeded!;
        exceeded.Limit.Should().Be(RenderLimit.AllocatedBytes);
        exceeded.Stage.Should().Be(RenderStage.RanScripts);
        exceeded.Allowed.Should().Be(AllocationLimit);
        exceeded.Measured.Should().BeGreaterThan(AllocationLimit);
        result.Error.Message.Should().StartWith("Roz limit exceeded (post_scripts): allocated ");
    }

    [TestMethod]
    public async Task Concurrent_renders_do_not_charge_each_other_allocations()
    {
        using var server = RoutedHttpServer.Start();
        var heavy = server.Page("/heavy.html", AllocatingScript);
        var small = server.Page("/small.html", "<p>small</p><script src=\"/gate.js\"></script>");
        server.Script("/gate.js", "document.body.dataset.gate = 'open';");
        var gate = server.Hold("/gate.js");

        var smallRender = RenderAsync(small, AllocationLimit);
        await server.FirstHit("/gate.js");
        var heavyResult = await RenderAsync(heavy, AllocationLimit);
        gate.SetResult();
        var smallResult = await smallRender;

        heavyResult.IsErr.Should().BeTrue();
        heavyResult.Error.LimitExceeded!.Limit.Should().Be(RenderLimit.AllocatedBytes);
        smallResult.IsOk.Should().BeTrue(smallResult.IsErr ? smallResult.Error.Message : "");
    }

    private const long AllocationLimit = 256L * 1024 * 1024;

    // Allocates 640 MiB in 16 MiB buffers that it drops at once.
    private const string AllocatingScript =
        "<script>for (let i = 0; i < 40; i++) { new ArrayBuffer(16 * 1024 * 1024); }</script>";

    private static async Task<Starling.Common.Result<RenderOutcome, RenderError>> RenderAsync(string url, long maxAllocatedBytes)
    {
        var output = Path.Combine(Path.GetTempPath(), $"starling-roz-{Guid.NewGuid():N}.png");
        try
        {
            return await new StarlingEngine().RenderAsync(
                url,
                new RenderOptions(new ViewportSize(200, 100), 16f)
                {
                    Roz = RenderRozOptions.Default with
                    {
                        MaxRenderWallTimeMs = null,
                        MaxAllocatedBytes = maxAllocatedBytes,
                    },
                },
                output);
        }
        finally
        {
            File.Delete(output);
        }
    }

    private static List<byte[]> HoldBytes(long bytes)
    {
        var held = new List<byte[]>();
        for (long total = 0; total < bytes; total += 16 * 1024 * 1024)
        {
            var chunk = new byte[16 * 1024 * 1024];
            Array.Fill(chunk, (byte)1);
            held.Add(chunk);
        }

        return held;
    }

    private static string BuildDeepDomHtml(int depth)
    {
        var sb = new System.Text.StringBuilder("<!doctype html><body>");
        for (var i = 0; i < depth; i++)
        {
            sb.Append("<div>");
        }

        sb.Append("x");
        for (var i = 0; i < depth; i++)
        {
            sb.Append("</div>");
        }

        sb.Append("</body>");
        return sb.ToString();
    }

    private static string BuildWideDomHtml(int nodeCount)
    {
        var sb = new System.Text.StringBuilder("<!doctype html><body>");
        for (var i = 0; i < nodeCount; i++)
        {
            sb.Append("<span>x</span>");
        }

        sb.Append("</body>");
        return sb.ToString();
    }
}
