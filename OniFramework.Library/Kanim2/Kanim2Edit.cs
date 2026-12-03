using System;
using System.Collections.Generic;

namespace OniFramework.Kanim2
{
    /// <summary>Writes a studio edit back into the kanim2
    /// document it came from. The studio edits the compiled .bytes model (every studio tool patches a copy of the loaded
    /// anim.bytes / build.bytes); Apply diffs the model before and after the edit against the document and changes only
    /// the fields the edit touched, so the text diff of a save is the edit and nothing else, and saving the reverse edit
    /// gives the text back.
    ///
    /// The mapping is the order Kanim2Convert.Compile writes: anim i is bank i, a frame with repeat: n is n bank frames
    /// in a row, element i is element i, symbol i is symbol i, symbol frame i is frame i. So nothing is recorded at
    /// compile time: the document itself is the provenance.
    ///
    /// Anim side: a changed bank frame is a copy of its document frame with the changed fields written (an edit inside a
    /// repeat: n splits it, the reverse edit merges it back); a moved, duplicated, added or removed frame is a list edit
    /// (a frame equal to its neighbour becomes repeat: n); a copied bank copies its anim (events included), a removed
    /// bank removes it. Transforms: a document element written with transform: keeps it; one written with pos/rot/scale
    /// sugar keeps sugar when the new matrix decomposes into sugar that compiles to the same bits, else becomes
    /// transform:. Build side: symbol flags, and a symbol frame's pivot on atlas: keep (written as center:, or pivot:
    /// when the file used pivot: and the new one compiles bit for bit). Anything else, and a pivot on atlas: pack
    /// (the packer trims each frame, so its centre is not the file's), is refused with the reason.</summary>
    public static class Kanim2Edit
    {
        /// <summary>The edited copy of <paramref name="f"/>, or null with an error in <paramref name="diags"/>.
        /// <paramref name="oldBuild"/> / <paramref name="oldAnim"/> must be what f compiles to (Kanim2Convert.Compile, or
        /// Kanim2Pack for atlas: pack), <paramref name="newBuild"/> / <paramref name="newAnim"/> the same after the edit.
        /// f is not changed. Warnings (events kept on their frame numbers after a frame list edit) also go to diags.</summary>
        public static Kanim2File Apply(Kanim2File f, KanimBytes.Build oldBuild, KanimBytes.Anim oldAnim, KanimBytes.Build newBuild, KanimBytes.Anim newAnim, List<Kanim2Diagnostic> diags)
        {
            var ctx = new Ctx { Diags = diags ?? new List<Kanim2Diagnostic>() };
            int errors0 = Errors(ctx.Diags);
            if (f == null || oldBuild == null || oldAnim == null || newBuild == null || newAnim == null)
                return Fail(ctx, "", "a document and both models (before and after the edit) are needed");
            var parse = new List<Kanim2Diagnostic>();
            Kanim2File d = Kanim2Schema.FromNode(Kanim2Schema.ToNode(f), parse);
            if (d == null || Errors(parse) > 0)
                return Fail(ctx, "", "the document does not round-trip through its own writer: " + (parse.Count > 0 ? parse[0].ToString() : "null"));
            if (!Corresponds(d, oldBuild, oldAnim, out string why))
                return Fail(ctx, "", "the document does not compile to the model given as before the edit: " + why);

            ctx.Doc = d;
            ctx.NewBuild = newBuild;
            ctx.OrderIndex = d.Compat?.ElementOrder == "index";
            ctx.Names = NameTable(d, oldBuild, oldAnim, newBuild, newAnim);

            Symbols(ctx, oldBuild, newBuild);
            Banks(ctx, oldAnim, newAnim);
            return Errors(ctx.Diags) != errors0 ? null : d;
        }

