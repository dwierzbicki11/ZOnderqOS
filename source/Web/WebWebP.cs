// ZonderqOS Web - WebP decoding in plain managed code: the RIFF container (simple and
// extended, first frame of an animation), lossy VP8 key frames (RFC 6386) with the
// ALPH alpha plane, and lossless VP8L (RFC 9649). Output: 0xAARRGGBB pixels.
using System;
using T = ZonderqOS.Web.WebVp8Tables;

namespace ZonderqOS.Web
{
    public static class WebWebP
    {
        /// <summary>Canvas size from the container, without decoding.</summary>
        public static bool ReadSize(byte[] d, out int width, out int height)
        {
            width = height = 0;
            if (!FindChunks(d, out Chunks c))
                return false;
            if (c.HasCanvas)
            {
                width = c.CanvasWidth;
                height = c.CanvasHeight;
            }
            else
            {
                return ReadFrameSize(d, c, out width, out height);
            }
            return width > 0 && height > 0;
        }

        private static bool ReadFrameSize(byte[] d, Chunks c, out int width, out int height)
        {
            width = height = 0;
            if (c.Vp8lLength > 0)
            {
                int p = c.Vp8lOffset;
                if (c.Vp8lLength < 5 || d[p] != 0x2f) return false;
                uint bits = (uint)(d[p + 1] | (d[p + 2] << 8) | (d[p + 3] << 16) | (d[p + 4] << 24));
                width = (int)(bits & 0x3fff) + 1;
                height = (int)((bits >> 14) & 0x3fff) + 1;
            }
            else if (c.Vp8Length > 0)
            {
                int p = c.Vp8Offset;
                if (c.Vp8Length < 10 || d[p + 3] != 0x9d || d[p + 4] != 0x01 || d[p + 5] != 0x2a) return false;
                width = (d[p + 6] | (d[p + 7] << 8)) & 0x3fff;
                height = (d[p + 8] | (d[p + 9] << 8)) & 0x3fff;
            }
            return width > 0 && height > 0;
        }

        private const int BoundedHuffmanGroups = 32;
        private const int DesktopHuffmanGroups = 4096;

        internal static bool TryGetDecodeMemory(byte[] d, long maxPixels, out long bytes)
        {
            bytes = 0;
            if (!FindChunks(d, out Chunks c) || !ReadFrameSize(d, c, out int w, out int h)) return false;
            long pixels = (long)w * h;
            if (pixels > maxPixels || pixels > WebImageCodec.MaxDecodePixels) return false;

            bytes = 4 * pixels + 64 * 1024;
            if (c.Vp8Length > 0)
            {
                long mbWidth = (w + 15) / 16;
                bytes += 387 * mbWidth * ((h + 15) / 16) + 6 * mbWidth;
                if (c.AlphLength > 0) bytes += pixels;
            }
            if (c.Vp8lLength > 0 || (c.AlphLength > 0 && (d[c.AlphOffset] & 3) == 1))
            {
                // Two full pixel arrays can coexist with three 4x4-subsampled maps.
                // Count both pixel arrays here even when one becomes the returned bitmap.
                long mapPixels = (long)((w + 3) / 4) * ((h + 3) / 4);
                bytes += 8 * pixels + 12 * mapPixels + (BoundedHuffmanGroups + 4) * 32L * 1024;
            }
            return true;
        }

        public static WebBitmap Decode(byte[] d) => Decode(d, WebImageCodec.MaxDecodePixels);

        public static WebBitmap Decode(byte[] d, long maxPixels) => Decode(d, maxPixels, false);

        internal static WebBitmap Decode(byte[] d, long maxPixels, bool bounded)
        {
            if (!FindChunks(d, out Chunks c))
                return null;
            int maxGroups = bounded ? BoundedHuffmanGroups : DesktopHuffmanGroups;
            WebBitmap image;
            if (c.Vp8lLength > 0)
            {
                image = Vp8lDecoder.DecodeImage(d, c.Vp8lOffset, c.Vp8lLength, maxPixels, maxGroups);
            }
            else if (c.Vp8Length > 0)
            {
                image = Vp8Decoder.Decode(d, c.Vp8Offset, c.Vp8Length, maxPixels);
                if (image != null && c.AlphLength > 0)
                    ApplyAlpha(d, c.AlphOffset, c.AlphLength, image, maxGroups);
            }
            else
            {
                return null;
            }
            return image;
        }

        private struct Chunks
        {
            public bool HasCanvas;
            public int CanvasWidth, CanvasHeight;
            public int Vp8Offset, Vp8Length;
            public int Vp8lOffset, Vp8lLength;
            public int AlphOffset, AlphLength;
        }

        /// <summary>Finds the image chunks; in an animation, those of the first frame.</summary>
        private static bool FindChunks(byte[] d, out Chunks c)
        {
            c = default;
            if (d == null || d.Length < 20 || d[0] != 'R' || d[1] != 'I' || d[2] != 'F' || d[3] != 'F' ||
                d[8] != 'W' || d[9] != 'E' || d[10] != 'B' || d[11] != 'P')
                return false;
            int end = Math.Min(d.Length, 8 + (int)Math.Min(int.MaxValue - 8, (uint)(d[4] | (d[5] << 8) | (d[6] << 16) | (d[7] << 24))));
            return Scan(d, 12, end, ref c, 0);
        }

        private static bool Scan(byte[] d, int p, int end, ref Chunks c, int depth)
        {
            while (p + 8 <= end)
            {
                uint size = (uint)(d[p + 4] | (d[p + 5] << 8) | (d[p + 6] << 16) | (d[p + 7] << 24));
                int body = p + 8;
                if (size > (uint)(end - body)) size = (uint)(end - body);
                int len = (int)size;
                if (Is(d, p, "VP8X") && len >= 10)
                {
                    c.HasCanvas = true;
                    c.CanvasWidth = (d[body + 4] | (d[body + 5] << 8) | (d[body + 6] << 16)) + 1;
                    c.CanvasHeight = (d[body + 7] | (d[body + 8] << 8) | (d[body + 9] << 16)) + 1;
                }
                else if (Is(d, p, "ALPH") && c.AlphLength == 0) { c.AlphOffset = body; c.AlphLength = len; }
                else if (Is(d, p, "VP8 ") && c.Vp8Length == 0 && c.Vp8lLength == 0) { c.Vp8Offset = body; c.Vp8Length = len; return true; }
                else if (Is(d, p, "VP8L") && c.Vp8Length == 0 && c.Vp8lLength == 0) { c.Vp8lOffset = body; c.Vp8lLength = len; return true; }
                else if (Is(d, p, "ANMF") && depth == 0 && len > 16)
                {
                    // First animation frame: 16 bytes of frame header, then its own chunks.
                    Chunks frame = default;
                    if (Scan(d, body + 16, body + len, ref frame, 1))
                    {
                        c.Vp8Offset = frame.Vp8Offset; c.Vp8Length = frame.Vp8Length;
                        c.Vp8lOffset = frame.Vp8lOffset; c.Vp8lLength = frame.Vp8lLength;
                        c.AlphOffset = frame.AlphOffset; c.AlphLength = frame.AlphLength;
                        return true;
                    }
                }
                p = body + len + (len & 1);
            }
            return false;
        }

        private static bool Is(byte[] d, int p, string tag)
        {
            return d[p] == tag[0] && d[p + 1] == tag[1] && d[p + 2] == tag[2] && d[p + 3] == tag[3];
        }

        // ---- ALPH: the alpha plane of a lossy image -------------------------------------

        private static void ApplyAlpha(byte[] d, int offset, int length, WebBitmap image, int maxGroups)
        {
            if (length < 1) return;
            int header = d[offset];
            int compression = header & 3;
            int filter = (header >> 2) & 3;
            int w = image.Width, h = image.Height;
            byte[] alpha = new byte[w * h];
            if (compression == 0)
            {
                if (length - 1 < w * h) return;
                Array.Copy(d, offset + 1, alpha, 0, w * h);
            }
            else if (compression == 1)
            {
                int[] argb = Vp8lDecoder.DecodeAlphaStream(d, offset + 1, length - 1, w, h, maxGroups);
                if (argb == null) return;
                for (int i = 0; i < alpha.Length; i++)
                    alpha[i] = (byte)(argb[i] >> 8);   // the green channel carries alpha
            }
            else
            {
                return;
            }

            // Undo the prediction filter (horizontal, vertical or gradient).
            for (int y = 0; y < h; y++)
            {
                int row = y * w, prev = row - w;
                for (int x = 0; x < w; x++)
                {
                    int pred;
                    if (filter == 0) break;
                    if (y == 0) pred = x == 0 ? 0 : alpha[row + x - 1];
                    else if (filter == 1) pred = x == 0 ? alpha[prev] : alpha[row + x - 1];
                    else if (filter == 2) pred = alpha[prev + x];
                    else
                    {
                        if (x == 0) pred = alpha[prev];
                        else
                        {
                            int g = alpha[row + x - 1] + alpha[prev + x] - alpha[prev + x - 1];
                            pred = g < 0 ? 0 : g > 255 ? 255 : g;
                        }
                    }
                    alpha[row + x] = (byte)(alpha[row + x] + pred);
                }
            }

            int[] px = image.Pixels;
            for (int i = 0; i < px.Length && i < alpha.Length; i++)
                px[i] = (px[i] & 0x00FFFFFF) | (alpha[i] << 24);
        }

        // ==== Lossy: VP8 key frame =====================================================

        private sealed class BoolDecoder
        {
            private readonly byte[] _d;
            private int _p;
            private readonly int _end;
            private uint _value;
            private int _range;
            private int _bitCount;

            public BoolDecoder(byte[] d, int start, int length)
            {
                _d = d;
                _p = start;
                _end = start + length;
                _value = (uint)((NextByte() << 8) | NextByte());
                _range = 255;
                _bitCount = 0;
            }

