#pragma warning disable CS0649 // [MyCmpGet] fields are set by KMonoBehaviour
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using HarmonyLib;
using UnityEngine;

namespace OniFramework.Studio
{
    /// <summary>
    /// Building logic editor runtime, game side. The rules of a studio
    /// building live in livedev-buildings/&lt;Id&gt;.logic beside its clone definition (KanimClones.Write); this reads them,
    /// re-reads them when the file changes (L4 live: no EnC, no relaunch) and hands the parsed graph to every placed copy.
    /// </summary>
    public static class LogicGraphFiles
    {
        public const string Ext = ".logic";

        public sealed class Entry
        {
            public string Path;
            public System.DateTime Stamp;
            /// <summary>Bumped on each re-read; a runner recompiles when its generation is older.</summary>
            public int Generation;
            /// <summary>The graph, or null when the file is missing or does not validate (see Errors).</summary>
            public LogicGraph.Graph Graph;
            public List<string> Errors = new List<string>();
            public float CheckedAt = float.NegativeInfinity;
        }

        private static readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        /// <summary>The .logic path of a clone definition file (Clone.File).</summary>
        public static string PathFor(string cloneFile) => System.IO.Path.ChangeExtension(cloneFile, Ext);

        /// <summary>The definition file of a building that is not a registered art clone but runs a chart all
        /// the same, or null. OniLiveDev sets it for a studio code copy (registered by its own config, so KanimClones never
        /// lists it); its .logic sits beside that file, in its project's livedev-buildings.</summary>
        public static Func<string, string> MoreFiles;

        /// <summary>The entry of a studio clone, made on first use from its definition file (KanimClones.FileOf), so clones
        /// registered before this code arrived by EnC are found too; null for any other building.</summary>
        private static Entry EntryOf(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (entries.TryGetValue(id, out Entry e)) return e;
            string f = KanimClones.FileOf(id) ?? MoreFiles?.Invoke(id);
            if (f == null) return null;
            return entries[id] = new Entry { Path = PathFor(f) };
        }

        /// <summary>The current entry for a building ID, re-checking the file's time at most once a second (real time), so
        /// 500 placed copies cost one stat per second.</summary>
        public static Entry Get(string id)
        {
            Entry e = EntryOf(id);
            if (e == null) return null;
            float now = Time.unscaledTime;
            if (now - e.CheckedAt < 1f) return e;
            e.CheckedAt = now;
            System.DateTime stamp = File.Exists(e.Path) ? File.GetLastWriteTimeUtc(e.Path) : System.DateTime.MinValue;
            if (stamp == e.Stamp && e.Generation > 0) return e;
            e.Stamp = stamp;
            e.Generation++;
            e.Errors = new List<string>();
            e.Graph = null;
            if (stamp == System.DateTime.MinValue) return e;
            try
            {
                LogicGraph.Graph g = LogicGraph.Parse(File.ReadAllText(e.Path), e.Errors);
                e.Errors.AddRange(LogicGraph.Validate(g));
                if (e.Errors.Count == 0) e.Graph = g;
                LiveLog.Write($"LIVEDEV-LOGIC {id} gen {e.Generation}: {g.Nodes.Count} nodes, {g.Wires.Count} wires" +
                              (e.Errors.Count == 0 ? ", compiles" : ", NOT RUN: " + string.Join("; ", e.Errors)));
            }
            catch (Exception ex) { e.Errors.Add(ex.Message); LiveLog.Write($"LIVEDEV-LOGIC {id} read failed: {ex}"); }
            return e;
        }

        /// <summary>Writes a graph for a building (the Logic canvas at studio save, L2) and makes the next tick re-read it.</summary>
        public static string Save(string id, LogicGraph.Graph g)
        {
            Entry e = EntryOf(id);
            if (e == null) return "not a studio building: " + id;
            File.WriteAllText(e.Path, LogicGraph.Write(g));
            e.CheckedAt = float.NegativeInfinity;
            return null;
        }
    }

    /// <summary>On every studio clone (KanimClones.CloneConfig.DoPostConfigureComplete, and added live to placed copies by
    /// KanimClones.Loop): runs the building's graph on the 200 ms sim tick. With no .logic file it does nothing but the
    /// throttled file check.</summary>
    /// <summary>Perf check (500 chart buildings vs the mod perf bar, <=5% frame at
    /// speed 3, no patch >0.25 ms/frame), driven over the live channel's call verb, e.g.
    /// <c>call OniLiveDev.LogicGraphPerf.Spawn Roundtrip 500</c>. Ticks/Calls time every LogicGraphRunner.Sim200ms;
    /// Off skips them all (the ablation arm); Graph, when set, replaces every copy's .logic chart (no file touched).</summary>
    public static class LogicGraphPerf
    {
        public static bool Off;
        public static long Ticks, Calls;
        public static LogicGraph.Graph Graph;
        public static int Gen;
        private static int frame0;
        private static float time0;
        private static long ticks0, calls0;
        private static readonly List<GameObject> spawned = new List<GameObject>();

