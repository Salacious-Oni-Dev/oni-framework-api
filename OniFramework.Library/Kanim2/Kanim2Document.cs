using System;
using System.Collections.Generic;
using System.Globalization;

namespace OniFramework.Kanim2
{
    /// <summary>One finding about a kanim2 file: an error makes the file unusable (a loader skips it), a warning does
    /// not. Line is 1-based in the source text, 0 when unknown; Path names the field ("anims[2].frames[0]").</summary>
    public sealed class Kanim2Diagnostic
    {
        public bool IsError;
        public int Line;
        public string Path;
        public string Message;

        public override string ToString() =>
            $"{(IsError ? "ERROR" : "WARN")} {(Line > 0 ? "line " + Line + " " : "")}{Path}: {Message}";
    }

    /// <summary>
    /// A kanim2 file (format version 1) as a typed model, the schema of C34-REPORT.md section 2.2. Every optional field
    /// is null (or empty) when the file leaves it to its default, so writing a model back omits exactly what was
    /// omitted. FromNode reads a Kanim2Node tree (YAML or JSON) and reports shape and type problems with their line;
    /// Kanim2Validator checks the meaning. ToNode writes the canonical form: fixed key order, flow style for short
    /// vectors and elements.
    ///
    /// Two refinements of the C34 draft, both additions (K0): (1) atlas: keep names its page PNGs once in
    /// a root `pages:` list and each frame gives `page:` (buildImageIdx) and `rect:`, instead of `sheet:` on every
    /// frame; `sheet:` + `rect:` stays for atlas: pack. (2) The converter's lossless residue sits in a `compat:` map
    /// on the object it belongs to (root, symbol, anim, element) rather than one root map keyed by indices, so an
    /// edit that moves an element moves its residue with it.
    /// </summary>
    public sealed class Kanim2File
    {
        public const int FormatVersion = 1;

        public int Format = FormatVersion;
        public string Name;
        public List<string> RequiresDlc = new List<string>();
        public List<string> ForbidDlc = new List<string>();
        public bool Override;
        /// <summary>"pack" (loose PNGs packed at load) or "keep" (pages and rects as given).</summary>
        public string Atlas = "pack";
        public int? Padding;
        public int? MaxPage;
        /// <summary>atlas: keep page PNGs, index = page (buildImageIdx).</summary>
        public List<string> Pages = new List<string>();
        public List<Kanim2Symbol> Symbols = new List<Kanim2Symbol>();
        public List<Kanim2Anim> Anims = new List<Kanim2Anim>();
        /// <summary>Root params: and bind: (Kanim2Bindings). Empty = none.</summary>
        public List<Kanim2Param> Params = new List<Kanim2Param>();
        public List<Kanim2Bind> Binds = new List<Kanim2Bind>();
        public Kanim2RootCompat Compat;
        public int Line;

        public const int DefaultPadding = 2;
        public const int DefaultMaxPage = 2048;
        public const float DefaultRate = 30f;

        /// <summary>A field-by-field copy (lists shared); Kanim2Pack copies the lists it changes.</summary>
        internal Kanim2File ShallowCopy() => (Kanim2File)MemberwiseClone();
    }

    public sealed class Kanim2Symbol
    {
        public string Name;
        /// <summary>Flag names: bloom, onlight, snapto, fg, sh (Klei's KAnim SymbolFlags 1, 2, 4, 8, 0x10).</summary>
        public List<string> Flags = new List<string>();
        /// <summary>Flag bits with no name, kept as an integer in the flags list.</summary>
        public int ExtraFlags;
        public List<Kanim2SymbolFrame> Frames = new List<Kanim2SymbolFrame>();
        /// <summary>compat.path (v10 path hash, default = the symbol hash) and compat.colour (colour channel hash,
        /// default 0), each a name or "#int".</summary>
        public string CompatPath, CompatColour;
        public int Line;

        internal Kanim2Symbol ShallowCopy() => (Kanim2Symbol)MemberwiseClone();
    }

    public sealed class Kanim2SymbolFrame
    {
        public string Image;
        public string Sheet;
        public int[] Rect;          // x, y, w, h in px on the page or sheet, y down
        public float[] Pivot;       // u, v normalised
        public float[] Center;      // the file's centre x, y in px
        public float[] Size;        // w, h in px
        public int? Num, Duration, Page;
        public float[] Uv;          // u1, v1, u2, v2 exactly as the file stores them
        public int Line;

        internal Kanim2SymbolFrame ShallowCopy() => (Kanim2SymbolFrame)MemberwiseClone();
    }