            private int NextByte() => _p < _end ? _d[_p++] : 0;

            public int Bool(int prob)
            {
                int split = 1 + (((_range - 1) * prob) >> 8);
                uint bigSplit = (uint)split << 8;
                int bit;
                if (_value >= bigSplit)
                {
                    bit = 1;
                    _range -= split;
                    _value -= bigSplit;
                }
                else
                {
                    bit = 0;
                    _range = split;
                }
                while (_range < 128)
                {
                    _value <<= 1;
                    _range <<= 1;
                    if (++_bitCount == 8)
                    {
                        _bitCount = 0;
                        _value |= (uint)NextByte();
                    }
                }
                return bit;
            }

            public int Literal(int bits)
            {
                int v = 0;
                while (bits-- > 0)
                    v = (v << 1) | Bool(128);
                return v;
            }

            public int Signed(int bits)
            {
                int v = Literal(bits);
                return Bool(128) != 0 ? -v : v;
            }

            public int Tree(sbyte[] tree, byte[] probs, int probOffset)
            {
                int i = 0;
                while ((i = tree[i + Bool(probs[probOffset + (i >> 1)])]) > 0) { }
                return -i;
            }
        }

        private static class Vp8Decoder
        {
            private const int DcPred = 0, VPred = 1, HPred = 2, TmPred = 3, BPred = 4;
            private const int BDc = 0, BTm = 1, BVe = 2, BHe = 3, BLd = 4, BRd = 5, BVr = 6, BVl = 7, BHd = 8, BHu = 9;

            private static readonly sbyte[] KfYmodeTree = { -BPred, 2, 4, 6, -DcPred, -VPred, -HPred, -TmPred };
            private static readonly byte[] KfYmodeProb = { 145, 156, 163, 128 };
            private static readonly sbyte[] UvModeTree = { -DcPred, 2, -VPred, 4, -HPred, -TmPred };
            private static readonly byte[] KfUvModeProb = { 142, 114, 183 };
            private static readonly sbyte[] BmodeTree =
            {
                -BDc, 2, -BTm, 4, -BVe, 6, 8, 12, -BHe, 10, -BRd, -BVr, -BLd, 14, -BVl, 16, -BHd, -BHu
            };
            private static readonly sbyte[] SegmentTree = { 2, 4, -0, -1, -2, -3 };
            private static readonly byte[] Cat3 = { 173, 148, 140 };
            private static readonly byte[] Cat4 = { 176, 155, 140, 135 };
            private static readonly byte[] Cat5 = { 180, 157, 141, 134, 130 };
            private static readonly byte[] Cat6 = { 254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129 };

            private sealed class Frame
            {
                public int Width, Height, MbW, MbH;
                public byte[] Y, U, V;
                public int YStride, UvStride;
                // quantizers per segment: y1 dc/ac, y2 dc/ac, uv dc/ac
                public int[] Q = new int[4 * 6];
                public bool Segmentation, UpdateMap, AbsoluteDelta;
                public int[] SegQuant = new int[4], SegFilter = new int[4];
                public byte[] SegProbs = { 255, 255, 255 };
                public bool SimpleFilter;
                public int FilterLevel, Sharpness;
                public bool UseLfDelta;
                public int[] RefLfDelta = new int[4], ModeLfDelta = new int[4];
                public byte[] CoeffProbs = new byte[4 * 8 * 3 * 11];
                public bool UseSkipProb;
                public int SkipProb;
                public byte[] MbSegment, MbFilterInner, MbIsI4;
            }

            public static WebBitmap Decode(byte[] d, int offset, int length, long maxPixels)
            {
                if (length < 10) return null;
                int tag = d[offset] | (d[offset + 1] << 8) | (d[offset + 2] << 16);
                if ((tag & 1) != 0) return null;                 // not a key frame
                int firstPartSize = (tag >> 5) & 0x7FFFF;
                int p = offset + 3;
                if (d[p] != 0x9d || d[p + 1] != 0x01 || d[p + 2] != 0x2a) return null;
                var f = new Frame
                {
                    Width = (d[p + 3] | (d[p + 4] << 8)) & 0x3fff,
                    Height = (d[p + 5] | (d[p + 6] << 8)) & 0x3fff
                };
                if (f.Width == 0 || f.Height == 0 || (long)f.Width * f.Height > maxPixels) return null;
                p += 7;
                int end = offset + length;
                if (p + firstPartSize > end) return null;

                f.MbW = (f.Width + 15) >> 4;
                f.MbH = (f.Height + 15) >> 4;
                f.YStride = f.MbW * 16;
                f.UvStride = f.MbW * 8;
                f.Y = new byte[f.YStride * f.MbH * 16];
                f.U = new byte[f.UvStride * f.MbH * 8];
                f.V = new byte[f.UvStride * f.MbH * 8];
                f.MbSegment = new byte[f.MbW * f.MbH];
                f.MbFilterInner = new byte[f.MbW * f.MbH];
                f.MbIsI4 = new byte[f.MbW * f.MbH];

                var br = new BoolDecoder(d, p, firstPartSize);
                ParseHeader(br, f);

                // Token partitions follow the first partition; their sizes, but the last's, lead.
                int parts = 1 << br.Literal(2);
                int sizesAt = p + firstPartSize;
                int dataAt = sizesAt + 3 * (parts - 1);
                if (dataAt > end) return null;
                var partitions = new BoolDecoder[parts];
                int at = dataAt;
                for (int i = 0; i < parts; i++)
                {
                    int size = i < parts - 1
                        ? d[sizesAt + 3 * i] | (d[sizesAt + 3 * i + 1] << 8) | (d[sizesAt + 3 * i + 2] << 16)
                        : end - at;
                    if (size < 0 || at + size > end) size = Math.Max(0, end - at);
                    partitions[i] = new BoolDecoder(d, at, size);
                    at += size;
                }

                ParseQuant(br, f);
                br.Bool(128);                                  // refresh_entropy_probs (key frame)
                Array.Copy(T.DefaultCoeffProbs, f.CoeffProbs, f.CoeffProbs.Length);
                for (int i = 0; i < f.CoeffProbs.Length; i++)
                    if (br.Bool(T.CoeffUpdateProbs[i]) != 0)
                        f.CoeffProbs[i] = (byte)br.Literal(8);
                f.UseSkipProb = br.Bool(128) != 0;
                if (f.UseSkipProb) f.SkipProb = br.Literal(8);

                DecodeMacroblocks(br, partitions, f);
                LoopFilter(f);
                return ToRgb(f);
            }

            private static void ParseHeader(BoolDecoder br, Frame f)
            {
                br.Bool(128);   // color space
                br.Bool(128);   // clamping type
                f.Segmentation = br.Bool(128) != 0;
                if (f.Segmentation)
                {
                    f.UpdateMap = br.Bool(128) != 0;
                    bool updateData = br.Bool(128) != 0;
                    if (updateData)
                    {
                        f.AbsoluteDelta = br.Bool(128) != 0;
                        for (int s = 0; s < 4; s++) f.SegQuant[s] = br.Bool(128) != 0 ? br.Signed(7) : 0;
                        for (int s = 0; s < 4; s++) f.SegFilter[s] = br.Bool(128) != 0 ? br.Signed(6) : 0;
                    }
                    if (f.UpdateMap)
                        for (int i = 0; i < 3; i++) f.SegProbs[i] = br.Bool(128) != 0 ? (byte)br.Literal(8) : (byte)255;
                }
                f.SimpleFilter = br.Bool(128) != 0;
                f.FilterLevel = br.Literal(6);
                f.Sharpness = br.Literal(3);
                f.UseLfDelta = br.Bool(128) != 0;
                if (f.UseLfDelta && br.Bool(128) != 0)
                {
                    for (int i = 0; i < 4; i++) if (br.Bool(128) != 0) f.RefLfDelta[i] = br.Signed(6);
                    for (int i = 0; i < 4; i++) if (br.Bool(128) != 0) f.ModeLfDelta[i] = br.Signed(6);
                }
            }

            private static void ParseQuant(BoolDecoder br, Frame f)
            {
                int baseQ = br.Literal(7);
                int y1dc = br.Bool(128) != 0 ? br.Signed(4) : 0;
                int y2dc = br.Bool(128) != 0 ? br.Signed(4) : 0;
                int y2ac = br.Bool(128) != 0 ? br.Signed(4) : 0;
                int uvdc = br.Bool(128) != 0 ? br.Signed(4) : 0;
                int uvac = br.Bool(128) != 0 ? br.Signed(4) : 0;
                for (int s = 0; s < 4; s++)
                {
                    int q = baseQ;
                    if (f.Segmentation)
                        q = f.AbsoluteDelta ? f.SegQuant[s] : baseQ + f.SegQuant[s];
                    int o = s * 6;
                    f.Q[o + 0] = T.DcQLookup[Clip(q + y1dc, 127)];
                    f.Q[o + 1] = T.AcQLookup[Clip(q, 127)];
                    f.Q[o + 2] = T.DcQLookup[Clip(q + y2dc, 127)] * 2;
                    int y2a = T.AcQLookup[Clip(q + y2ac, 127)] * 155 / 100;
                    f.Q[o + 3] = y2a < 8 ? 8 : y2a;
                    int uvd = T.DcQLookup[Clip(q + uvdc, 127)];
                    f.Q[o + 4] = uvd > 132 ? 132 : uvd;
                    f.Q[o + 5] = T.AcQLookup[Clip(q + uvac, 127)];
                }
            }

            private static int Clip(int v, int max) => v < 0 ? 0 : v > max ? max : v;