        /// <summary>Places <paramref name="n"/> copies of a building in free, non-solid cells of a block centred on the
        /// camera (placement rules not checked: they only need to exist and tick).</summary>
        public static string Spawn(string id, int n)
        {
            BuildingDef def = Assets.GetBuildingDef(id);
            if (def == null) return "no building " + id;
            Vector3 c = Camera.main.transform.position;
            int cols = Mathf.CeilToInt(Mathf.Sqrt(n)) * 2, placed = 0, tried = 0;
            int x0 = (int)c.x - cols * def.WidthInCells / 2, y0 = (int)c.y - cols * def.HeightInCells / 4;
            List<Tag> els = def.DefaultElements();
            for (int r = 0; placed < n && r < cols * 2; r++)
                for (int k = 0; placed < n && k < cols; k++)
                {
                    tried++;
                    int cell = Grid.XYToCell(x0 + k * def.WidthInCells, y0 + r * def.HeightInCells);
                    if (!Grid.IsValidCell(cell) || Grid.Solid[cell] || Grid.Objects[cell, (int)def.ObjectLayer] != null) continue;
                    GameObject go = def.Build(cell, Orientation.Neutral, null, els, 293.15f, false, GameClock.Instance.GetTime());
                    if (go == null) continue;
                    spawned.Add(go);
                    placed++;
                }
            return $"placed {placed} of {n} {id} ({tried} cells tried, {spawned.Count} spawned in all)";
        }

        public static string Clear()
        {
            int n = 0;
            foreach (GameObject go in spawned) if (go != null) { Util.KDestroyGameObject(go); n++; }
            spawned.Clear();
            return "removed " + n;
        }

        /// <summary>Every copy runs this chart file instead of its own (an empty path goes back to the copies' own).</summary>
        public static string Use(string path)
        {
            if (string.IsNullOrEmpty(path) || path == "-") { Graph = null; Gen++; return "own charts"; }
            var errors = new List<string>();
            LogicGraph.Graph g = LogicGraph.Parse(File.ReadAllText(path), errors);
            errors.AddRange(LogicGraph.Validate(g));
            if (errors.Count > 0) return "NOT USED: " + string.Join("; ", errors);
            Gen++;
            Graph = g;
            return $"chart {Path.GetFileName(path)} gen {Gen}: {g.Nodes.Count} nodes, {g.Wires.Count} wires";
        }

        public static string SetOff(bool off) { Off = off; return "off " + Off; }

        public static string Mark()
        {
            frame0 = Time.frameCount; time0 = Time.realtimeSinceStartup; ticks0 = Ticks; calls0 = Calls;
            return "mark frame " + frame0;
        }

        /// <summary>Since Mark: frames, mean frame ms, chart ms per frame (all copies) and chart ticks per second.</summary>
        public static string Report()
        {
            int f = Time.frameCount - frame0;
            float s = Time.realtimeSinceStartup - time0;
            double ms = (Ticks - ticks0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            long calls = Calls - calls0;
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "LOGICPERF off={0} chart={1} frames={2} secs={3:F1} frame_ms={4:F3} chart_ms_per_frame={5:F4} ticks_per_s={6:F0} us_per_tick={7:F2} speed={8} paused={9}",
                Off, Graph != null ? "gen" + Gen : "own", f, s, f > 0 ? s * 1000.0 / f : 0, f > 0 ? ms / f : 0, s > 0 ? calls / s : 0,
                calls > 0 ? ms * 1000.0 / calls : 0, SpeedControlScreen.Instance != null ? SpeedControlScreen.Instance.GetSpeed() : -1,
                SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused);
        }
    }

    public sealed class LogicGraphRunner : KMonoBehaviour, ISim200ms, LogicGraph.IHost
    {
        /// <summary>A Requirement flag (Operational.Flag), so "Allow running" stops the building like a disabled one.</summary>
        private static readonly global::Operational.Flag allowFlag = new global::Operational.Flag("livedev_logic", global::Operational.Flag.Type.Requirement);

