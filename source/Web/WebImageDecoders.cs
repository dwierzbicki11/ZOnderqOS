// ZonderqOS Web - image decoding: JPEG (baseline and progressive), GIF (first frame),
// PNG (all colour types and bit depths, Adam7, with its own inflate) and WebP (in
// WebWebP.cs) in plain managed code, format sniffing, header sizes and scaling.
using System;

namespace ZonderqOS.Web
{
    public enum WebImageFormat { Unknown, Jpeg, Png, Gif, WebP, Svg, Bmp }

    /// <summary>Decoded pixels: 0xAARRGGBB, row by row.</summary>
    public sealed class WebBitmap
    {
        public int Width;
        public int Height;
        public int[] Pixels;
    }

    public static class WebImageCodec
    {
        /// <summary>Images larger than this (in pixels, before scaling) are not decoded.</summary>
        public const int MaxDecodePixels = 3 * 1024 * 1024;

        public static WebImageFormat Sniff(byte[] d)
        {
            if (d == null || d.Length < 12) return WebImageFormat.Unknown;
            if (d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) return WebImageFormat.Jpeg;
            if (d[0] == 0x89 && d[1] == (byte)'P' && d[2] == (byte)'N' && d[3] == (byte)'G') return WebImageFormat.Png;
            if (d[0] == (byte)'G' && d[1] == (byte)'I' && d[2] == (byte)'F' && d[3] == (byte)'8') return WebImageFormat.Gif;
            if (d[0] == (byte)'R' && d[1] == (byte)'I' && d[2] == (byte)'F' && d[3] == (byte)'F' &&
                d[8] == (byte)'W' && d[9] == (byte)'E' && d[10] == (byte)'B' && d[11] == (byte)'P') return WebImageFormat.WebP;
            if (d[0] == (byte)'B' && d[1] == (byte)'M') return WebImageFormat.Bmp;
            for (int i = 0; i < Math.Min(d.Length, 256); i++)
            {
                if (d[i] != (byte)'<') continue;
                if (i + 4 <= d.Length && (d[i + 1] == (byte)'s' || d[i + 1] == (byte)'?' || d[i + 1] == (byte)'!'))
                    return WebImageFormat.Svg;
                break;
            }
            return WebImageFormat.Unknown;
        }

        /// <summary>The size stored in the file's header, read without decoding.</summary>
        public static bool ReadSize(byte[] d, out int width, out int height)
        {
            width = height = 0;
            switch (Sniff(d))
            {
                case WebImageFormat.Jpeg:
                    return WebJpeg.ReadSize(d, out width, out height);
                case WebImageFormat.Png:
                    if (d.Length < 24) return false;
                    width = (d[16] << 24) | (d[17] << 16) | (d[18] << 8) | d[19];
                    height = (d[20] << 24) | (d[21] << 16) | (d[22] << 8) | d[23];
                    return width > 0 && height > 0;
                case WebImageFormat.Gif:
                    width = d[6] | (d[7] << 8);
                    height = d[8] | (d[9] << 8);
                    return width > 0 && height > 0;
                case WebImageFormat.WebP:
                    return WebWebP.ReadSize(d, out width, out height);
                default:
                    return false;
            }
        }

        /// <summary>
        /// Reserves for live managed decoder scratch and the returned ARGB bitmap. The caller
        /// owns the immutable input, scaling buffers and bitmap accounting after decode. This
        /// estimate is for concurrent admission, not cumulative allocations or process RSS.
        /// </summary>
        public static bool TryGetDecodeMemory(byte[] data, long maxPixels, out long bytes)
        {
            bytes = 0;
            if (!ReadSize(data, out int w, out int h)) return false;
            long pixels = (long)w * h;
            if (pixels > maxPixels || pixels > MaxDecodePixels) return false;

            const long overhead = 64 * 1024;
            switch (Sniff(data))
            {
                case WebImageFormat.Jpeg:
                    if (!WebJpeg.TryGetPlaneBytes(data, w, h, out long planes)) return false;
                    bytes = 4 * pixels + planes + overhead;
                    return true;
                case WebImageFormat.Png:
                    if (data.Length < 33 || data[8] != 0 || data[9] != 0 || data[10] != 0 || data[11] != 13 ||
                        data[12] != 'I' || data[13] != 'H' || data[14] != 'D' || data[15] != 'R') return false;
                    // Up to 8 bytes plus one filter byte per pixel, and two rows per Adam7 pass.
                    // Include IDAT stream growth/copy and ancillary chunk payload copies.
                    bytes = 13 * pixels + 56L * w + 4L * data.Length + overhead;
                    return true;
                case WebImageFormat.Gif:
                    bytes = 5 * pixels + data.Length + overhead;
                    return true;
                case WebImageFormat.WebP:
                    return WebWebP.TryGetDecodeMemory(data, maxPixels, out bytes);
                default:
                    return false;
            }
        }

        public static WebBitmap DecodeBounded(byte[] data, long maxPixels)
        {
            if (!TryGetDecodeMemory(data, maxPixels, out _)) return null;
            return DecodeCore(data, Math.Min(maxPixels, MaxDecodePixels), true);
        }

        /// <summary>
        /// Decodes a JPEG, PNG, GIF or WebP. Null when the format is not supported, the image is
        /// larger than MaxDecodePixels, or the data is broken beyond use.
        /// </summary>
        public static WebBitmap Decode(byte[] data) => Decode(data, MaxDecodePixels);

        /// <param name="maxPixels">Larger images are refused: pages use MaxDecodePixels, the desktop allows more.</param>
        public static WebBitmap Decode(byte[] data, long maxPixels)
        {
            if (!ReadSize(data, out int w, out int h) || (long)w * h > maxPixels)
                return null;
            return DecodeCore(data, maxPixels, false);
        }

