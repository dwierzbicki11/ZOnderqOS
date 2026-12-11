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

    public static void Run()
    {
    }
}