    public sealed class Kanim2Anim
    {
        public string Name;
        public float? Rate;
        /// <summary>drive: "sim" (the fw AnimDrive advances the anim on the sim sub-tick; its completion fires in the
        /// step) or "render" (vanilla render time); null = absent = render.</summary>
        public string Drive;
        public List<Kanim2Frame> Frames = new List<Kanim2Frame>();
        public List<Kanim2Event> Events = new List<Kanim2Event>();
        /// <summary>compat.root: the bank's root symbol hash when it is not hash(name); a name or "#int".</summary>
        public string CompatRoot;
        public int Line;
    }

    public sealed class Kanim2Event
    {
        public int Frame;
        public string Name;
        /// <summary>payload: a flow map of scalar values in file order; empty = absent.</summary>
        public List<Kanim2Payload> Payload = new List<Kanim2Payload>();
        public int Line;
    }

    /// <summary>One payload entry of a frame event: the key and the scalar exactly as
    /// written. Quoted = written as a string; an unquoted value is a number when <see cref="Kanim2Float.TryParse"/>
    /// reads it and a flag when it is true or false.</summary>
    public sealed class Kanim2Payload
    {
        public string Key;
        public string Text;
        public bool Quoted;
        public int Line;

        public bool IsNumber(out float v)
        {
            v = 0f;
            return !Quoted && Text != null && Kanim2Float.TryParse(Text, out v);
        }

        public bool IsFlag(out bool v)
        {
            v = Text == "true";
            return !Quoted && (Text == "true" || Text == "false");
        }
    }

    public sealed class Kanim2Frame
    {
        public int Repeat = 1;
        public float[] Bounds;      // x, y, w, h in px; derived from the elements when absent
        /// <summary>compat.bounds: an exporter's stored bounds in file (kanim) units, exactly as read. Converted files
        /// carry it wherever the stored bounds are not the derived union (kanimal's slip, C34 2.2; WallPumps stores a
        /// width of one subnormal ulp, which has no exact half and so no px form).</summary>
        public float[] CompatBounds;
        public List<Kanim2Element> Elements = new List<Kanim2Element>();
        public int Line;
    }

    public sealed class Kanim2Element
    {
        public string Symbol;
        public int? Frame;
        public string Layer;
        public float[] Transform;   // a, b, c, d (m00 m10 m01 m11), tx, ty in px
        public float[] Pos;         // sugar: x, y px
        public float? Rot;          // sugar: degrees
        public float[] Scale;       // sugar: sx, sy
        public float? Alpha;
        public float[] Tint;        // r, g, b, a
        /// <summary>compat.flags and compat.order: the element flags int and the z-order float the parser reads and
        /// drops (KGlobalAnimParser).</summary>
        public int? CompatFlags;
        public float? CompatOrder;
        public int Line;
    }

    /// <summary>Root compat: what the defaults cannot rebuild for a byte-equal round trip of a converted kanim.</summary>
    public sealed class Kanim2RootCompat
    {
        public string BuildName;                // default: the file's name
        public int? BuildVersion;               // default 10
        public List<Kanim2NameEntry> BuildNames; // build name table; default: symbol names in order
        public List<Kanim2NameEntry> AnimNames;  // anim name table; default: banks, then element symbols, then layers
        public int[] AnimHeaderCounts;          // the two ints the parser skips; default: true frame and element totals
        public int? MaxVis;                     // default: most elements in any frame
        /// <summary>Default z-order of an element: "zero" (default) or "index" (its position in the frame).</summary>
        public string ElementOrder;

        public bool IsEmpty =>
            BuildName == null && BuildVersion == null && BuildNames == null && AnimNames == null
            && AnimHeaderCounts == null && MaxVis == null && ElementOrder == null;
    }

    /// <summary>One name-table entry: a plain name (hash = hash(name)), or a hash with its own name or none.</summary>
    public sealed class Kanim2NameEntry
    {
        public int Hash;
        public string Name;
        public bool Explicit; // written as [hash, name] (or [hash] for a null name)
    }

    /// <summary>Kanim2Node tree <-> Kanim2File.</summary>
    public static class Kanim2Schema
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static readonly string[] FlagNames = { "bloom", "onlight", "snapto", "fg", "sh" };

        // ================================================================== text in, text out

        /// <summary>Reads kanim2 text (YAML or JSON, the same schema). Null only when the syntax is wrong. Shape and
        /// type problems go to diags with their line and the model is still returned (fields that failed are left at
        /// their defaults), so Kanim2Validator.Validate can report the rest; a file with any error in diags is unusable
        /// and a loader skips it.</summary>
        public static Kanim2File Parse(string text, List<Kanim2Diagnostic> diags)
        {
            Kanim2Node root = Kanim2Text.Parse(text, out string error);
            if (root == null)
            {
                diags?.Add(new Kanim2Diagnostic { IsError = true, Path = "", Message = error });
                return null;
            }
            return FromNode(root, diags);
        }