        /// <summary>Apply on text and .bytes, for a host that calls the Library by reflection (oni-livedev's studio has no
        /// compile-time reference to it): <paramref name="text"/> is the kanim2 file as read (<paramref name="json"/> for a
        /// .kanim2.json), the four byte arrays are build.bytes / anim.bytes before and after the edit. Null on success with
        /// <paramref name="newText"/> the file to write; else the error, one line per diagnostic. <paramref name="canonical"/>
        /// is false when the text as read is not what the writer gives for it (comments, key order, number spelling): the
        /// save then rewrites the whole file in canonical form once, and says so.
        /// <paramref name="warnings"/> is null or one line per warning.</summary>
        public static string ApplyText(string text, bool json, byte[] oldBuild, byte[] oldAnim, byte[] newBuild, byte[] newAnim,
            out string newText, out bool canonical, out string warnings)
        {
            newText = null;
            canonical = false;
            warnings = null;
            var diags = new List<Kanim2Diagnostic>();
            Kanim2File f = Kanim2Schema.Parse(text ?? "", diags);
            if (f == null || Errors(diags) > 0) return "the file does not parse: " + string.Join("; ", diags);
            canonical = Kanim2Schema.Write(f, json) == text;
            string eb = KanimBytes.ReadBuild(oldBuild, out KanimBytes.Build ob), ea = KanimBytes.ReadAnim(oldAnim, out KanimBytes.Anim oa);
            if (eb != null || ea != null) return "the loaded bytes do not read: " + (eb ?? ea);
            eb = KanimBytes.ReadBuild(newBuild, out KanimBytes.Build nb);
            ea = KanimBytes.ReadAnim(newAnim, out KanimBytes.Anim na);
            if (eb != null || ea != null) return "the edited bytes do not read: " + (eb ?? ea);
            Kanim2File edited = Apply(f, ob, oa, nb, na, diags);
            var warn = new List<string>();
            foreach (Kanim2Diagnostic d in diags) if (!d.IsError) warn.Add(d.ToString());
            warnings = warn.Count > 0 ? string.Join("\n", warn) : null;
            if (edited == null)
            {
                var err = new List<string>();
                foreach (Kanim2Diagnostic d in diags) if (d.IsError) err.Add(d.ToString());
                return string.Join("\n", err);
            }
            newText = Kanim2Schema.Write(edited, json);
            return null;
        }

        /// <summary>For a host on reflection: the file named by page <paramref name="page"/> of the kanim2 text (relative to
        /// the file's folder, as pages: gives it) and the file's atlas mode ("keep" or "pack"); null when the text does
        /// not parse or has no such page. A studio paint on atlas: keep saves the page into this file.</summary>
        public static string PageOf(string text, bool json, int page, out string atlas)
        {
            atlas = null;
            var diags = new List<Kanim2Diagnostic>();
            Kanim2File f = Kanim2Schema.Parse(text ?? "", diags);
            if (f == null || Errors(diags) > 0) return null;
            atlas = f.Atlas;
            return page >= 0 && page < f.Pages.Count ? f.Pages[page] : null;
        }

        private sealed class Ctx
        {
            public Kanim2File Doc;
            public KanimBytes.Build NewBuild;
            public bool OrderIndex;
            public Dictionary<int, string> Names;
            public List<Kanim2Diagnostic> Diags;
        }

        // ================================================================== correspondence

        private static bool Corresponds(Kanim2File d, KanimBytes.Build b, KanimBytes.Anim a, out string why)
        {
            why = null;
            if (b.Symbols.Count != d.Symbols.Count) { why = $"{d.Symbols.Count} symbols, the build has {b.Symbols.Count}"; return false; }
            for (int i = 0; i < d.Symbols.Count; i++)
            {
                if (b.Symbols[i].Hash != Kanim2Convert.HashOf(d.Symbols[i].Name)) { why = $"symbols[{i}] is {d.Symbols[i].Name}, not the build's"; return false; }
                if (b.Symbols[i].Frames.Count != d.Symbols[i].Frames.Count) { why = $"symbols[{i}] has {d.Symbols[i].Frames.Count} frames, the build {b.Symbols[i].Frames.Count}"; return false; }
            }
            if (a.Banks.Count != d.Anims.Count) { why = $"{d.Anims.Count} anims, the anim has {a.Banks.Count} banks"; return false; }
            for (int i = 0; i < d.Anims.Count; i++)
            {
                Kanim2Anim ka = d.Anims[i];
                if (a.Banks[i].Name != ka.Name) { why = $"anims[{i}] is {ka.Name}, bank {i} is {a.Banks[i].Name}"; return false; }
                int n = 0;
                foreach (Kanim2Frame fr in ka.Frames)
                {
                    int r = Math.Max(1, fr.Repeat);
                    for (int k = 0; k < r; k++)
                    {
                        if (n + k >= a.Banks[i].Frames.Count || a.Banks[i].Frames[n + k].Elements.Count != fr.Elements.Count)
                        {
                            why = $"anims[{i}] frame {n + k} does not match bank {ka.Name}";
                            return false;
                        }
                    }
                    n += r;
                }
                if (n != a.Banks[i].Frames.Count) { why = $"anims[{i}] expands to {n} frames, bank {ka.Name} has {a.Banks[i].Frames.Count}"; return false; }
            }
            return true;
        }