            private static void DecodeMacroblocks(BoolDecoder br, BoolDecoder[] partitions, Frame f)
            {
                // Non-zero context: per MB column (top) and for the current row (left).
                // bits 0-3: Y columns/rows, 4-5: U, 6-7: V; separate Y2 flag.
                var topNz = new byte[f.MbW];
                var topNzDc = new byte[f.MbW];
                // Sub-block modes of the row above (4 per MB) for B_PRED contexts.
                var topModes = new byte[f.MbW * 4];
                var coeffs = new short[25 * 16];
                var bmodes = new byte[16];
                var leftModes = new byte[4];

                for (int mby = 0; mby < f.MbH; mby++)
                {
                    BoolDecoder tokens = partitions[mby & (partitions.Length - 1)];
                    byte leftNz = 0, leftNzDc = 0;
                    for (int i = 0; i < 4; i++) leftModes[i] = BDc;
                    for (int mbx = 0; mbx < f.MbW; mbx++)
                    {
                        int mb = mby * f.MbW + mbx;
                        int segment = 0;
                        if (f.UpdateMap)
                            segment = br.Tree(SegmentTree, f.SegProbs, 0);
                        f.MbSegment[mb] = (byte)segment;
                        bool skip = f.UseSkipProb && br.Bool(f.SkipProb) != 0;

                        int ymode = br.Tree(KfYmodeTree, KfYmodeProb, 0);
                        bool isI4 = ymode == BPred;
                        if (isI4)
                        {
                            for (int b = 0; b < 16; b++)
                            {
                                int above = b < 4 ? topModes[mbx * 4 + b] : bmodes[b - 4];
                                int left = (b & 3) == 0 ? leftModes[b >> 2] : bmodes[b - 1];
                                bmodes[b] = (byte)br.Tree(BmodeTree, T.KfBmodeProbs, (above * 10 + left) * 9);
                            }
                        }
                        else
                        {
                            int implied = ymode == DcPred ? BDc : ymode == VPred ? BVe : ymode == HPred ? BHe : BTm;
                            for (int b = 0; b < 16; b++) bmodes[b] = (byte)implied;
                        }
                        for (int i = 0; i < 4; i++)
                        {
                            topModes[mbx * 4 + i] = bmodes[12 + i];
                            leftModes[i] = bmodes[i * 4 + 3];
                        }
                        int uvmode = br.Tree(UvModeTree, KfUvModeProb, 0);

                        // Residuals.
                        Array.Clear(coeffs, 0, coeffs.Length);
                        bool anyNonZero = false;
                        if (!skip)
                        {
                            anyNonZero = ParseResiduals(tokens, f, segment, isI4, coeffs,
                                ref topNz[mbx], ref leftNz, ref topNzDc[mbx], ref leftNzDc);
                        }
                        else
                        {
                            topNz[mbx] = 0;
                            leftNz = 0;
                            if (!isI4)
                            {
                                topNzDc[mbx] = 0;
                                leftNzDc = 0;
                            }
                        }
                        f.MbIsI4[mb] = (byte)(isI4 ? 1 : 0);
                        f.MbFilterInner[mb] = (byte)(isI4 || anyNonZero ? 1 : 0);

                        Reconstruct(f, mbx, mby, isI4, ymode, bmodes, uvmode, coeffs);
                    }
                }
            }

            /// <summary>Reads the MB's coefficients (dequantized; Y2 already inverse-WHT'd into the Y DCs).</summary>
            private static bool ParseResiduals(BoolDecoder br, Frame f, int segment, bool isI4, short[] coeffs,
                ref byte topNz, ref byte leftNz, ref byte topNzDc, ref byte leftNzDc)
            {
                int q = segment * 6;
                bool any = false;
                int first;
                int yType;
                if (!isI4)
                {
                    var dc = new short[16];
                    int ctx = topNzDc + leftNzDc;
                    int nz = GetCoeffs(br, f.CoeffProbs, 1, ctx, f.Q[q + 2], f.Q[q + 3], 0, dc, 0);
                    topNzDc = leftNzDc = (byte)(nz > 0 ? 1 : 0);
                    var dcOut = new int[16];
                    InverseWht(dc, dcOut);
                    for (int b = 0; b < 16; b++)
                    {
                        coeffs[b * 16] = (short)dcOut[b];
                        if (dcOut[b] != 0) any = true;
                    }
                    first = 1;
                    yType = 0;
                }
                else
                {
                    first = 0;
                    yType = 3;
                }

                int tnz = topNz & 0x0f, lnz = leftNz & 0x0f;
                int newTop = 0, newLeft = 0;
                for (int y = 0; y < 4; y++)
                {
                    int l = (lnz >> y) & 1;
                    for (int x = 0; x < 4; x++)
                    {
                        int t = (tnz >> x) & 1;
                        int nz = GetCoeffs(br, f.CoeffProbs, yType, t + l, f.Q[q + 0], f.Q[q + 1], first, coeffs, (y * 4 + x) * 16);
                        int flag = nz > first ? 1 : 0;
                        if (nz > first) any = true;
                        l = flag;
                        tnz = (tnz & ~(1 << x)) | (flag << x);
                    }
                    newLeft |= l << y;
                }
                newTop = tnz;

                int tnzUv = topNz >> 4, lnzUv = leftNz >> 4;
                int newTopUv = 0, newLeftUv = 0;
                for (int ch = 0; ch < 2; ch++)
                {
                    int tb = (tnzUv >> (ch * 2)) & 3, lb = (lnzUv >> (ch * 2)) & 3;
                    for (int y = 0; y < 2; y++)
                    {
                        int l = (lb >> y) & 1;
                        for (int x = 0; x < 2; x++)
                        {
                            int t = (tb >> x) & 1;
                            int block = 16 + ch * 4 + y * 2 + x;
                            int nz = GetCoeffs(br, f.CoeffProbs, 2, t + l, f.Q[q + 4], f.Q[q + 5], 0, coeffs, block * 16);
                            int flag = nz > 0 ? 1 : 0;
                            if (nz > 0) any = true;
                            l = flag;
                            tb = (tb & ~(1 << x)) | (flag << x);
                        }
                        lb = (lb & ~(1 << y)) | (l << y);
                    }
                    newTopUv |= tb << (ch * 2);
                    newLeftUv |= lb << (ch * 2);
                }
                topNz = (byte)(newTop | (newTopUv << 4));
                leftNz = (byte)(newLeft | (newLeftUv << 4));
                return any;
            }

            /// <summary>One block's tokens; returns the index after the last decoded coefficient (as libwebp).</summary>
            private static int GetCoeffs(BoolDecoder br, byte[] probs, int type, int ctx, int dcQ, int acQ, int n,
                short[] outArr, int outAt)
            {
                int p = Prob(type, n, ctx);
                for (; n < 16; n++)
                {
                    if (br.Bool(probs[p + 0]) == 0)
                        return n;                                   // end of block
                    while (br.Bool(probs[p + 1]) == 0)              // zero coefficient
                    {
                        if (++n == 16) return 16;
                        p = Prob(type, n, 0);
                    }
                    int v;
                    int next;
                    if (br.Bool(probs[p + 2]) == 0)
                    {
                        v = 1;
                        next = 1;
                    }
                    else
                    {
                        v = LargeValue(br, probs, p);
                        next = 2;
                    }
                    int coef = br.Bool(128) != 0 ? -v : v;
                    outArr[outAt + T.Zigzag[n]] = (short)(coef * (n > 0 ? acQ : dcQ));
                    if (n + 1 < 16) p = Prob(type, n + 1, next);
                }
                return 16;
            }

            private static int Prob(int type, int n, int ctx) => ((type * 8 + T.CoeffBands[n]) * 3 + ctx) * 11;

            private static int LargeValue(BoolDecoder br, byte[] probs, int p)
            {
                int v;
                if (br.Bool(probs[p + 3]) == 0)
                {
                    v = br.Bool(probs[p + 4]) == 0 ? 2 : 3 + br.Bool(probs[p + 5]);
                }
                else if (br.Bool(probs[p + 6]) == 0)
                {
                    if (br.Bool(probs[p + 7]) == 0)
                        v = 5 + br.Bool(159);
                    else
                    {
                        v = 7 + 2 * br.Bool(165);
                        v += br.Bool(145);
                    }
                }
                else
                {
                    int bit1 = br.Bool(probs[p + 8]);
                    int bit0 = br.Bool(probs[p + 9 + bit1]);
                    int cat = 2 * bit1 + bit0;
                    byte[] tab = cat == 0 ? Cat3 : cat == 1 ? Cat4 : cat == 2 ? Cat5 : Cat6;
                    v = 0;
                    for (int i = 0; i < tab.Length; i++) v += v + br.Bool(tab[i]);
                    v += 3 + (8 << cat);
                }
                return v;
            }

            private static void InverseWht(short[] input, int[] output)
            {
                var tmp = new int[16];
                for (int i = 0; i < 4; i++)
                {
                    int a0 = input[0 + i] + input[12 + i];
                    int a1 = input[4 + i] + input[8 + i];
                    int a2 = input[4 + i] - input[8 + i];
                    int a3 = input[0 + i] - input[12 + i];
                    tmp[0 + i] = a0 + a1;
                    tmp[8 + i] = a0 - a1;
                    tmp[4 + i] = a3 + a2;
                    tmp[12 + i] = a3 - a2;
                }
                for (int i = 0; i < 4; i++)
                {
                    int dc = tmp[0 + i * 4] + 3;
                    int a0 = dc + tmp[3 + i * 4];
                    int a1 = tmp[1 + i * 4] + tmp[2 + i * 4];
                    int a2 = tmp[1 + i * 4] - tmp[2 + i * 4];
                    int a3 = dc - tmp[3 + i * 4];
                    output[i * 4 + 0] = (a0 + a1) >> 3;
                    output[i * 4 + 1] = (a3 + a2) >> 3;
                    output[i * 4 + 2] = (a0 - a1) >> 3;
                    output[i * 4 + 3] = (a3 - a2) >> 3;
                }
            }