        /// <summary>A chart's C# method block looks in the building's own studio code first (KStudio.&lt;Id&gt;, OniLiveDev
        /// CodeBuild.AssemblyName; LogicGraph.OwnAssembly).</summary>
        static LogicGraphRunner()
        {
            LogicGraph.OwnAssembly = h => h is KMonoBehaviour k && k != null ? "KStudio." + k.PrefabID().Name : null;
        }

        [MyCmpGet] private LogicPorts ports;
        [MyCmpGet] private Storage storage;
        [MyCmpGet] private Battery battery;
        [MyCmpGet] private global::Operational operational;
        [MyCmpGet] private Light2D light;
        [MyCmpGet] private KBatchedAnimController anim;
        [MyCmpGet] private PrimaryElement primary;
        [MyCmpGet] private Building building;
        [MyCmpGet] private EnergyConsumer consumer;
        [MyCmpGet] private Generator generator;
        [MyCmpGet] private KSelectable selectable;
        [MyCmpGet] private BuildingHP hp;
        [MyCmpGet] private BuildingEnabledButton enabledButton;
        [MyCmpGet] private Workable workable;
        private int workDone;
        private readonly Dictionary<string, StatusItem> shown = new Dictionary<string, StatusItem>(StringComparer.Ordinal);
        /// <summary>One status item per text, shared by every copy (KSelectable keys by the item).</summary>
        private static readonly Dictionary<string, StatusItem> statusItems = new Dictionary<string, StatusItem>(StringComparer.Ordinal);

        private string id;
        private int generation;
        private LogicGraph.Program program;
        private bool failedLogged, setAllow;
        private readonly Dictionary<string, int> sent = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Element> elements = new Dictionary<string, Element>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The compiled graph of this copy (null = none), for the canvas' live wire values (L2).</summary>
        public LogicGraph.Program Program => program;

        protected override void OnSpawn()
        {
            base.OnSpawn();
            id = gameObject.PrefabID().Name;
            // Workable.CompleteWork triggers WorkableCompleteWork on the building.
            Subscribe((int)GameHashes.WorkableCompleteWork, _ => workDone++);
        }

        protected override void OnCleanUp()
        {
            ClearStatus();
            base.OnCleanUp();
        }

        private void ClearStatus()
        {
            if (selectable != null) foreach (StatusItem si in shown.Values) selectable.RemoveStatusItem(si);
            shown.Clear();
        }

        public void Sim200ms(float dt)
        {
            if (LogicGraphPerf.Off) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { Run(dt); }
            finally { LogicGraphPerf.Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0; LogicGraphPerf.Calls++; }
        }

        /// <summary>One 200 ms tick: re-reads the file entry (or takes LogicGraphPerf's chart), recompiles on a new
        /// generation and runs the program.</summary>
        private void Run(float dt)
        {
            LogicGraphFiles.Entry e = LogicGraphFiles.Get(id);
            if (e == null) return;
            LogicGraph.Graph graph = LogicGraphPerf.Graph ?? e.Graph;
            int gen = LogicGraphPerf.Graph != null ? -LogicGraphPerf.Gen : e.Generation;
            if (gen != generation)
            {
                generation = gen;
                program = null;
                failedLogged = false;
                sent.Clear();
                if (setAllow && operational != null) { operational.SetFlag(allowFlag, true); setAllow = false; }
                ClearStatus();
                if (graph != null)
                {
                    try { program = LogicGraph.Compile(graph, this); }
                    catch (Exception ex) { LiveLog.Write($"LIVEDEV-LOGIC {id} compile failed: {ex.Message}"); }
                }
            }
            if (program == null) return;
            try { program.Tick(dt); }
            catch (Exception ex)
            {
                if (!failedLogged) LiveLog.Write($"LIVEDEV-LOGIC {id} at {Grid.PosToCell(this)} tick failed (graph stopped until the file changes): {ex}");
                failedLogged = true;
                program = null;
            }
        }

        private static Element ElementOf(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (!elements.TryGetValue(name, out Element el)) elements[name] = el = ElementLoader.FindElementByName(name);
            return el;
        }

        public float PortIn(string port) => ports != null ? ports.GetInputValue(port) : 0f;

        public float StorageKg(string element)
        {
            if (storage == null) return 0f;
            if (string.IsNullOrEmpty(element)) return storage.MassStored();
            Element el = ElementOf(element);
            return el != null ? storage.GetMassAvailable(el.id) : 0f;
        }

        public float Celsius() => primary != null ? primary.Temperature - 273.15f : 0f;

        public bool Operational() => operational != null && operational.IsOperational;

        public float ChargePercent() => battery != null ? battery.PercentFull * 100f : 0f;

