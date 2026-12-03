using System;
using System.Collections.Generic;

namespace OniFramework.Kanim2
{
    /// <summary>
    /// The atlas packer: turns an <c>atlas: pack</c> document into the
    /// <c>atlas: keep</c> document it stands for plus its RGBA pages, so <see cref="Kanim2Convert.Compile"/> compiles
    /// both forms with one code path. Pure C#; the caller decodes the source PNGs (Unity in game, <see cref="Kanim2Image"/>
    /// in the CLI) and turns the pages into textures or PNGs.
    ///
    /// <list type="bullet">
    /// <item>Placement: MaxRects, best short side fit, no rotation (kanim UVs carry no rotation flag), after Jukka
    /// Jylänki's public-domain algorithm (the one kanimal's MaxRectsBinPack.cs ports). Input sorted by height, then
    /// width, both descending, then by symbol name (ordinal) and frame index, so the same inputs give the same UVs.</item>
    /// <item>Dedupe: frames with the same size and RGBA bytes share one rect (compared byte by byte, not only by hash).</item>
    /// <item>Padding: <c>padding:</c> px (default 2, kanimal's) around every rect, page edges included, filled by
    /// extruding the rect's border pixels so bilinear and mip sampling never reach a neighbour.</item>
    /// <item>Pages: the smallest power-of-two page (by area, then by longer side) that holds every rect, up to
    /// <c>max_page:</c> (default 2048). What does not fit goes to the next page (<c>buildImageIdx</c> 1, 2, ...) and a
    /// warning names it, as each page takes an atlas slot (Klei's KAnimBatchManager).</item>
    /// <item>Trim: each frame's art is cropped to its alpha bbox plus a
    /// 1 px ring before dedupe and placement; the keep frame's center (and size:, when given) moves so the trimmed quad
    /// covers the same pixels the whole art did. A frame whose box is the whole art is kept exactly as written.</item>
    /// <item>Frame size: the art's pixel size unless the frame gives <c>size:</c>; pivot and centre are kept as written
    /// for an untrimmed frame; a trimmed one gets center: (its pivot is turned into the center it stands for).</item>
    /// </list>
    /// </summary>
    public static partial class Kanim2Pack
    {
        /// <summary>One packed page: its pixels and the name the keep document gives it.</summary>
        public sealed class Page
        {
            public string Name;
            /// <summary>The page's pixels; null when it was packed with pixel ops, whose caller composes
            /// the page from <see cref="Placements"/>.</summary>
            public Kanim2Image Image;
            /// <summary>The page size (equal to Image's when there is one).</summary>
            public int W, H;
            /// <summary>Where each unique frame image on this page came from
            /// and where it sits, in placement order; Image is these placements drawn and extruded on the CPU.</summary>
            public List<Placement> Placements = new List<Placement>();
        }

        /// <summary>Packs <paramref name="f"/> (atlas: pack). <paramref name="load"/> decodes a path as written in an
        /// <c>image:</c> or <c>sheet:</c> (relative to the file) and returns null with a reason when it cannot; each path
        /// is loaded once. On success <paramref name="keep"/> is a new document (the input is not changed) and
        /// <paramref name="pages"/> its pages, in page order. Errors go to <paramref name="diags"/>.</summary>
        public static bool Pack(Kanim2File f, Func<string, Kanim2Image> load, Func<string, string> loadError,
            List<Kanim2Diagnostic> diags, out Kanim2File keep, out List<Page> pages)
        {
            return Pack(f, load, loadError, diags, null, out keep, out pages);
        }

        /// <summary><see cref="Pack(Kanim2File, Func{string, Kanim2Image},
        /// Func{string, string}, List{Kanim2Diagnostic}, out Kanim2File, out List{Page})"/> with the trim box, the
        /// content hash and the byte compare asked of <paramref name="ops"/> (batched), so the loaded images may be
        /// <see cref="Kanim2Image.SizeOnly"/>; the pages then have no Image (the caller composes them from Placements).
        /// The keep document and the placements are the ones the null-ops path gives. ops null = that path.</summary>
        public static bool Pack(Kanim2File f, Func<string, Kanim2Image> load, Func<string, string> loadError,
            List<Kanim2Diagnostic> diags, IKanim2PixelOps ops, out Kanim2File keep, out List<Page> pages)
        {
            keep = null;
            pages = null;
            Collected c = ops == null ? Collect(f, load, loadError, diags) : CollectOps(f, load, loadError, diags, ops);
            if (c == null) return false;

            // 2. Deterministic order, then pages.
            Sort(c.Uniques);
            pages = new List<Page>();
            var left = new List<Item>(c.Uniques);
            while (left.Count > 0)
            {
                int pw, ph;
                List<Item> placed = PlacePage(left, c.MaxPage, out pw, out ph);
                if (placed.Count == 0)
                {
                    Err(diags, f.Line, "atlas", "packer placed nothing on a new page (internal error)");
                    return false;
                }
                int idx = pages.Count;
                Kanim2Image page = ops == null ? new Kanim2Image(pw, ph) : null;
                var where = new List<Placement>(placed.Count);
                foreach (Item it in placed)
                {
                    it.Page = idx;
                    if (page != null)
                    {
                        page.Blit(it.Art, it.X + it.Pad, it.Y + it.Pad);
                        Extrude(page, it.X + it.Pad, it.Y + it.Pad, it.Art.W, it.Art.H, it.Pad);
                    }
                    where.Add(PlacementOf(it));
                }
                pages.Add(new Page { Name = $"{f.Name}_{idx}.png", Image = page, W = pw, H = ph, Placements = where });
                var rest = new List<Item>();
                foreach (Item it in left) if (it.Page < 0) rest.Add(it);
                left = rest;
                if (left.Count > 0)
                    Warn(diags, f.Line, "atlas", $"page {idx} ({pw}x{ph}) is full; {left.Count} frame image(s) go to page {idx + 1}, " +
                        "and each page takes one of a batch's 12-16 atlas slots (KAnimBatchManager.MaxAtlasesByMaterialType)");
            }

            // 3. The keep document: the same file with page + rect per frame.
            var names = new List<string>();
            foreach (Page pg in pages) names.Add(pg.Name);
            keep = Keep(c, c.FrameItem, names, null);
            return true;
        }

        // ------------------------------------------------------------------ shared pages

        /// <summary>The atlas slots a shared group may fill: 12, the smallest
        /// MaxAtlasesByMaterialType entry that applies (Klei's KAnimBatchManager), less 4 kept for symbol-override pages
        /// a batch binds beside its group's own (Klei's KAnimBatch).</summary>
        public const int DefaultSharedPagesPerGroup = 8;

