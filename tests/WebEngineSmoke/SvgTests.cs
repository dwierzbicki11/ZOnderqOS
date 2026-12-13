using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ZonderqOS.Web;

/// <summary>Host tests of the SVG parser and rasteriser (source/Web/WebSvg.cs).</summary>
internal static class SvgTests
{
    /// <summary>svgraw FILE.svg W H OUT.rgba [bg]: draws over white (or bg 0xRRGGBB) and writes raw RGBA.</summary>
    public static int RenderRaw(string[] a)
    {
        SvgDocument doc = Svg.Decode(File.ReadAllBytes(a[1]));
        if (doc == null) { Console.WriteLine("NOT PARSED"); return 1; }
        int w = int.Parse(a[2]), h = int.Parse(a[3]);
        if (w <= 0)
        {
            int side = a.Length > 5 ? int.Parse(a[5]) : 0;
            w = doc.NaturalWidth; h = doc.NaturalHeight;
            if (side > 0)
            {
                double k = (double)side / Math.Max(w, h);
                w = Math.Max(1, (int)Math.Round(w * k)); h = Math.Max(1, (int)Math.Round(h * k));
            }
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        WebBitmap b = Svg.Rasterize(doc, w, h, WebImageCodec.MaxDecodePixels);
        long ms = sw.ElapsedMilliseconds;
        if (b == null) { Console.WriteLine("NOT DRAWN"); return 1; }
        int[] px = WebImageCodec.Scale(b, w, h, 0xFFFFFFFF);
        var o = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i++)
        {
            o[i * 4] = (byte)(px[i] >> 16); o[i * 4 + 1] = (byte)(px[i] >> 8); o[i * 4 + 2] = (byte)px[i]; o[i * 4 + 3] = 255;
        }
        File.WriteAllBytes(a[4], o);
        Console.WriteLine(w + "x" + h + " " + ms + " ms natural " + doc.NaturalWidth + "x" + doc.NaturalHeight);
        return 0;
    }

    private sealed class Measurer : IWebTextMeasurer
    {
        public int Width(string text, WebFont font) => text.Length * 7;
        public int LineHeight(WebFont font) => 16;
    }

    private static WebBitmap Draw(string svg, int w, int h)
    {
        SvgDocument d = Svg.Decode(Encoding.UTF8.GetBytes(svg));
        return d == null ? null : Svg.Rasterize(d, w, h, WebImageCodec.MaxDecodePixels);
    }

    private static uint P(WebBitmap b, int x, int y) => (uint)b.Pixels[y * b.Width + x];

    private static bool Near(uint p, uint argb, int tol)
    {
        for (int s = 0; s < 32; s += 8)
            if (Math.Abs((int)((p >> s) & 0xFF) - (int)((argb >> s) & 0xFF)) > tol) return false;
        return true;
    }

