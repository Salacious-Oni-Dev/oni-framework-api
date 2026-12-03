using System;
using System.Collections.Generic;

namespace OniFramework.Kanim2
{
    /// <summary>
    /// One named parameter of a kanim2 file (root <c>params:</c>). Three kinds:
    /// <list type="bullet">
    /// <item>float: <c>{name: heat, min: 0, max: 1, default: 0}</c>; min/max (default 0 and 1) give the 0..1 position a
    /// frame scrub uses; ramps read the raw value.</item>
    /// <item>enum: <c>{name: state, values: [off, on, broken], default: off}</c>; ramps read the index 0, 1, 2.</item>
    /// <item>colour: <c>{name: fill, source: storage.colour}</c>; its one use is <c>tint: param</c>.</item>
    /// </list>
    /// A <see cref="Source"/> makes the framework fill the value from the simulation; code sets the others.
    /// </summary>
    public sealed class Kanim2Param
    {
        public string Name;
        public float? Min, Max;
        /// <summary>The enum values in index order; empty for a float or colour param.</summary>
        public List<string> Values = new List<string>();
        /// <summary>The default of a float param (null = <see cref="Lo"/>).</summary>
        public float? DefaultNumber;
        /// <summary>The default of an enum param (null = Values[0]).</summary>
        public string DefaultName;
        /// <summary>A game-state source from <see cref="Kanim2Bindings.Sources"/>, or null.</summary>
        public string Source;
        public int Line;

        public bool IsEnum => Values.Count > 0;
        public bool IsColour => Source == Kanim2Bindings.StorageColour;
        public float Lo => Min ?? 0f;
        public float Hi => Max ?? 1f;

        /// <summary>The value a bound instance starts with: the float default, or the enum default's index (0 when
        /// absent or unknown).</summary>
        public float Initial
        {
            get
            {
                if (IsEnum)
                {
                    int i = DefaultName == null ? 0 : Values.IndexOf(DefaultName);
                    return i < 0 ? 0f : i;
                }
                return DefaultNumber ?? Lo;
            }
        }

        /// <summary>The 0..1 position of value v: the enum index over the last index, or (v - Lo) / (Hi - Lo), clamped.</summary>
        public float Position(float v)
        {
            float t;
            if (IsEnum) t = Values.Count < 2 ? 0f : v / (Values.Count - 1);
            else t = Hi == Lo ? 0f : (v - Lo) / (Hi - Lo);
            return t < 0f ? 0f : t > 1f ? 1f : t;
        }
    }

    /// <summary>One [x, value] point of a ramp; Value has 4 floats for a tint, 2 for offset and stretch, 1 otherwise.</summary>
    public sealed class Kanim2RampPoint
    {
        public float X;
        public float[] Value;
    }

    /// <summary>
    /// One binding of a kanim2 file (root <c>bind:</c>): one param drives one property. <see cref="Property"/> is one
    /// of <see cref="Kanim2Bindings.Properties"/>:
    /// <list type="bullet">
    /// <item>tint / scale on <see cref="Symbols"/>: a ramp (<c>[[0, [1,1,1,1]], [1, [1,0.35,0.1,1]]]</c>,
    /// <c>[[0, 1], [1, 1.25]]</c>), or <c>tint: param</c> for a colour param.</item>
    /// <item>visible on Symbols: a list of enum values (a variant layer), or <c>{above: x}</c> for a float param.</item>
    /// <item>swap on Symbols: <c>{enumValue: sourceSymbol}</c>, the source drawn in place of each target.</item>
    /// <item>frame: <c>{anim: meter}</c> scrubs that anim to the param's position, or through <c>ramp:</c>.</item>
    /// <item>speed: a ramp of play-speed multipliers.</item>
    /// <item>anim: <c>{enumValue: anim}</c>, with <c>fade:</c> seconds and <c>queue:</c>.</item>
    /// <item>offset / stretch on Symbols: a ramp of [dx, dy] (symbol-local units) / [sx, sy] (on top of scale; a
    /// negative component flips); rotation on Symbols: a ramp of degrees, counter-clockwise in symbol-local axes about
    /// the symbol pivot. These three need the kanim2 shader variant; a host without it ignores them.</item>
    /// </list>
    /// </summary>
    public sealed class Kanim2Bind
    {
        public string Param;
        public List<string> Symbols = new List<string>();
        public string Property;
        /// <summary>tint, scale, speed, and frame (optional) ramp.</summary>
        public List<Kanim2RampPoint> Ramp;
        /// <summary>tint: param.</summary>
        public bool TintFromParam;
        /// <summary>null = linear, or "step".</summary>
        public string Ease;
        public List<string> VisibleValues;
        public float? VisibleAbove;
        /// <summary>swap: enum value -> source symbol; anim: enum value -> anim name. In file order.</summary>
        public List<KeyValuePair<string, string>> Map;
        public string FrameAnim;
        public float? Fade;
        public bool? Queue;
        /// <summary>fx: the effect kanim name; FxAnim the anim it plays; the condition is VisibleAbove/VisibleValues
        /// (written fx_when:); Once = spawn on the rising edge and play once (section 14.2).</summary>
        public string Fx, FxAnim;
        public bool? Once;
        /// <summary>lux: re-anchor the light on every frame change while on screen.</summary>
        public bool? Track;
        /// <summary>sound: the looping event path and the FMOD parameter it writes (Ramp optional).</summary>
        public string Sound, SoundParam;
        /// <summary>digits: a .NET numeric format; Glyph the source symbol name with {c} for the character.</summary>
        public string Digits, Glyph;
        /// <summary>Read-side flags for the validator: fx_when: was written; ramp: sat on a non-sound bind.</summary>
        public bool FxWhenWritten, RampMisplaced;
        public int Line;