        /// <summary>One unique frame image on a page.
        /// Rows are top-down on both sides (row 0 = the top, as Kanim2Image holds them). The W x H rect at SrcX, SrcY of
        /// <see cref="Source"/> (the image the load function returned, by reference) is drawn with its corner at DstX,
        /// DstY, then its border pixels are repeated Pad px outward (edges, then the top and bottom rows with corners),
        /// which is exactly what the page's Image holds there.</summary>
        public sealed class Placement
        {
            public Kanim2Image Source;
            public int SrcX, SrcY, W, H, DstX, DstY, Pad;
        }

        private static Placement PlacementOf(Item it)
        {
            return new Placement { Source = it.Source, SrcX = it.SrcX, SrcY = it.SrcY, W = it.Art.W, H = it.Art.H, DstX = it.X + it.Pad, DstY = it.Y + it.Pad, Pad = it.Pad };
        }

        /// <summary>The size cap of a shared page: <see cref="Kanim2File.DefaultMaxPage"/>.</summary>
        public const int SharedPageMax = Kanim2File.DefaultMaxPage;

        /// <summary>One atlas: pack file handed to <see cref="PackShared"/>, with its own path loader.</summary>
        public sealed class SharedInput
        {
            public Kanim2File Doc;
            public Func<string, Kanim2Image> Load;
            public Func<string, string> LoadError;
        }

        /// <summary>One page several files share; <see cref="Group"/> numbers the batch group it belongs to.</summary>
        public sealed class SharedPage
        {
            public string Name;
            /// <summary>As <see cref="Page.Image"/>: null when packed with pixel ops.</summary>
            public Kanim2Image Image;
            /// <summary>The page size.</summary>
            public int W, H;
            /// <summary>As <see cref="Page.Placements"/>.</summary>
            public List<Placement> Placements = new List<Placement>();
            public int Group;
        }

        /// <summary>A file placed on a shared page: <see cref="Keep"/> is its keep document, whose one page (page 0, as
        /// a shared file never spans pages) is <see cref="SharedPlan.Pages"/>[<see cref="Page"/>].</summary>
        public sealed class SharedFile
        {
            public SharedInput Input;
            public Kanim2File Keep;
            public int Page;
            public int Group;
        }

        /// <summary>What <see cref="PackShared"/> made: shared pages, the files on them (in placement order) and the
        /// inputs it left to <see cref="Pack"/> on their own (in input order).</summary>
        public sealed class SharedPlan
        {
            public List<SharedPage> Pages = new List<SharedPage>();
            public List<SharedFile> Files = new List<SharedFile>();
            public List<SharedInput> Solo = new List<SharedInput>();
        }

        /// <summary>
        /// The symbols that two files of one shared group
        /// name at different indices in their own builds. Klei's by-name tint, scale and hide resolve a name through the
        /// batch group, which maps it to the first build that registered it (Klei's KBatchGroupData), while the
        /// shader picks the slot by the per-build index, so such a call on the second file
        /// writes the first file's index. One line per (group, symbol): <c>group G symbol 'x': A@3 B@4</c>, groups and
        /// names in order. Names in <paramref name="ignore"/> (compared case-insensitively, e.g. "ui", the build-menu
        /// symbol nothing hides in the world) are left out. A symbol's index is its place in the file's symbols: list
        /// (the compiled build keeps that order).
        /// </summary>
        public static List<string> IndexCollisions(SharedPlan plan, ICollection<string> ignore)
        {
            var lines = new List<string>();
            if (plan == null) return lines;
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (ignore != null) foreach (string n in ignore) skip.Add(n);
            var groups = new SortedDictionary<int, List<SharedFile>>();
            foreach (SharedFile f in plan.Files)
            {
                if (!groups.TryGetValue(f.Group, out List<SharedFile> l)) groups[f.Group] = l = new List<SharedFile>();
                l.Add(f);
            }
            foreach (KeyValuePair<int, List<SharedFile>> g in groups)
            {
                // hash -> (first spelling, [(file, index)])
                var seen = new SortedDictionary<string, List<KeyValuePair<string, int>>>(StringComparer.Ordinal);
                var spelling = new Dictionary<int, string>();
                foreach (SharedFile f in g.Value)
                {
                    List<Kanim2Symbol> syms = f.Input.Doc.Symbols;
                    for (int i = 0; i < syms.Count; i++)
                    {
                        string name = syms[i].Name;
                        if (name == null || skip.Contains(name)) continue;
                        int h = Kanim2Convert.HashOf(name);
                        if (!spelling.TryGetValue(h, out string key)) spelling[h] = key = name;
                        if (!seen.TryGetValue(key, out List<KeyValuePair<string, int>> at)) seen[key] = at = new List<KeyValuePair<string, int>>();
                        at.Add(new KeyValuePair<string, int>(f.Input.Doc.Name, i));
                    }
                }
                foreach (KeyValuePair<string, List<KeyValuePair<string, int>>> kv in seen)
                {
                    bool differ = false;
                    foreach (KeyValuePair<string, int> at in kv.Value) if (at.Value != kv.Value[0].Value) differ = true;
                    if (differ)
                        lines.Add($"group {g.Key} symbol '{kv.Key}': {string.Join(" ", kv.Value.ConvertAll(x => x.Key + "@" + x.Value))}");
                }
            }
            return lines;
        }

        /// <summary>
        /// Packs several atlas: pack files onto shared pages so they
        /// can share one batch group and draw in one call. Each file's frames are trimmed, padded, extruded and
        /// deduplicated exactly as <see cref="Pack"/> does (identical frame images are also shared across files on the
        /// same page), and a file is never split: all of its frames land on ONE page, because symbol overrides and the
        /// UI icon read only a build's page 0 (Klei's SymbolOverrideController and Def).
        /// <list type="bullet">
        /// <item>Order: files by name (ordinal), then input order; each goes on the current page while the page's
        /// frame images (in Pack's deterministic order) still fit a <see cref="SharedPageMax"/> page, else it opens the
        /// next page. A page then shrinks to the smallest power-of-two size that holds it, as in Pack.</item>
        /// <item>Groups: consecutive pages, <paramref name="pagesPerGroup"/> to a group.</item>
        /// <item>Left solo (returned in <see cref="SharedPlan.Solo"/> for Pack, which reports their errors once):
        /// files that are not atlas: pack, carry override: true (they replace a stock kanim in its own group), have
        /// max_page below <see cref="SharedPageMax"/>, fail to load or validate, or need more than one page.</item>
        /// </list>
        /// The rect under every frame on a shared page holds the same RGBA as the same frame's rect from Pack, with the
        /// same size, center, size: and pivot.
        /// </summary>
        public static SharedPlan PackShared(IList<SharedInput> inputs, int pagesPerGroup, List<Kanim2Diagnostic> diags)
        {
            return PackShared(inputs, pagesPerGroup, diags, null);
        }