        private static WebBitmap DecodeCore(byte[] data, long maxPixels, bool bounded)
        {
            try
            {
                switch (Sniff(data))
                {
                    case WebImageFormat.Jpeg: return WebJpeg.Decode(data, maxPixels);
                    case WebImageFormat.Gif: return WebGif.Decode(data, maxPixels, bounded);
                    case WebImageFormat.Png: return WebPng.Decode(data, maxPixels, bounded);
                    case WebImageFormat.WebP: return WebWebP.Decode(data, maxPixels, bounded);
                    default: return null;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Scales to width x height (area average when shrinking, nearest pixel when
        /// growing) and lays transparent pixels over the background colour.
        /// </summary>
        public static int[] Scale(WebBitmap src, int width, int height, uint background)
        {
            var dst = new int[width * height];
            int sw = src.Width, sh = src.Height;
            int[] sp = src.Pixels;
            uint br = (background >> 16) & 0xFF, bgc = (background >> 8) & 0xFF, bb = background & 0xFF;
            for (int y = 0; y < height; y++)
            {
                int y0 = (int)((long)y * sh / height);
                int y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * sh / height));
                for (int x = 0; x < width; x++)
                {
                    int x0 = (int)((long)x * sw / width);
                    int x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * sw / width));
                    uint a = 0, r = 0, g = 0, b = 0, n = 0;
                    for (int yy = y0; yy < y1; yy++)
                    {
                        int row = yy * sw;
                        for (int xx = x0; xx < x1; xx++)
                        {
                            uint p = (uint)sp[row + xx];
                            uint pa = p >> 24;
                            a += pa;
                            r += ((p >> 16) & 0xFF) * pa;
                            g += ((p >> 8) & 0xFF) * pa;
                            b += (p & 0xFF) * pa;
                            n++;
                        }
                    }
                    // Premultiplied average, then over the background.
                    uint ca = a / n;
                    uint cr = a == 0 ? 0 : r / a, cg = a == 0 ? 0 : g / a, cb = a == 0 ? 0 : b / a;
                    cr = (cr * ca + br * (255 - ca)) / 255;
                    cg = (cg * ca + bgc * (255 - ca)) / 255;
                    cb = (cb * ca + bb * (255 - ca)) / 255;
                    dst[y * width + x] = (int)(0xFF000000 | (cr << 16) | (cg << 8) | cb);
                }
            }
            return dst;
        }
    }

    /// <summary>JPEG decoder: baseline and progressive Huffman, 8-bit, 1, 3 or 4 components.</summary>
    public static class WebJpeg
    {
        private static readonly byte[] ZigZag =
        {
            0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
            35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
        };

        private static readonly float[] IdctCos = BuildCos();

        private static float[] BuildCos()
        {
            var t = new float[64];
            for (int x = 0; x < 8; x++)
                for (int u = 0; u < 8; u++)
                    t[x * 8 + u] = (float)((u == 0 ? 1 / Math.Sqrt(2) : 1) * Math.Cos((2 * x + 1) * u * Math.PI / 16) / 2);
            return t;
        }

        public static bool ReadSize(byte[] d, out int width, out int height)
        {
            width = height = 0;
            int p = FrameOffset(d);
            if (p < 0) return false;
            height = (d[p + 5] << 8) | d[p + 6];
            width = (d[p + 7] << 8) | d[p + 8];
            return width > 0 && height > 0;
        }

        internal static bool TryGetPlaneBytes(byte[] d, int width, int height, out long bytes)
        {
            bytes = 0;
            int p = FrameOffset(d);
            if (p < 0 || d[p + 1] > 0xC2 || d.Length - p < 10) return false;
            int count = d[p + 9];
            if ((count != 1 && count != 3 && count != 4) || d.Length - p < 10 + count * 3) return false;
            int hmax = 0, vmax = 0, blocks = 0;
            for (int i = 0; i < count; i++)
            {
                int sampling = d[p + 11 + i * 3];
                int h = sampling >> 4, v = sampling & 15;
                if (h < 1 || h > 4 || v < 1 || v > 4) return false;
                hmax = Math.Max(hmax, h);
                vmax = Math.Max(vmax, v);
                blocks += h * v;
            }
            // Every padded sample has two coefficient bytes and one reconstructed plane byte.
            bytes = 192L * blocks * ((width + 8 * hmax - 1) / (8 * hmax)) *
                ((height + 8 * vmax - 1) / (8 * vmax));
            return true;
        }

        private static int FrameOffset(byte[] d)
        {
            if (d == null || d.Length < 4 || d[0] != 0xFF || d[1] != 0xD8)
                return -1;
            int p = 2;
            while (p <= d.Length - 4)
            {
                if (d[p] != 0xFF) { p++; continue; }
                int m = d[p + 1];
                if (m == 0xFF) { p++; continue; }
                if (m == 0x00 || m == 0xD8 || m == 0x01 || (m >= 0xD0 && m <= 0xD7)) { p += 2; continue; }
                if (m == 0xD9 || m == 0xDA) return -1;
                int len = (d[p + 2] << 8) | d[p + 3];
                if (len < 2) return -1;
                if (m >= 0xC0 && m <= 0xCF && m != 0xC4 && m != 0xC8 && m != 0xCC)
                    return d.Length - p >= 9 ? p : -1;
                if (len > d.Length - p - 2) return -1;
                p += 2 + len;
            }
            return -1;
        }

        public static WebBitmap Decode(byte[] data) => new Decoder(data, WebImageCodec.MaxDecodePixels).Run();
        public static WebBitmap Decode(byte[] data, long maxPixels) => new Decoder(data, maxPixels).Run();

        private sealed class Huffman
        {
            public readonly int[] MaxCode = new int[17];
            public readonly int[] ValPtr = new int[17];
            public readonly int[] MinCode = new int[17];
            public byte[] Values;
        }

        private sealed class Component
        {
            public int Id, H, V, Tq;
            public int BlocksPerLine, BlocksPerColumn, Stride, Rows;
            public short[] Coef;
            public int Pred;
            public Huffman Dc, Ac;
            public byte[] Plane;
        }

        private sealed class Decoder
        {
            private readonly byte[] _d;
            private int _pos;
            private int _bitsData, _bitsCount;
            private readonly int[][] _quant = new int[4][];
            private readonly Huffman[] _dc = new Huffman[4], _ac = new Huffman[4];
            private Component[] _comps;
            private int _width, _height, _hmax, _vmax, _mcusPerLine, _mcusPerColumn;
            private bool _progressive;
            private int _restart;
            private bool _adobe;
            private int _adobeTransform = -1;
            // Scan state.
            private int _ss, _se, _ah, _al, _eobrun, _acState, _acNext;

            private readonly long _maxPixels;
            public Decoder(byte[] d, long maxPixels) { _d = d; _maxPixels = maxPixels; }

            private int U16(int p) => (_d[p] << 8) | _d[p + 1];