        private static Dictionary<int, string> NameTable(Kanim2File d, params object[] models)
        {
            var names = new Dictionary<int, string>();
            void Add(string s)
            {
                if (s == null || Kanim2Convert.IsHashLiteral(s, out _)) return;
                int h = KanimBytes.Hash(s);
                if (!names.ContainsKey(h)) names[h] = s;
            }
            foreach (Kanim2Symbol s in d.Symbols) { Add(s.Name); Add(s.CompatPath); Add(s.CompatColour); }
            foreach (Kanim2Anim a in d.Anims)
            {
                Add(a.Name);
                Add(a.CompatRoot);
                foreach (Kanim2Frame fr in a.Frames)
                    foreach (Kanim2Element e in fr.Elements) { Add(e.Symbol); Add(e.Layer); }
            }
            if (d.Compat?.BuildNames != null) foreach (Kanim2NameEntry e in d.Compat.BuildNames) Add(e.Name);
            if (d.Compat?.AnimNames != null) foreach (Kanim2NameEntry e in d.Compat.AnimNames) Add(e.Name);
            foreach (object m in models)
            {
                List<KanimBytes.HashName> t = m is KanimBytes.Build b ? b.Hashes : m is KanimBytes.Anim an ? an.Hashes : null;
                if (t != null) foreach (KanimBytes.HashName h in t) Add(h.Name);
                if (m is KanimBytes.Anim am) foreach (KanimBytes.Bank bk in am.Banks) Add(bk.Name);
            }
            return names;
        }

        // ================================================================== build: symbols

        private static void Symbols(Ctx ctx, KanimBytes.Build ob, KanimBytes.Build nb)
        {
            if (nb.Symbols.Count != ob.Symbols.Count)
            {
                Err(ctx, "symbols", $"the edit changes the symbol count ({ob.Symbols.Count} -> {nb.Symbols.Count}); kanim2 saves no symbol list edit");
                return;
            }
            int named = (1 << Kanim2Schema.FlagNames.Length) - 1;
            for (int si = 0; si < ob.Symbols.Count; si++)
            {
                KanimBytes.Symbol o = ob.Symbols[si], n = nb.Symbols[si];
                Kanim2Symbol ks = ctx.Doc.Symbols[si];
                string sp = $"symbols[{si}]";
                if (n.Hash != o.Hash || n.Path != o.Path || n.ColourChannel != o.ColourChannel || n.Frames.Count != o.Frames.Count)
                {
                    Err(ctx, sp, "the edit renames the symbol, changes its path or colour channel, or its frame count; kanim2 saves none of these");
                    continue;
                }
                if (n.Flags != o.Flags)
                {
                    var flags = new List<string>();
                    foreach (string fl in ks.Flags)
                    {
                        int bit = Array.IndexOf(Kanim2Schema.FlagNames, fl);
                        if (bit < 0 || (n.Flags & (1 << bit)) != 0) flags.Add(fl);
                    }
                    for (int bit = 0; bit < Kanim2Schema.FlagNames.Length; bit++)
                        if ((n.Flags & (1 << bit)) != 0 && !flags.Contains(Kanim2Schema.FlagNames[bit])) flags.Add(Kanim2Schema.FlagNames[bit]);
                    ks.Flags = flags;
                    ks.ExtraFlags = n.Flags & ~named;
                }
                for (int fi = 0; fi < o.Frames.Count; fi++)
                    SymbolFrame(ctx, $"{sp}.frames[{fi}]", ks.Frames[fi], o.Frames[fi], n.Frames[fi]);
            }
        }

