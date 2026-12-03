using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
// The game has a global-namespace Expression (Assembly-CSharp, a face expression Resource) that wins over
// the using import, so the expression-tree type is named through this alias.
using LinqExpr = System.Linq.Expressions.Expression;
using System.Reflection;
using System.Text;

namespace OniFramework.Studio
{
    /// <summary>
    /// Building logic editor runtime, game-free part: it lets the studio create a whole building. A building's rules are a flow chart saved as DATA in
    /// livedev-buildings/&lt;Id&gt;.logic beside the clone definition (KanimClones), compiled once into delegates and run
    /// on the 200 ms sim tick by LogicGraphRunner. No compiler, no generated C#. This file holds the node catalog, the text
    /// format, validation and the compiler; everything the game owns goes through <see cref="IHost"/>, so the offline
    /// test (tests/logic-graph) runs it without the game.
    /// </summary>
    public static class LogicGraph
    {
        public const string Header = "# LiveDev building logic (LogicGraph 1): node <id> <Kind> x= y= params..., wire <node>.<out> <node>.<in>";

        public enum PortType { Number, Bool }

        public sealed class PortSpec
        {
            public readonly string Name;
            public readonly PortType Type;
            /// <summary>The value of an input nothing is wired to; a param with the same name overrides it.</summary>
            public readonly float Default;
            public PortSpec(string name, PortType type, float def = 0f) { Name = name; Type = type; Default = def; }
        }

        public sealed class ParamSpec
        {
            public readonly string Name, Default;
            public readonly string[] Choices;
            public readonly bool Numeric;
            /// <summary>The value is an element ID (SimHashes name); the canvas shows the game's element list for it.</summary>
            public bool IsElement;
            public ParamSpec(string name, string def, bool numeric = false, params string[] choices)
            { Name = name; Default = def; Numeric = numeric; Choices = choices != null && choices.Length > 0 ? choices : null; }
        }

        public sealed class KindSpec
        {
            public string Kind, Title, Group, Help;
            public PortSpec[] In = new PortSpec[0], Out = new PortSpec[0];
            public ParamSpec[] Params = new ParamSpec[0];
            public PortSpec InPort(string n) => In.FirstOrDefault(p => p.Name == n);
            public PortSpec OutPort(string n) => Out.FirstOrDefault(p => p.Name == n);
            public ParamSpec Param(string n) => Params.FirstOrDefault(p => p.Name == n);
        }

        private static PortSpec N(string n, float d = 0f) => new PortSpec(n, PortType.Number, d);
        private static PortSpec B(string n, bool d = false) => new PortSpec(n, PortType.Bool, d ? 1f : 0f);
        private static PortSpec[] Ps(params PortSpec[] p) => p;
        private static ParamSpec El(string name, string def) => new ParamSpec(name, def) { IsElement = true };
        private static ParamSpec Nu(string name, string def) => new ParamSpec(name, def, true);

        public static readonly string[] States = { "overheated", "broken", "enabled", "operated" };

        public static readonly string[] CompareOps = { ">", ">=", "<", "<=", "==", "!=" };
        public static readonly string[] MathOps = { "+", "-", "x", "/", "min", "max", "round", "abs" };

        /// <summary>The node vocabulary, in palette order. Groups: Trigger, Read, Logic, Do.</summary>
        public static readonly KindSpec[] Kinds =
        {
            new KindSpec { Kind = "EveryTick", Title = "Every tick", Group = "Trigger", Help = "true on every 200 ms tick", Out = Ps(B("fire")) },
            new KindSpec { Kind = "EverySeconds", Title = "Every N seconds", Group = "Trigger", Help = "true once every N seconds",
                Out = Ps(B("fire")), Params = new[] { new ParamSpec("seconds", "1", true) } },
            new KindSpec { Kind = "PortChanged", Title = "Port changed", Group = "Trigger", Help = "true on the tick an automation input's signal changes",
                Out = Ps(B("fire"), N("value")), Params = new[] { new ParamSpec("port", "LogicOperational") } },
            new KindSpec { Kind = "StorageChanged", Title = "Storage changed", Group = "Trigger", Help = "true on the tick the kg of an element in storage changes (empty = all)",
                Out = Ps(B("fire"), N("kg")), Params = new[] { El("element", "") } },
            new KindSpec { Kind = "BecameOperational", Title = "Starts / stops", Group = "Trigger", Help = "started: true on the tick the building can run again; stopped: on the tick it can't",
                Out = Ps(B("started"), B("stopped")) },
            new KindSpec { Kind = "WorkDone", Title = "Dupe work done", Group = "Trigger", Help = "true on the tick a duplicant finishes working the building",
                Out = Ps(B("fire"), N("count")) },

            new KindSpec { Kind = "PortIn", Title = "Port signal", Group = "Read", Help = "the signal on an automation input port",
                Out = Ps(N("value")), Params = new[] { new ParamSpec("port", "LogicOperational") } },
            new KindSpec { Kind = "StorageMass", Title = "Storage mass", Group = "Read", Help = "kg of one element in the building's storage (empty = all)",
                Out = Ps(N("kg")), Params = new[] { El("element", "") } },
            new KindSpec { Kind = "Temperature", Title = "Temperature", Group = "Read", Help = "the building's temperature in °C", Out = Ps(N("celsius")) },
            new KindSpec { Kind = "Operational", Title = "Operational", Group = "Read", Help = "true while the building can run (power, pipes, enabled)", Out = Ps(B("on")) },
            new KindSpec { Kind = "PipeIn", Title = "Pipe in", Group = "Read", Help = "kg waiting in the building's input pipe (liquid or gas, as the base building has); element empty = any",
                Out = Ps(N("kg"), B("connected")), Params = new[] { El("element", "") } },
            new KindSpec { Kind = "PipeOut", Title = "Pipe out", Group = "Read", Help = "kg in the building's output pipe; blocked = no pipe or the pipe is full",
                Out = Ps(N("kg"), B("blocked"), B("connected")) },
            new KindSpec { Kind = "Power", Title = "Power", Group = "Read", Help = "powered: the circuit gives the building power; watts: what it uses now",
                Out = Ps(B("powered"), N("watts")) },
            new KindSpec { Kind = "State", Title = "Building state", Group = "Read", Help = "overheated, broken, enabled (its Enable button) or operated (a duplicant is working it)",
                Out = Ps(B("on")), Params = new[] { new ParamSpec("which", "overheated", false, States) } },
            new KindSpec { Kind = "BatteryCharge", Title = "Battery charge", Group = "Read", Help = "stored power, 0-100 %", Out = Ps(N("percent")) },
            new KindSpec { Kind = "Timer", Title = "Timer", Group = "Read", Help = "seconds the input has been true without a break (0 while false)",
                In = Ps(B("run")), Out = Ps(N("seconds")) },
            new KindSpec { Kind = "Variable", Title = "Variable", Group = "Read", Help = "a named number (as set last tick)",
                Out = Ps(N("value")), Params = new[] { new ParamSpec("name", "v") } },
            new KindSpec { Kind = "Number", Title = "Number", Group = "Read", Help = "a fixed number",
                Out = Ps(N("value")), Params = new[] { new ParamSpec("value", "0", true) } },

            new KindSpec { Kind = "Compare", Title = "Compare", Group = "Logic", Help = "a op b",
                In = Ps(N("a"), N("b")), Out = Ps(B("result")),
                Params = new[] { new ParamSpec("op", ">", false, CompareOps), new ParamSpec("b", "0", true) } },
            new KindSpec { Kind = "And", Title = "And", Group = "Logic", Help = "true when both are true", In = Ps(B("a"), B("b")), Out = Ps(B("result")) },
            new KindSpec { Kind = "Or", Title = "Or", Group = "Logic", Help = "true when either is true", In = Ps(B("a"), B("b")), Out = Ps(B("result")) },
            new KindSpec { Kind = "Not", Title = "Not", Group = "Logic", Help = "the opposite", In = Ps(B("a")), Out = Ps(B("result")) },
            new KindSpec { Kind = "Math", Title = "Math", Group = "Logic", Help = "a op b (round and abs use a only; round = to even, like Mathf.RoundToInt)",
                In = Ps(N("a"), N("b")), Out = Ps(N("result")),
                Params = new[] { new ParamSpec("op", "+", false, MathOps), new ParamSpec("b", "0", true) } },
            new KindSpec { Kind = "Select", Title = "Choose", Group = "Logic", Help = "a when the condition is true, else b",
                In = Ps(B("if"), N("a"), N("b")), Out = Ps(N("result")),
                Params = new[] { new ParamSpec("a", "1", true), new ParamSpec("b", "0", true) } },
            new KindSpec { Kind = "Latch", Title = "Latch", Group = "Logic", Help = "off: turns on when set is true; on: turns off when reset is true",
                In = Ps(B("set"), B("reset")), Out = Ps(B("on")) },
            new KindSpec { Kind = "Counter", Title = "Counter", Group = "Logic", Help = "counts each time count turns true; reset sets it to 0",
                In = Ps(B("count"), B("reset")), Out = Ps(N("value")) },
            new KindSpec { Kind = "CallCSharp", Title = "C# method", Group = "Logic",
                Help = "result = a public static method of the building's code (Building Code > Build): method = Type.Method; it returns a number or bool and takes up to 3 numbers (a, b, c), optionally after the building itself (first parameter of type KMonoBehaviour, or any type the building is); ok = it ran",
                In = Ps(N("a"), N("b"), N("c")), Out = Ps(N("result"), B("ok")),
                Params = new[] { new ParamSpec("method", "ChartCode.Run"), Nu("a", "0"), Nu("b", "0"), Nu("c", "0") } },

            new KindSpec { Kind = "SetPort", Title = "Set port output", Group = "Do", Help = "sends value on an automation output port while when is true",
                In = Ps(N("value"), B("when", true)), Params = new[] { new ParamSpec("port", "LogicPort") } },
            new KindSpec { Kind = "SetOperational", Title = "Allow running", Group = "Do", Help = "the building runs only while this is true", In = Ps(B("on", true)) },
            new KindSpec { Kind = "SetLight", Title = "Light", Group = "Do", Help = "the building's light on or off", In = Ps(B("on", true)) },
            new KindSpec { Kind = "PlayAnim", Title = "Play animation", Group = "Do", Help = "plays an animation each time when turns true",
                In = Ps(B("when", true)), Params = new[] { new ParamSpec("anim", "on"), new ParamSpec("loop", "yes", false, "yes", "no") } },
            new KindSpec { Kind = "Emit", Title = "Emit element", Group = "Do", Help = "releases kg/s of an element into the building's cell while when is true",
                In = Ps(B("when", true)),
                Params = new[] { El("element", "Oxygen"), Nu("kgPerSecond", "0.1"), Nu("celsius", "20") } },
            new KindSpec { Kind = "TakeFromPipe", Title = "Take from pipe", Group = "Do", Help = "moves up to kg/s from the input pipe into storage while when is true (element empty = any); kg = moved this tick",
                In = Ps(B("when", true)), Out = Ps(N("kg")), Params = new[] { El("element", ""), Nu("kgPerSecond", "1") } },
            new KindSpec { Kind = "PutIntoPipe", Title = "Put into pipe", Group = "Do", Help = "moves up to kg/s of an element from storage into the output pipe while when is true; kg = moved this tick",
                In = Ps(B("when", true)), Out = Ps(N("kg")), Params = new[] { El("element", "Oxygen"), Nu("kgPerSecond", "1") } },
            new KindSpec { Kind = "Consume", Title = "Consume", Group = "Do", Help = "removes kg/s of an element from storage while when is true; ok = there was enough",
                In = Ps(B("when", true)), Out = Ps(B("ok")), Params = new[] { El("element", "Water"), Nu("kgPerSecond", "0.1") } },
            new KindSpec { Kind = "Convert", Title = "Convert", Group = "Do", Help = "while when is true turns from kg/s in storage into to kg/s (slower when short), put into storage or the building's cell; running = it converted this tick",
                In = Ps(B("when", true)), Out = Ps(B("running")),
                Params = new[] { El("from", "Water"), Nu("fromKgPerSecond", "1"), El("to", "Oxygen"), Nu("toKgPerSecond", "0.888"),
                                 Nu("celsius", "30"), new ParamSpec("into", "cell", false, "cell", "storage") } },
            new KindSpec { Kind = "UsePower", Title = "Use power", Group = "Do", Help = "draws watts from the circuit while on is true (the building needs a power port)",
                In = Ps(B("on", true)), Params = new[] { Nu("watts", "120") } },
            new KindSpec { Kind = "MakePower", Title = "Make power", Group = "Do", Help = "puts watts onto the circuit while on is true (the building needs a generator port)",
                In = Ps(B("on", true)), Params = new[] { Nu("watts", "400") } },
            new KindSpec { Kind = "ShowStatus", Title = "Show status", Group = "Do", Help = "shows text in the building's status list while when is true",
                In = Ps(B("when", true)), Params = new[] { new ParamSpec("text", "Working") } },
            new KindSpec { Kind = "SetVariable", Title = "Set variable", Group = "Do", Help = "stores value under a name while when is true",
                In = Ps(N("value"), B("when", true)), Params = new[] { new ParamSpec("name", "v") } },
        };

