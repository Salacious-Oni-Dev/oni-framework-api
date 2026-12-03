using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace OniFramework.Kanim2
{
    /// <summary>
    /// The text layer of kanim2 (by design YAML primary, JSON accepted, one schema): a
    /// small ordered tree that both syntaxes read into and write from, so the schema code (Kanim2Document) never sees
    /// which syntax a file used. Reading goes through YamlDotNet's representation model for both, since JSON is a YAML
    /// flow document; in game that is the YamlDotNet Klei compiles into Assembly-CSharp-firstpass (C34-LOCAL-VERIFY
    /// LV15), in the CLI the YamlDotNet package. Writing is our own emitter, so the layout is deterministic and the
    /// same on every runtime: block style for maps and lists unless a node asks for flow style.
    /// </summary>
    public sealed class Kanim2Node
    {
        public enum NodeKind { Map, List, Scalar }

        public NodeKind Kind;
        /// <summary>Map entries in file order (keys are unique; the reader reports a repeat).</summary>
        public List<KeyValuePair<string, Kanim2Node>> Entries;
        public List<Kanim2Node> Items;
        /// <summary>Scalar text as written (unquoted), null for a YAML/JSON null.</summary>
        public string Text;
        /// <summary>A quoted scalar: always a string. A plain one is read by the schema as the field's type.</summary>
        public bool Quoted;
        /// <summary>Writer hint: emit this map or list on one line.</summary>
        public bool Flow;
        /// <summary>1-based source line, 0 for a node built in memory.</summary>
        public int Line;

        public static Kanim2Node Map(bool flow = false) => new Kanim2Node { Kind = NodeKind.Map, Entries = new List<KeyValuePair<string, Kanim2Node>>(), Flow = flow };
        public static Kanim2Node List(bool flow = false) => new Kanim2Node { Kind = NodeKind.List, Items = new List<Kanim2Node>(), Flow = flow };
        public static Kanim2Node Str(string s) => new Kanim2Node { Kind = NodeKind.Scalar, Text = s, Quoted = true };
        public static Kanim2Node Int(long v) => new Kanim2Node { Kind = NodeKind.Scalar, Text = v.ToString(CultureInfo.InvariantCulture) };
        public static Kanim2Node Float(float v) => new Kanim2Node { Kind = NodeKind.Scalar, Text = Kanim2Float.Format(v) };
        public static Kanim2Node Bool(bool v) => new Kanim2Node { Kind = NodeKind.Scalar, Text = v ? "true" : "false" };
        public static Kanim2Node Null() => new Kanim2Node { Kind = NodeKind.Scalar, Text = null };

        public static Kanim2Node Floats(bool flow, params float[] v)
        {
            Kanim2Node l = List(flow);
            foreach (float f in v) l.Items.Add(Float(f));
            return l;
        }

        public static Kanim2Node Ints(bool flow, params int[] v)
        {
            Kanim2Node l = List(flow);
            foreach (int i in v) l.Items.Add(Int(i));
            return l;
        }

        public Kanim2Node Add(string key, Kanim2Node value)
        {
            Entries.Add(new KeyValuePair<string, Kanim2Node>(key, value));
            return this;
        }

        public Kanim2Node Add(Kanim2Node item)
        {
            Items.Add(item);
            return this;
        }

        public Kanim2Node Get(string key)
        {
            if (Entries == null) return null;
            foreach (var kv in Entries) if (kv.Key == key) return kv.Value;
            return null;
        }

        public bool IsNull => Kind == NodeKind.Scalar && Text == null;
    }

    /// <summary>
    /// float32 text form for kanim2 (C34 2.1 "Floats", 6.2 risk "float formatting on Mono"). Format writes the shortest
    /// decimal that reads back to the same 32 bits through Parse on this runtime: G1..G9 tried in order (G9 always
    /// round-trips a float32), the result rewritten without an exponent when decimal can hold it. Negative zero is
    /// written "-0" by a sign-bit test, because .NET Framework and Mono drop the sign in float.ToString and read
    /// "-0" back as +0 (.NET Core 3.0 changed both); Parse restores it the same way. NaN and infinities use the YAML
    /// core names .nan, .inf and -.inf (no shipped kanim has one; a NaN payload other than the default is refused).
    /// </summary>
    public static class Kanim2Float
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static int Bits(float v) => BitConverter.ToInt32(BitConverter.GetBytes(v), 0);

        public static bool SameBits(float a, float b) => Bits(a) == Bits(b);

        public static string Format(float v)
        {
            if (float.IsNaN(v)) return ".nan";
            if (float.IsPositiveInfinity(v)) return ".inf";
            if (float.IsNegativeInfinity(v)) return "-.inf";
            if (v == 0f) return Bits(v) < 0 ? "-0" : "0";
            int bits = Bits(v);
            for (int p = 1; p <= 9; p++)
            {
                string s = v.ToString("G" + p, Inv);
                if (TryParse(s, out float back) && Bits(back) == bits)
                    return Plain(s);
            }
            return v.ToString("G9", Inv);
        }

        /// <summary>"1E-05" -> "0.00001" when decimal holds the value exactly as written; otherwise unchanged.
        /// The shortened digits are kept, only the exponent goes, so the value read back is the same.</summary>
        private static string Plain(string s)
        {
            if (s.IndexOf('E') < 0) return s;
            if (decimal.TryParse(s, NumberStyles.Float, Inv, out decimal d))
            {
                string t = d.ToString(Inv);
                if (TryParse(t, out float a) && TryParse(s, out float b) && Bits(a) == Bits(b)) return t;
            }
            return s;
        }

        public static bool TryParse(string s, out float v)
        {
            v = 0f;
            if (s == null) return false;
            string t = s.Trim();
            switch (t)
            {
                case ".nan": case ".NaN": case ".NAN": v = float.NaN; return true;
                case ".inf": case ".Inf": case ".INF": case "+.inf": case "+.Inf": case "+.INF": v = float.PositiveInfinity; return true;
                case "-.inf": case "-.Inf": case "-.INF": v = float.NegativeInfinity; return true;
            }
            if (t.Length == 0) return false;
            char c0 = t[0];
            if (!(c0 == '-' || c0 == '+' || c0 == '.' || (c0 >= '0' && c0 <= '9'))) return false;
            if (!float.TryParse(t, NumberStyles.Float, Inv, out v)) return false;
            if (v == 0f && c0 == '-') v = -0f;
            if (v == 0f && c0 == '-' && Bits(v) >= 0) v = BitConverter.ToSingle(BitConverter.GetBytes(unchecked((int)0x80000000)), 0);
            return true;
        }
    }

    /// <summary>Reads YAML or JSON text into a Kanim2Node tree, and writes a tree as YAML or JSON.</summary>
    public static class Kanim2Text
    {
        /// <summary>Parses text (YAML, or JSON, which is a YAML flow document). Null tree plus a message with the
        /// line on a syntax error. Aliases are refused (a kanim2 file has no use for them and they would make one
        /// node appear at two lines).</summary>
        public static Kanim2Node Parse(string text, out string error)
        {
            error = null;
            try
            {
                var stream = new YamlStream();
                stream.Load(new StringReader(text ?? ""));
                if (stream.Documents.Count == 0) { error = "line 1: empty document"; return null; }
                if (stream.Documents.Count > 1) { error = $"line {stream.Documents[1].RootNode.Start.Line}: more than one document"; return null; }
                return Convert(stream.Documents[0].RootNode, ref error);
            }
            catch (YamlException e)
            {
                error = $"line {e.Start.Line}: {e.Message}";
                return null;
            }
        }

        private static Kanim2Node Convert(YamlNode n, ref string error)
        {
            if (error != null) return null;
            int line = (int)n.Start.Line;
            if (n is YamlScalarNode s)
            {
                bool quoted = s.Style == ScalarStyle.SingleQuoted || s.Style == ScalarStyle.DoubleQuoted
                    || s.Style == ScalarStyle.Literal || s.Style == ScalarStyle.Folded;
                string t = s.Value;
                if (!quoted && (t == null || t == "~" || t == "null" || t == "Null" || t == "NULL" || t.Length == 0)) t = null;
                return new Kanim2Node { Kind = Kanim2Node.NodeKind.Scalar, Text = t, Quoted = quoted, Line = line };
            }
            if (n is YamlSequenceNode q)
            {
                var l = new Kanim2Node { Kind = Kanim2Node.NodeKind.List, Items = new List<Kanim2Node>(), Line = line };
                foreach (YamlNode c in q.Children) l.Items.Add(Convert(c, ref error));
                return error == null ? l : null;
            }
            if (n is YamlMappingNode m)
            {
                var map = new Kanim2Node { Kind = Kanim2Node.NodeKind.Map, Entries = new List<KeyValuePair<string, Kanim2Node>>(), Line = line };
                foreach (var kv in m.Children)
                {
                    if (!(kv.Key is YamlScalarNode k) || k.Value == null) { error = $"line {(int)kv.Key.Start.Line}: a map key must be a plain name"; return null; }
                    if (map.Get(k.Value) != null) { error = $"line {(int)kv.Key.Start.Line}: key '{k.Value}' appears twice"; return null; }
                    map.Entries.Add(new KeyValuePair<string, Kanim2Node>(k.Value, Convert(kv.Value, ref error)));
                }
                return error == null ? map : null;
            }
            error = $"line {line}: aliases are not allowed in a kanim2 file";
            return null;
        }

        // ------------------------------------------------------------------ YAML writer

        public static string WriteYaml(Kanim2Node root)
        {
            var sb = new StringBuilder();
            if (root.Kind != Kanim2Node.NodeKind.Map) throw new ArgumentException("the root must be a map");
            YamlMap(sb, root, 0);
            return sb.ToString();
        }

        private static void YamlMap(StringBuilder sb, Kanim2Node map, int indent)
        {
            foreach (var kv in map.Entries)
            {
                sb.Append(' ', indent).Append(YamlKey(kv.Key)).Append(':');
                YamlValueAfterKey(sb, kv.Value, indent);
            }
        }

        private static void YamlValueAfterKey(StringBuilder sb, Kanim2Node v, int indent)
        {
            if (Inline(v))
            {
                sb.Append(' ').Append(YamlInline(v)).Append('\n');
                return;
            }
            sb.Append('\n');
            if (v.Kind == Kanim2Node.NodeKind.Map) YamlMap(sb, v, indent + 2);
            else YamlList(sb, v, indent + 2);
        }

        private static void YamlList(StringBuilder sb, Kanim2Node list, int indent)
        {
            foreach (Kanim2Node item in list.Items)
            {
                sb.Append(' ', indent).Append("- ");
                if (Inline(item)) { sb.Append(YamlInline(item)).Append('\n'); continue; }
                if (item.Kind == Kanim2Node.NodeKind.List)
                {
                    // A block list inside a list: nested dash on the next line.
                    sb.Length -= 1;
                    sb.Append('\n');
                    YamlList(sb, item, indent + 2);
                    continue;
                }
                bool first = true;
                foreach (var kv in item.Entries)
                {
                    if (!first) sb.Append(' ', indent + 2);
                    first = false;
                    sb.Append(YamlKey(kv.Key)).Append(':');
                    YamlValueAfterKey(sb, kv.Value, indent + 2);
                }
            }
        }

        private static bool Inline(Kanim2Node v) =>
            v.Kind == Kanim2Node.NodeKind.Scalar || v.Flow
            || (v.Kind == Kanim2Node.NodeKind.Map && v.Entries.Count == 0)
            || (v.Kind == Kanim2Node.NodeKind.List && v.Items.Count == 0);

        private static string YamlInline(Kanim2Node v)
        {
            switch (v.Kind)
            {
                case Kanim2Node.NodeKind.Scalar:
                    return YamlScalar(v);
                case Kanim2Node.NodeKind.List:
                {
                    var sb = new StringBuilder("[");
                    for (int i = 0; i < v.Items.Count; i++)
                    {
                        if (i > 0) sb.Append(", ");
                        sb.Append(YamlInline(v.Items[i]));
                    }
                    return sb.Append(']').ToString();
                }
                default:
                {
                    var sb = new StringBuilder("{");
                    for (int i = 0; i < v.Entries.Count; i++)
                    {
                        if (i > 0) sb.Append(", ");
                        sb.Append(YamlKey(v.Entries[i].Key)).Append(": ").Append(YamlInline(v.Entries[i].Value));
                    }
                    return sb.Append('}').ToString();
                }
            }
        }

        private static string YamlKey(string k) => PlainSafe(k) ? k : DoubleQuoted(k);

        private static string YamlScalar(Kanim2Node v)
        {
            if (v.Text == null) return "null";
            if (!v.Quoted) return v.Text;
            return PlainSafe(v.Text) && !LooksTyped(v.Text) ? v.Text : DoubleQuoted(v.Text);
        }

        /// <summary>A string a plain YAML scalar keeps exactly, in block and flow context alike: letters, digits and
        /// _ . / - (not leading), no spaces. Anything else is double-quoted.</summary>
        private static bool PlainSafe(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            if (s[0] == '-' || s[0] == '.') return false;
            foreach (char c in s)
                if (!(char.IsLetterOrDigit(c) && c < 128) && c != '_' && c != '.' && c != '/' && c != '-')
                    return false;
            return true;
        }

        /// <summary>Plain text a reader could take for a number, bool or null. kanim2's schema reads each field as its
        /// own type, but other YAML tools do not, so such strings are quoted.</summary>
        private static bool LooksTyped(string s)
        {
            if (Kanim2Float.TryParse(s, out _)) return true;
            switch (s.ToLowerInvariant())
            {
                case "true": case "false": case "yes": case "no": case "on": case "off": case "y": case "n": case "null": case "~":
                    return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ JSON writer

        public static string WriteJson(Kanim2Node root)
        {
            var sb = new StringBuilder();
            Json(sb, root, 0);
            sb.Append('\n');
            return sb.ToString();
        }

        private static void Json(StringBuilder sb, Kanim2Node v, int indent)
        {
            if (v.Kind == Kanim2Node.NodeKind.Scalar) { sb.Append(JsonScalar(v)); return; }
            bool flow = Inline(v);
            bool map = v.Kind == Kanim2Node.NodeKind.Map;
            int n = map ? v.Entries.Count : v.Items.Count;
            sb.Append(map ? '{' : '[');
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(flow ? ", " : ",");
                if (!flow) sb.Append('\n').Append(' ', indent + 2);
                if (map)
                {
                    sb.Append(DoubleQuoted(v.Entries[i].Key)).Append(": ");
                    Json(sb, v.Entries[i].Value, indent + 2);
                }
                else
                    Json(sb, v.Items[i], indent + 2);
            }
            if (!flow && n > 0) sb.Append('\n').Append(' ', indent);
            sb.Append(map ? '}' : ']');
        }

        private static string JsonScalar(Kanim2Node v)
        {
            if (v.Text == null) return "null";
            if (v.Quoted) return DoubleQuoted(v.Text);
            // JSON has no NaN or infinity; kanim2 writes them as YAML names in a string, which the schema reads back.
            if (v.Text == ".nan" || v.Text == ".inf" || v.Text == "-.inf") return DoubleQuoted(v.Text);
            return v.Text;
        }

        /// <summary>A double-quoted scalar valid in both YAML and JSON.</summary>
        private static string DoubleQuoted(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20 || c == 0x7f) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }
    }
}