        public void SetPort(string port, int value)
        {
            if (ports == null || (sent.TryGetValue(port, out int was) && was == value)) return;
            sent[port] = value;
            ports.SendSignal(port, value);
        }

        public void SetOperational(bool on)
        {
            if (operational == null) return;
            operational.SetFlag(allowFlag, on);
            setAllow = true;
        }

        public void SetLight(bool on)
        {
            if (light != null && light.enabled != on) light.enabled = on;
        }

        public void PlayAnim(string name, bool loop)
        {
            if (anim != null && !string.IsNullOrEmpty(name)) anim.Play(name, loop ? KAnim.PlayMode.Loop : KAnim.PlayMode.Once);
        }

        /// <summary>The cell and flow of the base building's main input (true) or output pipe, or false when it has none
        /// (BuildingDef.InputConduitType / OutputConduitType; solid conveyors are not pipes here).</summary>
        private bool Pipe(bool input, out ConduitFlow flow, out int cell)
        {
            flow = null; cell = Grid.InvalidCell;
            if (building == null) return false;
            ConduitType t = input ? building.Def.InputConduitType : building.Def.OutputConduitType;
            if (t != ConduitType.Gas && t != ConduitType.Liquid) return false;
            flow = Conduit.GetFlowManager(t);
            cell = input ? building.GetUtilityInputCell() : building.GetUtilityOutputCell();
            return flow != null && Grid.IsValidCell(cell);
        }

        public float PipeKg(bool input, string element)
        {
            if (!Pipe(input, out ConduitFlow flow, out int cell)) return 0f;
            ConduitFlow.ConduitContents c = flow.GetContents(cell);
            if (!string.IsNullOrEmpty(element)) { Element el = ElementOf(element); if (el == null || c.element != el.id) return 0f; }
            return c.mass;
        }

        public bool PipeConnected(bool input) => Pipe(input, out ConduitFlow flow, out int cell) && flow.HasConduit(cell);

        public bool PipeFull(bool input) => Pipe(input, out ConduitFlow flow, out int cell) && flow.IsConduitFull(cell);

        public float TakeFromPipe(string element, float kg)
        {
            if (storage == null || kg <= 0f || !Pipe(true, out ConduitFlow flow, out int cell)) return 0f;
            ConduitFlow.ConduitContents c = flow.GetContents(cell);
            if (c.mass <= 0f || c.element == SimHashes.Vacuum) return 0f;
            if (!string.IsNullOrEmpty(element)) { Element el = ElementOf(element); if (el == null || c.element != el.id) return 0f; }
            ConduitFlow.ConduitContents got = flow.RemoveElement(cell, Mathf.Min(kg, c.mass));
            if (got.mass <= 0f) return 0f;
            storage.AddElement(got.element, got.mass, got.temperature, got.diseaseIdx, got.diseaseCount);
            return got.mass;
        }

        public float PutIntoPipe(string element, float kg)
        {
            Element el = ElementOf(element);
            if (el == null || storage == null || kg <= 0f || !Pipe(false, out ConduitFlow flow, out int cell) || !flow.HasConduit(cell)) return 0f;
            float m = Mathf.Min(kg, storage.GetMassAvailable(el.id));
            if (m <= 0f) return 0f;
            storage.ConsumeAndGetDisease(el.tag, m, out float took, out Klei.SimUtil.DiseaseInfo di, out float t);
            if (took <= 0f) return 0f;
            float added = flow.AddElement(cell, el.id, took, t, di.idx, di.count);
            // What the pipe could not take goes back, so no mass is lost.
            if (took - added > 0f) storage.AddElement(el.id, took - added, t, byte.MaxValue, 0);
            return added;
        }

        public bool Powered() => consumer != null && consumer.IsPowered;

        public float Watts() => consumer != null ? consumer.WattsUsed : 0f;

        public void UsePower(bool on, float watts)
        {
            if (consumer == null) return;
            if (consumer.BaseWattageRating != watts) consumer.BaseWattageRating = watts;
            // EnergyConsumer.WattsUsed is the rating only while Operational.IsActive.
            if (operational != null && operational.IsActive != on) operational.SetActive(on);
        }

        public void MakePower(float joules)
        {
            if (generator != null && joules > 0f) generator.GenerateJoules(joules);
        }

        public float Consume(string element, float kg)
        {
            Element el = ElementOf(element);
            if (el == null || storage == null || kg <= 0f) return 0f;
            storage.ConsumeAndGetDisease(el.tag, kg, out float took, out _, out _);
            return took;
        }