            public WebBitmap Run()
            {
                int p = 2, len = _d.Length;
                bool any = false;
                while (p + 1 < len)
                {
                    if (_d[p] != 0xFF) { p++; continue; }
                    int m = _d[p + 1];
                    p += 2;
                    if (m == 0xFF) { p--; continue; }
                    if (m == 0x00 || m == 0x01 || m == 0xD8 || (m >= 0xD0 && m <= 0xD7)) continue;
                    if (m == 0xD9) break;
                    if (p + 2 > len) break;
                    int seg = U16(p);
                    int end = Math.Min(len, p + seg);
                    int q = p + 2;
                    switch (m)
                    {
                        case 0xDB: ReadQuant(q, end); break;
                        case 0xC4: ReadHuffman(q, end); break;
                        case 0xDD: _restart = U16(q); break;
                        case 0xEE:
                            if (end - q >= 12 && _d[q] == 'A' && _d[q + 1] == 'd' && _d[q + 2] == 'o' && _d[q + 3] == 'b' && _d[q + 4] == 'e')
                            {
                                _adobe = true;
                                _adobeTransform = _d[q + 11];
                            }
                            break;
                        case 0xC0: case 0xC1: case 0xC2:
                            if (_comps != null) return null; // one frame only
                            if (!ReadFrame(q, m == 0xC2)) return null;
                            break;
                        case 0xDA:
                            if (_comps == null) return null;
                            _pos = ReadScanHeader(q);
                            try { DecodeScan(); }
                            catch (IndexOutOfRangeException) { return Output(); } // broken data: show what decoded
                            catch (FormatException) { return Output(); }
                            any = true;
                            p = _pos;
                            continue;
                        default:
                            if (m >= 0xC3 && m <= 0xCF) return null; // lossless, hierarchical or arithmetic
                            break;
                    }
                    p += seg;
                }
                return any ? Output() : null;
            }

            private void ReadQuant(int q, int end)
            {
                while (q < end)
                {
                    int pq = _d[q] >> 4, tq = _d[q] & 3;
                    q++;
                    var t = new int[64];
                    for (int j = 0; j < 64; j++)
                    {
                        if (pq == 0) t[ZigZag[j]] = _d[q++];
                        else { t[ZigZag[j]] = U16(q); q += 2; }
                    }
                    _quant[tq] = t;
                }
            }

            private void ReadHuffman(int q, int end)
            {
                while (q + 17 <= end)
                {
                    int tc = _d[q] >> 4, th = _d[q] & 3;
                    q++;
                    var h = new Huffman();
                    int total = 0;
                    var counts = new int[16];
                    for (int i = 0; i < 16; i++) { counts[i] = _d[q + i]; total += counts[i]; }
                    q += 16;
                    if (total > 256 || q + total > end) throw new FormatException("bad DHT");
                    h.Values = new byte[total];
                    Array.Copy(_d, q, h.Values, 0, total);
                    q += total;
                    int code = 0, k = 0;
                    for (int l = 1; l <= 16; l++)
                    {
                        h.ValPtr[l] = k;
                        h.MinCode[l] = code;
                        code += counts[l - 1];
                        k += counts[l - 1];
                        h.MaxCode[l] = counts[l - 1] > 0 ? code - 1 : -1;
                        code <<= 1;
                    }
                    (tc == 0 ? _dc : _ac)[th] = h;
                }
            }

            private bool ReadFrame(int q, bool progressive)
            {
                if (_d[q] != 8) return false;
                _height = U16(q + 1);
                _width = U16(q + 3);
                int n = _d[q + 5];
                if (_width <= 0 || _height <= 0 || (long)_width * _height > _maxPixels) return false;
                if (n != 1 && n != 3 && n != 4) return false;
                _progressive = progressive;
                _comps = new Component[n];
                q += 6;
                for (int i = 0; i < n; i++, q += 3)
                {
                    var c = new Component { Id = _d[q], H = _d[q + 1] >> 4, V = _d[q + 1] & 15, Tq = _d[q + 2] & 3 };
                    if (c.H < 1 || c.H > 4 || c.V < 1 || c.V > 4) return false;
                    _comps[i] = c;
                    _hmax = Math.Max(_hmax, c.H);
                    _vmax = Math.Max(_vmax, c.V);
                }
                _mcusPerLine = (_width + 8 * _hmax - 1) / (8 * _hmax);
                _mcusPerColumn = (_height + 8 * _vmax - 1) / (8 * _vmax);
                foreach (Component c in _comps)
                {
                    c.BlocksPerLine = ((_width * c.H + _hmax - 1) / _hmax + 7) / 8;
                    c.BlocksPerColumn = ((_height * c.V + _vmax - 1) / _vmax + 7) / 8;
                    c.Stride = _mcusPerLine * c.H;
                    c.Rows = _mcusPerColumn * c.V;
                    c.Coef = new short[c.Stride * c.Rows * 64];
                }
                return true;
            }

            private Component[] _scan;

            private int ReadScanHeader(int q)
            {
                int n = _d[q++];
                if (n < 1 || n > 4) throw new FormatException("bad SOS");
                _scan = new Component[n];
                for (int i = 0; i < n; i++, q += 2)
                {
                    int id = _d[q], t = _d[q + 1];
                    Component c = null;
                    foreach (Component k in _comps) if (k.Id == id) c = k;
                    if (c == null) throw new FormatException("bad SOS component");
                    c.Dc = _dc[t >> 4 & 3];
                    c.Ac = _ac[t & 3];
                    _scan[i] = c;
                }
                _ss = _d[q];
                _se = Math.Min(63, (int)_d[q + 1]);
                _ah = _d[q + 2] >> 4;
                _al = _d[q + 2] & 15;
                return q + 3;
            }

            // ---- bits ----------------------------------------------------------

            private int ReadBit()
            {
                if (_bitsCount > 0)
                {
                    _bitsCount--;
                    return (_bitsData >> _bitsCount) & 1;
                }
                if (_pos >= _d.Length)
                {
                    _bitsData = 0;
                    _bitsCount = 7;
                    return 0;
                }
                _bitsData = _d[_pos++];
                if (_bitsData == 0xFF)
                {
                    int next = _pos < _d.Length ? _d[_pos] : 0;
                    if (next == 0) _pos++;
                    else
                    {
                        // A marker inside the scan: stay on it and read zeros.
                        _pos--;
                        _bitsData = 0;
                    }
                }
                _bitsCount = 7;
                return (_bitsData >> 7) & 1;
            }

            private int Receive(int n)
            {
                int v = 0;
                while (n-- > 0) v = (v << 1) | ReadBit();
                return v;
            }

            private int ReceiveExtend(int s)
            {
                if (s == 1) return ReadBit() == 1 ? 1 : -1;
                int v = Receive(s);
                return v >= 1 << (s - 1) ? v : v + (-1 << s) + 1;
            }

