using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace OniFramework.Kanim2
{
    /// <summary>A page or sheet PNG's pixel size, read from its IHDR chunk (PNG spec 11.2.2: the 8-byte signature,
    /// then IHDR's length, type, width and height as big-endian ints). No decode, no image library.</summary>
    public static class Kanim2Png
    {
        private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

        public static bool TryReadSize(byte[] head, out int width, out int height)
        {
            width = height = 0;
            if (head == null || head.Length < 24) return false;
            for (int i = 0; i < 8; i++) if (head[i] != Signature[i]) return false;
            if (head[12] != 'I' || head[13] != 'H' || head[14] != 'D' || head[15] != 'R') return false;
            width = (head[16] << 24) | (head[17] << 16) | (head[18] << 8) | head[19];
            height = (head[20] << 24) | (head[21] << 16) | (head[22] << 8) | head[23];
            return width > 0 && height > 0;
        }

        public static bool TryReadSize(string path, out int width, out int height)
        {
            width = height = 0;
            if (!File.Exists(path)) return false;
            var head = new byte[24];
            using (FileStream s = File.OpenRead(path))
            {
                int n = 0;
                while (n < 24) { int k = s.Read(head, n, 24 - n); if (k <= 0) return false; n += k; }
            }
            return TryReadSize(head, out width, out height);
        }
    }

    /// <summary>
    /// kanim (.bytes model) <-> kanim2 (document). FromBytes is the converter of C34-REPORT.md 4.2.1 in its default
    /// atlas: keep form: the page PNGs stay as they are, each symbol frame becomes page + rect, and everything the
    /// defaults cannot rebuild goes into compat so Compile gives back the same bytes (the K0 gate, 4.3 row 1). Compile
    /// is the compiler the K1 loader and the kanim2 -> kanim CLI share. In K0 it compiles atlas: keep only;
    /// atlas: pack needs the packer, which is K2.
    /// </summary>
    public static class Kanim2Convert
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ================================================================== names

        /// <summary>A name's hash; "#int" is that hash literally (a hash whose name the file never stored).</summary>
        public static int HashOf(string nameOrHash)
        {
            if (IsHashLiteral(nameOrHash, out int h)) return h;
            return KanimBytes.Hash(nameOrHash);
        }

        public static bool IsHashLiteral(string s, out int hash)
        {
            hash = 0;
            return s != null && s.Length > 1 && s[0] == '#' && int.TryParse(s.Substring(1), NumberStyles.AllowLeadingSign, Inv, out hash);
        }

        internal static string NameOf(int hash, Dictionary<int, string> names)
        {
            if (names.TryGetValue(hash, out string n) && n != null && !IsHashLiteral(n, out _) && n.Length > 0 && KanimBytes.Hash(n) == hash)
                return n;
            return "#" + hash.ToString(Inv);
        }

        /// <summary>The build name table a file gets when compat.build_names is absent: each symbol's name, in
        /// symbol order, once per hash. A "#int" symbol has no name to store.</summary>
        public static List<KanimBytes.HashName> DerivedBuildNames(Kanim2File f)
        {
            var list = new List<KanimBytes.HashName>();
            var seen = new HashSet<int>();
            foreach (Kanim2Symbol s in f.Symbols) AddName(list, seen, s.Name);
            return list;
        }

        /// <summary>The anim name table a file gets when compat.anim_names is absent: bank names, then each element's
        /// symbol, then each element's layer, in file order, once per hash.</summary>
        public static List<KanimBytes.HashName> DerivedAnimNames(Kanim2File f)
        {
            var list = new List<KanimBytes.HashName>();
            var seen = new HashSet<int>();
            foreach (Kanim2Anim a in f.Anims) AddName(list, seen, a.Name);
            foreach (Kanim2Anim a in f.Anims)
                foreach (Kanim2Frame fr in a.Frames)
                    foreach (Kanim2Element e in fr.Elements) AddName(list, seen, e.Symbol);
            foreach (Kanim2Anim a in f.Anims)
                foreach (Kanim2Frame fr in a.Frames)
                    foreach (Kanim2Element e in fr.Elements) AddName(list, seen, e.Layer ?? e.Symbol);
            return list;
        }

        private static void AddName(List<KanimBytes.HashName> list, HashSet<int> seen, string name)
        {
            if (name == null || IsHashLiteral(name, out _)) return;
            int h = KanimBytes.Hash(name);
            if (seen.Add(h)) list.Add(new KanimBytes.HashName(h, name));
        }

        private static List<KanimBytes.HashName> ToTable(List<Kanim2NameEntry> l)
        {
            var t = new List<KanimBytes.HashName>();
            foreach (Kanim2NameEntry e in l) t.Add(new KanimBytes.HashName(e.Hash, e.Name));
            return t;
        }

        private static List<Kanim2NameEntry> FromTable(List<KanimBytes.HashName> t)
        {
            var l = new List<Kanim2NameEntry>();
            foreach (KanimBytes.HashName h in t)
                l.Add(new Kanim2NameEntry { Hash = h.Hash, Name = h.Name, Explicit = h.Name == null || KanimBytes.Hash(h.Name) != h.Hash });
            return l;
        }

        private static bool SameTable(List<KanimBytes.HashName> a, List<KanimBytes.HashName> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (a[i].Hash != b[i].Hash || a[i].Name != b[i].Name) return false;
            return true;
        }

        // ================================================================== kanim -> kanim2

        /// <summary>One page of the kanim being converted: its PNG file name (relative, as kanim2 pages: lists it)
        /// and its pixel size, or 0, 0 when the PNG was not found (then every frame on it carries uv: and size:).</summary>
        public struct Page
        {
            public string File;
            public int Width, Height;
            public Page(string file, int w, int h) { File = file; Width = w; Height = h; }
        }

        /// <summary>The kanim2 document for a .bytes pair. Null plus a reason when a value cannot be written in
        /// kanim2 units without loss (a subnormal whose half is not exact).</summary>
        public static Kanim2File FromBytes(string name, KanimBytes.Build b, KanimBytes.Anim a, IList<Page> pages, out string why)
        {
            why = null;
            var names = new Dictionary<int, string>();
            foreach (KanimBytes.HashName h in b.Hashes) if (!names.ContainsKey(h.Hash)) names[h.Hash] = h.Name;
            foreach (KanimBytes.HashName h in a.Hashes) if (!names.ContainsKey(h.Hash)) names[h.Hash] = h.Name;

            var f = new Kanim2File { Name = name, Atlas = "keep" };
            var compat = new Kanim2RootCompat();
            if (b.Version != 10) compat.BuildVersion = b.Version;
            if (b.Name != name) compat.BuildName = b.Name;

            int maxPage = -1;
            foreach (KanimBytes.Symbol s in b.Symbols)
                foreach (KanimBytes.SymbolFrame sf in s.Frames) maxPage = Math.Max(maxPage, sf.ImageIdx);
            for (int i = 0; i <= maxPage; i++)
                f.Pages.Add(i < pages.Count && pages[i].File != null ? pages[i].File : $"{name}_{i}.png");

            foreach (KanimBytes.Symbol s in b.Symbols)
            {
                var ks = new Kanim2Symbol { Name = NameOf(s.Hash, names) };
                for (int bit = 0; bit < Kanim2Schema.FlagNames.Length; bit++)
                    if ((s.Flags & (1 << bit)) != 0) ks.Flags.Add(Kanim2Schema.FlagNames[bit]);
                ks.ExtraFlags = s.Flags & ~((1 << Kanim2Schema.FlagNames.Length) - 1);
                if (b.Version > 9 && s.Path != s.Hash) ks.CompatPath = NameOf(s.Path, names);
                if (s.ColourChannel != 0) ks.CompatColour = NameOf(s.ColourChannel, names);
                int expectNum = 0;
                foreach (KanimBytes.SymbolFrame sf in s.Frames)
                {
                    var kf = new Kanim2SymbolFrame();
                    if (sf.SourceFrameNum != expectNum) kf.Num = sf.SourceFrameNum;
                    if (sf.Duration != 1) kf.Duration = sf.Duration;
                    expectNum = sf.SourceFrameNum + sf.Duration;
                    if (sf.ImageIdx != 0) kf.Page = sf.ImageIdx;
                    Page pg = sf.ImageIdx >= 0 && sf.ImageIdx < pages.Count ? pages[sf.ImageIdx] : default(Page);
                    bool haveRect = false;
                    if (pg.Width > 0 && pg.Height > 0)
                    {
                        int x1 = (int)Math.Round((double)sf.U1 * pg.Width), y1 = (int)Math.Round((double)sf.V1 * pg.Height);
                        int x2 = (int)Math.Round((double)sf.U2 * pg.Width), y2 = (int)Math.Round((double)sf.V2 * pg.Height);
                        kf.Rect = new[] { x1, y1, x2 - x1, y2 - y1 };
                        haveRect = true;
                        RectUv(kf.Rect, pg.Width, pg.Height, out float u1, out float v1, out float u2, out float v2);
                        if (!Kanim2Float.SameBits(u1, sf.U1) || !Kanim2Float.SameBits(v1, sf.V1) || !Kanim2Float.SameBits(u2, sf.U2) || !Kanim2Float.SameBits(v2, sf.V2))
                            kf.Uv = new[] { sf.U1, sf.V1, sf.U2, sf.V2 };
                    }
                    else
                        kf.Uv = new[] { sf.U1, sf.V1, sf.U2, sf.V2 };
                    if (!Half(sf.W, out float hw) || !Half(sf.H, out float hh) || !Half(sf.X, out float hx) || !Half(sf.Y, out float hy))
                    {
                        why = $"symbol {ks.Name}: a bounds value has no exact half (subnormal)";
                        return null;
                    }
                    if (!haveRect || !Kanim2Float.SameBits(hw, kf.Rect[2]) || !Kanim2Float.SameBits(hh, kf.Rect[3]))
                        kf.Size = new[] { hw, hh };
                    if (Kanim2Float.Bits(sf.X) != 0 || Kanim2Float.Bits(sf.Y) != 0)
                        kf.Center = new[] { hx, hy };
                    ks.Frames.Add(kf);
                }
                f.Symbols.Add(ks);
            }

            // Element z-order: the policy most elements follow, the rest carry compat.order.
            int byIndex = 0, byZero = 0;
            foreach (KanimBytes.Bank bank in a.Banks)
                foreach (KanimBytes.Frame fr in bank.Frames)
                    for (int i = 0; i < fr.Elements.Count; i++)
                    {
                        if (Kanim2Float.SameBits(fr.Elements[i].Order, i)) byIndex++;
                        if (Kanim2Float.Bits(fr.Elements[i].Order) == 0) byZero++;
                    }
            bool orderIndex = byIndex > byZero;
            if (orderIndex) compat.ElementOrder = "index";

            foreach (KanimBytes.Bank bank in a.Banks)
            {
                Kanim2Anim ka = AnimFromBytes(b, bank, names, orderIndex, out why);
                if (ka == null) return null;
                f.Anims.Add(ka);
            }

            if (a.HeaderFrames.HasValue && a.HeaderElements.HasValue && (a.HeaderFrames != a.TotalFrames || a.HeaderElements != a.TotalElements))
                compat.AnimHeaderCounts = new[] { a.HeaderFrames.Value, a.HeaderElements.Value };
            if (a.MaxVisSymbolFrames != a.MostElementsInAFrame) compat.MaxVis = a.MaxVisSymbolFrames;
            if (!SameTable(b.Hashes, DerivedBuildNames(f))) compat.BuildNames = FromTable(b.Hashes);
            if (!SameTable(a.Hashes, DerivedAnimNames(f))) compat.AnimNames = FromTable(a.Hashes);
            f.Compat = compat.IsEmpty ? null : compat;
            return f;
        }

        /// <summary>One anim.bytes bank as a kanim2 anim: consecutive identical frames collapse into one with repeat: n
        /// (Compile expands them again). names maps hashes to names (a hash with no name is written #hash); orderIndex is
        /// the file's element z-order policy (compat element_order: index). Null with why when a translation has no exact
        /// half. FromBytes converts every bank with it; Kanim2Edit converts a bank a studio edit added.</summary>
        internal static Kanim2Anim AnimFromBytes(KanimBytes.Build b, KanimBytes.Bank bank, Dictionary<int, string> names, bool orderIndex, out string why)
        {
            why = null;
            var ka = new Kanim2Anim { Name = bank.Name };
            if (!Kanim2Float.SameBits(bank.Rate, Kanim2File.DefaultRate)) ka.Rate = bank.Rate;
            if (bank.Name == null || bank.RootSymbol != KanimBytes.Hash(bank.Name)) ka.CompatRoot = NameOf(bank.RootSymbol, names);
            string prevKey = null;
            foreach (KanimBytes.Frame fr in bank.Frames)
            {
                Kanim2Frame kf = FrameFromBytes(b, fr, names, orderIndex, out why);
                if (kf == null)
                {
                    why = $"anim {bank.Name}: {why}";
                    return null;
                }
                string key = Kanim2Text.WriteJson(Kanim2Schema.FrameNode(kf));
                if (key == prevKey) { ka.Frames[ka.Frames.Count - 1].Repeat++; continue; }
                prevKey = key;
                ka.Frames.Add(kf);
            }
            return ka;
        }

        /// <summary>One anim.bytes frame as a kanim2 frame (repeat 1): identity transforms, white tints, zero flags and
        /// the policy z-order are left out, and compat.bounds is written only when the stored bounds are not the ones
        /// Compile derives from the elements. Null with why when a translation has no exact half (subnormal).</summary>
        internal static Kanim2Frame FrameFromBytes(KanimBytes.Build b, KanimBytes.Frame fr, Dictionary<int, string> names, bool orderIndex, out string why)
        {
            why = null;
            var kf = new Kanim2Frame();
            for (int i = 0; i < fr.Elements.Count; i++)
            {
                KanimBytes.Element e = fr.Elements[i];
                var ke = new Kanim2Element { Symbol = NameOf(e.Symbol, names) };
                if (e.Frame != 0) ke.Frame = e.Frame;
                if (e.Folder != e.Symbol) ke.Layer = NameOf(e.Folder, names);
                bool identity = Kanim2Float.SameBits(e.M00, 1f) && Kanim2Float.Bits(e.M10) == 0 && Kanim2Float.Bits(e.M01) == 0
                    && Kanim2Float.SameBits(e.M11, 1f) && Kanim2Float.Bits(e.M02) == 0 && Kanim2Float.Bits(e.M12) == 0;
                if (!identity)
                {
                    if (!Half(e.M02, out float tx) || !Half(e.M12, out float ty))
                    {
                        why = "a translation has no exact half (subnormal)";
                        return null;
                    }
                    ke.Transform = new[] { e.M00, e.M10, e.M01, e.M11, tx, ty };
                }
                if (Kanim2Float.SameBits(e.B, 1f) && Kanim2Float.SameBits(e.G, 1f) && Kanim2Float.SameBits(e.R, 1f))
                {
                    if (!Kanim2Float.SameBits(e.A, 1f)) ke.Alpha = e.A;
                }
                else
                    ke.Tint = new[] { e.R, e.G, e.B, e.A };
                if (e.Flags != 0) ke.CompatFlags = e.Flags;
                float expectOrder = orderIndex ? i : 0f;
                if (!Kanim2Float.SameBits(e.Order, expectOrder)) ke.CompatOrder = e.Order;
                kf.Elements.Add(ke);
            }
            if (!KanimBytes.FrameBounds(b, fr, out float bx, out float by, out float bw, out float bh)) { bx = by = bw = bh = 0f; }
            if (!Kanim2Float.SameBits(bx, fr.X) || !Kanim2Float.SameBits(by, fr.Y) || !Kanim2Float.SameBits(bw, fr.W) || !Kanim2Float.SameBits(bh, fr.H))
                kf.CompatBounds = new[] { fr.X, fr.Y, fr.W, fr.H };
            return kf;
        }

        /// <summary>x * 0.5f, and whether doubling it gives x back bit for bit (true for every float but subnormals
        /// with the low bit set).</summary>
        internal static bool Half(float x, out float h)
        {
            h = x * 0.5f;
            return Kanim2Float.SameBits(h * 2f, x);
        }

        /// <summary>The UVs a page rect stands for: each edge over the page size, in float32 (the default when a frame
        /// gives no uv:).</summary>
        public static void RectUv(int[] rect, int pageW, int pageH, out float u1, out float v1, out float u2, out float v2)
        {
            u1 = (float)rect[0] / pageW;
            v1 = (float)rect[1] / pageH;
            u2 = (float)(rect[0] + rect[2]) / pageW;
            v2 = (float)(rect[1] + rect[3]) / pageH;
        }

        // ================================================================== kanim2 -> kanim

        /// <summary>Compiles a document to its .bytes model. pageSize(i) gives page i's pixel size (from the PNG
        /// named in pages:), or null when unknown. Errors go to diags and the result is null; a file that Kanim2Validator
        /// passes compiles. Pixel units double exactly into kanim units, so a converted file compiles byte-equal.</summary>
        public static bool Compile(Kanim2File f, Func<int, int[]> pageSize, List<Kanim2Diagnostic> diags, out KanimBytes.Build build, out KanimBytes.Anim anim)
        {
            build = null;
            anim = null;
            int errors0 = CountErrors(diags);
            if (f.Atlas != "keep")
            {
                Err(diags, f.Line, "atlas", "atlas: pack is compiled by the K2 packer (not in K0); convert with atlas: keep");
                return false;
            }
            Kanim2RootCompat c = f.Compat ?? new Kanim2RootCompat();
            var b = new KanimBytes.Build { Version = c.BuildVersion ?? 10, Name = c.BuildName ?? f.Name };
            for (int si = 0; si < f.Symbols.Count; si++)
            {
                Kanim2Symbol s = f.Symbols[si];
                string sp = $"symbols[{si}]";
                int flags = s.ExtraFlags;
                foreach (string fl in s.Flags)
                {
                    int bit = Array.IndexOf(Kanim2Schema.FlagNames, fl);
                    if (bit >= 0) flags |= 1 << bit;
                }
                var sym = new KanimBytes.Symbol
                {
                    Hash = HashOf(s.Name),
                    Flags = flags,
                    ColourChannel = s.CompatColour != null ? HashOf(s.CompatColour) : 0,
                };
                sym.Path = s.CompatPath != null ? HashOf(s.CompatPath) : sym.Hash;
                int num = 0;
                for (int fi = 0; fi < s.Frames.Count; fi++)
                {
                    Kanim2SymbolFrame kf = s.Frames[fi];
                    string fp = $"{sp}.frames[{fi}]";
                    var sf = new KanimBytes.SymbolFrame
                    {
                        SourceFrameNum = kf.Num ?? num,
                        Duration = kf.Duration ?? 1,
                        ImageIdx = kf.Page ?? 0,
                    };
                    num = sf.SourceFrameNum + sf.Duration;
                    if (kf.Image != null || kf.Sheet != null)
                        Err(diags, kf.Line, fp, "image: and sheet: belong to atlas: pack; atlas: keep frames give page: and rect:");
                    float w, h;
                    if (kf.Uv != null)
                    {
                        sf.U1 = kf.Uv[0]; sf.V1 = kf.Uv[1]; sf.U2 = kf.Uv[2]; sf.V2 = kf.Uv[3];
                    }
                    else if (kf.Rect != null)
                    {
                        int[] ps = pageSize?.Invoke(sf.ImageIdx);
                        if (ps == null) Err(diags, kf.Line, fp, $"page {sf.ImageIdx} has no readable PNG, so rect: cannot give UVs (add uv:)");
                        else
                        {
                            RectUv(kf.Rect, ps[0], ps[1], out sf.U1, out sf.V1, out sf.U2, out sf.V2);
                        }
                    }
                    else
                        Err(diags, kf.Line, fp, "an atlas: keep frame needs rect: (or uv: and size:)");
                    if (kf.Size != null) { w = kf.Size[0]; h = kf.Size[1]; }
                    else if (kf.Rect != null) { w = kf.Rect[2]; h = kf.Rect[3]; }
                    else { Err(diags, kf.Line, fp, "no size: and no rect: to take it from"); w = h = 0; }
                    sf.W = w * 2f;
                    sf.H = h * 2f;
                    if (kf.Center != null)
                    {
                        sf.X = kf.Center[0] * 2f;
                        sf.Y = kf.Center[1] * 2f;
                    }
                    else if (kf.Pivot != null)
                    {
                        // As kanimal's ScmlReader: PivotX = -(u - 0.5) * W, PivotY = (v - 0.5) * H.
                        sf.X = -(kf.Pivot[0] - 0.5f) * sf.W;
                        sf.Y = (kf.Pivot[1] - 0.5f) * sf.H;
                    }
                    sym.Frames.Add(sf);
                }
                b.Symbols.Add(sym);
            }
            b.Hashes = c.BuildNames != null ? ToTable(c.BuildNames) : DerivedBuildNames(f);

            bool orderIndex = c.ElementOrder == "index";
            var am = new KanimBytes.Anim();
            for (int ai = 0; ai < f.Anims.Count; ai++)
            {
                Kanim2Anim ka = f.Anims[ai];
                var bank = new KanimBytes.Bank
                {
                    Name = ka.Name,
                    RootSymbol = ka.CompatRoot != null ? HashOf(ka.CompatRoot) : KanimBytes.Hash(ka.Name),
                    Rate = ka.Rate ?? Kanim2File.DefaultRate,
                };
                for (int fi = 0; fi < ka.Frames.Count; fi++)
                {
                    Kanim2Frame kf = ka.Frames[fi];
                    var fr = new KanimBytes.Frame();
                    for (int ei = 0; ei < kf.Elements.Count; ei++)
                    {
                        Kanim2Element ke = kf.Elements[ei];
                        var e = new KanimBytes.Element
                        {
                            Symbol = HashOf(ke.Symbol),
                            Frame = ke.Frame ?? 0,
                            Flags = ke.CompatFlags ?? 0,
                            Order = ke.CompatOrder ?? (orderIndex ? ei : 0f),
                        };
                        e.Folder = ke.Layer != null ? HashOf(ke.Layer) : e.Symbol;
                        if (ke.Tint != null) { e.R = ke.Tint[0]; e.G = ke.Tint[1]; e.B = ke.Tint[2]; e.A = ke.Tint[3]; }
                        else { e.R = e.G = e.B = 1f; e.A = ke.Alpha ?? 1f; }
                        if (ke.Transform != null)
                        {
                            e.M00 = ke.Transform[0]; e.M10 = ke.Transform[1]; e.M01 = ke.Transform[2]; e.M11 = ke.Transform[3];
                            e.M02 = ke.Transform[4] * 2f; e.M12 = ke.Transform[5] * 2f;
                        }
                        else
                        {
                            // pos / rot / scale sugar, composed T . R . S (C34 2.2). Identity when all are absent.
                            double rad = (ke.Rot ?? 0f) * Math.PI / 180.0;
                            double sx = ke.Scale?[0] ?? 1f, sy = ke.Scale?[1] ?? 1f;
                            double cos = Math.Cos(rad), sin = Math.Sin(rad);
                            bool noRot = !ke.Rot.HasValue || ke.Rot.Value == 0f;
                            e.M00 = noRot ? (float)sx : (float)(cos * sx);
                            e.M10 = noRot ? 0f : (float)(sin * sx);
                            e.M01 = noRot ? 0f : (float)(-sin * sy);
                            e.M11 = noRot ? (float)sy : (float)(cos * sy);
                            e.M02 = (ke.Pos?[0] ?? 0f) * 2f;
                            e.M12 = (ke.Pos?[1] ?? 0f) * 2f;
                        }
                        fr.Elements.Add(e);
                    }
                    if (kf.CompatBounds != null)
                    {
                        fr.X = kf.CompatBounds[0]; fr.Y = kf.CompatBounds[1]; fr.W = kf.CompatBounds[2]; fr.H = kf.CompatBounds[3];
                    }
                    else if (kf.Bounds != null)
                    {
                        fr.X = kf.Bounds[0] * 2f; fr.Y = kf.Bounds[1] * 2f; fr.W = kf.Bounds[2] * 2f; fr.H = kf.Bounds[3] * 2f;
                    }
                    else if (!KanimBytes.FrameBounds(b, fr, out fr.X, out fr.Y, out fr.W, out fr.H))
                    {
                        fr.X = fr.Y = fr.W = fr.H = 0f;
                    }
                    int n = Math.Max(1, kf.Repeat);
                    for (int k = 0; k < n; k++) bank.Frames.Add(k == 0 ? fr : fr.Clone());
                }
                am.Banks.Add(bank);
            }
            if (c.AnimHeaderCounts != null) { am.HeaderFrames = c.AnimHeaderCounts[0]; am.HeaderElements = c.AnimHeaderCounts[1]; }
            am.MaxVisSymbolFrames = c.MaxVis ?? am.MostElementsInAFrame;
            am.Hashes = c.AnimNames != null ? ToTable(c.AnimNames) : DerivedAnimNames(f);

            if (CountErrors(diags) != errors0) return false;
            build = b;
            anim = am;
            return true;
        }

        private static int CountErrors(List<Kanim2Diagnostic> d)
        {
            int n = 0;
            if (d != null) foreach (Kanim2Diagnostic x in d) if (x.IsError) n++;
            return n;
        }

        private static void Err(List<Kanim2Diagnostic> d, int line, string path, string msg) =>
            d?.Add(new Kanim2Diagnostic { IsError = true, Line = line, Path = path, Message = msg });
    }
}