        public void Store(string element, float kg, float celsius)
        {
            Element el = ElementOf(element);
            if (el == null || kg <= 0f) return;
            if (storage == null) { Emit(element, kg, celsius); return; } // no storage: into the cell, never deleted
            storage.AddElement(el.id, kg, celsius + 273.15f, byte.MaxValue, 0);
        }

        public bool State(string which)
        {
            switch (which)
            {
                case "overheated": return selectable != null && selectable.HasStatusItem(Db.Get().BuildingStatusItems.Overheated);
                case "broken": return hp != null && hp.IsBroken;
                case "enabled": return enabledButton == null || enabledButton.IsEnabled;
                case "operated": return workable != null && workable.worker != null;
                default: return false;
            }
        }

        public int WorkDone() => workDone;

        public void ShowStatus(string key, string text, bool on)
        {
            if (selectable == null) return;
            if (on)
            {
                if (shown.ContainsKey(key)) return;
                string t = string.IsNullOrEmpty(text) ? "Working" : text;
                if (!statusItems.TryGetValue(t, out StatusItem si))
                    statusItems[t] = si = new StatusItem("LiveDevLogic_" + statusItems.Count, t, t, "", StatusItem.IconType.Info,
                                                         NotificationType.Neutral, false, OverlayModes.None.ID);
                selectable.AddStatusItem(si);
                shown[key] = si;
            }
            else if (shown.TryGetValue(key, out StatusItem si))
            {
                selectable.RemoveStatusItem(si);
                shown.Remove(key);
            }
        }

        public void Emit(string element, float kg, float celsius)
        {
            Element el = ElementOf(element);
            if (el == null || kg <= 0f) return;
            SimMessages.AddRemoveSubstance(Grid.PosToCell(this), el.id, CellEventLogger.Instance.ElementEmitted, kg, celsius + 273.15f, byte.MaxValue, 0);
        }
    }

    /// <summary>
    /// Building logic editor, the COMPONENTS forms: a studio building's numbers
    /// set by the owner instead of the base building's, kept as "set.&lt;key&gt;=&lt;value&gt;" lines in its clone file
    /// (livedev-buildings/&lt;Id&gt;.txt, KanimClones). At launch CloneConfig applies them to the new def
    /// (CreateBuildingDef) and prefab (DoPostConfigureComplete); from the studio, Live applies them at once to the def,
    /// the prefab and every placed copy (no relaunch). The fields are read off the BASE building's prefab, so a key
    /// that is removed goes back to the base value. Keys:
    /// power.watts (BuildingDef.EnergyConsumptionWhenActive; EnergyConsumer.BaseWattageRating takes it at OnSpawn),
    /// generator.watts (BuildingDef.GeneratorWattageRating, read live by Generator),
    /// storage&lt;n&gt;.capacityKg (Storage.capacityKg), converter&lt;n&gt;.in&lt;i&gt;.element|kgPerSecond and
    /// converter&lt;n&gt;.out&lt;i&gt;.element|kgPerSecond|celsius (ElementConverter.ConsumedElement / OutputElement),
    /// consumer&lt;n&gt;.element|kgPerSecond (ElementConsumer; the rate goes to the sim by RefreshConsumptionRate),
    /// emitter&lt;n&gt;.element|kgPerSecond|celsius (ElementEmitter.outputElement), light.range|lux|color
    /// (Light2D setters, then FullRefresh).
    /// </summary>
    public static class CloneTune
    {
        public const string Prefix = "set.";

        public sealed class Field
        {
            public string Key, Group, Label, Base, Kind; // Kind: num, el, color
            public bool PlacedLater;                     // placed copies take it only when they are rebuilt or reloaded
        }

        private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

        private static string F(float v) => v.ToString("0.#####", Inv);

        public static bool Num(string s, out float v) =>
            float.TryParse((s ?? "").Trim(), System.Globalization.NumberStyles.Float, Inv, out v) && !float.IsNaN(v) && !float.IsInfinity(v);

        /// <summary>The set. lines of a clone file, key -> value.</summary>
        public static Dictionary<string, string> Read(string file)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            if (file == null || !File.Exists(file)) return d;
            foreach (string raw in File.ReadAllLines(file))
            {
                string l = raw.Trim();
                if (!l.StartsWith(Prefix, StringComparison.Ordinal)) continue;
                int eq = l.IndexOf('=');
                if (eq <= Prefix.Length) continue;
                d[l.Substring(Prefix.Length, eq - Prefix.Length).Trim()] = l.Substring(eq + 1).Trim();
            }
            return d;
        }

