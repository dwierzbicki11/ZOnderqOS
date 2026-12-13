using System;
using System.Collections.Generic;
using ZonderqOS.Web;

/// <summary>
/// CSS engine checks: selectors and specificity, inheritance and the cascade keywords,
/// the box model (margins, padding, borders, sizes), display modes, flex items with
/// padding/borders, and colours/backgrounds as the renderer sees them.
/// </summary>
internal static class CssLayoutTests
{
    private sealed class Measurer : IWebTextMeasurer
    {
        private static readonly int[] CharW = { 6, 7, 9, 12 };
        private static readonly int[] LineH = { 13, 16, 20, 26 };
        public int Width(string text, WebFont font) => text.Length * CharW[(int)font];
        public int LineHeight(WebFont font) => LineH[(int)font];
    }

    private static readonly Measurer M = new Measurer();
    private static Action<bool, string> _check;

    public static void Run(Action<bool, string> check)
    {
        _check = check;
        SiblingSelectors();
        StructuralSelectors();
        LogicalSelectors();
        AttributeSelectors();
        CascadeOrder();
        Inheritance();
        BoxModel();
        Sizes();
        DisplayModes();
        FlexBoxModel();
        ColoursAndBorders();
        StyleAttributeOnly();
    }

    // ---- helpers --------------------------------------------------------------

    private static WebLayout Lay(string html, int width = 600)
    {
        WebUrl.TryParse("https://css-layout.test/", out WebUrl u);
        return WebPage.FromHtml(u, html, "utf-8", html.Length).GetLayout(width, M);
    }

    private static void Ok(bool ok, string what) => _check(ok, what);

    private static void Eq<T>(T expected, T actual, string what)
        => _check(EqualityComparer<T>.Default.Equals(expected, actual), what + " (expected '" + expected + "', got '" + actual + "')");

    private static WebRun Run(WebLayout l, string text)
    {
        foreach (WebLine line in l.Lines)
            foreach (WebRun r in line.Runs)
                if (r.Text != null && r.Text.Contains(text)) return r;
        return null;
    }

    private static int Y(WebLayout l, string text)
    {
        foreach (WebLine line in l.Lines)
            foreach (WebRun r in line.Runs)
                if (r.Text != null && r.Text.Contains(text)) return line.Y;
        return -1;
    }

    private static WebBox FindBox(WebLayout l, uint color)
    {
        foreach (WebBox b in l.Boxes)
            if (b.Color == color) return b;
        return null;
    }

    private static WebBox FindBorderBox(WebLayout l)
    {
        foreach (WebBox b in l.Boxes)
            if (b.HasBorder) return b;
        return null;
    }

    private static int TextLines(WebLayout l)
    {
        int n = 0;
        foreach (WebLine line in l.Lines)
        {
            foreach (WebRun r in line.Runs)
                if (!string.IsNullOrWhiteSpace(r.Text)) { n++; break; }
        }
        return n;
    }

    // ---- selectors ------------------------------------------------------------

    private static void SiblingSelectors()
    {
        WebLayout l = Lay("<style>h2 + p{color:#ff0000} h2 ~ div{color:#00ff00}</style>" +
                          "<h2>head</h2><p>alpha</p><p>beta</p><div>gamma</div>");
        Eq(0xFFFF0000u, Run(l, "alpha").Color, "adjacent sibling (a + b) selects the next element");
        Eq(0u, Run(l, "beta").Color, "adjacent sibling does not skip an element");
        Eq(0xFF00FF00u, Run(l, "gamma").Color, "general sibling (a ~ b) selects every following element");

        // A sibling part is not an ancestor: the ancestor filter must not drop the rule.
        l = Lay("<style>h2 + p{color:#123456}</style><section><h2>t</h2><p>sib</p></section>");
        Eq(0xFF123456u, Run(l, "sib").Color, "a sibling selector inside a section still matches");
    }