        private static void SymbolFrame(Ctx ctx, string fp, Kanim2SymbolFrame kf, KanimBytes.SymbolFrame o, KanimBytes.SymbolFrame n)
        {
            if (n.SourceFrameNum != o.SourceFrameNum || n.Duration != o.Duration || n.ImageIdx != o.ImageIdx
                || !Same(n.W, o.W) || !Same(n.H, o.H) || !Same(n.U1, o.U1) || !Same(n.V1, o.V1) || !Same(n.U2, o.U2) || !Same(n.V2, o.V2))
            {
                Err(ctx, fp, "the edit changes the frame's image, size, UVs, page, num or duration; kanim2 saves only its pivot");
                return;
            }
            if (Same(n.X, o.X) && Same(n.Y, o.Y)) return;
            if (ctx.Doc.Atlas != "keep")
            {
                Err(ctx, fp, "a pivot edit on atlas: pack is not saved: the packer trims each frame, so the stored centre is not the file's (convert to atlas: keep, or set pivot: in the file)");
                return;
            }
            if (!Kanim2Convert.Half(n.X, out float cx) || !Kanim2Convert.Half(n.Y, out float cy))
            {
                Err(ctx, fp, "the new centre has no exact half (subnormal)");
                return;
            }
            if (kf.Pivot != null && kf.Center == null)
            {
                // Compile: X = -(u - 0.5) * W, Y = (v - 0.5) * H. Keep pivot: when the new one compiles bit for bit.
                float u = 0.5f - n.X / n.W, v = 0.5f + n.Y / n.H;
                if (n.W != 0f && n.H != 0f && Same(-(u - 0.5f) * n.W, n.X) && Same((v - 0.5f) * n.H, n.Y))
                {
                    kf.Pivot = new[] { u, v };
                    return;
                }
                kf.Pivot = null;
            }
            // A zero centre is written as none (canonical), so a nudge and its reverse give the text back.
            kf.Center = Bits(n.X) == 0 && Bits(n.Y) == 0 ? null : new[] { cx, cy };
        }

        // ================================================================== anim: banks

        private static void Banks(Ctx ctx, KanimBytes.Anim oa, KanimBytes.Anim na)
        {
            List<Kanim2Anim> before = ctx.Doc.Anims;
            var after = new List<Kanim2Anim>();
            var seen = new HashSet<string>();
            for (int bi = 0; bi < na.Banks.Count; bi++)
            {
                KanimBytes.Bank nb = na.Banks[bi];
                if (!seen.Add(nb.Name ?? ""))
                {
                    Err(ctx, $"anims[{bi}]", $"two banks named {nb.Name}");
                    continue;
                }
                int oi = oa.Banks.FindIndex(x => x.Name == nb.Name);
                Kanim2Anim ka;
                if (oi >= 0)
                {
                    ka = before[oi];
                    Frames(ctx, $"anims[{bi}]", ka, oa.Banks[oi], nb);
                }
                else
                {
                    // A new bank: a copy of an existing one (the studio's copy-bank) copies its anim, events included;
                    // anything else is converted from the bytes.
                    int src = oa.Banks.FindIndex(x => SameFrames(x.Frames, nb.Frames) && Same(x.Rate, nb.Rate));
                    if (src >= 0)
                    {
                        ka = CloneAnim(before[src]);
                        ka.Name = nb.Name;
                    }
                    else
                    {
                        ka = Kanim2Convert.AnimFromBytes(ctx.NewBuild, nb, ctx.Names, ctx.OrderIndex, out string why);
                        if (ka == null) { Err(ctx, $"anims[{bi}]", why); continue; }
                    }
                }
                if (!Same(nb.Rate, ka.Rate ?? Kanim2File.DefaultRate))
                    ka.Rate = Same(nb.Rate, Kanim2File.DefaultRate) ? (float?)null : nb.Rate;
                int root = ka.CompatRoot != null ? Kanim2Convert.HashOf(ka.CompatRoot) : KanimBytes.Hash(ka.Name);
                if (root != nb.RootSymbol)
                    ka.CompatRoot = nb.Name != null && nb.RootSymbol == KanimBytes.Hash(nb.Name) ? null : Kanim2Convert.NameOf(nb.RootSymbol, ctx.Names);
                after.Add(ka);
            }
            ctx.Doc.Anims = after;
        }

        // ================================================================== anim: frames