        public static KindSpec Spec(string kind) => Kinds.FirstOrDefault(k => k.Kind == kind);

        public sealed class Node
        {
            public string Id, Kind;
            public float X, Y;
            public readonly Dictionary<string, string> P = new Dictionary<string, string>(StringComparer.Ordinal);

            public string Param(string name)
            {
                if (P.TryGetValue(name, out string v)) return v;
                ParamSpec s = Spec(Kind)?.Param(name);
                return s?.Default ?? "";
            }
        }

        public sealed class Wire
        {
            public string From, Out, To, In;
            public override string ToString() => $"{From}.{Out} -> {To}.{In}";
        }

        public sealed class Graph
        {
            public readonly List<Node> Nodes = new List<Node>();
            public readonly List<Wire> Wires = new List<Wire>();
            public Node Find(string id) => Nodes.FirstOrDefault(n => n.Id == id);
        }

        // ---------------------------------------------------------------- text format

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static string F(float v) => v.ToString("0.######", Inv);

        public static bool Num(string s, out float v) => float.TryParse(s, NumberStyles.Float, Inv, out v);

        private static string Quote(string v) =>
            v.Length > 0 && v.All(c => !char.IsWhiteSpace(c) && c != '"' && c != '#') ? v : "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        /// <summary>Words of one line: whitespace-separated, "..." keeps spaces (\" and \\ inside), # outside quotes ends it.</summary>
        private static List<string> Words(string line)
        {
            var w = new List<string>();
            var sb = new StringBuilder();
            bool q = false, any = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (q)
                {
                    if (c == '\\' && i + 1 < line.Length) { sb.Append(line[++i]); continue; }
                    if (c == '"') { q = false; continue; }
                    sb.Append(c);
                    continue;
                }
                if (c == '"') { q = true; any = true; continue; }
                if (c == '#') break;
                if (char.IsWhiteSpace(c))
                {
                    if (any) { w.Add(sb.ToString()); sb.Clear(); any = false; }
                    continue;
                }
                sb.Append(c);
                any = true;
            }
            if (any) w.Add(sb.ToString());
            return w;
        }