    private static void StructuralSelectors()
    {
        WebLayout l = Lay("<style>li:nth-child(2n+1){color:#0000ff} li:last-child{color:#00ff00}</style>" +
                          "<ul><li>one</li><li>two</li><li>three</li></ul>");
        Eq(0xFF0000FFu, Run(l, "one").Color, ":nth-child(2n+1) matches the first item");
        Eq(0u, Run(l, "two").Color, ":nth-child(2n+1) skips the second item");
        Eq(0xFF00FF00u, Run(l, "three").Color, ":last-child wins over an equal :nth-child rule");

        l = Lay("<style>p:nth-of-type(2){color:#0a0b0c} p:first-of-type{color:#010203}</style>" +
                "<div><p>first</p><span>skip</span><p>second</p></div>");
        Eq(0xFF010203u, Run(l, "first").Color, ":first-of-type counts only elements of the same tag");
        Eq(0xFF0A0B0Cu, Run(l, "second").Color, ":nth-of-type(2) selects the second p");

        l = Lay("<style>span:only-of-type{color:#445566}</style><div><span>alone</span></div>");
        Eq(0xFF445566u, Run(l, "alone").Color, ":only-of-type matches a single element of its tag");
    }

    private static void LogicalSelectors()
    {
        WebLayout l = Lay("<style>:is(#i, p){color:#ff0000} .c{color:#0000ff}</style>" +
                          "<p class=c id=i>is-id</p><p class=c>is-tag</p>");
        Eq(0xFFFF0000u, Run(l, "is-id").Color, ":is() takes the specificity of its most specific argument");
        Eq(0xFFFF0000u, Run(l, "is-tag").Color, ":is() matching a tag still counts the id argument's specificity");

        l = Lay("<style>:where(#w){color:#ff0000} .c{color:#0000ff}</style><p class=c id=w>where</p>");
        Eq(0xFF0000FFu, Run(l, "where").Color, ":where() contributes no specificity");

        l = Lay("<style>p:not(div > p){color:#123456}</style><p>direct</p><div><p>nested</p></div>");
        Eq(0xFF123456u, Run(l, "direct").Color, "a complex :not(div > p) matches a top-level paragraph");
        Eq(0u, Run(l, "nested").Color, "a complex :not(div > p) excludes the nested paragraph");
    }

    private static void AttributeSelectors()
    {
        WebLayout l = Lay("<style>[class~=\"bar\" i]{color:#ff8800} [class^=\"FOO\" i]{text-decoration:underline}</style>" +
                          "<p class=\"foo Bar\">attr</p><p class=\"foo baz\">nobar</p>");
        Eq(0xFFFF8800u, Run(l, "attr").Color, "[attr~=value i] matches a word in another case");
        Eq(0u, Run(l, "nobar").Color, "a word that is not present does not match");
        Eq(CssDecoration.Underline, Run(l, "attr").Decoration, "[attr^=value i] matches the prefix in another case");
    }

    private static void CascadeOrder()
    {
        // A selector list keeps each selector's own specificity (it is not summed).
        WebLayout l = Lay("<style>p, #nope{color:#ff0000} p.c{color:#0000ff}</style><p class=c>list</p>");
        Eq(0xFF0000FFu, Run(l, "list").Color, "a selector list uses the specificity of the matching selector");

        // Shorthands and longhands apply in the order written.
        l = Lay("<style>.a{margin-left:50px;margin:0}</style><div class=a>shorthand</div>");
        Eq(12, Run(l, "shorthand").X, "a shorthand after a longhand resets it");
        l = Lay("<style>.a{margin:0;margin-left:50px}</style><div class=a>longhand</div>");
        Eq(62, Run(l, "longhand").X, "a longhand after a shorthand overrides it");

        // !important still wins across shorthands.
        l = Lay("<style>.a{margin-left:40px !important} .a{margin:0}</style><div class=a>important</div>");
        Eq(52, Run(l, "important").X, "!important on a longhand survives a later shorthand");

        // Keywords for box-model properties keep their place in the cascade too.
        l = Lay("<style>.a{margin:20px} .b{margin:initial}</style><div class=a>set</div><div class=b>reset</div>");
        Eq(32, Run(l, "set").X, "a margin applies");
        Eq(12, Run(l, "reset").X, "margin:initial resets an earlier margin");
        l = Lay("<style>.p{padding-left:30px}.c{padding-left:inherit}</style><div class=p><div class=c>nested</div></div>");
        Eq(72, Run(l, "nested").X, "padding-left:inherit takes the parent's padding");
    }

    // ---- inheritance ----------------------------------------------------------