            private int DecodeHuffman(Huffman h)
            {
                if (h == null) throw new FormatException("missing Huffman table");
                int code = 0;
                for (int l = 1; l <= 16; l++)
                {
                    code = (code << 1) | ReadBit();
                    if (h.MaxCode[l] >= 0 && code <= h.MaxCode[l])
                    {
                        int i = h.ValPtr[l] + code - h.MinCode[l];
                        return i < h.Values.Length ? h.Values[i] : 0;
                    }
                }
                throw new FormatException("bad Huffman code");
            }

            // ---- scans ---------------------------------------------------------

            private void DecodeScan()
            {
                _bitsCount = 0;
                _eobrun = 0;
                _acState = 0;
                int mcuExpected = _scan.Length == 1
                    ? _scan[0].BlocksPerLine * _scan[0].BlocksPerColumn
                    : _mcusPerLine * _mcusPerColumn;
                int mcu = 0;
                while (mcu < mcuExpected)
                {
                    int toRead = _restart > 0 ? Math.Min(mcuExpected - mcu, _restart) : mcuExpected - mcu;
                    foreach (Component c in _scan) c.Pred = 0;
                    _eobrun = 0;
                    if (_scan.Length == 1)
                    {
                        Component c = _scan[0];
                        for (int n = 0; n < toRead; n++, mcu++)
                        {
                            int row = mcu / c.BlocksPerLine, col = mcu % c.BlocksPerLine;
                            DecodeBlock(c, 64 * (row * c.Stride + col));
                        }
                    }
                    else
                    {
                        for (int n = 0; n < toRead; n++, mcu++)
                        {
                            int mcuRow = mcu / _mcusPerLine, mcuCol = mcu % _mcusPerLine;
                            foreach (Component c in _scan)
                                for (int j = 0; j < c.V; j++)
                                    for (int k = 0; k < c.H; k++)
                                        DecodeBlock(c, 64 * ((mcuRow * c.V + j) * c.Stride + mcuCol * c.H + k));
                        }
                    }
                    // Find the next marker: a restart continues the scan, anything else ends it.
                    _bitsCount = 0;
                    int q = _pos;
                    while (q + 1 < _d.Length && !(_d[q] == 0xFF && _d[q + 1] != 0 && _d[q + 1] != 0xFF)) q++;
                    if (q + 1 >= _d.Length) { _pos = _d.Length; return; }
                    int marker = _d[q + 1];
                    if (marker >= 0xD0 && marker <= 0xD7) _pos = q + 2;
                    else { _pos = q; return; }
                }
            }

            private void DecodeBlock(Component c, int off)
            {
                short[] b = c.Coef;
                if (!_progressive)
                {
                    int t = DecodeHuffman(c.Dc);
                    int diff = t == 0 ? 0 : ReceiveExtend(t);
                    c.Pred += diff;
                    b[off] = (short)c.Pred;
                    int k = 1;
                    while (k < 64)
                    {
                        int rs = DecodeHuffman(c.Ac);
                        int s = rs & 15, r = rs >> 4;
                        if (s == 0)
                        {
                            if (r < 15) break;
                            k += 16;
                            continue;
                        }
                        k += r;
                        if (k > 63) break;
                        b[off + ZigZag[k]] = (short)ReceiveExtend(s);
                        k++;
                    }
                    return;
                }

                if (_ss == 0)
                {
                    if (_ah == 0)
                    {
                        int t = DecodeHuffman(c.Dc);
                        int diff = t == 0 ? 0 : ReceiveExtend(t) << _al;
                        c.Pred += diff;
                        b[off] = (short)c.Pred;
                    }
                    else if (ReadBit() == 1)
                    {
                        b[off] |= (short)(1 << _al);
                    }
                    return;
                }

                if (_ah == 0)
                {
                    if (_eobrun > 0) { _eobrun--; return; }
                    int k = _ss;
                    while (k <= _se)
                    {
                        int rs = DecodeHuffman(c.Ac);
                        int s = rs & 15, r = rs >> 4;
                        if (s == 0)
                        {
                            if (r < 15)
                            {
                                _eobrun = Receive(r) + (1 << r) - 1;
                                break;
                            }
                            k += 16;
                            continue;
                        }
                        k += r;
                        if (k > 63) break;
                        b[off + ZigZag[k]] = (short)(ReceiveExtend(s) * (1 << _al));
                        k++;
                    }
                    return;
                }

                // AC refinement.
                {
                    int k = _ss, e = _se, r = 0;
                    while (k <= e)
                    {
                        int z = off + ZigZag[k];
                        int sign = b[z] < 0 ? -1 : 1;
                        switch (_acState)
                        {
                            case 0:
                            {
                                int rs = DecodeHuffman(c.Ac);
                                int s = rs & 15;
                                r = rs >> 4;
                                if (s == 0)
                                {
                                    if (r < 15)
                                    {
                                        _eobrun = Receive(r) + (1 << r);
                                        _acState = 4;
                                    }
                                    else
                                    {
                                        r = 16;
                                        _acState = 1;
                                    }
                                }
                                else
                                {
                                    if (s != 1) throw new FormatException("bad AC refinement");
                                    _acNext = ReceiveExtend(s);
                                    _acState = r != 0 ? 2 : 3;
                                }
                                continue;
                            }
                            case 1:
                            case 2:
                                if (b[z] != 0)
                                    b[z] += (short)(sign * (ReadBit() << _al));
                                else
                                {
                                    r--;
                                    if (r == 0) _acState = _acState == 2 ? 3 : 0;
                                }
                                break;
                            case 3:
                                if (b[z] != 0)
                                    b[z] += (short)(sign * (ReadBit() << _al));
                                else
                                {
                                    b[z] = (short)(_acNext << _al);
                                    _acState = 0;
                                }
                                break;
                            case 4:
                                if (b[z] != 0)
                                    b[z] += (short)(sign * (ReadBit() << _al));
                                break;
                        }
                        k++;
                    }
                    if (_acState == 4)
                    {
                        _eobrun--;
                        if (_eobrun == 0) _acState = 0;
                    }
                }
            }

            // ---- output --------------------------------------------------------