        /// <summary>The canonical text of f: YAML, or JSON when json is true.</summary>
        public static string Write(Kanim2File f, bool json = false)
        {
            Kanim2Node n = ToNode(f);
            return json ? Kanim2Text.WriteJson(n) : Kanim2Text.WriteYaml(n);
        }

        // ================================================================== read

        public static Kanim2File FromNode(Kanim2Node root, List<Kanim2Diagnostic> diags)
        {
            var r = new NodeReader(diags);
            if (root == null || root.Kind != Kanim2Node.NodeKind.Map)
            {
                r.Err(root, "", "the file must be a map with kanim2, name, symbols and anims");
                return null;
            }
            var f = new Kanim2File { Line = root.Line };
            r.Keys(root, "", "kanim2", "name", "requires_dlc", "forbid_dlc", "override", "atlas", "padding", "max_page", "pages", "symbols", "anims", "params", "bind", "compat");
            Kanim2Node v = root.Get("kanim2");
            if (v == null) r.Err(root, "kanim2", "missing (the format version, 1)");
            else if (r.Int(v, "kanim2", out int fmt))
            {
                f.Format = fmt;
                if (fmt != Kanim2File.FormatVersion) r.Err(v, "kanim2", $"format {fmt} is not known to this reader (it reads {Kanim2File.FormatVersion})");
            }
            f.Name = r.String(root.Get("name"), "name");
            if (f.Name == null) r.Err(root, "name", "missing");
            f.RequiresDlc = r.Strings(root.Get("requires_dlc"), "requires_dlc") ?? f.RequiresDlc;
            f.ForbidDlc = r.Strings(root.Get("forbid_dlc"), "forbid_dlc") ?? f.ForbidDlc;
            if ((v = root.Get("override")) != null && r.Bool(v, "override", out bool ov)) f.Override = ov;
            if ((v = root.Get("atlas")) != null)
            {
                string a = r.String(v, "atlas");
                if (a == "pack" || a == "keep") f.Atlas = a;
                else if (a != null) r.Err(v, "atlas", $"'{a}' (pack or keep)");
            }
            if ((v = root.Get("padding")) != null && r.Int(v, "padding", out int pad)) f.Padding = pad;
            if ((v = root.Get("max_page")) != null && r.Int(v, "max_page", out int mp)) f.MaxPage = mp;
            f.Pages = r.Strings(root.Get("pages"), "pages") ?? f.Pages;

            Kanim2Node syms = root.Get("symbols");
            if (syms == null) r.Err(root, "symbols", "missing");
            else if (r.IsList(syms, "symbols"))
                for (int i = 0; i < syms.Items.Count; i++)
                {
                    Kanim2Symbol s = ReadSymbol(r, syms.Items[i], $"symbols[{i}]");
                    if (s != null) f.Symbols.Add(s);
                }
            Kanim2Node anims = root.Get("anims");
            if (anims == null) r.Err(root, "anims", "missing");
            else if (r.IsList(anims, "anims"))
                for (int i = 0; i < anims.Items.Count; i++)
                {
                    Kanim2Anim a = ReadAnim(r, anims.Items[i], $"anims[{i}]");
                    if (a != null) f.Anims.Add(a);
                }
            Kanim2Bindings.Read(r, root, f);
            if ((v = root.Get("compat")) != null) f.Compat = ReadRootCompat(r, v, "compat");
            return f;
        }

        private static Kanim2Symbol ReadSymbol(NodeReader r, Kanim2Node n, string path)
        {
            if (!r.IsMap(n, path)) return null;
            r.Keys(n, path, "name", "flags", "frames", "compat");
            var s = new Kanim2Symbol { Line = n.Line, Name = r.String(n.Get("name"), path + ".name") };
            if (s.Name == null) r.Err(n, path + ".name", "missing");
            Kanim2Node v = n.Get("flags");
            if (v != null && r.IsList(v, path + ".flags"))
                foreach (Kanim2Node fl in v.Items)
                {
                    if (fl.Kind == Kanim2Node.NodeKind.Scalar && !fl.Quoted && fl.Text != null && int.TryParse(fl.Text, NumberStyles.Integer, Inv, out int bits))
                        s.ExtraFlags |= bits;
                    else
                    {
                        string name = r.String(fl, path + ".flags");
                        if (name == null) continue;
                        if (Array.IndexOf(FlagNames, name) < 0) r.Err(fl, path + ".flags", $"unknown flag '{name}' ({string.Join(", ", FlagNames)}, or an integer)");
                        else s.Flags.Add(name);
                    }
                }
            v = n.Get("frames");
            if (v == null) r.Err(n, path + ".frames", "missing (a symbol needs at least one frame)");
            else if (r.IsList(v, path + ".frames"))
                for (int i = 0; i < v.Items.Count; i++)
                {
                    Kanim2SymbolFrame fr = ReadSymbolFrame(r, v.Items[i], $"{path}.frames[{i}]");
                    if (fr != null) s.Frames.Add(fr);
                }
            if ((v = n.Get("compat")) != null && r.IsMap(v, path + ".compat"))
            {
                r.Keys(v, path + ".compat", "path", "colour");
                s.CompatPath = r.String(v.Get("path"), path + ".compat.path");
                s.CompatColour = r.String(v.Get("colour"), path + ".compat.colour");
            }
            return s;
        }