    private static void Inheritance()
    {
        WebLayout l = Lay("<style>.o{color:#112233;font-size:20px}.i{color:inherit;font-size:inherit}" +
                          ".n{color:initial}.u{color:unset}</style>" +
                          "<div class=o><span class=i>inherit</span><span class=n>initial</span><span class=u>unset</span></div>");
        Eq(0xFF112233u, Run(l, "inherit").Color, "color:inherit takes the parent's colour");
        Eq(WebFont.Subheading, Run(l, "inherit").Font, "font-size:inherit takes the parent's size");
        Eq(0u, Run(l, "initial").Color, "color:initial returns to the initial colour");
        Eq(0xFF112233u, Run(l, "unset").Color, "color:unset on an inherited property acts as inherit");

        l = Lay("<style>p{color:#345678} b{color:unset}</style><p><b>bold</b></p>");
        Eq(0xFF345678u, Run(l, "bold").Color, "an inherited property is inherited even through display:none-free markup");

        l = Lay("<style>.o{text-align:right}</style><div class=o><p>to-the-right</p></div>");
        CheckX(l, Run(l, "to-the-right").X > 380, "text-align inherits (right edge)");
    }

    private static void CheckX(WebLayout l, bool ok, string what) => Ok(ok, what);

    // ---- box model ------------------------------------------------------------

    private static void BoxModel()
    {
        WebLayout l = Lay("<style>.m{margin-left:40px;padding-left:20px;margin-top:25px;padding-top:10px;background:#eeeeee}</style>" +
                          "<div class=m>boxed</div>");
        WebRun r = Run(l, "boxed");
        Eq(72, r.X, "margin-left and padding-left shift the text");
        Eq(22, Y(l, "boxed"), "padding-top shifts the text (a first block's margin-top collapses)");

        // margin-right and padding-right shrink an auto-width block.
        const string many = "aa bb cc dd ee ff gg hh ii jj kk ll mm nn oo pp qq rr ss tt uu vv ww xx";
        // Without them the same text fits on one line at this width.
        Eq(1, TextLines(Lay("<p>" + many + "</p>")), "the long line fits at the full width");
        l = Lay("<style>.pr{padding-right:110px;background:#eeeeee}</style><p class=pr>" + many + "</p>");
        CheckX(l, TextLines(l) >= 2, "padding-right reduces the content width (lines=" + TextLines(l) + ")");

        l = Lay("<style>.mr{margin-right:160px;background:#eeeeee}</style><p class=mr>" + many + "</p>");
        CheckX(l, TextLines(l) >= 2, "margin-right reduces the content width (lines=" + TextLines(l) + ")");

        // A background box covers the content box plus padding.
        l = Lay("<style>.bg{padding:10px;background:#abcdef}</style><div class=bg>padded</div>");
        WebBox box = FindBox(l, 0xFFABCDEFu);
        CheckX(l, box != null, "a background produces a box");
        if (box != null)
        {
            Eq(10, Run(l, "padded").X - box.X, "padding-left is inside the background box");
            CheckX(l, box.Width == 600 - 2 * 12, "the background box spans the block (width=" + box.Width + ")");
        }
    }