            private WebBitmap Output()
            {
                var tmp = new float[64];
                var blk = new float[64];
                foreach (Component c in _comps)
                {
                    int pw = c.Stride * 8;
                    c.Plane = new byte[pw * c.Rows * 8];
                    int[] q = _quant[c.Tq] ?? Ones;
                    for (int row = 0; row < c.Rows; row++)
                    {
                        for (int col = 0; col < c.Stride; col++)
                        {
                            int off = 64 * (row * c.Stride + col);
                            for (int i = 0; i < 64; i++) blk[i] = c.Coef[off + i] * q[i];
                            Idct(blk, tmp);
                            int baseIdx = row * 8 * pw + col * 8;
                            for (int y = 0; y < 8; y++)
                                for (int x = 0; x < 8; x++)
                                {
                                    int v = (int)Math.Round(blk[y * 8 + x] + 128);
                                    c.Plane[baseIdx + y * pw + x] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
                                }
                        }
                    }
                    c.Coef = null; // free the coefficients early
                }

                var px = new int[_width * _height];
                int n = _comps.Length;
                bool rgb = n == 3 && ((_adobe && _adobeTransform == 0) ||
                                      (_comps[0].Id == 'R' && _comps[1].Id == 'G' && _comps[2].Id == 'B'));
                for (int y = 0; y < _height; y++)
                {
                    for (int x = 0; x < _width; x++)
                    {
                        int c0 = Sample(_comps[0], x, y);
                        int r, g, b;
                        if (n == 1)
                        {
                            r = g = b = c0;
                        }
                        else
                        {
                            int c1 = Sample(_comps[1], x, y), c2 = Sample(_comps[2], x, y);
                            if (rgb || (n == 4 && _adobeTransform != 2)) { r = c0; g = c1; b = c2; }
                            else
                            {
                                int cb = c1 - 128, cr = c2 - 128;
                                r = Clamp(c0 + ((91881 * cr) >> 16));
                                g = Clamp(c0 - ((22554 * cb + 46802 * cr) >> 16));
                                b = Clamp(c0 + ((116130 * cb) >> 16));
                            }
                            if (n == 4)
                            {
                                // Adobe CMYK and YCCK are stored inverted: the colour is C*K.
                                int k = Sample(_comps[3], x, y);
                                if (!_adobe) { r = 255 - r; g = 255 - g; b = 255 - b; k = 255 - k; }
                                r = r * k / 255;
                                g = g * k / 255;
                                b = b * k / 255;
                            }
                        }
                        px[y * _width + x] = (int)(0xFF000000u | (uint)(r << 16) | (uint)(g << 8) | (uint)b);
                    }
                }
                return new WebBitmap { Width = _width, Height = _height, Pixels = px };
            }

            private static readonly int[] Ones = BuildOnes();
            private static int[] BuildOnes() { var o = new int[64]; for (int i = 0; i < 64; i++) o[i] = 1; return o; }

            private int Sample(Component c, int x, int y)
            {
                int sx = c.H == _hmax ? x : x * c.H / _hmax;
                int sy = c.V == _vmax ? y : y * c.V / _vmax;
                return c.Plane[sy * c.Stride * 8 + sx];
            }

            private static int Clamp(int v) => v < 0 ? 0 : v > 255 ? 255 : v;

            /// <summary>In-place 8x8 inverse DCT of blk (natural order), using tmp.</summary>
            private static void Idct(float[] blk, float[] tmp)
            {
                float[] cos = IdctCos;
                for (int v = 0; v < 8; v++)
                {
                    int r = v * 8;
                    bool zero = true;
                    for (int u = 1; u < 8; u++) if (blk[r + u] != 0) { zero = false; break; }
                    if (zero)
                    {
                        float dc = blk[r] * cos[0];
                        for (int x = 0; x < 8; x++) tmp[r + x] = dc;
                        continue;
                    }
                    for (int x = 0; x < 8; x++)
                    {
                        float s = 0;
                        int cx = x * 8;
                        for (int u = 0; u < 8; u++) s += blk[r + u] * cos[cx + u];
                        tmp[r + x] = s;
                    }
                }
                for (int x = 0; x < 8; x++)
                {
                    for (int y = 0; y < 8; y++)
                    {
                        float s = 0;
                        int cy = y * 8;
                        for (int v = 0; v < 8; v++) s += tmp[v * 8 + x] * cos[cy + v];
                        blk[y * 8 + x] = s;
                    }
                }
            }
        }
    }

    /// <summary>GIF decoder: the first frame, with transparency.</summary>
    public static class WebGif
    {
        public static WebBitmap Decode(byte[] d) => Decode(d, WebImageCodec.MaxDecodePixels);

        public static WebBitmap Decode(byte[] d, long maxPixels) => Decode(d, maxPixels, false);

        internal static WebBitmap Decode(byte[] d, long maxPixels, bool bounded)
        {
            if (d.Length < 13) return null;
            int w = d[6] | (d[7] << 8), h = d[8] | (d[9] << 8);
            if (w <= 0 || h <= 0 || (long)w * h > maxPixels) return null;
            int flags = d[10];
            int p = 13;
            int[] global = null;
            if ((flags & 0x80) != 0)
            {
                int size = 2 << (flags & 7);
                if (p + size * 3 > d.Length) return null;
                global = ReadPalette(d, p, size);
                p += size * 3;
            }
            int transparent = -1;
            while (p < d.Length)
            {
                int b = d[p++];
                if (b == 0x3B) break;
                if (b == 0x21)
                {
                    if (p >= d.Length) break;
                    int label = d[p++];
                    if (label == 0xF9 && p + 5 < d.Length && d[p] == 4)
                    {
                        if ((d[p + 1] & 1) != 0) transparent = d[p + 4];
                    }
                    p = SkipBlocks(d, p);
                    continue;
                }
                if (b != 0x2C) return null;
                if (p + 9 > d.Length) return null;
                int fx = d[p] | (d[p + 1] << 8), fy = d[p + 2] | (d[p + 3] << 8);
                int fw = d[p + 4] | (d[p + 5] << 8), fh = d[p + 6] | (d[p + 7] << 8);
                long framePixels = (long)fw * fh;
                if (bounded && framePixels > (long)w * h) return null;
                int ff = d[p + 8];
                p += 9;
                int[] palette = global;
                if ((ff & 0x80) != 0)
                {
                    int size = 2 << (ff & 7);
                    if (p + size * 3 > d.Length) return null;
                    palette = ReadPalette(d, p, size);
                    p += size * 3;
                }
                if (palette == null || p >= d.Length) return null;
                int minCode = d[p++];
                if (minCode < 2 || minCode > 8) return null;
                // Concatenate the data sub-blocks.
                int start = p, total = 0;
                while (p < d.Length && d[p] != 0) { total += d[p]; p += d[p] + 1; }
                if (bounded && total > d.Length) return null;
                var lzw = new byte[total];
                int o = 0;
                for (int q = start; q < d.Length && d[q] != 0 && o < total; q += d[q] + 1)
                {
                    int n = Math.Min(d[q], d.Length - q - 1);
                    Array.Copy(d, q + 1, lzw, o, Math.Min(n, total - o));
                    o += n;
                }
                byte[] idx = Lzw(lzw, minCode, fw * fh);
                var px = new int[w * h]; // transparent black by default
                bool interlaced = (ff & 0x40) != 0;
                for (int i = 0; i < fh; i++)
                {
                    int row = interlaced ? InterlacedRow(i, fh) : i;
                    int ty = fy + row;
                    if (ty >= h) continue;
                    for (int x = 0; x < fw; x++)
                    {
                        int tx = fx + x;
                        if (tx >= w) break;
                        int ci = idx[i * fw + x];
                        if (ci == transparent || ci >= palette.Length) continue;
                        px[ty * w + tx] = palette[ci];
                    }
                }
                return new WebBitmap { Width = w, Height = h, Pixels = px };
            }
            return null;
        }