            /// <summary>Inverse DCT of one 4x4 block, added to the prediction in place.</summary>
            private static void InverseDct(short[] c, int at, byte[] dst, int pos, int stride)
            {
                bool zero = true;
                for (int i = 0; i < 16; i++) if (c[at + i] != 0) { zero = false; break; }
                if (zero) return;
                Span<int> tmp = stackalloc int[16];
                for (int i = 0; i < 4; i++)
                {
                    int i0 = c[at + i], i4 = c[at + 4 + i], i8 = c[at + 8 + i], i12 = c[at + 12 + i];
                    int a = i0 + i8;
                    int b = i0 - i8;
                    int cc = Mul2(i4) - Mul1(i12);
                    int dd = Mul1(i4) + Mul2(i12);
                    tmp[i * 4 + 0] = a + dd;
                    tmp[i * 4 + 1] = b + cc;
                    tmp[i * 4 + 2] = b - cc;
                    tmp[i * 4 + 3] = a - dd;
                }
                for (int i = 0; i < 4; i++)
                {
                    int dc = tmp[i] + 4;
                    int a = dc + tmp[8 + i];
                    int b = dc - tmp[8 + i];
                    int cc = Mul2(tmp[4 + i]) - Mul1(tmp[12 + i]);
                    int dd = Mul1(tmp[4 + i]) + Mul2(tmp[12 + i]);
                    int row = pos + i * stride;
                    dst[row + 0] = Clip255(dst[row + 0] + ((a + dd) >> 3));
                    dst[row + 1] = Clip255(dst[row + 1] + ((b + cc) >> 3));
                    dst[row + 2] = Clip255(dst[row + 2] + ((b - cc) >> 3));
                    dst[row + 3] = Clip255(dst[row + 3] + ((a - dd) >> 3));
                }
            }

            private static int Mul1(int a) => ((a * 20091) >> 16) + a;
            private static int Mul2(int a) => (a * 35468) >> 16;
            private static byte Clip255(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);

            // ---- prediction ----------------------------------------------------------------

            private static void Reconstruct(Frame f, int mbx, int mby, bool isI4, int ymode, byte[] bmodes, int uvmode, short[] coeffs)
            {
                int ys = f.YStride;
                int yBase = mby * 16 * ys + mbx * 16;
                if (!isI4)
                {
                    Predict(f.Y, yBase, ys, 16, ymode, mbx, mby, 127, 129);
                    for (int b = 0; b < 16; b++)
                        InverseDct(coeffs, b * 16, f.Y, yBase + (b >> 2) * 4 * ys + (b & 3) * 4, ys);
                }
                else
                {
                    // Above-right of the MB: next MB's bottom row above, else its last pixel; 127 on the top row.
                    Span<byte> aboveRight = stackalloc byte[4];
                    for (int i = 0; i < 4; i++)
                    {
                        if (mby == 0) aboveRight[i] = 127;
                        else if (mbx < f.MbW - 1) aboveRight[i] = f.Y[yBase - ys + 16 + i];
                        else aboveRight[i] = f.Y[yBase - ys + 15];
                    }
                    Span<byte> top = stackalloc byte[8];
                    Span<byte> left = stackalloc byte[4];
                    for (int b = 0; b < 16; b++)
                    {
                        int bx = b & 3, by = b >> 2;
                        int pos = yBase + by * 4 * ys + bx * 4;
                        byte topLeft;
                        for (int i = 0; i < 4; i++)
                            left[i] = (mbx == 0 && bx == 0) ? (byte)129 : f.Y[pos + i * ys - 1];
                        if (by == 0 && mby == 0)
                        {
                            for (int i = 0; i < 4; i++) top[i] = 127;
                        }
                        else
                        {
                            for (int i = 0; i < 4; i++) top[i] = f.Y[pos - ys + i];
                        }
                        if (bx == 3)
                        {
                            for (int i = 0; i < 4; i++) top[4 + i] = aboveRight[i];
                        }
                        else if (by == 0 && mby == 0)
                        {
                            for (int i = 0; i < 4; i++) top[4 + i] = 127;
                        }
                        else
                        {
                            for (int i = 0; i < 4; i++) top[4 + i] = f.Y[pos - ys + 4 + i];
                        }
                        if (by == 0 && mby == 0) topLeft = 127;
                        else if (bx == 0 && mbx == 0) topLeft = 129;
                        else topLeft = f.Y[pos - ys - 1];

                        PredictSub(f.Y, pos, ys, bmodes[b], top, left, topLeft);
                        InverseDct(coeffs, b * 16, f.Y, pos, ys);
                    }
                }

                int uvs = f.UvStride;
                int uvBase = mby * 8 * uvs + mbx * 8;
                Predict(f.U, uvBase, uvs, 8, uvmode, mbx, mby, 127, 129);
                Predict(f.V, uvBase, uvs, 8, uvmode, mbx, mby, 127, 129);
                for (int b = 0; b < 4; b++)
                {
                    int pos = uvBase + (b >> 1) * 4 * uvs + (b & 1) * 4;
                    InverseDct(coeffs, (16 + b) * 16, f.U, pos, uvs);
                    InverseDct(coeffs, (20 + b) * 16, f.V, pos, uvs);
                }
            }

            /// <summary>16x16 luma or 8x8 chroma prediction (DC, V, H, TM) with the VP8 frame borders.</summary>
            private static void Predict(byte[] plane, int pos, int stride, int size, int mode, int mbx, int mby, int topBorder, int leftBorder)
            {
                int shift = size == 16 ? 4 : 3;
                switch (mode)
                {
                    case DcPred:
                    {
                        int sum = 0, count = 0;
                        if (mby > 0) { for (int i = 0; i < size; i++) sum += plane[pos - stride + i]; count += size; }
                        if (mbx > 0) { for (int i = 0; i < size; i++) sum += plane[pos + i * stride - 1]; count += size; }
                        int dc;
                        if (count == 0) dc = 128;
                        else if (count == 2 * size) dc = (sum + size) >> (shift + 1);
                        else dc = (sum + (size >> 1)) >> shift;
                        for (int y = 0; y < size; y++)
                            for (int x = 0; x < size; x++) plane[pos + y * stride + x] = (byte)dc;
                        break;
                    }
                    case VPred:
                        for (int y = 0; y < size; y++)
                            for (int x = 0; x < size; x++)
                                plane[pos + y * stride + x] = mby > 0 ? plane[pos - stride + x] : (byte)topBorder;
                        break;
                    case HPred:
                        for (int y = 0; y < size; y++)
                        {
                            byte l = mbx > 0 ? plane[pos + y * stride - 1] : (byte)leftBorder;
                            for (int x = 0; x < size; x++) plane[pos + y * stride + x] = l;
                        }
                        break;
                    default: // TM
                    {
                        int topLeft = mby == 0 ? topBorder : mbx == 0 ? leftBorder : plane[pos - stride - 1];
                        for (int y = 0; y < size; y++)
                        {
                            int l = mbx > 0 ? plane[pos + y * stride - 1] : leftBorder;
                            for (int x = 0; x < size; x++)
                            {
                                int t = mby > 0 ? plane[pos - stride + x] : topBorder;
                                plane[pos + y * stride + x] = Clip255(l + t - topLeft);
                            }
                        }
                        break;
                    }
                }
            }

            private static byte Avg3(int a, int b, int c) => (byte)((a + 2 * b + c + 2) >> 2);
            private static byte Avg2(int a, int b) => (byte)((a + b + 1) >> 1);