        /// <summary>One emitted document frame: the object, whether this edit made or reshaped it (only touched frames
        /// merge with an equal neighbour, so frames the edit did not reach keep their exact text).</summary>
        private sealed class Out
        {
            public Kanim2Frame Frame;
            public bool Touched;
        }

        private sealed class Slot
        {
            public Kanim2Frame Src;
            public KanimBytes.Frame Bytes;
            public int First, Count; // the document frame's original bank positions: First .. First + Count - 1
        }

        private static void Frames(Ctx ctx, string ap, Kanim2Anim ka, KanimBytes.Bank ob, KanimBytes.Bank nb)
        {
            int n0 = ob.Frames.Count, m = nb.Frames.Count;
            if (m == n0 && SameFrames(ob.Frames, nb.Frames)) return;

            var slots = new List<Slot>();
            foreach (Kanim2Frame fr in ka.Frames)
            {
                int r = Math.Max(1, fr.Repeat), first = slots.Count;
                for (int k = 0; k < r; k++) slots.Add(new Slot { Src = fr, Bytes = ob.Frames[first + k], First = first, Count = r });
            }

            // Each new bank frame: the same old frame at its position, else the nearest equal old frame (unused first),
            // else (same count) the edited old frame at its position, else a frame converted from the bytes.
            var picks = new List<(Slot slot, Kanim2Frame made, bool moved)>();
            var used = new bool[n0];
            for (int j = 0; j < m; j++)
            {
                KanimBytes.Frame f = nb.Frames[j];
                if (j < n0 && SameFrame(f, slots[j].Bytes)) { used[j] = true; picks.Add((slots[j], null, false)); continue; }
                int best = -1;
                for (int pass = 0; pass < 2 && best < 0; pass++)
                    for (int dist = 1; dist < Math.Max(n0, m) + 1 && best < 0; dist++)
                        foreach (int k in new[] { j - dist, j + dist })
                            if (k >= 0 && k < n0 && (pass == 1 || !used[k]) && SameFrame(f, slots[k].Bytes)) { best = k; break; }
                if (best >= 0) { used[best] = true; picks.Add((slots[best], null, true)); continue; }
                Kanim2Frame made;
                if (m == n0) made = EditedFrame(ctx, $"{ap}.frames@{j}", slots[j].Src, slots[j].Bytes, f);
                else made = Kanim2Convert.FrameFromBytes(ctx.NewBuild, f, ctx.Names, ctx.OrderIndex, out string why) ?? FailFrame(ctx, $"{ap}.frames@{j}", why);
                if (made == null) return;
                made.Repeat = 1;
                picks.Add((null, made, true));
            }

            // Runs of consecutive picks of the same document frame become one frame; a run that is not exactly that frame's
            // original span is a reshaped copy (repeat: run length).
            var outs = new List<Out>();
            for (int j = 0; j < picks.Count;)
            {
                if (picks[j].made != null) { outs.Add(new Out { Frame = picks[j].made, Touched = true }); j++; continue; }
                Slot s = picks[j].slot;
                int start = j;
                while (j < picks.Count && picks[j].made == null && picks[j].slot.Src == s.Src) j++;
                int run = j - start;
                bool whole = run == s.Count, moved = false;
                for (int r = 0; whole && r < run; r++) whole = ReferenceEquals(picks[start + r].slot, slots[s.First + r]);
                for (int r = 0; r < run; r++) moved |= picks[start + r].moved;
                // A whole frame the edit moved keeps its text but counts as touched, so it merges with an equal
                // neighbour (the reverse of a frame moved out of a repeat restores repeat: n).
                if (whole) outs.Add(new Out { Frame = s.Src, Touched = moved });
                else
                {
                    Kanim2Frame c = CloneFrame(s.Src);
                    c.Repeat = run;
                    outs.Add(new Out { Frame = c, Touched = true });
                }
            }

            // A touched frame merges with an equal neighbour (so the reverse of a repeat split restores repeat: n).
            var merged = new List<Out>();
            foreach (Out o in outs)
            {
                Out last = merged.Count > 0 ? merged[merged.Count - 1] : null;
                if (last != null && (last.Touched || o.Touched) && FrameKey(last.Frame) == FrameKey(o.Frame))
                {
                    last.Frame = CloneFrame(last.Frame); // never the document's own frame (a moved frame is touched uncloned)
                    last.Touched = true;
                    last.Frame.Repeat = Math.Max(1, last.Frame.Repeat) + Math.Max(1, o.Frame.Repeat);
                    continue;
                }
                merged.Add(o);
            }
            ka.Frames = merged.ConvertAll(o => o.Frame);
            if (m != n0 && ka.Events.Count > 0)
                ctx.Diags.Add(new Kanim2Diagnostic { IsError = false, Line = ka.Line, Path = ap + ".events", Message = $"the bank went from {n0} to {m} frames; its events keep their frame numbers" });
        }