        private static int[] ReadPalette(byte[] d, int p, int size)
        {
            var pal = new int[size];
            for (int i = 0; i < size; i++, p += 3)
                pal[i] = (int)(0xFF000000u | (uint)(d[p] << 16) | (uint)(d[p + 1] << 8) | d[p + 2]);
            return pal;
        }

        private static int SkipBlocks(byte[] d, int p)
        {
            while (p < d.Length && d[p] != 0) p += d[p] + 1;
            return p + 1;
        }

        private static int InterlacedRow(int i, int h)
        {
            int pass1 = (h + 7) / 8, pass2 = (h + 3) / 8, pass3 = (h + 1) / 4;
            if (i < pass1) return i * 8;
            i -= pass1;
            if (i < pass2) return 4 + i * 8;
            i -= pass2;
            if (i < pass3) return 2 + i * 4;
            i -= pass3;
            return 1 + i * 2;
        }

        private static byte[] Lzw(byte[] data, int minCode, int count)
        {
            var output = new byte[count];
            var prefix = new short[4096];
            var suffix = new byte[4096];
            var stack = new byte[4097];
            int clear = 1 << minCode, eoi = clear + 1;
            for (int i = 0; i < clear; i++) suffix[i] = (byte)i;
            int codeSize = minCode + 1, mask = (1 << codeSize) - 1, avail = clear + 2;
            int old = -1, first = 0, outPos = 0;
            int datum = 0, bits = 0, pos = 0;
            while (outPos < count)
            {
                while (bits < codeSize)
                {
                    if (pos >= data.Length) return output;
                    datum |= data[pos++] << bits;
                    bits += 8;
                }
                int code = datum & mask;
                datum >>= codeSize;
                bits -= codeSize;
                if (code == clear)
                {
                    codeSize = minCode + 1;
                    mask = (1 << codeSize) - 1;
                    avail = clear + 2;
                    old = -1;
                    continue;
                }
                if (code == eoi) break;
                if (old == -1)
                {
                    if (code >= clear) return output;
                    output[outPos++] = suffix[code];
                    old = first = code;
                    continue;
                }
                int incode = code, sp = 0;
                if (code >= avail)
                {
                    if (code > avail) return output;
                    stack[sp++] = (byte)first;
                    code = old;
                }
                while (code >= clear)
                {
                    if (sp >= 4096) return output;
                    stack[sp++] = suffix[code];
                    code = prefix[code];
                }
                first = suffix[code];
                stack[sp++] = (byte)first;
                if (avail < 4096)
                {
                    prefix[avail] = (short)old;
                    suffix[avail] = (byte)first;
                    avail++;
                    if ((avail & mask) == 0 && avail < 4096)
                    {
                        codeSize++;
                        mask = (1 << codeSize) - 1;
                    }
                }
                old = incode;
                while (sp > 0 && outPos < count) output[outPos++] = stack[--sp];
            }
            return output;
        }
    }
}

namespace ZonderqOS.Web
{
    /// <summary>PNG decoder: every colour type and bit depth, palettes with tRNS, Adam7 interlacing.</summary>
    public static class WebPng
    {
        public static WebBitmap Decode(byte[] d) => Decode(d, WebImageCodec.MaxDecodePixels);

        /// <param name="maxPixels">Larger images are refused (the desktop allows more than web pages).</param>
        public static WebBitmap Decode(byte[] d, long maxPixels) => Decode(d, maxPixels, false);

        internal static WebBitmap Decode(byte[] d, long maxPixels, bool bounded)
        {
            if (d == null || d.Length < 33) return null;
            int p = 8;
            int width = 0, height = 0, depth = 0, color = 0, interlace = 0;
            int[] palette = null;
            byte[] trns = null;
            var idat = new System.IO.MemoryStream();
            while (p + 8 <= d.Length)
            {
                int len = (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3];
                if (len < 0 || p + 12 + (long)len > d.Length) break;
                string type = ((char)d[p + 4]).ToString() + (char)d[p + 5] + (char)d[p + 6] + (char)d[p + 7];
                int q = p + 8;
                switch (type)
                {
                    case "IHDR":
                        if (bounded && p != 8) return null;
                        width = (d[q] << 24) | (d[q + 1] << 16) | (d[q + 2] << 8) | d[q + 3];
                        height = (d[q + 4] << 24) | (d[q + 5] << 16) | (d[q + 6] << 8) | d[q + 7];
                        depth = d[q + 8];
                        color = d[q + 9];
                        interlace = d[q + 12];
                        break;
                    case "PLTE":
                        palette = new int[len / 3];
                        for (int i = 0; i < palette.Length; i++)
                            palette[i] = (int)(0xFF000000u | (uint)(d[q + i * 3] << 16) | (uint)(d[q + i * 3 + 1] << 8) | d[q + i * 3 + 2]);
                        break;
                    case "tRNS":
                        trns = new byte[len];
                        Array.Copy(d, q, trns, 0, len);
                        break;
                    case "IDAT":
                        idat.Write(d, q, len);
                        break;
                }
                if (type == "IEND") break;
                p += 12 + len;
            }
            if (width <= 0 || height <= 0 || (long)width * height > maxPixels) return null;
            int channels;
            switch (color)
            {
                case 0: channels = 1; break;
                case 2: channels = 3; break;
                case 3: channels = 1; if (palette == null) return null; break;
                case 4: channels = 2; break;
                case 6: channels = 4; break;
                default: return null;
            }
            if (depth != 1 && depth != 2 && depth != 4 && depth != 8 && depth != 16) return null;
            if ((color == 2 || color == 4 || color == 6) && depth < 8) return null;
            if (color == 3 && depth == 16) return null;
            int bitsPerPixel = channels * depth;
            int bpp = Math.Max(1, bitsPerPixel / 8); // filter step in bytes

            // Size of the filtered data, pass by pass.
            long expected = 0;
            for (int pass = 0; pass < (interlace == 1 ? 7 : 1); pass++)
            {
                PassSize(interlace == 1 ? pass : -1, width, height, out int pw, out int ph);
                if (pw > 0 && ph > 0) expected += (long)ph * (1 + ((long)pw * bitsPerPixel + 7) / 8);
            }
            byte[] z = idat.ToArray();
            if (z.Length < 2) return null;
            byte[] raw = WebInflate.Inflate(z, 2, (int)expected);
            if (raw == null) return null;

            var px = new int[width * height];
            int pos = 0;
            for (int pass = 0; pass < (interlace == 1 ? 7 : 1); pass++)
            {
                int ip = interlace == 1 ? pass : -1;
                PassSize(ip, width, height, out int pw, out int ph);
                if (pw <= 0 || ph <= 0) continue;
                int rowBytes = (int)(((long)pw * bitsPerPixel + 7) / 8);
                var prev = new byte[rowBytes];
                var cur = new byte[rowBytes];
                for (int y = 0; y < ph; y++)
                {
                    if (pos + 1 + rowBytes > raw.Length) return Finish(px, width, height);
                    int filter = raw[pos++];
                    Array.Copy(raw, pos, cur, 0, rowBytes);
                    pos += rowBytes;
                    Unfilter(filter, cur, prev, bpp);
                    int ty = ip < 0 ? y : StartY[ip] + y * StepY[ip];
                    for (int x = 0; x < pw; x++)
                    {
                        int tx = ip < 0 ? x : StartX[ip] + x * StepX[ip];
                        px[ty * width + tx] = Pixel(cur, x, color, depth, palette, trns);
                    }
                    var t = prev; prev = cur; cur = t;
                }
            }
            return Finish(px, width, height);
        }

