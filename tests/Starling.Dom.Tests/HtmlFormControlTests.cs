// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Dom.Events;
using Starling.Spec;

namespace Starling.Dom.Tests;

[TestClass]
public sealed class HtmlFormControlTests
{
    private static (Document Doc, Element Body) MakeTree()
    {
        var doc = new Document();
        var html = doc.CreateElement("html");
        var body = doc.CreateElement("body");
        doc.AppendChild(html);
        html.AppendChild(body);
        return (doc, body);
    }

    private static Element Input(Document doc, string type)
    {
        var input = doc.CreateElement("input");
        input.SetAttribute("type", type);
        return input;
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#value-sanitization-algorithm", "4.10.5.1")]
    [SpecFact]
    [DataRow("number", "1e3", "1e3")]
    [DataRow("number", "abc", "")]
    [DataRow("range", "150", "100")]
    [DataRow("range", "", "50")]
    [DataRow("color", "#ABCDEF", "#abcdef")]
    [DataRow("color", "red", "#000000")]
    [DataRow("date", "2023-02-29", "")]
    [DataRow("email", " a@b.c ", "a@b.c")]
    public void Value_is_sanitized_by_type(string type, string value, string expected)
    {
        var (doc, _) = MakeTree();
        var input = Input(doc, type);

        HtmlFormControls.SetValue(input, value);

        HtmlFormControls.Value(input).Should().Be(expected);
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#selectedness-setting-algorithm", "4.10.7")]
    [SpecFact]
    public void Single_select_selects_first_option_and_keeps_one_selected()
    {
        var (doc, body) = MakeTree();
        var select = doc.CreateElement("select");
        body.AppendChild(select);
        var a = HtmlFormControls.CreateOption(doc, "A", "a", false, false);
        var b = HtmlFormControls.CreateOption(doc, "B", "b", false, false);
        select.AppendChild(a);
        select.AppendChild(b);
        var first = HtmlFormControls.SelectedIndex(select);

        HtmlFormControls.SetOptionSelected(b, true);

        (first, HtmlFormControls.OptionSelected(a), HtmlFormControls.Value(select)).Should().Be((0, false, "b"));
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#setting-minimum-input-length-requirements:-the-minlength-attribute", "4.10.18.4")]
    [SpecFact]
    public void TooLong_applies_only_after_a_user_edit()
    {
        var (doc, _) = MakeTree();
        var input = Input(doc, "text");
        input.SetAttribute("maxlength", "2");
        HtmlFormControls.SetValue(input, "abcd");
        var afterScript = HtmlFormControls.Validity(input).TooLong;

        HtmlFormControls.SetValueFromUser(input, "abcde");

        (afterScript, HtmlFormControls.Validity(input).TooLong).Should().Be((false, true));
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#the-pattern-attribute", "4.10.5.3.6")]
    [SpecFact]
    [DataRow("(a+)+$")]
    [DataRow("(?=(a+)+$)a+")]
    [DataRow("(a|a)+(?=b)")]
    public void Catastrophic_pattern_finishes_with_a_mismatch(string pattern)
    {
        var (doc, _) = MakeTree();
        var input = Input(doc, "text");
        input.SetAttribute("pattern", pattern);
        HtmlFormControls.SetValue(input, new string('a', 40) + "!");

        HtmlFormControls.Validity(input).PatternMismatch.Should().BeTrue();
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#dom-input-stepup", "4.10.5.4")]
    [SpecFact]
    [DataRow("number", "", "1", "2147483648")]
    [DataRow("number", "1e300", "0", "0")]
    [DataRow("range", "", "50", "100")]
    [DataRow("date", "", "2024-01-01", "5881634-07-11")]
    [DataRow("time", "", "00:00", "02:07")]
    public void StepUp_with_the_largest_count_stays_finite(string type, string stepAttribute, string value, string expected)
    {
        var (doc, _) = MakeTree();
        var input = Input(doc, type);
        if (stepAttribute.Length > 0)
        {
            input.SetAttribute("step", stepAttribute);
        }

        HtmlFormControls.SetValue(input, value);

        HtmlFormControls.StepBy(input, int.MaxValue, up: true);

        HtmlFormControls.Value(input).Should().Be(expected);
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#the-pattern-attribute", "4.10.5.3.6")]
    [SpecFact]
    public void Pattern_is_compiled_with_the_v_flag()
    {
        var (doc, _) = MakeTree();
        var input = Input(doc, "text");
        input.SetAttribute("pattern", "[\\p{L}--[a-z]]+");
        HtmlFormControls.SetValue(input, "ABC");
        var upper = HtmlFormControls.Validity(input).PatternMismatch;

        HtmlFormControls.SetValue(input, "abc");

        (upper, HtmlFormControls.Validity(input).PatternMismatch).Should().Be((false, true));
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#the-pattern-attribute", "4.10.5.3.6")]
    [SpecFact]
    public void Simple_pattern_matches_the_whole_value()
    {
        var (doc, _) = MakeTree();
        var input = Input(doc, "text");
        input.SetAttribute("pattern", "[0-9]{4}");
        HtmlFormControls.SetValue(input, "2026");
        var year = HtmlFormControls.Validity(input).PatternMismatch;

        HtmlFormControls.SetValue(input, "abcd");

        (year, HtmlFormControls.Validity(input).PatternMismatch).Should().Be((false, true));
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#form-submission-algorithm", "4.10.21.3")]
    [SpecFact]
    public void Requested_submission_fires_invalid_and_stops_when_a_control_is_invalid()
    {
        var (doc, body) = MakeTree();
        var form = doc.CreateElement("form");
        body.AppendChild(form);
        var input = Input(doc, "text");
        input.SetAttribute("required", "");
        form.AppendChild(input);
        var events = new List<string>();
        input.AddEventListener("invalid", _ => events.Add("invalid"));
        form.AddEventListener("submit", _ => events.Add("submit"));

        HtmlActivation.Submit(form, form, submittedFromSubmitMethod: false, userInvolved: false);

        events.Should().Equal("invalid");
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#form-submission-algorithm", "4.10.21.3")]
    [SpecFact]
    public void Submit_event_carries_the_submitter_and_the_handler_runs()
    {
        var (doc, body) = MakeTree();
        var form = doc.CreateElement("form");
        body.AppendChild(form);
        var button = doc.CreateElement("button");
        form.AppendChild(button);
        Element? submitter = null;
        Element? submitted = null;
        form.AddEventListener("submit", e => submitter = ((SubmitEvent)e).Submitter);
        HtmlActivation.SetFormSubmissionHandler(doc, (f, _, _) =>
        {
            submitted = f;
            return true;
        });

        HtmlActivation.Submit(form, button, submittedFromSubmitMethod: false, userInvolved: false);

        (submitter, submitted).Should().Be((button, form));
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#the-input-element:concept-node-clone-ext", "4.10.5")]
    [SpecFact]
    public void Clone_keeps_dirty_checkedness()
    {
        var (doc, _) = MakeTree();
        var box = Input(doc, "checkbox");
        HtmlFormControls.SetChecked(box, true);

        var clone = (Element)box.CloneNode(false);

        (HtmlFormControls.Checked(clone), clone.HasAttribute("checked")).Should().Be((true, false));
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/dom.html#domstringmap", "3.2.6.6")]
    [SpecFact]
    public void Dataset_lists_camel_case_names_and_rejects_hyphen_lowercase()
    {
        var (doc, _) = MakeTree();
        var div = doc.CreateElement("div");
        div.SetAttribute("data-foo-bar", "1");
        div.SetAttributeNS(null, "data-Upper", "2");
        var map = DomStringMap.For(div);

        var act = () => map.Set("a-b", "x");

        act.Should().Throw<DomException>().Which.Name.Should().Be("SyntaxError");
        map.Names.Should().Equal("fooBar");
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#textarea-wrapping-transformation", "4.10.11")]
    [SpecFact]
    [DataRow(null, "aaaa bbbb cc\ndddddddddd", "aaaa bbbb cc\ndddddddddd")]
    [DataRow("soft", "aaaa bbbb cc\ndddddddddd", "aaaa bbbb cc\ndddddddddd")]
    [DataRow("HARD", "aaaa bbbb cc\ndddddddddd", "aaaa \nbbbb \ncc\ndddddd\ndddd")]
    [DataRow("hard", "ab    cd", "ab    \ncd")]
    public void Hard_wrap_inserts_line_feeds_at_wrap_points_in_submitted_values(string? wrap, string value, string expected)
    {
        var (doc, body) = MakeTree();
        var form = doc.CreateElement("form");
        var textarea = doc.CreateElement("textarea");
        textarea.SetAttribute("name", "t");
        textarea.SetAttribute("cols", "6");
        if (wrap is not null)
        {
            textarea.SetAttribute("wrap", wrap);
        }

        form.AppendChild(textarea);
        body.AppendChild(form);
        HtmlFormControls.SetValue(textarea, value);

        HtmlFormControls.ConstructEntryList(form).Should().Equal(new FormEntry("t", expected));
        HtmlFormControls.Value(textarea).Should().Be(value, "the value IDL attribute is the unwrapped API value");
    }
}