        private static Kanim2SymbolFrame ReadSymbolFrame(NodeReader r, Kanim2Node n, string path)
        {
            if (!r.IsMap(n, path)) return null;
            r.Keys(n, path, "image", "sheet", "rect", "pivot", "center", "size", "num", "duration", "page", "uv");
            var f = new Kanim2SymbolFrame { Line = n.Line };
            f.Image = r.String(n.Get("image"), path + ".image");
            f.Sheet = r.String(n.Get("sheet"), path + ".sheet");
            f.Rect = r.IntVec(n.Get("rect"), path + ".rect", 4);
            f.Pivot = r.FloatVec(n.Get("pivot"), path + ".pivot", 2);
            f.Center = r.FloatVec(n.Get("center"), path + ".center", 2);
            f.Size = r.FloatVec(n.Get("size"), path + ".size", 2);
            f.Num = r.OptInt(n.Get("num"), path + ".num");
            f.Duration = r.OptInt(n.Get("duration"), path + ".duration");
            f.Page = r.OptInt(n.Get("page"), path + ".page");
            f.Uv = r.FloatVec(n.Get("uv"), path + ".uv", 4);
            return f;
        }

        private static Kanim2Anim ReadAnim(NodeReader r, Kanim2Node n, string path)
        {
            if (!r.IsMap(n, path)) return null;
            r.Keys(n, path, "name", "rate", "drive", "frames", "events", "compat");
            var a = new Kanim2Anim { Line = n.Line, Name = r.String(n.Get("name"), path + ".name") };
            if (a.Name == null) r.Err(n, path + ".name", "missing");
            a.Rate = r.OptFloat(n.Get("rate"), path + ".rate");
            Kanim2Node dn = n.Get("drive");
            if (dn != null)
            {
                string d = r.String(dn, path + ".drive");
                if (d == "sim" || d == "render") a.Drive = d;
                else if (d != null) r.Err(dn, path + ".drive", $"'{d}' (sim or render)");
            }
            Kanim2Node v = n.Get("frames");
            if (v == null) r.Err(n, path + ".frames", "missing (an anim needs at least one frame)");
            else if (r.IsList(v, path + ".frames"))
                for (int i = 0; i < v.Items.Count; i++)
                {
                    Kanim2Frame fr = ReadFrame(r, v.Items[i], $"{path}.frames[{i}]");
                    if (fr != null) a.Frames.Add(fr);
                }
            v = n.Get("events");
            if (v != null && r.IsList(v, path + ".events"))
                for (int i = 0; i < v.Items.Count; i++)
                {
                    Kanim2Node e = v.Items[i];
                    string ep = $"{path}.events[{i}]";
                    if (!r.IsMap(e, ep)) continue;
                    r.Keys(e, ep, "frame", "name", "payload");
                    var ev = new Kanim2Event { Line = e.Line, Name = r.String(e.Get("name"), ep + ".name") };
                    if (ev.Name == null) r.Err(e, ep + ".name", "missing");
                    ev.Frame = r.OptInt(e.Get("frame"), ep + ".frame") ?? 0;
                    Kanim2Node pl = e.Get("payload");
                    if (pl != null && r.IsMap(pl, ep + ".payload"))
                        foreach (var kv in pl.Entries)
                        {
                            Kanim2Node pv = kv.Value;
                            if (pv == null || pv.Kind != Kanim2Node.NodeKind.Scalar || pv.Text == null)
                            {
                                r.Err(pv ?? pl, ep + ".payload." + kv.Key, "must be a number, a string or true/false");
                                continue;
                            }
                            ev.Payload.Add(new Kanim2Payload { Key = kv.Key, Text = pv.Text, Quoted = pv.Quoted, Line = pv.Line });
                        }
                    a.Events.Add(ev);
                }
            if ((v = n.Get("compat")) != null && r.IsMap(v, path + ".compat"))
            {
                r.Keys(v, path + ".compat", "root");
                a.CompatRoot = r.String(v.Get("root"), path + ".compat.root");
            }
            return a;
        }