        /// <summary><see cref="PackShared(IList{SharedInput}, int, List{Kanim2Diagnostic})"/> with the pixel
        /// questions asked of <paramref name="ops"/>, as <see cref="Pack(Kanim2File, Func{string, Kanim2Image},
        /// Func{string, string}, List{Kanim2Diagnostic}, IKanim2PixelOps, out Kanim2File, out List{Page})"/>; the shared
        /// pages then have no Image. ops null = that path.</summary>
        public static SharedPlan PackShared(IList<SharedInput> inputs, int pagesPerGroup, List<Kanim2Diagnostic> diags, IKanim2PixelOps ops)
        {
            var plan = new SharedPlan();
            if (pagesPerGroup < 1) pagesPerGroup = 1;
            var order = new List<int>();
            for (int i = 0; i < inputs.Count; i++) order.Add(i);
            order.Sort((a, b) =>
            {
                int c = string.CompareOrdinal(inputs[a].Doc?.Name ?? "", inputs[b].Doc?.Name ?? "");
                return c != 0 ? c : a.CompareTo(b);
            });
            var solo = new bool[inputs.Count];
            var collected = new Collected[inputs.Count];
            foreach (int i in order)
            {
                Kanim2File f = inputs[i].Doc;
                if (f == null || f.Atlas != "pack" || f.Override || (f.MaxPage ?? Kanim2File.DefaultMaxPage) < SharedPageMax) { solo[i] = true; continue; }
                // A file that does not collect cleanly goes solo; Pack reports its errors (this attempt's are dropped).
                Collected c = ops == null
                    ? Collect(f, inputs[i].Load, inputs[i].LoadError, new List<Kanim2Diagnostic>())
                    : CollectOps(f, inputs[i].Load, inputs[i].LoadError, new List<Kanim2Diagnostic>(), ops);
                if (c == null || !FitsOne(c.Uniques, SharedPageMax)) { solo[i] = true; continue; }
                c.FileName = f.Name ?? "";
                foreach (Item it in c.Uniques) it.FileName = c.FileName;
                collected[i] = c;
            }

            // Fill pages in order.
            var pageItems = new List<Item>();
            var pageHash = new Dictionary<ulong, List<Item>>();
            var members = new List<KeyValuePair<int, Item[][]>>();
            foreach (int i in order)
            {
                Collected c = collected[i];
                if (c == null) continue;
                Item[][] mapped;
                List<Item> fresh;
                MapOnto(c, pageHash, ops, out mapped, out fresh);
                var trial = new List<Item>(pageItems);
                trial.AddRange(fresh);
                if (pageItems.Count > 0 && !FitsOne(trial, SharedPageMax))
                {
                    if (!ClosePage(plan, inputs, collected, pageItems, members, pagesPerGroup, diags, ops)) return FailAll(plan, inputs);
                    pageItems = new List<Item>();
                    pageHash = new Dictionary<ulong, List<Item>>();
                    members = new List<KeyValuePair<int, Item[][]>>();
                    MapOnto(c, pageHash, ops, out mapped, out fresh);
                    trial = new List<Item>(fresh);
                }
                foreach (Item it in fresh)
                {
                    if (!pageHash.TryGetValue(it.Hash, out List<Item> same)) pageHash[it.Hash] = same = new List<Item>();
                    same.Add(it);
                }
                pageItems = trial;
                members.Add(new KeyValuePair<int, Item[][]>(i, mapped));
            }
            if (pageItems.Count > 0 && !ClosePage(plan, inputs, collected, pageItems, members, pagesPerGroup, diags, ops)) return FailAll(plan, inputs);
            for (int i = 0; i < inputs.Count; i++) if (solo[i]) plan.Solo.Add(inputs[i]);
            return plan;
        }

        /// <summary>An internal packer failure: nothing is shared, every input goes back to Pack.</summary>
        private static SharedPlan FailAll(SharedPlan plan, IList<SharedInput> inputs)
        {
            plan.Pages.Clear();
            plan.Files.Clear();
            plan.Solo.Clear();
            foreach (SharedInput s in inputs) plan.Solo.Add(s);
            return plan;
        }

        /// <summary>Maps the file's frame images onto the page's: an image already there (same padding, size and
        /// bytes) is reused, the rest come back in <paramref name="fresh"/> as copies owned by this page.</summary>
        private static void MapOnto(Collected c, Dictionary<ulong, List<Item>> pageHash, IKanim2PixelOps ops, out Item[][] mapped, out List<Item> fresh)
        {
            var own = new Dictionary<Item, Item>();
            fresh = new List<Item>();
            // With ops, every (unique, page item) candidate pair of equal hash, padding and size is compared
            // in one Same call; the first candidate (in the page's order) that matches is taken, as below.
            Dictionary<Item, Item> opsFound = null;
            if (ops != null)
            {
                opsFound = new Dictionary<Item, Item>();
                var a = new List<Kanim2Region>();
                var b = new List<Kanim2Region>();
                var pairs = new List<KeyValuePair<Item, Item>>();
                foreach (Item u in c.Uniques)
                {
                    if (!pageHash.TryGetValue(u.Hash, out List<Item> cands)) continue;
                    foreach (Item it in cands)
                    {
                        if (it.Pad != u.Pad || it.Art.W != u.Art.W || it.Art.H != u.Art.H) continue;
                        a.Add(RegionOf(u));
                        b.Add(RegionOf(it));
                        pairs.Add(new KeyValuePair<Item, Item>(u, it));
                    }
                }
                if (pairs.Count > 0)
                {
                    bool[] eq = ops.Same(a, b);
                    for (int k = 0; k < pairs.Count; k++)
                    {
                        if (eq[k] && !opsFound.ContainsKey(pairs[k].Key)) opsFound[pairs[k].Key] = pairs[k].Value;
                    }
                }
            }
            foreach (Item u in c.Uniques)
            {
                Item found = null;
                if (opsFound != null) opsFound.TryGetValue(u, out found);
                else if (pageHash.TryGetValue(u.Hash, out List<Item> same))
                {
                    foreach (Item it in same)
                    {
                        if (it.Pad == u.Pad && it.Art.W == u.Art.W && it.Art.H == u.Art.H && Equal(it.Art.Rgba, u.Art.Rgba)) { found = it; break; }
                    }
                }
                if (found == null)
                {
                    found = new Item { Art = u.Art, Source = u.Source, SrcX = u.SrcX, SrcY = u.SrcY, SymbolName = u.SymbolName, FrameIndex = u.FrameIndex, FileName = u.FileName, W = u.W, H = u.H, Pad = u.Pad, Hash = u.Hash };
                    fresh.Add(found);
                }
                own[u] = found;
            }
            mapped = new Item[c.FrameItem.Length][];
            for (int si = 0; si < c.FrameItem.Length; si++)
            {
                mapped[si] = new Item[c.FrameItem[si].Length];
                for (int fi = 0; fi < c.FrameItem[si].Length; fi++) mapped[si][fi] = own[c.FrameItem[si][fi]];
            }
        }