        public bool Step => Ease == "step";
    }

    /// <summary>Schema, writer and evaluation of <c>params:</c> and <c>bind:</c> (pure; the fw runtime and the
    /// studio share it).</summary>
    public static class Kanim2Bindings
    {
        public const string StorageColour = "storage.colour";
        public const string CellElement = "cell.element";

        /// <summary>The game-state sources the framework fills.</summary>
        public static readonly string[] Sources =
            { "cell.temperature", "cell.pressure", "cell.mass", CellElement, StorageColour, "power", "light", "time" };

        public static readonly string[] Properties = { "tint", "scale", "visible", "swap", "frame", "speed", "anim", "offset", "rotation", "stretch",
            "lux", "light_colour", "light_range", "fx", "sound", "digits" };

        /// <summary>The per-symbol properties (a binding of one of these needs symbols:).</summary>
        public static bool IsSymbolProperty(string property)
        {
            switch (property)
            {
                case "tint": case "scale": case "visible": case "swap": case "offset": case "rotation": case "stretch":
                case "lux": case "light_colour": case "light_range": case "fx": case "digits": return true;
                default: return false;
            }
        }

        /// <summary>The G3 light properties (section 14): all binds of these on one anchor symbol share one light.</summary>
        public static bool IsLightProperty(string property) => property == "lux" || property == "light_colour" || property == "light_range";

        /// <summary>The source symbol name a digits bind draws character c with ('.' -> dot, '-' -> minus).</summary>
        public static string GlyphName(Kanim2Bind b, char c) =>
            (b.Glyph ?? "num_{c}").Replace("{c}", c == '.' ? "dot" : c == '-' ? "minus" : c.ToString());

        /// <summary>The characters of value v in a digits bind's format (invariant culture), or null for a bad format.</summary>
        public static string DigitText(Kanim2Bind b, float v)
        {
            try { return v.ToString(b.Digits ?? "0", System.Globalization.CultureInfo.InvariantCulture); }
            catch (FormatException) { return null; }
        }

        /// <summary>The characters a digits bind can print: 0-9, '.', '-'.</summary>
        public const string DigitChars = "0123456789.-";

        // ================================================================== evaluation

        /// <summary>The ramp at x: clamped to the first and last points; with step, the value of the last point at or
        /// below x; else linear between neighbours. Writes Value.Length floats into result.</summary>
        public static void Eval(List<Kanim2RampPoint> ramp, bool step, float x, float[] result)
        {
            int n = ramp.Count;
            Kanim2RampPoint first = ramp[0], last = ramp[n - 1];
            if (n == 1 || x <= first.X) { Copy(first, result); return; }
            if (x >= last.X) { Copy(last, result); return; }
            if (step) { Copy(StepPoint(ramp, x), result); return; }
            for (int i = 1; i < n; i++)
            {
                Kanim2RampPoint b = ramp[i];
                if (x > b.X) continue;
                Kanim2RampPoint a = ramp[i - 1];
                float t = b.X == a.X ? 1f : (x - a.X) / (b.X - a.X);
                for (int k = 0; k < result.Length && k < a.Value.Length; k++) result[k] = a.Value[k] + (b.Value[k] - a.Value[k]) * t;
                return;
            }
            Copy(last, result);
        }

        /// <summary>The one-value ramp at x.</summary>
        public static float Eval1(List<Kanim2RampPoint> ramp, bool step, float x)
        {
            var r = new float[1];
            Eval(ramp, step, x, r);
            return r[0];
        }

        private static Kanim2RampPoint StepPoint(List<Kanim2RampPoint> ramp, float x)
        {
            Kanim2RampPoint p = ramp[0];
            foreach (Kanim2RampPoint q in ramp) if (q.X <= x) p = q;
            return p;
        }

