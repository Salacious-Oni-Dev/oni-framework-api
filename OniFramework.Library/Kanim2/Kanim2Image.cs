using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace OniFramework.Kanim2
{
    /// <summary>
    /// An RGBA32 image, row 0 at the top (the order of a kanim's UV v in KGlobalAnimParser, and of a PNG's
    /// scanlines), with a pure-C# PNG decoder and encoder. The Library has no Unity and no
    /// System.Drawing, so the CLI's <c>kanim2 compile</c> of an <c>atlas: pack</c> file decodes and writes PNGs here; in
    /// game the loader decodes with Unity's <c>LoadImage</c> and feeds the same packer (the K2 gate compares the two).
    ///
    /// <para>Decoder (PNG spec, ISO/IEC 15948): colour types 0 grey, 2 RGB, 3 palette, 4 grey+alpha, 6 RGBA; bit depths
    /// 1/2/4/8 for grey and palette, 8 and 16 for the others (16 bits keep the high byte); tRNS for types 0, 2 and 3;
    /// filters 0-4; every chunk CRC checked. Interlaced (Adam7) files are refused with a message, never guessed. Colour
    /// chunks (gAMA, cHRM, sRGB, iCCP) are ignored, as raw sample values are what a kanim page stores.</para>
    ///
    /// <para>Encoder: 8-bit RGBA, non-interlaced, one IDAT, per-row filter chosen by the minimum sum of absolute
    /// differences (the spec's suggested heuristic). Its bytes may differ between runtimes (zlib versions); only the
    /// decoded pixels are compared anywhere.</para>
    /// </summary>
    public sealed class Kanim2Image
    {
        public readonly int W, H;
        public readonly byte[] Rgba;   // W * H * 4

        public Kanim2Image(int w, int h)
        {
            if (w <= 0 || h <= 0) throw new ArgumentException("image size must be positive");
            W = w;
            H = h;
            Rgba = new byte[w * h * 4];
        }

        public Kanim2Image(int w, int h, byte[] rgba)
        {
            if (w <= 0 || h <= 0 || rgba == null || rgba.Length != w * h * 4) throw new ArgumentException("rgba must be w * h * 4 bytes");
            W = w;
            H = h;
            Rgba = rgba;
        }

        private Kanim2Image(int w, int h, bool sizeOnly)
        {
            if (w <= 0 || h <= 0) throw new ArgumentException("image size must be positive");
            W = w;
            H = h;
            Rgba = null;
        }

        /// <summary>An image whose size is known and whose pixels are not held
        /// here (Rgba null): a source the GPU holds, read through <see cref="IKanim2PixelOps"/>. Crop, Blit and
        /// EncodePng need pixels and throw on it.</summary>
        public static Kanim2Image SizeOnly(int w, int h) => new Kanim2Image(w, h, true);

        /// <summary>A copy of the sub-rectangle x, y, w, h (y down). The caller checks the bounds.</summary>
        public Kanim2Image Crop(int x, int y, int w, int h)
        {
            var r = new Kanim2Image(w, h);
            for (int row = 0; row < h; row++) Buffer.BlockCopy(Rgba, ((y + row) * W + x) * 4, r.Rgba, row * w * 4, w * 4);
            return r;
        }

        /// <summary>Copies <paramref name="src"/> to x, y of this image. The caller checks the bounds.</summary>
        public void Blit(Kanim2Image src, int x, int y)
        {
            for (int row = 0; row < src.H; row++) Buffer.BlockCopy(src.Rgba, row * src.W * 4, Rgba, ((y + row) * W + x) * 4, src.W * 4);
        }

        /// <summary>Rows reversed (Unity's GetPixels32/SetPixels32 order is row 0 at the bottom).</summary>
        public static void FlipRows(byte[] rgba, int w, int h)
        {
            int stride = w * 4;
            var tmp = new byte[stride];
            for (int a = 0, b = h - 1; a < b; a++, b--)
            {
                Buffer.BlockCopy(rgba, a * stride, tmp, 0, stride);
                Buffer.BlockCopy(rgba, b * stride, rgba, a * stride, stride);
                Buffer.BlockCopy(tmp, 0, rgba, b * stride, stride);
            }
        }

        // ================================================================== decode

        private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

        /// <summary>Decodes a PNG. Null with <paramref name="error"/> set when the file is not a PNG this decoder
        /// reads.</summary>
        public static Kanim2Image DecodePng(byte[] png, out string error)
        {
            error = null;
            try
            {
                return Decode(png, out error);
            }
            catch (Exception e) when (e is InvalidDataException || e is IndexOutOfRangeException || e is ArgumentException || e is EndOfStreamException)
            {
                error = "corrupt PNG: " + e.Message;
                return null;
            }
        }

        private static Kanim2Image Decode(byte[] png, out string error)
        {
            error = null;
            if (png == null || png.Length < 8) { error = "not a PNG (too short)"; return null; }
            for (int i = 0; i < 8; i++) if (png[i] != Signature[i]) { error = "not a PNG (bad signature)"; return null; }
            int w = 0, h = 0, depth = 0, type = -1, interlace = 0;
            byte[] palette = null, trns = null;
            var idat = new MemoryStream();
            bool ihdr = false, iend = false;
            int p = 8;
            while (p + 12 <= png.Length && !iend)
            {
                int len = BE32(png, p);
                if (len < 0 || p + 12 + len > png.Length) { error = "corrupt PNG: chunk runs past the end"; return null; }
                string tag = new string(new[] { (char)png[p + 4], (char)png[p + 5], (char)png[p + 6], (char)png[p + 7] });
                uint crc = Crc32(png, p + 4, len + 4);
                if (crc != (uint)BE32(png, p + 8 + len)) { error = $"corrupt PNG: CRC mismatch in {tag}"; return null; }
                int d = p + 8;
                switch (tag)
                {
                    case "IHDR":
                        if (len < 13) { error = "corrupt PNG: short IHDR"; return null; }
                        w = BE32(png, d); h = BE32(png, d + 4); depth = png[d + 8]; type = png[d + 9];
                        if (png[d + 10] != 0 || png[d + 11] != 0) { error = "PNG uses an unknown compression or filter method"; return null; }
                        interlace = png[d + 12];
                        ihdr = true;
                        break;
                    case "PLTE": palette = Slice(png, d, len); break;
                    case "tRNS": trns = Slice(png, d, len); break;
                    case "IDAT": idat.Write(png, d, len); break;
                    case "IEND": iend = true; break;
                    default:
                        if ((png[p + 4] & 0x20) == 0) { error = $"PNG has an unknown critical chunk {tag}"; return null; }
                        break;
                }
                p += 12 + len;
            }
            if (!ihdr) { error = "corrupt PNG: no IHDR"; return null; }
            if (w <= 0 || h <= 0 || (long)w * h > 64L * 1024 * 1024) { error = $"PNG size {w}x{h} is out of range"; return null; }
            if (interlace != 0) { error = "interlaced (Adam7) PNG is not supported; save it without interlacing"; return null; }
            int channels;
            switch (type)
            {
                case 0: channels = 1; if (depth != 1 && depth != 2 && depth != 4 && depth != 8 && depth != 16) { error = $"grey PNG with bit depth {depth}"; return null; } break;
                case 2: channels = 3; if (depth != 8 && depth != 16) { error = $"RGB PNG with bit depth {depth}"; return null; } break;
                case 3: channels = 1; if (depth != 1 && depth != 2 && depth != 4 && depth != 8) { error = $"palette PNG with bit depth {depth}"; return null; }
                    if (palette == null || palette.Length % 3 != 0) { error = "palette PNG without a valid PLTE"; return null; } break;
                case 4: channels = 2; if (depth != 8 && depth != 16) { error = $"grey+alpha PNG with bit depth {depth}"; return null; } break;
                case 6: channels = 4; if (depth != 8 && depth != 16) { error = $"RGBA PNG with bit depth {depth}"; return null; } break;
                default: error = $"PNG colour type {type} is not defined"; return null;
            }
            int bitsPerPixel = channels * depth;
            int bpp = Math.Max(1, bitsPerPixel / 8);
            int stride = (w * bitsPerPixel + 7) / 8;
            byte[] raw = Inflate(idat.ToArray(), (stride + 1) * h, out error);
            if (raw == null) return null;
            if (raw.Length < (stride + 1) * h) { error = $"corrupt PNG: image data has {raw.Length} bytes, {(stride + 1) * h} needed"; return null; }
            if (!Unfilter(raw, stride, h, bpp, out error)) return null;

            var img = new Kanim2Image(w, h);
            byte[] o = img.Rgba;
            int maxv = (1 << Math.Min(depth, 8)) - 1;
            int trnsGrey = -1, trnsR = -1, trnsG = -1, trnsB = -1;
            if (trns != null && type == 0 && trns.Length >= 2) trnsGrey = (trns[0] << 8) | trns[1];
            if (trns != null && type == 2 && trns.Length >= 6) { trnsR = (trns[0] << 8) | trns[1]; trnsG = (trns[2] << 8) | trns[3]; trnsB = (trns[4] << 8) | trns[5]; }
            for (int y = 0; y < h; y++)
            {
                int row = y * (stride + 1) + 1;
                for (int x = 0; x < w; x++)
                {
                    int q = (y * w + x) * 4;
                    byte r, g, b, a = 255;
                    if (depth < 8)
                    {
                        int bit = x * depth;
                        int v = (raw[row + (bit >> 3)] >> (8 - depth - (bit & 7))) & maxv;
                        if (type == 3)
                        {
                            if (v * 3 + 2 >= palette.Length) { error = $"palette index {v} past the PLTE"; return null; }
                            r = palette[v * 3]; g = palette[v * 3 + 1]; b = palette[v * 3 + 2];
                            if (trns != null && v < trns.Length) a = trns[v];
                        }
                        else
                        {
                            r = g = b = (byte)(v * 255 / maxv);
                            if (v == trnsGrey) a = 0;
                        }
                    }
                    else if (depth == 8)
                    {
                        int s = row + x * channels;
                        switch (type)
                        {
                            case 0: r = g = b = raw[s]; if (raw[s] == trnsGrey) a = 0; break;
                            case 2: r = raw[s]; g = raw[s + 1]; b = raw[s + 2]; if (r == trnsR && g == trnsG && b == trnsB) a = 0; break;
                            case 3:
                                int v = raw[s];
                                if (v * 3 + 2 >= palette.Length) { error = $"palette index {v} past the PLTE"; return null; }
                                r = palette[v * 3]; g = palette[v * 3 + 1]; b = palette[v * 3 + 2];
                                if (trns != null && v < trns.Length) a = trns[v];
                                break;
                            case 4: r = g = b = raw[s]; a = raw[s + 1]; break;
                            default: r = raw[s]; g = raw[s + 1]; b = raw[s + 2]; a = raw[s + 3]; break;
                        }
                    }
                    else
                    {
                        int s = row + x * channels * 2;
                        switch (type)
                        {
                            case 0: r = g = b = raw[s]; if (((raw[s] << 8) | raw[s + 1]) == trnsGrey) a = 0; break;
                            case 2:
                                r = raw[s]; g = raw[s + 2]; b = raw[s + 4];
                                if (((raw[s] << 8) | raw[s + 1]) == trnsR && ((raw[s + 2] << 8) | raw[s + 3]) == trnsG && ((raw[s + 4] << 8) | raw[s + 5]) == trnsB) a = 0;
                                break;
                            case 4: r = g = b = raw[s]; a = raw[s + 2]; break;
                            default: r = raw[s]; g = raw[s + 2]; b = raw[s + 4]; a = raw[s + 6]; break;
                        }
                    }
                    o[q] = r; o[q + 1] = g; o[q + 2] = b; o[q + 3] = a;
                }
            }
            return img;
        }

        private static byte[] Inflate(byte[] z, int expect, out string error)
        {
            error = null;
            if (z.Length < 2 || (z[0] & 0x0F) != 8 || ((z[0] << 8) | z[1]) % 31 != 0) { error = "corrupt PNG: bad zlib header"; return null; }
            if ((z[1] & 0x20) != 0) { error = "corrupt PNG: zlib preset dictionary"; return null; }
            var outp = new MemoryStream(expect);
            using (var ds = new DeflateStream(new MemoryStream(z, 2, z.Length - 2), CompressionMode.Decompress))
            {
                var buf = new byte[65536];
                int n;
                while ((n = ds.Read(buf, 0, buf.Length)) > 0)
                {
                    outp.Write(buf, 0, n);
                    if (outp.Length > expect) break;   // trailing garbage past the image is ignored
                }
            }
            return outp.ToArray();
        }

        private static bool Unfilter(byte[] raw, int stride, int h, int bpp, out string error)
        {
            error = null;
            for (int y = 0; y < h; y++)
            {
                int row = y * (stride + 1);
                int f = raw[row];
                int cur = row + 1, prev = row - stride;   // prev row's first data byte
                switch (f)
                {
                    case 0: break;
                    case 1:
                        for (int i = bpp; i < stride; i++) raw[cur + i] += raw[cur + i - bpp];
                        break;
                    case 2:
                        if (y > 0) for (int i = 0; i < stride; i++) raw[cur + i] += raw[prev + i];
                        break;
                    case 3:
                        for (int i = 0; i < stride; i++)
                        {
                            int left = i >= bpp ? raw[cur + i - bpp] : 0, up = y > 0 ? raw[prev + i] : 0;
                            raw[cur + i] += (byte)((left + up) >> 1);
                        }
                        break;
                    case 4:
                        for (int i = 0; i < stride; i++)
                        {
                            int left = i >= bpp ? raw[cur + i - bpp] : 0, up = y > 0 ? raw[prev + i] : 0;
                            int ul = i >= bpp && y > 0 ? raw[prev + i - bpp] : 0;
                            raw[cur + i] += (byte)Paeth(left, up, ul);
                        }
                        break;
                    default:
                        error = $"corrupt PNG: filter type {f} on row {y}";
                        return false;
                }
            }
            return true;
        }

        private static int Paeth(int a, int b, int c)
        {
            int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }

        // ================================================================== encode

        /// <summary>This image as an 8-bit RGBA, non-interlaced PNG.</summary>
        public byte[] EncodePng()
        {
            int stride = W * 4;
            var filtered = new byte[(stride + 1) * H];
            var cand = new byte[5][];
            for (int k = 0; k < 5; k++) cand[k] = new byte[stride];
            for (int y = 0; y < H; y++)
            {
                int cur = y * stride, prev = (y - 1) * stride;
                int best = 0;
                long bestSum = long.MaxValue;
                for (int k = 0; k < 5; k++)
                {
                    byte[] c = cand[k];
                    long sum = 0;
                    for (int i = 0; i < stride; i++)
                    {
                        int x = Rgba[cur + i];
                        int left = i >= 4 ? Rgba[cur + i - 4] : 0, up = y > 0 ? Rgba[prev + i] : 0;
                        int ul = i >= 4 && y > 0 ? Rgba[prev + i - 4] : 0;
                        int v;
                        switch (k)
                        {
                            case 0: v = x; break;
                            case 1: v = x - left; break;
                            case 2: v = x - up; break;
                            case 3: v = x - ((left + up) >> 1); break;
                            default: v = x - Paeth(left, up, ul); break;
                        }
                        c[i] = (byte)v;
                        sum += Math.Abs((int)(sbyte)c[i]);
                    }
                    if (sum < bestSum) { bestSum = sum; best = k; }
                }
                filtered[y * (stride + 1)] = (byte)best;
                Buffer.BlockCopy(cand[best], 0, filtered, y * (stride + 1) + 1, stride);
            }

            var z = new MemoryStream();
            z.WriteByte(0x78);
            z.WriteByte(0x9C);
            using (var ds = new DeflateStream(z, CompressionMode.Compress, true)) ds.Write(filtered, 0, filtered.Length);
            uint adler = Adler32(filtered);
            z.WriteByte((byte)(adler >> 24)); z.WriteByte((byte)(adler >> 16)); z.WriteByte((byte)(adler >> 8)); z.WriteByte((byte)adler);

            var o = new MemoryStream();
            o.Write(Signature, 0, 8);
            var ihdr = new byte[13];
            PutBE32(ihdr, 0, W); PutBE32(ihdr, 4, H);
            ihdr[8] = 8; ihdr[9] = 6; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
            Chunk(o, "IHDR", ihdr);
            Chunk(o, "IDAT", z.ToArray());
            Chunk(o, "IEND", new byte[0]);
            return o.ToArray();
        }

        private static void Chunk(Stream o, string tag, byte[] data)
        {
            var head = new byte[8];
            PutBE32(head, 0, data.Length);
            for (int i = 0; i < 4; i++) head[4 + i] = (byte)tag[i];
            o.Write(head, 0, 8);
            o.Write(data, 0, data.Length);
            var both = new byte[4 + data.Length];
            Buffer.BlockCopy(head, 4, both, 0, 4);
            Buffer.BlockCopy(data, 0, both, 4, data.Length);
            var crc = new byte[4];
            PutBE32(crc, 0, (int)Crc32(both, 0, both.Length));
            o.Write(crc, 0, 4);
        }

        // ================================================================== helpers

        private static int BE32(byte[] b, int i) => (b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3];

        private static void PutBE32(byte[] b, int i, int v)
        {
            b[i] = (byte)(v >> 24); b[i + 1] = (byte)(v >> 16); b[i + 2] = (byte)(v >> 8); b[i + 3] = (byte)v;
        }

        private static byte[] Slice(byte[] b, int at, int len)
        {
            var r = new byte[len];
            Buffer.BlockCopy(b, at, r, 0, len);
            return r;
        }

        private static uint[] crcTable;

        private static uint Crc32(byte[] b, int at, int len)
        {
            if (crcTable == null)
            {
                var t = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    uint c = n;
                    for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                    t[n] = c;
                }
                crcTable = t;
            }
            uint crc = 0xFFFFFFFFu;
            for (int i = at; i < at + len; i++) crc = crcTable[(crc ^ b[i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }

        private static uint Adler32(byte[] b)
        {
            uint a = 1, s = 0;
            for (int i = 0; i < b.Length; i++)
            {
                a = (a + b[i]) % 65521;
                s = (s + a) % 65521;
            }
            return (s << 16) | a;
        }
    }
}