        /// <summary>Places, draws and names the page, and writes each member's keep document onto it.</summary>
        private static bool ClosePage(SharedPlan plan, IList<SharedInput> inputs, Collected[] collected, List<Item> items,
            List<KeyValuePair<int, Item[][]>> members, int pagesPerGroup, List<Kanim2Diagnostic> diags, IKanim2PixelOps ops)
        {
            Sort(items);
            List<Item> placed = PlacePage(items, SharedPageMax, out int pw, out int ph);
            if (placed.Count != items.Count)
            {
                Err(diags, 0, "atlas", $"shared page {plan.Pages.Count} placed {placed.Count} of {items.Count} frame images (internal error); every file is packed on its own");
                return false;
            }
            int idx = plan.Pages.Count, group = idx / pagesPerGroup;
            Kanim2Image page = ops == null ? new Kanim2Image(pw, ph) : null;
            var where = new List<Placement>(placed.Count);
            foreach (Item it in placed)
            {
                if (page != null)
                {
                    page.Blit(it.Art, it.X + it.Pad, it.Y + it.Pad);
                    Extrude(page, it.X + it.Pad, it.Y + it.Pad, it.Art.W, it.Art.H, it.Pad);
                }
                where.Add(PlacementOf(it));
            }
            string name = $"kanim2_shared_{idx}.png";
            plan.Pages.Add(new SharedPage { Name = name, Image = page, W = pw, H = ph, Group = group, Placements = where });
            foreach (KeyValuePair<int, Item[][]> m in members)
            {
                plan.Files.Add(new SharedFile { Input = inputs[m.Key], Keep = Keep(collected[m.Key], m.Value, new List<string> { name }, 0), Page = idx, Group = group });
            }
            return true;
        }

        /// <summary>True when every item fits one maxPage x maxPage MaxRects bin in Pack's order; PlacePage then finds
        /// a page for them all, as it tries that size last with the same order.</summary>
        private static bool FitsOne(List<Item> items, int maxPage)
        {
            var sorted = new List<Item>(items);
            Sort(sorted);
            var bin = new MaxRects(maxPage, maxPage);
            foreach (Item it in sorted) if (!bin.Insert(it.W, it.H, out _, out _)) return false;
            return true;
        }

        // ------------------------------------------------------------------ shared stages

        private sealed class Collected
        {
            public Kanim2File F;
            public int Pad, MaxPage;
            public string FileName = "";
            public List<Item> Uniques;
            public Item[][] FrameItem;
            public float[][][] FrameShift;   // per frame: center x, y and size w, h (or NaN) after the trim
        }

        /// <summary>Stage 1: every frame's pixels, trimmed and deduplicated; null on any error (in diags).</summary>
        private static Collected Collect(Kanim2File f, Func<string, Kanim2Image> load, Func<string, string> loadError, List<Kanim2Diagnostic> diags)
        {
            if (f.Atlas != "pack")
            {
                Err(diags, f.Line, "atlas", "Kanim2Pack takes atlas: pack files");
                return null;
            }
            int pad = f.Padding ?? Kanim2File.DefaultPadding;
            int maxPage = f.MaxPage ?? Kanim2File.DefaultMaxPage;
            if (pad < 0 || pad > 64) { Err(diags, f.Line, "padding", $"padding {pad} is out of range 0-64"); return null; }
            if (maxPage < 16 || maxPage > 8192 || (maxPage & (maxPage - 1)) != 0)
            {
                Err(diags, f.Line, "max_page", $"max_page {maxPage} must be a power of two from 16 to 8192");
                return null;
            }

            var cache = new Dictionary<string, Kanim2Image>(StringComparer.Ordinal);
            var uniques = new List<Item>();
            var byHash = new Dictionary<ulong, List<Item>>();
            var frameItem = new Item[f.Symbols.Count][];
            var frameShift = new float[f.Symbols.Count][][];
            bool ok = true;
            for (int si = 0; si < f.Symbols.Count; si++)
            {
                Kanim2Symbol s = f.Symbols[si];
                frameItem[si] = new Item[s.Frames.Count];
                frameShift[si] = new float[s.Frames.Count][];
                for (int fi = 0; fi < s.Frames.Count; fi++)
                {
                    Kanim2SymbolFrame kf = s.Frames[fi];
                    string fp = $"symbols[{si}].frames[{fi}]";
                    string src = kf.Image ?? kf.Sheet;
                    if (src == null) { Err(diags, kf.Line, fp, "an atlas: pack frame needs image: or sheet: + rect:"); ok = false; continue; }
                    if (!cache.TryGetValue(src, out Kanim2Image img))
                    {
                        img = load(src);
                        cache[src] = img;
                        if (img == null) Err(diags, kf.Line, fp, $"{src} cannot be loaded: {loadError?.Invoke(src) ?? "unknown reason"}");
                    }
                    if (img == null) { ok = false; continue; }
                    Kanim2Image art = img;
                    int ox = 0, oy = 0;
                    if (kf.Sheet != null)
                    {
                        int[] r = kf.Rect;
                        if (r == null || r.Length != 4) { Err(diags, kf.Line, fp, "sheet: needs rect: [x, y, w, h]"); ok = false; continue; }
                        if (r[2] <= 0 || r[3] <= 0 || r[0] < 0 || r[1] < 0 || r[0] + r[2] > img.W || r[1] + r[3] > img.H)
                        {
                            Err(diags, kf.Line, fp, $"rect [{r[0]}, {r[1]}, {r[2]}, {r[3]}] is outside {src} ({img.W}x{img.H})");
                            ok = false;
                            continue;
                        }
                        art = img.Crop(r[0], r[1], r[2], r[3]);
                        ox = r[0];
                        oy = r[1];
                    }
                    // The alpha bbox + 1 px ring, clamped to the art; null when that is the whole art.
                    int[] box = TrimBox(art);
                    frameShift[si][fi] = box == null ? null : Shift(kf, art, box);
                    if (box != null) { art = art.Crop(box[0], box[1], box[2], box[3]); ox += box[0]; oy += box[1]; }
                    if (art.W + 2 * pad > maxPage || art.H + 2 * pad > maxPage)
                    {
                        Err(diags, kf.Line, fp, $"{art.W}x{art.H} px plus padding {pad} does not fit a {maxPage} page");
                        ok = false;
                        continue;
                    }
                    ulong h = Fnv(art);
                    Item found = null;
                    if (byHash.TryGetValue(h, out List<Item> same))
                    {
                        foreach (Item it in same)
                        {
                            if (it.Art.W == art.W && it.Art.H == art.H && Equal(it.Art.Rgba, art.Rgba)) { found = it; break; }
                        }
                    }
                    else
                    {
                        same = new List<Item>();
                        byHash[h] = same;
                    }
                    if (found == null)
                    {
                        found = new Item { Art = art, Source = img, SrcX = ox, SrcY = oy, SymbolName = s.Name ?? "", FrameIndex = fi, W = art.W + 2 * pad, H = art.H + 2 * pad, Pad = pad, Hash = h };
                        same.Add(found);
                        uniques.Add(found);
                    }
                    frameItem[si][fi] = found;
                }
            }
            if (!ok) return null;
            return new Collected { F = f, Pad = pad, MaxPage = maxPage, Uniques = uniques, FrameItem = frameItem, FrameShift = frameShift };
        }