        private static void Copy(Kanim2RampPoint p, float[] result)
        {
            for (int k = 0; k < result.Length && k < p.Value.Length; k++) result[k] = p.Value[k];
        }

        /// <summary>Whether a visible bind shows its symbols at value v of p.</summary>
        public static bool Visible(Kanim2Bind b, Kanim2Param p, float v)
        {
            if (b.VisibleAbove.HasValue) return v > b.VisibleAbove.Value;
            if (b.VisibleValues == null || !p.IsEnum) return true;
            int i = (int)Math.Round(v);
            return i >= 0 && i < p.Values.Count && b.VisibleValues.Contains(p.Values[i]);
        }

        /// <summary>The map entry (swap source or anim) for value v of enum p, or null when the value has none.</summary>
        public static string Mapped(Kanim2Bind b, Kanim2Param p, float v)
        {
            if (b.Map == null || !p.IsEnum) return null;
            int i = (int)Math.Round(v);
            if (i < 0 || i >= p.Values.Count) return null;
            foreach (KeyValuePair<string, string> kv in b.Map) if (kv.Key == p.Values[i]) return kv.Value;
            return null;
        }

        /// <summary>The 0..1 timeline position a frame bind gives at value v of p.</summary>
        public static float FramePosition(Kanim2Bind b, Kanim2Param p, float v)
        {
            float t = b.Ramp != null ? Eval1(b.Ramp, b.Step, v) : p.Position(v);
            return t < 0f ? 0f : t > 1f ? 1f : t;
        }

        // ================================================================== read

        internal static void Read(Kanim2Schema.NodeReader r, Kanim2Node root, Kanim2File f)
        {
            Kanim2Node v = root.Get("params");
            if (v != null && r.IsList(v, "params"))
                for (int i = 0; i < v.Items.Count; i++)
                {
                    Kanim2Param p = ReadParam(r, v.Items[i], $"params[{i}]");
                    if (p != null) f.Params.Add(p);
                }
            v = root.Get("bind");
            if (v != null && r.IsList(v, "bind"))
                for (int i = 0; i < v.Items.Count; i++)
                {
                    Kanim2Bind b = ReadBind(r, v.Items[i], $"bind[{i}]");
                    if (b != null) f.Binds.Add(b);
                }
        }

        private static Kanim2Param ReadParam(Kanim2Schema.NodeReader r, Kanim2Node n, string path)
        {
            if (!r.IsMap(n, path)) return null;
            r.Keys(n, path, "name", "min", "max", "values", "default", "source");
            var p = new Kanim2Param { Line = n.Line, Name = r.String(n.Get("name"), path + ".name") };
            if (p.Name == null) r.Err(n, path + ".name", "missing");
            p.Min = r.OptFloat(n.Get("min"), path + ".min");
            p.Max = r.OptFloat(n.Get("max"), path + ".max");
            p.Values = r.Strings(n.Get("values"), path + ".values") ?? p.Values;
            p.Source = r.String(n.Get("source"), path + ".source");
            Kanim2Node d = n.Get("default");
            if (d != null)
            {
                if (p.IsEnum) p.DefaultName = r.String(d, path + ".default");
                else p.DefaultNumber = r.OptFloat(d, path + ".default");
            }
            return p;
        }