        private static Kanim2Frame FailFrame(Ctx ctx, string path, string why)
        {
            Err(ctx, path, why);
            return null;
        }

        private static string FrameKey(Kanim2Frame f)
        {
            int r = f.Repeat;
            f.Repeat = 1;
            string k = Kanim2Text.WriteJson(Kanim2Schema.FrameNode(f));
            f.Repeat = r;
            return k;
        }

        /// <summary>A copy of document frame <paramref name="src"/> (repeat 1) with the fields that differ between its
        /// compiled bytes <paramref name="o"/> and the edited bytes <paramref name="n"/> written.</summary>
        private static Kanim2Frame EditedFrame(Ctx ctx, string fp, Kanim2Frame src, KanimBytes.Frame o, KanimBytes.Frame n)
        {
            if (n.Elements.Count != o.Elements.Count)
                return Kanim2Convert.FrameFromBytes(ctx.NewBuild, n, ctx.Names, ctx.OrderIndex, out string why) ?? FailFrame(ctx, fp, why);
            Kanim2Frame kf = CloneFrame(src);
            kf.Repeat = 1;

            if (!Same(n.X, o.X) || !Same(n.Y, o.Y) || !Same(n.W, o.W) || !Same(n.H, o.H))
            {
                if (kf.CompatBounds != null) kf.CompatBounds = new[] { n.X, n.Y, n.W, n.H };
                else if (kf.Bounds != null && Kanim2Convert.Half(n.X, out float bx) && Kanim2Convert.Half(n.Y, out float by)
                         && Kanim2Convert.Half(n.W, out float bw) && Kanim2Convert.Half(n.H, out float bh))
                    kf.Bounds = new[] { bx, by, bw, bh };
                else
                {
                    if (!KanimBytes.FrameBounds(ctx.NewBuild, n, out float dx, out float dy, out float dw, out float dh)) dx = dy = dw = dh = 0f;
                    if (!Same(dx, n.X) || !Same(dy, n.Y) || !Same(dw, n.W) || !Same(dh, n.H))
                    {
                        kf.Bounds = null;
                        kf.CompatBounds = new[] { n.X, n.Y, n.W, n.H };
                    }
                }
            }

            // Elements: the same element at its index stays; a moved one (equal but for z-order) is the old document
            // element; otherwise the element at the index gets the changed fields.
            var els = new List<Kanim2Element>();
            var used = new bool[o.Elements.Count];
            for (int j = 0; j < n.Elements.Count; j++)
            {
                KanimBytes.Element ne = n.Elements[j];
                if (!used[j] && SameElement(ne, o.Elements[j], true)) { used[j] = true; els.Add(kf.Elements[j]); continue; }
                int k = -1;
                for (int i = 0; i < o.Elements.Count && k < 0; i++)
                    if (!used[i] && i != j && SameElement(ne, o.Elements[i], false)) k = i;
                Kanim2Element ke;
                if (k >= 0) { used[k] = true; ke = kf.Elements[k]; }
                else
                {
                    // The element at j may already stand in for a moved one: edit a copy then.
                    ke = used[j] ? CloneElement(kf.Elements[j]) : kf.Elements[j];
                    used[j] = true;
                    if (!ElementFields(ctx, $"{fp}.elements[{j}]", ke, o.Elements[j], ne)) return null;
                }
                float expect = ctx.OrderIndex ? j : 0f;
                ke.CompatOrder = Same(ne.Order, expect) ? (float?)null : ne.Order;
                els.Add(ke);
            }
            kf.Elements = els;
            return kf;
        }