        /// <summary><see cref="Collect"/> with the pixel questions batched on
        /// <paramref name="ops"/>: every frame's region first (Collect's checks), one Bounds call, one Hashes call on the
        /// trimmed regions, then exact dedupe in rounds of one Same call each. The result (uniques in first-seen order,
        /// the frame map, the shifts, the diagnostics in frame order) is Collect's; only Item.Hash differs (PixelHash, not
        /// Fnv), and Item.Art is <see cref="Kanim2Image.SizeOnly"/> (its size; the pixels stay in Source).</summary>
        private static Collected CollectOps(Kanim2File f, Func<string, Kanim2Image> load, Func<string, string> loadError, List<Kanim2Diagnostic> diags, IKanim2PixelOps ops)
        {
            if (f.Atlas != "pack")
            {
                Err(diags, f.Line, "atlas", "Kanim2Pack takes atlas: pack files");
                return null;
            }
            int pad = f.Padding ?? Kanim2File.DefaultPadding;
            int maxPage = f.MaxPage ?? Kanim2File.DefaultMaxPage;
            if (pad < 0 || pad > 64) { Err(diags, f.Line, "padding", $"padding {pad} is out of range 0-64"); return null; }
            if (maxPage < 16 || maxPage > 8192 || (maxPage & (maxPage - 1)) != 0)
            {
                Err(diags, f.Line, "max_page", $"max_page {maxPage} must be a power of two from 16 to 8192");
                return null;
            }

            // 1. Every frame's region, with Collect's checks; diagnostics kept per frame so they come out in frame order.
            var cache = new Dictionary<string, Kanim2Image>(StringComparer.Ordinal);
            var frames = new List<OpsFrame>();
            var frameItem = new Item[f.Symbols.Count][];
            var frameShift = new float[f.Symbols.Count][][];
            bool ok = true;
            for (int si = 0; si < f.Symbols.Count; si++)
            {
                Kanim2Symbol s = f.Symbols[si];
                frameItem[si] = new Item[s.Frames.Count];
                frameShift[si] = new float[s.Frames.Count][];
                for (int fi = 0; fi < s.Frames.Count; fi++)
                {
                    Kanim2SymbolFrame kf = s.Frames[fi];
                    var fr = new OpsFrame { Si = si, Fi = fi, Kf = kf, Path = $"symbols[{si}].frames[{fi}]", Diags = new List<Kanim2Diagnostic>(), SymbolName = s.Name ?? "" };
                    frames.Add(fr);
                    string src = kf.Image ?? kf.Sheet;
                    if (src == null) { Err(fr.Diags, kf.Line, fr.Path, "an atlas: pack frame needs image: or sheet: + rect:"); ok = false; continue; }
                    if (!cache.TryGetValue(src, out Kanim2Image img))
                    {
                        img = load(src);
                        cache[src] = img;
                        if (img == null) Err(fr.Diags, kf.Line, fr.Path, $"{src} cannot be loaded: {loadError?.Invoke(src) ?? "unknown reason"}");
                    }
                    if (img == null) { ok = false; continue; }
                    var reg = new Kanim2Region(img, 0, 0, img.W, img.H);
                    if (kf.Sheet != null)
                    {
                        int[] r = kf.Rect;
                        if (r == null || r.Length != 4) { Err(fr.Diags, kf.Line, fr.Path, "sheet: needs rect: [x, y, w, h]"); ok = false; continue; }
                        if (r[2] <= 0 || r[3] <= 0 || r[0] < 0 || r[1] < 0 || r[0] + r[2] > img.W || r[1] + r[3] > img.H)
                        {
                            Err(fr.Diags, kf.Line, fr.Path, $"rect [{r[0]}, {r[1]}, {r[2]}, {r[3]}] is outside {src} ({img.W}x{img.H})");
                            ok = false;
                            continue;
                        }
                        reg = new Kanim2Region(img, r[0], r[1], r[2], r[3]);
                    }
                    fr.Region = reg;
                    fr.Live = true;
                }
            }

            // 2. Trim boxes (one Bounds call), then the fit check, as Collect does after its trim.
            var live = new List<OpsFrame>();
            foreach (OpsFrame fr in frames) if (fr.Live) live.Add(fr);
            if (live.Count > 0)
            {
                var regions = new List<Kanim2Region>(live.Count);
                foreach (OpsFrame fr in live) regions.Add(fr.Region);
                int[] b = ops.Bounds(regions);
                for (int k = 0; k < live.Count; k++)
                {
                    OpsFrame fr = live[k];
                    Kanim2Region art = fr.Region;
                    int[] box = BoxOf(b[k * 4], b[k * 4 + 1], b[k * 4 + 2], b[k * 4 + 3], art.W, art.H);
                    frameShift[fr.Si][fr.Fi] = box == null ? null : Shift(fr.Kf, Kanim2Image.SizeOnly(art.W, art.H), box);
                    if (box != null) art = new Kanim2Region(art.Source, art.X + box[0], art.Y + box[1], box[2], box[3]);
                    fr.Region = art;
                    if (art.W + 2 * pad > maxPage || art.H + 2 * pad > maxPage)
                    {
                        Err(fr.Diags, fr.Kf.Line, fr.Path, $"{art.W}x{art.H} px plus padding {pad} does not fit a {maxPage} page");
                        ok = false;
                        fr.Live = false;
                    }
                }
            }
            foreach (OpsFrame fr in frames) diags.AddRange(fr.Diags);
            if (!ok) return null;

            // 3. Hashes (one call), then exact dedupe: a frame's representative is the earliest frame of its (hash, W, H)
            // group with the same bytes, found in rounds (each round compares every unresolved frame of every group with
            // that group's earliest unresolved frame, in one Same call).
            var hashRegions = new List<Kanim2Region>(frames.Count);
            foreach (OpsFrame fr in frames) hashRegions.Add(fr.Region);
            ulong[] hashes = frames.Count > 0 ? ops.Hashes(hashRegions) : new ulong[0];
            var groups = new Dictionary<ulong, List<List<int>>>();
            var pending = new List<List<int>>();
            for (int k = 0; k < frames.Count; k++)
            {
                frames[k].Hash = hashes[k];
                if (!groups.TryGetValue(hashes[k], out List<List<int>> bySize)) groups[hashes[k]] = bySize = new List<List<int>>();
                List<int> g = null;
                foreach (List<int> cand in bySize)
                {
                    Kanim2Region r0 = frames[cand[0]].Region;
                    if (r0.W == frames[k].Region.W && r0.H == frames[k].Region.H) { g = cand; break; }
                }
                if (g == null) { g = new List<int>(); bySize.Add(g); pending.Add(g); }
                g.Add(k);
            }
            var rep = new int[frames.Count];
            while (pending.Count > 0)
            {
                var a = new List<Kanim2Region>();
                var b = new List<Kanim2Region>();
                var who = new List<int>();
                foreach (List<int> g in pending)
                {
                    rep[g[0]] = g[0];
                    for (int j = 1; j < g.Count; j++)
                    {
                        a.Add(frames[g[0]].Region);
                        b.Add(frames[g[j]].Region);
                        who.Add(g[j]);
                    }
                }
                if (who.Count == 0) break;
                bool[] eq = ops.Same(a, b);
                var next = new List<List<int>>();
                int w = 0;
                foreach (List<int> g in pending)
                {
                    var rest = new List<int>();
                    for (int j = 1; j < g.Count; j++, w++)
                    {
                        if (eq[w]) rep[g[j]] = g[0];
                        else rest.Add(g[j]);
                    }
                    if (rest.Count > 0) next.Add(rest);
                }
                pending = next;
            }

            // 4. Items in first-seen order, as Collect appends them.
            var uniques = new List<Item>();
            var itemOf = new Item[frames.Count];
            for (int k = 0; k < frames.Count; k++)
            {
                OpsFrame fr = frames[k];
                if (rep[k] == k)
                {
                    Kanim2Region art = fr.Region;
                    itemOf[k] = new Item { Art = Kanim2Image.SizeOnly(art.W, art.H), Source = art.Source, SrcX = art.X, SrcY = art.Y, SymbolName = fr.SymbolName, FrameIndex = fr.Fi, W = art.W + 2 * pad, H = art.H + 2 * pad, Pad = pad, Hash = fr.Hash };
                    uniques.Add(itemOf[k]);
                }
                frameItem[fr.Si][fr.Fi] = itemOf[rep[k]];
            }
            return new Collected { F = f, Pad = pad, MaxPage = maxPage, Uniques = uniques, FrameItem = frameItem, FrameShift = frameShift };
        }

