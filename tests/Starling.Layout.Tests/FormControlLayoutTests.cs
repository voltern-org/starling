using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Layout.Text;
using Starling.Spec;
using Starling.Css.PropertiesValues;
namespace Starling.Layout.Tests;

/// <summary>
/// Verifies that legacy form controls (&lt;input&gt;, &lt;button&gt;) render as
/// visible, sized boxes — Google's homepage and similar legacy forms rely on
/// this. Don't check pixel-perfect dimensions; just that the controls are
/// non-degenerate and that user-supplied labels/values land in the box tree.
/// </summary>
[TestClass]
public sealed class FormControlLayoutTests
{
    private static LayoutEngine NewEngine() => new(new StyleEngine(new CustomPropertyRegistry()));

    private static BlockBox Layout(string html, Size viewport)
        => NewEngine().LayoutDocument(HtmlParser.Parse(html), viewport);

    [TestMethod]
    public void Text_input_with_no_attributes_has_visible_width_and_height()
    {
        var root = Layout("<body><input type=\"text\"></body>", new Size(800, 600));
        var input = FindBox(root, "input");
        input.Should().NotBeNull();
        // Default HTML size=20 → ~10 char-widths at 13px font ≈ 70+ px.
        input!.Frame.Width.Should().BeGreaterThan(40);
        input.Frame.Height.Should().BeGreaterThan(10);
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-text-entry-widget", section: "15.5.15")]
    [Spec("css-sizing-3", "https://www.w3.org/TR/css-sizing-3/#min-content-zero", section: "5.2.2")]
    [Spec("css-flexbox-1", "https://www.w3.org/TR/css-flexbox-1/#min-size-auto", section: "4.5")]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#min-size-auto", section: "6.6")]
    public void Blockified_text_input_keeps_its_intrinsic_size()
    {
        // Chrome gives every blockified input the size of the inline one
        // (179x21 at its UA font): a block, abspos or flex item, a long value
        // on one line, and the minimum of a 1fr column or a flex:1 item.
        // min-width:0 and a compressible percentage width give no minimum.
        var root = Layout(
            """
            <body style="margin:0">
            <p><input id=ref></p>
            <div style="width:400px"><input id=block style="display:block"></div>
            <div style="width:400px"><input id=long style="display:block" value="a much longer value than twenty characters typed into the field"></div>
            <div style="position:relative;width:400px;height:30px"><input id=abs style="position:absolute"></div>
            <div style="display:flex;width:400px"><input id=flex></div>
            <div style="display:flex;width:100px"><input id=grow style="flex:1"><div style="width:10px"></div></div>
            <div style="display:flex;width:100px"><input id=growzero style="flex:1;min-width:0"><div style="width:10px"></div></div>
            <div style="display:flex;width:100px"><input id=growpct style="flex:1;width:100%"><div style="width:10px"></div></div>
            <div style="display:grid;width:400px;grid-template-columns:repeat(6,1fr)"><input id=col><div id=colnext></div></div>
            <div style="display:grid;width:400px;grid-template-columns:repeat(6,1fr)"><input style="width:100%"><div id=pctnext></div></div>
            <div style="display:grid;width:400px;grid-template-columns:repeat(6,1fr)"><input style="min-width:0"><div id=zeronext></div></div>
            </body>
            """, new Size(800, 600));

        var reference = ById(root, "ref").Frame;
        reference.Width.Should().BeGreaterThan(100);
        string[] intrinsic = ["block", "long", "abs", "flex", "grow", "col"];
        intrinsic.Select(id => ById(root, id).Frame.Width).Should().AllBeEquivalentTo(reference.Width);
        string[] oneLine = ["block", "long", "abs"];
        oneLine.Select(id => ById(root, id).Frame.Height).Should().AllBeEquivalentTo(reference.Height);
        ById(root, "growzero").Frame.Width.Should().Be(90);
        ById(root, "growpct").Frame.Width.Should().Be(90);
        ById(root, "colnext").Frame.X.Should().Be(reference.Width);
        ById(root, "colnext").Frame.Width.Should().BeApproximately((400 - reference.Width) / 5, 0.01);
        ById(root, "pctnext").Frame.X.Should().BeApproximately(400d / 6, 0.01);
        ById(root, "zeronext").Frame.X.Should().BeApproximately(400d / 6, 0.01);
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#form-controls", section: "15.3.11")]
    [Spec("css-ui-4", "https://www.w3.org/TR/css-ui-4/#box-sizing", section: "4.1")]
    public void Buttons_selects_and_check_controls_size_their_border_box()
    {
        // Chrome's UA sheet gives these controls box-sizing: border-box, so a
        // specified width or height is the border-box size.
        var root = Layout(
            """
            <body style="margin:0">
            <div style="display:flex"><button id=flexbtn style="height:40px">Sign up</button></div>
            <p><button id=btn style="width:100px;height:40px">Go</button></p>
            <p><input id=submit type=submit style="width:100px;height:40px"></p>
            <p><input id=reset type=reset style="width:100px;height:40px"></p>
            <p><input id=plain type=button style="width:100px;height:40px"></p>
            <p><select id=sel style="width:100px;height:40px"><option>a</option></select></p>
            <p><input id=check type=checkbox><input id=radio type=radio></p>
            <p><input id=text style="width:100px;height:40px"></p>
            </body>
            """, new Size(800, 600));

        ById(root, "flexbtn").Frame.Height.Should().Be(40);
        string[] fixedSize = ["btn", "submit", "reset", "plain", "sel"];
        fixedSize.Select(id => (ById(root, id).Frame.Width, ById(root, id).Frame.Height)).Should().AllBeEquivalentTo((100d, 40d));
        string[] glyphs = ["check", "radio"];
        glyphs.Select(id => (ById(root, id).Frame.Width, ById(root, id).Frame.Height)).Should().AllBeEquivalentTo((13d, 13d));
        var text = ById(root, "text");
        (text.Frame.Width, text.Frame.Height).Should().Be((100 + text.Padding.Horizontal + text.Border.Horizontal, 40 + text.Padding.Vertical + text.Border.Vertical), "a text input keeps content-box sizing");
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#form-controls", section: "15.3.11")]
    public void Checkbox_and_radio_take_chrome_ua_margins()
    {
        // Chrome: checkbox margin 3px 3px 3px 4px, radio 3px 3px 0 5px.
        var root = Layout(
            """<body style="margin:0"><p style="margin:0"><input id=check type=checkbox><input id=radio type=radio></p></body>""",
            new Size(800, 600));

        ById(root, "check").Frame.X.Should().Be(4);
        ById(root, "radio").Frame.X.Should().Be(4 + 13 + 3 + 5);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#propdef-vertical-align", section: "10.8.1")]
    [DataRow("checkbox")]
    [DataRow("radio")]
    public void Check_control_border_box_bottom_sits_on_the_baseline(string type)
    {
        // A 16px/30px line has its baseline at 12.8 + floor((30 - 19.2) / 2)
        // = 17.8. Chrome puts the 13px border box's bottom there; the bottom
        // margin hangs below the baseline.
        var root = Layout(
            $"""<body style="margin:0"><p id=p style="margin:0;font:16px/30px serif">x<input id=c type={type}></p></body>""",
            new Size(800, 600));

        ById(root, "c").Frame.Y.Should().BeApproximately(17.8 - 13, 0.01);
        ById(root, "p").Frame.Height.Should().Be(30);
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#button-layout", section: "15.5.4")]
    [Spec("css-sizing-3", "https://www.w3.org/TR/css-sizing-3/#valdef-width-fit-content", section: "3.2")]
    public void Blockified_button_takes_its_fit_content_width()
    {
        // Chrome: a block-level button or button-type input in a 400px block
        // is as wide as its label, not as wide as the block. A long button
        // label wraps at the block width; an input's label stays on one line.
        const string longLabel = "a much longer label than four hundred pixels can hold on a single line of text in this box";
        var root = Layout(
            $"""
            <body style="margin:0">
            <p><input id=ref type=submit value=Send><button id=refbtn>Send</button></p>
            <div style="width:400px"><input id=submit type=submit style="display:block" value=Send></div>
            <div style="width:400px"><input id=plain type=button style="display:block" value=Send></div>
            <div style="width:400px"><button id=btn style="display:block">Send</button></div>
            <div style="width:400px"><input id=reset type=reset style="display:block"><input id=resetref type=reset></div>
            <div style="width:400px"><input id=longinput type=submit style="display:block" value="{longLabel}"></div>
            <div style="width:400px"><button id=longbtn style="display:block">{longLabel}</button></div>
            </body>
            """, new Size(800, 600));

        var reference = ById(root, "ref").Frame;
        reference.Width.Should().BeLessThan(100);
        ById(root, "submit").Frame.Width.Should().Be(reference.Width);
        ById(root, "plain").Frame.Width.Should().Be(reference.Width);
        ById(root, "btn").Frame.Width.Should().Be(ById(root, "refbtn").Frame.Width);
        ById(root, "reset").Frame.Width.Should().Be(ById(root, "resetref").Frame.Width);
        ById(root, "longinput").Frame.Width.Should().BeGreaterThan(400);
        ById(root, "longinput").Frame.Height.Should().Be(reference.Height, "an input's label does not wrap");
        ById(root, "longbtn").Frame.Width.Should().Be(400);
        ById(root, "longbtn").Frame.Height.Should().BeGreaterThan(reference.Height, "a button's label wraps at the block width");
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-text-entry-widget", section: "15.5.4")]
    [DataRow("")]
    [DataRow("display:block;")]
    public void Text_input_is_one_line_tall(string display)
    {
        // Chrome: a 14px line plus the 3px block edges gives a 20px field,
        // with or without a value.
        var root = Layout(
            $"""
            <body style="margin:0">
            <div><input id=empty style="{display}line-height:14px"></div>
            <div><input id=filled style="{display}line-height:14px" value="abc"></div>
            </body>
            """, new Size(800, 600));

        (ById(root, "empty").Frame.Height, ById(root, "filled").Frame.Height).Should().Be((20d, 20d));
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-text-entry-widget", section: "15.5.15")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-range-control", section: "15.5.13")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-colour-well", section: "15.5.11")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-file-upload-control", section: "15.5.12")]
    public void Number_range_file_and_color_inputs_take_their_widget_widths()
    {
        // Chrome: a number field is as wide as a text field; a range track is
        // 129px with no padding or border; a file control is 34 "0" advances
        // with no padding or border; a color well is a 50x27 border box.
        var root = Layout(
            """
            <body style="margin:0">
            <div><input id=text></div>
            <div><input id=number type=number></div>
            <div><input id=range type=range></div>
            <div><input id=file type=file></div>
            <div><input id=color type=color></div>
            </body>
            """, new Size(800, 600));

        var zero = DefaultTextMeasurer.Instance.MeasureWidth("0", 40d / 3, FontSpec.Default);
        ById(root, "number").Frame.Width.Should().Be(ById(root, "text").Frame.Width);
        ById(root, "range").Frame.Width.Should().Be(129);
        ById(root, "file").Frame.Width.Should().BeApproximately(Math.Ceiling(34 * zero), 0.01);
        (ById(root, "color").Frame.Width, ById(root, "color").Frame.Height).Should().Be((50d, 27d));
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#form-controls", section: "15.3.10")]
    [DataRow("input", "")]
    [DataRow("button", "Go")]
    [DataRow("input type=submit", "")]
    public void Author_border_replaces_only_the_border_of_a_control(string control, string label)
    {
        // Chrome: a text field keeps 1px 2px padding and a button 1px 6px
        // padding when the author sets border:1px, so the control shrinks by
        // its 2px UA border less 1px on each side (179x20 to 177x18).
        var tag = control.Split(' ')[0];
        var root = Layout(
            $"""
            <body style="margin:0">
            <div><{control} id=ua style="line-height:14px">{label}</div>
            <div><{control} id=author style="line-height:14px; border:1px solid">{label}</div>
            </body>
            """.Replace("</div>", tag == "button" ? "</button></div>" : "</div>"), new Size(800, 600));

        var ua = ById(root, "ua");
        var author = ById(root, "author");
        (ua.Border.Left, ua.Padding.Top, author.Padding.Top).Should().Be((2d, 1d, 1d));
        (ua.Frame.Width - author.Frame.Width).Should().Be(2);
        if (tag == "input" && !control.Contains("submit", StringComparison.Ordinal))
        {
            (ua.Frame.Height, author.Frame.Height).Should().Be((20d, 18d));
        }
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#form-controls", section: "15.3.10")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-select-element-2", section: "15.5.16")]
    public void Form_controls_do_not_inherit_line_height_or_spacing()
    {
        // Chrome: every control computes font-size 13.333px and line-height
        // normal, so inherited text styles leave a 179x21 input and its
        // 1px+2px block and 2px+2px inline edges unchanged.
        var root = Layout(
            """
            <body style="margin:0">
            <p><input id=ref><button id=refbtn>Go</button><select id=refsel><option>a b</option></select></p>
            <div style="line-height:60px;letter-spacing:5px;word-spacing:9px;text-indent:30px">
            <input id=input><button id=btn>Go</button><select id=sel><option>a b</option></select>
            </div>
            </body>
            """, new Size(800, 600));

        var input = ById(root, "input");
        input.Style!.Get(Starling.Css.Properties.PropertyId.FontSize).Should().Be(new Starling.Css.Values.CssLength(40 / 3d, Starling.Css.Values.CssLengthUnit.Px));
        (input.Padding.Top + input.Border.Top, input.Padding.Left + input.Border.Left).Should().Be((3d, 4d));
        (input.Frame.Width, input.Frame.Height).Should().Be((ById(root, "ref").Frame.Width, ById(root, "ref").Frame.Height));
        (ById(root, "btn").Frame.Width, ById(root, "btn").Frame.Height).Should().Be((ById(root, "refbtn").Frame.Width, ById(root, "refbtn").Frame.Height));
        (ById(root, "sel").Frame.Width, ById(root, "sel").Frame.Height).Should().Be((ById(root, "refsel").Frame.Width, ById(root, "refsel").Frame.Height));
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-range-control", section: "15.5.13")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-file-upload-control", section: "15.5.12")]
    public void Range_and_file_inputs_take_their_widget_heights()
    {
        // Chrome: a range track is 16px tall; a file control is as tall as its
        // button, one line plus 1px padding and a 2px border on each side
        // (15 + 6 = 21 at 13.333px).
        var root = Layout(
            """
            <body style="margin:0">
            <div><input id=line style="padding:0; border:0"></div>
            <div><input id=range type=range></div>
            <div><input id=file type=file></div>
            <div style="position:relative;height:20px"><input id=absrange type=range style="position:absolute"></div>
            <div><input id=blockrange type=range style="display:block"></div>
            </body>
            """, new Size(800, 600));

        ById(root, "range").Frame.Height.Should().Be(16);
        ById(root, "absrange").Frame.Height.Should().Be(16, "a blockified range keeps its track height");
        ById(root, "blockrange").Frame.Height.Should().Be(16, "a blockified range keeps its track height");
        ById(root, "blockrange").Frame.Width.Should().Be(129, "a blockified range keeps its track width");
        ById(root, "file").Frame.Height.Should().Be(ById(root, "line").Frame.Height + 6);
    }

    [TestMethod]
    public void Larger_size_attribute_widens_the_input()
    {
        var rootDefault = Layout("<body><input type=\"text\"></body>", new Size(2000, 600));
        var rootBig = Layout("<body><input type=\"text\" size=\"40\"></body>", new Size(2000, 600));
        var defaultInput = FindBox(rootDefault, "input")!;
        var bigInput = FindBox(rootBig, "input")!;
        // size=40 should be visibly wider than the default size=20.
        bigInput.Frame.Width.Should().BeGreaterThan(defaultInput.Frame.Width * 1.5);
    }

    [TestMethod]
    public void Text_input_with_value_renders_the_value_as_content()
    {
        var root = Layout("<body><input type=\"text\" value=\"hello\"></body>", new Size(800, 600));
        var input = FindBox(root, "input")!;
        var text = FlattenTextBoxes(input).Select(tb => tb.Text).ToList();
        text.Should().Contain("hello");
    }

    [TestMethod]
    public void Text_input_with_placeholder_renders_the_placeholder_when_no_value()
    {
        var root = Layout(
            "<body><input type=\"text\" placeholder=\"search\"></body>",
            new Size(800, 600));
        var input = FindBox(root, "input")!;
        var text = FlattenTextBoxes(input).Select(tb => tb.Text).ToList();
        text.Should().Contain("search");
    }

    [TestMethod]
    public void Submit_input_with_value_renders_the_value_as_label()
    {
        var root = Layout("<body><input type=\"submit\" value=\"Go\"></body>", new Size(800, 600));
        var input = FindBox(root, "input")!;
        var text = FlattenTextBoxes(input).Select(tb => tb.Text).ToList();
        text.Should().Contain("Go");
        // The button itself must be visible.
        input.Frame.Width.Should().BeGreaterThan(0);
        input.Frame.Height.Should().BeGreaterThan(0);
    }

    [TestMethod]
    public void Button_element_renders_its_child_text_as_label()
    {
        var root = Layout("<body><button>Click</button></body>", new Size(800, 600));
        var button = FindBox(root, "button")!;
        var text = FlattenTextBoxes(button).Select(tb => tb.Text).ToList();
        text.Should().Contain("Click");
        button.Frame.Width.Should().BeGreaterThan(0);
        button.Frame.Height.Should().BeGreaterThan(0);
    }

    [TestMethod]
    public void Submit_input_without_value_renders_default_submit_label()
    {
        var root = Layout("<body><input type=\"submit\"></body>", new Size(800, 600));
        var input = FindBox(root, "input")!;
        var text = FlattenTextBoxes(input).Select(tb => tb.Text).ToList();
        // Default label per HTML — we emit "Submit" when no value attribute.
        text.Should().Contain("Submit");
    }

    [TestMethod]
    public void Googlelike_form_lays_out_all_three_controls_visibly()
    {
        // Mirrors the legacy Google homepage shape: one text input + two submits.
        const string html = """
            <body>
              <form>
                <input maxlength="2048" name="q" type="text">
                <input value="Google Search" name="btnK" type="submit">
                <input value="I'm Feeling Lucky" name="btnI" type="submit">
              </form>
            </body>
            """;
        var root = Layout(html, new Size(1024, 768));
        var inputs = AllBoxes(root).Where(b => b.Element?.LocalName == "input").ToList();
        inputs.Should().HaveCount(3);
        foreach (var input in inputs)
        {
            input.Frame.Width.Should().BeGreaterThan(0);
            input.Frame.Height.Should().BeGreaterThan(0);
        }

        var labels = inputs
            .SelectMany(FlattenTextBoxes)
            .Select(tb => tb.Text)
            .ToList();
        labels.Should().Contain("Google Search");
        labels.Should().Contain("I'm Feeling Lucky");
    }

    [TestMethod]
    public void Hidden_attribute_removes_file_input_box_but_keeps_visible_control()
    {
        // Google's homepage has <input type="file" hidden> beside the search
        // box. HTML §15.3.1 gives [hidden] display:none, so it has no box.
        var root = Layout(
            "<body><input type=\"file\" hidden><input type=\"text\"></body>",
            new Size(800, 600));
        var inputs = AllBoxes(root)
            .Where(b => b.Element is { LocalName: "input" })
            .Select(b => b.Element!.GetAttribute("type"))
            .ToList();
        inputs.Should().Equal("text");
    }

    [TestMethod]
    public void Textarea_renders_live_value_or_placeholder()
    {
        var document = HtmlParser.Parse("<body><textarea id=\"message\" placeholder=\"Message\"></textarea></body>");
        var textarea = document.GetElementById("message")!;
        textarea.InputValue = "hello";

        var root = NewEngine().LayoutDocument(document, new Size(800, 600));
        var box = FindBox(root, "textarea")!;
        FlattenTextBoxes(box).Select(tb => tb.Text).Should().Contain("hello");
    }

    [TestMethod]
    public void Select_renders_the_selected_option_label()
    {
        var root = Layout(
            "<body><select><option value=\"ground\">Ground</option><option value=\"air\" selected>Air</option></select></body>",
            new Size(800, 600));
        var select = FindBox(root, "select")!;

        FlattenTextBoxes(select).Select(tb => tb.Text).Should().Contain("Air");
        FlattenTextBoxes(select).Select(tb => tb.Text).Should().NotContain("Ground");
    }

    // ---------------------------------------------------------------- helpers

    [TestMethod]
    [DataRow("", "Go")]
    [DataRow("display:block", "<span id=\"m\">Go</span>")]
    [DataRow("display:block", "<div id=\"m\">Go</div>")]
    [DataRow("float:left", "<div id=\"m\">Go</div>")]
    [DataRow("flex-item", "<div id=\"m\" style=\"display:flex\"><span>AI Mode</span></div>")]
    public void Button_centers_shorter_content_in_its_block_axis(string display, string content)
    {
        // HTML §15.5.13: the anonymous button content box is centered in a
        // taller button. The expected offset comes from the same button laid
        // out at its natural height.
        var natural = ButtonAndMarker(display, content, "").Button.Frame.Height;
        var (button, marker) = ButtonAndMarker(display, content, "height:40px");

        button.Frame.Height.Should().BeApproximately(40, 0.5);
        natural.Should().BeLessThan(40);
        OffsetInButton(button, marker).Should().BeApproximately((40 - natural) / 2, 0.5);
    }

    [TestMethod]
    [DataRow("display:flex; align-items:flex-start; height:40px", "<div id=\"m\">Go</div>")]
    [DataRow("display:grid; align-items:start; height:40px", "<div id=\"m\">Go</div>")]
    [DataRow("display:block; width:20px; height:20px", "<div id=\"m\">wrapped long label</div>")]
    public void Button_keeps_author_alignment_and_overflowing_content_at_the_top(string style, string content)
    {
        var (button, marker) = ButtonAndMarker("", content, style);
        OffsetInButton(button, marker).Should().BeApproximately(0, 0.5);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-text-entry-widget", section: "15.5.15")]
    [DataRow("")]
    [DataRow("display:block")]
    [DataRow("flex-item")]
    public void Taller_text_input_centers_its_text_line(string display)
    {
        // Chrome centers the 20px line in the 40px content box for every
        // display type, including an input stretched by its flex container,
        // and puts the baseline at the same place in that line.
        var (input, lineTop, baseline) = InputTextLine(display);
        var (_, _, inlineBaseline) = InputTextLine("");

        input.Frame.Height.Should().BeApproximately(40, 0.01);
        lineTop.Should().BeApproximately(10, 0.01);
        baseline.Should().BeApproximately(inlineBaseline, 0.01);
    }

    private static (Box.Box Input, double LineTop, double Baseline) InputTextLine(string display)
    {
        var inputStyle = "border:0; padding:0; font-size:14px; line-height:20px; width:100px";
        var html = display == "flex-item"
            ? $"<div style=\"display:flex; height:40px\"><input id=\"i\" placeholder=\"Go to file\" style=\"{inputStyle}\"></div>"
            : $"<input id=\"i\" placeholder=\"Go to file\" style=\"{inputStyle}; height:40px; {display}\">";

        var input = ById(Layout($"<body>{html}</body>", new Size(800, 600)), "i");
        var text = AllBoxes(input).OfType<TextBox>().First(t => t.Fragments.Count > 0);
        var lineTop = OffsetInButton(input, text);
        return (input, lineTop, lineTop + text.Fragments[0].Baseline);
    }

    [TestMethod]
    public void Non_button_box_does_not_center_its_content()
    {
        var root = Layout(
            "<body><div id=\"b\" style=\"display:inline-block; height:40px; line-height:20px\"><div id=\"m\">Go</div></div></body>",
            new Size(800, 600));
        OffsetInButton(ById(root, "b"), ById(root, "m")).Should().BeApproximately(0, 0.5);
    }

    private static (Box.Box Button, Box.Box Marker) ButtonAndMarker(string display, string content, string size)
    {
        var buttonStyle = $"border:0; padding:0; line-height:20px; {(display == "flex-item" ? "" : display)}; {size}";
        var html = $"<button id=\"b\" style=\"{buttonStyle}\">{content}</button>";
        if (display == "flex-item")
        {
            html = $"<div style=\"display:flex; height:60px; align-items:center\">{html}</div>";
        }

        var root = Layout($"<body>{html}</body>", new Size(800, 600));
        var button = ById(root, "b");
        return (button, AllBoxes(button).FirstOrDefault(b => b.Element?.Id == "m") ?? button.Children.OfType<TextBox>().First());
    }

    // The marker's top edge in the button's content box, composed the way the
    // painter composes parent-relative frames. An inline marker has no frame
    // of its own: its first text fragment is rooted at the nearest block.
    private static double OffsetInButton(Box.Box button, Box.Box marker)
    {
        Box.Box from = marker;
        double y;
        if (marker is TextBox or InlineBox { Kind: BoxKind.Inline })
        {
            y = AllBoxes(marker).OfType<TextBox>().First(t => t.Fragments.Count > 0).Fragments[0].Y;
            while (from != button && from is TextBox or InlineBox)
            {
                from = from.Parent!;
            }

            if (from == button)
            {
                return y;
            }
        }
        else
        {
            y = 0;
        }

        for (var b = from; b != button; b = b.Parent!)
        {
            y += b.Frame.Y + (b == from ? 0 : b.Padding.Top + b.Border.Top);
        }

        return y;
    }

    private static Box.Box ById(Box.Box root, string id)
        => AllBoxes(root).First(b => b.Element?.Id == id);

    private static Box.Box? FindBox(Box.Box root, string localName)
    {
        if (root.Element?.LocalName == localName)
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var hit = FindBox(child, localName);
            if (hit is not null)
            {
                return hit;
            }
        }
        return null;
    }

    private static IEnumerable<Box.Box> AllBoxes(Box.Box root)
    {
        yield return root;
        foreach (var child in root.Children)
        {
            foreach (var b in AllBoxes(child))
            {
                yield return b;
            }
        }
    }

    private static IEnumerable<TextBox> FlattenTextBoxes(Box.Box box)
    {
        if (box is TextBox tb) { yield return tb; yield break; }
        foreach (var child in box.Children)
        {
            foreach (var inner in FlattenTextBoxes(child))
            {
                yield return inner;
            }
        }
    }
}
