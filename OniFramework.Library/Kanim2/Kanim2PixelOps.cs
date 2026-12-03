using System;
using System.Collections.Generic;

namespace OniFramework.Kanim2
{
    /// <summary>The W x H rectangle at X, Y of
    /// <see cref="Source"/>, rows top-down (row 0 = the top, as <see cref="Kanim2Image"/> holds them).</summary>
    public struct Kanim2Region
    {
        public Kanim2Image Source;
        public int X, Y, W, H;

        public Kanim2Region(Kanim2Image source, int x, int y, int w, int h)
        {
            Source = source;
            X = x;
            Y = y;
            W = w;
            H = h;
        }
    }

    /// <summary>
    /// The three pixel questions
    /// <see cref="Kanim2Pack"/>'s trim and dedupe ask, batched (one call per pass, never one per frame), so a caller whose
    /// sources live on the GPU answers them there and never reads the pixels back. <see cref="Kanim2Pack.CpuPixelOps"/>
    /// answers them from <see cref="Kanim2Image.Rgba"/>.
    /// </summary>
    public interface IKanim2PixelOps
    {
        /// <summary>Four ints per region: x0, y0, x1, y1 of the pixels with alpha above 0, relative to the region
        /// (inclusive, top-down); x1 = -1 (and the rest unspecified) when every pixel is transparent.</summary>
        int[] Bounds(IList<Kanim2Region> regions);

        /// <summary>One <see cref="Kanim2Pack.PixelHash"/> per region.</summary>
        ulong[] Hashes(IList<Kanim2Region> regions);

        /// <summary>Per pair, true when a[i] and b[i] (equal sizes) hold the same RGBA bytes.</summary>
        bool[] Same(IList<Kanim2Region> a, IList<Kanim2Region> b);
    }

    public static partial class Kanim2Pack
    {
        /// <summary>The content hash the pixel ops give (the GPU kernel Kanim2Hash computes the same
        /// numbers): for the pixel at x, y of a W x H region (top-down), i = y * W + x and v = r | g &lt;&lt; 8 | b &lt;&lt;
        /// 16 | a &lt;&lt; 24; lo = sum of Mix(v ^ Mix(i + 0x9E3779B9)), hi = sum of Mix((v * 0x85EBCA6B) ^ Mix(i ^
        /// 0x27D4EB2F)), both mod 2^32 (order-free, so a parallel sum gives the same value); the hash is hi &lt;&lt; 32 |
        /// lo. Mix is MurmurHash3's fmix32. It only keys the dedupe lookup: equality is always confirmed by
        /// <see cref="IKanim2PixelOps.Same"/>.</summary>
        public static ulong PixelHash(Kanim2Region r)
        {
            byte[] px = r.Source.Rgba;
            int sw = r.Source.W;
            uint lo = 0, hi = 0;
            for (int y = 0; y < r.H; y++)
            {
                int row = ((r.Y + y) * sw + r.X) * 4;
                for (int x = 0; x < r.W; x++)
                {
                    int o = row + x * 4;
                    uint v = px[o] | (uint)px[o + 1] << 8 | (uint)px[o + 2] << 16 | (uint)px[o + 3] << 24;
                    uint i = (uint)(y * r.W + x);
                    lo += Mix(v ^ Mix(i + 0x9E3779B9u));
                    hi += Mix((v * 0x85EBCA6Bu) ^ Mix(i ^ 0x27D4EB2Fu));
                }
            }
            return (ulong)hi << 32 | lo;
        }

        private static uint Mix(uint h)
        {
            h ^= h >> 16;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            h *= 0xC2B2AE35u;
            h ^= h >> 16;
            return h;
        }

        /// <summary><see cref="IKanim2PixelOps"/> on <see cref="Kanim2Image.Rgba"/> (the CLI, the offline
        /// check of the batched path, and the reference the GPU kernels are compared with).</summary>
        public sealed class CpuPixelOps : IKanim2PixelOps
        {
            public int Calls { get; private set; }

            public int[] Bounds(IList<Kanim2Region> regions)
            {
                Calls++;
                var o = new int[regions.Count * 4];
                for (int k = 0; k < regions.Count; k++)
                {
                    Kanim2Region r = regions[k];
                    byte[] px = r.Source.Rgba;
                    int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
                    for (int y = 0; y < r.H; y++)
                    {
                        int row = ((r.Y + y) * r.Source.W + r.X) * 4;
                        for (int x = 0; x < r.W; x++)
                        {
                            if (px[row + x * 4 + 3] == 0) continue;
                            if (x < x0) x0 = x;
                            if (x > x1) x1 = x;
                            if (y < y0) y0 = y;
                            if (y > y1) y1 = y;
                        }
                    }
                    o[k * 4] = x0;
                    o[k * 4 + 1] = y0;
                    o[k * 4 + 2] = x1;
                    o[k * 4 + 3] = y1;
                }
                return o;
            }

            public ulong[] Hashes(IList<Kanim2Region> regions)
            {
                Calls++;
                var o = new ulong[regions.Count];
                for (int k = 0; k < regions.Count; k++) o[k] = PixelHash(regions[k]);
                return o;
            }

            public bool[] Same(IList<Kanim2Region> a, IList<Kanim2Region> b)
            {
                Calls++;
                var o = new bool[a.Count];
                for (int k = 0; k < a.Count; k++)
                {
                    Kanim2Region p = a[k], q = b[k];
                    bool same = p.W == q.W && p.H == q.H;
                    for (int y = 0; same && y < p.H; y++)
                    {
                        int pr = ((p.Y + y) * p.Source.W + p.X) * 4, qr = ((q.Y + y) * q.Source.W + q.X) * 4;
                        for (int i = 0; i < p.W * 4; i++)
                        {
                            if (p.Source.Rgba[pr + i] != q.Source.Rgba[qr + i]) { same = false; break; }
                        }
                    }
                    o[k] = same;
                }
                return o;
            }
        }
    }
}
