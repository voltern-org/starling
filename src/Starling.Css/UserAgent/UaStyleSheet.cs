using Starling.Css.Parser;

namespace Starling.Css.UserAgent;

public static class UaStyleSheet
{
    public const string Source = """
        /* CSS Position 4 §3.4: only the user agent sets overlay. */
        * { overlay: none !important; }

        html, body, div, section, article, main, header, footer, nav, aside,
        p, :heading, hgroup, blockquote, pre, address, figure, figcaption,
        listing, plaintext, xmp, search, dialog,
        ul, ol, menu, dir, li, dl, dt, dd, form, fieldset, legend {
          display: block;
        }

        /* CSS Transforms 1 §15: an SVG element inside an svg transforms about
           its user-space origin. */
        svg * { transform-origin: 0 0; }
        svg image { overflow: hidden; }

        /* HTML §15.4.4. Size containment breaks the feedback loop between
           an image's selected resource and its automatic source size. */
        img:is([sizes="auto" i], [sizes^="auto," i]) {
          contain: size !important;
          contain-intrinsic-size: 300px 150px;
        }

        /* WHATWG HTML §15.3.8 "Tables". */
        table { display: table; box-sizing: border-box; border-spacing: 2px; border-collapse: separate; text-indent: initial; }
        caption { display: table-caption; text-align: center; }
        colgroup { display: table-column-group; }
        col { display: table-column; }
        thead { display: table-header-group; vertical-align: middle; }
        tbody { display: table-row-group; vertical-align: middle; }
        tfoot { display: table-footer-group; vertical-align: middle; }
        table > tr { vertical-align: middle; }
        tr { display: table-row; vertical-align: inherit; }
        td, th { display: table-cell; vertical-align: inherit; padding: 1px; }
        th { font-weight: bold; }
        thead, tbody, tfoot, tr { border-color: inherit; }
        colgroup[hidden], col[hidden], thead[hidden], tbody[hidden], tfoot[hidden], tr[hidden] {
          visibility: collapse;
        }

        /* HTML §15.3.1 hidden elements. */
        area, base, basefont, datalist, head, link, meta, noembed, noframes,
        param, rp, script, style, template, title {
          display: none;
        }

        /* CSS Shadow 1 §4.1.1: a slot generates no box of its own. */
        slot { display: contents; }

        /* HTML §15.3.4, phrasing content. */
        q::before { content: open-quote; }
        q::after { content: close-quote; }

        /* CSS Ruby 1, Appendix A.1. */
        ruby { display: ruby; }
        rbc { display: ruby-base-container; }
        rtc { display: ruby-text-container; }
        rb { display: ruby-base; white-space: nowrap; }
        rt { display: ruby-text; }
        ruby, rb, rt, rbc, rtc { unicode-bidi: isolate; }
        rtc, rt {
          font-variant-east-asian: ruby;
          text-emphasis: none;
          white-space: nowrap;
          line-height: 1;
        }
        rtc, :not(rtc) > rt { font-size: 50%; }
        rtc:lang(zh), rt:lang(zh) { ruby-align: center; }
        rtc:lang(zh-TW), :not(rtc) > rt:lang(zh-TW),
        rtc:lang(zh-Hanb), :not(rtc) > rt:lang(zh-Hanb) { font-size: 30%; }

        /* WHATWG HTML §15.3.1 "Hidden elements": when the scripting flag is
           enabled the UA sheet applies `noscript { display: none !important; }`.
           Starling's engine always runs JavaScript (scripting enabled), and the
           HTML parser already turns <noscript> contents into inert raw text in
           that mode, so the element and its raw-text child must not render. */
        noscript {
          display: none;
        }

        /* WHATWG HTML §15.3.1: the hidden attribute. These are plain UA
           declarations, so author CSS such as `[hidden] { display: block }`
           still shows the element. until-found keeps the box and hides only
           its contents; embed keeps a zero-size inline box. */
        [hidden]:not([hidden=until-found i]):not(embed, colgroup, col, thead, tbody, tfoot, tr) { display: none; }
        [hidden=until-found i]:not(embed) { content-visibility: hidden; }
        embed[hidden] { display: inline; height: 0px; width: 0px; }

        /* WHATWG HTML §15.4.1: a poster or video frame is contained and centred. */
        video { object-fit: contain; }

        /* WHATWG HTML §15.4.1: an audio element without controls exposes no user
           interface, so its display is none whatever the author's rules say. */
        audio:not([controls]) { display: none !important; }

        body {
          margin: 8px;
          /* No background-color, color or font: per the HTML UA stylesheet
             body sets only its margin. The white page comes from the canvas,
             and body inherits color and font from the root element. */
        }

        /* HTML §15.3.3 flow content. */
        blockquote, figure, listing, p, plaintext, pre, xmp { margin-block-start: 1em; margin-block-end: 1em; }
        blockquote, figure { margin-left: 40px; margin-right: 40px; }
        address { font-style: italic; }
        listing, plaintext, pre, xmp { font-family: monospace; white-space: pre; }
        dialog:not([open]) { display: none; }
        dialog {
          position: absolute;
          inset-inline-start: 0;
          inset-inline-end: 0;
          width: fit-content;
          height: fit-content;
          margin: auto;
          border: solid;
          padding: 1em;
          background-color: white;
          color: black;
        }
        [popover]:not(:popover-open):not(dialog[open]) { display: none; }
        dialog:popover-open { display: block; }
        dialog:modal {
          overflow: auto;
          position: fixed;
          inset-block: 0;
          max-width: calc(100% - 6px - 2em);
          max-height: calc(100% - 6px - 2em);
        }
        ::backdrop { position: fixed; inset: 0; }
        *|*:not(:root):fullscreen {
          position: fixed !important;
          inset: 0 !important;
          margin: 0 !important;
          box-sizing: border-box !important;
          min-width: 0 !important;
          min-height: 0 !important;
          max-width: none !important;
          max-height: none !important;
          width: 100% !important;
          height: 100% !important;
          transform: none !important;
          object-fit: contain;
        }
        iframe:fullscreen { border: none !important; padding: 0 !important; }
        *|*:not(:root):fullscreen::backdrop { background: black; }
        dialog::backdrop { background: rgba(0, 0, 0, 0.1); }
        [popover]:popover-open:not(dialog)::backdrop { pointer-events: none !important; background-color: transparent; }
        [popover] {
          position: fixed;
          inset: 0;
          width: fit-content;
          height: fit-content;
          margin: auto;
          border: solid;
          padding: 0.25em;
          overflow: auto;
          color: CanvasText;
          background-color: Canvas;
        }
        /* HTML §15.3.6 uses the computed heading level for size and spacing. */
        :heading { font-weight: 700; }
        :heading(1) { font-size: 2em; margin-block: 0.67em; }
        :heading(2) { font-size: 1.5em; margin-block: 0.83em; }
        :heading(3) { font-size: 1.17em; margin-block: 1em; }
        :heading(4) { font-size: 1em; margin-block: 1.33em; }
        :heading(5) { font-size: 0.83em; margin-block: 1.67em; }
        :heading(6, 7, 8, 9) { font-size: 0.67em; margin-block: 2.33em; }
        /* HTML §15.3.7 lists. list-style-type inherits, so setting it on the
           container reaches every <li> descendant. */
        dir, dl, menu, ol, ul { margin-block: 1em; }
        :is(dir, dl, menu, ol, ul) :is(dir, dl, menu, ol, ul) { margin-block: 0px; }
        dd { margin-inline-start: 40px; }
        dir, menu, ol, ul { padding-inline-start: 40px; }
        ol { list-style-type: decimal; }
        menu, ol, ul { counter-reset: list-item; }
        dir, menu, ul { list-style-type: disc; }
        :is(dir, menu, ol, ul) :is(dir, menu, ul) { list-style-type: circle; }
        :is(dir, menu, ol, ul) :is(dir, menu, ol, ul) :is(dir, menu, ul) { list-style-type: square; }
        li { display: list-item; text-align: match-parent; }
        /* CSS Lists 3 §3.1.1 isolates the marker from the item's text. */
        ::marker, ::before::marker, ::after::marker {
            unicode-bidi: isolate; text-transform: none; text-indent: initial; font-variant-numeric: tabular-nums;
        }
        hr {
          display: block;
          margin: 0.5em 0;
          border-style: solid;
          border-color: #888888;
          border-width: 1px 0 0 0;
        }
        /* HTML §15.3.4 phrasing content. */
        :link { color: LinkText; }
        :visited { color: VisitedText; }
        :any-link { text-decoration: underline; cursor: pointer; }
        u, ins { text-decoration: underline; }
        s, strike, del { text-decoration: line-through; }
        abbr[title], acronym[title] { text-decoration: dotted underline; }
        b, strong { font-weight: 700; }
        big { font-size: larger; }
        small { font-size: smaller; }
        sub { vertical-align: sub; }
        sup { vertical-align: super; }
        sub, sup { line-height: normal; font-size: smaller; }
        mark { background-color: Mark; color: MarkText; }

        /* HTML §15.3.13: <details>/<summary> defaults. Each is block-level, and
           a closed <details> renders only its <summary> child — every other
           descendant is hidden until the element is opened. Without this rule
           authoring frameworks that rely on `<details>` for collapsible nav
           groups (Astro Starlight, Docusaurus, MkDocs Material, etc.) end up
           rendering every collapsed sub-tree at once because the children
           inherit the parent's flow. */
        details, summary { display: block; }
        details:not([open]) > :not(summary) { display: none; }
        cite, dfn, em, i, var { font-style: italic; }

        /* HTML4 presentational tags. The cascade maps their attributes, such
           as `<font color>`, as presentational hints. */
        center { display: block; text-align: center; }
        /* HTML §15.3.5 bidirectional text. */
        [dir]:dir(ltr), bdi:dir(ltr), input[type=tel i]:dir(ltr) { direction: ltr; }
        [dir]:dir(rtl), bdi:dir(rtl) { direction: rtl; }
        address, blockquote, center, div, figure, figcaption, footer, form, header, hr,
        legend, listing, main, p, plaintext, pre, summary, xmp, article, aside,
        :heading, hgroup, nav, search, section, table, caption, colgroup, col, thead,
        tbody, tfoot, tr, td, th, dir, dd, dl, dt, menu, ol, ul, li, bdi, output,
        [dir=ltr i], [dir=rtl i], [dir=auto i] { unicode-bidi: isolate; }
        bdo, bdo[dir] { unicode-bidi: isolate-override; }
        /* An absent or unknown input type is in the Text state. */
        input[dir=auto i]:not([type=hidden i], [type=password i], [type=date i],
            [type=month i], [type=week i], [type=time i], [type=datetime-local i],
            [type=number i], [type=range i], [type=color i], [type=checkbox i],
            [type=radio i], [type=file i], [type=submit i], [type=image i],
            [type=reset i], [type=button i]),
        textarea[dir=auto i], pre[dir=auto i] { unicode-bidi: plaintext; }
        font { display: inline; }
        nobr { white-space: nowrap; }
        /* A plaintext-only editing host keeps the line feeds that Enter inserts, as in Chrome. */
        [contenteditable="plaintext-only" i] { white-space: pre-wrap; }
        tt, code, kbd, samp { font-family: monospace; }
        listing, plaintext, pre, xmp, tt, code, kbd, samp { text-autospace: no-autospace; }

        /* HTML §15.5.14–15: the long dimension of each gauge follows its inline axis. */
        meter, progress {
          appearance: auto;
          display: inline-block;
          vertical-align: -0.2em;
          block-size: 1em;
        }
        meter { inline-size: 5em; }
        progress { inline-size: 10em; }

        /* Form controls. Real browsers render these as platform-native widgets;
           we approximate with CSS so an unstyled `<input>`/`<button>` shows up
           as a recognisable box. Author CSS still overrides everything here. */
        input, button, select, textarea {
          display: inline-block;
          font-family: sans-serif;
          font-size: 10pt;
          color: FieldText;
          background-color: Field;
          /* Chrome's edges. With appearance:auto the painter draws an inset
             or outset border as a 1px native frame. */
          border: 2px inset ButtonBorder;
          padding-block: 1px;
          padding-inline: 2px;
          margin: 0;
          appearance: auto;
        }
        /* HTML §15.3.10 and §15.5.16: controls do not inherit these. */
        input, button, select, textarea {
          letter-spacing: initial;
          word-spacing: initial;
          line-height: initial;
          text-transform: initial;
          text-indent: initial;
          text-shadow: initial;
        }
        /* HTML §15.3.10: an input's value, placeholder and label paint only inside its border box. */
        input:not([type=range i], [type=checkbox i], [type=radio i]) {
          overflow: clip !important;
          overflow-clip-margin: 0 !important;
        }
        input[type=image i] { overflow-clip-margin: content-box !important; }
        input[type=button i], input[type=reset i], input[type=submit i], input[type=file i],
        input[type=date i], input[type=time i], input[type=month i], input[type=week i],
        input[type=datetime-local i] { white-space: pre; }
        /* CSS Pseudo 4 §4.3 leaves the placeholder's look to the UA. Chrome's muted gray. */
        ::placeholder { color: #757575; }
        button, input[type="submit"], input[type="button"], input[type="reset"], input[type="color"] {
          color: ButtonText;
          background-color: ButtonFace;
        }
        button, input[type="submit"], input[type="button"], input[type="reset"] {
          border-style: outset;
          padding-block: 1px;
          padding-inline: 6px;
          text-align: center;
        }
        input[type="hidden"] { display: none; }
        input[type="image" i] {
          border: none;
          padding: 0;
          background-color: transparent;
          cursor: pointer;
        }
        /* Chrome: range and file controls have no padding or border, a range
           has a 2px margin, and a color well is a 50x27 border box. */
        input[type="range"], input[type="file"] {
          padding: 0;
          border: none;
        }
        input[type="range"] { margin: 2px; }
        input[type="color"], input[type="checkbox"], input[type="radio"], select, textarea {
          border: 1px solid ButtonBorder;
        }
        input[type="color"] {
          inline-size: 50px;
          block-size: 27px;
          padding-block: 1px;
          padding-inline: 2px;
          box-sizing: border-box;
        }

        /* HTML §15.3.11 and Chrome: buttons, selects and check controls size
           their border box; text fields and textareas keep content-box. */
        button, input[type="submit"], input[type="button"], input[type="reset"],
        input[type="checkbox"], input[type="radio"], select {
          box-sizing: border-box;
        }

        /* Checkbox / radio widgets: a fixed square hit target (about the 13px
           native size), padding stripped so the glyph geometry the painter
           draws (check mark / dot) fills the border box predictably.
           border-radius:50% turns the radio's border into the outer circle. */
        input[type="checkbox"], input[type="radio"] {
          width: 13px;
          height: 13px;
          padding: 0;
        }
        input[type="radio"] { border-radius: 50%; }
        input[type="checkbox"][switch] {
          inline-size: 28px;
          block-size: 16px;
          border: none;
          border-radius: 999px;
        }
        /* Chrome's UA margins for the check controls. */
        input[type="checkbox"] { margin: 3px 3px 3px 4px; }
        input[type="radio"] { margin: 3px 3px 0 5px; }

        /* HTML §15.5.16: a textarea is a scroll container of pre-wrap text.
           Chrome and Firefox use a monospace font. */
        textarea {
          padding: 2px;
          font-family: monospace;
          white-space: pre-wrap;
          overflow-wrap: break-word;
          overflow: auto;
        }
        /* HTML §15.5.16 maps wrap=off to white-space: pre. */
        textarea[wrap=off i] { white-space: pre; }

        /* A drop-down select shows the label of its selected option, and the
           engine paints its picker. */
        select { padding: 1px 16px 1px 4px; }
        option { display: block; }
        select selectedcontent > option:not(:checked) { display: none; }

        /* HTML §15.5.15 and Chrome: a list box shows its options and group
           labels as rows and scrolls them. The engine decides which selects
           are list boxes; these selectors match each of them. */
        select:is([multiple], [size]:not([size="0"], [size="1"], [size=""])) {
          padding: 0;
          overflow-x: hidden;
          overflow-y: auto;
          white-space: nowrap;
          user-select: none;
          vertical-align: text-bottom;
        }
        select:is([multiple], [size]:not([size="0"], [size="1"], [size=""])) optgroup {
          display: block;
          line-height: normal;
          font-weight: bolder;
        }
        select:is([multiple], [size]:not([size="0"], [size="1"], [size=""])) optgroup::before {
          content: attr(label);
          display: block;
          padding: 0 2px 1px;
          min-height: 1.2em;
        }

        /* Muted disabled state. We don't track focus/active/checked yet, but
           the :disabled selector matches the HTML attribute today. */
        input:disabled, button:disabled, select:disabled, textarea:disabled {
          color: #777;
          background-color: #efefef;
          border-color: #c0c0c0;
        }
        """;