        private static bool ElementFields(Ctx ctx, string ep, Kanim2Element ke, KanimBytes.Element o, KanimBytes.Element n)
        {
            if (n.Symbol != o.Symbol) ke.Symbol = Kanim2Convert.NameOf(n.Symbol, ctx.Names);
            if (n.Frame != o.Frame) ke.Frame = n.Frame == 0 ? (int?)null : n.Frame;
            int symbol = Kanim2Convert.HashOf(ke.Symbol);
            int folder = ke.Layer != null ? Kanim2Convert.HashOf(ke.Layer) : symbol;
            if (folder != n.Folder) ke.Layer = n.Folder == symbol ? null : Kanim2Convert.NameOf(n.Folder, ctx.Names);
            // A symbol swap back onto its layer's name drops the layer: the swap that wrote it (layer kept, symbol moved)
            // is undone, and the canonical text omits a layer equal to its symbol.
            else if (n.Symbol != o.Symbol && ke.Layer != null && n.Folder == symbol) ke.Layer = null;
            if (n.Flags != o.Flags) ke.CompatFlags = n.Flags == 0 ? (int?)null : n.Flags;
            if (!Same(n.R, o.R) || !Same(n.G, o.G) || !Same(n.B, o.B) || !Same(n.A, o.A))
            {
                if (ke.Tint == null && Same(n.R, 1f) && Same(n.G, 1f) && Same(n.B, 1f))
                    ke.Alpha = Same(n.A, 1f) ? (float?)null : n.A;
                else if (Same(n.R, 1f) && Same(n.G, 1f) && Same(n.B, 1f) && Same(n.A, 1f))
                    ke.Tint = null;
                else
                {
                    ke.Tint = new[] { n.R, n.G, n.B, n.A };
                    ke.Alpha = null;
                }
            }
            if (!Same(n.M00, o.M00) || !Same(n.M10, o.M10) || !Same(n.M01, o.M01) || !Same(n.M11, o.M11) || !Same(n.M02, o.M02) || !Same(n.M12, o.M12))
                return Transform(ctx, ep, ke, o, n);
            return true;
        }

        private static bool Transform(Ctx ctx, string ep, Kanim2Element ke, KanimBytes.Element o, KanimBytes.Element n)
        {
            if (!Kanim2Convert.Half(n.M02, out float tx) || !Kanim2Convert.Half(n.M12, out float ty))
            {
                Err(ctx, ep, "the new translation has no exact half (subnormal)");
                return false;
            }
            float[] pos = Bits(tx) == 0 && Bits(ty) == 0 ? null : new[] { tx, ty };
            if (ke.Transform != null)
            {
                ke.Transform = new[] { n.M00, n.M10, n.M01, n.M11, tx, ty };
                return true;
            }
            bool linearSame = Same(n.M00, o.M00) && Same(n.M10, o.M10) && Same(n.M01, o.M01) && Same(n.M11, o.M11);
            if (linearSame) { ke.Pos = pos; return true; }

            // Sugar that compiles to these bits, else transform:.
            float? rot = null;
            float[] scale;
            if (Bits(n.M10) == 0 && Bits(n.M01) == 0) scale = new[] { n.M00, n.M11 };
            else
            {
                double rad = Math.Atan2(n.M10, n.M00);
                double cos = Math.Cos(rad), sin = Math.Sin(rad);
                double sx = Math.Sqrt((double)n.M00 * n.M00 + (double)n.M10 * n.M10);
                double sy = Math.Abs(cos) >= Math.Abs(sin) ? n.M11 / cos : -n.M01 / sin;
                rot = (float)(rad * 180.0 / Math.PI);
                scale = new[] { (float)sx, (float)sy };
            }
            Sugar(rot, scale, out float m00, out float m10, out float m01, out float m11);
            if (Same(m00, n.M00) && Same(m10, n.M10) && Same(m01, n.M01) && Same(m11, n.M11))
            {
                ke.Pos = pos;
                ke.Rot = rot.HasValue && Bits(rot.Value) != 0 ? rot : null;
                ke.Scale = Same(scale[0], 1f) && Same(scale[1], 1f) ? null : scale;
                return true;
            }
            ke.Transform = new[] { n.M00, n.M10, n.M01, n.M11, tx, ty };
            ke.Pos = null;
            ke.Rot = null;
            ke.Scale = null;
            return true;
        }