        private static Kanim2Frame ReadFrame(NodeReader r, Kanim2Node n, string path)
        {
            if (!r.IsMap(n, path)) return null;
            r.Keys(n, path, "repeat", "bounds", "elements", "compat");
            var f = new Kanim2Frame { Line = n.Line };
            f.Repeat = r.OptInt(n.Get("repeat"), path + ".repeat") ?? 1;
            f.Bounds = r.FloatVec(n.Get("bounds"), path + ".bounds", 4);
            Kanim2Node c = n.Get("compat");
            if (c != null && r.IsMap(c, path + ".compat"))
            {
                r.Keys(c, path + ".compat", "bounds");
                f.CompatBounds = r.FloatVec(c.Get("bounds"), path + ".compat.bounds", 4);
            }
            Kanim2Node v = n.Get("elements");
            if (v != null && r.IsList(v, path + ".elements"))
                for (int i = 0; i < v.Items.Count; i++)
                {
                    Kanim2Element e = ReadElement(r, v.Items[i], $"{path}.elements[{i}]");
                    if (e != null) f.Elements.Add(e);
                }
            return f;
        }

        private static Kanim2Element ReadElement(NodeReader r, Kanim2Node n, string path)
        {
            if (!r.IsMap(n, path)) return null;
            r.Keys(n, path, "symbol", "frame", "layer", "transform", "pos", "rot", "scale", "alpha", "tint", "compat");
            var e = new Kanim2Element { Line = n.Line, Symbol = r.String(n.Get("symbol"), path + ".symbol") };
            if (e.Symbol == null) r.Err(n, path + ".symbol", "missing");
            e.Frame = r.OptInt(n.Get("frame"), path + ".frame");
            e.Layer = r.String(n.Get("layer"), path + ".layer");
            e.Transform = r.FloatVec(n.Get("transform"), path + ".transform", 6);
            e.Pos = r.FloatVec(n.Get("pos"), path + ".pos", 2);
            e.Rot = r.OptFloat(n.Get("rot"), path + ".rot");
            e.Scale = r.FloatVec(n.Get("scale"), path + ".scale", 2);
            e.Alpha = r.OptFloat(n.Get("alpha"), path + ".alpha");
            e.Tint = r.FloatVec(n.Get("tint"), path + ".tint", 4);
            Kanim2Node v = n.Get("compat");
            if (v != null && r.IsMap(v, path + ".compat"))
            {
                r.Keys(v, path + ".compat", "flags", "order");
                e.CompatFlags = r.OptInt(v.Get("flags"), path + ".compat.flags");
                e.CompatOrder = r.OptFloat(v.Get("order"), path + ".compat.order");
            }
            return e;
        }

        private static Kanim2RootCompat ReadRootCompat(NodeReader r, Kanim2Node n, string path)
        {
            if (!r.IsMap(n, path)) return null;
            r.Keys(n, path, "build_name", "build_version", "build_names", "anim_names", "anim_header_counts", "max_vis", "element_order");
            var c = new Kanim2RootCompat();
            Kanim2Node v = n.Get("build_name");
            if (v != null) c.BuildName = r.String(v, path + ".build_name");
            c.BuildVersion = r.OptInt(n.Get("build_version"), path + ".build_version");
            c.BuildNames = ReadNames(r, n.Get("build_names"), path + ".build_names");
            c.AnimNames = ReadNames(r, n.Get("anim_names"), path + ".anim_names");
            if ((v = n.Get("anim_header_counts")) != null)
            {
                int[] h = r.IntVec(v, path + ".anim_header_counts", 2);
                if (h != null) c.AnimHeaderCounts = h;
            }
            c.MaxVis = r.OptInt(n.Get("max_vis"), path + ".max_vis");
            if ((v = n.Get("element_order")) != null)
            {
                string o = r.String(v, path + ".element_order");
                if (o == "zero" || o == "index") c.ElementOrder = o;
                else if (o != null) r.Err(v, path + ".element_order", $"'{o}' (zero or index)");
            }
            return c;
        }

        private static List<Kanim2NameEntry> ReadNames(NodeReader r, Kanim2Node n, string path)
        {
            if (n == null || !r.IsList(n, path)) return null;
            var list = new List<Kanim2NameEntry>();
            for (int i = 0; i < n.Items.Count; i++)
            {
                Kanim2Node it = n.Items[i];
                string ip = $"{path}[{i}]";
                if (it.Kind == Kanim2Node.NodeKind.List)
                {
                    if (it.Items.Count < 1 || it.Items.Count > 2) { r.Err(it, ip, "an explicit entry is [hash, name] or [hash]"); continue; }
                    if (!r.Int(it.Items[0], ip + "[0]", out int h)) continue;
                    string nm = it.Items.Count == 2 ? (it.Items[1].IsNull ? null : r.String(it.Items[1], ip + "[1]")) : null;
                    list.Add(new Kanim2NameEntry { Hash = h, Name = nm, Explicit = true });
                }
                else
                {
                    string nm = r.String(it, ip);
                    if (nm != null) list.Add(new Kanim2NameEntry { Hash = KanimBytes.Hash(nm), Name = nm });
                }
            }
            return list;
        }