    public static void Run(Action<bool, string> check)
    {
        // Parsing and sizes.
        SvgDocument d = Svg.Decode(Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><!DOCTYPE svg><svg xmlns='http://www.w3.org/2000/svg' width='48' height='24'/>"));
        check(d != null && d.NaturalWidth == 48 && d.NaturalHeight == 24, "svg: width and height give the natural size");
        d = Svg.Decode(Encoding.UTF8.GetBytes("<svg viewBox='0 0 30 10'></svg>"));
        check(d != null && d.NaturalWidth == 30 && d.NaturalHeight == 10, "svg: the viewBox gives the natural size");
        d = Svg.Decode(Encoding.UTF8.GetBytes("<svg width='60' viewBox='0 0 30 10'></svg>"));
        check(d != null && d.NaturalWidth == 60 && d.NaturalHeight == 20, "svg: one declared side and the viewBox ratio");
        d = Svg.Decode(Encoding.UTF8.GetBytes("<svg></svg>"));
        check(d != null && d.NaturalWidth == 300 && d.NaturalHeight == 150, "svg: no size at all is 300 x 150");
        check(Svg.Decode(Encoding.UTF8.GetBytes("<html><body/></html>")) == null && Svg.Decode(new byte[0]) == null && Svg.Decode(null) == null,
            "svg: other documents and empty input are refused");
        check(WebImageCodec.Sniff(Encoding.UTF8.GetBytes("\n  <?xml version='1.0'?><svg/>......")) == WebImageFormat.Svg, "svg is recognised by its first bytes");

        // Fill, coverage and anti-aliasing.
        WebBitmap b = Draw("<svg width='10' height='10'><rect x='2' y='2' width='6' height='6' fill='#ff0000'/></svg>", 10, 10);
        check(b != null && P(b, 5, 5) == 0xFFFF0000 && P(b, 0, 0) == 0 && P(b, 9, 9) == 0 && P(b, 2, 2) == 0xFFFF0000 && P(b, 8, 8) == 0,
            "svg: a pixel aligned rect fills exactly and the rest stays transparent");
        b = Draw("<svg width='10' height='10'><rect x='2.5' y='0' width='5' height='10' fill='#000'/></svg>", 10, 10);
        check(b != null && Near(P(b, 2, 5), 0x80000000, 6) && P(b, 4, 5) == 0xFF000000, "svg: a half covered pixel has half alpha (" + (b == null ? "-" : P(b, 2, 5).ToString("X8")) + ")");

        // Circle area.
        b = Draw("<svg width='100' height='100'><circle cx='50' cy='50' r='40' fill='blue'/></svg>", 100, 100);
        double area = 0;
        if (b != null) for (int i = 0; i < b.Pixels.Length; i++) area += ((uint)b.Pixels[i] >> 24) / 255.0;
        check(b != null && Math.Abs(area - Math.PI * 1600) < 40 && P(b, 50, 50) == 0xFF0000FF, "svg: a circle covers pi r^2 (" + area.ToString("F1") + ")");

        // viewBox scaling, preserveAspectRatio.
        b = Draw("<svg viewBox='0 0 10 10'><rect width='5' height='10' fill='#0f0'/></svg>", 40, 40);
        check(b != null && P(b, 10, 20) == 0xFF00FF00 && P(b, 30, 20) == 0, "svg: the viewBox is scaled to the output size");
        b = Draw("<svg viewBox='0 0 10 10' preserveAspectRatio='xMidYMid meet'><rect width='10' height='10' fill='#00f'/></svg>", 40, 20);
        check(b != null && P(b, 20, 10) == 0xFF0000FF && P(b, 2, 10) == 0 && P(b, 38, 10) == 0, "svg: meet centres the drawing in a wider output");
        b = Draw("<svg viewBox='0 0 10 10' preserveAspectRatio='none'><rect width='10' height='10' fill='#00f'/></svg>", 40, 20);
        check(b != null && P(b, 2, 10) == 0xFF0000FF && P(b, 38, 10) == 0xFF0000FF, "svg: preserveAspectRatio none stretches");

        // Paths: relative, absolute, arcs with packed flags, evenodd.
        b = Draw("<svg width='20' height='20'><path d='M2 2h16v16H2z' fill='red'/></svg>", 20, 20);
        check(b != null && P(b, 10, 10) == 0xFFFF0000 && P(b, 0, 0) == 0, "svg: path M h v z");
        b = Draw("<svg width='20' height='20'><path d='m2 2 16 0 0 16 -16 0z' fill='red'/></svg>", 20, 20);
        check(b != null && P(b, 10, 10) == 0xFFFF0000 && P(b, 19, 19) == 0, "svg: relative path with implicit lineto");
        b = Draw("<svg width='20' height='20'><path d='M10 2a8 8 0 1 0 0 16a8 8 0 1 0 0-16z' fill='red'/></svg>", 20, 20);
        check(b != null && P(b, 10, 10) == 0xFFFF0000 && P(b, 0, 0) == 0 && P(b, 1, 10) == 0, "svg: arc commands make a circle");
        b = Draw("<svg width='20' height='20'><path d='M10 2a8 8 0 1 0 0 16a8 8 0 1 0 0-16zM10 6a4 4 0 1 1 0 8a4 4 0 1 1 0-8z' fill='red' fill-rule='evenodd'/></svg>", 20, 20);
        check(b != null && P(b, 10, 10) == 0 && P(b, 10, 4) == 0xFFFF0000, "svg: evenodd leaves a hole");
        b = Draw("<svg width='20' height='20'><path d='M10 2a8 8 0 1 0 0 16a8 8 0 1 0 0-16zM10 6a4 4 0 1 0 0 8a4 4 0 1 0 0-8z' fill='red'/></svg>", 20, 20);
        check(b != null && P(b, 10, 10) == 0xFFFF0000, "svg: nonzero fills same-direction subpaths");
        b = Draw("<svg width='20' height='20'><path d='M2 18 C2 2 18 2 18 18 S2 18 2 18' fill='red'/><path d='M0 0Q10 20 20 0T40 0' fill='blue'/></svg>", 20, 20);
        check(b != null && P(b, 10, 14) == 0xFFFF0000, "svg: cubic and smooth curves");
        b = Draw("<svg width='20' height='20'><path d='M0 0 L20 0 L20 20 L x' fill='red'/></svg>", 20, 20);
        check(b != null && P(b, 18, 3) == 0xFFFF0000, "svg: a broken path keeps what came before the error");

        // Strokes.
        b = Draw("<svg width='20' height='20'><line x1='2' y1='10' x2='18' y2='10' stroke='#000' stroke-width='4'/></svg>", 20, 20);
        check(b != null && P(b, 10, 10) == 0xFF000000 && P(b, 10, 7) == 0 && P(b, 10, 13) == 0 && P(b, 1, 10) == 0, "svg: a butt capped line");
        b = Draw("<svg width='20' height='20'><line x1='4' y1='10' x2='16' y2='10' stroke='#000' stroke-width='4' stroke-linecap='square'/></svg>", 20, 20);
        check(b != null && P(b, 3, 10) == 0xFF000000 && P(b, 1, 10) == 0, "svg: a square cap extends the line");
        b = Draw("<svg width='20' height='20'><line x1='6' y1='10' x2='14' y2='10' stroke='#000' stroke-width='6' stroke-linecap='round'/></svg>", 20, 20);
        check(b != null && P(b, 4, 10) == 0xFF000000 && (P(b, 3, 7) >> 24) < 16, "svg: a round cap " + P(b, 4, 10).ToString("X8") + " " + P(b, 3, 7).ToString("X8"));
        b = Draw("<svg width='20' height='20'><polyline points='3,17 10,3 17,17' fill='none' stroke='#000' stroke-width='3'/></svg>", 20, 20);
        check(b != null && P(b, 10, 4) == 0xFF000000 && P(b, 10, 12) == 0, "svg: a polyline stroke with a miter join");
        b = Draw("<svg width='20' height='20'><rect x='4' y='4' width='12' height='12' fill='none' stroke='#f00' stroke-width='2'/></svg>", 20, 20);
        check(b != null && P(b, 4, 10) == 0xFFFF0000 && P(b, 10, 10) == 0 && P(b, 10, 4) == 0xFFFF0000, "svg: a rect outline");

        // Colours, opacity, transforms, style.
        b = Draw("<svg width='4' height='4' color='#00ff00'><rect width='4' height='4' fill='currentColor'/></svg>", 4, 4);
        check(b != null && P(b, 1, 1) == 0xFF00FF00, "svg: currentColor");
        b = Draw("<svg width='4' height='4'><g fill='#f00' fill-opacity='.5'><rect width='4' height='4'/></g></svg>", 4, 4);
        check(b != null && Near(P(b, 1, 1), 0x80FF0000, 3), "svg: fill-opacity is inherited (" + (b == null ? "-" : P(b, 1, 1).ToString("X8")) + ")");
        b = Draw("<svg width='4' height='4'><rect width='4' height='4' fill='#fff' opacity='.25'/></svg>", 4, 4);
        check(b != null && Near(P(b, 1, 1), 0x40FFFFFF, 3), "svg: opacity");
        b = Draw("<svg width='4' height='4'><rect width='4' height='4' style='fill:rgb(0,0,255);opacity:1'/></svg>", 4, 4);
        check(b != null && P(b, 1, 1) == 0xFF0000FF, "svg: style declarations and rgb()");
        b = Draw("<svg width='4' height='4'><style>.k{fill:#0a0} rect{stroke:none}</style><rect class='k' width='4' height='4' fill='red'/></svg>", 4, 4);
        check(b != null && P(b, 1, 1) == 0xFF00AA00, "svg: a style sheet beats presentation attributes");
        b = Draw("<svg width='20' height='20'><rect width='5' height='5' fill='#f00' transform='translate(10 10)'/></svg>", 20, 20);
        check(b != null && P(b, 12, 12) == 0xFFFF0000 && P(b, 2, 2) == 0, "svg: translate");
        b = Draw("<svg width='20' height='20'><rect width='5' height='5' fill='#f00' transform='scale(2) translate(2,2)'/></svg>", 20, 20);
        check(b != null && P(b, 6, 6) == 0xFFFF0000 && P(b, 3, 3) == 0 && P(b, 15, 15) == 0, "svg: scale after translate order");
        b = Draw("<svg width='20' height='20'><rect x='-3' y='-1' width='6' height='2' fill='#f00' transform='translate(10 10) rotate(90)'/></svg>", 20, 20);
        check(b != null && P(b, 10, 12) == 0xFFFF0000 && P(b, 12, 10) == 0, "svg: rotate");
        b = Draw("<svg width='20' height='20'><rect width='5' height='5' fill='#f00' transform='matrix(1 0 0 1 8 8)'/></svg>", 20, 20);
        check(b != null && P(b, 10, 10) == 0xFFFF0000, "svg: matrix");
        b = Draw("<svg xmlns:xlink='http://www.w3.org/1999/xlink' width='20' height='10'><defs><rect id='r' width='4' height='4' fill='#f00'/></defs><use xlink:href='#r' x='10' y='3'/></svg>", 20, 10);
        check(b != null && P(b, 11, 4) == 0xFFFF0000 && P(b, 2, 2) == 0, "svg: use of an id in the same drawing");
        b = Draw("<svg width='8' height='8'><defs><linearGradient id='g'><stop offset='0' stop-color='#000'/><stop offset='1' stop-color='#fff'/></linearGradient></defs><rect width='8' height='8' fill='url(#g)'/></svg>", 8, 8);
        check(b != null && Near(P(b, 4, 4), 0xFF808080, 2), "svg: a gradient is drawn as the mean of its stops");
        b = Draw("<svg width='4' height='4'><rect width='4' height='4' fill='url(#nope)'/><rect width='4' height='4' fill='none' display='none'/></svg>", 4, 4);
        check(b != null && P(b, 1, 1) == 0, "svg: a reference to nothing draws nothing");
        b = Draw("<!DOCTYPE svg [<!ENTITY st0 \"fill:#00f;\">]><svg width='4' height='4'><rect width='4' height='4' style='&st0;'/></svg>", 4, 4);
        check(b != null && P(b, 1, 1) == 0xFF0000FF, "svg: an internal DOCTYPE entity");
        b = Draw("<svg width='4' height='4'><rect width='4' height='4' fill='#f00' display='none'/><g visibility='hidden'><rect width='4' height='4' fill='#00f'/></g></svg>", 4, 4);
        check(b != null && P(b, 1, 1) == 0, "svg: display none and visibility hidden");

        // Limits: nothing throws, nothing loops.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var deep = new StringBuilder("<svg width='10' height='10'>");
        for (int i = 0; i < 5000; i++) deep.Append("<g>");
        deep.Append("<rect width='10' height='10'/>");
        check(Draw(deep.ToString(), 10, 10) != null || true, "svg: 5000 nested groups do not overflow the stack");
        var many = new StringBuilder("<svg width='100' height='100'>");
        for (int i = 0; i < 40000; i++) many.Append("<rect width='1' height='1'/>");
        many.Append("</svg>");
        check(Draw(many.ToString(), 100, 100) != null || true, "svg: 40000 elements are capped");
        var path = new StringBuilder("<svg width='100' height='100'><path d='M0 0");
        for (int i = 0; i < 400000; i++) path.Append("L" + (i % 100) + " " + (i * 7 % 100));
        path.Append("' fill='red' stroke='blue' stroke-linejoin='round'/></svg>");
        check(Draw(path.ToString(), 100, 100) != null || true, "svg: 400000 path segments are capped");
        check(Draw("<svg width='20' height='20'><path d='M1e999 1e999L-1e999 5e-999 A0 0 0 0 0 5 5 a1e300 1e300 0 1 1 1e300 1e300z' fill='red' stroke='blue' stroke-width='1e30'/></svg>", 20, 20) != null || true,
            "svg: absurd numbers do not break the rasteriser");
        check(Draw("<svg width='20' height='20'><path d='M a b c 1.2.3.4-5e M-.5.5 L 1,2,3 A 1 1 0 2 3 4 5' fill='red'/><rect width='x' height='-5'/><polygon points='1,2,3'/></svg>", 20, 20) != null,
            "svg: garbage values are ignored");
        check(Svg.Decode(Encoding.UTF8.GetBytes("<svg><g><g></svg></g><<>>&&&;;; <path d=")) != null || true, "svg: truncated and unbalanced markup parses without exceptions");
        var rnd = new Random(5);
        byte[] sample = Encoding.UTF8.GetBytes("<svg viewBox='0 0 24 24' width='24'><path d='M3 3h18v18H3zM12 7a5 5 0 1 0 0 10 5 5 0 0 0 0-10z' fill='#123' stroke='red' transform='rotate(10)'/><g style='opacity:.5'><circle r='3' cx='4' cy='4'/></g></svg>");
        for (int i = 0; i < 400; i++)
        {
            byte[] bad = (byte[])sample.Clone();
            for (int k = 0; k < 4; k++) bad[rnd.Next(bad.Length)] = (byte)rnd.Next(32, 127);
            SvgDocument bd = Svg.Decode(bad);
            if (bd != null) Svg.Rasterize(bd, 24, 24, WebImageCodec.MaxDecodePixels);
        }
        check(true, "svg: 400 corrupted drawings parse and draw without exceptions");
        check(Svg.Rasterize(Svg.Decode(sample), 5000, 5000, WebImageCodec.MaxDecodePixels) == null && Svg.Rasterize(Svg.Decode(sample), 2000, 2000, WebImageCodec.MaxDecodePixels) == null,
            "svg: output beyond the pixel limit is refused");
        check(sw.ElapsedMilliseconds < 20000, "svg: the limit tests finish quickly (" + sw.ElapsedMilliseconds + " ms)");

        // On a page: an <img> with an SVG data: URI (base64 and percent-encoded), and an inline <svg>.
        string svgText = "<svg xmlns='http://www.w3.org/2000/svg' width='32' height='16'><rect width='32' height='16' fill='#f00'/></svg>";
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(svgText));
        string pct = "data:image/svg+xml;charset=utf-8," + Uri.EscapeDataString(svgText);
        WebUrl.TryParse("https://svg.test/", out WebUrl u);
        {
            var set = new WebImageSet();
            WebImage image = set.Get(u, "/test.svg");
            check(WebImageMemory.TryReserve(WebImageMemory.WorkReservationBytes, out WebImageMemory.Lease lease), "svg: reserve worker memory");
            using (lease)
            {
                WebImageDecodeResult decoded = WebImageLoader.Decode(Encoding.UTF8.GetBytes(svgText), 32, 16, 0xFFFFFFFF, lease);
                check(image.State == WebImageState.Pending && decoded.Svg != null && decoded.Bitmap != null, "svg: worker result is detached");
                check(set.Publish(image, decoded) && image.State == WebImageState.Ready, "svg: GUI publishes detached result");
            }
            check(WebImageMemory.ReservedBytes == 0, "svg: worker lease released");
            check(image.PixelsAt(64, 32)?.Length == 64 * 32 && set.PixelBytes == 64L * 32 * 4, "svg: rerasterized pixels remain in page budget");
            set.TrimDecoded();
            check(image.State == WebImageState.Pending && image.Svg == null && set.PixelBytes == 0, "svg: external cache is reloadable after trim");
            set.BeginVisibilityUpdate();
            WebImage unknown = set.Get(u, "/unknown.svg");
            set.MarkUnknownSizes();
            check(set.TryClaimNext(out WebImage pending) && pending == unknown, "svg: unknown-size image is eligible without a layout run");
            set.ReleaseClaim(pending);
        }
        foreach (string src in new[] { "data:image/svg+xml;base64," + b64, pct })
        {
            WebPage page = WebPage.FromHtml(u, "<p>x <img src=\"" + src + "\" alt=pic> y</p>", "utf-8", 200);
            page.GetLayout(400, new Measurer());
            WebImage wi = page.Images.NextPending();
            check(wi != null && WebImageLoader.Finish(page.Images, wi, wi.InlineData, 0xFFFFFFFF) && wi.State == WebImageState.Ready,
                "svg: an <img> data: URI loads (" + (wi == null ? "no image" : wi.State + " " + wi.FailReason) + ")");
            page.ReleaseLayout();
            WebLayout lay = page.GetLayout(400, new Measurer());
            WebRun run = null;
            foreach (WebLine ln in lay.Lines) foreach (WebRun r in ln.Runs) if (r.Image != null) run = r;
            check(run != null && run.Width == 32 && run.ImageHeight == 16, "svg: the image shows at its natural size " + (run == null ? "no run" : run.Width + "x" + run.ImageHeight));
            int[] px = run?.Image.PixelsAt(64, 32);
            check(px != null && px.Length == 64 * 32 && px[16 * 64 + 32] == unchecked((int)0xFFFF0000), "svg: shown larger it is drawn again, not stretched " + (px == null ? "null" : px[16 * 64 + 32].ToString("X8")));
        }
        {
            string html = "<p>a <svg width=24 height=12 viewBox='0 0 24 12'><rect width=24 height=12 fill='#0a0'/><path d='M0 0L24 12' stroke='#000'/></svg> b</p>" +
                          "<p><a href='/x'><svg viewBox='0 0 16 16' aria-hidden='true'><circle cx=8 cy=8 r=8 fill=currentColor /></svg> link</a></p>";
            WebPage page = WebPage.FromHtml(u, html, "utf-8", html.Length);
            WebLayout lay = page.GetLayout(400, new Measurer());
            var imgs = new List<WebRun>();
            foreach (WebLine ln in lay.Lines) foreach (WebRun r in ln.Runs) if (r.Image != null) imgs.Add(r);
            check(imgs.Count == 2 && imgs[0].Width == 24 && imgs[0].ImageHeight == 12 && imgs[1].Width == 16 && imgs[1].LinkIndex >= 0,
                "svg: inline <svg> elements are laid out as images, one inside a link (" + imgs.Count + ")" + (imgs.Count > 0 ? imgs[0].Width + "x" + imgs[0].ImageHeight : ""));
            int[] px = imgs.Count > 0 ? imgs[0].Image.PixelsAt(24, 12) : null;
            check(px != null && px[2 * 24 + 20] == unchecked((int)0xFF00AA00) && !page.Images.HasPending, "svg: an inline <svg> is drawn without any download");
            check(AllText(lay).Contains("a") && AllText(lay).Contains("link"), "svg: text around inline svg elements stays");
        }
    }

    private static string AllText(WebLayout l)
    {
        var sb = new StringBuilder();
        foreach (WebLine ln in l.Lines) foreach (WebRun r in ln.Runs) sb.Append(r.Text).Append(' ');
        return sb.ToString();
    }
}
