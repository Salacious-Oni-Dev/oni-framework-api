using System;
using System.Collections.Generic;

namespace OniFramework.Kanim2
{
    /// <summary>
    /// Meaning checks for a kanim2 document, after Kanim2Schema.FromNode has checked shape
    /// and types. Errors are what would make the game draw something other than the file says, or make the file
    /// ambiguous: the parser silently drops an element whose symbol the build lacks (KGlobalAnimParser),
    /// names are case-insensitive 32-bit hashes (Klei's Hash.SDBMLower), a frame needs pixels to come
    /// from. Warnings are legal but suspicious, or parsed and not applied yet (events).
    /// </summary>
    public static class Kanim2Validator
    {
        /// <summary>Validates f. fileSize(relative path) gives a PNG's [width, height], or null when it is missing or
        /// unreadable; pass null to skip file checks. Returns true when no error was added.</summary>
        public static bool Validate(Kanim2File f, Func<string, int[]> fileSize, List<Kanim2Diagnostic> diags)
        {
            int before = Errors(diags);
            if (f == null) return false;
            if (string.IsNullOrEmpty(f.Name)) Err(diags, f.Line, "name", "empty");
            if (f.Padding.HasValue && f.Padding.Value < 0) Err(diags, f.Line, "padding", "negative");
            if (f.MaxPage.HasValue && (f.MaxPage.Value < 16 || (f.MaxPage.Value & (f.MaxPage.Value - 1)) != 0))
                Err(diags, f.Line, "max_page", $"{f.MaxPage.Value} is not a power of two of at least 16");
            if (f.MaxPage.HasValue && f.MaxPage.Value > Kanim2File.DefaultMaxPage)
                Warn(diags, f.Line, "max_page", $"{f.MaxPage.Value} above {Kanim2File.DefaultMaxPage} is UNVERIFIED on ONI's minimum spec (C34 2.5)");
            bool keep = f.Atlas == "keep";
            if (!keep && f.Pages.Count > 0) Err(diags, f.Line, "pages", "pages: belongs to atlas: keep");

            var pageSizes = new List<int[]>();
            for (int i = 0; i < f.Pages.Count; i++)
            {
                int[] sz = fileSize?.Invoke(f.Pages[i]);
                if (fileSize != null && sz == null) Err(diags, f.Line, $"pages[{i}]", $"'{f.Pages[i]}' is missing or not a PNG");
                pageSizes.Add(sz);
            }

            // Names: symbols, banks and layers are hashed lowercase; two spellings of one name, or two names with one
            // hash, are an error within a file (C34 2.4).
            var byHash = new Dictionary<int, string>();
            var symbols = new Dictionary<int, Kanim2Symbol>();
            for (int si = 0; si < f.Symbols.Count; si++)
            {
                Kanim2Symbol s = f.Symbols[si];
                string sp = $"symbols[{si}]";
                if (s.Name == null) continue;
                int h = Kanim2Convert.HashOf(s.Name);
                if (symbols.ContainsKey(h))
                {
                    Err(diags, s.Line, sp + ".name", $"'{s.Name}' repeats symbol '{symbols[h].Name}' (names are case-insensitive hashes)");
                    continue;
                }
                symbols[h] = s;
                Name(diags, byHash, s.Name, s.Line, sp + ".name");
                if (s.Frames.Count == 0) Err(diags, s.Line, sp + ".frames", "a symbol needs at least one frame");
                int num = 0;
                var covered = new List<int[]>();
                for (int fi = 0; fi < s.Frames.Count; fi++)
                {
                    Kanim2SymbolFrame fr = s.Frames[fi];
                    string fp = $"{sp}.frames[{fi}]";
                    int n = fr.Num ?? num, d = fr.Duration ?? 1;
                    if (n < 0) Err(diags, fr.Line, fp + ".num", "negative");
                    if (d < 1) Err(diags, fr.Line, fp + ".duration", "must be at least 1");
                    foreach (int[] cv in covered)
                        if (n < cv[0] + cv[1] && cv[0] < n + d)
                            Err(diags, fr.Line, fp, $"frame numbers {n}..{n + d - 1} overlap an earlier frame's {cv[0]}..{cv[0] + cv[1] - 1}");
                    covered.Add(new[] { n, d });
                    num = n + d;
                    if (fr.Pivot != null && fr.Center != null) Err(diags, fr.Line, fp, "pivot: and center: both given (one places the image)");
                    if (fr.Rect != null && (fr.Rect[2] < 0 || fr.Rect[3] < 0 || fr.Rect[0] < 0 || fr.Rect[1] < 0))
                        Err(diags, fr.Line, fp + ".rect", "negative");
                    if (fr.Size != null && (fr.Size[0] < 0 || fr.Size[1] < 0)) Warn(diags, fr.Line, fp + ".size", "negative size");
                    if (keep)
                    {
                        if (fr.Image != null || fr.Sheet != null) Err(diags, fr.Line, fp, "image: and sheet: belong to atlas: pack; atlas: keep frames give page: and rect:");
                        int page = fr.Page ?? 0;
                        if (page < 0 || page >= f.Pages.Count) Err(diags, fr.Line, fp + ".page", $"page {page} is not in pages: ({f.Pages.Count} listed)");
                        if (fr.Rect == null && (fr.Uv == null || fr.Size == null)) Err(diags, fr.Line, fp, "an atlas: keep frame needs rect: (or uv: and size:)");
                        int[] ps = page >= 0 && page < pageSizes.Count ? pageSizes[page] : null;
                        if (fr.Rect != null && ps != null && (fr.Rect[0] + fr.Rect[2] > ps[0] || fr.Rect[1] + fr.Rect[3] > ps[1]))
                            Err(diags, fr.Line, fp + ".rect", $"[{string.Join(", ", fr.Rect)}] passes the page's {ps[0]}x{ps[1]} edge");
                    }
                    else
                    {
                        if (fr.Page.HasValue || fr.Uv != null) Err(diags, fr.Line, fp, "page: and uv: belong to atlas: keep (atlas: pack places frames itself)");
                        if (fr.Image != null && fr.Sheet != null) Err(diags, fr.Line, fp, "image: and sheet: both given");
                        else if (fr.Image == null && fr.Sheet == null) Err(diags, fr.Line, fp, "an atlas: pack frame needs image: (or sheet: and rect:)");
                        else if (fr.Sheet != null && fr.Rect == null) Err(diags, fr.Line, fp, "sheet: needs rect:");
                        else if (fr.Image != null && fr.Rect != null) Err(diags, fr.Line, fp, "rect: with image: (use sheet: for a sub-rectangle)");
                        string file = fr.Image ?? fr.Sheet;
                        if (file != null && fileSize != null)
                        {
                            int[] sz = fileSize(file);
                            if (sz == null) Err(diags, fr.Line, fp, $"'{file}' is missing or not a PNG");
                            else if (fr.Rect != null && (fr.Rect[0] + fr.Rect[2] > sz[0] || fr.Rect[1] + fr.Rect[3] > sz[1]))
                                Err(diags, fr.Line, fp + ".rect", $"[{string.Join(", ", fr.Rect)}] passes the sheet's {sz[0]}x{sz[1]} edge");
                        }
                    }
                }
            }

            var banks = new Dictionary<int, string>();
            for (int ai = 0; ai < f.Anims.Count; ai++)
            {
                Kanim2Anim a = f.Anims[ai];
                string ap = $"anims[{ai}]";
                if (a.Name == null) continue;
                int h = KanimBytes.Hash(a.Name);
                if (banks.ContainsKey(h)) Err(diags, a.Line, ap + ".name", $"'{a.Name}' repeats anim '{banks[h]}' (names are case-insensitive hashes)");
                else banks[h] = a.Name;
                if (Kanim2Convert.IsHashLiteral(a.Name, out _)) Err(diags, a.Line, ap + ".name", "an anim name is stored as text, so '#int' is not allowed");
                Name(diags, byHash, a.Name, a.Line, ap + ".name");
                if (a.Rate.HasValue && !(a.Rate.Value > 0f && !float.IsInfinity(a.Rate.Value))) Err(diags, a.Line, ap + ".rate", "must be a positive frame rate");
                if (a.Drive != null && a.Drive != "sim" && a.Drive != "render") Err(diags, a.Line, ap + ".drive", $"'{a.Drive}' (sim or render)");
                if (a.Frames.Count == 0) Err(diags, a.Line, ap + ".frames", "an anim needs at least one frame");
                int total = 0;
                for (int fi = 0; fi < a.Frames.Count; fi++)
                {
                    Kanim2Frame fr = a.Frames[fi];
                    string fp = $"{ap}.frames[{fi}]";
                    if (fr.Repeat < 1) Err(diags, fr.Line, fp + ".repeat", "must be at least 1");
                    if (fr.Bounds != null && fr.CompatBounds != null) Err(diags, fr.Line, fp, "bounds: with compat.bounds (give one)");
                    total += Math.Max(1, fr.Repeat);
                    if (fr.Elements.Count > 120) Warn(diags, fr.Line, fp, $"{fr.Elements.Count} elements; a batch draws at most 120 symbols (KBatchGroupData)");
                    for (int ei = 0; ei < fr.Elements.Count; ei++)
                    {
                        Kanim2Element e = fr.Elements[ei];
                        string ep = $"{fp}.elements[{ei}]";
                        if (e.Symbol == null) continue;
                        if (!symbols.TryGetValue(Kanim2Convert.HashOf(e.Symbol), out Kanim2Symbol s))
                            Err(diags, e.Line, ep + ".symbol", $"'{e.Symbol}' is not a symbol of this file (the game would drop the element)");
                        else
                        {
                            if (!Kanim2Convert.IsHashLiteral(e.Symbol, out _) && !string.Equals(e.Symbol, s.Name, StringComparison.Ordinal))
                                Warn(diags, e.Line, ep + ".symbol", $"'{e.Symbol}' is spelled '{s.Name}' in symbols:");
                            int fnum = e.Frame ?? 0;
                            if (!HasFrame(s, fnum)) Warn(diags, e.Line, ep + ".frame", $"symbol '{s.Name}' has no frame covering number {fnum}");
                        }
                        if (e.Layer != null) Name(diags, byHash, e.Layer, e.Line, ep + ".layer");
                        if (e.Transform != null && (e.Pos != null || e.Rot.HasValue || e.Scale != null))
                            Err(diags, e.Line, ep, "transform: with pos:/rot:/scale: (give one or the other)");
                        if (e.Rot.HasValue && e.Rot.Value != 0f)
                            Warn(diags, e.Line, ep + ".rot", "rot: direction (y down) is UNVERIFIED until the K1 in-game check; transform: is exact");
                        if (e.Alpha.HasValue && e.Tint != null) Err(diags, e.Line, ep, "alpha: with tint: (tint's fourth value is the alpha)");
                        if (e.Alpha.HasValue && (e.Alpha.Value < 0f || e.Alpha.Value > 1f)) Warn(diags, e.Line, ep + ".alpha", "outside 0..1");
                        if (e.Tint != null && !(e.Tint[0] == e.Tint[1] && e.Tint[1] == e.Tint[2]))
                            Warn(diags, e.Line, ep + ".tint", "r, g and b differ; the game uses r * a only (KGlobalAnimParser)");
                    }
                }
                foreach (Kanim2Event ev in a.Events)
                {
                    if (ev.Frame < 0 || ev.Frame >= total) Err(diags, ev.Line, ap + ".events", $"frame {ev.Frame} is outside the anim's {total} frames");
                    if (a.Drive != "sim")
                        Warn(diags, ev.Line, ap + ".events", "not fired: events fire on the sim tick only (add drive: sim)");
                }
            }

            Kanim2Bindings.Validate(f, symbols, banks, diags);

            Kanim2RootCompat c = f.Compat;
            if (c != null)
            {
                if (c.BuildVersion.HasValue && c.BuildVersion != 9 && c.BuildVersion != 10)
                    Err(diags, f.Line, "compat.build_version", $"{c.BuildVersion} (9 or 10)");
                if (c.AnimHeaderCounts != null && (c.AnimHeaderCounts[0] < 0 || c.AnimHeaderCounts[1] < 0))
                    Err(diags, f.Line, "compat.anim_header_counts", "negative");
                if (c.MaxVis.HasValue && c.MaxVis.Value < 0) Err(diags, f.Line, "compat.max_vis", "negative");
            }
            return Errors(diags) == before;
        }