        /// <summary>The linear part Kanim2Convert.Compile writes for rot / scale sugar (T . R . S), computed the same way.</summary>
        private static void Sugar(float? rotDeg, float[] scale, out float m00, out float m10, out float m01, out float m11)
        {
            double rad = (rotDeg ?? 0f) * Math.PI / 180.0;
            double sx = scale?[0] ?? 1f, sy = scale?[1] ?? 1f;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            bool noRot = !rotDeg.HasValue || rotDeg.Value == 0f;
            m00 = noRot ? (float)sx : (float)(cos * sx);
            m10 = noRot ? 0f : (float)(sin * sx);
            m01 = noRot ? 0f : (float)(-sin * sy);
            m11 = noRot ? (float)sy : (float)(cos * sy);
        }

        // ================================================================== equality and copies

        private static bool SameFrames(List<KanimBytes.Frame> a, List<KanimBytes.Frame> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (!SameFrame(a[i], b[i])) return false;
            return true;
        }

        private static bool SameFrame(KanimBytes.Frame a, KanimBytes.Frame b)
        {
            if (!Same(a.X, b.X) || !Same(a.Y, b.Y) || !Same(a.W, b.W) || !Same(a.H, b.H) || a.Elements.Count != b.Elements.Count) return false;
            for (int i = 0; i < a.Elements.Count; i++) if (!SameElement(a.Elements[i], b.Elements[i], true)) return false;
            return true;
        }

        private static bool SameElement(KanimBytes.Element a, KanimBytes.Element b, bool order) =>
            a.Symbol == b.Symbol && a.Frame == b.Frame && a.Folder == b.Folder && a.Flags == b.Flags
            && Same(a.A, b.A) && Same(a.B, b.B) && Same(a.G, b.G) && Same(a.R, b.R)
            && Same(a.M00, b.M00) && Same(a.M10, b.M10) && Same(a.M01, b.M01) && Same(a.M11, b.M11) && Same(a.M02, b.M02) && Same(a.M12, b.M12)
            && (!order || Same(a.Order, b.Order));

        private static Kanim2Frame CloneFrame(Kanim2Frame f)
        {
            var c = new Kanim2Frame { Repeat = f.Repeat, Bounds = Copy(f.Bounds), CompatBounds = Copy(f.CompatBounds), Line = f.Line };
            foreach (Kanim2Element e in f.Elements) c.Elements.Add(CloneElement(e));
            return c;
        }

        private static Kanim2Element CloneElement(Kanim2Element e) => new Kanim2Element
        {
            Symbol = e.Symbol, Frame = e.Frame, Layer = e.Layer, Transform = Copy(e.Transform), Pos = Copy(e.Pos), Rot = e.Rot,
            Scale = Copy(e.Scale), Alpha = e.Alpha, Tint = Copy(e.Tint), CompatFlags = e.CompatFlags, CompatOrder = e.CompatOrder, Line = e.Line,
        };

        private static Kanim2Anim CloneAnim(Kanim2Anim a)
        {
            var c = new Kanim2Anim { Name = a.Name, Rate = a.Rate, Drive = a.Drive, CompatRoot = a.CompatRoot, Line = a.Line };
            foreach (Kanim2Frame f in a.Frames) c.Frames.Add(CloneFrame(f));
            foreach (Kanim2Event e in a.Events)
            {
                var ce = new Kanim2Event { Frame = e.Frame, Name = e.Name, Line = e.Line };
                foreach (Kanim2Payload p in e.Payload) ce.Payload.Add(new Kanim2Payload { Key = p.Key, Text = p.Text, Quoted = p.Quoted, Line = p.Line });
                c.Events.Add(ce);
            }
            return c;
        }

        private static float[] Copy(float[] v) => v == null ? null : (float[])v.Clone();

        private static bool Same(float a, float b) => Kanim2Float.SameBits(a, b);

        private static int Bits(float v) => Kanim2Float.Bits(v);

        private static int Errors(List<Kanim2Diagnostic> d)
        {
            int n = 0;
            foreach (Kanim2Diagnostic x in d) if (x.IsError) n++;
            return n;
        }

        private static void Err(Ctx ctx, string path, string msg) =>
            ctx.Diags.Add(new Kanim2Diagnostic { IsError = true, Path = path, Message = msg });

        private static Kanim2File Fail(Ctx ctx, string path, string msg)
        {
            Err(ctx, path, msg);
            return null;
        }
    }
}