    private static void Sizes()
    {
        WebLayout l = Lay("<style>.w{width:200px;background:#eeeeee}</style>" +
                          "<p class=w>one two three four five six seven eight nine ten</p>");
        WebBox w = FindBox(l, 0xFFEEEEEEu);
        CheckX(l, w != null && w.Width == 200, "width sets the content width (width=" + (w != null ? w.Width : -1) + ")");
        CheckX(l, TextLines(l) >= 2, "a 200 px column wraps (lines=" + TextLines(l) + ")");

        l = Lay("<style>.bb{width:200px;padding:20px;border:5px solid #000000;box-sizing:border-box;background:#dddddd}</style>" +
                "<p class=bb>alpha beta gamma delta epsilon zeta eta theta</p>");
        WebBox bb = FindBox(l, 0xFFDDDDDDu);
        CheckX(l, bb != null && bb.Width == 200, "box-sizing:border-box keeps the border box at 200 px (width=" + (bb != null ? bb.Width : -1) + ")");
        CheckX(l, bb != null && Run(l, "theta").X < bb.X + 180, "border-box content is narrower by padding and borders");

        l = Lay("<style>.c{max-width:300px;margin-left:auto;margin-right:auto;background:#eeeeee}</style><div class=c>centred</div>");
        WebBox c = FindBox(l, 0xFFEEEEEEu);
        CheckX(l, c != null && c.Width == 300, "max-width caps the width (width=" + (c != null ? c.Width : -1) + ")");
        CheckX(l, c != null && Math.Abs(c.X - 150) <= 2, "auto margins centre a max-width column (x=" + (c != null ? c.X : -1) + ")");

        l = Lay("<style>.s{width:100px;min-width:250px;background:#eeeeee}</style><div class=s>minw</div>");
        WebBox s = FindBox(l, 0xFFEEEEEEu);
        CheckX(l, s != null && s.Width == 250, "min-width beats a smaller width (width=" + (s != null ? s.Width : -1) + ")");

        l = Lay("<style>.x{width:500px;max-width:200px;background:#eeeeee}</style><div class=x>maxw</div>");
        WebBox x = FindBox(l, 0xFFEEEEEEu);
        CheckX(l, x != null && x.Width == 200, "max-width beats a larger width (width=" + (x != null ? x.Width : -1) + ")");

        l = Lay("<style>.h{height:120px;background:#eeeeee}</style><div class=h></div><p>below</p>");
        WebBox h = FindBox(l, 0xFFEEEEEEu);
        CheckX(l, h != null && h.Height >= 120, "height reserves vertical space (height=" + (h != null ? h.Height : -1) + ")");
        CheckX(l, Y(l, "below") >= (h != null ? h.Y + 120 : 120), "following content starts below a fixed height");

        l = Lay("<style>.p{width:50%;background:#eeeeee}</style><div class=p>half</div>");
        WebBox p = FindBox(l, 0xFFEEEEEEu);
        CheckX(l, p != null && p.Width == 288, "a percentage width resolves against the containing block (width=" + (p != null ? p.Width : -1) + ")");

        // The body's own column is centred by auto margins when it has a width.
        l = Lay("<style>body{max-width:400px;margin:0 auto;padding:10px}</style><body><p>column-body</p></body>");
        Eq(100, Run(l, "column-body").X, "a centred body column with padding starts at the right x");

        l = Lay("<style>.mh{min-height:80px;background:#eeeeee}</style><div class=mh>short</div>");
        WebBox mh = FindBox(l, 0xFFEEEEEEu);
        CheckX(l, mh != null && mh.Height >= 80, "min-height grows a short block (height=" + (mh != null ? mh.Height : -1) + ")");

        l = Lay("<style>.bb2{max-width:200px;padding:10px;box-sizing:border-box;background:#eeeeee}</style><div class=bb2>box</div>");
        WebBox bb2 = FindBox(l, 0xFFEEEEEEu);
        CheckX(l, bb2 != null && bb2.Width == 200, "border-box max-width includes padding (width=" + (bb2 != null ? bb2.Width : -1) + ")");
    }

    private static void DisplayModes()
    {
        WebLayout l = Lay("<style>.ib{display:inline-block;width:80px;height:30px;background:#dddddd;border:2px solid #ff0000}</style>" +
                          "<div><span class=ib>A</span><span class=ib>B</span></div>");
        WebRun a = Run(l, "A"), b = Run(l, "B");
        CheckX(l, a != null && b != null && b.X - a.X == 84, "inline-blocks sit side by side (dx=" + (a != null && b != null ? b.X - a.X : -1) + ")");
        int blocks = 0;
        WebBox ib = null;
        foreach (WebBox box in l.Boxes)
            if (box.Color == 0xFFDDDDDDu) { blocks++; ib = box; }
        Eq(2, blocks, "each inline-block paints its own box");
        CheckX(l, ib != null && ib.Width == 84 && ib.Height == 34, "an inline-block box covers width, padding and borders");
        CheckX(l, ib != null && ib.BorderTop == 2 && ib.BorderColor == 0xFFFF0000u, "inline-block borders are recorded");

        l = Lay("<style>span.b{display:block}</style><span class=b>first</span><span>second</span>");
        CheckX(l, Y(l, "second") > Y(l, "first"), "display:block on a span starts a new line");

        // The line reserves the inline-block's height.
        l = Lay("<style>.tall{display:inline-block;width:40px;height:50px;background:#eeeeee}</style>" +
                "<div><span class=tall></span></div><p>after-block</p>");
        WebBox tall = FindBox(l, 0xFFEEEEEEu);
        CheckX(l, tall != null && Y(l, "after-block") >= tall.Y + 50, "the line is at least as tall as the inline-block");

        // text-align moves the box together with its line.
        l = Lay("<style>.c{display:inline-block;width:60px;background:#eeeeee}.o{text-align:center}</style>" +
                "<div class=o><span class=c>mid</span></div>");
        WebBox mid = FindBox(l, 0xFFEEEEEEu);
        CheckX(l, mid != null && Math.Abs(mid.X - 270) <= 6, "text-align:center moves an inline-block box (x=" + (mid != null ? mid.X : -1) + ")");
    }