        private static bool HasFrame(Kanim2Symbol s, int fnum)
        {
            int num = 0;
            foreach (Kanim2SymbolFrame fr in s.Frames)
            {
                int n = fr.Num ?? num, d = fr.Duration ?? 1;
                if (n <= fnum && fnum < n + d) return true;
                num = n + d;
            }
            return false;
        }

        /// <summary>Records a name under its hash; a different name with the same hash in this file is an error.
        /// The same name spelled with other capitals is the same hash and the same name, so it passes here.</summary>
        private static void Name(List<Kanim2Diagnostic> diags, Dictionary<int, string> byHash, string name, int line, string path)
        {
            if (Kanim2Convert.IsHashLiteral(name, out int lit))
            {
                if (byHash.TryGetValue(lit, out string other) && !Kanim2Convert.IsHashLiteral(other, out _))
                    Warn(diags, line, path, $"'{name}' is the hash of '{other}', which this file also names");
                else if (!byHash.ContainsKey(lit)) byHash[lit] = name;
                return;
            }
            int h = KanimBytes.Hash(name);
            if (byHash.TryGetValue(h, out string prev))
            {
                if (!Kanim2Convert.IsHashLiteral(prev, out _) && !string.Equals(prev, name, StringComparison.OrdinalIgnoreCase))
                    Err(diags, line, path, $"'{name}' and '{prev}' have the same hash {h} (a 32-bit collision): rename one");
                return;
            }
            byHash[h] = name;
        }

        private static int Errors(List<Kanim2Diagnostic> d)
        {
            int n = 0;
            if (d != null) foreach (Kanim2Diagnostic x in d) if (x.IsError) n++;
            return n;
        }

        private static void Err(List<Kanim2Diagnostic> d, int line, string path, string msg) =>
            d?.Add(new Kanim2Diagnostic { IsError = true, Line = line, Path = path, Message = msg });

        private static void Warn(List<Kanim2Diagnostic> d, int line, string path, string msg) =>
            d?.Add(new Kanim2Diagnostic { IsError = false, Line = line, Path = path, Message = msg });
    }
}