        private static WebBitmap Finish(int[] px, int w, int h) => new WebBitmap { Width = w, Height = h, Pixels = px };

        private static readonly int[] StartX = { 0, 4, 0, 2, 0, 1, 0 };
        private static readonly int[] StartY = { 0, 0, 4, 0, 2, 0, 1 };
        private static readonly int[] StepX = { 8, 8, 4, 4, 2, 2, 1 };
        private static readonly int[] StepY = { 8, 8, 8, 4, 4, 2, 2 };

        private static void PassSize(int pass, int w, int h, out int pw, out int ph)
        {
            if (pass < 0) { pw = w; ph = h; return; }
            pw = (w - StartX[pass] + StepX[pass] - 1) / StepX[pass];
            ph = (h - StartY[pass] + StepY[pass] - 1) / StepY[pass];
            if (w <= StartX[pass]) pw = 0;
            if (h <= StartY[pass]) ph = 0;
        }

        private static void Unfilter(int filter, byte[] cur, byte[] prev, int bpp)
        {
            int n = cur.Length;
            switch (filter)
            {
                case 1:
                    for (int i = bpp; i < n; i++) cur[i] = (byte)(cur[i] + cur[i - bpp]);
                    break;
                case 2:
                    for (int i = 0; i < n; i++) cur[i] = (byte)(cur[i] + prev[i]);
                    break;
                case 3:
                    for (int i = 0; i < n; i++) cur[i] = (byte)(cur[i] + (((i >= bpp ? cur[i - bpp] : 0) + prev[i]) >> 1));
                    break;
                case 4:
                    for (int i = 0; i < n; i++)
                    {
                        int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                        int pp = a + b - c, pa = Math.Abs(pp - a), pb = Math.Abs(pp - b), pc = Math.Abs(pp - c);
                        cur[i] = (byte)(cur[i] + (pa <= pb && pa <= pc ? a : pb <= pc ? b : c));
                    }
                    break;
            }
        }

        private static int Sample(byte[] row, int index, int depth)
        {
            switch (depth)
            {
                case 8: return row[index];
                case 16: return row[index * 2]; // the high byte
                default:
                    int bit = index * depth;
                    return (row[bit >> 3] >> (8 - depth - (bit & 7))) & ((1 << depth) - 1);
            }
        }

        private static int Pixel(byte[] row, int x, int color, int depth, int[] palette, byte[] trns)
        {
            switch (color)
            {
                case 3:
                {
                    int i = Sample(row, x, depth);
                    int c = i < palette.Length ? palette[i] : unchecked((int)0xFF000000);
                    if (trns != null && i < trns.Length) c = (c & 0xFFFFFF) | (trns[i] << 24);
                    return c;
                }
                case 0:
                {
                    int raw = depth == 16 ? (row[x * 2] << 8) | row[x * 2 + 1] : Sample(row, x, depth);
                    int g = depth == 16 ? raw >> 8 : raw * 255 / ((1 << depth) - 1);
                    int a = 255;
                    if (trns != null && trns.Length >= 2 && ((trns[0] << 8) | trns[1]) == raw) a = 0;
                    return (a << 24) | (g << 16) | (g << 8) | g;
                }
                case 2:
                {
                    int r, g, b, a = 255;
                    if (depth == 8) { r = row[x * 3]; g = row[x * 3 + 1]; b = row[x * 3 + 2]; }
                    else
                    {
                        int r16 = (row[x * 6] << 8) | row[x * 6 + 1], g16 = (row[x * 6 + 2] << 8) | row[x * 6 + 3], b16 = (row[x * 6 + 4] << 8) | row[x * 6 + 5];
                        r = r16 >> 8; g = g16 >> 8; b = b16 >> 8;
                        if (trns != null && trns.Length >= 6 && ((trns[0] << 8) | trns[1]) == r16 && ((trns[2] << 8) | trns[3]) == g16 && ((trns[4] << 8) | trns[5]) == b16) a = 0;
                    }
                    if (depth == 8 && trns != null && trns.Length >= 6 && trns[1] == r && trns[3] == g && trns[5] == b) a = 0;
                    return (a << 24) | (r << 16) | (g << 8) | b;
                }
                case 4:
                {
                    int g = depth == 8 ? row[x * 2] : row[x * 4], a = depth == 8 ? row[x * 2 + 1] : row[x * 4 + 2];
                    return (a << 24) | (g << 16) | (g << 8) | g;
                }
                default:
                {
                    int r, g, b, a;
                    if (depth == 8) { r = row[x * 4]; g = row[x * 4 + 1]; b = row[x * 4 + 2]; a = row[x * 4 + 3]; }
                    else { r = row[x * 8]; g = row[x * 8 + 2]; b = row[x * 8 + 4]; a = row[x * 8 + 6]; }
                    return (a << 24) | (r << 16) | (g << 8) | b;
                }
            }
        }
    }