        /// <summary>The clone file's text with its set. lines replaced by <paramref name="sets"/> (other lines kept as they are).</summary>
        public static string With(string text, Dictionary<string, string> sets)
        {
            var keep = new List<string>();
            foreach (string raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                string l = raw.Trim();
                if (l.StartsWith(Prefix, StringComparison.Ordinal) || l.StartsWith("# components (studio", StringComparison.Ordinal)) continue;
                keep.Add(raw);
            }
            while (keep.Count > 0 && keep[keep.Count - 1].Trim().Length == 0) keep.RemoveAt(keep.Count - 1);
            var sb = new System.Text.StringBuilder();
            foreach (string l in keep) sb.Append(l).Append('\n');
            if (sets.Count > 0)
            {
                sb.Append("# components (studio Building logic, no block picked): numbers that replace the base building's\n");
                foreach (KeyValuePair<string, string> kv in sets.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append(Prefix).Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
            }
            return sb.ToString();
        }

        private static string ElName(SimHashes h)
        {
            Element e = ElementLoader.FindElementByHash(h);
            return e != null ? e.id.ToString() : h.ToString();
        }

        private static string ElName(Tag t)
        {
            Element e = ElementLoader.GetElement(t);
            return e != null ? e.id.ToString() : t.Name;
        }

        /// <summary>The fields a building made from <paramref name="baseId"/> has, with the base building's values.</summary>
        public static List<Field> Fields(string baseId)
        {
            var list = new List<Field>();
            BuildingDef def = Assets.GetBuildingDef(baseId);
            GameObject go = def != null ? def.BuildingComplete : null;
            if (go == null) return list;
            void Add(string key, string group, string label, string v, string kind = "num", bool later = false) =>
                list.Add(new Field { Key = key, Group = group, Label = label, Base = v, Kind = kind, PlacedLater = later });
            if (go.GetComponent<EnergyConsumer>() != null) Add("power.watts", "Power use", "watts", F(def.EnergyConsumptionWhenActive));
            if (go.GetComponent<Generator>() != null) Add("generator.watts", "Power made", "watts", F(def.GeneratorWattageRating));
            Storage[] ss = go.GetComponents<Storage>();
            for (int i = 0; i < ss.Length; i++) Add("storage" + i + ".capacityKg", ss.Length > 1 ? "Storage " + (i + 1) : "Storage", "capacity kg", F(ss[i].capacityKg));
            ElementConverter[] cs = go.GetComponents<ElementConverter>();
            for (int c = 0; c < cs.Length; c++)
            {
                string g = cs.Length > 1 ? "Converter " + (c + 1) : "Converter";
                ElementConverter.ConsumedElement[] ins = cs[c].consumedElements ?? new ElementConverter.ConsumedElement[0];
                for (int i = 0; i < ins.Length; i++)
                {
                    Add($"converter{c}.in{i}.element", g, "takes " + (i + 1), ElName(ins[i].Tag), "el");
                    Add($"converter{c}.in{i}.kgPerSecond", g, "  kg/s", F(ins[i].MassConsumptionRate));
                }
                ElementConverter.OutputElement[] outs = cs[c].outputElements ?? new ElementConverter.OutputElement[0];
                for (int i = 0; i < outs.Length; i++)
                {
                    Add($"converter{c}.out{i}.element", g, "makes " + (i + 1), ElName(outs[i].elementHash), "el");
                    Add($"converter{c}.out{i}.kgPerSecond", g, "  kg/s", F(outs[i].massGenerationRate));
                    Add($"converter{c}.out{i}.celsius", g, outs[i].useEntityTemperature ? "  at least °C" : "  °C", F(outs[i].minOutputTemperature - 273.15f));
                }
            }
            ElementConsumer[] ec = go.GetComponents<ElementConsumer>();
            for (int i = 0; i < ec.Length; i++)
            {
                string g = ec.Length > 1 ? "Absorbs " + (i + 1) : "Absorbs from the air";
                Add($"consumer{i}.element", g, "element", ElName(ec[i].elementToConsume), "el", true);
                Add($"consumer{i}.kgPerSecond", g, "kg/s", F(ec[i].consumptionRate));
            }
            ElementEmitter[] em = go.GetComponents<ElementEmitter>();
            for (int i = 0; i < em.Length; i++)
            {
                string g = em.Length > 1 ? "Emits " + (i + 1) : "Emits";
                Add($"emitter{i}.element", g, "element", ElName(em[i].outputElement.elementHash), "el", true);
                Add($"emitter{i}.kgPerSecond", g, "kg/s", F(em[i].outputElement.massGenerationRate), "num", true);
                Add($"emitter{i}.celsius", g, "°C", F(em[i].outputElement.minOutputTemperature - 273.15f), "num", true);
            }
            Light2D light = go.GetComponent<Light2D>();
            if (light != null)
            {
                Add("light.range", "Light", "range (tiles)", F(light.Range));
                Add("light.lux", "Light", "lux", light.Lux.ToString(Inv));
                Add("light.color", "Light", "colour RRGGBB", ColorUtility.ToHtmlStringRGB(light.Color), "color");
            }
            return list;
        }

        /// <summary>Why <paramref name="v"/> is not a value for <paramref name="f"/>, or null.</summary>
        public static string Check(Field f, string v)
        {
            v = (v ?? "").Trim();
            if (f.Kind == "el") return ElementLoader.FindElementByName(v) == null ? "no element is named " + v : null;
            if (f.Kind == "color") return ColorUtility.TryParseHtmlString("#" + v.TrimStart('#'), out _) ? null : v + " is not a colour (RRGGBB, e.g. FFD27F)";
            if (!Num(v, out float x)) return v + " is not a number (use a dot for decimals)";
            if (x < (f.Key.EndsWith(".celsius", StringComparison.Ordinal) ? -273.15f : 0f)) return v + " is below the least it can be";
            return null;
        }

        /// <summary>Boot: the def's own numbers (CloneConfig.CreateBuildingDef).</summary>
        public static void ApplyDef(BuildingDef d, Dictionary<string, string> sets)
        {
            if (d == null || sets == null) return;
            if (sets.TryGetValue("power.watts", out string w) && Num(w, out float pw)) d.EnergyConsumptionWhenActive = pw;
            if (sets.TryGetValue("generator.watts", out string g) && Num(g, out float gw)) d.GeneratorWattageRating = gw;
        }

        /// <summary>Puts one value into a building object: the prefab (<paramref name="placed"/> false) or a placed copy.
        /// Returns what did not take, or null.</summary>
        public static string Put(GameObject go, string key, string v, bool placed)
        {
            if (go == null) return null;
            string[] k = key.Split('.');
            int Ix(string part, string head) => part.StartsWith(head, StringComparison.Ordinal) && int.TryParse(part.Substring(head.Length), out int n) ? n : -1;
            Num(v, out float x);
            Element el = ElementLoader.FindElementByName((v ?? "").Trim());
            if (k[0] == "power" && k.Length == 2)
            {
                if (placed) { EnergyConsumer e = go.GetComponent<EnergyConsumer>(); if (e != null) e.BaseWattageRating = x; }
                return null;
            }
            if (k[0] == "generator") return null; // the def's number, read live (Generator.WattageRating)
            int at;
            if ((at = Ix(k[0], "storage")) >= 0 && k.Length == 2)
            {
                Storage[] ss = go.GetComponents<Storage>();
                if (at >= ss.Length) return key + ": no such storage";
                ss[at].capacityKg = x;
                return null;
            }
            if ((at = Ix(k[0], "converter")) >= 0 && k.Length == 3)
            {
                ElementConverter[] cs = go.GetComponents<ElementConverter>();
                if (at >= cs.Length) return key + ": no such converter";
                ElementConverter ec = cs[at];
                int i;
                if ((i = Ix(k[1], "in")) >= 0)
                {
                    if (ec.consumedElements == null || i >= ec.consumedElements.Length) return key + ": no such input";
                    if (k[2] == "kgPerSecond") ec.consumedElements[i].MassConsumptionRate = x;
                    else if (k[2] == "element" && el != null && ec.consumedElements[i].Tag != el.tag) // Live re-puts every value: only a change retargets deliveries
                    {
                        Tag was = ec.consumedElements[i].Tag;
                        ec.consumedElements[i].Tag = el.tag;
                        // What fills the storage with the old input asks for the new one (ManualDeliveryKG.RequestedItemTag
                        // aborts the delivery under way; ConduitConsumer.capacityTag).
                        foreach (ManualDeliveryKG m in go.GetComponents<ManualDeliveryKG>())
                            if (m.RequestedItemTag == was) { if (placed) m.RequestedItemTag = el.tag; else Traverse.Create(m).Field("requestedItemTag").SetValue(el.tag); }
                        foreach (ConduitConsumer cc in go.GetComponents<ConduitConsumer>())
                            if (cc.capacityTag == was) cc.capacityTag = el.tag;
                    }
                    return null;
                }
                if ((i = Ix(k[1], "out")) >= 0)
                {
                    if (ec.outputElements == null || i >= ec.outputElements.Length) return key + ": no such output";
                    if (k[2] == "kgPerSecond") ec.outputElements[i].massGenerationRate = x;
                    else if (k[2] == "celsius") ec.outputElements[i].minOutputTemperature = x + 273.15f;
                    else if (k[2] == "element" && el != null) ec.outputElements[i].elementHash = el.id;
                    return null;
                }
                return key + ": unknown";
            }
            if ((at = Ix(k[0], "consumer")) >= 0 && k.Length == 2)
            {
                ElementConsumer[] cs = go.GetComponents<ElementConsumer>();
                if (at >= cs.Length) return key + ": no such absorber";
                if (k[1] == "kgPerSecond") { cs[at].consumptionRate = x; if (placed) cs[at].RefreshConsumptionRate(); }
                else if (k[1] == "element" && el != null && !placed) cs[at].elementToConsume = el.id; // the sim keeps a placed one's element (SimMessages.AddElementConsumer at register)
                return null;
            }
            if ((at = Ix(k[0], "emitter")) >= 0 && k.Length == 2)
            {
                ElementEmitter[] es = go.GetComponents<ElementEmitter>();
                if (at >= es.Length) return key + ": no such emitter";
                if (placed) return null; // the sim keeps a placed emitter's settings (SimMessages.ModifyElementEmitter at activation)
                if (k[1] == "kgPerSecond") es[at].outputElement.massGenerationRate = x;
                else if (k[1] == "celsius") es[at].outputElement.minOutputTemperature = x + 273.15f;
                else if (k[1] == "element" && el != null) es[at].outputElement.elementHash = el.id;
                return null;
            }
            if (k[0] == "light" && k.Length == 2)
            {
                Light2D l = go.GetComponent<Light2D>();
                if (l == null) return key + ": no light";
                if (k[1] == "range") l.Range = x;
                else if (k[1] == "lux") l.Lux = Mathf.RoundToInt(x);
                else if (k[1] == "color" && ColorUtility.TryParseHtmlString("#" + (v ?? "").Trim().TrimStart('#'), out Color c)) l.Color = c;
                if (placed) l.FullRefresh();
                return null;
            }
            return key + ": unknown";
        }

        /// <summary>Boot: the prefab (CloneConfig.DoPostConfigureComplete).</summary>
        public static void ApplyPrefab(GameObject go, Dictionary<string, string> sets, string id)
        {
            if (go == null || sets == null || sets.Count == 0) return;
            var bad = new List<string>();
            foreach (KeyValuePair<string, string> kv in sets)
            {
                try { string why = Put(go, kv.Key, kv.Value, false); if (why != null) bad.Add(why); }
                catch (Exception e) { bad.Add(kv.Key + ": " + e.Message); }
            }
            LiveLog.Write($"LIVEDEV-TUNE {id}: {sets.Count} component setting(s) at boot" + (bad.Count > 0 ? ", skipped " + string.Join("; ", bad) : ""));
        }

        /// <summary>From the studio: every field of the building (an override, else the base value) onto its def, its prefab
        /// and every placed copy. Returns a line for the footer.</summary>
        public static string Live(string id, string baseId, Dictionary<string, string> sets)
        {
            BuildingDef def = Assets.GetBuildingDef(id);
            if (def == null) return "the building registers at the next launch; its numbers apply from then";
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Field f in Fields(baseId)) values[f.Key] = sets.TryGetValue(f.Key, out string v) ? v : f.Base;
            ApplyDef(def, values);
            var bad = new HashSet<string>(StringComparer.Ordinal);
            int placed = 0;
            void All(GameObject go, bool p)
            {
                foreach (KeyValuePair<string, string> kv in values)
                {
                    try { string why = Put(go, kv.Key, kv.Value, p); if (why != null) bad.Add(why); }
                    catch (Exception e) { bad.Add(kv.Key + ": " + e.Message); }
                }
            }
            All(def.BuildingComplete, false);
            foreach (BuildingComplete bc in Components.BuildingCompletes.Items)
            {
                if (bc == null || bc.Def != def) continue;
                All(bc.gameObject, true);
                placed++;
            }
            string line = $"{sets.Count} number(s) set, applied to the building and {placed} placed cop{(placed == 1 ? "y" : "ies")}";
            LiveLog.Write($"LIVEDEV-TUNE {id}: live, " + line + (bad.Count > 0 ? ", skipped " + string.Join("; ", bad) : ""));
            return line + (bad.Count > 0 ? " (skipped " + string.Join("; ", bad) + ")" : "");
        }
    }
}