        private sealed class OpsFrame
        {
            public int Si, Fi;
            public Kanim2SymbolFrame Kf;
            public string Path, SymbolName;
            public List<Kanim2Diagnostic> Diags;
            public Kanim2Region Region;
            public bool Live;
            public ulong Hash;
        }

        /// <summary><see cref="TrimBox"/>'s rules on an alpha bbox the pixel ops measured (x1 &lt; 0 = all transparent).</summary>
        private static int[] BoxOf(int x0, int y0, int x1, int y1, int w, int h)
        {
            if (x1 < 0) return w == 1 && h == 1 ? null : new[] { 0, 0, 1, 1 };
            x0 = Math.Max(0, x0 - 1);
            y0 = Math.Max(0, y0 - 1);
            x1 = Math.Min(w - 1, x1 + 1);
            y1 = Math.Min(h - 1, y1 + 1);
            if (x0 == 0 && y0 == 0 && x1 == w - 1 && y1 == h - 1) return null;
            return new[] { x0, y0, x1 - x0 + 1, y1 - y0 + 1 };
        }

        private static Kanim2Region RegionOf(Item it) => new Kanim2Region(it.Source, it.SrcX, it.SrcY, it.Art.W, it.Art.H);

        /// <summary>Pack's deterministic order: height, then width, both descending, then file, symbol name (ordinal)
        /// and frame index.</summary>
        private static void Sort(List<Item> items)
        {
            items.Sort((a, b) =>
            {
                int c = b.H.CompareTo(a.H);
                if (c != 0) return c;
                c = b.W.CompareTo(a.W);
                if (c != 0) return c;
                c = string.CompareOrdinal(a.FileName, b.FileName);
                if (c != 0) return c;
                c = string.CompareOrdinal(a.SymbolName, b.SymbolName);
                return c != 0 ? c : a.FrameIndex.CompareTo(b.FrameIndex);
            });
        }

        /// <summary>Stage 3: the keep document, the same file with page + rect per frame (page = the item's page, or
        /// <paramref name="forcePage"/>).</summary>
        private static Kanim2File Keep(Collected c, Item[][] frameItem, List<string> pageNames, int? forcePage)
        {
            Kanim2File keep = Clone(c.F);
            keep.Atlas = "keep";
            keep.Pages = new List<string>(pageNames);
            for (int si = 0; si < keep.Symbols.Count; si++)
            {
                for (int fi = 0; fi < keep.Symbols[si].Frames.Count; fi++)
                {
                    Kanim2SymbolFrame kf = keep.Symbols[si].Frames[fi];
                    Item it = frameItem[si][fi];
                    kf.Image = null;
                    kf.Sheet = null;
                    kf.Uv = null;
                    kf.Page = forcePage ?? it.Page;
                    kf.Rect = new[] { it.X + it.Pad, it.Y + it.Pad, it.Art.W, it.Art.H };
                    float[] sh = c.FrameShift[si][fi];
                    if (sh != null)
                    {
                        kf.Pivot = null;
                        kf.Center = new[] { sh[0], sh[1] };
                        kf.Size = float.IsNaN(sh[2]) ? null : new[] { sh[2], sh[3] };
                    }
                }
            }
            return keep;
        }

