#nullable disable
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    /// <summary>Parsed CSS <c>box-shadow</c> specification.</summary>
    public struct CssBoxShadow
    {
        public int OffsetX;
        public int OffsetY;
        public int Blur;
        public int Spread;
        public uint Color;
        public bool Inset;
        public bool IsValid;
    }

    /// <summary>Parsed CSS gradient specification (two-stop linear or radial).</summary>
    public struct CssGradient
    {
        public bool IsLinear;
        public float AngleDeg;
        public uint ColorStart;
        public uint ColorEnd;
        public bool IsValid;
    }

    /// <summary>Sizing mode for CSS <c>background-size</c>.</summary>
    public enum CssBackgroundSizeMode : byte
    {
        Auto = 0,
        Cover = 1,
        Contain = 2,
        Explicit = 3
    }

    /// <summary>Parsed CSS background layer properties (image URL, gradient, size, position).</summary>
    public struct CssBackgroundSpec
    {
        public string ImageUrl;
        public CssBackgroundSizeMode SizeMode;
        public int SizeW;
        public int SizeH;
        public float PosXPercent;
        public float PosYPercent;
        public CssGradient Gradient;
    }

    /// <summary>
    /// Low-allocation CSS visual style parsers and pixel-blending helpers for colors,
    /// gradients, border-radius, box-shadow, and background properties.
    /// </summary>
    public static class CssVisualsHelper
    {
        private const int DefaultRootFontPx = 16;

        // Standard CSS named colours (RGB, 0xRRGGBB).
        private static readonly Dictionary<string, uint> NamedColors = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
        {
            { "aliceblue", 0xF0F8FF }, { "antiquewhite", 0xFAEBD7 }, { "aqua", 0x00FFFF }, { "aquamarine", 0x7FFFD4 },
            { "azure", 0xF0FFFF }, { "beige", 0xF5F5DC }, { "bisque", 0xFFE4C4 }, { "black", 0x000000 },
            { "blanchedalmond", 0xFFEBCD }, { "blue", 0x0000FF }, { "blueviolet", 0x8A2BE2 }, { "brown", 0xA52A2A },
            { "burlywood", 0xDEB887 }, { "cadetblue", 0x5F9EA0 }, { "chartreuse", 0x7FFF00 }, { "chocolate", 0xD2691E },
            { "coral", 0xFF7F50 }, { "cornflowerblue", 0x6495ED }, { "cornsilk", 0xFFF8DC }, { "crimson", 0xDC143C },
            { "cyan", 0x00FFFF }, { "darkblue", 0x00008B }, { "darkcyan", 0x008B8B }, { "darkgoldenrod", 0xB8860B },
            { "darkgray", 0xA9A9A9 }, { "darkgreen", 0x006400 }, { "darkgrey", 0xA9A9A9 }, { "darkkhaki", 0xBDB76B },
            { "darkmagenta", 0x8B008B }, { "darkolivegreen", 0x556B2F }, { "darkorange", 0xFF8C00 }, { "darkorchid", 0x9932CC },
            { "darkred", 0x8B0000 }, { "darksalmon", 0xE9967A }, { "darkseagreen", 0x8FBC8F }, { "darkslateblue", 0x483D8B },
            { "darkslategray", 0x2F4F4F }, { "darkslategrey", 0x2F4F4F }, { "darkturquoise", 0x00CED1 }, { "darkviolet", 0x9400D3 },
            { "deeppink", 0xFF1493 }, { "deepskyblue", 0x00BFFF }, { "dimgray", 0x696969 }, { "dimgrey", 0x696969 },
            { "dodgerblue", 0x1E90FF }, { "firebrick", 0xB22222 }, { "floralwhite", 0xFFFAF0 }, { "forestgreen", 0x228B22 },
            { "fuchsia", 0xFF00FF }, { "gainsboro", 0xDCDCDC }, { "ghostwhite", 0xF8F8FF }, { "gold", 0xFFD700 },
            { "goldenrod", 0xDAA520 }, { "gray", 0x808080 }, { "green", 0x008000 }, { "greenyellow", 0xADFF2F },
            { "grey", 0x808080 }, { "honeydew", 0xF0FFF0 }, { "hotpink", 0xFF69B4 }, { "indianred", 0xCD5C5C },
            { "indigo", 0x4B0082 }, { "ivory", 0xFFFFF0 }, { "khaki", 0xF0E68C }, { "lavender", 0xE6E6FA },
            { "lavenderblush", 0xFFF0F5 }, { "lawngreen", 0x7CFC00 }, { "lemonchiffon", 0xFFFACD }, { "lightblue", 0xADD8E6 },
            { "lightcoral", 0xF08080 }, { "lightcyan", 0xE0FFFF }, { "lightgoldenrodyellow", 0xFAFAD2 }, { "lightgray", 0xD3D3D3 },
            { "lightgreen", 0x90EE90 }, { "lightgrey", 0xD3D3D3 }, { "lightpink", 0xFFB6C1 }, { "lightsalmon", 0xFFA07A },
            { "lightseagreen", 0x20B2AA }, { "lightskyblue", 0x87CEFA }, { "lightslategray", 0x778899 }, { "lightslategrey", 0x778899 },
            { "lightsteelblue", 0xB0C4DE }, { "lightyellow", 0xFFFFE0 }, { "lime", 0x00FF00 }, { "limegreen", 0x32CD32 },
            { "linen", 0xFAF0E6 }, { "magenta", 0xFF00FF }, { "maroon", 0x800000 }, { "mediumaquamarine", 0x66CDAA },
            { "mediumblue", 0x0000CD }, { "mediumorchid", 0xBA55D3 }, { "mediumpurple", 0x9370DB }, { "mediumseagreen", 0x3CB371 },
            { "mediumslateblue", 0x7B68EE }, { "mediumspringgreen", 0x00FA9A }, { "mediumturquoise", 0x48D1CC }, { "mediumvioletred", 0xC71585 },
            { "midnightblue", 0x191970 }, { "mintcream", 0xF5FFFA }, { "mistyrose", 0xFFE4E1 }, { "moccasin", 0xFFE4B5 },
            { "navajowhite", 0xFFDEAD }, { "navy", 0x000080 }, { "oldlace", 0xFDF5E6 }, { "olive", 0x808000 },
            { "olivedrab", 0x6B8E23 }, { "orange", 0xFFA500 }, { "orangered", 0xFF4500 }, { "orchid", 0xDA70D6 },
            { "palegoldenrod", 0xEEE8AA }, { "palegreen", 0x98FB98 }, { "paleturquoise", 0xAFEEEE }, { "palevioletred", 0xDB7093 },
            { "papayawhip", 0xFFEFD5 }, { "peachpuff", 0xFFDAB9 }, { "peru", 0xCD853F }, { "pink", 0xFFC0CB },
            { "plum", 0xDDA0DD }, { "powderblue", 0xB0E0E6 }, { "purple", 0x800080 }, { "rebeccapurple", 0x663399 },
            { "red", 0xFF0000 }, { "rosybrown", 0xBC8F8F }, { "royalblue", 0x4169E1 }, { "saddlebrown", 0x8B4513 },
            { "salmon", 0xFA8072 }, { "sandybrown", 0xF4A460 }, { "seagreen", 0x2E8B57 }, { "seashell", 0xFFF5EE },
            { "sienna", 0xA0522D }, { "silver", 0xC0C0C0 }, { "skyblue", 0x87CEEB }, { "slateblue", 0x6A5ACD },
            { "slategray", 0x708090 }, { "slategrey", 0x708090 }, { "snow", 0xFFFAFA }, { "springgreen", 0x00FF7F },
            { "steelblue", 0x4682B4 }, { "tan", 0xD2B48C }, { "teal", 0x008080 }, { "thistle", 0xD8BFD8 },
            { "tomato", 0xFF6347 }, { "turquoise", 0x40E0D0 }, { "violet", 0xEE82EE }, { "wheat", 0xF5DEB3 },
            { "white", 0xFFFFFF }, { "whitesmoke", 0xF5F5F5 }, { "yellow", 0xFFFF00 }, { "yellowgreen", 0x9ACD32 }
        };

        /// <summary>
        /// Alpha-blends <paramref name="srcArgb"/> (0xAARRGGBB) over <paramref name="dstRgb"/>
        /// using Porter-Duff source-over compositing.
        /// </summary>
        public static uint BlendArgb(uint dstRgb, uint srcArgb)
        {
            uint a = srcArgb >> 24;
            if (a == 0) return dstRgb;
            if (a >= 255) return srcArgb;
            uint inv = 255u - a;
            uint r = ((((srcArgb >> 16) & 0xFFu) * a) + (((dstRgb >> 16) & 0xFFu) * inv) + 127u) / 255u;
            uint g = ((((srcArgb >> 8) & 0xFFu) * a) + (((dstRgb >> 8) & 0xFFu) * inv) + 127u) / 255u;
            uint b = (((srcArgb & 0xFFu) * a) + ((dstRgb & 0xFFu) * inv) + 127u) / 255u;
            return 0xFF000000u | (r << 16) | (g << 8) | b;
        }

        /// <summary>Linearly interpolates between two 0xAARRGGBB colours for <paramref name="t"/> in [0, 1].</summary>
        public static uint LerpArgb(uint startArgb, uint endArgb, float t)
        {
            if (t <= 0f) return startArgb;
            if (t >= 1f) return endArgb;
            uint it = (uint)(t * 255f + 0.5f);
            uint inv = 255u - it;
            uint a = ((((startArgb >> 24) & 0xFFu) * inv) + (((endArgb >> 24) & 0xFFu) * it) + 127u) / 255u;
            uint r = ((((startArgb >> 16) & 0xFFu) * inv) + (((endArgb >> 16) & 0xFFu) * it) + 127u) / 255u;
            uint g = ((((startArgb >> 8) & 0xFFu) * inv) + (((endArgb >> 8) & 0xFFu) * it) + 127u) / 255u;
            uint b = (((startArgb & 0xFFu) * inv) + ((endArgb & 0xFFu) * it) + 127u) / 255u;
            return (a << 24) | (r << 16) | (g << 8) | b;
        }

        /// <summary>
        /// Parses a CSS colour into 0xAARRGGBB without intermediate <c>.Replace().Split()</c> allocations.
        /// Supports <c>#rgb</c>, <c>#rgba</c>, <c>#rrggbb</c>, <c>#rrggbbaa</c>, <c>rgb()</c>, <c>rgba()</c>,
        /// <c>hsl()</c>, <c>hsla()</c> (including <c>deg</c>/<c>rad</c>/<c>grad</c>/<c>turn</c>, CSS4 space/slash syntax,
        /// and CSS4 <c>s</c>/<c>l</c> numbers vs <c>%</c>), <c>transparent</c>, and CSS named colours.
        /// </summary>
        public static bool ParseColorFast(string value, out uint argb)
        {
            argb = 0;
            if (string.IsNullOrEmpty(value)) return false;

            ReadOnlySpan<char> span = TrimSpan(value.AsSpan());
            if (span.IsEmpty) return false;

            if (span[0] == '#')
                return TryParseHexColor(span.Slice(1), out argb);

            if (EqualsAsciiIgnoreCase(span, "transparent"))
            {
                argb = 0;
                return true;
            }

            if (StartsWithAsciiIgnoreCase(span, "rgb(") || StartsWithAsciiIgnoreCase(span, "rgba("))
            {
                int open = span[3] == '(' ? 3 : 4;
                if (span[span.Length - 1] != ')') return false;
                return TryParseRgbFunc(span.Slice(open + 1, span.Length - open - 2), out argb);
            }

            if (StartsWithAsciiIgnoreCase(span, "hsl(") || StartsWithAsciiIgnoreCase(span, "hsla("))
            {
                int open = span[3] == '(' ? 3 : 4;
                if (span[span.Length - 1] != ')') return false;
                return TryParseHslFunc(span.Slice(open + 1, span.Length - open - 2), out argb);
            }

            // Avoid allocating when input has no leading/trailing whitespace.
            if (span.Length == value.Length)
            {
                if (NamedColors.TryGetValue(value, out uint rgb))
                {
                    argb = 0xFF000000u | rgb;
                    return true;
                }
                return false;
            }

            if (IsAsciiLettersOnly(span) && NamedColors.TryGetValue(span.ToString(), out uint trimmedRgb))
            {
                argb = 0xFF000000u | trimmedRgb;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Parses CSS <c>border-radius</c> (1 to 4 values in <c>px</c>, <c>%</c>, <c>em</c>, <c>rem</c>, <c>pt</c>, or <c>0</c>).
        /// Elliptical <c>/</c> vertical radii, if present, are ignored and the horizontal radii are returned.
        /// </summary>
        public static bool ParseBorderRadius(string value, int fontPx, int basisW, out int tl, out int tr, out int br, out int bl)
        {
            tl = tr = br = bl = 0;
            if (string.IsNullOrEmpty(value)) return false;

            ReadOnlySpan<char> span = TrimSpan(value.AsSpan());
            if (span.IsEmpty || EqualsAsciiIgnoreCase(span, "none")) return false;

            // CSS border-radius allows "<horiz> / <vert>"; parse the horizontal radius list before '/'.
            int slash = span.IndexOf('/');
            if (slash >= 0)
            {
                span = TrimSpan(span.Slice(0, slash));
                if (span.IsEmpty) return false;
            }

            int v0 = 0, v1 = 0, v2 = 0, v3 = 0;
            int count = 0;
            int i = 0;
            while (i < span.Length)
            {
                while (i < span.Length && IsSpace(span[i])) i++;
                if (i >= span.Length) break;
                int start = i;
                while (i < span.Length && !IsSpace(span[i])) i++;
                if (count >= 4)
                {
                    tl = tr = br = bl = 0;
                    return false;
                }
                if (!TryParseLengthPx(span.Slice(start, i - start), fontPx, DefaultRootFontPx, basisW, allowPercent: true, out int px) || px < 0)
                {
                    tl = tr = br = bl = 0;
                    return false;
                }
                switch (count)
                {
                    case 0: v0 = px; break;
                    case 1: v1 = px; break;
                    case 2: v2 = px; break;
                    case 3: v3 = px; break;
                }
                count++;
            }

            switch (count)
            {
                case 1: tl = tr = br = bl = v0; return true;
                case 2: tl = br = v0; tr = bl = v1; return true;
                case 3: tl = v0; tr = bl = v1; br = v2; return true;
                case 4: tl = v0; tr = v1; br = v2; bl = v3; return true;
                default: return false;
            }
        }

        /// <summary>
        /// Parses CSS <c>box-shadow</c> (supports <c>inset</c>, offsets, optional blur &amp; spread, and colour; ignores <c>none</c>).
        /// For comma-separated shadow lists, returns the first valid shadow.
        /// </summary>
        public static CssBoxShadow ParseBoxShadow(string value, int fontPx, Func<string, uint> colorParser = null)
        {
            if (string.IsNullOrEmpty(value)) return default;
            ReadOnlySpan<char> span = TrimSpan(value.AsSpan());
            if (span.IsEmpty || EqualsAsciiIgnoreCase(span, "none")) return default;

            int pos = 0;
            while (pos < span.Length)
            {
                int layerEnd = FindTopLevelChar(span, pos, ',');
                ReadOnlySpan<char> layer = TrimSpan(span.Slice(pos, layerEnd - pos));
                if (!layer.IsEmpty && !EqualsAsciiIgnoreCase(layer, "none"))
                {
                    CssBoxShadow parsed = ParseSingleBoxShadow(layer, fontPx, colorParser);
                    if (parsed.IsValid) return parsed;
                }
                pos = layerEnd + 1;
            }
            return default;
        }

        private static CssBoxShadow ParseSingleBoxShadow(ReadOnlySpan<char> layer, int fontPx, Func<string, uint> colorParser)
        {
            int offsetX = 0, offsetY = 0, blur = 0, spread = 0;
            int lenCount = 0;
            bool lengthsFinished = false;
            bool inset = false;
            bool hasColor = false;
            uint color = 0xFF000000u;

            int i = 0;
            while (i < layer.Length)
            {
                while (i < layer.Length && IsSpace(layer[i])) i++;
                if (i >= layer.Length) break;

                int start = i;
                int depth = 0;
                while (i < layer.Length)
                {
                    char c = layer[i];
                    if (c == '(') depth++;
                    else if (c == ')' && depth > 0) depth--;
                    else if (depth == 0 && IsSpace(c)) break;
                    i++;
                }

                ReadOnlySpan<char> tok = layer.Slice(start, i - start);
                if (EqualsAsciiIgnoreCase(tok, "inset"))
                {
                    if (inset) return default;
                    if (lenCount > 0) lengthsFinished = true;
                    inset = true;
                    continue;
                }

                if (TryParseLengthPx(tok, fontPx, DefaultRootFontPx, -1, allowPercent: false, out int px))
                {
                    if (lengthsFinished || lenCount >= 4) return default;
                    switch (lenCount)
                    {
                        case 0: offsetX = px; break;
                        case 1: offsetY = px; break;
                        case 2:
                            if (px < 0) return default;
                            blur = px;
                            break;
                        case 3: spread = px; break;
                    }
                    lenCount++;
                    continue;
                }

                if (hasColor) return default;
                if (!TryResolveColor(tok, colorParser, out color)) return default;
                hasColor = true;
                if (lenCount > 0) lengthsFinished = true;
            }

            if (lenCount < 2) return default;

            return new CssBoxShadow
            {
                OffsetX = offsetX,
                OffsetY = offsetY,
                Blur = blur,
                Spread = spread,
                Color = color,
                Inset = inset,
                IsValid = true
            };
        }

        /// <summary>
        /// Parses CSS <c>linear-gradient(...)</c>, <c>repeating-linear-gradient(...)</c>,
        /// <c>-webkit-linear-gradient(...)</c>, or <c>radial-gradient(...)</c> into a two-stop <see cref="CssGradient"/>.
        /// </summary>
        public static CssGradient ParseGradient(string value, Func<string, uint> colorParser = null)
        {
            if (string.IsNullOrEmpty(value)) return default;
            ReadOnlySpan<char> span = TrimSpan(value.AsSpan());
            if (span.IsEmpty || EqualsAsciiIgnoreCase(span, "none")) return default;

            bool isLinear;
            bool isWebkit = false;
            int openIdx;
            if (StartsWithAsciiIgnoreCase(span, "linear-gradient("))
            {
                isLinear = true;
                openIdx = "linear-gradient(".Length - 1;
            }
            else if (StartsWithAsciiIgnoreCase(span, "repeating-linear-gradient("))
            {
                isLinear = true;
                openIdx = "repeating-linear-gradient(".Length - 1;
            }
            else if (StartsWithAsciiIgnoreCase(span, "-webkit-linear-gradient("))
            {
                isLinear = true;
                isWebkit = true;
                openIdx = "-webkit-linear-gradient(".Length - 1;
            }
            else if (StartsWithAsciiIgnoreCase(span, "radial-gradient("))
            {
                isLinear = false;
                openIdx = "radial-gradient(".Length - 1;
            }
            else if (StartsWithAsciiIgnoreCase(span, "repeating-radial-gradient("))
            {
                isLinear = false;
                openIdx = "repeating-radial-gradient(".Length - 1;
            }
            else
            {
                return default;
            }

            int closeIdx = FindMatchingParen(span, openIdx);
            if (closeIdx < 0) return default;

            ReadOnlySpan<char> body = TrimSpan(span.Slice(openIdx + 1, closeIdx - openIdx - 1));
            if (body.IsEmpty) return default;

            float angleDeg = 180f;
            uint startColor = 0, endColor = 0;
            int stopCount = 0;
            int argIndex = 0;

            int pos = 0;
            while (pos < body.Length)
            {
                int comma = FindTopLevelChar(body, pos, ',');
                ReadOnlySpan<char> arg = TrimSpan(body.Slice(pos, comma - pos));
                pos = comma + 1;

                if (arg.IsEmpty) return default;

                if (argIndex == 0)
                {
                    argIndex++;
                    if (isLinear)
                    {
                        if (TryParseGradientAngle(arg, isWebkit, out float parsedAngle))
                        {
                            angleDeg = parsedAngle;
                            continue;
                        }
                    }
                    else
                    {
                        // Radial gradient optional shape/size/position header (e.g. "circle at center").
                        if (!TryParseGradientStopColor(arg, colorParser, out _))
                            continue;
                    }
                }
                else
                {
                    argIndex++;
                }

                if (!TryParseGradientStopColor(arg, colorParser, out uint stopColor))
                    return default;

                if (stopCount == 0) startColor = stopColor;
                endColor = stopColor;
                stopCount++;
            }

            if (stopCount < 2) return default;

            return new CssGradient
            {
                IsLinear = isLinear,
                AngleDeg = angleDeg,
                ColorStart = startColor,
                ColorEnd = endColor,
                IsValid = true
            };
        }

        /// <summary>
        /// Parses CSS <c>background-image</c> (<c>url(...)</c>, gradients, or comma-separated layers)
        /// into <paramref name="spec"/>.
        /// </summary>
        public static bool ParseBackgroundImage(string value, ref CssBackgroundSpec spec, Func<string, uint> colorParser = null)
        {
            spec.ImageUrl = null;
            spec.Gradient = default;

            if (string.IsNullOrEmpty(value)) return false;
            ReadOnlySpan<char> span = TrimSpan(value.AsSpan());
            if (span.IsEmpty || EqualsAsciiIgnoreCase(span, "none")) return false;

            bool any = false;
            int pos = 0;
            while (pos < span.Length)
            {
                int comma = FindTopLevelChar(span, pos, ',');
                ReadOnlySpan<char> layer = TrimSpan(span.Slice(pos, comma - pos));
                pos = comma + 1;

                if (layer.IsEmpty || EqualsAsciiIgnoreCase(layer, "none")) continue;

                if (spec.ImageUrl == null && StartsWithAsciiIgnoreCase(layer, "url("))
                {
                    string url = ExtractUrl(layer);
                    if (url != null)
                    {
                        spec.ImageUrl = url;
                        any = true;
                    }
                }
                else if (!spec.Gradient.IsValid)
                {
                    string gradStr = layer.Length == value.Length ? value : layer.ToString();
                    CssGradient grad = ParseGradient(gradStr, colorParser);
                    if (grad.IsValid)
                    {
                        spec.Gradient = grad;
                        any = true;
                    }
                }
            }

            return any;
        }

        /// <summary>Extracts the first <c>url(...)</c> from a CSS <c>background-image</c> value, or <c>null</c>.</summary>
        public static string ParseBackgroundImage(string value)
        {
            CssBackgroundSpec spec = default;
            ParseBackgroundImage(value, ref spec, null);
            return spec.ImageUrl;
        }

        /// <summary>
        /// Parses CSS <c>background-image</c>, returning the extracted <c>url(...)</c> (if any) and outputting
        /// the parsed <paramref name="gradient"/> (if any).
        /// </summary>
        public static string ParseBackgroundImage(string value, out CssGradient gradient, Func<string, uint> colorParser = null)
        {
            CssBackgroundSpec spec = default;
            ParseBackgroundImage(value, ref spec, colorParser);
            gradient = spec.Gradient;
            return spec.ImageUrl;
        }

        /// <summary>Parses CSS <c>background-size</c> into <paramref name="spec"/>.</summary>
        public static bool ParseBackgroundSize(string value, ref CssBackgroundSpec spec, int fontPx = DefaultRootFontPx, int basisW = 0, int basisH = 0)
        {
            if (ParseBackgroundSize(value, out CssBackgroundSizeMode mode, out int w, out int h, fontPx, basisW, basisH))
            {
                spec.SizeMode = mode;
                spec.SizeW = w;
                spec.SizeH = h;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Parses CSS <c>background-size</c> (<c>auto</c>, <c>cover</c>, <c>contain</c>, or 1–2 explicit lengths/percentages).
        /// </summary>
        public static bool ParseBackgroundSize(string value, out CssBackgroundSizeMode mode, out int sizeW, out int sizeH, int fontPx = DefaultRootFontPx, int basisW = 0, int basisH = 0)
        {
            mode = CssBackgroundSizeMode.Auto;
            sizeW = 0;
            sizeH = 0;
            if (string.IsNullOrEmpty(value)) return false;

            ReadOnlySpan<char> span = TrimSpan(value.AsSpan());
            if (span.IsEmpty) return false;

            // Multiple background layers: inspect the first layer.
            int comma = FindTopLevelChar(span, 0, ',');
            span = TrimSpan(span.Slice(0, comma));
            if (span.IsEmpty) return false;

            if (EqualsAsciiIgnoreCase(span, "cover"))
            {
                mode = CssBackgroundSizeMode.Cover;
                return true;
            }
            if (EqualsAsciiIgnoreCase(span, "contain"))
            {
                mode = CssBackgroundSizeMode.Contain;
                return true;
            }
            if (EqualsAsciiIgnoreCase(span, "auto"))
            {
                mode = CssBackgroundSizeMode.Auto;
                return true;
            }

            ReadOnlySpan<char> t0 = ReadOnlySpan<char>.Empty;
            ReadOnlySpan<char> t1 = ReadOnlySpan<char>.Empty;
            int count = SplitTwoSpaceTokens(span, out t0, out t1);
            if (count == 0 || count > 2) return false;

            bool auto0 = EqualsAsciiIgnoreCase(t0, "auto");
            int w = 0;
            if (!auto0)
            {
                if (!TryParseLengthPx(t0, fontPx, DefaultRootFontPx, basisW > 0 ? basisW : -1, allowPercent: true, out w) || w < 0)
                {
                    // Allow percentage to resolve to 0 when basisW is 0 (caller has no container width yet).
                    if (!IsPercentToken(t0)) return false;
                    w = 0;
                }
            }

            if (count == 1)
            {
                if (auto0)
                {
                    mode = CssBackgroundSizeMode.Auto;
                    return true;
                }
                mode = CssBackgroundSizeMode.Explicit;
                sizeW = w;
                sizeH = 0;
                return true;
            }

            bool auto1 = EqualsAsciiIgnoreCase(t1, "auto");
            int h = 0;
            if (!auto1)
            {
                if (!TryParseLengthPx(t1, fontPx, DefaultRootFontPx, basisH > 0 ? basisH : -1, allowPercent: true, out h) || h < 0)
                {
                    if (!IsPercentToken(t1)) return false;
                    h = 0;
                }
            }

            if (auto0 && auto1)
            {
                mode = CssBackgroundSizeMode.Auto;
                return true;
            }

            mode = CssBackgroundSizeMode.Explicit;
            sizeW = w;
            sizeH = h;
            return true;
        }

        /// <summary>Parses CSS <c>background-position</c> into <paramref name="spec"/>.</summary>
        public static bool ParseBackgroundPosition(string value, ref CssBackgroundSpec spec, int fontPx = DefaultRootFontPx, int basisW = 0, int basisH = 0)
        {
            if (ParseBackgroundPosition(value, out float xPct, out float yPct, fontPx, basisW, basisH))
            {
                spec.PosXPercent = xPct;
                spec.PosYPercent = yPct;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Parses CSS <c>background-position</c> (1, 2, or 4 values using keywords <c>left</c>/<c>center</c>/<c>right</c>/<c>top</c>/<c>bottom</c>,
        /// percentages, or lengths) into X/Y percentages (<c>0..100</c>).
        /// </summary>
        public static bool ParseBackgroundPosition(string value, out float posXPercent, out float posYPercent, int fontPx = DefaultRootFontPx, int basisW = 0, int basisH = 0)
        {
            posXPercent = 0f;
            posYPercent = 0f;
            if (string.IsNullOrEmpty(value)) return false;

            ReadOnlySpan<char> span = TrimSpan(value.AsSpan());
            if (span.IsEmpty) return false;

            int comma = FindTopLevelChar(span, 0, ',');
            span = TrimSpan(span.Slice(0, comma));
            if (span.IsEmpty) return false;

            // Collect up to 4 space-separated tokens on the stack (no allocations).
            int t0s = 0, t0l = 0, t1s = 0, t1l = 0, t2s = 0, t2l = 0, t3s = 0, t3l = 0;
            int count = 0;
            int i = 0;
            while (i < span.Length)
            {
                while (i < span.Length && IsSpace(span[i])) i++;
                if (i >= span.Length) break;
                int start = i;
                while (i < span.Length && !IsSpace(span[i])) i++;
                int len = i - start;
                switch (count)
                {
                    case 0: t0s = start; t0l = len; break;
                    case 1: t1s = start; t1l = len; break;
                    case 2: t2s = start; t2l = len; break;
                    case 3: t3s = start; t3l = len; break;
                    default: return false;
                }
                count++;
            }

            if (count == 1)
            {
                ReadOnlySpan<char> a = span.Slice(t0s, t0l);
                if (EqualsAsciiIgnoreCase(a, "left")) { posXPercent = 0f; posYPercent = 50f; return true; }
                if (EqualsAsciiIgnoreCase(a, "right")) { posXPercent = 100f; posYPercent = 50f; return true; }
                if (EqualsAsciiIgnoreCase(a, "top")) { posXPercent = 50f; posYPercent = 0f; return true; }
                if (EqualsAsciiIgnoreCase(a, "bottom")) { posXPercent = 50f; posYPercent = 100f; return true; }
                if (EqualsAsciiIgnoreCase(a, "center")) { posXPercent = 50f; posYPercent = 50f; return true; }
                if (TryParsePositionScalar(a, fontPx, basisW, out float x))
                {
                    posXPercent = x;
                    posYPercent = 50f;
                    return true;
                }
                return false;
            }

            if (count == 2)
            {
                ReadOnlySpan<char> a = span.Slice(t0s, t0l);
                ReadOnlySpan<char> b = span.Slice(t1s, t1l);

                // If the first token is vertical-only (top/bottom) and second is horizontal or center, swap axes.
                bool aVert = IsVerticalKeyword(a);
                bool bHoriz = IsHorizontalKeyword(b);
                if (aVert && (bHoriz || EqualsAsciiIgnoreCase(b, "center")))
                {
                    return TryParseHorizPos(b, fontPx, basisW, out posXPercent)
                        && TryParseVertPos(a, fontPx, basisH, out posYPercent);
                }

                // If the second token is horizontal-only (left/right) and first is center, swap axes.
                if (bHoriz && EqualsAsciiIgnoreCase(a, "center"))
                {
                    return TryParseHorizPos(b, fontPx, basisW, out posXPercent)
                        && TryParseVertPos(a, fontPx, basisH, out posYPercent);
                }

                return TryParseHorizPos(a, fontPx, basisW, out posXPercent)
                    && TryParseVertPos(b, fontPx, basisH, out posYPercent);
            }

            if (count == 4)
            {
                ReadOnlySpan<char> k0 = span.Slice(t0s, t0l);
                ReadOnlySpan<char> v0 = span.Slice(t1s, t1l);
                ReadOnlySpan<char> k1 = span.Slice(t2s, t2l);
                ReadOnlySpan<char> v1 = span.Slice(t3s, t3l);

                if (!TryParsePositionScalar(v0, fontPx, IsVerticalKeyword(k0) ? basisH : basisW, out float o0)) return false;
                if (!TryParsePositionScalar(v1, fontPx, IsVerticalKeyword(k1) ? basisH : basisW, out float o1)) return false;

                float x = 0f, y = 0f;
                bool hasX = false, hasY = false;

                if (!AssignEdgeOffset(k0, o0, ref x, ref y, ref hasX, ref hasY)) return false;
                if (!AssignEdgeOffset(k1, o1, ref x, ref y, ref hasX, ref hasY)) return false;
                if (!hasX || !hasY) return false;

                posXPercent = x;
                posYPercent = y;
                return true;
            }

            return false;
        }

        // ------------------------------------------------------------------
        // Colour internals (zero-allocation span scanners)
        // ------------------------------------------------------------------

        private static bool TryParseHexColor(ReadOnlySpan<char> h, out uint argb)
        {
            argb = 0;
            int len = h.Length;
            if (len != 3 && len != 4 && len != 6 && len != 8) return false;

            uint x = 0;
            for (int i = 0; i < len; i++)
            {
                int d = HexDigit(h[i]);
                if (d < 0) return false;
                x = (x << 4) | (uint)d;
            }

            switch (len)
            {
                case 3:
                {
                    uint r = ((x >> 8) & 0xFu) * 17u;
                    uint g = ((x >> 4) & 0xFu) * 17u;
                    uint b = (x & 0xFu) * 17u;
                    argb = 0xFF000000u | (r << 16) | (g << 8) | b;
                    return true;
                }
                case 4:
                {
                    uint r = ((x >> 12) & 0xFu) * 17u;
                    uint g = ((x >> 8) & 0xFu) * 17u;
                    uint b = ((x >> 4) & 0xFu) * 17u;
                    uint a = (x & 0xFu) * 17u;
                    argb = (a << 24) | (r << 16) | (g << 8) | b;
                    return true;
                }
                case 6:
                    argb = 0xFF000000u | x;
                    return true;
                case 8:
                    argb = ((x & 0xFFu) << 24) | (x >> 8);
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryParseRgbFunc(ReadOnlySpan<char> inner, out uint argb)
        {
            argb = 0;
            if (!TryReadColorArgs(inner, out ReadOnlySpan<char> c0, out ReadOnlySpan<char> c1, out ReadOnlySpan<char> c2, out ReadOnlySpan<char> c3, out bool hasAlpha))
                return false;

            if (!TryParseScaledChannel(c0, 255f, out float fr)) return false;
            if (!TryParseScaledChannel(c1, 255f, out float fg)) return false;
            if (!TryParseScaledChannel(c2, 255f, out float fb)) return false;

            float alpha = 1f;
            if (hasAlpha && !TryParseScaledChannel(c3, 1f, out alpha)) return false;

            uint r = Clamp255(fr);
            uint g = Clamp255(fg);
            uint b = Clamp255(fb);
            uint a = Clamp255(Clamp01(alpha) * 255f);
            argb = (a << 24) | (r << 16) | (g << 8) | b;
            return true;
        }

        private static bool TryParseHslFunc(ReadOnlySpan<char> inner, out uint argb)
        {
            argb = 0;
            if (!TryReadColorArgs(inner, out ReadOnlySpan<char> c0, out ReadOnlySpan<char> c1, out ReadOnlySpan<char> c2, out ReadOnlySpan<char> c3, out bool hasAlpha))
                return false;

            if (!TryParseHue(c0, out float hueDeg)) return false;

            // CSS4 allows s and l as percentage (e.g. 50% -> 0.5) or unitless number (50 -> 0.5).
            if (!TryParseHslPercentOrNumber(c1, out float sat)) return false;
            if (!TryParseHslPercentOrNumber(c2, out float lig)) return false;

            float alpha = 1f;
            if (hasAlpha && !TryParseScaledChannel(c3, 1f, out alpha)) return false;

            HslToRgb(hueDeg, sat, lig, out uint r, out uint g, out uint b);
            uint a = Clamp255(Clamp01(alpha) * 255f);
            argb = (a << 24) | (r << 16) | (g << 8) | b;
            return true;
        }

        private static bool TryReadColorArgs(
            ReadOnlySpan<char> inner,
            out ReadOnlySpan<char> a0,
            out ReadOnlySpan<char> a1,
            out ReadOnlySpan<char> a2,
            out ReadOnlySpan<char> a3,
            out bool hasAlpha)
        {
            a0 = a1 = a2 = a3 = ReadOnlySpan<char>.Empty;
            hasAlpha = false;
            inner = TrimSpan(inner);
            if (inner.IsEmpty) return false;

            bool hasComma = inner.IndexOf(',') >= 0;
            if (hasComma)
            {
                if (inner.IndexOf('/') >= 0) return false;
                int pos = 0;
                int idx = 0;
                while (pos <= inner.Length)
                {
                    int comma = inner.Slice(pos).IndexOf(',');
                    int end = comma < 0 ? inner.Length : pos + comma;
                    ReadOnlySpan<char> part = TrimSpan(inner.Slice(pos, end - pos));
                    if (part.IsEmpty) return false;
                    switch (idx)
                    {
                        case 0: a0 = part; break;
                        case 1: a1 = part; break;
                        case 2: a2 = part; break;
                        case 3: a3 = part; hasAlpha = true; break;
                        default: return false;
                    }
                    idx++;
                    if (comma < 0) break;
                    pos = end + 1;
                }
                return idx == 3 || idx == 4;
            }

            // Space-separated CSS4 syntax: "c0 c1 c2 [/ alpha]"
            int slash = inner.IndexOf('/');
            ReadOnlySpan<char> mainPart = slash >= 0 ? TrimSpan(inner.Slice(0, slash)) : inner;
            if (slash >= 0)
            {
                ReadOnlySpan<char> alphaPart = TrimSpan(inner.Slice(slash + 1));
                if (alphaPart.IsEmpty || alphaPart.IndexOf('/') >= 0) return false;
                // Alpha part must be a single token without spaces.
                for (int k = 0; k < alphaPart.Length; k++)
                {
                    if (IsSpace(alphaPart[k])) return false;
                }
                a3 = alphaPart;
                hasAlpha = true;
            }

            int i = 0;
            int count = 0;
            while (i < mainPart.Length)
            {
                while (i < mainPart.Length && IsSpace(mainPart[i])) i++;
                if (i >= mainPart.Length) break;
                int start = i;
                while (i < mainPart.Length && !IsSpace(mainPart[i])) i++;
                ReadOnlySpan<char> tok = mainPart.Slice(start, i - start);
                switch (count)
                {
                    case 0: a0 = tok; break;
                    case 1: a1 = tok; break;
                    case 2: a2 = tok; break;
                    default: return false;
                }
                count++;
            }
            return count == 3;
        }

        private static bool TryParseScaledChannel(ReadOnlySpan<char> tok, float numberScale, out float value)
        {
            if (EqualsAsciiIgnoreCase(tok, "none"))
            {
                value = 0f;
                return true;
            }
            if (tok[tok.Length - 1] == '%')
            {
                if (!TryParseFloat(tok.Slice(0, tok.Length - 1), out float pct))
                {
                    value = 0f;
                    return false;
                }
                value = pct / 100f * numberScale;
                return true;
            }
            return TryParseFloat(tok, out value);
        }

        private static bool TryParseHslPercentOrNumber(ReadOnlySpan<char> tok, out float normalized01)
        {
            if (EqualsAsciiIgnoreCase(tok, "none"))
            {
                normalized01 = 0f;
                return true;
            }
            ReadOnlySpan<char> numSpan = tok[tok.Length - 1] == '%' ? tok.Slice(0, tok.Length - 1) : tok;
            if (!TryParseFloat(numSpan, out float v))
            {
                normalized01 = 0f;
                return false;
            }
            // In CSS4 HSL, both "50%" and "50" represent 50% (0.5).
            normalized01 = v / 100f;
            return true;
        }

        private static bool TryParseHue(ReadOnlySpan<char> tok, out float deg)
        {
            deg = 0f;
            if (EqualsAsciiIgnoreCase(tok, "none")) return true;
            if (EndsWithAsciiIgnoreCase(tok, "deg"))
                return TryParseFloat(tok.Slice(0, tok.Length - 3), out deg);
            if (EndsWithAsciiIgnoreCase(tok, "turn"))
            {
                if (!TryParseFloat(tok.Slice(0, tok.Length - 4), out float t)) return false;
                deg = t * 360f;
                return true;
            }
            if (EndsWithAsciiIgnoreCase(tok, "grad"))
            {
                if (!TryParseFloat(tok.Slice(0, tok.Length - 4), out float g)) return false;
                deg = g * 0.9f;
                return true;
            }
            if (EndsWithAsciiIgnoreCase(tok, "rad"))
            {
                if (!TryParseFloat(tok.Slice(0, tok.Length - 3), out float r)) return false;
                deg = r * (180f / (float)Math.PI);
                return true;
            }
            return TryParseFloat(tok, out deg);
        }

        private static void HslToRgb(float hDeg, float s, float l, out uint r, out uint g, out uint b)
        {
            float h = ((hDeg % 360f) + 360f) % 360f / 360f;
            s = Clamp01(s);
            l = Clamp01(l);
            if (s == 0f)
            {
                uint gray = Clamp255(l * 255f);
                r = g = b = gray;
                return;
            }
            float q = l < 0.5f ? l * (1f + s) : l + s - l * s;
            float p = 2f * l - q;
            r = Clamp255(HueChannel(p, q, h + 1f / 3f) * 255f);
            g = Clamp255(HueChannel(p, q, h) * 255f);
            b = Clamp255(HueChannel(p, q, h - 1f / 3f) * 255f);
        }

        private static float HueChannel(float p, float q, float t)
        {
            if (t < 0f) t += 1f;
            if (t > 1f) t -= 1f;
            if (t < 1f / 6f) return p + (q - p) * 6f * t;
            if (t < 0.5f) return q;
            if (t < 2f / 3f) return p + (q - p) * (2f / 3f - t) * 6f;
            return p;
        }

        // ------------------------------------------------------------------
        // Gradient & background helpers
        // ------------------------------------------------------------------

        private static bool TryParseGradientAngle(ReadOnlySpan<char> arg, bool isWebkit, out float angleDeg)
        {
            angleDeg = 180f;

            if (StartsWithAsciiIgnoreCase(arg, "to "))
            {
                ReadOnlySpan<char> dir = TrimSpan(arg.Slice(3));
                return TryParseDirectionKeywords(dir, invertWebkit: false, out angleDeg);
            }

            if (isWebkit && TryParseDirectionKeywords(arg, invertWebkit: true, out angleDeg))
                return true;

            // Check explicit angle units: deg, rad, grad, turn, or unitless 0.
            if (EndsWithAsciiIgnoreCase(arg, "deg") || EndsWithAsciiIgnoreCase(arg, "rad")
                || EndsWithAsciiIgnoreCase(arg, "grad") || EndsWithAsciiIgnoreCase(arg, "turn"))
            {
                if (!TryParseHue(arg, out float deg)) return false;
                angleDeg = NormalizeAngleDeg(deg);
                return true;
            }

            if (TryParseFloat(arg, out float zero) && zero == 0f)
            {
                angleDeg = 0f;
                return true;
            }

            return false;
        }

        private static bool TryParseDirectionKeywords(ReadOnlySpan<char> dir, bool invertWebkit, out float angleDeg)
        {
            angleDeg = 180f;
            int count = SplitTwoSpaceTokens(dir, out ReadOnlySpan<char> k0, out ReadOnlySpan<char> k1);
            if (count == 0 || count > 2) return false;

            bool top = false, bottom = false, left = false, right = false;
            if (!AddDirFlag(k0, ref top, ref bottom, ref left, ref right)) return false;
            if (count == 2 && !AddDirFlag(k1, ref top, ref bottom, ref left, ref right)) return false;
            if ((top && bottom) || (left && right)) return false;

            if (top && right) angleDeg = 45f;
            else if (bottom && right) angleDeg = 135f;
            else if (bottom && left) angleDeg = 225f;
            else if (top && left) angleDeg = 315f;
            else if (top) angleDeg = 0f;
            else if (right) angleDeg = 90f;
            else if (bottom) angleDeg = 180f;
            else if (left) angleDeg = 270f;
            else return false;

            if (invertWebkit)
                angleDeg = NormalizeAngleDeg(angleDeg + 180f);
            return true;
        }

        private static bool AddDirFlag(ReadOnlySpan<char> k, ref bool top, ref bool bottom, ref bool left, ref bool right)
        {
            if (EqualsAsciiIgnoreCase(k, "top")) { if (top) return false; top = true; return true; }
            if (EqualsAsciiIgnoreCase(k, "bottom")) { if (bottom) return false; bottom = true; return true; }
            if (EqualsAsciiIgnoreCase(k, "left")) { if (left) return false; left = true; return true; }
            if (EqualsAsciiIgnoreCase(k, "right")) { if (right) return false; right = true; return true; }
            return false;
        }

        private static bool TryParseGradientStopColor(ReadOnlySpan<char> arg, Func<string, uint> colorParser, out uint color)
        {
            color = 0;
            // First top-level token in a colour stop is the colour (rgb(...) stays intact).
            int i = 0;
            int depth = 0;
            while (i < arg.Length)
            {
                char c = arg[i];
                if (c == '(') depth++;
                else if (c == ')' && depth > 0) depth--;
                else if (depth == 0 && IsSpace(c)) break;
                i++;
            }

            ReadOnlySpan<char> firstTok = arg.Slice(0, i);
            if (TryResolveColor(firstTok, colorParser, out color))
                return true;

            // Handle rare "<position> <color>" stop order by checking the last token.
            if (i < arg.Length)
            {
                int lastSpace = arg.Length - 1;
                depth = 0;
                while (lastSpace >= 0)
                {
                    char c = arg[lastSpace];
                    if (c == ')') depth++;
                    else if (c == '(' && depth > 0) depth--;
                    else if (depth == 0 && IsSpace(c)) break;
                    lastSpace--;
                }
                if (lastSpace >= 0 && lastSpace + 1 < arg.Length)
                {
                    ReadOnlySpan<char> lastTok = arg.Slice(lastSpace + 1);
                    if (TryResolveColor(lastTok, colorParser, out color))
                        return true;
                }
            }

            return false;
        }

        private static bool TryResolveColor(ReadOnlySpan<char> tok, Func<string, uint> colorParser, out uint color)
        {
            color = 0;
            if (tok.IsEmpty) return false;

            if (colorParser != null)
            {
                uint c = colorParser(tok.ToString());
                if (c != 0)
                {
                    color = c;
                    return true;
                }
                // colorParser returns 0 both for unknown tokens and for valid zero-alpha colours
                // (e.g. "transparent", "rgba(0,0,0,0)", "#0000"). Verify with ParseColorFast.
                if (ParseColorFastSpan(tok, out uint fastC))
                {
                    color = fastC;
                    return true;
                }
                return false;
            }

            return ParseColorFastSpan(tok, out color);
        }

        private static bool ParseColorFastSpan(ReadOnlySpan<char> span, out uint argb)
        {
            argb = 0;
            if (span.IsEmpty) return false;
            if (span[0] == '#') return TryParseHexColor(span.Slice(1), out argb);
            if (EqualsAsciiIgnoreCase(span, "transparent")) { argb = 0; return true; }
            if (StartsWithAsciiIgnoreCase(span, "rgb(") || StartsWithAsciiIgnoreCase(span, "rgba("))
            {
                int open = span[3] == '(' ? 3 : 4;
                return span[span.Length - 1] == ')' && TryParseRgbFunc(span.Slice(open + 1, span.Length - open - 2), out argb);
            }
            if (StartsWithAsciiIgnoreCase(span, "hsl(") || StartsWithAsciiIgnoreCase(span, "hsla("))
            {
                int open = span[3] == '(' ? 3 : 4;
                return span[span.Length - 1] == ')' && TryParseHslFunc(span.Slice(open + 1, span.Length - open - 2), out argb);
            }
            if (IsAsciiLettersOnly(span) && NamedColors.TryGetValue(span.ToString(), out uint rgb))
            {
                argb = 0xFF000000u | rgb;
                return true;
            }
            return false;
        }

        private static string ExtractUrl(ReadOnlySpan<char> tok)
        {
            int close = FindMatchingParen(tok, 3);
            if (close < 0) return null;
            ReadOnlySpan<char> inner = TrimSpan(tok.Slice(4, close - 4));
            if (inner.Length >= 2)
            {
                char q = inner[0];
                if ((q == '"' || q == '\'') && inner[inner.Length - 1] == q)
                    inner = TrimSpan(inner.Slice(1, inner.Length - 2));
            }
            return inner.IsEmpty ? null : inner.ToString();
        }

        private static bool TryParseHorizPos(ReadOnlySpan<char> tok, int fontPx, int basisW, out float pct)
        {
            if (EqualsAsciiIgnoreCase(tok, "left")) { pct = 0f; return true; }
            if (EqualsAsciiIgnoreCase(tok, "center")) { pct = 50f; return true; }
            if (EqualsAsciiIgnoreCase(tok, "right")) { pct = 100f; return true; }
            return TryParsePositionScalar(tok, fontPx, basisW, out pct);
        }

        private static bool TryParseVertPos(ReadOnlySpan<char> tok, int fontPx, int basisH, out float pct)
        {
            if (EqualsAsciiIgnoreCase(tok, "top")) { pct = 0f; return true; }
            if (EqualsAsciiIgnoreCase(tok, "center")) { pct = 50f; return true; }
            if (EqualsAsciiIgnoreCase(tok, "bottom")) { pct = 100f; return true; }
            return TryParsePositionScalar(tok, fontPx, basisH, out pct);
        }

        private static bool TryParsePositionScalar(ReadOnlySpan<char> tok, int fontPx, int basis, out float pct)
        {
            pct = 0f;
            if (tok.IsEmpty) return false;
            if (tok[tok.Length - 1] == '%')
                return TryParseFloat(tok.Slice(0, tok.Length - 1), out pct);

            if (!TryParseLengthPx(tok, fontPx, DefaultRootFontPx, -1, allowPercent: false, out int px))
                return false;

            pct = basis > 0 ? px * 100f / basis : 0f;
            return true;
        }

        private static bool AssignEdgeOffset(ReadOnlySpan<char> edge, float offsetPct, ref float x, ref float y, ref bool hasX, ref bool hasY)
        {
            if (EqualsAsciiIgnoreCase(edge, "left")) { if (hasX) return false; x = offsetPct; hasX = true; return true; }
            if (EqualsAsciiIgnoreCase(edge, "right")) { if (hasX) return false; x = 100f - offsetPct; hasX = true; return true; }
            if (EqualsAsciiIgnoreCase(edge, "top")) { if (hasY) return false; y = offsetPct; hasY = true; return true; }
            if (EqualsAsciiIgnoreCase(edge, "bottom")) { if (hasY) return false; y = 100f - offsetPct; hasY = true; return true; }
            return false;
        }

        private static bool IsHorizontalKeyword(ReadOnlySpan<char> tok) =>
            EqualsAsciiIgnoreCase(tok, "left") || EqualsAsciiIgnoreCase(tok, "right");

        private static bool IsVerticalKeyword(ReadOnlySpan<char> tok) =>
            EqualsAsciiIgnoreCase(tok, "top") || EqualsAsciiIgnoreCase(tok, "bottom");

        // ------------------------------------------------------------------
        // Length, number, and span utilities
        // ------------------------------------------------------------------

        private static bool TryParseLengthPx(ReadOnlySpan<char> tok, int fontPx, int rootPx, int percentBasis, bool allowPercent, out int px)
        {
            px = 0;
            if (tok.IsEmpty) return false;
            if (tok.Length == 1 && tok[0] == '0') return true;

            int u = tok.Length;
            while (u > 0 && (IsAsciiLetter(tok[u - 1]) || tok[u - 1] == '%')) u--;
            if (u == 0) return false;

            if (!TryParseFloat(tok.Slice(0, u), out float n)) return false;
            ReadOnlySpan<char> unit = tok.Slice(u);

            if (unit.IsEmpty)
            {
                if (n == 0f) { px = 0; return true; }
                return false;
            }
            if (EqualsAsciiIgnoreCase(unit, "px")) { px = (int)Math.Round(n); return true; }
            if (EqualsAsciiIgnoreCase(unit, "em")) { px = (int)Math.Round(n * fontPx); return true; }
            if (EqualsAsciiIgnoreCase(unit, "rem")) { px = (int)Math.Round(n * rootPx); return true; }
            if (EqualsAsciiIgnoreCase(unit, "pt")) { px = (int)Math.Round(n * 4f / 3f); return true; }
            if (EqualsAsciiIgnoreCase(unit, "ex") || EqualsAsciiIgnoreCase(unit, "ch")) { px = (int)Math.Round(n * fontPx * 0.5f); return true; }
            if (unit.Length == 1 && unit[0] == '%')
            {
                if (!allowPercent || percentBasis < 0) return false;
                px = (int)Math.Round(n * percentBasis / 100f);
                return true;
            }
            return false;
        }

        private static bool IsPercentToken(ReadOnlySpan<char> tok) =>
            tok.Length >= 2 && tok[tok.Length - 1] == '%' && TryParseFloat(tok.Slice(0, tok.Length - 1), out _);

        private static bool TryParseFloat(ReadOnlySpan<char> s, out float value)
        {
            value = 0f;
            if (s.IsEmpty) return false;

            int i = 0;
            bool neg = false;
            if (s[0] == '-' || s[0] == '+')
            {
                neg = s[0] == '-';
                i = 1;
            }

            double whole = 0, frac = 0, scale = 1;
            bool digits = false, dot = false;
            for (; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '0' && c <= '9')
                {
                    digits = true;
                    if (dot) { scale *= 0.1; frac += (c - '0') * scale; }
                    else whole = whole * 10 + (c - '0');
                }
                else if (c == '.' && !dot)
                {
                    dot = true;
                }
                else if ((c == 'e' || c == 'E') && digits)
                {
                    i++;
                    if (i >= s.Length) return false;
                    bool expNeg = false;
                    if (s[i] == '-' || s[i] == '+') { expNeg = s[i] == '-'; i++; }
                    if (i >= s.Length) return false;
                    int exp = 0;
                    for (; i < s.Length; i++)
                    {
                        char ec = s[i];
                        if (ec < '0' || ec > '9') return false;
                        exp = Math.Min(100, exp * 10 + (ec - '0'));
                    }
                    double combined = (whole + frac) * Math.Pow(10.0, expNeg ? -exp : exp);
                    value = (float)(neg ? -combined : combined);
                    return true;
                }
                else
                {
                    return false;
                }
            }

            if (!digits) return false;
            double res = whole + frac;
            value = (float)(neg ? -res : res);
            return true;
        }

        private static int SplitTwoSpaceTokens(ReadOnlySpan<char> span, out ReadOnlySpan<char> t0, out ReadOnlySpan<char> t1)
        {
            t0 = ReadOnlySpan<char>.Empty;
            t1 = ReadOnlySpan<char>.Empty;
            int i = 0;
            int count = 0;
            while (i < span.Length)
            {
                while (i < span.Length && IsSpace(span[i])) i++;
                if (i >= span.Length) break;
                int start = i;
                while (i < span.Length && !IsSpace(span[i])) i++;
                if (count == 0) t0 = span.Slice(start, i - start);
                else if (count == 1) t1 = span.Slice(start, i - start);
                else return 3;
                count++;
            }
            return count;
        }

        private static int FindTopLevelChar(ReadOnlySpan<char> s, int start, char target)
        {
            int depth = 0;
            for (int i = start; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '(') depth++;
                else if (c == ')' && depth > 0) depth--;
                else if (depth == 0 && c == target) return i;
            }
            return s.Length;
        }

        private static int FindMatchingParen(ReadOnlySpan<char> s, int openIdx)
        {
            int depth = 0;
            for (int i = openIdx; i < s.Length; i++)
            {
                if (s[i] == '(') depth++;
                else if (s[i] == ')')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        private static ReadOnlySpan<char> TrimSpan(ReadOnlySpan<char> s)
        {
            int start = 0;
            while (start < s.Length && IsSpace(s[start])) start++;
            int end = s.Length;
            while (end > start && IsSpace(s[end - 1])) end--;
            return s.Slice(start, end - start);
        }

        private static bool IsSpace(char c) => c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\f';

        private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

        private static bool IsAsciiLettersOnly(ReadOnlySpan<char> s)
        {
            for (int i = 0; i < s.Length; i++)
                if (!IsAsciiLetter(s[i])) return false;
            return s.Length > 0;
        }

        private static int HexDigit(char ch)
        {
            if (ch >= '0' && ch <= '9') return ch - '0';
            if (ch >= 'a' && ch <= 'f') return ch - 'a' + 10;
            if (ch >= 'A' && ch <= 'F') return ch - 'A' + 10;
            return -1;
        }

        private static bool EqualsAsciiIgnoreCase(ReadOnlySpan<char> s, string asciiLower)
        {
            if (s.Length != asciiLower.Length) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                if (c != asciiLower[i]) return false;
            }
            return true;
        }

        private static bool StartsWithAsciiIgnoreCase(ReadOnlySpan<char> s, string asciiLowerPrefix)
        {
            if (s.Length < asciiLowerPrefix.Length) return false;
            return EqualsAsciiIgnoreCase(s.Slice(0, asciiLowerPrefix.Length), asciiLowerPrefix);
        }

        private static bool EndsWithAsciiIgnoreCase(ReadOnlySpan<char> s, string asciiLowerSuffix)
        {
            if (s.Length < asciiLowerSuffix.Length) return false;
            return EqualsAsciiIgnoreCase(s.Slice(s.Length - asciiLowerSuffix.Length), asciiLowerSuffix);
        }

        private static float NormalizeAngleDeg(float deg)
        {
            float m = deg % 360f;
            return m < 0f ? m + 360f : m;
        }

        private static float Clamp01(float f) => f <= 0f ? 0f : f >= 1f ? 1f : f;

        private static uint Clamp255(float f)
        {
            if (float.IsNaN(f) || f <= 0f) return 0u;
            if (f >= 255f) return 255u;
            return (uint)(int)(f + 0.5f);
        }
    }
}