    private static void FlexBoxModel()
    {
        WebLayout l = Lay("<style>.f{display:flex;gap:12px}.it{flex:1;padding:6px;border:2px solid #000000;background:#eeeeee}</style>" +
                          "<div class=f><div class=it>left</div><div class=it>right</div></div>");
        WebBox first = null, second = null;
        foreach (WebBox box in l.Boxes)
        {
            if (box.Color != 0xFFEEEEEEu) continue;
            if (first == null) first = box; else if (second == null) { second = box; break; }
        }
        CheckX(l, first != null && second != null, "both flex items paint a box");
        if (first != null && second != null)
        {
            Eq(8, Run(l, "left").X - first.X, "flex item text starts after its border and padding");
            CheckX(l, second.X - (first.X + first.Width) == 12, "gap separates flex items (gap=" + (second.X - (first.X + first.Width)) + ")");
            CheckX(l, first.Width + second.Width + 12 == 600 - 2 * 12, "items and gap fill the container");
        }

        l = Lay("<style>.f{display:flex}.it{margin-left:30px;padding:4px}</style>" +
                "<div class=f><div class=it>shifted</div></div>");
        CheckX(l, Run(l, "shifted").X == 12 + 30 + 4, "a flex item honours margin-left and padding");
    }

    private static void ColoursAndBorders()
    {
        WebLayout l = Lay("<style>.b{border:3px dashed #010203;padding:4px;background:steelblue}</style>" +
                          "<div class=b>framed</div>");
        WebBox b = FindBorderBox(l);
        CheckX(l, b != null, "a border produces a border box");
        if (b != null)
        {
            Eq(3, b.BorderTop, "border-top width");
            Eq(3, b.BorderLeft, "border-left width");
            Eq(CssBorderStyle.Dashed, b.BorderStyle, "border style");
            Eq(0xFF010203u, b.BorderColor, "border colour");
            Eq(0xFF4682B4u, b.Color, "the background colour is the named steelblue");
        }

        l = Lay("<style>.cc{color:#123456;border:2px solid currentcolor}</style><div class=cc>current</div>");
        WebBox cc = FindBorderBox(l);
        CheckX(l, cc != null && cc.BorderColor == 0xFF123456u, "border-color:currentcolor takes the text colour");

        l = Lay("<style>.n{border:5px solid #ff0000;border:none}</style><div class=n>none</div>");
        CheckX(l, FindBorderBox(l) == null, "a later border:none clears the border");

        l = Lay("<style>.side{border:2px solid #000000;border-top:none}</style><div class=side>three-sides</div>");
        WebBox side = FindBorderBox(l);
        CheckX(l, side != null && side.BorderTop == 0 && side.BorderLeft == 2 && side.BorderBottom == 2,
            "border-top:none clears one side only (top=" + (side != null ? side.BorderTop : -1) +
            ", left=" + (side != null ? side.BorderLeft : -1) + ")");

        l = Lay("<style>.o{border:1px solid #000000;padding:3px}</style><div class=o>outline</div>");
        WebBox o = FindBorderBox(l);
        CheckX(l, o != null && !o.Fill && o.Height > 0, "a border-only box has no fill but a height");
        CheckX(l, o != null && Run(l, "outline").X == o.X + 4, "a border-only box still insets its content");

        l = Lay("<style>mark{background:yellow}</style><p>a <mark>marked</mark> word</p>");
        WebRun mark = Run(l, "marked");
        CheckX(l, mark != null && mark.Background == 0xFFFFFF00u, "an inline background colours the text run");

        l = Lay("<style>.t{background:transparent}</style><div class=t>clear</div>");
        CheckX(l, l.Boxes.Count == 0 && Run(l, "clear").Background == 0u, "a transparent background paints nothing");
    }

    private static void StyleAttributeOnly()
    {
        WebLayout l = Lay("<p style=\"color:#ff0000\">inline-red</p>");
        CheckX(l, l.Styled, "a page styled only by style attributes is laid out with page styles");
        Eq(0xFFFF0000u, Run(l, "inline-red").Color, "an inline style applies without any style sheet");

        WebUrl.TryParse("https://css-layout.test/", out WebUrl u);
        WebLayout reader = WebPage.FromHtml(u, "<p style=\"color:#ff0000\">reader</p>", "utf-8", 0).GetLayout(600, M, false);
        Eq(0u, Run(reader, "reader").Color, "the reader view ignores inline styles");
    }
}