            private static void PredictSub(byte[] p, int pos, int s, int mode, Span<byte> top, Span<byte> left, byte topLeft)
            {
                int A = top[0], B = top[1], C = top[2], D = top[3], E = top[4], F = top[5], G = top[6], H = top[7];
                int I = left[0], J = left[1], K = left[2], L = left[3], X = topLeft;
                switch (mode)
                {
                    case BDc:
                    {
                        int dc = 4;
                        for (int i = 0; i < 4; i++) dc += top[i] + left[i];
                        dc >>= 3;
                        for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) p[pos + y * s + x] = (byte)dc;
                        break;
                    }
                    case BTm:
                        for (int y = 0; y < 4; y++)
                            for (int x = 0; x < 4; x++) p[pos + y * s + x] = Clip255(left[y] + top[x] - X);
                        break;
                    case BVe:
                    {
                        byte v0 = Avg3(X, A, B), v1 = Avg3(A, B, C), v2 = Avg3(B, C, D), v3 = Avg3(C, D, E);
                        for (int y = 0; y < 4; y++)
                        {
                            p[pos + y * s] = v0; p[pos + y * s + 1] = v1; p[pos + y * s + 2] = v2; p[pos + y * s + 3] = v3;
                        }
                        break;
                    }
                    case BHe:
                    {
                        byte r0 = Avg3(X, I, J), r1 = Avg3(I, J, K), r2 = Avg3(J, K, L), r3 = Avg3(K, L, L);
                        for (int x = 0; x < 4; x++)
                        {
                            p[pos + x] = r0; p[pos + s + x] = r1; p[pos + 2 * s + x] = r2; p[pos + 3 * s + x] = r3;
                        }
                        break;
                    }
                    case BLd:
                        Set(p, pos, s, 0, 0, Avg3(A, B, C));
                        { byte v = Avg3(B, C, D); Set(p, pos, s, 1, 0, v); Set(p, pos, s, 0, 1, v); }
                        { byte v = Avg3(C, D, E); Set(p, pos, s, 2, 0, v); Set(p, pos, s, 1, 1, v); Set(p, pos, s, 0, 2, v); }
                        { byte v = Avg3(D, E, F); Set(p, pos, s, 3, 0, v); Set(p, pos, s, 2, 1, v); Set(p, pos, s, 1, 2, v); Set(p, pos, s, 0, 3, v); }
                        { byte v = Avg3(E, F, G); Set(p, pos, s, 3, 1, v); Set(p, pos, s, 2, 2, v); Set(p, pos, s, 1, 3, v); }
                        { byte v = Avg3(F, G, H); Set(p, pos, s, 3, 2, v); Set(p, pos, s, 2, 3, v); }
                        Set(p, pos, s, 3, 3, Avg3(G, H, H));
                        break;
                    case BRd:
                        Set(p, pos, s, 0, 3, Avg3(J, K, L));
                        { byte v = Avg3(I, J, K); Set(p, pos, s, 1, 3, v); Set(p, pos, s, 0, 2, v); }
                        { byte v = Avg3(X, I, J); Set(p, pos, s, 2, 3, v); Set(p, pos, s, 1, 2, v); Set(p, pos, s, 0, 1, v); }
                        { byte v = Avg3(A, X, I); Set(p, pos, s, 3, 3, v); Set(p, pos, s, 2, 2, v); Set(p, pos, s, 1, 1, v); Set(p, pos, s, 0, 0, v); }
                        { byte v = Avg3(B, A, X); Set(p, pos, s, 3, 2, v); Set(p, pos, s, 2, 1, v); Set(p, pos, s, 1, 0, v); }
                        { byte v = Avg3(C, B, A); Set(p, pos, s, 3, 1, v); Set(p, pos, s, 2, 0, v); }
                        Set(p, pos, s, 3, 0, Avg3(D, C, B));
                        break;
                    case BVr:
                        { byte v = Avg2(X, A); Set(p, pos, s, 0, 0, v); Set(p, pos, s, 1, 2, v); }
                        { byte v = Avg2(A, B); Set(p, pos, s, 1, 0, v); Set(p, pos, s, 2, 2, v); }
                        { byte v = Avg2(B, C); Set(p, pos, s, 2, 0, v); Set(p, pos, s, 3, 2, v); }
                        Set(p, pos, s, 3, 0, Avg2(C, D));
                        Set(p, pos, s, 0, 3, Avg3(K, J, I));
                        Set(p, pos, s, 0, 2, Avg3(J, I, X));
                        { byte v = Avg3(I, X, A); Set(p, pos, s, 0, 1, v); Set(p, pos, s, 1, 3, v); }
                        { byte v = Avg3(X, A, B); Set(p, pos, s, 1, 1, v); Set(p, pos, s, 2, 3, v); }
                        { byte v = Avg3(A, B, C); Set(p, pos, s, 2, 1, v); Set(p, pos, s, 3, 3, v); }
                        Set(p, pos, s, 3, 1, Avg3(B, C, D));
                        break;
                    case BVl:
                        Set(p, pos, s, 0, 0, Avg2(A, B));
                        { byte v = Avg2(B, C); Set(p, pos, s, 1, 0, v); Set(p, pos, s, 0, 2, v); }
                        { byte v = Avg2(C, D); Set(p, pos, s, 2, 0, v); Set(p, pos, s, 1, 2, v); }
                        { byte v = Avg2(D, E); Set(p, pos, s, 3, 0, v); Set(p, pos, s, 2, 2, v); }
                        Set(p, pos, s, 0, 1, Avg3(A, B, C));
                        { byte v = Avg3(B, C, D); Set(p, pos, s, 1, 1, v); Set(p, pos, s, 0, 3, v); }
                        { byte v = Avg3(C, D, E); Set(p, pos, s, 2, 1, v); Set(p, pos, s, 1, 3, v); }
                        { byte v = Avg3(D, E, F); Set(p, pos, s, 3, 1, v); Set(p, pos, s, 2, 3, v); }
                        Set(p, pos, s, 3, 2, Avg3(E, F, G));
                        Set(p, pos, s, 3, 3, Avg3(F, G, H));
                        break;
                    case BHd:
                        { byte v = Avg2(I, X); Set(p, pos, s, 0, 0, v); Set(p, pos, s, 2, 1, v); }
                        { byte v = Avg2(J, I); Set(p, pos, s, 0, 1, v); Set(p, pos, s, 2, 2, v); }
                        { byte v = Avg2(K, J); Set(p, pos, s, 0, 2, v); Set(p, pos, s, 2, 3, v); }
                        Set(p, pos, s, 0, 3, Avg2(L, K));
                        Set(p, pos, s, 3, 0, Avg3(A, B, C));
                        Set(p, pos, s, 2, 0, Avg3(X, A, B));
                        { byte v = Avg3(I, X, A); Set(p, pos, s, 1, 0, v); Set(p, pos, s, 3, 1, v); }
                        { byte v = Avg3(J, I, X); Set(p, pos, s, 1, 1, v); Set(p, pos, s, 3, 2, v); }
                        { byte v = Avg3(K, J, I); Set(p, pos, s, 1, 2, v); Set(p, pos, s, 3, 3, v); }
                        Set(p, pos, s, 1, 3, Avg3(L, K, J));
                        break;
                    default: // BHu
                        Set(p, pos, s, 0, 0, Avg2(I, J));
                        { byte v = Avg2(J, K); Set(p, pos, s, 2, 0, v); Set(p, pos, s, 0, 1, v); }
                        { byte v = Avg2(K, L); Set(p, pos, s, 2, 1, v); Set(p, pos, s, 0, 2, v); }
                        Set(p, pos, s, 1, 0, Avg3(I, J, K));
                        { byte v = Avg3(J, K, L); Set(p, pos, s, 3, 0, v); Set(p, pos, s, 1, 1, v); }
                        { byte v = Avg3(K, L, L); Set(p, pos, s, 3, 1, v); Set(p, pos, s, 1, 2, v); }
                        Set(p, pos, s, 3, 2, (byte)L); Set(p, pos, s, 2, 2, (byte)L); Set(p, pos, s, 0, 3, (byte)L);
                        Set(p, pos, s, 1, 3, (byte)L); Set(p, pos, s, 2, 3, (byte)L); Set(p, pos, s, 3, 3, (byte)L);
                        break;
                }
            }

            private static void Set(byte[] p, int pos, int s, int x, int y, byte v) => p[pos + y * s + x] = v;

            // ---- loop filter ---------------------------------------------------------------

            private static void LoopFilter(Frame f)
            {
                if (f.FilterLevel == 0) return;
                for (int mby = 0; mby < f.MbH; mby++)
                {
                    for (int mbx = 0; mbx < f.MbW; mbx++)
                    {
                        int mb = mby * f.MbW + mbx;
                        int s = f.MbSegment[mb];
                        int level = f.FilterLevel;
                        if (f.Segmentation)
                            level = f.AbsoluteDelta ? f.SegFilter[s] : level + f.SegFilter[s];
                        if (f.UseLfDelta)
                        {
                            level += f.RefLfDelta[0];
                            if (f.MbIsI4[mb] != 0) level += f.ModeLfDelta[0];
                        }
                        level = Clip(level, 63);
                        if (level == 0) continue;
                        int ilevel = level;
                        if (f.Sharpness > 0)
                        {
                            ilevel >>= f.Sharpness > 4 ? 2 : 1;
                            if (ilevel > 9 - f.Sharpness) ilevel = 9 - f.Sharpness;
                        }
                        if (ilevel < 1) ilevel = 1;
                        int limit = 2 * level + ilevel;
                        int hev = level >= 40 ? 2 : level >= 15 ? 1 : 0;
                        bool inner = f.MbFilterInner[mb] != 0;
                        int ys = f.YStride, uvs = f.UvStride;
                        int y0 = mby * 16 * ys + mbx * 16;
                        int uv0 = mby * 8 * uvs + mbx * 8;

                        if (f.SimpleFilter)
                        {
                            if (mbx > 0) SimpleFilter(f.Y, y0, 1, ys, limit + 4);
                            if (inner) for (int i = 4; i < 16; i += 4) SimpleFilter(f.Y, y0 + i, 1, ys, limit);
                            if (mby > 0) SimpleFilter(f.Y, y0, ys, 1, limit + 4);
                            if (inner) for (int i = 4; i < 16; i += 4) SimpleFilter(f.Y, y0 + i * ys, ys, 1, limit);
                        }
                        else
                        {
                            if (mbx > 0)
                            {
                                FilterLoop(f.Y, y0, 1, ys, 16, limit + 4, ilevel, hev, true);
                                FilterLoop(f.U, uv0, 1, uvs, 8, limit + 4, ilevel, hev, true);
                                FilterLoop(f.V, uv0, 1, uvs, 8, limit + 4, ilevel, hev, true);
                            }
                            if (inner)
                            {
                                for (int i = 4; i < 16; i += 4) FilterLoop(f.Y, y0 + i, 1, ys, 16, limit, ilevel, hev, false);
                                FilterLoop(f.U, uv0 + 4, 1, uvs, 8, limit, ilevel, hev, false);
                                FilterLoop(f.V, uv0 + 4, 1, uvs, 8, limit, ilevel, hev, false);
                            }
                            if (mby > 0)
                            {
                                FilterLoop(f.Y, y0, ys, 1, 16, limit + 4, ilevel, hev, true);
                                FilterLoop(f.U, uv0, uvs, 1, 8, limit + 4, ilevel, hev, true);
                                FilterLoop(f.V, uv0, uvs, 1, 8, limit + 4, ilevel, hev, true);
                            }
                            if (inner)
                            {
                                for (int i = 4; i < 16; i += 4) FilterLoop(f.Y, y0 + i * ys, ys, 1, 16, limit, ilevel, hev, false);
                                FilterLoop(f.U, uv0 + 4 * uvs, uvs, 1, 8, limit, ilevel, hev, false);
                                FilterLoop(f.V, uv0 + 4 * uvs, uvs, 1, 8, limit, ilevel, hev, false);
                            }
                        }
                    }
                }
            }

            private static int SClip1(int v) => v < -128 ? -128 : v > 127 ? 127 : v;   // [-1020,1020] -> [-128,127]
            private static int SClip2(int v) => v < -16 ? -16 : v > 15 ? 15 : v;       // [-112,112] -> [-16,15]