        private static Kanim2Bind ReadBind(Kanim2Schema.NodeReader r, Kanim2Node n, string path)
        {
            if (!r.IsMap(n, path)) return null;
            r.Keys(n, path, "param", "symbols", "tint", "scale", "visible", "swap", "frame", "speed", "anim", "offset", "rotation", "stretch",
                "lux", "light_colour", "light_range", "fx", "sound", "digits", "ease", "fade", "queue",
                "fx_anim", "fx_when", "once", "track", "sound_param", "ramp", "glyph");
            var b = new Kanim2Bind { Line = n.Line, Param = r.String(n.Get("param"), path + ".param") };
            if (b.Param == null) r.Err(n, path + ".param", "missing");
            b.Symbols = r.Strings(n.Get("symbols"), path + ".symbols") ?? b.Symbols;
            var props = new List<string>();
            foreach (string pr in Properties) if (n.Get(pr) != null) props.Add(pr);
            if (props.Count != 1)
            {
                r.Err(n, path, props.Count == 0
                    ? $"names no property (one of {string.Join(", ", Properties)})"
                    : $"names {props.Count} properties ({string.Join(", ", props)}); one binding drives one property");
                if (props.Count == 0) return b;
            }
            b.Property = props[0];
            Kanim2Node v = n.Get(b.Property);
            string pp = path + "." + b.Property;
            switch (b.Property)
            {
                case "tint":
                    if (v.Kind == Kanim2Node.NodeKind.Scalar && !v.Quoted && v.Text == "param") b.TintFromParam = true;
                    else b.Ramp = ReadRamp(r, v, pp, 4);
                    break;
                case "scale":
                case "speed":
                case "rotation":
                case "lux":
                case "light_range":
                    b.Ramp = ReadRamp(r, v, pp, 1);
                    break;
                case "light_colour":
                    b.Ramp = ReadRamp(r, v, pp, 4);
                    break;
                case "offset":
                case "stretch":
                    b.Ramp = ReadRamp(r, v, pp, 2);
                    break;
                case "visible":
                    ReadCondition(r, v, pp, b);
                    break;
                case "fx":
                    b.Fx = r.String(v, pp);
                    break;
                case "sound":
                    b.Sound = r.String(v, pp);
                    break;
                case "digits":
                    b.Digits = r.String(v, pp);
                    break;
                case "swap":
                case "anim":
                    b.Map = ReadMap(r, v, pp);
                    break;
                case "frame":
                    if (r.IsMap(v, pp))
                    {
                        r.Keys(v, pp, "anim", "ramp");
                        b.FrameAnim = r.String(v.Get("anim"), pp + ".anim");
                        if (b.FrameAnim == null) r.Err(v, pp + ".anim", "missing");
                        Kanim2Node rn = v.Get("ramp");
                        if (rn != null) b.Ramp = ReadRamp(r, rn, pp + ".ramp", 1);
                    }
                    break;
            }
            b.Ease = r.String(n.Get("ease"), path + ".ease");
            b.Fade = r.OptFloat(n.Get("fade"), path + ".fade");
            Kanim2Node q = n.Get("queue");
            if (q != null && r.Bool(q, path + ".queue", out bool qv)) b.Queue = qv;
            b.FxAnim = r.String(n.Get("fx_anim"), path + ".fx_anim");
            Kanim2Node w = n.Get("fx_when");
            if (w != null)
            {
                b.FxWhenWritten = true;
                ReadCondition(r, w, path + ".fx_when", b);
            }
            q = n.Get("once");
            if (q != null && r.Bool(q, path + ".once", out bool ov)) b.Once = ov;
            q = n.Get("track");
            if (q != null && r.Bool(q, path + ".track", out bool tv)) b.Track = tv;
            b.SoundParam = r.String(n.Get("sound_param"), path + ".sound_param");
            Kanim2Node rr = n.Get("ramp");
            if (rr != null)
            {
                if (b.Property == "sound") b.Ramp = ReadRamp(r, rr, path + ".ramp", 1);
                else b.RampMisplaced = true;
            }
            b.Glyph = r.String(n.Get("glyph"), path + ".glyph");
            return b;
        }

        /// <summary>visible: and fx_when: share one shape: {above: x} for a float param, a value list for an enum.</summary>
        private static void ReadCondition(Kanim2Schema.NodeReader r, Kanim2Node v, string pp, Kanim2Bind b)
        {
            if (v.Kind == Kanim2Node.NodeKind.Map)
            {
                r.Keys(v, pp, "above");
                b.VisibleAbove = r.OptFloat(v.Get("above"), pp + ".above");
                if (!b.VisibleAbove.HasValue) r.Err(v, pp, "a float condition needs above:");
            }
            else b.VisibleValues = r.Strings(v, pp);
        }

        private static List<Kanim2RampPoint> ReadRamp(Kanim2Schema.NodeReader r, Kanim2Node n, string path, int width)
        {
            if (!r.IsList(n, path)) return null;
            var ramp = new List<Kanim2RampPoint>();
            for (int i = 0; i < n.Items.Count; i++)
            {
                Kanim2Node it = n.Items[i];
                string ip = $"{path}[{i}]";
                if (it.Kind != Kanim2Node.NodeKind.List || it.Items.Count != 2)
                {
                    r.Err(it, ip, width == 1 ? "a ramp point is [x, value]" : width == 2 ? "a ramp point is [x, [a, b]]" : "a ramp point is [x, [r, g, b, a]]");
                    continue;
                }
                if (!r.Float(it.Items[0], ip + "[0]", out float x)) continue;
                float[] val;
                if (width == 1)
                {
                    if (!r.Float(it.Items[1], ip + "[1]", out float s)) continue;
                    val = new[] { s };
                }
                else
                {
                    val = r.FloatVec(it.Items[1], ip + "[1]", width);
                    if (val == null) continue;
                }
                ramp.Add(new Kanim2RampPoint { X = x, Value = val });
            }
            return ramp;
        }