    public static StyleSheet Parse() => CssParser.ParseStyleSheet(Source, StyleOrigin.UserAgent);

    // HTML §15.3.8 conditions these two rules on the document type and
    // the computed text alignment of the parent, respectively.
    internal static StyleSheet ParseTableContext() => CssParser.ParseStyleSheet("""
        :is(table, thead, tbody, tfoot, tr) > form { display: none !important; }
        th { text-align: center; }
        """, StyleOrigin.UserAgent);

    // These rules only apply to members of the option list. In particular, copies
    // in selectedcontent inherit the button's colors even when they are disabled.
    internal static StyleSheet ParseListOption() => CssParser.ParseStyleSheet("""
        option {
          line-height: normal;
          padding: 0 2px 1px;
          min-height: 1.2em;
          white-space: nowrap;
        }
        optgroup option {
          padding-inline-start: 20px;
          font-weight: normal;
        }
        option:checked { background-color: rgb(200, 200, 200); color: black; }
        select:focus option:checked { background-color: rgb(30, 144, 255); color: white; }
        option:disabled { color: rgb(109, 109, 109); }
        """, StyleOrigin.UserAgent);

    internal static StyleSheet ParseBaseOption() => CssParser.ParseStyleSheet("""
        option {
          display: flex;
          align-items: center;
          gap: 0.5em;
          min-inline-size: 24px;
          min-block-size: max(24px, 1lh);
          padding-inline: 0.5em;
          padding-block-end: 0;
          white-space: nowrap;
        }
        optgroup option { font-weight: normal; }
        option:enabled:hover { background-color: color-mix(in srgb, currentColor 10%, transparent); }
        option:enabled:active { background-color: color-mix(in srgb, currentColor 20%, transparent); }
        option:disabled { color: color-mix(in srgb, currentColor 50%, transparent); }
        option::checkmark { content: '\2713' / ''; }
        option:not(:checked)::checkmark { visibility: hidden; }
        """, StyleOrigin.UserAgent);

    internal static StyleSheet ParseQuirks() => CssParser.ParseStyleSheet("""
        @namespace "http://www.w3.org/1999/xhtml";
        li { list-style-position: inside; }
        li :is(dir, menu, ol, ul) { list-style-position: outside; }
        :is(dir, menu, ol, ul) :is(dir, menu, ol, ul, li) { list-style-position: unset; }
        """, StyleOrigin.UserAgent);
}