            /// <summary>Filters 16 pixels across an edge: hstep crosses the edge, vstep walks along it.</summary>
            private static void SimpleFilter(byte[] p, int pos, int hstep, int vstep, int thresh)
            {
                int thresh2 = 2 * thresh + 1;
                for (int i = 0; i < 16; i++)
                {
                    int at = pos + i * vstep;
                    if (NeedsFilter(p, at, hstep, thresh2)) DoFilter2(p, at, hstep);
                }
            }

            private static void FilterLoop(byte[] p, int pos, int hstep, int vstep, int size, int thresh, int ithresh, int hevThresh, bool mbEdge)
            {
                int thresh2 = 2 * thresh + 1;
                for (int i = 0; i < size; i++)
                {
                    int at = pos + i * vstep;
                    if (!NeedsFilter2(p, at, hstep, thresh2, ithresh)) continue;
                    if (Hev(p, at, hstep, hevThresh)) DoFilter2(p, at, hstep);
                    else if (mbEdge) DoFilter6(p, at, hstep);
                    else DoFilter4(p, at, hstep);
                }
            }

            private static bool NeedsFilter(byte[] p, int at, int step, int t)
            {
                int p1 = p[at - 2 * step], p0 = p[at - step], q0 = p[at], q1 = p[at + step];
                return 4 * Math.Abs(p0 - q0) + Math.Abs(p1 - q1) <= t;
            }

            private static bool NeedsFilter2(byte[] p, int at, int step, int t, int it)
            {
                int p3 = p[at - 4 * step], p2 = p[at - 3 * step], p1 = p[at - 2 * step], p0 = p[at - step];
                int q0 = p[at], q1 = p[at + step], q2 = p[at + 2 * step], q3 = p[at + 3 * step];
                if (4 * Math.Abs(p0 - q0) + Math.Abs(p1 - q1) > t) return false;
                return Math.Abs(p3 - p2) <= it && Math.Abs(p2 - p1) <= it && Math.Abs(p1 - p0) <= it &&
                       Math.Abs(q3 - q2) <= it && Math.Abs(q2 - q1) <= it && Math.Abs(q1 - q0) <= it;
            }

            private static bool Hev(byte[] p, int at, int step, int thresh)
            {
                int p1 = p[at - 2 * step], p0 = p[at - step], q0 = p[at], q1 = p[at + step];
                return Math.Abs(p1 - p0) > thresh || Math.Abs(q1 - q0) > thresh;
            }

            private static void DoFilter2(byte[] p, int at, int step)
            {
                int p1 = p[at - 2 * step], p0 = p[at - step], q0 = p[at], q1 = p[at + step];
                int a = 3 * (q0 - p0) + SClip1(p1 - q1);
                int a1 = SClip2((a + 4) >> 3);
                int a2 = SClip2((a + 3) >> 3);
                p[at - step] = Clip255(p0 + a2);
                p[at] = Clip255(q0 - a1);
            }

            private static void DoFilter4(byte[] p, int at, int step)
            {
                int p1 = p[at - 2 * step], p0 = p[at - step], q0 = p[at], q1 = p[at + step];
                int a = 3 * (q0 - p0);
                int a1 = SClip2((a + 4) >> 3);
                int a2 = SClip2((a + 3) >> 3);
                int a3 = (a1 + 1) >> 1;
                p[at - 2 * step] = Clip255(p1 + a3);
                p[at - step] = Clip255(p0 + a2);
                p[at] = Clip255(q0 - a1);
                p[at + step] = Clip255(q1 - a3);
            }

            private static void DoFilter6(byte[] p, int at, int step)
            {
                int p2 = p[at - 3 * step], p1 = p[at - 2 * step], p0 = p[at - step];
                int q0 = p[at], q1 = p[at + step], q2 = p[at + 2 * step];
                int a = SClip1(3 * (q0 - p0) + SClip1(p1 - q1));
                int a1 = (27 * a + 63) >> 7;
                int a2 = (18 * a + 63) >> 7;
                int a3 = (9 * a + 63) >> 7;
                p[at - 3 * step] = Clip255(p2 + a3);
                p[at - 2 * step] = Clip255(p1 + a2);
                p[at - step] = Clip255(p0 + a1);
                p[at] = Clip255(q0 - a1);
                p[at + step] = Clip255(q1 - a2);
                p[at + 2 * step] = Clip255(q2 - a3);
            }

            // ---- colour conversion: libwebp's "fancy" chroma upsampling and YUV->RGB ----

            private static WebBitmap ToRgb(Frame f)
            {
                int w = f.Width, h = f.Height;
                var px = new int[w * h];
                int ys = f.YStride, uvs = f.UvStride;
                // Row 0 pairs chroma row 0 with itself, then rows (2k-1, 2k) use chroma rows k-1 and k.
                UpsampleRows(f, 0, -1, 0, 0, w, px);
                for (int y = 1; y < h; y += 2)
                {
                    int k = (y + 1) >> 1;
                    int bottom = y + 1 < h ? y + 1 : -1;
                    int curRow = bottom >= 0 ? k : k - 1;
                    UpsampleRows(f, y, bottom, k - 1, curRow, w, px);
                }
                return new WebBitmap { Width = w, Height = h, Pixels = px };
            }

            private static void UpsampleRows(Frame f, int topY, int bottomY, int topUvRow, int curUvRow, int len, int[] px)
            {
                int ys = f.YStride, uvs = f.UvStride;
                int tu = topUvRow * uvs, cu = curUvRow * uvs;
                uint tlUv = (uint)(f.U[tu] | (f.V[tu] << 16));
                uint lUv = (uint)(f.U[cu] | (f.V[cu] << 16));
                {
                    uint uv0 = (3 * tlUv + lUv + 0x00020002u) >> 2;
                    Put(px, topY * len, f.Y[topY * ys], uv0);
                }
                if (bottomY >= 0)
                {
                    uint uv0 = (3 * lUv + tlUv + 0x00020002u) >> 2;
                    Put(px, bottomY * len, f.Y[bottomY * ys], uv0);
                }
                int lastPair = (len - 1) >> 1;
                for (int x = 1; x <= lastPair; x++)
                {
                    uint tUv = (uint)(f.U[tu + x] | (f.V[tu + x] << 16));
                    uint uv = (uint)(f.U[cu + x] | (f.V[cu + x] << 16));
                    uint avg = tlUv + tUv + lUv + uv + 0x00080008u;
                    uint diag12 = (avg + 2 * (tUv + lUv)) >> 3;
                    uint diag03 = (avg + 2 * (tlUv + uv)) >> 3;
                    {
                        uint uv0 = (diag12 + tlUv) >> 1;
                        uint uv1 = (diag03 + tUv) >> 1;
                        Put(px, topY * len + 2 * x - 1, f.Y[topY * ys + 2 * x - 1], uv0);
                        Put(px, topY * len + 2 * x, f.Y[topY * ys + 2 * x], uv1);
                    }
                    if (bottomY >= 0)
                    {
                        uint uv0 = (diag03 + lUv) >> 1;
                        uint uv1 = (diag12 + uv) >> 1;
                        Put(px, bottomY * len + 2 * x - 1, f.Y[bottomY * ys + 2 * x - 1], uv0);
                        Put(px, bottomY * len + 2 * x, f.Y[bottomY * ys + 2 * x], uv1);
                    }
                    tlUv = tUv;
                    lUv = uv;
                }
                if ((len & 1) == 0)
                {
                    {
                        uint uv0 = (3 * tlUv + lUv + 0x00020002u) >> 2;
                        Put(px, topY * len + len - 1, f.Y[topY * ys + len - 1], uv0);
                    }
                    if (bottomY >= 0)
                    {
                        uint uv0 = (3 * lUv + tlUv + 0x00020002u) >> 2;
                        Put(px, bottomY * len + len - 1, f.Y[bottomY * ys + len - 1], uv0);
                    }
                }
            }

            private static void Put(int[] px, int at, int y, uint uv)
            {
                int u = (int)(uv & 0xff), v = (int)((uv >> 16) & 0xff);
                int r = YuvClip(MultHi(y, 19077) + MultHi(v, 26149) - 14234);
                int g = YuvClip(MultHi(y, 19077) - MultHi(u, 6419) - MultHi(v, 13320) + 8708);
                int b = YuvClip(MultHi(y, 19077) + MultHi(u, 33050) - 17685);
                px[at] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
            }

            private static int MultHi(int v, int coeff) => (v * coeff) >> 8;
            private static int YuvClip(int v) => (v & ~16383) == 0 ? v >> 6 : v < 0 ? 0 : 255;
        }

        // ==== Lossless: VP8L ===========================================================

        private static class Vp8lDecoder
        {
            private static readonly int[] CodeLengthOrder = { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };
            private static readonly sbyte[] DistanceMap =
            {
                0, 1, 1, 0, 1, 1, -1, 1, 0, 2, 2, 0, 1, 2, -1, 2, 2, 1, -2, 1, 2, 2, -2, 2, 0, 3, 3, 0, 1, 3, -1, 3,
                3, 1, -3, 1, 2, 3, -2, 3, 3, 2, -3, 2, 0, 4, 4, 0, 1, 4, -1, 4, 4, 1, -4, 1, 3, 3, -3, 3, 2, 4, -2, 4,
                4, 2, -4, 2, 0, 5, 3, 4, -3, 4, 4, 3, -4, 3, 5, 0, 1, 5, -1, 5, 5, 1, -5, 1, 2, 5, -2, 5, 5, 2, -5, 2,
                4, 4, -4, 4, 3, 5, -3, 5, 5, 3, -5, 3, 0, 6, 6, 0, 1, 6, -1, 6, 6, 1, -6, 1, 2, 6, -2, 6, 6, 2, -6, 2,
                4, 5, -4, 5, 5, 4, -5, 4, 3, 6, -3, 6, 6, 3, -6, 3, 0, 7, 7, 0, 1, 7, -1, 7, 5, 5, -5, 5, 7, 1, -7, 1,
                4, 6, -4, 6, 6, 4, -6, 4, 2, 7, -2, 7, 7, 2, -7, 2, 3, 7, -3, 7, 7, 3, -7, 3, 5, 6, -5, 6, 6, 5, -6, 5,
                8, 0, 4, 7, -4, 7, 7, 4, -7, 4, 8, 1, 8, 2, 6, 6, -6, 6, 8, 3, 5, 7, -5, 7, 7, 5, -7, 5, 8, 4, 6, 7,
                -6, 7, 7, 6, -7, 6, 8, 5, 7, 7, -7, 7, 8, 6, 8, 7
            };