        private static List<KeyValuePair<string, string>> ReadMap(Kanim2Schema.NodeReader r, Kanim2Node n, string path)
        {
            if (!r.IsMap(n, path)) return null;
            var map = new List<KeyValuePair<string, string>>();
            foreach (KeyValuePair<string, Kanim2Node> kv in n.Entries)
            {
                string val = r.String(kv.Value, path + "." + kv.Key);
                if (val != null) map.Add(new KeyValuePair<string, string>(kv.Key, val));
            }
            return map;
        }

        // ================================================================== write

        internal static void Write(Kanim2Node root, Kanim2File f)
        {
            if (f.Params.Count > 0)
            {
                Kanim2Node l = Kanim2Node.List();
                foreach (Kanim2Param p in f.Params) l.Add(ParamNode(p));
                root.Add("params", l);
            }
            if (f.Binds.Count > 0)
            {
                Kanim2Node l = Kanim2Node.List();
                foreach (Kanim2Bind b in f.Binds) l.Add(BindNode(b));
                root.Add("bind", l);
            }
        }

        private static Kanim2Node ParamNode(Kanim2Param p)
        {
            Kanim2Node n = Kanim2Node.Map(flow: true);
            n.Add("name", Kanim2Node.Str(p.Name));
            if (p.Source != null) n.Add("source", Kanim2Node.Str(p.Source));
            if (p.Values.Count > 0)
            {
                Kanim2Node vl = Kanim2Node.List(flow: true);
                foreach (string s in p.Values) vl.Add(Kanim2Node.Str(s));
                n.Add("values", vl);
            }
            if (p.Min.HasValue) n.Add("min", Kanim2Node.Float(p.Min.Value));
            if (p.Max.HasValue) n.Add("max", Kanim2Node.Float(p.Max.Value));
            if (p.DefaultName != null) n.Add("default", Kanim2Node.Str(p.DefaultName));
            else if (p.DefaultNumber.HasValue) n.Add("default", Kanim2Node.Float(p.DefaultNumber.Value));
            return n;
        }

        private static Kanim2Node BindNode(Kanim2Bind b)
        {
            Kanim2Node n = Kanim2Node.Map(flow: true);
            n.Add("param", Kanim2Node.Str(b.Param));
            if (b.Symbols.Count > 0)
            {
                Kanim2Node sl = Kanim2Node.List(flow: true);
                foreach (string s in b.Symbols) sl.Add(Kanim2Node.Str(s));
                n.Add("symbols", sl);
            }
            switch (b.Property)
            {
                case "tint":
                    n.Add("tint", b.TintFromParam ? new Kanim2Node { Kind = Kanim2Node.NodeKind.Scalar, Text = "param" } : RampNode(b.Ramp));
                    break;
                case "scale":
                case "speed":
                case "offset":
                case "rotation":
                case "stretch":
                case "lux":
                case "light_colour":
                case "light_range":
                    n.Add(b.Property, RampNode(b.Ramp));
                    break;
                case "visible":
                    n.Add("visible", ConditionNode(b));
                    break;
                case "fx":
                    n.Add("fx", Kanim2Node.Str(b.Fx));
                    if (b.FxAnim != null) n.Add("fx_anim", Kanim2Node.Str(b.FxAnim));
                    if (b.VisibleAbove.HasValue || b.VisibleValues != null) n.Add("fx_when", ConditionNode(b));
                    if (b.Once.HasValue) n.Add("once", Kanim2Node.Bool(b.Once.Value));
                    break;
                case "sound":
                    n.Add("sound", Kanim2Node.Str(b.Sound));
                    if (b.SoundParam != null) n.Add("sound_param", Kanim2Node.Str(b.SoundParam));
                    if (b.Ramp != null) n.Add("ramp", RampNode(b.Ramp));
                    break;
                case "digits":
                    n.Add("digits", Kanim2Node.Str(b.Digits));
                    if (b.Glyph != null) n.Add("glyph", Kanim2Node.Str(b.Glyph));
                    break;
                case "swap":
                case "anim":
                    Kanim2Node m = Kanim2Node.Map(flow: true);
                    foreach (KeyValuePair<string, string> kv in b.Map ?? new List<KeyValuePair<string, string>>()) m.Add(kv.Key, Kanim2Node.Str(kv.Value));
                    n.Add(b.Property, m);
                    break;
                case "frame":
                    Kanim2Node fm = Kanim2Node.Map(flow: true).Add("anim", Kanim2Node.Str(b.FrameAnim));
                    if (b.Ramp != null) fm.Add("ramp", RampNode(b.Ramp));
                    n.Add("frame", fm);
                    break;
            }
            if (b.Ease != null) n.Add("ease", Kanim2Node.Str(b.Ease));
            if (b.Fade.HasValue) n.Add("fade", Kanim2Node.Float(b.Fade.Value));
            if (b.Queue.HasValue) n.Add("queue", Kanim2Node.Bool(b.Queue.Value));
            if (b.Track.HasValue) n.Add("track", Kanim2Node.Bool(b.Track.Value));
            return n;
        }