        // ================================================================== write

        public static Kanim2Node ToNode(Kanim2File f)
        {
            Kanim2Node root = Kanim2Node.Map();
            root.Add("kanim2", Kanim2Node.Int(f.Format));
            root.Add("name", Kanim2Node.Str(f.Name));
            if (f.RequiresDlc.Count > 0) root.Add("requires_dlc", StrList(f.RequiresDlc));
            if (f.ForbidDlc.Count > 0) root.Add("forbid_dlc", StrList(f.ForbidDlc));
            if (f.Override) root.Add("override", Kanim2Node.Bool(true));
            root.Add("atlas", Kanim2Node.Str(f.Atlas));
            if (f.Padding.HasValue) root.Add("padding", Kanim2Node.Int(f.Padding.Value));
            if (f.MaxPage.HasValue) root.Add("max_page", Kanim2Node.Int(f.MaxPage.Value));
            if (f.Pages.Count > 0) root.Add("pages", StrList(f.Pages));
            Kanim2Node syms = Kanim2Node.List();
            foreach (Kanim2Symbol s in f.Symbols) syms.Add(SymbolNode(s));
            root.Add("symbols", syms);
            Kanim2Node anims = Kanim2Node.List();
            foreach (Kanim2Anim a in f.Anims) anims.Add(AnimNode(a));
            root.Add("anims", anims);
            Kanim2Bindings.Write(root, f);
            if (f.Compat != null && !f.Compat.IsEmpty) root.Add("compat", RootCompatNode(f.Compat));
            return root;
        }

        private static Kanim2Node StrList(List<string> l)
        {
            Kanim2Node n = Kanim2Node.List(flow: true);
            foreach (string s in l) n.Add(Kanim2Node.Str(s));
            return n;
        }

        private static Kanim2Node SymbolNode(Kanim2Symbol s)
        {
            Kanim2Node n = Kanim2Node.Map();
            n.Add("name", Kanim2Node.Str(s.Name));
            if (s.Flags.Count > 0 || s.ExtraFlags != 0)
            {
                Kanim2Node fl = StrList(s.Flags);
                if (s.ExtraFlags != 0) fl.Add(Kanim2Node.Int(s.ExtraFlags));
                n.Add("flags", fl);
            }
            Kanim2Node frames = Kanim2Node.List();
            foreach (Kanim2SymbolFrame fr in s.Frames) frames.Add(SymbolFrameNode(fr));
            n.Add("frames", frames);
            if (s.CompatPath != null || s.CompatColour != null)
            {
                Kanim2Node c = Kanim2Node.Map(flow: true);
                if (s.CompatPath != null) c.Add("path", Kanim2Node.Str(s.CompatPath));
                if (s.CompatColour != null) c.Add("colour", Kanim2Node.Str(s.CompatColour));
                n.Add("compat", c);
            }
            return n;
        }

        public static Kanim2Node SymbolFrameNode(Kanim2SymbolFrame f)
        {
            Kanim2Node n = Kanim2Node.Map(flow: true);
            if (f.Image != null) n.Add("image", Kanim2Node.Str(f.Image));
            if (f.Sheet != null) n.Add("sheet", Kanim2Node.Str(f.Sheet));
            if (f.Page.HasValue) n.Add("page", Kanim2Node.Int(f.Page.Value));
            if (f.Rect != null) n.Add("rect", Kanim2Node.Ints(true, f.Rect));
            if (f.Pivot != null) n.Add("pivot", Kanim2Node.Floats(true, f.Pivot));
            if (f.Center != null) n.Add("center", Kanim2Node.Floats(true, f.Center));
            if (f.Size != null) n.Add("size", Kanim2Node.Floats(true, f.Size));
            if (f.Num.HasValue) n.Add("num", Kanim2Node.Int(f.Num.Value));
            if (f.Duration.HasValue) n.Add("duration", Kanim2Node.Int(f.Duration.Value));
            if (f.Uv != null) n.Add("uv", Kanim2Node.Floats(true, f.Uv));
            return n;
        }