            private sealed class BitReader
            {
                private readonly byte[] _d;
                private readonly int _end;
                private int _p;
                private ulong _buf;
                private int _bits;
                public bool Eos;

                public BitReader(byte[] d, int start, int length)
                {
                    _d = d;
                    _p = start;
                    _end = start + length;
                }

                private void Fill()
                {
                    while (_bits <= 56)
                    {
                        if (_p < _end) _buf |= (ulong)_d[_p++] << _bits;
                        else if (_bits < 0 || _p >= _end + 8) { Eos = true; return; }
                        else _p++;
                        _bits += 8;
                    }
                }

                public int Peek(int n)
                {
                    if (_bits < n) Fill();
                    return (int)(_buf & ((1UL << n) - 1));
                }

                public void Skip(int n)
                {
                    if (_bits < n) Fill();
                    _buf >>= n;
                    _bits -= n;
                }

                public int Read(int n)
                {
                    if (n == 0) return 0;
                    int v = Peek(n);
                    Skip(n);
                    return v;
                }
            }

            /// <summary>Canonical prefix code: an 8-bit lookup table, then bit-by-bit for longer codes.</summary>
            private sealed class Huffman
            {
                private const int TableBits = 8;
                private int _single = -1;
                private ushort[] _table;           // symbol << 4 | length, length 0 = long code
                private int[] _firstCode, _count, _offset;
                private int[] _sorted;
                private int _maxLen;

                public static Huffman Build(int[] lengths, int alphabet)
                {
                    var h = new Huffman();
                    int nonZero = 0, lastSymbol = 0;
                    for (int i = 0; i < alphabet; i++)
                        if (lengths[i] > 0) { nonZero++; lastSymbol = i; }
                    if (nonZero == 0) { h._single = 0; return h; }
                    if (nonZero == 1) { h._single = lastSymbol; return h; }

                    h._count = new int[16];
                    for (int i = 0; i < alphabet; i++) h._count[lengths[i]]++;
                    h._count[0] = 0;
                    // Must be a complete code.
                    int left = 1;
                    for (int len = 1; len < 16; len++)
                    {
                        left <<= 1;
                        left -= h._count[len];
                        if (left < 0) return null;
                        if (h._count[len] > 0) h._maxLen = len;
                    }
                    if (left != 0) return null;
                    h._firstCode = new int[16];
                    h._offset = new int[16];
                    int code = 0, offs = 0;
                    for (int len = 1; len < 16; len++)
                    {
                        h._firstCode[len] = code;
                        h._offset[len] = offs;
                        code = (code + h._count[len]) << 1;
                        offs += h._count[len];
                    }
                    h._sorted = new int[offs];
                    var next = new int[16];
                    Array.Copy(h._offset, next, 16);
                    for (int i = 0; i < alphabet; i++)
                        if (lengths[i] > 0) h._sorted[next[lengths[i]]++] = i;

                    h._table = new ushort[1 << TableBits];
                    var nextCode = new int[16];
                    Array.Copy(h._firstCode, nextCode, 16);
                    for (int idx = 0; idx < offs; idx++)
                    {
                        int sym = h._sorted[idx];
                        int len = lengths[sym];
                        int c = nextCode[len]++;
                        if (len > TableBits) continue;
                        int rev = 0;
                        for (int b = 0; b < len; b++) rev |= ((c >> b) & 1) << (len - 1 - b);
                        for (int fill = rev; fill < (1 << TableBits); fill += 1 << len)
                            h._table[fill] = (ushort)((sym << 4) | len);
                    }
                    return h;
                }

                public int Read(BitReader br)
                {
                    if (_single >= 0) return _single;
                    int peek = br.Peek(TableBits);
                    int e = _table[peek];
                    if ((e & 15) != 0)
                    {
                        br.Skip(e & 15);
                        return e >> 4;
                    }
                    int code = 0;
                    for (int len = 1; len <= _maxLen; len++)
                    {
                        code = (code << 1) | br.Read(1);
                        int rel = code - _firstCode[len];
                        if (rel >= 0 && rel < _count[len])
                            return _sorted[_offset[len] + rel];
                    }
                    return 0;
                }
            }

            private sealed class Group
            {
                public Huffman Green, Red, Blue, Alpha, Dist;
            }

            private struct Transform
            {
                public int Type, Bits, XSize;
                public int[] Data;
            }

            public static WebBitmap DecodeImage(byte[] d, int offset, int length, long maxPixels, int maxGroups)
            {
                if (length < 5 || d[offset] != 0x2f) return null;
                var br = new BitReader(d, offset + 1, length - 1);
                int w = br.Read(14) + 1;
                int h = br.Read(14) + 1;
                br.Read(1);                       // alpha_is_used (a hint only)
                if (br.Read(3) != 0) return null; // version
                if ((long)w * h > maxPixels) return null;
                int[] px = DecodeWithTransforms(br, w, h, maxPixels, maxGroups);
                if (px == null) return null;
                return new WebBitmap { Width = w, Height = h, Pixels = px };
            }

            /// <summary>The ALPH chunk's lossless stream: an image stream without the VP8L header.</summary>
            public static int[] DecodeAlphaStream(byte[] d, int offset, int length, int w, int h, int maxGroups)
            {
                try
                {
                    return DecodeWithTransforms(new BitReader(d, offset, length), w, h, (long)w * h, maxGroups);
                }
                catch (Exception)
                {
                    return null;
                }
            }

            private static int[] DecodeWithTransforms(BitReader br, int w, int h, long maxPixels, int maxGroups)
            {
                var transforms = new Transform[4];
                int count = 0;
                int xsize = w;
                int seen = 0;
                while (br.Read(1) != 0)
                {
                    int type = br.Read(2);
                    if ((seen & (1 << type)) != 0 || count >= 4) return null;
                    seen |= 1 << type;
                    var t = new Transform { Type = type, XSize = xsize };
                    switch (type)
                    {
                        case 0: // predictor
                        case 1: // cross colour
                            t.Bits = br.Read(3) + 2;
                            t.Data = DecodeStream(br, SubSample(xsize, t.Bits), SubSample(h, t.Bits), false, maxPixels, maxGroups);
                            if (t.Data == null) return null;
                            break;
                        case 2: // subtract green
                            break;
                        case 3: // colour indexing
                        {
                            int colors = br.Read(8) + 1;
                            t.Bits = colors > 16 ? 0 : colors > 4 ? 1 : colors > 2 ? 2 : 3;
                            int[] palette = DecodeStream(br, colors, 1, false, maxPixels, maxGroups);
                            if (palette == null) return null;
                            var map = new int[256];
                            for (int i = 0; i < colors && i < 256; i++)
                                map[i] = i == 0 ? palette[0] : AddPixels(palette[i], map[i - 1]);
                            t.Data = map;
                            xsize = SubSample(xsize, t.Bits);
                            break;
                        }
                    }
                    transforms[count++] = t;
                    if (br.Eos) return null;
                }

                int[] data = DecodeStream(br, xsize, h, true, maxPixels, maxGroups);
                if (data == null) return null;
                for (int i = count - 1; i >= 0; i--)
                {
                    Transform t = transforms[i];
                    switch (t.Type)
                    {
                        case 0: InversePredictor(t, data, h); break;
                        case 1: InverseCrossColor(t, data, h); break;
                        case 2: AddGreen(data, t.XSize * h); break;
                        case 3: data = InverseColorIndex(t, data, h); break;
                    }
                }
                return data;
            }

            private static int SubSample(int size, int bits) => (size + (1 << bits) - 1) >> bits;

            private static int AddPixels(int a, int b)
            {
                uint ag = ((uint)a & 0xff00ff00u) + ((uint)b & 0xff00ff00u);
                uint rb = ((uint)a & 0x00ff00ffu) + ((uint)b & 0x00ff00ffu);
                return (int)((ag & 0xff00ff00u) | (rb & 0x00ff00ffu));
            }

