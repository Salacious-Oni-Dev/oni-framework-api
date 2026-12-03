using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OniFramework.Kanim2
{
    /// <summary>
    /// A kanim triplet's two .bytes files (build.bytes BILD 9/10, anim.bytes ANIM 5) as an editable model, read
    /// and written whole; a read followed by a write is byte-equal. It lives in the sim-free library. Field order is KGlobalAnimParser's (Assembly-CSharp-firstpass): ParseBuildData for
    /// BILD 9/10, ParseAnimData for ANIM 5, ParseHashTable for the name table that ends both. The build's total
    /// symbol frame count is derived on write (every shipped build agrees). The anim's two header ints the parser
    /// skips depend on the exporter: kanimal writes 0, 0 and some files hold the
    /// frame and element totals, so a read keeps them and a model built from nothing derives them. Pure C#: no
    /// game or Unity type, so a command-line tool can compile this file as it is.
    ///
    /// Layout cross-checked against kanimal-SE's reader and writer (https://github.com/skairunner/kanimal-SE, MIT
    /// licence). No kanimal code is copied into this file; it is cited as the binary reference.
    /// </summary>
    public static class KanimBytes
    {
        /// <summary>Klei's <c>Hash.SDBMLower</c>, the hash of every symbol, bank,
        /// folder and colour-channel name (KAnimHashedString).</summary>
        public static int Hash(string s)
        {
            if (s == null)
                return 0;
            uint h = 0u;
            for (int i = 0; i < s.Length; i++)
                h = char.ToLowerInvariant(s[i]) + (h << 6) + (h << 16) - h;
            return (int)h;
        }

        /// <summary>One entry of the name table that ends both files (ParseHashTable).</summary>
        public struct HashName
        {
            public int Hash;
            public string Name;
            public HashName(int hash, string name) { Hash = hash; Name = name; }
        }

        // ---------------------------------------------------------------- build.bytes

        public sealed class SymbolFrame
        {
            public int SourceFrameNum;  // first anim frame number this image covers
            public int Duration;        // how many anim frame numbers it covers
            public int ImageIdx;        // texture page index within this build
            public float X, Y, W, H;    // bounds: centre and size, kanim units (pivot = -centre)
            public float U1, V1, U2, V2; // UV rectangle on the page, v measured from the top (the parser flips it)

            public SymbolFrame Clone() => (SymbolFrame)MemberwiseClone();
        }

        public sealed class Symbol
        {
            public int Hash;
            public int Path;            // version 10 only
            public int ColourChannel;
            public int Flags;
            public List<SymbolFrame> Frames = new List<SymbolFrame>();
        }

        public sealed class Build
        {
            public int Version = 10;
            public string Name;
            public List<Symbol> Symbols = new List<Symbol>();
            public List<HashName> Hashes = new List<HashName>();

            public int TotalFrames
            {
                get { int n = 0; foreach (Symbol s in Symbols) n += s.Frames.Count; return n; }
            }
        }

        // ---------------------------------------------------------------- anim.bytes

        public sealed class Element
        {
            public int Symbol;          // symbol hash
            public int Frame;           // symbol frame number
            public int Folder;          // folder hash (head_anim marks a head element)
            public int Flags;
            public float A, B, G, R;    // colour: alpha first; the parser asserts the last three equal and uses A * R
            public float M00, M10, M01, M11, M02, M12; // 2x3 transform, stored column by column:
                                        // x' = M00 x + M01 y + M02, y' = M10 x + M11 y + M12
            public float Order;         // z order, read and discarded by the parser

            public Element Clone() => (Element)MemberwiseClone();
        }

        public sealed class Frame
        {
            public float X, Y, W, H;    // frame bounds
            public List<Element> Elements = new List<Element>();

            public Frame Clone()
            {
                var f = (Frame)MemberwiseClone();
                f.Elements = new List<Element>();
                foreach (Element e in Elements) f.Elements.Add(e.Clone());
                return f;
            }
        }

        public sealed class Bank
        {
            public string Name;
            public int RootSymbol;      // hash
            public float Rate;          // frames per second
            public List<Frame> Frames = new List<Frame>();
        }

        public sealed class Anim
        {
            public int Version = 5;
            /// <summary>The two skipped header ints as read; null derives TotalFrames / TotalElements.</summary>
            public int? HeaderFrames, HeaderElements;
            public List<Bank> Banks = new List<Bank>();
            public int MaxVisSymbolFrames;
            public List<HashName> Hashes = new List<HashName>();

            public int TotalFrames
            {
                get { int n = 0; foreach (Bank b in Banks) n += b.Frames.Count; return n; }
            }

            public int TotalElements
            {
                get { int n = 0; foreach (Bank b in Banks) foreach (Frame f in b.Frames) n += f.Elements.Count; return n; }
            }

            /// <summary>The largest element count of any frame: what a writer from nothing stores as
            /// maxVisSymbolFrames (the parser keeps the max over files). It is an upper
            /// bound on the symbols a controller draws (KAnimControllerBase; the batch caps it at 120 in
            /// KBatchGroupData), so larger is safe: the WallPumps kanims store 5 and 7 for 2 and 3.</summary>
            public int MostElementsInAFrame
            {
                get { int n = 0; foreach (Bank b in Banks) foreach (Frame f in b.Frames) n = Math.Max(n, f.Elements.Count); return n; }
            }
        }

        // ---------------------------------------------------------------- read

        /// <summary>Reads build.bytes (BILD 9 or 10). Null on success, else why. Strict: the two
        /// header counts must equal the derived ones and nothing may follow the name table, or a
        /// rewrite could not be byte-equal.</summary>
        public static string ReadBuild(byte[] b, out Build build)
        {
            build = null;
            var r = new Reader(b);
            try
            {
                if (r.Tag() != "BILD") return "not BILD";
                var m = new Build { Version = r.I() };
                if (m.Version != 9 && m.Version != 10) return "build version " + m.Version + " (9 or 10 only)";
                int symbols = r.I();
                int frames = r.I();
                if (symbols < 0) return "negative symbol count";
                m.Name = r.Str();
                for (int s = 0; s < symbols; s++)
                {
                    var sym = new Symbol { Hash = r.I() };
                    if (m.Version > 9) sym.Path = r.I();
                    sym.ColourChannel = r.I();
                    sym.Flags = r.I();
                    int n = r.I();
                    if (n < 0) return $"symbol {s}: negative frame count";
                    for (int f = 0; f < n; f++)
                        sym.Frames.Add(new SymbolFrame
                        {
                            SourceFrameNum = r.I(), Duration = r.I(), ImageIdx = r.I(),
                            X = r.F(), Y = r.F(), W = r.F(), H = r.F(),
                            U1 = r.F(), V1 = r.F(), U2 = r.F(), V2 = r.F(),
                        });
                    m.Symbols.Add(sym);
                }
                if (frames != m.TotalFrames) return $"header frame count {frames} != {m.TotalFrames} counted";
                string why = r.Hashes(m.Hashes);
                if (why != null) return why;
                if (r.Left != 0) return $"{r.Left} bytes after the name table";
                build = m;
                return null;
            }
            catch (ReadPastEnd e) { return e.Message; }
        }

        /// <summary>Reads anim.bytes (ANIM 5). Null on success, else why. Strict as ReadBuild, except
        /// the two skipped header ints, which are kept as read.</summary>
        public static string ReadAnim(byte[] b, out Anim anim)
        {
            anim = null;
            var r = new Reader(b);
            try
            {
                if (r.Tag() != "ANIM") return "not ANIM";
                var m = new Anim { Version = r.I() };
                if (m.Version != 5) return "anim version " + m.Version + " (5 only)";
                int frames = r.I();
                int elements = r.I();
                int banks = r.I();
                if (banks < 0) return "negative bank count";
                for (int a = 0; a < banks; a++)
                {
                    var bank = new Bank { Name = r.Str(), RootSymbol = r.I(), Rate = r.F() };
                    int n = r.I();
                    if (n < 0) return $"bank {a}: negative frame count";
                    for (int f = 0; f < n; f++)
                    {
                        var fr = new Frame { X = r.F(), Y = r.F(), W = r.F(), H = r.F() };
                        int ne = r.I();
                        if (ne < 0) return $"bank {a} frame {f}: negative element count";
                        for (int e = 0; e < ne; e++)
                            fr.Elements.Add(new Element
                            {
                                Symbol = r.I(), Frame = r.I(), Folder = r.I(), Flags = r.I(),
                                A = r.F(), B = r.F(), G = r.F(), R = r.F(),
                                M00 = r.F(), M10 = r.F(), M01 = r.F(), M11 = r.F(), M02 = r.F(), M12 = r.F(),
                                Order = r.F(),
                            });
                        bank.Frames.Add(fr);
                    }
                    m.Banks.Add(bank);
                }
                m.HeaderFrames = frames;
                m.HeaderElements = elements;
                m.MaxVisSymbolFrames = r.I();
                string why = r.Hashes(m.Hashes);
                if (why != null) return why;
                if (r.Left != 0) return $"{r.Left} bytes after the name table";
                anim = m;
                return null;
            }
            catch (ReadPastEnd e) { return e.Message; }
        }

        // ---------------------------------------------------------------- write

        public static byte[] WriteBuild(Build m)
        {
            if (m.Version != 9 && m.Version != 10) throw new ArgumentException("build version " + m.Version + " (9 or 10 only)");
            var w = new Writer();
            w.Tag("BILD");
            w.I(m.Version);
            w.I(m.Symbols.Count);
            w.I(m.TotalFrames);
            w.Str(m.Name);
            foreach (Symbol s in m.Symbols)
            {
                w.I(s.Hash);
                if (m.Version > 9) w.I(s.Path);
                w.I(s.ColourChannel);
                w.I(s.Flags);
                w.I(s.Frames.Count);
                foreach (SymbolFrame f in s.Frames)
                {
                    w.I(f.SourceFrameNum); w.I(f.Duration); w.I(f.ImageIdx);
                    w.F(f.X); w.F(f.Y); w.F(f.W); w.F(f.H);
                    w.F(f.U1); w.F(f.V1); w.F(f.U2); w.F(f.V2);
                }
            }
            w.Hashes(m.Hashes);
            return w.ToArray();
        }

        public static byte[] WriteAnim(Anim m)
        {
            if (m.Version != 5) throw new ArgumentException("anim version " + m.Version + " (5 only)");
            var w = new Writer();
            w.Tag("ANIM");
            w.I(m.Version);
            w.I(m.HeaderFrames ?? m.TotalFrames);
            w.I(m.HeaderElements ?? m.TotalElements);
            w.I(m.Banks.Count);
            foreach (Bank bank in m.Banks)
            {
                w.Str(bank.Name);
                w.I(bank.RootSymbol);
                w.F(bank.Rate);
                w.I(bank.Frames.Count);
                foreach (Frame f in bank.Frames)
                {
                    w.F(f.X); w.F(f.Y); w.F(f.W); w.F(f.H);
                    w.I(f.Elements.Count);
                    foreach (Element e in f.Elements)
                    {
                        w.I(e.Symbol); w.I(e.Frame); w.I(e.Folder); w.I(e.Flags);
                        w.F(e.A); w.F(e.B); w.F(e.G); w.F(e.R);
                        w.F(e.M00); w.F(e.M10); w.F(e.M01); w.F(e.M11); w.F(e.M02); w.F(e.M12);
                        w.F(e.Order);
                    }
                }
            }
            w.I(m.MaxVisSymbolFrames);
            w.Hashes(m.Hashes);
            return w.ToArray();
        }

        // ---------------------------------------------------------------- lookups

        /// <summary>The symbol frame an element draws: the build symbol with that hash, then the frame whose
        /// [SourceFrameNum, SourceFrameNum + Duration) range holds frameNum (KAnim.Build.Symbol.GetFrame's
        /// lookup). Null when either is missing. Moved with the model from OniLiveDev KanimCreate.SymbolFrameOf.</summary>
        public static SymbolFrame SymbolFrameOf(Build build, int symbol, int frameNum)
        {
            foreach (Symbol s in build.Symbols)
            {
                if (s.Hash != symbol) continue;
                foreach (SymbolFrame f in s.Frames)
                    if (f.SourceFrameNum <= frameNum && frameNum < f.SourceFrameNum + f.Duration)
                        return f;
                return null;
            }
            return null;
        }

        /// <summary>The bounds a frame record stores: the union of its elements' symbol-frame rectangles after each
        /// element's transform, as centre and size, y down (the parser negates y). The
        /// game uses them only as abs-max sizes (unScaledSize, scaledBoundingRadius), so the true union is
        /// the safe value. Shipped exporters differ (kanimal stores x = w / 2 and a half-size square, WallPumps a
        /// negative height), which is why a converted kanim2 keeps its stored bounds. False when no element finds
        /// its symbol frame (an empty frame keeps 0, 0, 0, 0). Moved from OniLiveDev KanimCreate.FrameBounds.</summary>
        public static bool FrameBounds(Build build, Frame frame, out float x, out float y, out float w, out float h)
        {
            x = y = w = h = 0;
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            bool any = false;
            foreach (Element e in frame.Elements)
            {
                SymbolFrame sf = SymbolFrameOf(build, e.Symbol, e.Frame);
                if (sf == null) continue;
                for (int c = 0; c < 4; c++)
                {
                    float px = sf.X + ((c & 1) == 0 ? -0.5f : 0.5f) * sf.W;
                    float py = sf.Y + ((c & 2) == 0 ? -0.5f : 0.5f) * sf.H;
                    float tx = e.M00 * px + e.M01 * py + e.M02;
                    float ty = e.M10 * px + e.M11 * py + e.M12;
                    x0 = Math.Min(x0, tx); x1 = Math.Max(x1, tx);
                    y0 = Math.Min(y0, ty); y1 = Math.Max(y1, ty);
                    any = true;
                }
            }
            if (!any) return false;
            x = (x0 + x1) * 0.5f; y = -(y0 + y1) * 0.5f; w = x1 - x0; h = y1 - y0;
            return true;
        }

        /// <summary>Index of the first byte where a and b differ, or -1 when they are equal (a shorter array that
        /// is a prefix of the other differs at its length). The round-trip gate prints it.</summary>
        public static long FirstDifference(byte[] a, byte[] b)
        {
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++)
                if (a[i] != b[i]) return i;
            return a.Length == b.Length ? -1 : n;
        }

        // ---------------------------------------------------------------- byte io

        private sealed class ReadPastEnd : Exception
        {
            public ReadPastEnd(int at, int need, int len) : base($"read of {need} bytes at {at} passes the end ({len})") { }
        }

        private sealed class Reader
        {
            private readonly byte[] b;
            private int i;
            public Reader(byte[] bytes) { b = bytes; }
            public int Left => b.Length - i;

            private void Need(int n) { if (n < 0 || i + n > b.Length) throw new ReadPastEnd(i, n, b.Length); }
            public string Tag() { Need(4); string t = Encoding.ASCII.GetString(b, i, 4); i += 4; return t; }
            public int I() { Need(4); int v = BitConverter.ToInt32(b, i); i += 4; return v; }
            public float F() { Need(4); float v = BitConverter.ToSingle(b, i); i += 4; return v; }

            /// <summary>FastReader.ReadKleiString: int length, UTF-8; a negative length is null and reads
            /// nothing more. Only -1 is accepted for null (the writer writes -1), and the bytes must
            /// survive a UTF-8 decode/encode, so a rewrite stays byte-equal.</summary>
            public string Str()
            {
                int at = i;
                int n = I();
                if (n < 0)
                {
                    if (n != -1) throw new ReadPastEnd(at, n, b.Length);
                    return null;
                }
                Need(n);
                string s = Encoding.UTF8.GetString(b, i, n);
                byte[] back = Encoding.UTF8.GetBytes(s);
                if (back.Length != n) throw new ReadPastEnd(at, n, b.Length);
                for (int k = 0; k < n; k++) if (back[k] != b[i + k]) throw new ReadPastEnd(at, n, b.Length);
                i += n;
                return s;
            }

            public string Hashes(List<HashName> into)
            {
                int n = I();
                if (n < 0) return "negative name-table count";
                for (int k = 0; k < n; k++)
                {
                    int h = I();
                    into.Add(new HashName(h, Str()));
                }
                return null;
            }
        }

        private sealed class Writer
        {
            private readonly MemoryStream s = new MemoryStream();
            public void Tag(string t) { byte[] a = Encoding.ASCII.GetBytes(t); s.Write(a, 0, a.Length); }
            public void I(int v) { byte[] a = BitConverter.GetBytes(v); s.Write(a, 0, 4); }
            public void F(float v) { byte[] a = BitConverter.GetBytes(v); s.Write(a, 0, 4); }
            public void Str(string v)
            {
                if (v == null) { I(-1); return; }
                byte[] a = Encoding.UTF8.GetBytes(v);
                I(a.Length);
                s.Write(a, 0, a.Length);
            }
            public void Hashes(List<HashName> list)
            {
                I(list.Count);
                foreach (HashName h in list) { I(h.Hash); Str(h.Name); }
            }
            public byte[] ToArray() => s.ToArray();
        }
    }
}