        /// <summary>The alpha bbox (alpha > 0) of <paramref name="art"/> grown by 1 px on every side and clamped to it,
        /// as x, y, w, h; 1x1 at 0, 0 when every pixel is transparent; null when the box is the whole art (the frame is
        /// left exactly as written). The 1 px ring holds the pixels bilinear sampling of the untrimmed quad reads at
        /// the bbox edge, so the drawn result is unchanged (pages carry no mips, Kanim2Loader 7f6f855).</summary>
        /// <summary>Where the packed art of frame
        /// <paramref name="frameIndex"/> of the symbol whose <see cref="Kanim2Convert.HashOf"/> is
        /// <paramref name="symbolHash"/> comes from in an <c>atlas: pack</c> file, so an editor can save paint on a
        /// composed page back into the frame image. <paramref name="image"/> is the frame's image: (or sheet:) as written,
        /// relative to the kanim2 file; <paramref name="rect"/> is [x, y, w, h], top-down px in that image, of the region
        /// the packer placed: the sheet: rect: and then the alpha trim (<see cref="TrimBox"/>), exactly as Collect cuts
        /// it, so page texel (DstX + i, DstY + j) of the frame's placement is image texel (x + i, y + j). Null on success,
        /// else why. <paramref name="load"/> decodes an image (relative path) as Pack's does.</summary>
        public static string FrameSource(Kanim2File f, int symbolHash, int frameIndex, Func<string, Kanim2Image> load,
            out string image, out int[] rect)
        {
            image = null;
            rect = null;
            if (f == null) return "no kanim2 document";
            if (f.Atlas != "pack") return "not an atlas: pack file";
            Kanim2Symbol s = null;
            foreach (Kanim2Symbol c in f.Symbols)
            {
                if (Kanim2Convert.HashOf(c.Name) == symbolHash) { s = c; break; }
            }
            if (s == null) return $"no symbol with hash {symbolHash}";
            if (frameIndex < 0 || frameIndex >= s.Frames.Count) return $"symbol {s.Name} has no frame {frameIndex} ({s.Frames.Count} frames)";
            Kanim2SymbolFrame kf = s.Frames[frameIndex];
            string src = kf.Image ?? kf.Sheet;
            if (src == null) return $"symbol {s.Name} frame {frameIndex} has no image: or sheet:";
            Kanim2Image art = load?.Invoke(src);
            if (art == null) return src + " cannot be loaded";
            int ox = 0, oy = 0;
            if (kf.Sheet != null)
            {
                int[] r = kf.Rect;
                if (r == null || r.Length != 4 || r[2] <= 0 || r[3] <= 0 || r[0] < 0 || r[1] < 0 || r[0] + r[2] > art.W || r[1] + r[3] > art.H)
                    return $"symbol {s.Name} frame {frameIndex}: sheet: rect: is missing or outside {src}";
                art = art.Crop(r[0], r[1], r[2], r[3]);
                ox = r[0];
                oy = r[1];
            }
            int[] box = TrimBox(art);
            image = src;
            rect = box == null ? new[] { ox, oy, art.W, art.H } : new[] { ox + box[0], oy + box[1], box[2], box[3] };
            return null;
        }

        private static int[] TrimBox(Kanim2Image art)
        {
            int x0 = art.W, y0 = art.H, x1 = -1, y1 = -1;
            byte[] px = art.Rgba;
            for (int y = 0; y < art.H; y++)
            {
                int row = y * art.W * 4;
                for (int x = 0; x < art.W; x++)
                {
                    if (px[row + x * 4 + 3] == 0) continue;
                    if (x < x0) x0 = x;
                    if (x > x1) x1 = x;
                    if (y < y0) y0 = y;
                    if (y > y1) y1 = y;
                }
            }
            if (x1 < 0) return art.W == 1 && art.H == 1 ? null : new[] { 0, 0, 1, 1 };
            x0 = Math.Max(0, x0 - 1);
            y0 = Math.Max(0, y0 - 1);
            x1 = Math.Min(art.W - 1, x1 + 1);
            y1 = Math.Min(art.H - 1, y1 + 1);
            if (x0 == 0 && y0 == 0 && x1 == art.W - 1 && y1 == art.H - 1) return null;
            return new[] { x0, y0, x1 - x0 + 1, y1 - y0 + 1 };
        }

        /// <summary>The trimmed frame's center (px) and size (px, NaN when the frame gave no size:): the written quad
        /// (size: or the art's size; center: or the pivot's center, as Kanim2Convert reads them) moved so the box sits
        /// where it sat in the untrimmed quad. Build space is y down (Klei's KGlobalAnimParser: bboxMin pairs with
        /// the rect's top row), the same as the art's rows.</summary>
        private static float[] Shift(Kanim2SymbolFrame kf, Kanim2Image art, int[] box)
        {
            double w0 = kf.Size != null ? kf.Size[0] : art.W, h0 = kf.Size != null ? kf.Size[1] : art.H;
            double cx, cy;
            if (kf.Center != null) { cx = kf.Center[0]; cy = kf.Center[1]; }
            else if (kf.Pivot != null)
            {
                // The compiler's own float arithmetic, in kanim units, halved back to px.
                cx = (-(kf.Pivot[0] - 0.5f) * (float)(w0 * 2)) * 0.5;
                cy = ((kf.Pivot[1] - 0.5f) * (float)(h0 * 2)) * 0.5;
            }
            else { cx = 0; cy = 0; }
            double sx = w0 / art.W, sy = h0 / art.H;
            float ncx = (float)(cx + (box[0] + box[2] * 0.5 - art.W * 0.5) * sx);
            float ncy = (float)(cy + (box[1] + box[3] * 0.5 - art.H * 0.5) * sy);
            return kf.Size != null
                ? new[] { ncx, ncy, (float)(box[2] * sx), (float)(box[3] * sy) }
                : new[] { ncx, ncy, float.NaN, float.NaN };
        }