            private static int[] DecodeStream(BitReader br, int xs, int ys, bool level0, long maxPixels, int maxGroups)
            {
                if ((long)xs * ys > maxPixels) return null;
                int cacheBits = 0;
                if (br.Read(1) != 0)
                {
                    cacheBits = br.Read(4);
                    if (cacheBits < 1 || cacheBits > 11) return null;
                }
                int[] meta = null;
                int metaBits = 0, metaXs = 0;
                int groupCount = 1;
                if (level0 && br.Read(1) != 0)
                {
                    metaBits = br.Read(3) + 2;
                    metaXs = SubSample(xs, metaBits);
                    meta = DecodeStream(br, metaXs, SubSample(ys, metaBits), false, maxPixels, maxGroups);
                    if (meta == null) return null;
                    for (int i = 0; i < meta.Length; i++)
                    {
                        int g = (meta[i] >> 8) & 0xffff;
                        meta[i] = g;
                        if (g + 1 > groupCount) groupCount = g + 1;
                    }
                    if (groupCount > maxGroups) return null;
                }

                int cacheSize = cacheBits > 0 ? 1 << cacheBits : 0;
                var groups = new Group[groupCount];
                for (int i = 0; i < groupCount; i++)
                {
                    var g = new Group
                    {
                        Green = ReadCode(br, 256 + 24 + cacheSize),
                        Red = ReadCode(br, 256),
                        Blue = ReadCode(br, 256),
                        Alpha = ReadCode(br, 256),
                        Dist = ReadCode(br, 40)
                    };
                    if (g.Green == null || g.Red == null || g.Blue == null || g.Alpha == null || g.Dist == null || br.Eos)
                        return null;
                    groups[i] = g;
                }

                int total = xs * ys;
                var px = new int[total];
                int[] cache = cacheSize > 0 ? new int[cacheSize] : null;
                int cacheShift = 32 - cacheBits;
                int lastCached = 0;
                int pos = 0;
                Group group = groups[0];
                while (pos < total)
                {
                    int x = pos % xs, y = pos / xs;
                    if (meta != null && (x & ((1 << metaBits) - 1)) == 0)
                        group = groups[meta[(y >> metaBits) * metaXs + (x >> metaBits)]];
                    int code = group.Green.Read(br);
                    if (code < 256)
                    {
                        int red = group.Red.Read(br);
                        int blue = group.Blue.Read(br);
                        int alpha = group.Alpha.Read(br);
                        px[pos++] = (alpha << 24) | (red << 16) | (code << 8) | blue;
                    }
                    else if (code < 256 + 24)
                    {
                        int length = PrefixValue(br, code - 256);
                        int distCode = PrefixValue(br, group.Dist.Read(br));
                        int dist;
                        if (distCode > 120) dist = distCode - 120;
                        else
                        {
                            int xi = DistanceMap[(distCode - 1) * 2], yi = DistanceMap[(distCode - 1) * 2 + 1];
                            dist = xi + yi * xs;
                            if (dist < 1) dist = 1;
                        }
                        if (dist > pos || length > total - pos) return null;
                        for (int i = 0; i < length; i++, pos++)
                            px[pos] = px[pos - dist];
                        if (meta != null && pos < total)
                        {
                            int nx = pos % xs, ny = pos / xs;
                            group = groups[meta[(ny >> metaBits) * metaXs + (nx >> metaBits)]];
                        }
                    }
                    else
                    {
                        int idx = code - 280;
                        if (cache == null || idx >= cacheSize) return null;
                        // Bring the cache up to date before reading it.
                        while (lastCached < pos)
                        {
                            int c = px[lastCached++];
                            cache[(int)((uint)(c * 0x1e35a7bd) >> cacheShift)] = c;
                        }
                        px[pos++] = cache[idx];
                    }
                    if (cache != null)
                    {
                        while (lastCached < pos)
                        {
                            int c = px[lastCached++];
                            cache[(int)((uint)(c * 0x1e35a7bd) >> cacheShift)] = c;
                        }
                    }
                    if (br.Eos) return null;
                }
                return px;
            }

            private static int PrefixValue(BitReader br, int prefix)
            {
                if (prefix < 4) return prefix + 1;
                int extra = (prefix - 2) >> 1;
                int offset = (2 + (prefix & 1)) << extra;
                return offset + br.Read(extra) + 1;
            }

            private static Huffman ReadCode(BitReader br, int alphabet)
            {
                var lengths = new int[alphabet];
                if (br.Read(1) != 0)
                {
                    int symbols = br.Read(1) + 1;
                    int first8 = br.Read(1);
                    int s0 = br.Read(first8 != 0 ? 8 : 1);
                    if (s0 >= alphabet) return null;
                    lengths[s0] = 1;
                    if (symbols == 2)
                    {
                        int s1 = br.Read(8);
                        if (s1 >= alphabet) return null;
                        lengths[s1] = 1;
                    }
                    return Huffman.Build(lengths, alphabet);
                }

                var clLengths = new int[19];
                int num = br.Read(4) + 4;
                if (num > 19) return null;
                for (int i = 0; i < num; i++) clLengths[CodeLengthOrder[i]] = br.Read(3);
                Huffman cl = Huffman.Build(clLengths, 19);
                if (cl == null) return null;

                int maxSymbol = alphabet;
                if (br.Read(1) != 0)
                {
                    int nbits = 2 + 2 * br.Read(3);
                    maxSymbol = 2 + br.Read(nbits);
                    if (maxSymbol > alphabet) return null;
                }
                int symbol = 0, prev = 8;
                while (symbol < alphabet)
                {
                    if (maxSymbol-- == 0) break;
                    int c = cl.Read(br);
                    if (c < 16)
                    {
                        lengths[symbol++] = c;
                        if (c != 0) prev = c;
                    }
                    else
                    {
                        int repeat, value;
                        if (c == 16) { repeat = 3 + br.Read(2); value = prev; }
                        else if (c == 17) { repeat = 3 + br.Read(3); value = 0; }
                        else { repeat = 11 + br.Read(7); value = 0; }
                        if (symbol + repeat > alphabet) return null;
                        for (int i = 0; i < repeat; i++) lengths[symbol++] = value;
                    }
                    if (br.Eos) return null;
                }
                return Huffman.Build(lengths, alphabet);
            }

            private static void AddGreen(int[] px, int n)
            {
                for (int i = 0; i < n && i < px.Length; i++)
                {
                    uint a = (uint)px[i];
                    uint g = (a >> 8) & 0xff;
                    uint rb = ((a & 0x00ff00ffu) + ((g << 16) | g)) & 0x00ff00ffu;
                    px[i] = (int)((a & 0xff00ff00u) | rb);
                }
            }

            private static int Delta(int t, int c) => ((sbyte)t * (sbyte)c) >> 5;

            private static void InverseCrossColor(Transform t, int[] px, int h)
            {
                int w = t.XSize, bw = SubSample(w, t.Bits);
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int m = t.Data[(y >> t.Bits) * bw + (x >> t.Bits)];
                        int g2r = m & 0xff, g2b = (m >> 8) & 0xff, r2b = (m >> 16) & 0xff;
                        int i = y * w + x;
                        int argb = px[i];
                        int green = (argb >> 8) & 0xff;
                        int red = (argb >> 16) & 0xff;
                        int blue = argb & 0xff;
                        red = (red + Delta(g2r, green)) & 0xff;
                        blue = (blue + Delta(g2b, green)) & 0xff;
                        blue = (blue + Delta(r2b, red)) & 0xff;
                        px[i] = (int)((uint)argb & 0xff00ff00u) | (red << 16) | blue;
                    }
                }
            }

            private static int Average2(int a, int b)
            {
                return (int)((((uint)a ^ (uint)b) & 0xfefefefeu) >> 1) + (a & b);
            }

            private static int Channel(int v, int shift) => (v >> shift) & 0xff;

            private static int Select(int l, int t, int tl)
            {
                int pl = 0, pt = 0;
                for (int s = 0; s < 32; s += 8)
                {
                    pl += Math.Abs(Channel(t, s) - Channel(tl, s));
                    pt += Math.Abs(Channel(l, s) - Channel(tl, s));
                }
                return pl < pt ? l : t;
            }

            private static int ClampAddSubtractFull(int a, int b, int c)
            {
                int r = 0;
                for (int s = 0; s < 32; s += 8)
                {
                    int v = Channel(a, s) + Channel(b, s) - Channel(c, s);
                    r |= (v < 0 ? 0 : v > 255 ? 255 : v) << s;
                }
                return r;
            }

            private static int ClampAddSubtractHalf(int a, int b)
            {
                int r = 0;
                for (int s = 0; s < 32; s += 8)
                {
                    int ca = Channel(a, s);
                    int v = ca + (ca - Channel(b, s)) / 2;
                    r |= (v < 0 ? 0 : v > 255 ? 255 : v) << s;
                }
                return r;
            }

            private static void InversePredictor(Transform t, int[] px, int h)
            {
                int w = t.XSize, bw = SubSample(w, t.Bits);
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * w + x;
                        int pred;
                        if (y == 0) pred = x == 0 ? unchecked((int)0xff000000) : px[i - 1];
                        else if (x == 0) pred = px[i - w];
                        else
                        {
                            int mode = (t.Data[(y >> t.Bits) * bw + (x >> t.Bits)] >> 8) & 0xf;
                            int L = px[i - 1], T = px[i - w], TL = px[i - w - 1], TR = px[i - w + 1];
                            switch (mode)
                            {
                                case 0: pred = unchecked((int)0xff000000); break;
                                case 1: pred = L; break;
                                case 2: pred = T; break;
                                case 3: pred = TR; break;
                                case 4: pred = TL; break;
                                case 5: pred = Average2(Average2(L, TR), T); break;
                                case 6: pred = Average2(L, TL); break;
                                case 7: pred = Average2(L, T); break;
                                case 8: pred = Average2(TL, T); break;
                                case 9: pred = Average2(T, TR); break;
                                case 10: pred = Average2(Average2(L, TL), Average2(T, TR)); break;
                                case 11: pred = Select(L, T, TL); break;
                                case 12: pred = ClampAddSubtractFull(L, T, TL); break;
                                case 13: pred = ClampAddSubtractHalf(Average2(L, T), TL); break;
                                default: pred = unchecked((int)0xff000000); break;
                            }
                        }
                        px[i] = AddPixels(px[i], pred);
                    }
                }
            }

            private static int[] InverseColorIndex(Transform t, int[] packed, int h)
            {
                int w = t.XSize;
                var outPx = new int[w * h];
                int bits = t.Bits;
                int packedW = SubSample(w, bits);
                if (bits == 0)
                {
                    for (int i = 0; i < w * h; i++)
                        outPx[i] = t.Data[(packed[i] >> 8) & 0xff];
                    return outPx;
                }
                int bpp = 8 >> bits;
                int perByte = 1 << bits;
                int mask = (1 << bpp) - 1;
                for (int y = 0; y < h; y++)
                {
                    int value = 0;
                    for (int x = 0; x < w; x++)
                    {
                        if ((x & (perByte - 1)) == 0)
                            value = (packed[y * packedW + (x >> bits)] >> 8) & 0xff;
                        outPx[y * w + x] = t.Data[value & mask];
                        value >>= bpp;
                    }
                }
                return outPx;
            }
        }
    }
}