        public static string Write(Graph g)
        {
            var sb = new StringBuilder(Header).Append('\n');
            foreach (Node n in g.Nodes)
            {
                sb.Append("node ").Append(n.Id).Append(' ').Append(n.Kind).Append(" x=").Append(F(n.X)).Append(" y=").Append(F(n.Y));
                foreach (KeyValuePair<string, string> kv in n.P.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    sb.Append(' ').Append(kv.Key).Append('=').Append(Quote(kv.Value));
                sb.Append('\n');
            }
            foreach (Wire w in g.Wires) sb.Append("wire ").Append(w.From).Append('.').Append(w.Out).Append(' ').Append(w.To).Append('.').Append(w.In).Append('\n');
            return sb.ToString();
        }

        /// <summary>Reads the text format; a bad line is skipped and reported in <paramref name="errors"/>.</summary>
        public static Graph Parse(string text, List<string> errors)
        {
            var g = new Graph();
            string[] lines = (text ?? "").Replace("\r", "").Split('\n');
            for (int li = 0; li < lines.Length; li++)
            {
                List<string> w = Words(lines[li]);
                if (w.Count == 0) continue;
                string at = "line " + (li + 1) + ": ";
                if (w[0] == "node" && w.Count >= 3)
                {
                    var n = new Node { Id = w[1], Kind = w[2] };
                    for (int i = 3; i < w.Count; i++)
                    {
                        int eq = w[i].IndexOf('=');
                        if (eq <= 0) { errors?.Add(at + "expected key=value, got " + w[i]); continue; }
                        string k = w[i].Substring(0, eq), v = w[i].Substring(eq + 1);
                        if (k == "x") Num(v, out n.X);
                        else if (k == "y") Num(v, out n.Y);
                        else n.P[k] = v;
                    }
                    if (g.Find(n.Id) != null) { errors?.Add(at + "node id " + n.Id + " used twice"); continue; }
                    g.Nodes.Add(n);
                }
                else if (w[0] == "wire" && w.Count == 3)
                {
                    int a = w[1].IndexOf('.'), b = w[2].IndexOf('.');
                    if (a <= 0 || b <= 0) { errors?.Add(at + "expected wire node.port node.port"); continue; }
                    g.Wires.Add(new Wire { From = w[1].Substring(0, a), Out = w[1].Substring(a + 1), To = w[2].Substring(0, b), In = w[2].Substring(b + 1) });
                }
                else errors?.Add(at + "expected node or wire: " + lines[li].Trim());
            }
            return g;
        }

        // ---------------------------------------------------------------- validation

        /// <summary>A Bool output may feed a Number input (true = 1, like an automation signal); a Number never feeds a Bool
        /// (compare it first).</summary>
        public static bool Fits(PortType from, PortType to) => from == to || (from == PortType.Bool && to == PortType.Number);

        /// <summary>Why the wire cannot be added to <paramref name="g"/>, or null when it can (the canvas asks before it draws).</summary>
        public static string CanWire(Graph g, Wire w)
        {
            Node a = g.Find(w.From), b = g.Find(w.To);
            if (a == null || b == null) return "no node " + (a == null ? w.From : w.To);
            if (a == b) return "a node cannot feed itself";
            PortSpec o = Spec(a.Kind)?.OutPort(w.Out), i = Spec(b.Kind)?.InPort(w.In);
            if (o == null) return $"{a.Kind} has no output {w.Out}";
            if (i == null) return $"{b.Kind} has no input {w.In}";
            if (!Fits(o.Type, i.Type)) return $"a {o.Type} output cannot feed a {i.Type} input (use Compare)";
            if (g.Wires.Any(x => x != w && x.To == w.To && x.In == w.In)) return $"{w.To}.{w.In} already has a wire";
            if (Reaches(g, w.To, w.From, w)) return "that wire would make a loop (use a Variable or a Latch to carry a value to the next tick)";
            return null;
        }

        private static bool Reaches(Graph g, string from, string to, Wire extra)
        {
            var seen = new HashSet<string>();
            var stack = new Stack<string>();
            stack.Push(from);
            while (stack.Count > 0)
            {
                string id = stack.Pop();
                if (id == to) return true;
                if (!seen.Add(id)) continue;
                foreach (Wire x in g.Wires) if (x != extra && x.From == id) stack.Push(x.To);
            }
            return false;
        }

        /// <summary>Every problem in the graph; empty = it compiles.</summary>
        public static List<string> Validate(Graph g)
        {
            var e = new List<string>();
            foreach (Node n in g.Nodes)
            {
                KindSpec s = Spec(n.Kind);
                if (s == null) { e.Add($"{n.Id}: unknown node kind {n.Kind}"); continue; }
                foreach (KeyValuePair<string, string> kv in n.P)
                {
                    ParamSpec p = s.Param(kv.Key);
                    if (p == null) { e.Add($"{n.Id}: {n.Kind} has no setting {kv.Key}"); continue; }
                    if (p.Numeric && !Num(kv.Value, out _)) e.Add($"{n.Id}: {kv.Key} must be a number, got {kv.Value}");
                    if (p.Choices != null && Array.IndexOf(p.Choices, kv.Value) < 0) e.Add($"{n.Id}: {kv.Key} must be one of {string.Join(" ", p.Choices)}");
                }
                if (n.Kind == "CallCSharp" && SplitMethod(n.Param("method"), out _, out _) != null)
                    e.Add($"{n.Id}: {SplitMethod(n.Param("method"), out _, out _)}");
            }
            foreach (Wire w in g.Wires)
            {
                string why = CanWire(g, w);
                if (why != null && !why.StartsWith("that wire would make a loop", StringComparison.Ordinal)) e.Add(w + ": " + why);
            }
            if (e.Count == 0 && Order(g) == null) e.Add("the wires make a loop");
            return e;
        }

        /// <summary>Nodes in wire order (every node after the nodes feeding it, ties in file order), or null on a loop.</summary>
        public static List<Node> Order(Graph g)
        {
            var indeg = g.Nodes.ToDictionary(n => n.Id, n => 0);
            foreach (Wire w in g.Wires) if (indeg.ContainsKey(w.To) && indeg.ContainsKey(w.From)) indeg[w.To]++;
            var order = new List<Node>();
            var done = new HashSet<string>();
            while (order.Count < g.Nodes.Count)
            {
                Node next = g.Nodes.FirstOrDefault(n => !done.Contains(n.Id) && indeg[n.Id] == 0);
                if (next == null) return null;
                done.Add(next.Id);
                order.Add(next);
                foreach (Wire w in g.Wires) if (w.From == next.Id && indeg.ContainsKey(w.To)) indeg[w.To]--;
            }
            return order;
        }

        // ---------------------------------------------------------------- compile + run

        /// <summary>What the graph reads from and does to its building. The game side is LogicGraphRunner.</summary>
        public interface IHost
        {
            float PortIn(string port);
            float StorageKg(string element);
            float Celsius();
            bool Operational();
            float ChargePercent();
            void SetPort(string port, int value);
            void SetOperational(bool on);
            void SetLight(bool on);
            void PlayAnim(string anim, bool loop);
            void Emit(string element, float kg, float celsius);
            /// <summary>kg in the input (true) or output (false) pipe cell; element "" = any.</summary>
            float PipeKg(bool input, string element);
            bool PipeConnected(bool input);
            bool PipeFull(bool input);
            /// <summary>Input pipe -> storage, at most kg; returns kg moved.</summary>
            float TakeFromPipe(string element, float kg);
            /// <summary>Storage -> output pipe, at most kg of the element; returns kg moved.</summary>
            float PutIntoPipe(string element, float kg);
            bool Powered();
            float Watts();
            void UsePower(bool on, float watts);
            void MakePower(float joules);
            /// <summary>Removes at most kg of the element from storage; returns kg removed.</summary>
            float Consume(string element, float kg);
            void Store(string element, float kg, float celsius);
            /// <summary>One of <see cref="States"/>.</summary>
            bool State(string which);
            /// <summary>Duplicant work completions so far (counts up).</summary>
            int WorkDone();
            void ShowStatus(string key, string text, bool on);
        }

        /// <summary>Debug support: a Program's trace and input readers, kept beside it in a weak
        /// table (Trace.Of) and on Program.T. Compile registers every node input (Ins, "node.port" -> its Values slot);
        /// while On, each tick logs on/off outputs that changed, number outputs too when Numbers is set, and Do blocks
        /// starting or stopping, at most Max lines with their tick.</summary>
        public sealed class Trace
        {
            public const int Max = 400;
            public bool On, Numbers;
            public readonly List<string> Lines = new List<string>();
            public readonly Dictionary<string, int> Ins = new Dictionary<string, int>(StringComparer.Ordinal);
            public float[] Prev = new float[0];
            public Program P;
            // Per node row (Program.Code order): output slots, which are on/off, their names, Do group, ran last tick.
            public int[][] OutSlots;
            public bool[][] OutBool;
            public string[][] OutNames;
            public bool[] DoGroup, Ran;
            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Program, Trace> table =
                new System.Runtime.CompilerServices.ConditionalWeakTable<Program, Trace>();

            /// <summary>The trace of a program, or null for one compiled before the debug build.</summary>
            public static Trace Of(Program p)
            {
                if (p == null) return null;
                return table.TryGetValue(p, out Trace t) ? t : null;
            }

            public static Trace For(Program p) => table.GetValue(p, _ => new Trace());

            /// <summary>The value an input reads now (its wire's source, else its setting or default), NaN when unknown.</summary>
            public float In(string nodePort) => P != null && Ins.TryGetValue(nodePort, out int i) ? P.Values[i] : float.NaN;

            public void Start(Program p)
            {
                Prev = (float[])p.Values.Clone();
                On = true;
                Add(p, "trace started");
            }

            public void Stop(Program p)
            {
                if (On) Add(p, "trace stopped");
                On = false;
            }

            /// <summary>After node <paramref name="row"/> ran, while On: log its on/off outputs that changed (numbers too when
            /// asked) and a Do block starting or stopping.</summary>
            public void After(Program p, int row)
            {
                int[] slots = OutSlots[row];
                for (int k = 0; k < slots.Length; k++)
                {
                    float now = p.Values[slots[k]], was = Prev[slots[k]];
                    if (now == was) continue;
                    Prev[slots[k]] = now;
                    if (!OutBool[row][k] && !Numbers) continue;
                    Add(p, p.Ids[row] + "." + OutNames[row][k] + (OutBool[row][k] ? (now != 0f ? " on" : " off") : " " + F(was) + " -> " + F(now)));
                }
                if (DoGroup[row])
                {
                    bool r = p.FiredAt[row] == p.Ticks;
                    if (r != Ran[row]) Add(p, p.Ids[row] + (r ? " ran" : " stopped running"));
                    Ran[row] = r;
                }
            }

            public void Add(Program p, string s)
            {
                Lines.Add("t" + p.Ticks + "  " + s);
                if (Lines.Count > Max) Lines.RemoveRange(0, Lines.Count - Max);
            }
        }

        /// <summary>Chart test mode: a pretend building with no game behind
        /// it, so Why and Trace work before a copy is placed. The inputs are set by hand (<see cref="Inputs"/>, Get/Set by key);
        /// the Do blocks act on it as the game would on a real one: storage and pipes keep their kg (Take, Put, Consume,
        /// Convert, Store move mass, nothing is created or lost except Emit, which counts what left into the cell), Allow
        /// running gates Operational, Use power gives watts only while powered. The input pipe refills to its kg every tick.
        /// Nothing in the colony changes. A new type, so it arrives by EnC.</summary>
        public sealed class TestHost : IHost
        {
            public readonly Dictionary<string, float> Ports = new Dictionary<string, float>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Sent = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, float> Storage = new Dictionary<string, float>(StringComparer.Ordinal);
            public readonly Dictionary<string, float> Emitted = new Dictionary<string, float>(StringComparer.Ordinal);
            public readonly Dictionary<string, float> PipeOutKg = new Dictionary<string, float>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> Status = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly HashSet<string> States = new HashSet<string>(StringComparer.Ordinal) { "enabled" };
            public float Temp = 20f, Charge, PipeInKg, PipeInRefill, PipeOutMax = 10f, UsedWatts, Joules;
            public string PipeInElement = "Water";
            public bool CanRun = true, Allow = true, PoweredIn = true, InConnected = true, OutConnected = true, PowerOn, Light;
            public string Anim = "";
            public int Work;

            /// <summary>One tick of the pretend building: the input pipe refills, the output pipe empties down the line, the
            /// chart runs once (0.2 s).</summary>
            public void Step(Program p)
            {
                PipeInKg = InConnected ? PipeInRefill : 0f;
                PipeOutKg.Clear();
                p.Tick(0.2f);
            }

            public float PortIn(string port) => Ports.TryGetValue(port, out float v) ? v : 0f;
            public float StorageKg(string element) => string.IsNullOrEmpty(element) ? Storage.Values.Sum() : Kg(element);
            public float Celsius() => Temp;
            public bool Operational() => CanRun && Allow && !States.Contains("broken") && !States.Contains("overheated") && States.Contains("enabled");
            public float ChargePercent() => Charge;
            public void SetPort(string port, int value) => Sent[port] = value;
            public void SetOperational(bool on) => Allow = on;
            public void SetLight(bool on) => Light = on;
            public void PlayAnim(string anim, bool loop) => Anim = anim + (loop ? " (loop)" : " (once)");
            public void Emit(string element, float kg, float celsius) { if (kg > 0f) Emitted[element] = (Emitted.TryGetValue(element, out float e) ? e : 0f) + kg; }
            public float PipeKg(bool input, string element)
            {
                if (input) return string.IsNullOrEmpty(element) || element == PipeInElement ? PipeInKg : 0f;
                return string.IsNullOrEmpty(element) ? PipeOutKg.Values.Sum() : (PipeOutKg.TryGetValue(element, out float k) ? k : 0f);
            }
            public bool PipeConnected(bool input) => input ? InConnected : OutConnected;
            public bool PipeFull(bool input) => input ? false : PipeOutKg.Values.Sum() >= PipeOutMax;
            public float TakeFromPipe(string element, float kg)
            {
                if (!InConnected || kg <= 0f || PipeInKg <= 0f) return 0f;
                if (!string.IsNullOrEmpty(element) && element != PipeInElement) return 0f;
                float m = Math.Min(kg, PipeInKg);
                PipeInKg -= m;
                Add(PipeInElement, m);
                return m;
            }
            public float PutIntoPipe(string element, float kg)
            {
                if (!OutConnected || kg <= 0f || string.IsNullOrEmpty(element)) return 0f;
                float m = Math.Min(Math.Min(kg, Kg(element)), PipeOutMax - PipeOutKg.Values.Sum());
                if (m <= 0f) return 0f;
                Add(element, -m);
                PipeOutKg[element] = (PipeOutKg.TryGetValue(element, out float k) ? k : 0f) + m;
                return m;
            }
            public bool Powered() => PoweredIn;
            public float Watts() => PowerOn && PoweredIn ? UsedWatts : 0f;
            public void UsePower(bool on, float watts) { PowerOn = on; UsedWatts = watts; }
            public void MakePower(float joules) { if (joules > 0f) Joules += joules; }
            public float Consume(string element, float kg)
            {
                if (string.IsNullOrEmpty(element) || kg <= 0f) return 0f;
                float m = Math.Min(kg, Kg(element));
                Add(element, -m);
                return m;
            }
            public void Store(string element, float kg, float celsius) { if (!string.IsNullOrEmpty(element) && kg > 0f) Add(element, kg); }
            public bool State(string which) => States.Contains(which);
            public int WorkDone() => Work;
            public void ShowStatus(string key, string text, bool on) { if (on) Status[key] = text; else Status.Remove(key); }

            private float Kg(string el) => Storage.TryGetValue(el, out float k) ? k : 0f;
            private void Add(string el, float kg)
            {
                float v = Kg(el) + kg;
                if (v <= 1e-6f) Storage.Remove(el); else Storage[el] = v;
            }

            /// <summary>One hand-set input of the pretend building: its key for Get/Set, what the pane calls it, on/off or a
            /// number (or an element name for "pipein.element").</summary>
            public sealed class Input
            {
                public string Key, Label;
                public bool IsBool, IsText;
            }

            /// <summary>The inputs the chart reads, in palette order, each once: ports by ID, storage kg by element (every
            /// element a block names; "storage." when a block reads all storage), temperature, can run, power, battery,
            /// pipes, building states. Dupe work is a button (Work), not an input.</summary>
            public static List<Input> Inputs(Graph g)
            {
                var list = new List<Input>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                void Add(string key, string label, bool isBool, bool isText = false)
                {
                    if (seen.Add(key)) list.Add(new Input { Key = key, Label = label, IsBool = isBool, IsText = isText });
                }
                bool anyPower = false;
                foreach (Node n in g.Nodes)
                {
                    switch (n.Kind)
                    {
                        case "PortIn": case "PortChanged": Add("port." + n.Param("port"), "port " + n.Param("port") + " signal", false); break;
                        case "StorageMass": case "StorageChanged": case "Consume": case "PutIntoPipe":
                            Add("storage." + n.Param("element"), n.Param("element").Length > 0 ? "storage kg of " + n.Param("element") : "storage kg (any element)", false); break;
                        case "Convert": Add("storage." + n.Param("from"), "storage kg of " + n.Param("from"), false); break;
                        case "Temperature": Add("celsius", "temperature °C", false); break;
                        case "Operational": case "BecameOperational": Add("canrun", "can run (pipes, enabled, nothing else stops it)", true); break;
                        case "Power": case "UsePower": anyPower = true; break;
                        case "BatteryCharge": Add("charge", "battery charge %", false); break;
                        case "PipeIn": case "TakeFromPipe":
                            Add("pipein.connected", "input pipe connected", true);
                            Add("pipein.kg", "input pipe kg arriving each tick", false);
                            Add("pipein.element", "input pipe element", false, true); break;
                        case "PipeOut":
                            Add("pipeout.connected", "output pipe connected", true);
                            Add("pipeout.max", "output pipe holds kg (full at)", false); break;
                        case "State": Add("state." + n.Param("which"), n.Param("which"), true); break;
                    }
                    if (n.Kind == "PutIntoPipe") Add("pipeout.connected", "output pipe connected", true);
                }
                if (anyPower) Add("powered", "powered (the circuit has power)", true);
                return list;
            }

            /// <summary>The value of an input, as the pane shows it ("on"/"off", a number, or an element name).</summary>
            public string Get(string key)
            {
                string On(bool b) => b ? "on" : "off";
                int dot = key.IndexOf('.');
                string head = dot >= 0 ? key.Substring(0, dot) : key, rest = dot >= 0 ? key.Substring(dot + 1) : "";
                switch (head)
                {
                    case "port": return F(PortIn(rest));
                    case "storage": return F(StorageKg(rest));
                    case "celsius": return F(Temp);
                    case "canrun": return On(CanRun);
                    case "powered": return On(PoweredIn);
                    case "charge": return F(Charge);
                    case "pipein": return rest == "connected" ? On(InConnected) : rest == "kg" ? F(PipeInRefill) : PipeInElement;
                    case "pipeout": return rest == "connected" ? On(OutConnected) : F(PipeOutMax);
                    case "state": return On(States.Contains(rest));
                    default: return "";
                }
            }

            /// <summary>Sets an input from the pane; returns null, or why the value was refused.</summary>
            public string Set(string key, string value)
            {
                int dot = key.IndexOf('.');
                string head = dot >= 0 ? key.Substring(0, dot) : key, rest = dot >= 0 ? key.Substring(dot + 1) : "";
                bool b = value == "on";
                if (head == "canrun") { CanRun = b; return null; }
                if (head == "powered") { PoweredIn = b; return null; }
                if (head == "pipein" && rest == "connected") { InConnected = b; return null; }
                if (head == "pipeout" && rest == "connected") { OutConnected = b; return null; }
                if (head == "state") { if (b) States.Add(rest); else States.Remove(rest); return null; }
                if (head == "pipein" && rest == "element") { PipeInElement = value.Trim(); return null; }
                if (!Num(value, out float x)) return "\"" + value + "\" is not a number (use a dot for decimals)";
                switch (head)
                {
                    case "port": Ports[rest] = x; return null;
                    case "storage":
                        if (x < 0f) return "storage kg cannot be below 0";
                        if (rest.Length == 0) return "set the kg per element (a block names the element); this one reads all of them";
                        if (x == 0f) Storage.Remove(rest); else Storage[rest] = x; return null;
                    case "celsius": Temp = x; return null;
                    case "charge": Charge = Math.Max(0f, Math.Min(100f, x)); return null;
                    case "pipein": PipeInRefill = Math.Max(0f, x); return null;
                    case "pipeout": PipeOutMax = Math.Max(0f, x); return null;
                    default: return "no input " + key;
                }
            }

            /// <summary>What the pretend building does now, for the pane: ports sent, running, light, animation, power, kg
            /// in storage, put into the output pipe this tick and emitted so far, statuses shown.</summary>
            public List<string> Outputs()
            {
                var o = new List<string>();
                o.Add("operational " + (Operational() ? "yes" : "no") + (Allow ? "" : " (Allow running is off)"));
                foreach (KeyValuePair<string, int> kv in Sent.OrderBy(k => k.Key, StringComparer.Ordinal)) o.Add("port " + kv.Key + " sends " + kv.Value);
                o.Add("light " + (Light ? "on" : "off") + (Anim.Length > 0 ? ", animation " + Anim : ""));
                if (PowerOn || UsedWatts > 0f) o.Add("uses " + F(Watts()) + " W" + (PowerOn && !PoweredIn ? " (wants " + F(UsedWatts) + " W, no power)" : ""));
                if (Joules > 0f) o.Add("made " + F(Joules) + " J of power so far");
                o.Add("storage " + (Storage.Count == 0 ? "empty" : string.Join(", ", Storage.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + " " + F(k.Value) + " kg"))));
                if (PipeOutKg.Count > 0) o.Add("output pipe got " + string.Join(", ", PipeOutKg.Select(k => k.Key + " " + F(k.Value) + " kg")) + " this tick");
                if (Emitted.Count > 0) o.Add("emitted so far " + string.Join(", ", Emitted.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + " " + F(k.Value) + " kg")));
                foreach (string t in Status.Values) o.Add("status: " + t);
                return o;
            }
        }

        /// <summary>What a Do block needs from the building to act, for "why didn't it run" (G3).</summary>
        private static string Needs(Node n)
        {
            switch (n.Kind)
            {
                case "TakeFromPipe": return "an input pipe that is connected and carries " + (n.Param("element").Length > 0 ? n.Param("element") : "something");
                case "PutIntoPipe": return "a connected output pipe with room, and kg/s above 0";
                case "Consume": return n.Param("element") + " in the building's storage, and kg/s above 0";
                case "Convert": return n.Param("from") + " in the building's storage, and kg/s above 0";
                case "Emit": return "kg/s above 0 and an element that exists";
                case "PlayAnim": return "its when input turning ON (it plays on the change from off, not while it stays on)";
                case "ShowStatus": return "its when input changing (it shows or hides the status on a change)";
                case "SetPort": return "a port ID the base building has";
                case "UsePower": case "MakePower": return "watts above 0";
                case "SetVariable": return "its when input on";
                case "CallCSharp": return "a public static " + n.Param("method") + " in the building's code (Building Code > Build)";
                default: return null;
            }
        }

        private static string Shown(float x, PortType t) => float.IsNaN(x) ? "?" : t == PortType.Bool ? (x != 0f ? "on" : "off") : F(x);

        /// <summary>G3 "why didn't it run" for node <paramref name="id"/> of a running program: when it last ran and, when its
        /// gate input (when / on, else its first on/off input) is off, the chain of blocks that hold it off, each with its
        /// inputs and outputs now; when the gate is on but the block did nothing, what it needs. Lines, indented by depth.</summary>
        public static List<string> Why(Graph g, Program p, string id)
        {
            var lines = new List<string>();
            Node n = g.Find(id);
            KindSpec k = n != null ? Spec(n.Kind) : null;
            Trace tr = Trace.Of(p);
            if (k == null) { lines.Add("no block " + id); return lines; }
            if (p == null) { lines.Add("no placed copy runs this chart"); return lines; }
            if (tr == null) { lines.Add("this copy runs a chart compiled before the debug build: change the chart once (move a block) so it recompiles"); return lines; }
            bool level = n.Kind == "SetOperational" || n.Kind == "SetLight";
            bool has = p.Fired.TryGetValue(id, out long at);
            bool ran = has && at == p.Ticks;
            if (level) lines.Add("it sets " + k.Title.ToLowerInvariant() + " on every tick from its on input");
            else if (ran) lines.Add("it ran on the last tick (t" + p.Ticks + ")");
            else lines.Add(has ? "it last ran at t" + at + ", " + (p.Ticks - at) + " ticks (" + F((p.Ticks - at) * 0.2f) + " s) ago"
                                : "it has not run since the chart was loaded (t" + p.Ticks + ")");
            if (n.Kind == "CallCSharp") lines.Add(p.CallStatus(id) ?? "it calls " + n.Param("method"));
            PortSpec gate = k.In.FirstOrDefault(x => x.Type == PortType.Bool && (x.Name == "when" || x.Name == "on"))
                            ?? k.In.FirstOrDefault(x => x.Type == PortType.Bool);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Explain(string nid, int depth)
            {
                if (!seen.Add(nid) || depth > 8) return;
                Node m = g.Find(nid);
                KindSpec km = m != null ? Spec(m.Kind) : null;
                if (km == null) return;
                string pad = new string(' ', depth * 2);
                string ins = string.Join(", ", km.In.Select(x => x.Name + " " + Shown(tr.In(nid + "." + x.Name), x.Type)));
                string outs = string.Join(", ", km.Out.Select(x => x.Name + " " + Shown(p.Value(nid + "." + x.Name), x.Type)));
                string pars = string.Join(", ", km.Params.Where(x => km.InPort(x.Name) == null).Select(x => x.Name + "=" + m.Param(x.Name)));
                lines.Add(pad + km.Title + " (" + nid + ")" + (ins.Length > 0 ? ": in " + ins : "") + (outs.Length > 0 ? " -> out " + outs : "")
                          + (pars.Length > 0 ? "  [" + pars + "]" : ""));
                foreach (PortSpec x in km.In)
                {
                    if (x.Type != PortType.Bool || tr.In(nid + "." + x.Name) != 0f) continue;
                    Wire w = g.Wires.FirstOrDefault(q => q.To == nid && q.In == x.Name);
                    if (w == null) lines.Add(pad + "  " + x.Name + " is not wired, so it is off");
                    else Explain(w.From, depth + 1);
                }
            }
            if (gate != null && tr.In(id + "." + gate.Name) == 0f)
            {
                lines.Add(level ? "its " + gate.Name + " input is off, so it is set off. What holds it off:" : "it did not run: its " + gate.Name + " input is off. What holds it off:");
                Explain(id, 0);
            }
            else
            {
                Explain(id, 0);
                string need = Needs(n);
                if (!ran && !level && k.Group == "Do")
                    lines.Add((gate != null ? "its " + gate.Name + " input is on, so the block itself did nothing" : "the block did nothing") + (need != null ? ": it needs " + need : ""));
            }
            return lines;
        }

        /// <summary>Node kinds as the flat Program runs them (one per KindSpec).</summary>
        public enum K
        {
            EveryTick, EverySeconds, PortChanged, StorageChanged, BecameOperational, WorkDone, PipeIn, PipeOut, Power, State,
            PortIn, StorageMass, Temperature, Operational, BatteryCharge, Timer, Variable, Number, Compare, And, Or, Not, Math,
            Select, Latch, Counter, SetPort, SetOperational, SetLight, PlayAnim, Emit, TakeFromPipe, PutIntoPipe, Consume,
            Convert, UsePower, MakePower, ShowStatus, SetVariable, CallCSharp,
        }

        // ---------------------------------------------------------------- C# escape hatch

        /// <summary>A bound C# method block: the building (the chart's IHost) and inputs a, b, c in, the result out.</summary>
        public delegate float CSharpCall(object building, float a, float b, float c);

        /// <summary>The assemblies a C# method block looks in: the studio buildings' own code, KStudio.&lt;Id&gt; (OniLiveDev
        /// CodeBuild.AssemblyName), loaded at boot and patched live by EnC at Build, so a bound delegate runs the new body
        /// after a Build without rebinding. The offline test swaps this.</summary>
        public static Func<IEnumerable<Assembly>> CodeAssemblies = () => AppDomain.CurrentDomain.GetAssemblies().Where(a =>
        {
            string n = a.GetName().Name;
            return n != null && n.StartsWith("KStudio.", StringComparison.Ordinal);
        });

        /// <summary>The building's own code assembly name for a chart host (KStudio.&lt;Id&gt;), or null; when it is set and the
        /// method fits there, only that assembly counts, so two studio buildings can both have a ChartCode.Run. The game side
        /// (LogicGraphRunner) sets it.</summary>
        public static Func<object, string> OwnAssembly = h => null;

        /// <summary>null when <paramref name="method"/> reads Type.Method, else what is wrong with it.</summary>
        public static string SplitMethod(string method, out string type, out string name)
        {
            type = name = null;
            int dot = method?.LastIndexOf('.') ?? -1;
            if (dot <= 0 || dot == method.Length - 1) return "method must be Type.Method (a type in the building's code), got '" + method + "'";
            type = method.Substring(0, dot);
            name = method.Substring(dot + 1);
            return null;
        }

        private static bool IsNumber(Type t) => t == typeof(float) || t == typeof(double) || t == typeof(int);

        /// <summary>Why <paramref name="m"/> cannot be a C# method block for a building of type <paramref name="host"/>, or null.</summary>
        private static string Shape(MethodInfo m, Type host)
        {
            if (m.IsGenericMethodDefinition) return m.Name + " is generic";
            if (!IsNumber(m.ReturnType) && m.ReturnType != typeof(bool)) return m.Name + " returns " + m.ReturnType.Name + ", not a number or bool";
            ParameterInfo[] ps = m.GetParameters();
            int first = 0;
            if (ps.Length > 0 && !IsNumber(ps[0].ParameterType))
            {
                Type t = ps[0].ParameterType;
                if (t.IsByRef || t.IsValueType) return m.Name + "'s first parameter " + ps[0].Name + " is a " + t.Name + ", not a number or the building";
                if (host == null || !t.IsAssignableFrom(host)) return m.Name + " takes the building as a " + t.Name + "; this one is a " + (host?.Name ?? "nothing") + " (a test building is not a placed copy)";
                first = 1;
            }
            if (ps.Length - first > 3) return m.Name + " takes " + (ps.Length - first) + " numbers; the block has 3 (a, b, c)";
            for (int i = first; i < ps.Length; i++)
                if (!IsNumber(ps[i].ParameterType) || ps[i].IsOut || ps[i].ParameterType.IsByRef)
                    return m.Name + "'s parameter " + ps[i].Name + " is a " + ps[i].ParameterType.Name + ", not a number";
            return null;
        }

        /// <summary>Binds Type.Method from <see cref="CodeAssemblies"/> (Type = full or short name) for a building of type
        /// <paramref name="hostObj"/>; null with <paramref name="note"/> saying why when none fits or two fit.</summary>
        public static CSharpCall Bind(string method, object hostObj, out string note)
        {
            Type host = hostObj?.GetType();
            note = SplitMethod(method, out string tn, out string mn);
            if (note != null) return null;
            var fits = new List<MethodInfo>();
            string why = null;
            foreach (Assembly a in CodeAssemblies())
            {
                Type[] types;
                try { types = a.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
                foreach (Type t in types)
                {
                    if (t.FullName != tn && t.Name != tn && t.FullName?.Replace('+', '.') != tn) continue;
                    foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    {
                        if (m.Name != mn) continue;
                        string w = Shape(m, host);
                        if (w == null) fits.Add(m); else why = w;
                    }
                }
            }
            string own = fits.Count > 1 ? OwnAssembly(hostObj) : null;
            if (own != null && fits.Any(m => m.DeclaringType.Assembly.GetName().Name == own))
                fits = fits.Where(m => m.DeclaringType.Assembly.GetName().Name == own).ToList();
            if (fits.Count > 1)
            {
                note = method + " is ambiguous: " + string.Join(", ", fits.Select(m => m.DeclaringType.Assembly.GetName().Name + " " + m.DeclaringType.FullName + "." + m.Name + "(" + m.GetParameters().Length + ")"));
                return null;
            }
            if (fits.Count == 0)
            {
                note = why ?? "no public static " + mn + " on a type " + tn + " in the building's code (write it under Building Code, then Build)";
                return null;
            }
            MethodInfo f = fits[0];
            ParameterExpression pb = LinqExpr.Parameter(typeof(object), "building");
            ParameterExpression[] pn = { LinqExpr.Parameter(typeof(float), "a"), LinqExpr.Parameter(typeof(float), "b"), LinqExpr.Parameter(typeof(float), "c") };
            ParameterInfo[] ps = f.GetParameters();
            var args = new List<LinqExpr>();
            int k = 0;
            foreach (ParameterInfo pi in ps)
            {
                if (!IsNumber(pi.ParameterType)) args.Add(LinqExpr.Convert(pb, pi.ParameterType));
                else { LinqExpr x = pn[k++]; args.Add(pi.ParameterType == typeof(float) ? x : LinqExpr.Convert(x, pi.ParameterType)); }
            }
            LinqExpr call = LinqExpr.Call(f, args);
            LinqExpr body = f.ReturnType == typeof(bool) ? LinqExpr.Condition(call, LinqExpr.Constant(1f), LinqExpr.Constant(0f))
                            : f.ReturnType == typeof(float) ? call : LinqExpr.Convert(call, typeof(float));
            return LinqExpr.Lambda<CSharpCall>(body, pb, pn[0], pn[1], pn[2]).Compile();
        }

        /// <summary>A node's last firing tick by node id (Program.Fired), read like the dictionary it replaced.</summary>
        public sealed class FiredTable
        {
            private readonly Program p;
            private readonly Dictionary<string, int> row = new Dictionary<string, int>(StringComparer.Ordinal);
            public FiredTable(Program p) { this.p = p; for (int i = 0; i < p.Ids.Length; i++) row[p.Ids[i]] = i; }

            public bool TryGetValue(string id, out long at)
            {
                at = 0;
                if (id == null || !row.TryGetValue(id, out int i) || p.FiredAt[i] == long.MinValue) return false;
                at = p.FiredAt[i];
                return true;
            }
        }

        /// <summary>A compiled graph, laid out flat: each node is one row of
        /// <see cref="Stride"/> ints in Code (kind, output slots, input slots, op, node row), in wire order; every input
        /// reads a slot of Values (a wired output, or the input's own constant slot after the outputs); node state and
        /// numeric params sit in F/I at row x 4, string params in S at row x 2; Tick is one loop over a switch. The shape
        /// before it (a closure per node, per input and per op) put ~100 small objects behind each building, all cold in
        /// cache on every tick in game: 2.2 us per 16-node tick against 0.28 warm. State (timers, latches, counters,
        /// variables) lives here, so one Program serves one placed building.</summary>
        public sealed class Program
        {
            public const int Stride = 9; // 0 kind, 1-3 out slots, 4-6 in slots, 7 op / variable index, 8 row
            public int[] Code;
            public float[] Values, F;
            public int[] I;
            public string[] S, Ids;
            public IHost H;
            public long[] FiredAt;
            public float[] VarV, NextV;
            public bool[] NextSet;
            public readonly Dictionary<string, int> VarIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Slot = new Dictionary<string, int>(StringComparer.Ordinal);
            public Trace T;
            /// <summary>Ticks run so far; a node's last firing tick (for a canvas highlight) is in Fired.</summary>
            public long Ticks;
            public FiredTable Fired;
            /// <summary>C# method blocks by row: the bound call (null = not bound yet, or it threw), the tick to try binding
            /// again (every 25 ticks = 5 s, so a Build that adds the method is picked up), and the last problem.</summary>
            public CSharpCall[] Calls;
            public long[] CallRetry;
            public string[] CallNote;

            /// <summary>The last problem of the C# method block <paramref name="id"/>, or null while it runs.</summary>
            public string CallStatus(string id)
            {
                int row = Array.IndexOf(Ids, id);
                return row >= 0 && CallNote != null ? CallNote[row] : null;
            }

            private static float Bit(bool b) => b ? 1f : 0f;

            /// <summary>Runs every node once; <paramref name="dt"/> = seconds since the last tick (0.2 on Sim200ms).</summary>
            public void Tick(float dt)
            {
                Ticks++;
                int[] c = Code, iv = I;
                float[] v = Values, f = F;
                string[] s = S;
                IHost h = H;
                long now = Ticks;
                Trace tr = T != null && T.On ? T : null; // G3 trace: one test per tick while no trace is on
                for (int r = 0; r < c.Length; r += Stride)
                {
                    int row = c[r + 8], b = row * 4, sb = row * 2;
                    int o0 = c[r + 1], o1 = c[r + 2], o2 = c[r + 3], i0 = c[r + 4], i1 = c[r + 5], i2 = c[r + 6];
                    switch ((K)c[r])
                    {
                        case K.EveryTick: v[o0] = 1f; FiredAt[row] = now; break;
                        case K.EverySeconds:
                        {
                            f[b + 1] += dt;
                            bool fire = f[b + 1] >= f[b] - 1e-4f;
                            if (fire) { f[b + 1] -= f[b]; if (f[b + 1] < 0f) f[b + 1] = 0f; FiredAt[row] = now; }
                            v[o0] = Bit(fire);
                            break;
                        }
                        case K.PortChanged:
                        {
                            float x = h.PortIn(s[sb]);
                            bool fire = iv[b] == 0 && x != f[b];
                            iv[b] = 0; f[b] = x;
                            if (fire) FiredAt[row] = now;
                            v[o0] = Bit(fire); v[o1] = x;
                            break;
                        }
                        case K.StorageChanged:
                        {
                            float x = h.StorageKg(s[sb]);
                            bool fire = iv[b] == 0 && System.Math.Abs(x - f[b]) > 1e-6f;
                            iv[b] = 0; f[b] = x;
                            if (fire) FiredAt[row] = now;
                            v[o0] = Bit(fire); v[o1] = x;
                            break;
                        }
                        case K.BecameOperational:
                        {
                            bool x = h.Operational(), first = iv[b] != 0, last = iv[b + 1] != 0;
                            bool start = !first && x && !last, stop = !first && !x && last;
                            iv[b] = 0; iv[b + 1] = x ? 1 : 0;
                            if (start || stop) FiredAt[row] = now;
                            v[o0] = Bit(start); v[o1] = Bit(stop);
                            break;
                        }
                        case K.WorkDone:
                        {
                            int x = h.WorkDone(), seen = iv[b];
                            bool fire = seen >= 0 && x > seen;
                            if (fire) { iv[b + 1] += x - seen; FiredAt[row] = now; }
                            iv[b] = x;
                            v[o0] = Bit(fire); v[o1] = iv[b + 1];
                            break;
                        }
                        case K.PipeIn: v[o0] = h.PipeKg(true, s[sb]); v[o1] = Bit(h.PipeConnected(true)); break;
                        case K.PipeOut:
                        {
                            bool cn = h.PipeConnected(false);
                            v[o0] = h.PipeKg(false, ""); v[o2] = Bit(cn); v[o1] = Bit(!cn || h.PipeFull(false));
                            break;
                        }
                        case K.Power: v[o0] = Bit(h.Powered()); v[o1] = h.Watts(); break;
                        case K.State: v[o0] = Bit(h.State(s[sb])); break;
                        case K.PortIn: v[o0] = h.PortIn(s[sb]); break;
                        case K.StorageMass: v[o0] = h.StorageKg(s[sb]); break;
                        case K.Temperature: v[o0] = h.Celsius(); break;
                        case K.Operational: v[o0] = Bit(h.Operational()); break;
                        case K.BatteryCharge: v[o0] = h.ChargePercent(); break;
                        case K.Timer: f[b] = v[i0] != 0f ? f[b] + dt : 0f; v[o0] = f[b]; break;
                        case K.Variable: v[o0] = VarV[c[r + 7]]; break;
                        case K.Number: v[o0] = f[b]; break;
                        case K.Compare:
                        {
                            float x = v[i0], y = v[i1];
                            bool q;
                            switch (c[r + 7])
                            {
                                case 1: q = x >= y; break;
                                case 2: q = x < y; break;
                                case 3: q = x <= y; break;
                                case 4: q = x == y; break;
                                case 5: q = x != y; break;
                                default: q = x > y; break;
                            }
                            v[o0] = Bit(q);
                            break;
                        }
                        case K.And: v[o0] = Bit(v[i0] != 0f && v[i1] != 0f); break;
                        case K.Or: v[o0] = Bit(v[i0] != 0f || v[i1] != 0f); break;
                        case K.Not: v[o0] = Bit(v[i0] == 0f); break;
                        case K.Math:
                        {
                            float x = v[i0], y = v[i1], m;
                            switch (c[r + 7])
                            {
                                case 1: m = x - y; break;
                                case 2: m = x * y; break;
                                case 3: m = y == 0f ? 0f : x / y; break;
                                case 4: m = System.Math.Min(x, y); break;
                                case 5: m = System.Math.Max(x, y); break;
                                // Mathf.RoundToInt(f) = (int)Math.Round(f): midpoints to even.
                                case 6: m = (float)System.Math.Round(x, MidpointRounding.ToEven); break;
                                case 7: m = System.Math.Abs(x); break;
                                default: m = x + y; break;
                            }
                            v[o0] = m;
                            break;
                        }
                        case K.Select: v[o0] = v[i0] != 0f ? v[i1] : v[i2]; break;
                        case K.Latch:
                        {
                            bool was = iv[b] != 0, on = was;
                            if (on) { if (v[i1] != 0f) on = false; }
                            else if (v[i0] != 0f) on = true;
                            iv[b] = on ? 1 : 0;
                            if (on != was) FiredAt[row] = now;
                            v[o0] = Bit(on);
                            break;
                        }
                        case K.Counter:
                        {
                            bool x = v[i0] != 0f;
                            if (v[i1] != 0f) f[b] = 0f;
                            else if (x && iv[b] == 0) { f[b]++; FiredAt[row] = now; }
                            iv[b] = x ? 1 : 0;
                            v[o0] = f[b];
                            break;
                        }
                        case K.SetPort:
                            if (v[i1] != 0f) { h.SetPort(s[sb], (int)System.Math.Round(v[i0], MidpointRounding.ToEven)); FiredAt[row] = now; }
                            break;
                        case K.SetOperational: h.SetOperational(v[i0] != 0f); break;
                        case K.SetLight: h.SetLight(v[i0] != 0f); break;
                        case K.PlayAnim:
                        {
                            bool x = v[i0] != 0f;
                            if (x && iv[b + 1] == 0) { h.PlayAnim(s[sb], iv[b] != 0); FiredAt[row] = now; }
                            iv[b + 1] = x ? 1 : 0;
                            break;
                        }
                        case K.Emit:
                            if (v[i0] != 0f && f[b] > 0f) { h.Emit(s[sb], f[b] * dt, f[b + 1]); FiredAt[row] = now; }
                            break;
                        case K.TakeFromPipe:
                        {
                            float m = v[i0] != 0f && f[b] > 0f ? h.TakeFromPipe(s[sb], f[b] * dt) : 0f;
                            if (m > 0f) FiredAt[row] = now;
                            v[o0] = m;
                            break;
                        }
                        case K.PutIntoPipe:
                        {
                            float m = v[i0] != 0f && f[b] > 0f ? h.PutIntoPipe(s[sb], f[b] * dt) : 0f;
                            if (m > 0f) FiredAt[row] = now;
                            v[o0] = m;
                            break;
                        }
                        case K.Consume:
                        {
                            if (v[i0] == 0f || f[b] <= 0f) { v[o0] = 0f; break; }
                            float want = f[b] * dt, got = h.Consume(s[sb], want);
                            if (got > 0f) FiredAt[row] = now;
                            v[o0] = Bit(got >= want - 1e-6f);
                            break;
                        }
                        case K.Convert:
                        {
                            v[o0] = 0f;
                            float fr = f[b], to = f[b + 1];
                            if (v[i0] == 0f || fr <= 0f) break;
                            // Short input runs the conversion at the fraction there is, like ElementConverter's
                            // per-tick scaling, so mass in : out keeps its ratio.
                            float got = h.Consume(s[sb], System.Math.Min(fr * dt, h.StorageKg(s[sb])));
                            if (got <= 0f) break;
                            float made = to * got / fr;
                            if (made > 0f) { if (iv[b] != 0) h.Emit(s[sb + 1], made, f[b + 2]); else h.Store(s[sb + 1], made, f[b + 2]); }
                            v[o0] = 1f;
                            FiredAt[row] = now;
                            break;
                        }
                        case K.UsePower: { bool x = v[i0] != 0f; h.UsePower(x, f[b]); if (x) FiredAt[row] = now; break; }
                        case K.MakePower: if (v[i0] != 0f && f[b] > 0f) { h.MakePower(f[b] * dt); FiredAt[row] = now; } break;
                        case K.ShowStatus:
                        {
                            bool x = v[i0] != 0f;
                            if (x != (iv[b] != 0)) { h.ShowStatus(Ids[row], s[sb], x); iv[b] = x ? 1 : 0; }
                            if (x) FiredAt[row] = now;
                            break;
                        }
                        case K.SetVariable:
                            if (v[i1] != 0f) { int k = c[r + 7]; NextV[k] = v[i0]; NextSet[k] = true; FiredAt[row] = now; }
                            break;
                        case K.CallCSharp:
                        {
                            CSharpCall d = Calls[row];
                            if (d == null && now >= CallRetry[row])
                            {
                                CallRetry[row] = now + 25;
                                try { d = Calls[row] = Bind(s[sb], h, out CallNote[row]); }
                                catch (Exception ex) { CallNote[row] = s[sb] + " could not be bound: " + ex.GetType().Name + ": " + ex.Message; }
                            }
                            float x = 0f;
                            bool ok = false;
                            if (d != null)
                            {
                                try
                                {
                                    x = d(h, v[i0], v[i1], v[i2]);
                                    ok = !float.IsNaN(x) && !float.IsInfinity(x);
                                    if (ok) CallNote[row] = null;
                                    else { CallNote[row] = s[sb] + " returned " + x.ToString(CultureInfo.InvariantCulture) + " (result set to 0)"; x = 0f; }
                                }
                                catch (Exception ex)
                                {
                                    // One throw unbinds it for 25 ticks: a method that throws every tick must not cost 500 throws a second.
                                    Calls[row] = null;
                                    CallRetry[row] = now + 25;
                                    CallNote[row] = s[sb] + " threw " + ex.GetType().Name + ": " + ex.Message;
                                }
                            }
                            if (ok) FiredAt[row] = now;
                            v[o0] = x; v[o1] = Bit(ok);
                            break;
                        }
                    }
                    if (tr != null) tr.After(this, row);
                }
                for (int k = 0; k < NextSet.Length; k++)
                    if (NextSet[k]) { VarV[k] = NextV[k]; NextSet[k] = false; }
            }

            /// <summary>The current value on an output, "node.port" (bools as 0/1), for live wire labels.</summary>
            public float Value(string nodePort) => Slot.TryGetValue(nodePort, out int i) ? Values[i] : float.NaN;

            public float Variable(string name) => VarIndex.TryGetValue(name, out int i) ? VarV[i] : 0f;
        }

        /// <summary>Compiles a valid graph (see <see cref="Validate"/>); throws on an invalid one.</summary>
        public static Program Compile(Graph g, IHost h)
        {
            List<string> errs = Validate(g);
            if (errs.Count > 0) throw new InvalidOperationException("graph does not compile: " + string.Join("; ", errs));
            var p = new Program { H = h };
            Trace trace = Trace.For(p); // G3 debug: every input readable, changes logged while a trace is on
            p.T = trace;
            trace.P = p;
            foreach (Node n in g.Nodes)
                foreach (PortSpec o in Spec(n.Kind).Out)
                    p.Slot[n.Id + "." + o.Name] = p.Slot.Count;
            var vals = new List<float>(new float[p.Slot.Count]); // outputs, then one constant slot per unwired input
            List<Node> order = Order(g);
            int count = order.Count;
            int[] code = new int[count * Program.Stride];
            p.F = new float[count * 4];
            p.I = new int[count * 4];
            p.S = new string[count * 2];
            p.Ids = new string[count];
            p.FiredAt = new long[count];
            p.Calls = new CSharpCall[count];
            p.CallRetry = new long[count];
            p.CallNote = new string[count];
            for (int i = 0; i < count; i++) p.FiredAt[i] = long.MinValue;
            trace.OutSlots = new int[count][];
            trace.OutBool = new bool[count][];
            trace.OutNames = new string[count][];
            trace.DoGroup = new bool[count];
            trace.Ran = new bool[count];

            for (int row = 0; row < count; row++)
            {
                Node n = order[row];
                KindSpec s = Spec(n.Kind);
                string id = n.Id;
                int r = row * Program.Stride, b = row * 4, sb = row * 2;
                if (!Enum.TryParse(n.Kind, false, out K kind) || !Enum.IsDefined(typeof(K), kind)) throw new InvalidOperationException("no step for " + n.Kind);
                code[r] = (int)kind;
                code[r + 8] = row;
                p.Ids[row] = id;
                void O(int k, string port) => code[r + 1 + k] = p.Slot[id + "." + port];
                void In(int k, string port)
                {
                    Wire w = g.Wires.FirstOrDefault(x => x.To == id && x.In == port);
                    int i;
                    if (w != null) i = p.Slot[w.From + "." + w.Out];
                    else
                    {
                        float d = s.InPort(port).Default;
                        if (s.Param(port) != null && Num(n.Param(port), out float pv)) d = pv;
                        i = vals.Count;
                        vals.Add(d);
                    }
                    trace.Ins[id + "." + port] = i;
                    code[r + 4 + k] = i;
                }
                float NumP(string name) { Num(n.Param(name), out float x); return x; }
                int Var(string name)
                {
                    if (!p.VarIndex.TryGetValue(name ?? "", out int i)) p.VarIndex[name ?? ""] = i = p.VarIndex.Count;
                    return i;
                }

                switch (kind)
                {
                    case K.EveryTick: O(0, "fire"); break;
                    case K.EverySeconds: O(0, "fire"); p.F[b] = Math.Max(0.001f, NumP("seconds")); break;
                    case K.PortChanged: O(0, "fire"); O(1, "value"); p.S[sb] = n.Param("port"); p.I[b] = 1; break;
                    case K.StorageChanged: O(0, "fire"); O(1, "kg"); p.S[sb] = n.Param("element"); p.I[b] = 1; break;
                    case K.BecameOperational: O(0, "started"); O(1, "stopped"); p.I[b] = 1; break;
                    case K.WorkDone: O(0, "fire"); O(1, "count"); p.I[b] = -1; break;
                    case K.PipeIn: O(0, "kg"); O(1, "connected"); p.S[sb] = n.Param("element"); break;
                    case K.PipeOut: O(0, "kg"); O(1, "blocked"); O(2, "connected"); break;
                    case K.Power: O(0, "powered"); O(1, "watts"); break;
                    case K.State: O(0, "on"); p.S[sb] = n.Param("which"); break;
                    case K.PortIn: O(0, "value"); p.S[sb] = n.Param("port"); break;
                    case K.StorageMass: O(0, "kg"); p.S[sb] = n.Param("element"); break;
                    case K.Temperature: O(0, "celsius"); break;
                    case K.Operational: O(0, "on"); break;
                    case K.BatteryCharge: O(0, "percent"); break;
                    case K.Timer: O(0, "seconds"); In(0, "run"); break;
                    case K.Variable: O(0, "value"); code[r + 7] = Var(n.Param("name")); break;
                    case K.Number: O(0, "value"); p.F[b] = NumP("value"); break;
                    case K.Compare:
                    {
                        O(0, "result"); In(0, "a"); In(1, "b");
                        string op = n.Param("op");
                        code[r + 7] = op == ">=" ? 1 : op == "<" ? 2 : op == "<=" ? 3 : op == "==" ? 4 : op == "!=" ? 5 : 0;
                        break;
                    }
                    case K.And: case K.Or: O(0, "result"); In(0, "a"); In(1, "b"); break;
                    case K.Not: O(0, "result"); In(0, "a"); break;
                    case K.Math:
                    {
                        O(0, "result"); In(0, "a"); In(1, "b");
                        switch (n.Param("op"))
                        {
                            case "-": code[r + 7] = 1; break;
                            case "x": code[r + 7] = 2; break;
                            case "/": code[r + 7] = 3; break;
                            case "min": code[r + 7] = 4; break;
                            case "max": code[r + 7] = 5; break;
                            case "round": code[r + 7] = 6; break;
                            case "abs": code[r + 7] = 7; break;
                            default: code[r + 7] = 0; break;
                        }
                        break;
                    }
                    case K.Select: O(0, "result"); In(0, "if"); In(1, "a"); In(2, "b"); break;
                    case K.Latch: O(0, "on"); In(0, "set"); In(1, "reset"); break;
                    case K.Counter: O(0, "value"); In(0, "count"); In(1, "reset"); break;
                    case K.SetPort: In(0, "value"); In(1, "when"); p.S[sb] = n.Param("port"); break;
                    case K.SetOperational: case K.SetLight: In(0, "on"); break;
                    case K.PlayAnim: In(0, "when"); p.S[sb] = n.Param("anim"); p.I[b] = n.Param("loop") != "no" ? 1 : 0; break;
                    case K.Emit: In(0, "when"); p.S[sb] = n.Param("element"); p.F[b] = NumP("kgPerSecond"); p.F[b + 1] = NumP("celsius"); break;
                    case K.TakeFromPipe: case K.PutIntoPipe: case K.Consume:
                        O(0, kind == K.Consume ? "ok" : "kg"); In(0, "when"); p.S[sb] = n.Param("element"); p.F[b] = NumP("kgPerSecond");
                        break;
                    case K.Convert:
                        O(0, "running"); In(0, "when");
                        p.S[sb] = n.Param("from"); p.S[sb + 1] = n.Param("to");
                        p.F[b] = NumP("fromKgPerSecond"); p.F[b + 1] = NumP("toKgPerSecond"); p.F[b + 2] = NumP("celsius");
                        p.I[b] = n.Param("into") != "storage" ? 1 : 0;
                        break;
                    case K.UsePower: case K.MakePower: In(0, "on"); p.F[b] = NumP("watts"); break;
                    case K.ShowStatus: In(0, "when"); p.S[sb] = n.Param("text"); break;
                    case K.SetVariable: In(0, "value"); In(1, "when"); code[r + 7] = Var(n.Param("name")); break;
                    case K.CallCSharp: O(0, "result"); O(1, "ok"); In(0, "a"); In(1, "b"); In(2, "c"); p.S[sb] = n.Param("method"); break;
                    default: throw new InvalidOperationException("no step for " + n.Kind);
                }
                trace.OutSlots[row] = s.Out.Select(o => p.Slot[id + "." + o.Name]).ToArray();
                trace.OutBool[row] = s.Out.Select(o => o.Type == PortType.Bool).ToArray();
                trace.OutNames[row] = s.Out.Select(o => o.Name).ToArray();
                trace.DoGroup[row] = s.Group == "Do";
            }
            p.Code = code;
            p.Values = vals.ToArray();
            p.VarV = new float[p.VarIndex.Count];
            p.NextV = new float[p.VarIndex.Count];
            p.NextSet = new bool[p.VarIndex.Count];
            p.Fired = new FiredTable(p);
            return p;
        }
    }
}
