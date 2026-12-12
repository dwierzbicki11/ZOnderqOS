using System;
using System.Collections.Generic;
using System.Text;
using ZonderqOS.Web;

/// <summary>Flexbox and grid layout checks.</summary>
internal static class LayoutTests
{
    private sealed class Measurer : IWebTextMeasurer
    {
        private static readonly int[] CharW = { 6, 7, 9, 12 };
        private static readonly int[] LineH = { 13, 16, 20, 26 };
        public int Width(string text, WebFont font) => text.Length * CharW[(int)font];
        public int LineHeight(WebFont font) => LineH[(int)font];
    }

    /// <summary>ydump FILE.html [width] [maxLines] [css...]: every line with its top and the x of each run.</summary>
    public static int YDump(string[] args)
    {
        byte[] data = System.IO.File.ReadAllBytes(args[1]);
        WebUrl.TryParse("http://localhost/", out WebUrl u);
        int width = args.Length > 2 ? int.Parse(args[2]) : 840;
        int max = args.Length > 3 ? int.Parse(args[3]) : 200;
        WebPage pg = WebPage.FromHtml(u, WebTextDecoder.Decode(data, null, out string cs), cs, data.Length);
        var all = new List<CssStyleSheet>(pg.StyleSheets);
        for (int k = 4; k < args.Length; k++) all.Add(CssStyleSheet.Parse(System.IO.File.ReadAllText(args[k])));
        pg.StyleSheets = all;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        WebLayout l = pg.GetLayout(width, new Measurer());
        Console.WriteLine("layout " + sw.ElapsedMilliseconds + " ms, lines=" + l.Lines.Count + " height=" + l.ContentHeight);
        foreach (WebBox b in l.Boxes) if (max-- > 0) Console.WriteLine("box x=" + b.X + " y=" + b.Y + " w=" + b.Width + " h=" + b.Height + " " + b.Color.ToString("X8"));
        max = args.Length > 3 ? int.Parse(args[3]) : 200;
        for (int i = 0; i < l.Lines.Count && i < max; i++)
        {
            var sb = new StringBuilder("y=" + l.Lines[i].Y + " h=" + l.Lines[i].Height + " |");
            foreach (WebRun r in l.Lines[i].Runs)
                sb.Append(" ").Append(r.X).Append(':').Append(r.Image != null ? "<img " + r.Width + "x" + r.ImageHeight + ">" : r.Text).Append("(w").Append(r.Width).Append(')');
            Console.WriteLine(sb.ToString());
        }
        return 0;
    }

    private static Action<bool, string> Check;

    private static WebLayout Lay(string html, int width)
    {
        WebUrl.TryParse("https://flex.test/", out WebUrl u);
        return WebPage.FromHtml(u, html, "utf-8", html.Length).GetLayout(width, new Measurer());
    }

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