    /// <summary>DEFLATE (RFC 1951) decompression into a buffer of known size.</summary>
    public static class WebInflate
    {
        private static readonly int[] LenBase = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 };
        private static readonly int[] LenExtra = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
        private static readonly int[] DistBase = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577 };
        private static readonly int[] DistExtra = { 0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13 };
        private static readonly byte[] CodeLengthOrder = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };

        private sealed class Table
        {
            public readonly short[] Counts = new short[16];
            public short[] Symbols;
        }

        private sealed class State
        {
            public byte[] In;
            public int Pos;
            public int Bit, BitCount;
            public byte[] Out;
            public int OutPos;

            public int Bits(int n)
            {
                int v = Bit;
                while (BitCount < n)
                {
                    if (Pos >= In.Length) throw new FormatException("inflate: out of input");
                    v |= In[Pos++] << BitCount;
                    BitCount += 8;
                }
                Bit = v >> n;
                BitCount -= n;
                return v & ((1 << n) - 1);
            }

            public int Decode(Table t)
            {
                int code = 0, first = 0, index = 0;
                for (int len = 1; len < 16; len++)
                {
                    code |= Bits(1);
                    int count = t.Counts[len];
                    if (code - count < first) return t.Symbols[index + (code - first)];
                    index += count;
                    first += count;
                    first <<= 1;
                    code <<= 1;
                }
                throw new FormatException("inflate: bad code");
            }
        }

        private static Table Build(byte[] lengths, int offset, int n)
        {
            var t = new Table { Symbols = new short[n] };
            for (int i = 0; i < n; i++) t.Counts[lengths[offset + i]]++;
            t.Counts[0] = 0;
            var offs = new short[16];
            for (int len = 1; len < 15; len++) offs[len + 1] = (short)(offs[len] + t.Counts[len]);
            for (int i = 0; i < n; i++)
                if (lengths[offset + i] != 0) t.Symbols[offs[lengths[offset + i]]++] = (short)i;
            return t;
        }

        private static readonly Table FixedLit = BuildFixedLit();
        private static readonly Table FixedDist = BuildFixedDist();

        /// <summary>Inflates data[start..] into exactly <paramref name="size"/> bytes (a shorter result is zero-padded). Null on broken data with nothing usable.</summary>
        public static byte[] Inflate(byte[] data, int start, int size)
        {
            var s = new State { In = data, Pos = start, Out = new byte[size] };
            try
            {
                int last;
                do
                {
                    last = s.Bits(1);
                    int type = s.Bits(2);
                    if (type == 0) Stored(s);
                    else if (type == 1) Codes(s, FixedLit, FixedDist);
                    else if (type == 2) Dynamic(s);
                    else throw new FormatException("inflate: bad block type");
                } while (last == 0 && s.OutPos < size);
            }
            catch (FormatException)
            {
                if (s.OutPos == 0) return null;
            }
            catch (IndexOutOfRangeException)
            {
                if (s.OutPos == 0) return null;
            }
            return s.Out;
        }

        private static void Stored(State s)
        {
            s.Bit = 0;
            s.BitCount = 0;
            if (s.Pos + 4 > s.In.Length) throw new FormatException("inflate: short stored block");
            int len = s.In[s.Pos] | (s.In[s.Pos + 1] << 8);
            s.Pos += 4;
            int n = Math.Min(len, Math.Min(s.In.Length - s.Pos, s.Out.Length - s.OutPos));
            Array.Copy(s.In, s.Pos, s.Out, s.OutPos, n);
            s.Pos += len;
            s.OutPos += n;
        }

        private static Table BuildFixedLit()
        {
            var lengths = new byte[288];
            for (int i = 0; i < 144; i++) lengths[i] = 8;
            for (int i = 144; i < 256; i++) lengths[i] = 9;
            for (int i = 256; i < 280; i++) lengths[i] = 7;
            for (int i = 280; i < 288; i++) lengths[i] = 8;
            return Build(lengths, 0, lengths.Length);
        }

        private static Table BuildFixedDist()
        {
            var lengths = new byte[30];
            for (int i = 0; i < lengths.Length; i++) lengths[i] = 5;
            return Build(lengths, 0, lengths.Length);
        }

        private static void Dynamic(State s)
        {
            int nlen = s.Bits(5) + 257, ndist = s.Bits(5) + 1, ncode = s.Bits(4) + 4;
            if (nlen > 286 || ndist > 30) throw new FormatException("inflate: bad counts");
            var lengths = new byte[320];
            for (int i = 0; i < ncode; i++) lengths[CodeLengthOrder[i]] = (byte)s.Bits(3);
            Table lencode = Build(lengths, 0, 19);
            Array.Clear(lengths, 0, 19);
            int index = 0;
            while (index < nlen + ndist)
            {
                int sym = s.Decode(lencode);
                if (sym < 16) { lengths[index++] = (byte)sym; continue; }
                int len = 0, repeat;
                if (sym == 16)
                {
                    if (index == 0) throw new FormatException("inflate: repeat with no length");
                    len = lengths[index - 1];
                    repeat = 3 + s.Bits(2);
                }
                else if (sym == 17) repeat = 3 + s.Bits(3);
                else repeat = 11 + s.Bits(7);
                if (index + repeat > nlen + ndist) throw new FormatException("inflate: too many lengths");
                while (repeat-- > 0) lengths[index++] = (byte)len;
            }
            Codes(s, Build(lengths, 0, nlen), Build(lengths, nlen, ndist));
        }

        private static void Codes(State s, Table lit, Table dist)
        {
            byte[] o = s.Out;
            while (true)
            {
                int sym = s.Decode(lit);
                if (sym < 256)
                {
                    if (s.OutPos >= o.Length) return;
                    o[s.OutPos++] = (byte)sym;
                    continue;
                }
                if (sym == 256) return;
                sym -= 257;
                if (sym >= 29) throw new FormatException("inflate: bad length");
                int len = LenBase[sym] + s.Bits(LenExtra[sym]);
                int ds = s.Decode(dist);
                if (ds >= 30) throw new FormatException("inflate: bad distance");
                int d = DistBase[ds] + s.Bits(DistExtra[ds]);
                if (d > s.OutPos) throw new FormatException("inflate: distance too far");
                int end = Math.Min(o.Length, s.OutPos + len);
                for (int from = s.OutPos - d; s.OutPos < end; ) o[s.OutPos++] = o[from++];
                if (s.OutPos >= o.Length) return;
            }
        }
    }
}