        /// <summary>Packs as many of <paramref name="items"/> (in order) as fit one page; sets X, Y and returns them.
        /// Tries every power-of-two size up to maxPage, smallest area first, and takes the first that holds them all;
        /// if none does, fills a maxPage x maxPage page in order.</summary>
        private static List<Item> PlacePage(List<Item> items, int maxPage, out int pw, out int ph)
        {
            long area = 0;
            int needW = 0, needH = 0;
            foreach (Item it in items)
            {
                area += (long)it.W * it.H;
                needW = Math.Max(needW, it.W);
                needH = Math.Max(needH, it.H);
            }
            var sizes = new List<int[]>();
            for (int w = 16; w <= maxPage; w <<= 1)
                for (int h = 16; h <= maxPage; h <<= 1)
                    if (w >= needW && h >= needH && (long)w * h >= area) sizes.Add(new[] { w, h });
            sizes.Sort((a, b) =>
            {
                int c = ((long)a[0] * a[1]).CompareTo((long)b[0] * b[1]);
                if (c != 0) return c;
                c = Math.Max(a[0], a[1]).CompareTo(Math.Max(b[0], b[1]));
                return c != 0 ? c : b[0].CompareTo(a[0]);   // equal shape: wider first
            });
            foreach (int[] sz in sizes)
            {
                var bin = new MaxRects(sz[0], sz[1]);
                var pos = new int[items.Count * 2];
                bool all = true;
                for (int i = 0; i < items.Count; i++)
                {
                    if (!bin.Insert(items[i].W, items[i].H, out pos[2 * i], out pos[2 * i + 1])) { all = false; break; }
                }
                if (!all) continue;
                for (int i = 0; i < items.Count; i++) { items[i].X = pos[2 * i]; items[i].Y = pos[2 * i + 1]; items[i].Page = -1; }
                pw = sz[0];
                ph = sz[1];
                return new List<Item>(items);
            }
            var full = new MaxRects(maxPage, maxPage);
            var placed = new List<Item>();
            foreach (Item it in items)
            {
                if (full.Insert(it.W, it.H, out int x, out int y)) { it.X = x; it.Y = y; placed.Add(it); }
            }
            pw = ph = maxPage;
            return placed;
        }

        /// <summary>Fills the pad px around a blitted rect with its border pixels (edges, then corners).</summary>
        private static void Extrude(Kanim2Image p, int x, int y, int w, int h, int pad)
        {
            if (pad == 0) return;
            byte[] px = p.Rgba;
            int pw = p.W;
            for (int row = 0; row < h; row++)
            {
                int l = ((y + row) * pw + x) * 4, r = ((y + row) * pw + x + w - 1) * 4;
                for (int k = 1; k <= pad; k++)
                {
                    Buffer.BlockCopy(px, l, px, l - k * 4, 4);
                    Buffer.BlockCopy(px, r, px, r + k * 4, 4);
                }
            }
            int rowBytes = (w + 2 * pad) * 4;
            int top = (y * pw + x - pad) * 4, bottom = ((y + h - 1) * pw + x - pad) * 4;
            for (int k = 1; k <= pad; k++)
            {
                Buffer.BlockCopy(px, top, px, top - k * pw * 4, rowBytes);
                Buffer.BlockCopy(px, bottom, px, bottom + k * pw * 4, rowBytes);
            }
        }

        private sealed class Item
        {
            public Kanim2Image Art;
            public Kanim2Image Source;   // the loaded image Art was cut from
            public int SrcX, SrcY;       // Art's corner in Source, top-down
            public string SymbolName, FileName = "";
            public int FrameIndex;
            public int Pad;
            public ulong Hash;
            public int W, H;         // with padding
            public int X, Y;         // padded rect's corner on its page
            public int Page = -1;
        }

        /// <summary>MaxRects bin, best short side fit, no rotation (Jylänki, "A Thousand Ways to Pack the Bin", public
        /// domain).</summary>
        private sealed class MaxRects
        {
            private readonly List<int[]> free = new List<int[]>();   // x, y, w, h

            public MaxRects(int w, int h) { free.Add(new[] { 0, 0, w, h }); }

            public bool Insert(int w, int h, out int x, out int y)
            {
                x = y = -1;
                int bestShort = int.MaxValue, bestLong = int.MaxValue;
                foreach (int[] r in free)
                {
                    if (r[2] < w || r[3] < h) continue;
                    int dw = r[2] - w, dh = r[3] - h;
                    int s = Math.Min(dw, dh), l = Math.Max(dw, dh);
                    if (s < bestShort || (s == bestShort && l < bestLong))
                    {
                        bestShort = s;
                        bestLong = l;
                        x = r[0];
                        y = r[1];
                    }
                }
                if (x < 0) return false;
                var used = new[] { x, y, w, h };
                var next = new List<int[]>();
                foreach (int[] r in free)
                {
                    if (!Intersects(r, used)) { next.Add(r); continue; }
                    if (used[0] > r[0]) next.Add(new[] { r[0], r[1], used[0] - r[0], r[3] });
                    if (used[0] + used[2] < r[0] + r[2]) next.Add(new[] { used[0] + used[2], r[1], r[0] + r[2] - used[0] - used[2], r[3] });
                    if (used[1] > r[1]) next.Add(new[] { r[0], r[1], r[2], used[1] - r[1] });
                    if (used[1] + used[3] < r[1] + r[3]) next.Add(new[] { r[0], used[1] + used[3], r[2], r[1] + r[3] - used[1] - used[3] });
                }
                free.Clear();
                for (int i = 0; i < next.Count; i++)
                {
                    bool contained = false;
                    for (int j = 0; j < next.Count && !contained; j++)
                    {
                        if (i == j) continue;
                        if (Contains(next[j], next[i]) && (!Contains(next[i], next[j]) || j < i)) contained = true;
                    }
                    if (!contained) free.Add(next[i]);
                }
                return true;
            }

            private static bool Intersects(int[] a, int[] b) =>
                a[0] < b[0] + b[2] && b[0] < a[0] + a[2] && a[1] < b[1] + b[3] && b[1] < a[1] + a[3];

            private static bool Contains(int[] outer, int[] inner) =>
                inner[0] >= outer[0] && inner[1] >= outer[1] && inner[0] + inner[2] <= outer[0] + outer[2] && inner[1] + inner[3] <= outer[1] + outer[3];
        }

        private static ulong Fnv(Kanim2Image img)
        {
            ulong h = 14695981039346656037UL;
            h = (h ^ (ulong)img.W) * 1099511628211UL;
            h = (h ^ (ulong)img.H) * 1099511628211UL;
            foreach (byte b in img.Rgba) h = (h ^ b) * 1099511628211UL;
            return h;
        }

        private static bool Equal(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>A copy deep enough that the keep document's frames can change without touching the input.</summary>
        private static Kanim2File Clone(Kanim2File f)
        {
            Kanim2File c = f.ShallowCopy();
            c.Symbols = new List<Kanim2Symbol>();
            foreach (Kanim2Symbol s in f.Symbols)
            {
                Kanim2Symbol cs = s.ShallowCopy();
                cs.Frames = new List<Kanim2SymbolFrame>();
                foreach (Kanim2SymbolFrame fr in s.Frames) cs.Frames.Add(fr.ShallowCopy());
                c.Symbols.Add(cs);
            }
            return c;
        }

        private static void Err(List<Kanim2Diagnostic> d, int line, string path, string msg) =>
            d.Add(new Kanim2Diagnostic { IsError = true, Line = line, Path = path, Message = msg });

        private static void Warn(List<Kanim2Diagnostic> d, int line, string path, string msg) =>
            d.Add(new Kanim2Diagnostic { IsError = false, Line = line, Path = path, Message = msg });
    }
}