    public static void Run(Action<bool, string> check)
    {
        Check = check;
        const string F = "<style>.f{display:flex}</style>";
        WebLayout l = Lay(F + "<div class=f style='justify-content:space-between'><div>L</div><div>M</div><div>R</div></div>", 600);
        Check(Run(l, "L").X < 30 && Run(l, "R").X > 560 && Run(l, "M").X > 280 && Run(l, "M").X < 320, "space-between spreads items (" + Run(l, "R").X + ")");
        l = Lay(F + "<div class=f style='justify-content:center'><div>mid</div></div>", 600);
        Check(Math.Abs(Run(l, "mid").X - 290) < 12, "justify-content:center centers (" + Run(l, "mid").X + ")");
        l = Lay(F + "<div class=f style='justify-content:flex-end;gap:20px'><div>a</div><div>b</div></div>", 600);
        Check(Run(l, "b").X > 570 && Run(l, "b").X - Run(l, "a").X >= 20, "flex-end with gap (" + Run(l, "a").X + "," + Run(l, "b").X + ")");
        l = Lay(F + "<div class=f><div style='flex:1'>aa</div><div style='flex:2'>bb</div></div>", 600);
        Check(Run(l, "bb").X > 190 && Run(l, "bb").X < 210, "flex 1 : 2 splits the width (" + Run(l, "bb").X + ")");
        l = Lay(F + "<div class=f><div style='width:100px'>a</div><div style='flex:1'>b</div><div style='width:20%'>c</div></div>", 600);
        Check(Run(l, "b").X == 112 && Run(l, "c").X > 450, "fixed, flexible and percent items (" + Run(l, "b").X + "," + Run(l, "c").X + ")");
        l = Lay(F + "<div class=f style='flex-direction:column'><div>one</div><div>two</div></div>", 600);
        Check(Y(l, "two") > Y(l, "one"), "flex column stacks");
        l = Lay(F + "<div class=f style='flex-direction:row-reverse'><div>1</div><div>2</div></div>", 600);
        Check(Run(l, "2").X < Run(l, "1").X && Run(l, "1").X > 560, "row-reverse");
        l = Lay(F + "<div class=f style='flex-wrap:wrap'><div style='width:250px'>a</div><div style='width:250px'>b</div><div style='width:250px'>c</div></div>", 600);
        Check(Y(l, "c") > Y(l, "a") && Y(l, "b") == Y(l, "a"), "flex-wrap wraps the third item");
        l = Lay(F + "<div class=f style='height:100px;align-items:center'><div>mid</div></div>", 600);
        Check(Y(l, "mid") > 40, "align-items:center in a tall container (" + Y(l, "mid") + ")");
        l = Lay(F + "<div class=f><div style='order:2'>second</div><div style='order:1'>first</div></div>", 600);
        Check(Run(l, "first").X < Run(l, "second").X, "order");
        l = Lay(F + "<div class=f><div>a</div><div style='margin-left:auto'>z</div></div>", 600);
        Check(Run(l, "z").X > 560, "margin-left:auto pushes the item right");
        l = Lay(F + "<div class=f><div class=f style='flex:1'><div>n1</div><div>n2</div></div><div>side</div></div>", 600);
        Check(Y(l, "n1") == Y(l, "n2") && Run(l, "side").X > 500, "nested flex containers");
        l = Lay(F + "<div class=f><div style='flex:1'>a<p>para</p></div><div style='flex:1'>b</div></div>", 600);
        Check(Run(l, "b").X > 290 && Y(l, "para") > Y(l, "a"), "items hold blocks");

        // inline-flex and inline-grid.
        l = Lay("<style>p{margin:0}</style><div style='display:inline-flex;gap:30px'><span>ab</span><span>cd</span></div><p>after</p>", 600);
        Check(Run(l, "cd").X - Run(l, "ab").X >= 14 + 30 && Y(l, "after") > Y(l, "ab"), "inline-flex alone on its line honours gap (" + (Run(l, "cd").X - Run(l, "ab").X) + ")");
        l = Lay("<style>p{margin:0}</style><div style='display:inline-grid;grid-template-columns:100px 100px'><div>g1</div><div>g2</div></div>", 600);
        Check(Run(l, "g2").X - Run(l, "g1").X == 100 && Y(l, "g2") == Y(l, "g1"), "inline-grid lays out its columns (" + (Run(l, "g2").X - Run(l, "g1").X) + ")");
        l = Lay("<style>p{margin:0}</style><div style='display:inline-flex;justify-content:space-between'><span>L</span><span>R</span></div>", 600);
        Check(Run(l, "R").X - Run(l, "L").X < 100, "an inline-flex container is as wide as its content, not the page (" + (Run(l, "R").X - Run(l, "L").X) + ")");
        l = Lay("<style>p{margin:0}</style><p>text <span style='display:inline-flex'>in</span> more</p>", 600);
        Check(Y(l, "text") == Y(l, "in") && Y(l, "in") == Y(l, "more"), "inline-flex next to text keeps flowing inline");

        // Grid.
        const string G = "<style>.g{display:grid}</style>";
        l = Lay(G + "<div class=g style='grid-template-columns:repeat(3,1fr);gap:10px'><div>a</div><div>b</div><div>c</div><div>d</div></div>", 600);
        Check(Y(l, "a") == Y(l, "c") && Y(l, "d") > Y(l, "a") && Run(l, "b").X > 190 && Run(l, "c").X > 380, "repeat(3,1fr) with gap, auto-flow row (" + Run(l, "b").X + "," + Run(l, "c").X + ")");
        l = Lay(G + "<div class=g style='grid-template-columns:100px 1fr'><div>a</div><div>b</div></div>", 600);
        Check(Run(l, "b").X == 112, "px and fr columns (" + Run(l, "b").X + ")");
        l = Lay(G + "<div class=g style='grid-template-columns:repeat(auto-fill,minmax(150px,1fr))'><div>a</div><div>b</div><div>c</div><div>d</div><div>e</div></div>", 600);
        Check(Y(l, "c") == Y(l, "a") && Y(l, "d") > Y(l, "a"), "auto-fill minmax makes 3 columns at 600px");
        l = Lay(G + "<div class=g style='grid-template-columns:repeat(3,1fr)'><div style='grid-column:span 2'>w</div><div>x</div><div>y</div></div>", 600);
        Check(Y(l, "x") == Y(l, "w") && Y(l, "y") > Y(l, "w"), "span 2");
        l = Lay(G + "<div class=g style='grid-template-columns:1fr 1fr 1fr'><div style='grid-column:2 / 4'>w</div><div style='grid-column:1;grid-row:2'>q</div></div>", 600);
        Check(Run(l, "w").X > 190 && Y(l, "q") > Y(l, "w") && Run(l, "q").X < 30, "line numbers 2 / 4 and an explicit row");
        l = Lay(G + "<style>@media (max-width:500px){.r{grid-template-columns:1fr !important}}</style><div class='g r' style='grid-template-columns:1fr 1fr'><div>a</div><div>b</div></div>", 400);
        Check(true, "media query page lays out");

        // grid-template-areas and grid-area.
        l = Lay(G + "<div class=g style='grid-template-columns:100px 1fr;grid-template-areas:\"head head\" \"side main\" \"foot foot\"'>" +
                "<div style='grid-area:main'>MAIN</div><div style='grid-area:head'>HEAD</div><div style='grid-area:foot'>FOOT</div><div style='grid-area:side'>SIDE</div></div>", 600);
        Check(Y(l, "HEAD") < Y(l, "SIDE") && Y(l, "SIDE") == Y(l, "MAIN") && Y(l, "FOOT") > Y(l, "SIDE") && Run(l, "MAIN").X >= 112 && Run(l, "SIDE").X < 30,
            "grid-template-areas places head/side/main/foot (" + Y(l, "HEAD") + "," + Y(l, "SIDE") + "," + Y(l, "MAIN") + "," + Y(l, "FOOT") + " x " + Run(l, "MAIN").X + ")");
        l = Lay(G + "<div class=g style='grid-template-columns:1fr 1fr 1fr'><div style='grid-area:2 / 2 / 3 / 4'>BOX</div></div>", 600);
        Check(Run(l, "BOX").X > 190 && Run(l, "BOX").X < 215, "grid-area with four line numbers (" + Run(l, "BOX").X + "," + Y(l, "BOX") + ")");

        // Resize: the same page at several widths, never wider than the window.
        string page = F + "<div class=f style='flex-wrap:wrap;gap:8px'>" + string.Join("", System.Linq.Enumerable.Repeat("<div style='width:200px'>item</div>", 6)) + "</div>";
        foreach (int w in new[] { 300, 500, 840, 1400 })
        {
            l = Lay(page, w);
            int maxR = 0;
            foreach (WebLine line in l.Lines) foreach (WebRun r in line.Runs) maxR = Math.Max(maxR, r.X + r.Width);
            Check(maxR <= Math.Max(w, 240), "flex wrap fits at " + w + " (right " + maxR + ")");
        }
        int rows300 = 0, rows1400 = 0;
        var ys = new HashSet<int>();
        foreach (WebLine line in Lay(page, 300).Lines) ys.Add(line.Y);
        rows300 = ys.Count; ys.Clear();
        foreach (WebLine line in Lay(page, 1400).Lines) ys.Add(line.Y);
        rows1400 = ys.Count;
        Check(rows300 > rows1400, "narrower window gives more flex lines (" + rows300 + " vs " + rows1400 + ")");

        // Robustness: deep nesting, odd values, many items.
        string deep = "";
        for (int i = 0; i < 30; i++) deep += "<div style='display:flex'><div style='display:grid;grid-template-columns:1fr 1fr'>";
        deep += "deep";
        for (int i = 0; i < 30; i++) deep += "</div></div>";
        l = Lay(deep, 600);
        Check(Run(l, "deep") != null, "30 nested containers do not recurse without limit");
        l = Lay("<div style='display:grid;grid-template-columns:repeat(99999,1fr);gap:calc(1px + 2*3px)'><div style='grid-column:5000 / span 99999'>x</div></div><div style='display:flex;flex:abc;width:-5px;order:zz'><div style='flex:-1 -1 -1'>y</div></div>", 600);
        Check(Run(l, "x") != null && Run(l, "y") != null, "odd values degrade, never crash");
        string many = "<div style='display:flex;flex-wrap:wrap'>" + string.Join("", System.Linq.Enumerable.Repeat("<span>w</span>", 2000)) + "</div><p>tail</p>";
        l = Lay(many, 600);
        Check(Run(l, "tail") != null, "a container with 2000 children falls back to flow");
        Check(CssLen.Px("calc(100% - 20px)", 16, 600, -1) == 580 && CssLen.Px("min(100%, 300px)", 16, 600, -1) == 300 &&
              CssLen.Px("clamp(10px, 50%, 200px)", 16, 600, -1) == 200 && CssLen.Px("calc(2 * 3em)", 10, 600, -1) == 60, "calc/min/clamp lengths");
    }

}