        private static Kanim2Node ConditionNode(Kanim2Bind b)
        {
            if (b.VisibleAbove.HasValue) return Kanim2Node.Map(flow: true).Add("above", Kanim2Node.Float(b.VisibleAbove.Value));
            Kanim2Node vl = Kanim2Node.List(flow: true);
            foreach (string s in b.VisibleValues ?? new List<string>()) vl.Add(Kanim2Node.Str(s));
            return vl;
        }

        private static Kanim2Node RampNode(List<Kanim2RampPoint> ramp)
        {
            Kanim2Node l = Kanim2Node.List(flow: true);
            foreach (Kanim2RampPoint p in ramp ?? new List<Kanim2RampPoint>())
            {
                Kanim2Node pt = Kanim2Node.List(flow: true).Add(Kanim2Node.Float(p.X));
                pt.Add(p.Value.Length == 1 ? Kanim2Node.Float(p.Value[0]) : Kanim2Node.Floats(true, p.Value));
                l.Add(pt);
            }
            return l;
        }

        // ================================================================== validate

        /// <summary>Meaning checks of params: and bind: (section 9.2), called by Kanim2Validator.Validate with the
        /// file's symbols and anims by hash.</summary>
        internal static void Validate(Kanim2File f, Dictionary<int, Kanim2Symbol> symbols, Dictionary<int, string> banks,
            List<Kanim2Diagnostic> diags)
        {
            var byName = new Dictionary<string, Kanim2Param>(StringComparer.Ordinal);
            for (int i = 0; i < f.Params.Count; i++)
            {
                Kanim2Param p = f.Params[i];
                string pp = $"params[{i}]";
                if (string.IsNullOrEmpty(p.Name)) { if (p.Name != null) Err(diags, p.Line, pp + ".name", "empty"); continue; }
                if (byName.ContainsKey(p.Name)) Err(diags, p.Line, pp + ".name", $"'{p.Name}' is declared twice");
                else byName[p.Name] = p;
                if (p.Source != null && Array.IndexOf(Sources, p.Source) < 0)
                    Err(diags, p.Line, pp + ".source", $"'{p.Source}' (one of {string.Join(", ", Sources)})");
                if (p.IsColour)
                {
                    if (p.IsEnum || p.Min.HasValue || p.Max.HasValue || p.DefaultNumber.HasValue)
                        Err(diags, p.Line, pp, "a storage.colour param takes no values:, min:, max: or default:");
                    continue;
                }
                if (p.Source == CellElement && !p.IsEnum) Err(diags, p.Line, pp + ".values", "cell.element needs values: (the element ids it tells apart)");
                if (p.IsEnum)
                {
                    if (p.Source != null && p.Source != CellElement) Err(diags, p.Line, pp + ".values", $"source {p.Source} is a number; values: belongs to cell.element or a code-set enum");
                    if (p.Min.HasValue || p.Max.HasValue) Err(diags, p.Line, pp, "min:/max: with values: (an enum's range is its index)");
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (string s in p.Values) if (!seen.Add(s)) Err(diags, p.Line, pp + ".values", $"'{s}' is listed twice");
                    if (p.DefaultName != null && !p.Values.Contains(p.DefaultName)) Err(diags, p.Line, pp + ".default", $"'{p.DefaultName}' is not one of values:");
                }
                else
                {
                    if (p.Min.HasValue && p.Max.HasValue && !(p.Min.Value < p.Max.Value)) Err(diags, p.Line, pp, $"min {p.Min.Value} is not below max {p.Max.Value}");
                    if (p.DefaultNumber.HasValue && (p.DefaultNumber.Value < p.Lo || p.DefaultNumber.Value > p.Hi))
                        Warn(diags, p.Line, pp + ".default", $"{p.DefaultNumber.Value} is outside min..max {p.Lo}..{p.Hi}");
                }
            }

            var driven = new Dictionary<string, string>(StringComparer.Ordinal); // "symbol|property" -> param
            for (int i = 0; i < f.Binds.Count; i++)
            {
                Kanim2Bind b = f.Binds[i];
                string bp = $"bind[{i}]";
                if (b.Param == null || b.Property == null) continue;
                if (!byName.TryGetValue(b.Param, out Kanim2Param p)) { Err(diags, b.Line, bp + ".param", $"'{b.Param}' is not declared in params:"); continue; }
                bool needsSymbols = IsSymbolProperty(b.Property);
                if (needsSymbols && b.Symbols.Count == 0) Err(diags, b.Line, bp + ".symbols", $"a {b.Property} binding needs symbols:");
                if (!needsSymbols && b.Symbols.Count > 0) Err(diags, b.Line, bp + ".symbols", $"a {b.Property} binding acts on the whole controller; symbols: does not belong");
                foreach (string s in b.Symbols)
                {
                    if (!symbols.ContainsKey(Kanim2Convert.HashOf(s))) Err(diags, b.Line, bp + ".symbols", $"'{s}' is not a symbol of this file");
                    string key = s.ToLowerInvariant() + "|" + b.Property;
                    if (driven.TryGetValue(key, out string other))
                        Warn(diags, b.Line, bp, $"{b.Property} of '{s}' is also bound to '{other}'; the last value set wins");
                    else driven[key] = b.Param;
                }
                if (p.IsColour && !(b.Property == "tint" && b.TintFromParam))
                    Err(diags, b.Line, bp, $"'{p.Name}' is a colour; its only binding is tint: param");
                if (b.TintFromParam && !p.IsColour) Err(diags, b.Line, bp + ".tint", $"tint: param needs a colour param (source: {StorageColour}); '{p.Name}' is not one");
                if (b.Ramp != null)
                {
                    if (b.Ramp.Count == 0) Err(diags, b.Line, bp, "a ramp needs at least one point");
                    for (int k = 1; k < b.Ramp.Count; k++)
                        if (!(b.Ramp[k].X > b.Ramp[k - 1].X)) Err(diags, b.Line, bp, $"ramp x {b.Ramp[k].X} is not above the previous {b.Ramp[k - 1].X} (points go by rising x)");
                    foreach (Kanim2RampPoint pt in b.Ramp)
                    {
                        if (b.Property == "scale" && pt.Value[0] < 0f) Err(diags, b.Line, bp + ".scale", $"scale {pt.Value[0]} is negative");
                        if (b.Property == "speed" && pt.Value[0] < 0f) Err(diags, b.Line, bp + ".speed", $"speed {pt.Value[0]} is negative");
                        if (b.Property == "frame" && (pt.Value[0] < 0f || pt.Value[0] > 1f)) Warn(diags, b.Line, bp + ".frame.ramp", $"position {pt.Value[0]} is outside 0..1 (clamped)");
                        if ((b.Property == "lux" || b.Property == "light_range") && pt.Value[0] < 0f) Err(diags, b.Line, bp + "." + b.Property, $"{b.Property} {pt.Value[0]} is negative");
                        if (b.Property == "tint" || b.Property == "light_colour")
                            foreach (float c in pt.Value) if (c < 0f || c > 1f) { Warn(diags, b.Line, bp + "." + b.Property, $"channel {c} is outside 0..1 (clamped to a byte)"); break; }
                        if (p.IsEnum && (pt.X < 0f || pt.X > p.Values.Count - 1)) Warn(diags, b.Line, bp, $"ramp x {pt.X} is outside the enum's index 0..{p.Values.Count - 1}");
                    }
                }
                if (b.Ease != null && b.Ease != "linear" && b.Ease != "step") Err(diags, b.Line, bp + ".ease", $"'{b.Ease}' (linear or step)");
                if (b.Ease != null && b.Ramp == null) Err(diags, b.Line, bp + ".ease", "ease: belongs to a ramp");
                if ((b.Fade.HasValue || b.Queue.HasValue) && b.Property != "anim") Err(diags, b.Line, bp, "fade: and queue: belong to an anim binding");
                if (b.Fade.HasValue && !(b.Fade.Value >= 0f && b.Fade.Value < 10f)) Err(diags, b.Line, bp + ".fade", $"{b.Fade.Value} s (0 up to 10)");
                // G3 modifiers belong to one property each (section 14 amendment).
                if ((b.FxAnim != null || b.FxWhenWritten || b.Once.HasValue) && b.Property != "fx") Err(diags, b.Line, bp, "fx_anim:/fx_when:/once: belong to an fx binding");
                if (b.Track.HasValue && b.Property != "lux") Err(diags, b.Line, bp + ".track", "track: belongs to a lux binding");
                if ((b.SoundParam != null || b.RampMisplaced) && b.Property != "sound") Err(diags, b.Line, bp, "sound_param:/ramp: belong to a sound binding");
                if (b.Glyph != null && b.Property != "digits") Err(diags, b.Line, bp + ".glyph", "glyph: belongs to a digits binding");
                switch (b.Property)
                {
                    case "visible":
                    case "fx":
                        string cp = bp + (b.Property == "fx" ? ".fx_when" : ".visible");
                        if (b.Property == "fx")
                        {
                            if (string.IsNullOrEmpty(b.Fx)) Err(diags, b.Line, bp + ".fx", "names no effect kanim");
                            if (string.IsNullOrEmpty(b.FxAnim)) Err(diags, b.Line, bp + ".fx_anim", "an fx binding needs fx_anim: (the anim the effect plays)");
                            if (!b.VisibleAbove.HasValue && b.VisibleValues == null) Err(diags, b.Line, cp, "an fx binding needs fx_when: ({above: x} or a value list)");
                        }
                        if (b.VisibleAbove.HasValue && p.IsEnum) Err(diags, b.Line, cp, "above: needs a float param; an enum lists its values");
                        if (b.VisibleValues != null)
                        {
                            if (!p.IsEnum) Err(diags, b.Line, cp, $"a list of values needs an enum param; '{p.Name}' is a float (use {{above: x}})");
                            else foreach (string s in b.VisibleValues) if (!p.Values.Contains(s)) Err(diags, b.Line, cp, $"'{s}' is not one of {p.Name}'s values");
                        }
                        break;
                    case "sound":
                        if (string.IsNullOrEmpty(b.Sound)) Err(diags, b.Line, bp + ".sound", "names no event");
                        if (string.IsNullOrEmpty(b.SoundParam)) Err(diags, b.Line, bp + ".sound_param", "a sound binding needs sound_param: (the FMOD parameter it writes)");
                        break;
                    case "digits":
                        if (p.IsEnum) { Err(diags, b.Line, bp + ".digits", $"digits needs a float param; '{p.Name}' is an enum"); break; }
                        if (b.Glyph != null && !b.Glyph.Contains("{c}")) { Err(diags, b.Line, bp + ".glyph", "needs {c} where the character goes"); break; }
                        var need = new HashSet<char>("0123456789");
                        bool badFormat = false;
                        foreach (float sample in new[] { p.Lo, p.Hi, 0.5f * (p.Lo + p.Hi), p.Lo < 0f ? -0.5f : 0.5f })
                        {
                            string t = DigitText(b, sample);
                            if (t == null) { badFormat = true; break; }
                            foreach (char c in t) need.Add(c);
                        }
                        if (badFormat) { Err(diags, b.Line, bp + ".digits", $"'{b.Digits}' is not a .NET numeric format"); break; }
                        foreach (char c in need)
                        {
                            if (DigitChars.IndexOf(c) < 0) { Err(diags, b.Line, bp + ".digits", $"'{b.Digits}' prints '{c}'; a readout draws only 0-9 . -"); continue; }
                            string g = GlyphName(b, c);
                            if (!symbols.ContainsKey(Kanim2Convert.HashOf(g))) Err(diags, b.Line, bp + ".glyph", $"glyph '{g}' for '{c}' is not a symbol of this file");
                        }
                        break;
                    case "swap":
                    case "anim":
                        if (!p.IsEnum) { Err(diags, b.Line, bp + "." + b.Property, $"a {b.Property} map needs an enum param; '{p.Name}' is a float"); break; }
                        if (b.Map == null) break;
                        foreach (KeyValuePair<string, string> kv in b.Map)
                        {
                            if (!p.Values.Contains(kv.Key)) Err(diags, b.Line, bp + "." + b.Property, $"'{kv.Key}' is not one of {p.Name}'s values");
                            if (b.Property == "anim")
                            {
                                if (!banks.ContainsKey(KanimBytes.Hash(kv.Value))) Err(diags, b.Line, bp + ".anim", $"'{kv.Value}' is not an anim of this file");
                                continue;
                            }
                            if (!symbols.TryGetValue(Kanim2Convert.HashOf(kv.Value), out Kanim2Symbol src))
                            {
                                Err(diags, b.Line, bp + ".swap", $"source '{kv.Value}' is not a symbol of this file");
                                continue;
                            }
                            // SymbolOverrideController draws an override from page 0 only (section 6 row 10).
                            if (f.Atlas == "keep")
                                foreach (Kanim2SymbolFrame fr in src.Frames)
                                    if ((fr.Page ?? 0) != 0) { Err(diags, b.Line, bp + ".swap", $"source '{kv.Value}' has a frame on page {fr.Page}; a swap source must sit on page 0"); break; }
                        }
                        break;
                    case "frame":
                        if (b.FrameAnim != null && !banks.ContainsKey(KanimBytes.Hash(b.FrameAnim))) Err(diags, b.Line, bp + ".frame.anim", $"'{b.FrameAnim}' is not an anim of this file");
                        break;
                }
            }
        }

        private static void Err(List<Kanim2Diagnostic> d, int line, string path, string msg) =>
            d?.Add(new Kanim2Diagnostic { IsError = true, Line = line, Path = path, Message = msg });

        private static void Warn(List<Kanim2Diagnostic> d, int line, string path, string msg) =>
            d?.Add(new Kanim2Diagnostic { IsError = false, Line = line, Path = path, Message = msg });
    }
}
