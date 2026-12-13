// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Dom;
using Starling.Spec;

namespace Starling.Bindings.Tests;

/// <summary>
/// <c>HTMLCanvasElement.getContext('2d')</c> and the 2D context, driven from
/// script. Pixel checks read back with <c>getImageData</c>: exact for opaque
/// axis-aligned fills, with a tolerance where edges antialias.
/// </summary>
[TestClass]
public sealed class CanvasContextTests
{
    private const string Canvas = "https://html.spec.whatwg.org/multipage/canvas.html";

    private static string[] Run(string script)
    {
        using var page = new SessionPage();
        page.Run(script);
        page.Errors.Should().BeEmpty();
        return page.Log;
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-canvas-getcontext", "4.12.5")]
    public void GetContext_2d_returns_one_context_per_canvas()
    {
        Run("""
            var c = document.createElement('canvas');
            var ctx = c.getContext('2d');
            log([ctx instanceof CanvasRenderingContext2D, c.getContext('2d') === ctx, ctx.canvas === c,
                 c.getContext('webgl'), c.getContext('bitmaprenderer'), 'getContext' in document.createElement('div'),
                 Object.prototype.toString.call(ctx)].join('|'));
            """).Should().Equal("true|true|true|||false|[object CanvasRenderingContext2D]");
    }

    [SpecFact]
    [Spec("webidl", "https://webidl.spec.whatwg.org/#interface-object", "3.7.1")]
    public void Context_interfaces_follow_web_idl()
    {
        Run("""
            function name(f) { try { f(); return 'none'; } catch (e) { return e.constructor.name; } }
            var get = Object.getOwnPropertyDescriptor(CanvasRenderingContext2D.prototype, 'fillStyle');
            log([name(function () { new CanvasRenderingContext2D(); }), name(function () { new CanvasGradient(); }),
                 name(function () { new TextMetrics(); }), typeof get.get, typeof get.set, get.enumerable,
                 ImageData.length, Path2D.length, name(function () { CanvasRenderingContext2D.prototype.fillRect.call({}, 0, 0, 1, 1); }),
                 name(function () { HTMLCanvasElement.prototype.getContext.call(document.createElement('div'), '2d'); })].join('|'));
            """).Should().Equal("TypeError|TypeError|TypeError|function|function|true|2|0|TypeError|TypeError");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-fillrect", "4.12.5.1.14")]
    public void FillRect_paints_exact_pixels()
    {
        Run("""
            var c = document.createElement('canvas');
            c.width = 10; c.height = 10;
            var ctx = c.getContext('2d');
            ctx.fillStyle = '#ff0000';
            ctx.fillRect(2, 2, 4, 4);
            var d = ctx.getImageData(0, 0, 10, 10).data;
            function px(x, y) { var i = (y * 10 + x) * 4; return [d[i], d[i + 1], d[i + 2], d[i + 3]].join(','); }
            log([px(2, 2), px(5, 5), px(6, 5), px(1, 2), d.length, d instanceof Uint8ClampedArray].join('|'));
            """).Should().Equal("255,0,0,255|255,0,0,255|0,0,0,0|0,0,0,0|400|true");
    }

    [SpecFact]
    [Spec("html", Canvas + "#concept-canvas-set-bitmap-dimensions", "4.12.5")]
    public void Setting_a_size_attribute_clears_the_bitmap_and_the_state()
    {
        Run("""
            var c = document.createElement('canvas');
            var ctx = c.getContext('2d');
            log(c.width + 'x' + c.height);
            ctx.fillStyle = 'blue';
            ctx.translate(5, 5);
            ctx.fillRect(0, 0, 10, 10);
            c.width = c.width;
            log([ctx.fillStyle, ctx.getTransform().e, ctx.getImageData(6, 6, 1, 1).data[3]].join('|'));
            c.setAttribute('height', '20');
            log(ctx.getImageData(0, 0, 1, 30).data.length + '|' + c.height);
            """).Should().Equal("300x150", "#000000|0|0", "120|20");
    }

    [SpecFact]
    [Spec("html", Canvas + "#serialisation-of-a-color", "4.12.5.1.4")]
    public void Styles_parse_css_colors_and_serialize_them()
    {
        Run("""
            var ctx = document.createElement('canvas').getContext('2d');
            var out = [];
            ctx.fillStyle = 'rgb(255 128 0)'; out.push(ctx.fillStyle);
            ctx.fillStyle = 'rgba(0, 0, 255, 0.5)'; out.push(ctx.fillStyle);
            ctx.fillStyle = 'hsl(120 100% 25%)'; out.push(ctx.fillStyle);
            ctx.fillStyle = 'not a color'; out.push(ctx.fillStyle);
            ctx.strokeStyle = 'transparent'; out.push(ctx.strokeStyle);
            ctx.shadowColor = 'red'; out.push(ctx.shadowColor);
            var g = ctx.createLinearGradient(0, 0, 1, 0);
            ctx.fillStyle = g; out.push(ctx.fillStyle === g);
            log(out.join('|'));
            """).Should().Equal("#ff8000|rgba(0, 0, 255, 0.5)|#008000|#008000|rgba(0, 0, 0, 0)|#ff0000|true");
    }

    [SpecFact]
    [Spec("html", Canvas + "#transformations", "4.12.5.1.6")]
    public void Transforms_compose_and_round_trip_through_dommatrix()
    {
        Run("""
            var ctx = document.createElement('canvas').getContext('2d');
            ctx.translate(10, 20);
            ctx.scale(2, 3);
            var m = ctx.getTransform();
            var out = [m instanceof DOMMatrix, m.a, m.d, m.e, m.f];
            ctx.save();
            ctx.setTransform(1, 0, 0, 1, 7, 8);
            out.push(ctx.getTransform().e);
            ctx.setTransform({ a: 2, d: 2, e: 1 });
            out.push(ctx.getTransform().a + ',' + ctx.getTransform().e);
            ctx.setTransform();
            out.push(ctx.getTransform().isIdentity);
            ctx.restore();
            out.push(ctx.getTransform().e);
            ctx.translate(NaN, 1);
            out.push(ctx.getTransform().f);
            try { ctx.setTransform(1, 2); } catch (e) { out.push(e.constructor.name); }
            log(out.join('|'));
            """).Should().Equal("true|2|3|10|20|7|2,1|true|10|20|TypeError");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-arc", "4.12.5.1.6")]
    public void Invalid_arguments_throw_the_named_dom_exceptions()
    {
        Run("""
            function name(f) { try { f(); return 'none'; } catch (e) { return e.name; } }
            var c = document.createElement('canvas');
            var ctx = c.getContext('2d');
            var empty = document.createElement('canvas'); empty.width = 0;
            log([name(function () { ctx.arc(0, 0, -1, 0, 1); }),
                 name(function () { ctx.arcTo(0, 0, 1, 1, -1); }),
                 name(function () { ctx.ellipse(0, 0, 1, -1, 0, 0, 1); }),
                 name(function () { ctx.createImageData(0, 1); }),
                 name(function () { ctx.getImageData(0, 0, 0, 1); }),
                 name(function () { ctx.createRadialGradient(0, 0, -1, 0, 0, 1); }),
                 name(function () { ctx.createLinearGradient(0, 0, 1, 0).addColorStop(2, 'red'); }),
                 name(function () { ctx.createLinearGradient(0, 0, 1, 0).addColorStop(0, 'nope'); }),
                 name(function () { ctx.drawImage(empty, 0, 0); }),
                 name(function () { ctx.createPattern(c, 'diagonal'); }),
                 name(function () { ctx.roundRect(0, 0, 1, 1, [1, 2, 3, 4, 5]); }),
                 name(function () { ctx.createLinearGradient(0, 0, Infinity, 0); }),
                 name(function () { ctx.getImageData(0, 0, Infinity, 1); })].join('|'));
            """).Should().Equal("IndexSizeError|IndexSizeError|IndexSizeError|IndexSizeError|IndexSizeError|IndexSizeError|IndexSizeError|SyntaxError|InvalidStateError|SyntaxError|RangeError|TypeError|TypeError");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-fillrect", "4.12.5.1.14")]
    public void Non_finite_arguments_draw_nothing()
    {
        Run("""
            var c = document.createElement('canvas'); c.width = 4; c.height = 4;
            var ctx = c.getContext('2d');
            ctx.fillRect(0, 0, NaN, 4);
            ctx.fillRect(Infinity, 0, 4, 4);
            ctx.moveTo(0, 0); ctx.lineTo(NaN, 4); ctx.lineTo(4, 4); ctx.lineTo(4, 0);
            ctx.lineWidth = -1; ctx.globalAlpha = 2; ctx.shadowBlur = NaN;
            var d = ctx.getImageData(0, 0, 4, 4).data, sum = 0;
            for (var i = 0; i < d.length; i++) sum += d[i];
            log([sum, ctx.lineWidth, ctx.globalAlpha, ctx.shadowBlur].join('|'));
            """).Should().Equal("0|1|1|0");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-putimagedata", "4.12.5.1.17")]
    public void PutImageData_writes_straight_alpha_pixels_inside_the_dirty_rectangle()
    {
        Run("""
            var c = document.createElement('canvas'); c.width = 4; c.height = 4;
            var ctx = c.getContext('2d');
            var img = new ImageData(new Uint8ClampedArray(16), 2, 2);
            for (var i = 0; i < 16; i += 4) { img.data[i] = 200; img.data[i + 1] = 100; img.data[i + 2] = 50; img.data[i + 3] = 128; }
            ctx.putImageData(img, 1, 1, 1, 0, 1, 2);
            var d = ctx.getImageData(0, 0, 4, 4).data;
            function px(x, y) { var i = (y * 4 + x) * 4; return [d[i], d[i + 1], d[i + 2], d[i + 3]].join(','); }
            ctx.globalAlpha = 0.1; ctx.globalCompositeOperation = 'xor';
            ctx.putImageData(img, 0, 0);
            var e = ctx.getImageData(0, 0, 1, 1).data;
            log([px(1, 1), px(2, 1), px(2, 2), [e[0], e[3]].join(','), img.colorSpace, img.width + 'x' + img.height].join('|'));
            """).Should().Equal("0,0,0,0|200,100,50,128|200,100,50,128|200,128|srgb|2x2");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-imagedata", "4.12.5.1.17")]
    public void ImageData_owns_its_script_array()
    {
        Run("""
            var data = new Uint8ClampedArray(8);
            var img = new ImageData(data, 1);
            var made = new ImageData(3, 1, { colorSpace: 'display-p3' });
            var ctx = document.createElement('canvas').getContext('2d');
            var copy = ctx.createImageData(made);
            function name(f) { try { f(); return 'none'; } catch (e) { return e.name; } }
            log([img.data === data, img.data === img.data, img.height, made.data.length, made.colorSpace, made.pixelFormat,
                 copy.width, name(function () { new ImageData(new Uint8ClampedArray(12), 2); }),
                 name(function () { new ImageData(new Uint8ClampedArray(0), 1); })].join('|'));
            """).Should().Equal("true|true|2|12|display-p3|rgba-unorm8|3|IndexSizeError|InvalidStateError");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-path2d", "4.12.5.1.7")]
    public void Path2D_parses_svg_path_data_and_combines_paths()
    {
        Run("""
            var c = document.createElement('canvas'); c.width = 20; c.height = 20;
            var ctx = c.getContext('2d');
            var p = new Path2D('M 2 2 h 6 v 6 h -6 z');
            var q = new Path2D();
            q.addPath(p, { e: 10, f: 10 });
            ctx.fill(q);
            var hole = new Path2D('M0 0H20V20H0Z M5 5H15V15H5Z');
            var d = ctx.getImageData(0, 0, 20, 20).data;
            log([d[(13 * 20 + 13) * 4 + 3], d[(5 * 20 + 5) * 4 + 3], ctx.isPointInPath(p, 4, 4), ctx.isPointInPath(q, 4, 4),
                 ctx.isPointInPath(hole, 10, 10, 'evenodd'), ctx.isPointInPath(hole, 10, 10), new Path2D('M 1 1 L 2 2 oops 3 3') instanceof Path2D].join('|'));
            """).Should().Equal("255|0|true|false|false|true|true");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-clip", "4.12.5.1.15")]
    public void Clip_and_restore_bound_later_fills()
    {
        Run("""
            var c = document.createElement('canvas'); c.width = 10; c.height = 10;
            var ctx = c.getContext('2d');
            ctx.save();
            ctx.rect(0, 0, 5, 10);
            ctx.clip();
            ctx.fillRect(0, 0, 10, 10);
            ctx.restore();
            ctx.fillStyle = 'lime';
            ctx.fillRect(8, 0, 2, 2);
            var d = ctx.getImageData(0, 0, 10, 10).data;
            log([d[3], d[(9 * 10 + 6) * 4 + 3], d[(1 * 10 + 9) * 4 + 1]].join('|'));
            """).Should().Equal("255|0|255");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-createlineargradient", "4.12.5.1.8")]
    public void Linear_gradient_interpolates_across_the_fill()
    {
        // Each pixel samples its center, so pixel 50 of 100 is at t = 0.505.
        Run("""
            var c = document.createElement('canvas'); c.width = 100; c.height = 1;
            var ctx = c.getContext('2d');
            var g = ctx.createLinearGradient(0, 0, 100, 0);
            g.addColorStop(0, 'black'); g.addColorStop(1, 'white');
            ctx.fillStyle = g;
            ctx.fillRect(0, 0, 100, 1);
            var d = ctx.getImageData(0, 0, 100, 1).data;
            log([d[0] < 3, Math.abs(d[50 * 4] - 129) <= 1, d[99 * 4] > 252].join('|'));
            """).Should().Equal("true|true|true");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-drawimage", "4.12.5.1.16")]
    public void DrawImage_copies_another_canvas_in_all_three_forms()
    {
        Run("""
            var src = document.createElement('canvas'); src.width = 2; src.height = 2;
            var s = src.getContext('2d');
            s.fillStyle = 'red'; s.fillRect(0, 0, 1, 2);
            s.fillStyle = 'blue'; s.fillRect(1, 0, 1, 2);
            var c = document.createElement('canvas'); c.width = 8; c.height = 8;
            var ctx = c.getContext('2d');
            ctx.imageSmoothingEnabled = false;
            ctx.drawImage(src, 0, 0);
            ctx.drawImage(src, 0, 2, 4, 2);
            ctx.drawImage(src, 1, 0, 1, 1, 6, 6, 2, 2);
            var d = ctx.getImageData(0, 0, 8, 8).data;
            function px(x, y) { var i = (y * 8 + x) * 4; return [d[i], d[i + 1], d[i + 2], d[i + 3]].join(','); }
            log([px(0, 0), px(1, 1), px(1, 3), px(3, 2), px(7, 7), px(5, 5)].join('|'));
            """).Should().Equal("255,0,0,255|0,0,255,255|255,0,0,255|0,0,255,255|0,0,255,255|0,0,0,0");
    }

    [SpecFact]
    [Spec("html", Canvas + "#security-with-canvas-elements", "4.12.5.4")]
    public void Cross_origin_image_makes_the_canvas_unreadable()
    {
        var pixel = DecodedImage.FromBuffer(1, 1, [0, 255, 0, 255]);
        using var page = new SessionPage(element => element.GetAttribute("id") switch
        {
            "foreign" => new CanvasImageState.Available(new CanvasImage(pixel, OriginClean: false)),
            "local" => new CanvasImageState.Available(new CanvasImage(pixel, OriginClean: true)),
            _ => new CanvasImageState.Pending(),
        });
        page.Run("""
            function name(f) { try { f(); return 'none'; } catch (e) { return e.name; } }
            var local = document.createElement('img'); local.id = 'local'; local.src = 'local.png';
            var foreign = document.createElement('img'); foreign.id = 'foreign'; foreign.src = 'https://other.test/a.png';
            var c = document.createElement('canvas'); c.width = 2; c.height = 2;
            var ctx = c.getContext('2d');
            ctx.drawImage(local, 0, 0);
            var before = ctx.getImageData(0, 0, 1, 1).data[1];
            ctx.drawImage(foreign, 1, 1);
            var copy = document.createElement('canvas').getContext('2d');
            copy.drawImage(c, 0, 0);
            log([before, name(function () { ctx.getImageData(0, 0, 1, 1); }), name(function () { c.toDataURL(); }),
                 name(function () { copy.getImageData(0, 0, 1, 1); })].join('|'));
            """);

        page.Errors.Should().BeEmpty();
        page.Log.Should().Equal("255|SecurityError|SecurityError|SecurityError");
    }

    [SpecFact]
    [Spec("html", Canvas + "#check-the-usability-of-the-image-argument", "4.12.5.1.15")]
    public void Broken_images_throw_and_loading_images_draw_nothing()
    {
        using var page = new SessionPage(element => element.GetAttribute("src") == "bad.png"
            ? new CanvasImageState.Broken()
            : new CanvasImageState.Pending());
        page.Run("""
            function name(f) { try { f(); return 'none'; } catch (e) { return e.name; } }
            var c = document.createElement('canvas'); c.width = 2; c.height = 2;
            var ctx = c.getContext('2d');
            var loading = new Image(); loading.src = 'slow.png';
            var failed = new Image(); failed.src = 'bad.png';
            var empty = new Image();
            log([
              name(function () { ctx.drawImage(loading, 0, 0); }), ctx.createPattern(loading, 'bogus'), ctx.getImageData(0, 0, 1, 1).data[3],
              name(function () { ctx.drawImage(failed, 0, 0); }), name(function () { ctx.createPattern(failed, 'repeat'); }),
              name(function () { ctx.drawImage(empty, 0, 0, 1, 1); }), name(function () { ctx.createPattern(empty, ''); }),
              name(function () { ctx.drawImage(failed, NaN, 0); })
            ].join('|'));
            """);

        page.Errors.Should().BeEmpty();
        page.Log.Should().Equal("none||0|InvalidStateError|InvalidStateError|InvalidStateError|InvalidStateError|none");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-canvas-todataurl", "4.12.5")]
    public void Canvas_serializes_to_png_data_url_and_blob()
    {
        using var page = new SessionPage();
        page.Run("""
            var c = document.createElement('canvas'); c.width = 3; c.height = 2;
            var empty = document.createElement('canvas'); empty.height = 0;
            log((c.toDataURL().slice(0, 22) + '|' + empty.toDataURL() + '|' + c.toDataURL('image/jpeg').slice(0, 23)).replace(/;/g, '+'));
            c.toBlob(function (blob) { log([blob instanceof Blob, blob.type, blob.size > 8].join(',')); });
            log('queued');
            """);
        page.PumpUntilIdle();

        page.Errors.Should().BeEmpty();
        page.Log.Should().Equal("data:image/png+base64,|data:,|data:image/jpeg+base64,", "queued", "true,image/png,true");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-measuretext", "4.12.5.1.10")]
    public void Text_metrics_and_font_follow_the_text_styles()
    {
        Run("""
            var ctx = document.createElement('canvas').getContext('2d');
            var out = [ctx.font];
            ctx.font = '13px Helvetica'; out.push(ctx.font);
            ctx.font = 'italic bold 20px "Open Sans", serif'; out.push(ctx.font);
            ctx.font = 'bogus'; out.push(ctx.font);
            var a = ctx.measureText('x'), b = ctx.measureText('xxxx');
            out.push(a instanceof TextMetrics, b.width > a.width * 3.5, a.actualBoundingBoxAscent > 0, a.alphabeticBaseline);
            ctx.textBaseline = 'top';
            out.push(ctx.measureText('x').alphabeticBaseline < 0);
            ctx.font = '20px sans-serif';
            ctx.textAlign = 'center';
            var m = ctx.measureText('xx');
            out.push(Math.abs(m.actualBoundingBoxLeft - m.actualBoundingBoxRight) < 2);
            ctx.letterSpacing = '5px'; out.push(ctx.letterSpacing, ctx.measureText('xx').width > m.width + 9);
            log(out.join('|'));
            """).Should().Equal("10px sans-serif|13px Helvetica|italic bold 20px \"Open Sans\", serif|italic bold 20px \"Open Sans\", serif|true|true|true|0|true|true|5px|true");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-font", "4.12.5.1.10")]
    public void Font_keeps_numeric_weights_stretch_and_oblique_angles()
    {
        Run("""
            var ctx = document.createElement('canvas').getContext('2d');
            var out = [];
            ctx.font = 'oblique 10deg 450.5 condensed 20px serif'; out.push(ctx.font);
            ctx.font = 'oblique 14deg 20px serif'; out.push(ctx.font);
            ctx.font = 'oblique 100deg 20px serif'; out.push(ctx.font);
            log(out.join('|'));
            """).Should().Equal("oblique 10deg 450.5 condensed 20px serif|oblique 20px serif|oblique 20px serif");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-filltext", "4.12.5.1.10")]
    public void FillText_draws_glyphs_at_the_baseline()
    {
        Run("""
            var c = document.createElement('canvas'); c.width = 60; c.height = 30;
            var ctx = c.getContext('2d');
            ctx.font = '20px sans-serif';
            ctx.fillText('HH', 5, 25);
            var d = ctx.getImageData(0, 0, 60, 30).data, above = 0, glyph = 0;
            for (var y = 0; y < 30; y++) for (var x = 0; x < 60; x++) {
                var a = d[(y * 60 + x) * 4 + 3];
                if (a > 128) { if (y > 26) above++; else glyph++; }
            }
            log(glyph > 40 && above === 0);
            """).Should().Equal("true");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-setlinedash", "4.12.5.1.5")]
    public void Line_styles_validate_their_values()
    {
        Run("""
            var ctx = document.createElement('canvas').getContext('2d');
            ctx.setLineDash([1, 2, 3]);
            var out = [ctx.getLineDash().join(',')];
            ctx.setLineDash([1, -1]); out.push(ctx.getLineDash().length);
            ctx.lineCap = 'round'; ctx.lineCap = 'bogus'; out.push(ctx.lineCap);
            ctx.globalCompositeOperation = 'multiply'; ctx.globalCompositeOperation = 'clear'; out.push(ctx.globalCompositeOperation);
            ctx.imageSmoothingQuality = 'high'; out.push(ctx.imageSmoothingQuality);
            out.push(ctx.isContextLost(), JSON.stringify(ctx.getContextAttributes()));
            log(out.join('|'));
            """).Should().Equal("1,2,3,1,2,3|6|round|multiply|high|false|{\"alpha\":true,\"colorSpace\":\"srgb\",\"colorType\":\"unorm8\",\"desynchronized\":false,\"willReadFrequently\":false}");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-ispointinstroke", "4.12.5.1.15")]
    public void Stroke_paints_and_hit_tests_its_outline()
    {
        Run("""
            var c = document.createElement('canvas'); c.width = 20; c.height = 20;
            var ctx = c.getContext('2d');
            ctx.lineWidth = 4;
            ctx.beginPath(); ctx.moveTo(0, 10); ctx.lineTo(20, 10);
            ctx.stroke();
            var d = ctx.getImageData(0, 0, 20, 20).data;
            log([d[(9 * 20 + 10) * 4 + 3], d[(5 * 20 + 10) * 4 + 3], ctx.isPointInStroke(10, 11), ctx.isPointInStroke(10, 14)].join('|'));
            """).Should().Equal("255|0|true|false");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-roundrect", "4.12.5.1.6")]
    public void Arcs_and_round_rects_fill_their_curves()
    {
        // The corner pixel of a round rect stays empty; the circle's center fills.
        Run("""
            var c = document.createElement('canvas'); c.width = 40; c.height = 20;
            var ctx = c.getContext('2d');
            ctx.beginPath(); ctx.roundRect(0, 0, 20, 20, 8); ctx.fill();
            ctx.beginPath(); ctx.arc(30, 10, 5, 0, Math.PI * 2); ctx.fill();
            var d = ctx.getImageData(0, 0, 40, 20).data;
            function a(x, y) { return d[(y * 40 + x) * 4 + 3]; }
            log([a(0, 0), a(10, 10), a(30, 10), a(36, 10), a(24, 3)].join('|'));
            """).Should().Equal("0|255|255|0|0");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-createimagedata", "4.12.5.1.17")]
    public void Pixel_buffers_have_a_size_limit()
    {
        Run("""
            function name(f) { try { f(); return 'none'; } catch (e) { return e.constructor.name; } }
            var ctx = document.createElement('canvas').getContext('2d');
            var huge = document.createElement('canvas'); huge.width = 100000; huge.height = 100000;
            huge.getContext('2d').fillRect(0, 0, 10, 10);
            log([name(function () { ctx.createImageData(5000, 5000); }), name(function () { new ImageData(5000, 5000); }),
                 name(function () { ctx.getImageData(0, 0, 5000, 5000); }), huge.toDataURL(), ctx.createImageData(4096, 4096).width].join('|'));
            """).Should().Equal("RangeError|RangeError|RangeError|data:,|4096");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-path2d-addpath", "4.12.5.1.7")]
    public void Path_growth_stops_at_the_point_limit()
    {
        // Doubling the path stops once it would pass 2^18 points, so the last
        // square added starts at x = 2^14.
        Run("""
            var ctx = document.createElement('canvas').getContext('2d');
            var p = new Path2D();
            p.rect(0, 0, 1, 1);
            for (var i = 0; i < 30; i++) p.addPath(p, { e: Math.pow(2, i) });
            var last = -1; for (var k = 0; k < 30; k++) { if (ctx.isPointInPath(p, Math.pow(2, k) + 0.5, 0.5)) last = k; } log(last);
            """).Should().Equal("14");
    }

    [SpecFact]
    [Spec("html", Canvas + "#shadows", "4.12.5.1.19")]
    public void Extreme_shadows_still_draw_the_shape()
    {
        Run("""
            var c = document.createElement('canvas'); c.width = 10; c.height = 10;
            var ctx = c.getContext('2d');
            ctx.shadowColor = 'blue'; ctx.shadowBlur = 1e9; ctx.shadowOffsetX = 1e300; ctx.shadowOffsetY = -1e300;
            ctx.fillStyle = 'red';
            ctx.fillRect(0, 0, 5, 5);
            var d = ctx.getImageData(0, 0, 10, 10).data;
            log([d[0], d[2], d[3], d[(9 * 10 + 9) * 4 + 3]].join('|'));
            """).Should().Equal("255|0|255|0");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-measuretext", "4.12.5.1.10")]
    public void Huge_fonts_measure_in_proportion()
    {
        Run("""
            var c = document.createElement('canvas'); c.width = 10; c.height = 10;
            var ctx = c.getContext('2d');
            ctx.font = '1000px sans-serif';
            var small = ctx.measureText('W').width;
            ctx.font = '100000px sans-serif';
            var large = ctx.measureText('W').width;
            ctx.fillText('W', -20000, 50000);
            log([ctx.font, Math.abs(large / small - 100) < 0.5].join('|'));
            """).Should().Equal("100000px sans-serif|true");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-setlinedash", "4.12.5.1.4")]
    public void Dense_dashes_and_wide_lines_stay_cheap()
    {
        Run("""
            var c = document.createElement('canvas'); c.width = 20; c.height = 20;
            var ctx = c.getContext('2d');
            ctx.setLineDash([1e-6]);
            ctx.lineWidth = 4;
            ctx.beginPath(); ctx.moveTo(0, 10); ctx.lineTo(1e7, 10);
            ctx.stroke();
            var dashed = [ctx.getImageData(5, 10, 1, 1).data[3], ctx.isPointInStroke(5, 10)];
            ctx.setLineDash([]);
            ctx.lineWidth = 1e300;
            var wide = ctx.isPointInStroke(5, 0);
            ctx.stroke();
            log(dashed.concat([wide, ctx.getImageData(19, 0, 1, 1).data[3]]).join('|'));
            """).Should().Equal("255|true|true|255");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-canvas-getcontext", "4.12.5")]
    public void Frame_documents_get_a_2d_context()
    {
        Run("""
            var frame = document.createElement('iframe');
            document.body.appendChild(frame);
            var ctx = frame.contentWindow.document.createElement('canvas').getContext('2d');
            log(ctx instanceof frame.contentWindow.CanvasRenderingContext2D);
            """).Should().Equal("true");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-drawimage", "4.12.5.1.16")]
    public void Images_draw_at_their_natural_size_when_decoded_smaller()
    {
        // Two buffer pixels, red then blue, for a 4 by 2 natural image.
        var red = new byte[] { 255, 0, 0, 255, 0, 0, 255, 255 };
        using var decoded = DecodedImage.CreatePooled(2, 1, 4, 2, pixels => red.CopyTo(pixels));
        using var page = new SessionPage(_ => new CanvasImageState.Available(new CanvasImage(decoded, OriginClean: true)));
        page.Run("""
            var img = new Image(); img.src = 'big.png';
            var c = document.createElement('canvas'); c.width = 8; c.height = 4;
            var ctx = c.getContext('2d');
            ctx.imageSmoothingEnabled = false;
            ctx.drawImage(img, 0, 0);
            function px(x, y) { var d = ctx.getImageData(x, y, 1, 1).data; return d[0] + ',' + d[2] + ',' + d[3]; }
            var out = [px(1, 1), px(2, 1), px(4, 1)];
            ctx.clearRect(0, 0, 8, 4);
            ctx.fillStyle = ctx.createPattern(img, 'repeat');
            ctx.fillRect(0, 0, 8, 4);
            out.push(px(5, 0), px(6, 0));
            log(out.join('|'));
            """);

        page.Errors.Should().BeEmpty();
        page.Log.Should().Equal("255,0,255|0,255,255|0,0,0|255,0,255|0,255,255");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/imagebitmap-and-animations.html#dom-createimagebitmap", "8.10")]
    public void Image_bitmaps_copy_crop_resize_and_close()
    {
        using var page = new SessionPage();
        page.Run("""
            var c = document.createElement('canvas'); c.width = 2; c.height = 2;
            var ctx = c.getContext('2d');
            ctx.fillStyle = 'red'; ctx.fillRect(0, 0, 2, 1);
            ctx.fillStyle = 'blue'; ctx.fillRect(0, 1, 2, 1);
            var out = [];
            function px(context, x, y) { var d = context.getImageData(x, y, 1, 1).data; return d[0] + ',' + d[2] + ',' + d[3]; }
            Promise.all([
              createImageBitmap(c),
              createImageBitmap(c, 0, 0, 2, 2, { imageOrientation: 'flipY', resizeWidth: 4, resizeQuality: 'pixelated' }),
              createImageBitmap(c, 1, 1, -2, -2, { resizeHeight: 6 }),
              createImageBitmap(new ImageData(new Uint8ClampedArray([0, 255, 0, 255]), 1)),
              createImageBitmap(new Blob(['<svg xmlns="http://www.w3.org/2000/svg" width="3" height="2"><rect width="3" height="2" fill="lime"/></svg>'], { type: 'image/svg+xml' }))
            ]).then(function (bitmaps) {
              var copy = bitmaps[0], flipped = bitmaps[1], cropped = bitmaps[2];
              ctx.clearRect(0, 0, 2, 2);
              out.push(copy instanceof ImageBitmap, copy.width + 'x' + copy.height, flipped.width + 'x' + flipped.height, cropped.width + 'x' + cropped.height);
              var target = document.createElement('canvas'); target.width = 8; target.height = 8;
              var t = target.getContext('2d');
              t.drawImage(copy, 0, 0);
              out.push(px(t, 0, 0), px(t, 1, 1));
              t.drawImage(flipped, 0, 0);
              out.push(px(t, 0, 0), px(t, 3, 3));
              t.clearRect(0, 0, 8, 8);
              t.drawImage(cropped, 0, 0);
              out.push(px(t, 1, 1), px(t, 4, 4));
              t.drawImage(bitmaps[3], 0, 0);
              out.push(t.getImageData(0, 0, 1, 1).data[1], bitmaps[4].width + 'x' + bitmaps[4].height);
              copy.close();
              out.push(copy.width, name(function () { t.drawImage(copy, 0, 0); }), name(function () { t.createPattern(copy, 'repeat'); }));
              log(out.join('|'));
            });
            function name(f) { try { f(); return 'none'; } catch (e) { return e.name; } }
            """);
        page.PumpUntilIdle();

        page.Errors.Should().BeEmpty();
        page.Log.Should().Equal("true|2x2|4x4|6x6|255,0,255|0,255,255|0,255,255|255,0,255|0,0,0|255,0,255|255|3x2|0|InvalidStateError|InvalidStateError");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/imagebitmap-and-animations.html#dom-createimagebitmap", "8.10")]
    public void Image_bitmap_failures_reject_the_promise()
    {
        var pixel = DecodedImage.FromBuffer(1, 1, [0, 255, 0, 255]);
        using var page = new SessionPage(element => element.GetAttribute("src") == "foreign.png"
            ? new CanvasImageState.Available(new CanvasImage(pixel, OriginClean: false))
            : new CanvasImageState.Pending());
        page.Run("""
            var c = document.createElement('canvas'); c.width = 2; c.height = 2;
            var loading = new Image(); loading.src = 'slow.png';
            var foreign = new Image(); foreign.src = 'foreign.png';
            function outcome(p) { return p.then(function () { return 'resolved'; }, function (e) { return e.name; }); }
            Promise.all([
              outcome(createImageBitmap(c, 0, 0, 0, 1)),
              outcome(createImageBitmap(c, { resizeWidth: 0 })),
              outcome(createImageBitmap(loading)),
              outcome(createImageBitmap(new Image())),
              outcome(createImageBitmap(document.createElement('div'))),
              outcome(createImageBitmap(c, 0, 0)),
              outcome(createImageBitmap(c, { imageOrientation: 'none' })),
              outcome(createImageBitmap(new Blob(['not an image']))),
              outcome(createImageBitmap(c, { resizeWidth: 100000 })),
              createImageBitmap(foreign).then(function (bitmap) {
                var t = document.createElement('canvas').getContext('2d');
                t.drawImage(bitmap, 0, 0);
                try { t.getImageData(0, 0, 1, 1); return 'readable'; } catch (e) { return e.name; }
              })
            ]).then(function (results) { log(results.join('|')); });
            """);
        page.PumpUntilIdle();

        page.Errors.Should().BeEmpty();
        page.Log.Should().Equal("RangeError|InvalidStateError|InvalidStateError|InvalidStateError|TypeError|TypeError|TypeError|InvalidStateError|InvalidStateError|SecurityError");
    }

    [SpecFact]
    [Spec("html", Canvas + "#the-offscreencanvas-interface", "4.12.5.3")]
    public void Offscreen_canvases_draw_transfer_and_encode()
    {
        var pixel = DecodedImage.FromBuffer(1, 1, [0, 255, 0, 255]);
        using var page = new SessionPage(_ => new CanvasImageState.Available(new CanvasImage(pixel, OriginClean: false)));
        page.Run("""
            function name(f) { try { f(); return 'none'; } catch (e) { return e.name; } }
            function px(context, x, y) { var d = context.getImageData(x, y, 1, 1).data; return d[0] + ',' + d[2] + ',' + d[3]; }
            var oc = new OffscreenCanvas(4, 3);
            var ctx = oc.getContext('2d');
            var out = [Object.prototype.toString.call(oc), oc instanceof EventTarget, oc.width + 'x' + oc.height,
              ctx instanceof OffscreenCanvasRenderingContext2D, ctx.canvas === oc, oc.getContext('2d') === ctx, oc.getContext('webgl'),
              name(function () { oc.getContext('bogus'); }), name(function () { new OffscreenCanvas(-1, 1); }),
              name(function () { OffscreenCanvas(1, 1); }), name(function () { new OffscreenCanvasRenderingContext2D(); })];
            ctx.fillStyle = 'red'; ctx.fillRect(0, 0, 4, 3);
            out.push(px(ctx, 1, 1));
            var target = document.createElement('canvas').getContext('2d');
            target.drawImage(oc, 0, 0);
            out.push(px(target, 3, 2));
            var bitmap = oc.transferToImageBitmap();
            out.push(bitmap.width + 'x' + bitmap.height, px(ctx, 1, 1));
            ctx.fillStyle = 'blue'; ctx.fillRect(0, 0, 1, 1);
            target.clearRect(0, 0, 10, 10); target.drawImage(bitmap, 0, 0);
            out.push(px(target, 0, 0));
            oc.width = 2;
            out.push(oc.width, ctx.fillStyle, px(ctx, 0, 0));
            out.push(name(function () { new OffscreenCanvas(1, 1).transferToImageBitmap(); }));
            var tainted = new OffscreenCanvas(1, 1), t = tainted.getContext('2d');
            var img = new Image(); img.src = 'foreign.png';
            t.drawImage(img, 0, 0);
            function outcome(p) { return p.then(function (blob) { return blob.type + ':' + (blob.size > 0); }, function (e) { return e.name; }); }
            Promise.all([outcome(oc.convertToBlob()), outcome(oc.convertToBlob({ type: 'image/jpeg', quality: 0.5 })),
                         outcome(tainted.convertToBlob()), outcome(new OffscreenCanvas(0, 1).convertToBlob())])
              .then(function (results) { log(out.concat(results).join('|')); });
            """);
        page.PumpUntilIdle();

        page.Errors.Should().BeEmpty();
        page.Log.Should().Equal(
            "[object OffscreenCanvas]|true|4x3|true|true|true||TypeError|TypeError|TypeError|TypeError|255,0,255|255,0,255|4x3|0,0,0|255,0,255"
            + "|2|#000000|0,0,0|InvalidStateError|image/png:true|image/jpeg:true|SecurityError|IndexSizeError");
    }

    [SpecFact]
    [Spec("html", Canvas + "#dom-context-2d-settransform-matrix", "4.12.5.1.6")]
    public void Matrix_arguments_accept_dommatrix_objects_and_other_sources_throw()
    {
        using var page = new SessionPage();
        page.Run("""
            function name(f) { try { f(); return 'none'; } catch (e) { return e.name; } }
            var c = document.createElement('canvas'); c.width = 4; c.height = 4;
            var ctx = c.getContext('2d');
            ctx.setTransform(new DOMMatrix([2, 0, 0, 2, 1, 0]));
            var out = [ctx.getTransform().a + ',' + ctx.getTransform().e];
            ctx.resetTransform();
            var p = new Path2D(); p.rect(0, 0, 1, 1);
            var moved = new Path2D(); moved.addPath(p, new DOMMatrix().translate(2, 2));
            out.push(ctx.isPointInPath(moved, 2.5, 2.5), ctx.isPointInPath(moved, 0.5, 0.5));
            var source = document.createElement('canvas'); source.width = 1; source.height = 1;
            var pattern = ctx.createPattern(source, 'repeat');
            out.push(name(function () { pattern.setTransform(new DOMMatrixReadOnly([1, 0, 0, 1, 3, 3])); }));
            // A 3D matrix converts as a DOMMatrix2DInit, which reads only its 2D members.
            out.push(name(function () { ctx.setTransform(new DOMMatrix([1, 0, 5, 0, 0, 1, 0, 0, 0, 0, 1, 0, 7, 0, 0, 1])); }), ctx.getTransform().e);
            var svgImage = document.createElementNS('http://www.w3.org/2000/svg', 'image');
            out.push(name(function () { ctx.drawImage(svgImage, 0, 0); }));
            log(out.join('|'));
            """);

        page.Errors.Should().BeEmpty();
        page.Log.Should().Equal("2,1|true|false|none|none|7|TypeError");
    }

    [SpecFact]
    [Spec("html", Canvas + "#the-offscreencanvas-interface", "4.12.5.3")]
    public void Oversized_offscreen_canvases_and_image_blobs_stay_within_the_caps()
    {
        using var page = new SessionPage();
        page.Run("""
            var oc = new OffscreenCanvas(100000, 100000);
            var ctx = oc.getContext('2d');
            ctx.fillRect(0, 0, 10, 10);
            var out = [oc.width, ctx.getImageData(0, 0, 1, 1).data[3]];
            function outcome(p) { return p.then(function (v) { return 'resolved'; }, function (e) { return e.name; }); }
            var svg = '<svg xmlns="http://www.w3.org/2000/svg" width="100000" height="100000"><rect width="10" height="10"/></svg>';
            Promise.all([outcome(oc.convertToBlob()), outcome(createImageBitmap(oc)),
                         createImageBitmap(new Blob([svg], { type: 'image/svg+xml' })).then(function (b) { return Math.max(b.width, b.height) <= 4096; })])
              .then(function (results) { log(out.concat(results).join('|')); });
            """);
        page.PumpUntilIdle();

        page.Errors.Should().BeEmpty();
        page.Log.Should().Equal("100000|0|EncodingError|InvalidStateError|true");
    }

    [SpecFact]
    [Spec("html", Canvas + "#security-with-canvas-elements", "4.12.5.4")]
    public void Tainted_styles_taint_new_bitmaps_and_only_resizing_cleans_the_canvas()
    {
        var pixel = DecodedImage.FromBuffer(1, 1, [0, 255, 0, 255]);
        using var page = new SessionPage(_ => new CanvasImageState.Available(new CanvasImage(pixel, OriginClean: false)));
        page.Run("""
            function read(context) { try { context.getImageData(0, 0, 1, 1); return 'readable'; } catch (e) { return e.name; } }
            var foreign = new Image(); foreign.src = 'https://other.test/a.png';
            var out = [];

            function offscreen(after) {
              var oc = new OffscreenCanvas(2, 2), ctx = oc.getContext('2d');
              var pattern = ctx.createPattern(foreign, 'repeat');
              after(oc, ctx, pattern);
              ctx.fillRect(0, 0, 2, 2);
              return read(ctx);
            }
            out.push(offscreen(function (oc, ctx, pattern) { ctx.fillStyle = pattern; oc.transferToImageBitmap(); }));
            out.push(offscreen(function (oc, ctx, pattern) { ctx.save(); ctx.fillStyle = pattern; ctx.save(); ctx.fillStyle = 'red'; oc.transferToImageBitmap(); ctx.restore(); }));
            out.push(offscreen(function (oc, ctx, pattern) { ctx.strokeStyle = pattern; oc.transferToImageBitmap(); ctx.lineWidth = 4; ctx.strokeRect(0, 0, 2, 2); }));
            out.push(offscreen(function (oc, ctx, pattern) { ctx.fillStyle = pattern; ctx.reset(); }));
            out.push(offscreen(function (oc, ctx, pattern) { ctx.fillStyle = pattern; oc.width = 3; }));
            out.push(offscreen(function (oc, ctx, pattern) { ctx.drawImage(foreign, 0, 0); oc.transferToImageBitmap(); }));
            out.push(offscreen(function (oc, ctx, pattern) { ctx.fillStyle = pattern; oc.transferToImageBitmap(); ctx.fillText('x', 0, 2); }));

            function element(after) {
              var c = document.createElement('canvas'); c.width = 2; c.height = 2;
              var ctx = c.getContext('2d');
              var pattern = ctx.createPattern(foreign, 'repeat');
              after(c, ctx, pattern);
              ctx.fillRect(0, 0, 2, 2);
              return read(ctx);
            }
            out.push(element(function (c, ctx, pattern) { ctx.fillStyle = pattern; ctx.reset(); }));
            out.push(element(function (c, ctx, pattern) { ctx.save(); ctx.fillStyle = pattern; c.width = 3; ctx.restore(); }));
            out.push(element(function (c, ctx, pattern) { ctx.drawImage(foreign, 0, 0); c.height = 5; }));

            var oc = new OffscreenCanvas(1, 1), octx = oc.getContext('2d');
            octx.drawImage(foreign, 0, 0);
            var bitmap = oc.transferToImageBitmap();
            var copy = document.createElement('canvas').getContext('2d');
            copy.drawImage(bitmap, 0, 0);
            out.push(read(copy));
            var patterned = new OffscreenCanvas(1, 1), pctx = patterned.getContext('2d');
            pctx.fillStyle = pctx.createPattern(foreign, 'repeat');
            patterned.transferToImageBitmap();
            pctx.fillRect(0, 0, 1, 1);
            var tainted = copy.createPattern(patterned.transferToImageBitmap(), 'repeat');
            var target = new OffscreenCanvas(1, 1).getContext('2d');
            target.fillStyle = tainted;
            out.push(read(target));
            log(out.join('|'));
            """);

        page.Errors.Should().BeEmpty();
        page.Log.Should().Equal(
            "SecurityError|SecurityError|SecurityError|SecurityError|readable|readable|SecurityError|"
            + "SecurityError|readable|readable|SecurityError|SecurityError");
    }
}
