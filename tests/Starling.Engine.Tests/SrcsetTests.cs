using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Starling.Layout.Box;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// Covers the <see cref="Srcset"/> source selector for the HTML
/// <c>srcset</c> + <c>sizes</c> attributes (HTML Living Standard,
/// "Images" → "Selecting an image source"). The regression these tests
/// pin: an <c>&lt;img sizes="400px" srcset="…400w,…1198w"&gt;</c> on a
/// 1280-px viewport must end up with an effective intrinsic width of
/// 400 CSS px (the source-size), not the source bitmap's pixel width.
/// </summary>
[TestClass]
public class SrcsetTests
{
    [TestMethod]
    public void Empty_srcset_returns_fallback_src_at_density_1()
    {
        var (url, density) = Srcset.Select(null, null, "image.png", viewportWidthCssPx: 1280, fontSizeCssPx: 16, deviceScale: 1);
        url.Should().Be("image.png");
        density.Should().Be(1);
    }

    [TestMethod]
    public void Parses_w_descriptor_candidates()
    {
        var list = Srcset.Parse("a.png 400w, b.png 800w, c.png 1200w");
        list.Should().HaveCount(3);
        list[0].Url.Should().Be("a.png"); list[0].Width.Should().Be(400);
        list[1].Url.Should().Be("b.png"); list[1].Width.Should().Be(800);
        list[2].Url.Should().Be("c.png"); list[2].Width.Should().Be(1200);
    }

    [TestMethod]
    public void A_hostile_srcset_yields_at_most_the_candidate_cap()
    {
        var srcset = string.Join(", ", Enumerable.Range(0, Srcset.MaxCandidates * 20).Select(i => $"i{i}.png {i + 1}w"));

        var list = Srcset.Parse(srcset);

        list.Should().HaveCount(Srcset.MaxCandidates);
        list[^1].Url.Should().Be($"i{Srcset.MaxCandidates - 1}.png");
    }

    [TestMethod]
    public void Parses_x_descriptor_candidates()
    {
        var list = Srcset.Parse("a.png, b.png 2x, c.png 3x");
        list.Should().HaveCount(3);
        list[0].Density.Should().Be(1.0);
        list[1].Density.Should().Be(2.0);
        list[2].Density.Should().Be(3.0);
    }

    [TestMethod]
    public void Sizes_bare_px_is_the_source_size()
    {
        Srcset.ParseSourceSize("400px", viewportWidthCssPx: 1280, fontSizeCssPx: 16)
            .Should().Be(400);
    }

    [TestMethod]
    public void Sizes_evaluates_min_width_media_query()
    {
        // Picks 50vw (= 640px on 1280-wide viewport) once min-width:600px matches.
        Srcset.ParseSourceSize("(min-width: 600px) 50vw, 100vw",
            viewportWidthCssPx: 1280, fontSizeCssPx: 16)
            .Should().Be(640);
    }

    [TestMethod]
    public void Sizes_falls_through_to_bare_default_when_no_query_matches()
    {
        Srcset.ParseSourceSize("(min-width: 2000px) 50vw, 100vw",
            viewportWidthCssPx: 1280, fontSizeCssPx: 16)
            .Should().Be(1280);
    }

    [TestMethod]
    public void W_candidate_density_is_its_width_over_the_source_size()
    {
        // The exact case from docs.htmlcsstoimage.com: sizes="400px" with
        // multiple w-described candidates. A 400-px bitmap at density 1 lays out 400 CSS px wide.
        var srcset = "u/400 400w, u/666 666w, u/932 932w, u/1198 1198w";
        var (url, density) = Srcset.Select(srcset, "400px", "fallback.png",
            viewportWidthCssPx: 1280, fontSizeCssPx: 16, deviceScale: 1);
        url.Should().Be("u/400");
        density.Should().Be(1);
    }

    [TestMethod]
    public void Smallest_w_meeting_source_size_is_selected()
    {
        // With sourceSize=500, candidates 400/666/932/1198, the smallest >=500
        // is 666; that's the URL we pick (fewest pixels at acceptable density).
        var (url, density) = Srcset.Select(
            "u/400 400w, u/666 666w, u/932 932w",
            "500px", "fallback.png",
            viewportWidthCssPx: 1280, fontSizeCssPx: 16, deviceScale: 1);
        url.Should().Be("u/666");
        density.Should().Be(666.0 / 500);
    }