        private static Kanim2Node AnimNode(Kanim2Anim a)
        {
            Kanim2Node n = Kanim2Node.Map();
            n.Add("name", Kanim2Node.Str(a.Name));
            if (a.Rate.HasValue) n.Add("rate", Kanim2Node.Float(a.Rate.Value));
            if (a.Drive != null) n.Add("drive", Kanim2Node.Str(a.Drive));
            Kanim2Node frames = Kanim2Node.List();
            foreach (Kanim2Frame fr in a.Frames) frames.Add(FrameNode(fr));
            n.Add("frames", frames);
            if (a.Events.Count > 0)
            {
                Kanim2Node ev = Kanim2Node.List();
                foreach (Kanim2Event e in a.Events)
                {
                    Kanim2Node en = Kanim2Node.Map(flow: true).Add("frame", Kanim2Node.Int(e.Frame)).Add("name", Kanim2Node.Str(e.Name));
                    if (e.Payload.Count > 0)
                    {
                        Kanim2Node pl = Kanim2Node.Map(flow: true);
                        foreach (Kanim2Payload p in e.Payload)
                            pl.Add(p.Key, new Kanim2Node { Kind = Kanim2Node.NodeKind.Scalar, Text = p.Text, Quoted = p.Quoted });
                        en.Add("payload", pl);
                    }
                    ev.Add(en);
                }
                n.Add("events", ev);
            }
            if (a.CompatRoot != null) n.Add("compat", Kanim2Node.Map(flow: true).Add("root", Kanim2Node.Str(a.CompatRoot)));
            return n;
        }

        public static Kanim2Node FrameNode(Kanim2Frame f)
        {
            Kanim2Node n = Kanim2Node.Map();
            if (f.Repeat != 1) n.Add("repeat", Kanim2Node.Int(f.Repeat));
            if (f.Bounds != null) n.Add("bounds", Kanim2Node.Floats(true, f.Bounds));
            Kanim2Node el = Kanim2Node.List();
            foreach (Kanim2Element e in f.Elements) el.Add(ElementNode(e));
            n.Add("elements", el);
            if (f.CompatBounds != null) n.Add("compat", Kanim2Node.Map(flow: true).Add("bounds", Kanim2Node.Floats(true, f.CompatBounds)));
            return n;
        }

        private static Kanim2Node ElementNode(Kanim2Element e)
        {
            Kanim2Node n = Kanim2Node.Map(flow: true);
            n.Add("symbol", Kanim2Node.Str(e.Symbol));
            if (e.Frame.HasValue) n.Add("frame", Kanim2Node.Int(e.Frame.Value));
            if (e.Layer != null) n.Add("layer", Kanim2Node.Str(e.Layer));
            if (e.Transform != null) n.Add("transform", Kanim2Node.Floats(true, e.Transform));
            if (e.Pos != null) n.Add("pos", Kanim2Node.Floats(true, e.Pos));
            if (e.Rot.HasValue) n.Add("rot", Kanim2Node.Float(e.Rot.Value));
            if (e.Scale != null) n.Add("scale", Kanim2Node.Floats(true, e.Scale));
            if (e.Alpha.HasValue) n.Add("alpha", Kanim2Node.Float(e.Alpha.Value));
            if (e.Tint != null) n.Add("tint", Kanim2Node.Floats(true, e.Tint));
            if (e.CompatFlags.HasValue || e.CompatOrder.HasValue)
            {
                Kanim2Node c = Kanim2Node.Map(flow: true);
                if (e.CompatFlags.HasValue) c.Add("flags", Kanim2Node.Int(e.CompatFlags.Value));
                if (e.CompatOrder.HasValue) c.Add("order", Kanim2Node.Float(e.CompatOrder.Value));
                n.Add("compat", c);
            }
            return n;
        }

        private static Kanim2Node RootCompatNode(Kanim2RootCompat c)
        {
            Kanim2Node n = Kanim2Node.Map();
            if (c.BuildName != null) n.Add("build_name", Kanim2Node.Str(c.BuildName));
            if (c.BuildVersion.HasValue) n.Add("build_version", Kanim2Node.Int(c.BuildVersion.Value));
            if (c.BuildNames != null) n.Add("build_names", NamesNode(c.BuildNames));
            if (c.AnimNames != null) n.Add("anim_names", NamesNode(c.AnimNames));
            if (c.AnimHeaderCounts != null) n.Add("anim_header_counts", Kanim2Node.Ints(true, c.AnimHeaderCounts));
            if (c.MaxVis.HasValue) n.Add("max_vis", Kanim2Node.Int(c.MaxVis.Value));
            if (c.ElementOrder != null) n.Add("element_order", Kanim2Node.Str(c.ElementOrder));
            return n;
        }

        private static Kanim2Node NamesNode(List<Kanim2NameEntry> names)
        {
            Kanim2Node n = Kanim2Node.List(flow: true);
            foreach (Kanim2NameEntry e in names)
            {
                if (!e.Explicit) { n.Add(Kanim2Node.Str(e.Name)); continue; }
                Kanim2Node pair = Kanim2Node.List(flow: true).Add(Kanim2Node.Int(e.Hash));
                if (e.Name != null) pair.Add(Kanim2Node.Str(e.Name));
                n.Add(pair);
            }
            return n;
        }

        // ================================================================== typed scalar reads

        internal sealed class NodeReader
        {
            private readonly List<Kanim2Diagnostic> diags;
            public NodeReader(List<Kanim2Diagnostic> d) { diags = d; }

            public void Err(Kanim2Node at, string path, string msg) =>
                diags?.Add(new Kanim2Diagnostic { IsError = true, Line = at?.Line ?? 0, Path = path, Message = msg });

            public void Keys(Kanim2Node map, string path, params string[] known)
            {
                foreach (var kv in map.Entries)
                    if (Array.IndexOf(known, kv.Key) < 0)
                        Err(kv.Value, path.Length == 0 ? kv.Key : path + "." + kv.Key, $"unknown field (known here: {string.Join(", ", known)})");
            }

            public bool IsMap(Kanim2Node n, string path)
            {
                if (n != null && n.Kind == Kanim2Node.NodeKind.Map) return true;
                Err(n, path, "must be a map");
                return false;
            }

            public bool IsList(Kanim2Node n, string path)
            {
                if (n != null && n.Kind == Kanim2Node.NodeKind.List) return true;
                Err(n, path, "must be a list");
                return false;
            }

            public string String(Kanim2Node n, string path)
            {
                if (n == null) return null;
                if (n.Kind != Kanim2Node.NodeKind.Scalar || n.Text == null) { Err(n, path, "must be a string"); return null; }
                return n.Text;
            }

            public List<string> Strings(Kanim2Node n, string path)
            {
                if (n == null || !IsList(n, path)) return null;
                var l = new List<string>();
                for (int i = 0; i < n.Items.Count; i++)
                {
                    string s = String(n.Items[i], $"{path}[{i}]");
                    if (s != null) l.Add(s);
                }
                return l;
            }

            public bool Int(Kanim2Node n, string path, out int v)
            {
                v = 0;
                if (n != null && n.Kind == Kanim2Node.NodeKind.Scalar && !n.Quoted && n.Text != null
                    && int.TryParse(n.Text, NumberStyles.AllowLeadingSign, Inv, out v))
                    return true;
                Err(n, path, "must be an integer");
                return false;
            }

            public bool Bool(Kanim2Node n, string path, out bool v)
            {
                v = false;
                if (n != null && n.Kind == Kanim2Node.NodeKind.Scalar && !n.Quoted)
                {
                    if (n.Text == "true") { v = true; return true; }
                    if (n.Text == "false") return true;
                }
                Err(n, path, "must be true or false");
                return false;
            }

            public int? OptInt(Kanim2Node n, string path) => n == null ? (int?)null : Int(n, path, out int v) ? v : (int?)null;

            public bool Float(Kanim2Node n, string path, out float v)
            {
                v = 0;
                // A quoted .nan/.inf is how JSON carries them (Kanim2Text.JsonScalar); any other quoted text is a string.
                if (n != null && n.Kind == Kanim2Node.NodeKind.Scalar && n.Text != null
                    && (!n.Quoted || n.Text == ".nan" || n.Text == ".inf" || n.Text == "-.inf")
                    && Kanim2Float.TryParse(n.Text, out v))
                    return true;
                Err(n, path, "must be a number");
                return false;
            }

            public float? OptFloat(Kanim2Node n, string path) => n == null ? (float?)null : Float(n, path, out float v) ? v : (float?)null;

            public float[] FloatVec(Kanim2Node n, string path, int len)
            {
                if (n == null) return null;
                if (n.Kind != Kanim2Node.NodeKind.List || n.Items.Count != len) { Err(n, path, $"must be a list of {len} numbers"); return null; }
                var a = new float[len];
                for (int i = 0; i < len; i++) if (!Float(n.Items[i], $"{path}[{i}]", out a[i])) return null;
                return a;
            }

            public int[] IntVec(Kanim2Node n, string path, int len)
            {
                if (n == null) return null;
                if (n.Kind != Kanim2Node.NodeKind.List || n.Items.Count != len) { Err(n, path, $"must be a list of {len} integers"); return null; }
                var a = new int[len];
                for (int i = 0; i < len; i++) if (!Int(n.Items[i], $"{path}[{i}]", out a[i])) return null;
                return a;
            }
        }
    }
}