    [TestMethod]
    public void No_sizes_picks_largest_w_candidate()
    {
        var (url, density) = Srcset.Select("u/400 400w, u/800 800w", sizes: null,
            fallbackSrc: "fb", viewportWidthCssPx: 1280, fontSizeCssPx: 16, deviceScale: 1);
        url.Should().Be("u/800");
        density.Should().Be(1);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/images.html#select-an-image-source", "4.8.4.3")]
    [DataRow(1.0, "a.png", 1.0)]
    [DataRow(1.5, "b.png", 2.0)]
    [DataRow(2.0, "b.png", 2.0)]
    [DataRow(4.0, "c.png", 3.0)]
    public void X_descriptors_pick_the_lowest_density_covering_the_device_scale(
        double deviceScale, string expectedUrl, double expectedDensity)
    {
        var (url, density) = Srcset.Select("a.png, b.png 2x, c.png 3x", sizes: null,
            fallbackSrc: "fb", viewportWidthCssPx: 1280, fontSizeCssPx: 16, deviceScale);
        url.Should().Be(expectedUrl);
        density.Should().Be(expectedDensity);
    }

    [TestMethod]
    public void Urls_containing_commas_are_handled()
    {
        // Cloudinary URLs include unescaped commas inside transformation
        // segments; we split on ", " (comma + whitespace) to keep them intact.
        var list = Srcset.Parse(
            "https://res.cloudinary.com/hcti/image/fetch/c_limit,f_auto,w_400/foo.png 400w, " +
            "https://res.cloudinary.com/hcti/image/fetch/c_limit,f_auto,w_800/foo.png 800w");
        list.Should().HaveCount(2);
        list[0].Url.Should().Contain("c_limit,f_auto,w_400");
        list[0].Width.Should().Be(400);
        list[1].Url.Should().Contain("c_limit,f_auto,w_800");
        list[1].Width.Should().Be(800);
    }

    [TestMethod]
    public void Em_units_in_sizes_resolve_against_font_size()
    {
        Srcset.ParseSourceSize("20em", viewportWidthCssPx: 1280, fontSizeCssPx: 16)
            .Should().Be(320);
    }

    [TestMethod]
    public void Vw_units_in_sizes_resolve_against_viewport()
    {
        Srcset.ParseSourceSize("25vw", viewportWidthCssPx: 1200, fontSizeCssPx: 16)
            .Should().Be(300);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/images.html#select-an-image-source", "4.8.4.3")]
    [DataRow(1.0, 100.0, 100.0, 50.0, 100.0)]
    [DataRow(2.0, 120.0, 100.0, 100.0, 120.0)]
    public async Task Device_scale_selects_the_candidate_and_sets_its_density_corrected_size(
        double scale, double densityWidth, double widthDescriptorWidth, double widthDescriptorHeight, double srcFallbackWidth)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"starling-srcset-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // Distinct bitmap sizes make the laid-out box reveal which candidate was fetched.
            WritePng(Path.Combine(dir, "one.png"), 100, 100);
            WritePng(Path.Combine(dir, "two.png"), 240, 240);
            WritePng(Path.Combine(dir, "small.png"), 100, 50);
            WritePng(Path.Combine(dir, "large.png"), 200, 200);
            var fixture = Path.Combine(dir, "page.html");
            File.WriteAllText(fixture,
                "<!doctype html><body style=\"margin:0\">" +
                "<img id=x srcset=\"one.png 1x, two.png 2x\">" +
                "<img id=w sizes=\"100px\" srcset=\"small.png 100w, large.png 200w\">" +
                "<img id=s src=\"one.png\" srcset=\"two.png 2x\">" +
                "</body>");

            var result = await new StarlingEngine().LayoutPageAsync(
                new Uri(fixture).AbsoluteUri,
                new RenderOptions(new ViewportSize(800, 600), 16f) { DeviceScaleFactor = scale },
                CancellationToken.None);

            result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
            using var page = result.Value;
            using var scope = new AssertionScope();
            SizeOf(page.Root, "x").Should().Be((densityWidth, densityWidth));
            SizeOf(page.Root, "w").Should().Be((widthDescriptorWidth, widthDescriptorHeight));
            SizeOf(page.Root, "s").Should().Be((srcFallbackWidth, srcFallbackWidth));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void WritePng(string path, int width, int height)
    {
        PngComparison.WriteSolid(path, width, height, (0, 128, 0, 255));
    }

    private static (double Width, double Height) SizeOf(Box root, string id)
    {
        var stack = new Stack<Box>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var box = stack.Pop();
            if (box.Element?.Id == id)
            {
                return (box.Frame.Width, box.Frame.Height);
            }

            foreach (var child in box.Children)
            {
                stack.Push(child);
            }
        }

        throw new InvalidOperationException($"No box for #{id}.");
    }
}
