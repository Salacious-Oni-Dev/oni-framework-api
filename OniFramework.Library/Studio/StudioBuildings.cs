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
    /// A building's utility ports as the Kanim Studio's PORTS panel edits them (conduit, power and logic in/out cells
    /// on the building kanim, exported with the definition). Saved beside the kanim as the sidecar
    /// &lt;mod&gt;/livedev-defs/&lt;kanim&gt;.building.yaml in the lab's <c>lab: 0</c> shape (additive fields, so a
    /// <c>lab: 0</c> loader still reads it). The game never reads it.
    /// <para>Cells are Klei CellOffsets from the building's origin cell (Klei's BuildingDef.GenerateOffsets:
    /// x from width/2 - width + 1, y from 0 at the bottom row), the space of BuildingDef.UtilityInputOffset,
    /// PowerInputOffset and LogicPorts.Port.cellOffset. Kinds map to BuildingDef: gas/liquid/solid in/out =
    /// InputConduitType/OutputConduitType + UtilityInput/OutputOffset (the first of each direction; later ones are
    /// secondary ports, ISecondaryInput/Output), power in/out = RequiresPowerInput/Output + PowerInput/OutputOffset,
    /// logic in/out = LogicInputPorts/LogicOutputPorts (one Port per entry, by id).</para>
    /// </summary>
    public static class KanimPorts
    {
        public static readonly string[] Kinds = { "gas", "liquid", "solid", "power", "logic" };

        public sealed class Port
        {
            public string Kind, Dir, Id;
            public int X, Y;
        }

        public sealed class Def
        {
            public string Building;
            public int W = 1, H = 1;
            public readonly List<Port> Ports = new List<Port>();
        }

        public static string PathOf(string modRoot, string kanim) =>
            Path.Combine(Path.Combine(modRoot, "livedev-defs"), kanim + ".building.yaml");

        /// <summary>The footprint's x range: Klei's BuildingDef.GenerateOffsets.</summary>
        public static int MinX(int w) => w / 2 - w + 1;

        /// <summary>The sidecar of <paramref name="kanim"/>, or a 1x1 building with no ports when there is none.</summary>
        public static Def Load(string modRoot, string kanim, out string error)
        {
            error = null;
            var d = new Def { Building = kanim };
            KanimBuildData.Clear(kanim);
            string path = PathOf(modRoot, kanim);
            if (!File.Exists(path)) return d;
            try
            {
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    Match m = Regex.Match(line, @"^size:\s*\[\s*(\d+)\s*,\s*(\d+)\s*\]");
                    if (m.Success) { d.W = Math.Max(1, int.Parse(m.Groups[1].Value)); d.H = Math.Max(1, int.Parse(m.Groups[2].Value)); continue; }
                    if (KanimBuildData.Parse(kanim, line)) continue;
                    if (!line.StartsWith("- {", StringComparison.Ordinal)) continue;
                    var p = new Port
                    {
                        Kind = Field(line, "kind"), Dir = Field(line, "dir"), Id = Field(line, "id"),
                    };
                    Match c = Regex.Match(line, @"cell:\s*\[\s*(-?\d+)\s*,\s*(-?\d+)\s*\]");
                    if (p.Kind == null || p.Dir == null || !c.Success) { error = "unreadable port line: " + line; continue; }
                    p.X = int.Parse(c.Groups[1].Value); p.Y = int.Parse(c.Groups[2].Value);
                    d.Ports.Add(p);
                }
            }
            catch (Exception ex) { error = "cannot read " + path + ": " + ex.Message; }
            return d;
        }

        private static string Field(string line, string key)
        {
            Match m = Regex.Match(line, @"[{,]\s*" + key + @":\s*([A-Za-z0-9_]+)");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>The yaml text: ports sorted kind, dir, y, x; conduit ports after the first of a direction carry
        /// <c>secondary: true</c>; logic ports carry their id.</summary>
        public static string Text(Def d)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("lab: 0\n");
            sb.Append("building: ").Append(d.Building).Append('\n');
            sb.Append("size: [").Append(d.W).Append(", ").Append(d.H).Append("]        # width, height in cells\n");
            if (d.Ports.Count == 0) sb.Append("ports: []\n");
            else
            {
                sb.Append("ports:\n");
                var seen = new HashSet<string>();
                foreach (Port p in Sorted(d))
                {
                    sb.Append("  - {kind: ").Append(p.Kind).Append(", dir: ").Append(p.Dir).Append(", cell: [").Append(p.X).Append(", ").Append(p.Y).Append(']');
                    if (p.Kind == "logic") sb.Append(", id: ").Append(p.Id);
                    else if (p.Kind != "power" && !seen.Add("conduit|" + p.Dir)) sb.Append(", secondary: true");
                    sb.Append("}\n");
                }
            }
            KanimBuildData.AppendText(sb, d.Building);
            return sb.ToString();
        }

        public static List<Port> Sorted(Def d) => d.Ports
            .OrderBy(p => Array.IndexOf(Kinds, p.Kind)).ThenBy(p => p.Dir == "in" ? 0 : 1).ThenBy(p => p.Y).ThenBy(p => p.X).ToList();

        /// <summary>Problems that would stop the definition from building as BuildingDef declares ports; empty = valid.</summary>
        public static List<string> Problems(Def d)
        {
            var list = new List<string>();
            int minX = MinX(d.W);
            foreach (Port p in d.Ports)
                if (p.X < minX || p.X >= minX + d.W || p.Y < 0 || p.Y >= d.H)
                    list.Add($"{p.Kind} {p.Dir} at ({p.X}, {p.Y}) is outside the {d.W}x{d.H} footprint");
            foreach (string dir in new[] { "in", "out" })
                if (d.Ports.Count(p => p.Kind == "power" && p.Dir == dir) > 1)
                    list.Add($"more than one power {dir} (BuildingDef has one Power{(dir == "in" ? "Input" : "Output")}Offset)");
            foreach (var g in d.Ports.Where(p => p.Kind == "logic").GroupBy(p => p.Id).Where(g => g.Count() > 1))
                list.Add($"logic id {g.Key} is used {g.Count()} times");
            return list;
        }

        /// <summary>Click on cell (x, y) with kind and dir: no port of that kind there adds one; the same kind and dir
        /// removes it; the same kind with the other dir turns it round. (Each kind is its own grid layer, so different
        /// kinds may share a cell, as a liquid and a power port do on Klei buildings.)</summary>
        public static string Toggle(Def d, string kind, string dir, int x, int y)
        {
            Port at = d.Ports.FirstOrDefault(p => p.Kind == kind && p.X == x && p.Y == y);
            if (at != null && at.Dir == dir) { d.Ports.Remove(at); return $"removed {kind} {dir} at ({x}, {y})"; }
            if (at != null) { at.Dir = dir; if (kind == "logic") at.Id = NextId(d, dir); return $"{kind} at ({x}, {y}) is now {dir}"; }
            d.Ports.Add(new Port { Kind = kind, Dir = dir, X = x, Y = y, Id = kind == "logic" ? NextId(d, dir) : null });
            return $"added {kind} {dir} at ({x}, {y})";
        }

        private static string NextId(Def d, string dir)
        {
            for (int n = 1; ; n++)
            {
                string id = "logic_" + dir + "_" + n;
                if (!d.Ports.Any(p => p.Kind == "logic" && p.Id == id)) return id;
            }
        }

        /// <summary>Writes the sidecar (backup first, then tmp + replace). Null on success.</summary>
        /// <summary>The footprint and ports a game building declares (BuildingDef WidthInCells/HeightInCells, utility,
        /// power and logic port offsets), as a studio sidecar for kanim <paramref name="kanim"/>.</summary>
        public static Def FromDef(BuildingDef b, string kanim)
        {
            var d = new Def { Building = kanim, W = Math.Max(1, b.WidthInCells), H = Math.Max(1, b.HeightInCells) };
            string Conduit(ConduitType t) => t == ConduitType.Gas ? "gas" : t == ConduitType.Liquid ? "liquid" : t == ConduitType.Solid ? "solid" : null;
            void Add(string kind, string dir, CellOffset o, string id)
            {
                if (kind == null) return;
                d.Ports.Add(new Port { Kind = kind, Dir = dir, X = o.x, Y = o.y, Id = id });
            }
            Add(Conduit(b.InputConduitType), "in", b.UtilityInputOffset, null);
            Add(Conduit(b.OutputConduitType), "out", b.UtilityOutputOffset, null);
            if (b.RequiresPowerInput) Add("power", "in", b.PowerInputOffset, null);
            if (b.RequiresPowerOutput) Add("power", "out", b.PowerOutputOffset, null);
            void Logic(List<LogicPorts.Port> ports, string dir)
            {
                if (ports == null) return;
                for (int i = 0; i < ports.Count; i++)
                {
                    string id = HashCache.Get().Get(ports[i].id.HashValue);
                    if (string.IsNullOrEmpty(id) || !Regex.IsMatch(id, "^[A-Za-z0-9_]+$")) id = "logic_" + dir + "_" + (i + 1);
                    Add("logic", dir, ports[i].cellOffset, id);
                }
            }
            Logic(b.LogicInputPorts, "in");
            Logic(b.LogicOutputPorts, "out");
            return d;
        }

        public static string Save(string modRoot, Def d)
        {
            string path = PathOf(modRoot, d.Building);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                KanimBackup.Before(path);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, Text(d));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                LiveLog.Write($"LIVEDEV-PORTS saved {path}: {d.W}x{d.H}, {d.Ports.Count} port(s), {Problems(d).Count} problem(s)");
                return null;
            }
            catch (Exception ex)
            {
                LiveLog.Write("LIVEDEV-PORTS save failed for " + path + ": " + ex.Message);
                return "ports not saved: " + ex.Message;
            }
        }
    }

    /// <summary>The core BuildingDef values of a studio building definition, written as the <c>def:</c> block of
    /// the same livedev-defs sidecar as <see cref="KanimPorts"/> (lab: 0 shape, additive). Keys are the argument names of
    /// BuildingTemplates.CreateBuildingDef and BuildingDef field names in snake_case. A building with no edited value writes no block.</summary>
    public static class KanimBuildData
    {
        public sealed class Field
        {
            public string Key, Label, Default;
            public float Step;
            public bool Signed;
            public string[] Choices;
        }

        /// <summary>TUNING.MATERIALS category tags.</summary>
        public static readonly string[] Materials = { "BuildableRaw", "Metal", "RefinedMetal", "Plastic", "BuildableAny" };

        public static readonly Field[] Fields =
        {
            Num("hitpoints", "HP", "30", 10f),
            Num("construction_time", "Build s", "30", 10f),
            Num("construction_mass", "Mass kg", "200", 25f),
            Pick("construction_materials", "Material", "Metal", Materials),
            Num("melting_point", "Melt K", "1600", 100f),
            Pick("build_location_rule", "Place", "OnFloor", Enum.GetNames(typeof(BuildLocationRule))),
            Num("decor_amount", "Decor", "0", 5f, true),
            Num("decor_radius", "Decor r", "1", 1f),
            Num("noise_amount", "Noise", "0", 5f, true),
            Num("noise_radius", "Noise r", "0", 1f),
            Num("energy_consumption_when_active", "Power W", "0", 10f),
            Num("exhaust_kilowatts_when_active", "Exh kW", "0", 0.25f),
            Num("self_heat_kilowatts_when_active", "Heat kW", "0", 0.25f),
            Num("overheat_temperature", "Ovh K", "348.15", 25f),
        };

        private static Field Num(string key, string label, string def, float step, bool signed = false) =>
            new Field { Key = key, Label = label, Default = def, Step = step, Signed = signed };

        private static Field Pick(string key, string label, string def, string[] choices) =>
            new Field { Key = key, Label = label, Default = def, Choices = choices };

        private static readonly Dictionary<string, Dictionary<string, string>> byBuilding = new Dictionary<string, Dictionary<string, string>>();

        public static void Clear(string building) => byBuilding.Remove(building ?? "");

        public static string Get(string building, Field f) =>
            building != null && byBuilding.TryGetValue(building, out var v) && v.TryGetValue(f.Key, out string s) ? s : f.Default;

        /// <summary>Sets a value as typed or stepped. Refused (with the reason) when it would not stay one yaml token.</summary>
        public static string Set(string building, Field f, string value)
        {
            value = (value ?? "").Trim();
            if (!Regex.IsMatch(value, @"^[A-Za-z0-9_.\-]+$")) return $"{f.Label}: '{value}' is not a single value";
            if (!byBuilding.TryGetValue(building, out var v)) byBuilding[building] = v = new Dictionary<string, string>();
            v[f.Key] = value;
            return null;
        }

        /// <summary>The value one step up (+1) or down (-1): numbers by the field's step, choices to the next one.</summary>
        public static string Stepped(string building, Field f, int sign)
        {
            string cur = Get(building, f);
            if (f.Choices != null)
            {
                int i = Array.IndexOf(f.Choices, cur);
                int n = f.Choices.Length;
                return f.Choices[((i < 0 ? 0 : i + sign) % n + n) % n];
            }
            float x = float.TryParse(cur, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float p) ? p : 0f;
            x = Mathf.Round((x + sign * f.Step) / f.Step) * f.Step;
            if (!f.Signed) x = Mathf.Max(0f, x);
            return x.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Reads one trimmed sidecar line; true when it was a def value.</summary>
        public static bool Parse(string building, string line)
        {
            Match m = Regex.Match(line, @"^([a-z_]+):\s*([A-Za-z0-9_.\-]+)\s*(#.*)?$");
            if (!m.Success) return false;
            foreach (Field f in Fields)
                if (f.Key == m.Groups[1].Value) { Set(building, f, m.Groups[2].Value); return true; }
            return false;
        }

        public static void AppendText(System.Text.StringBuilder sb, string building)
        {
            if (building == null || !byBuilding.ContainsKey(building)) return;
            sb.Append("def:                # BuildingTemplates.CreateBuildingDef arguments + BuildingDef fields\n");
            foreach (Field f in Fields) sb.Append("  ").Append(f.Key).Append(": ").Append(Get(building, f)).Append('\n');
        }

        /// <summary>Why a value would not build; null = fine.</summary>
        public static string Problem(string building, Field f)
        {
            string v = Get(building, f);
            if (f.Choices != null)
            {
                if (f.Key == "build_location_rule" && Array.IndexOf(f.Choices, v) < 0) return $"{f.Label}: {v} is not a BuildLocationRule";
                return null;
            }
            if (!float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x)) return $"{f.Label}: {v} is not a number";
            if (!f.Signed && x < 0f) return $"{f.Label}: {v} is below 0";
            if ((f.Key == "hitpoints" || f.Key == "construction_mass" || f.Key == "melting_point" || f.Key == "overheat_temperature") && x <= 0f)
                return $"{f.Label} must be above 0";
            return null;
        }
    }

    /// <summary>
    /// File > Copy from game... "as a new building": a building that is a base-game building with
    /// a studio kanim. The studio writes one definition per building, &lt;mod&gt;/livedev-buildings/&lt;Id&gt;.txt
    /// (base=, kanim=, name=), next to the kanim copy; at the next launch LiveDev registers each one:
    /// - GeneratedBuildings.LoadGeneratedBuildings postfix: a CloneConfig that runs the base building's own config
    ///   (BuildingConfigManager.configTable) with the new ID, name and kanim, then
    ///   ModUtil.AddBuildingToPlanScreen next to the base in its category and subcategory;
    /// - Db.Initialize postfix: the ID joins the tech that unlocks the base (Tech.unlockedItemIDs).
    /// A building cannot be added to a running game (its prefabs are made once at boot, RegisterBuilding), so the
    /// new building appears after a relaunch. It lives only while LiveDev is installed: it is a lab definition.
    /// </summary>
    public static class KanimClones
    {
        public const string Dir = "livedev-buildings";

        public struct Clone
        {
            public string Id, Base, Kanim, Name, File;
            public string Category, Subcategory, Tech, ComponentSchema;

            /// <summary>The banks named on the
            /// definition's loop= line, which keep looping in the world whatever the base building's controller
            /// plays them in. Null when the line is absent: then only the DefaultAnimState loops (CloneLoopRule.EffectiveSet).</summary>
            public ISet<string> Loop;

            /// <summary>The plan category as a hash. Category holds either a name ("Base") or, when it
            /// was taken from a base building's PLANORDER entry, HashedString.ToString()'s "0x..." form
            /// which hashing again would turn into an unknown category.</summary>
            public HashedString CategoryHash
            {
                get
                {
                    string s = Category ?? "Utilities";
                    if (s.StartsWith("0x", StringComparison.Ordinal) &&
                        uint.TryParse(s.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out uint h))
                        return new HashedString(unchecked((int)h));
                    return new HashedString(s);
                }
            }
        }

        /// <summary>A building ID from a kanim name: air_con_blue -> AirConBlue.</summary>
        public static string IdOf(string kanim) =>
            string.Concat(kanim.Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries).Select(p => char.ToUpperInvariant(p[0]) + p.Substring(1)));

        /// <summary>Writes the definition of a building that is <paramref name="baseDef"/> with kanim <paramref name="kanim"/>.</summary>
        public static string Write(string modRoot, BuildingDef baseDef, string kanim, out string line)
        {
            line = null;
            string id = IdOf(kanim);
            if (id.Length == 0) return "no building ID from " + kanim;
            if (Assets.GetBuildingDef(id) != null) return $"a building {id} exists already: pick another name";
            string dir = Path.Combine(modRoot, Dir);
            string path = Path.Combine(dir, id + ".txt");
            if (File.Exists(path)) return "already defined: " + path;
            string name = StripLinks(baseDef.Name) + " (" + kanim + ")";
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, "# LiveDev building clone (KanimClones): a base-game building with a studio kanim, registered at launch\n" +
                                    $"base={baseDef.PrefabID}\nkanim={kanim}\nname={name}\n");
            line = $"new building {id} (= {baseDef.PrefabID} with this kanim) in {path}: it appears in the build menu after a relaunch";
            return null;
        }

        private static string StripLinks(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "", "<[^>]*>", "");

        /// <summary>Every definition in enabled mods: dev, local and Steam Workshop alike: an exported studio building
        /// installed from the Workshop registers like the local copy it was exported from.</summary>
        public static List<Clone> All()
        {
            var selected = new Dictionary<string, Clone>(StringComparer.Ordinal);
            foreach (KMod.Mod m in Global.Instance.modManager.mods)
            {
                // Mod.IsActive() is "some content loaded", and an
                // anim-only studio mod loads nothing until Assets.OnPrefabInit (Content.Animation), after OnAllModsLoaded;
                // enabled in mods.json is the test here.
                if (!m.IsEnabledForActiveDlc()) continue;
                string root = m.ContentPath ?? "";
                var installed = new Dictionary<string, Clone>(StringComparer.Ordinal);
                string store = Path.Combine(root, InstalledDir);
                if (Directory.Exists(store))
                    foreach (string entry in Directory.GetDirectories(store).OrderBy(x => x, StringComparer.Ordinal))
                    {
                        string id = Path.GetFileName(entry);
                        string snapshot = InstalledRootOf(root, id);
                        Clone c;
                        if (snapshot != null && ReadClone(Path.Combine(snapshot, Dir, id + ".txt"), out c))
                            installed[id] = c;
                    }
                var local = new Dictionary<string, Clone>(installed, StringComparer.Ordinal);
                // Studio work roots are not enabled mods. The installed snapshot records its editable source,
                // so a surviving matching project wins without relying on the host being initialized at boot.
                foreach (var pair in installed)
                {
                    string source = Path.Combine(ModRootOf(pair.Value.File), "source-root");
                    if (!File.Exists(source)) continue;
                    string projectRoot = File.ReadAllText(source).Trim();
                    Clone project;
                    if (Path.IsPathRooted(projectRoot) && ReadClone(Path.Combine(projectRoot, Dir, pair.Key + ".txt"), out project))
                    {
                        if (SnapshotIdentity(project) == SnapshotIdentity(pair.Value)) local[pair.Key] = project;
                        else LiveLog.Write("LIVEDEV-CLONE " + pair.Key + ": project identity changed; using installed snapshot (create a new ID)");
                    }
                }
                string dir = Path.Combine(root, Dir);
                if (Directory.Exists(dir))
                    foreach (string file in Directory.GetFiles(dir, "*.txt").OrderBy(x => x, StringComparer.Ordinal))
                    {
                        Clone c, saved;
                        if (!ReadClone(file, out c)) continue;
                        // Match RegisterLive's immutable definition/ports inputs. Display name and art may change.
                        if (installed.TryGetValue(c.Id, out saved) && SnapshotIdentity(c) != SnapshotIdentity(saved))
                        {
                            LiveLog.Write("LIVEDEV-CLONE " + c.Id + ": project identity changed; using installed snapshot (create a new ID)");
                            continue;
                        }
                        local[c.Id] = c;
                    }
                foreach (var pair in local)
                {
                    if (!selected.ContainsKey(pair.Key)) selected.Add(pair.Key, pair.Value);
                    else LiveLog.Write("LIVEDEV-CLONE duplicate ID skipped: " + pair.Value.File);
                }
            }
            return selected.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        }

        public const string InstalledDir = "livedev-installed";

        /// <summary>The committed, mod-shaped installed snapshot root, or null. Hosts use this root for art/code
        /// when the editable project is gone; uncommitted generations are never boot candidates.</summary>
        public static string InstalledRootOf(string modRoot, string id)
        {
            if (!SafeSnapshotName(id)) return null;
            string dir = Path.Combine(modRoot, InstalledDir, id), pointer = Path.Combine(dir, "current");
            if (!File.Exists(pointer)) return null;
            try
            {
                string generation = File.ReadAllText(pointer).Trim();
                if (!SafeSnapshotName(generation)) return null;
                string root = Path.Combine(dir, generation);
                return File.Exists(Path.Combine(root, Dir, id + ".txt")) ? root : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static bool SafeSnapshotName(string name) => !string.IsNullOrEmpty(name) &&
            name != "." && name != ".." && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            name.IndexOf('/') < 0 && name.IndexOf('\\') < 0 && !name.StartsWith(".", StringComparison.Ordinal);

        private static bool ReadClone(string file, out Clone c)
        {
            c = new Clone { Id = Path.GetFileNameWithoutExtension(file), File = file };
            if (!File.Exists(file)) return false;
            foreach (string raw in File.ReadAllLines(file))
            {
                string l = raw.Trim();
                if (l.StartsWith("#")) continue;
                int eq = l.IndexOf('=');
                if (eq < 0) continue;
                string k = l.Substring(0, eq).Trim(), v = l.Substring(eq + 1).Trim();
                if (k == "base") c.Base = v; else if (k == "kanim") c.Kanim = v; else if (k == "name") c.Name = v;
                else if (k == "category") c.Category = v; else if (k == "subcategory") c.Subcategory = v;
                else if (k == "tech") c.Tech = v; else if (k == "component_schema") c.ComponentSchema = v;
                else if (k == "loop") c.Loop = CloneLoopRule.ParseLoopList(v);
            }
            if (!string.IsNullOrEmpty(c.Base) && !string.IsNullOrEmpty(c.Kanim)) return true;
            LiveLog.Write("LIVEDEV-CLONE skipped " + file + ": needs base= and kanim=");
            return false;
        }

        private static string SnapshotIdentity(Clone c)
        {
            string ports = KanimPorts.PathOf(ModRootOf(c.File), c.Kanim);
            return c.Base + "|" + c.ComponentSchema + "|" +
                string.Join("\n", File.ReadAllLines(c.File).Where(l =>
                    !l.TrimStart().StartsWith("name=", StringComparison.Ordinal) &&
                    !l.TrimStart().StartsWith("kanim=", StringComparison.Ordinal) &&
                    !l.TrimStart().StartsWith("loop=", StringComparison.Ordinal))) + "|" + // loop= applies live (KanimCloneLoop)
                (File.Exists(ports) ? File.ReadAllText(ports) : "");
        }

        private static List<Clone> pending;

        /// <summary>The definition file of a registered studio clone, or null (LogicGraphFiles: its .logic sits beside it).</summary>
        public static string FileOf(string id) => pending?.FirstOrDefault(c => c.Id == id).File;

        /// <summary>The banks a registered studio clone keeps looping in the world: its loop= set, or only
        /// defaultAnim when the definition has none (CloneLoopRule.EffectiveSet).</summary>
        public static ISet<string> LoopSetOf(string id, string defaultAnim) =>
            CloneLoopRule.EffectiveSet(pending?.FirstOrDefault(c => c.Id == id).Loop, defaultAnim);
        private static bool registered;

        /// <summary>From OnAllModsLoaded: the two boot patches, only when a definition exists.</summary>
        public static void Install(Harmony harmony)
        {
            unityThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            try
            {
                pending = All();

                // Declared in the patch table.
                PatchTable.Declare(harmony.Id, typeof(GeneratedBuildings), nameof(GeneratedBuildings.LoadGeneratedBuildings), null,
                    PatchKind.Postfix, typeof(KanimClones), nameof(AfterBuildings));
                PatchTable.Declare(harmony.Id, typeof(Db), nameof(Db.Initialize), null,
                    PatchKind.Postfix, typeof(KanimClones), nameof(AfterDb));
                LiveLog.Write($"LIVEDEV-CLONE {pending.Count} building definition(s): " + string.Join(", ", pending.Select(c => c.Id + "=" + c.Base + "+" + c.Kanim)));
            }
            catch (Exception ex) { LiveLog.Write("LIVEDEV-CLONE install failed: " + ex); }
        }

        private static void AfterBuildings()
        {
            if (registered || pending == null) return;
            registered = true;
            booting = true;
            try
            {
                foreach (Clone c in pending.ToArray())
                {
                    var result = RegisterLive(c);
                    LiveLog.Write($"LIVEDEV-CLONE {c.Id}: {result.Message}");
                }
            }
            finally { booting = false; }
        }

        public sealed class RegistrationResult
        {
            public bool Success, Published, Updated;
            public string Message;
            public BuildingDef Definition;
            public Clone Registration;
        }

        /// <summary>Host art publication runs before prefab creation; return an error to abort.
        /// Menu publication runs after registration and on display/art updates. Both run on the Unity thread.</summary>
        public static Func<Clone, string> PublishArt;
        public static Action<Clone, BuildingDef> RefreshMenus;
        private static readonly Dictionary<string, string> identities = new Dictionary<string, string>();
        private static readonly HashSet<string> incomplete = new HashSet<string>();
        private static int unityThread;
        private static bool publishing, booting;

        private static string[] Identity(Clone c, BuildingDef basis)
        {
            // Include the complete sidecar: conservative rejection also protects port changes.
            // CloneTune "set." lines are component numbers, not structure: CloneTune.Live applies them to the def,
            // the prefab and every placed copy, and the same-ID branch of RegisterLive re-applies them, so a
            // capacity-only Apply is not a structure change.
            string sidecar = c.File == null ? "" : KanimPorts.PathOf(ModRootOf(c.File), c.Kanim);
            // Blank and "#" lines are skipped by the parser, so they are not structure either; CloneTune.With adds a
            // "# components (studio ..." header and trims trailing blanks, which must not count as a change.
            // "loop=" is not structure either: LoopSetOf reads it from pending and KanimCloneLoop applies it live.
            string tune = c.File != null && File.Exists(c.File) ? string.Join("\n", File.ReadAllLines(c.File)
                .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal)
                    && !l.StartsWith("name=", StringComparison.Ordinal) && !l.StartsWith("kanim=", StringComparison.Ordinal)
                    && !l.StartsWith("loop=", StringComparison.Ordinal)
                    && !l.StartsWith(CloneTune.Prefix, StringComparison.Ordinal))) : "";
            return new[]
            {
                c.Base, c.ComponentSchema ?? "", basis == null ? "" : KanimPorts.Text(KanimPorts.FromDef(basis, "base")),
                basis == null ? "" : basis.WidthInCells + "x" + basis.HeightInCells,
                basis == null ? "" : string.Join(",", basis.BuildingComplete.GetComponents<Component>().Select(x => x.GetType().AssemblyQualifiedName).OrderBy(x => x)),
                sidecar + "=" + (File.Exists(sidecar) ? File.ReadAllText(sidecar) : ""), tune,
            };
        }

        private static readonly string[] IdentityNames = { "base", "component_schema", "base_ports", "base_size", "base_components", "sidecar", "tune" };
        private static readonly Dictionary<string, string[]> identityParts = new Dictionary<string, string[]>();

        /// <summary>Diagnostic for a same-ID refusal: name each identity part that differs, with old and new text
        /// (line diff for multi-line parts), so the changing input is read from the log rather than guessed.</summary>
        private static string IdentityDiff(string id, string[] now)
        {
            if (!identityParts.TryGetValue(id, out string[] was)) return "no identity recorded for " + id + " (first registration did not pass RegisterLive's new-ID branch)";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < now.Length; i++)
            {
                if (was[i] == now[i]) continue;
                string[] a = was[i].Split('\n'), b = now[i].Split('\n');
                sb.Append(" [" + IdentityNames[i] + "]");
                if (a.Length == 1 && b.Length == 1) { sb.Append(" old=\"" + a[0] + "\" new=\"" + b[0] + "\""); continue; }
                foreach (string l in a.Except(b)) sb.Append(" -\"" + l + "\"");
                foreach (string l in b.Except(a)) sb.Append(" +\"" + l + "\"");
            }
            return sb.Length == 0 ? "identity parts equal (joined text differs?)" : sb.ToString();
        }

        /// <summary>Register on the Unity thread. Structural changes require a new ID; published failures retain
        /// their ID and must be reported by the host rather than replaying partially created prefabs.</summary>
        public static RegistrationResult RegisterLive(Clone c)
        {
            var r = new RegistrationResult();
            if (unityThread == 0 || System.Threading.Thread.CurrentThread.ManagedThreadId != unityThread)
            { r.Message = "Registration requires the Unity main thread after Install."; return r; }
            if (publishing) { r.Message = "Registration is already in progress."; return r; }
            if (string.IsNullOrWhiteSpace(c.Id) || string.IsNullOrWhiteSpace(c.Base) || string.IsNullOrWhiteSpace(c.Kanim))
            { r.Message = "ID, base and kanim are required."; return r; }
            publishing = true;
            try
            {
                // BuildingConfigManager.configTable: shared boot/live config lookup.
                var table = Traverse.Create(BuildingConfigManager.Instance).Field("configTable").GetValue<Dictionary<IBuildingConfig, BuildingDef>>();
                var basis = table.FirstOrDefault(kv => kv.Value.PrefabID == c.Base);
                if (c.Base != Blank && basis.Key == null) throw new InvalidOperationException("Base building is unavailable.");
                if (c.Category == null)
                {
                    foreach (var pi in TUNING.BUILDINGS.PLANORDER)
                    {
                        var entry = pi.buildingAndSubcategoryData.FirstOrDefault(x => x.Key == c.Base);
                        if (entry.Key == null) continue;
                        c.Category = pi.category.ToString();
                        c.Subcategory = c.Subcategory ?? entry.Value;
                        break;
                    }
                    c.Category = c.Category ?? "Utilities";
                }
                if (c.Base == Blank && string.IsNullOrEmpty(c.File))
                    throw new InvalidOperationException("Blank registration requires its definition file path.");
                if (Game.Instance != null)
                {
                    if (c.Tech == null) c.Tech = Db.Get().Techs.resources.FirstOrDefault(t => t.unlockedItemIDs.Contains(c.Base))?.Id;
                    if (c.Tech != null && !Db.Get().Techs.resources.Any(t => t.Id == c.Tech))
                        throw new InvalidOperationException("Unknown research tech: " + c.Tech);
                }
                r.Registration = c;
                string[] parts = Identity(c, basis.Value);
                string identity = string.Join("|", parts);
                var existing = Assets.GetBuildingDef(c.Id);
                r.Definition = existing;
                r.Published = existing != null;
                if (incomplete.Contains(c.Id)) throw new InvalidOperationException("Previous publication failed; retain this ID and use a new ID.");
                if (existing != null && (!identities.TryGetValue(c.Id, out string old) || old != identity))
                {
                    LiveLog.Write("LIVEDEV-CLONE IDENTITY-DIFF " + c.Id + ":" + IdentityDiff(c.Id, parts));
                    throw new InvalidOperationException("ID is taken or its structure changed; use a new ID.");
                }
                string artError = PublishArt?.Invoke(c);
                if (artError != null) throw new InvalidOperationException(artError);
                var anim = Assets.GetAnim(c.Kanim + "_kanim");
                if (anim == null) throw new InvalidOperationException("Animation is not published: " + c.Kanim);
                string key = "STRINGS.BUILDINGS.PREFABS." + c.Id.ToUpperInvariant();
                // Strings.RootTable; overwrite display text without changing prefab identity.
                Strings.Add(key + ".NAME", string.IsNullOrEmpty(c.Name) ? c.Id : c.Name);
                Strings.Add(key + ".DESC", c.Base == Blank ? "A building made in the Kanim Studio." : Strings.Get("STRINGS.BUILDINGS.PREFABS." + c.Base.ToUpperInvariant() + ".DESC").ToString());
                Strings.Add(key + ".EFFECT", c.Base == Blank ? "Does what its building logic chart says." : Strings.Get("STRINGS.BUILDINGS.PREFABS." + c.Base.ToUpperInvariant() + ".EFFECT").ToString());
                if (pending == null) pending = new List<Clone>();
                pending.RemoveAll(x => x.Id == c.Id);
                pending.Add(c);
                if (existing == null)
                {
                    IBuildingConfig config = c.Base == Blank ? (IBuildingConfig)new BlankConfig(c.Id, c.Kanim, ModRootOf(c.File)) : new CloneConfig(basis.Key, c.Id, c.Kanim);
                    incomplete.Add(c.Id);
                    // RegisterBuilding replays template, complete/construction/preview and tags. BuildingLoader ->
                    // Assets.AddPrefab updates Prefabs, PrefabsByTag, PrefabsByAdditionalTags and countable tags;
                    // OnAddPrefab -> SaveManager registers save roots. Assets.AddBuildingDef updates BuildingDefs;
                    // GetPrefab uses PrefabsByTag. BuildingLoader.OnPrefabInit keeps only previewTemplate across scenes
                    // (DontDestroyOnLoad); constructionTemplate dies with the boot scene, so without it a live
                    // registration reaches Instantiate(null) in CreateBuildingUnderConstruction.
                    // Rebuild it the game's own way and keep it alive; boot registration never sees it missing.
                    var loader = Traverse.Create(BuildingLoader.Instance);
                    if (loader.Field("constructionTemplate").GetValue<GameObject>() == null)
                    {
                        var template = loader.Method("CreateConstructionTemplate").GetValue<GameObject>();
                        if (template == null) throw new InvalidOperationException("Construction template is unavailable.");
                        UnityEngine.Object.DontDestroyOnLoad(template);
                        loader.Field("constructionTemplate").SetValue(template);
                    }
                    BuildingConfigManager.Instance.RegisterBuilding(config);
                    existing = Assets.GetBuildingDef(c.Id);
                    r.Definition = existing;
                    r.Published = existing != null;
                    if (existing == null) throw new InvalidOperationException("Registration was refused (DLC restrictions).");
                    // At boot the game's own pass runs ConfigurePost after LoadEntities, when
                    // entity prefabs exist (CreatureFeederConfig.ConfigurePost reads critter diets); live, that pass is over.
                    if (!booting) config.ConfigurePost(existing);
                    foreach (var go in new[] { existing.BuildingComplete, existing.BuildingUnderConstruction, existing.BuildingPreview })
                    {
                        if (go == null || Assets.GetPrefab(go.GetComponent<KPrefabID>().PrefabTag) != go)
                            throw new InvalidOperationException("Prefab publication is incomplete.");
                        // No InitializeComponent here: these are inactive templates and the game
                        // runs OnPrefabInit only on instances (KMonoBehaviour.Awake).
                        var prefab = go.GetComponent<KPrefabID>();
                        prefab.InitializeTags(true);
                        prefab.UpdateSaveLoadTag();
                        // Assets.PrefabsByAdditionalTags: post-config tags arrive after AddPrefab.
                        var tags = Traverse.Create(typeof(Assets)).Field("PrefabsByAdditionalTags").GetValue<Dictionary<Tag, List<KPrefabID>>>();
                        foreach (var list in tags.Values) list.Remove(prefab);
                        foreach (Tag tag in prefab.Tags)
                        {
                            if (!tags.TryGetValue(tag, out var list)) tags[tag] = list = new List<KPrefabID>();
                            list.Add(prefab);
                        }
                    }
                    identities[c.Id] = identity;
                    identityParts[c.Id] = parts;
                    incomplete.Remove(c.Id);
                }
                else
                {
                    existing.AnimFiles = new[] { anim };
                    foreach (var go in new[] { existing.BuildingComplete, existing.BuildingUnderConstruction, existing.BuildingPreview })
                    {
                        var controller = go == null ? null : go.GetComponent<KBatchedAnimController>();
                        if (controller != null) controller.AnimFiles = new[] { anim };
                    }
                    // Component numbers are outside the identity (Identity above): apply the file's current values.
                    if (c.Base != Blank && c.File != null) CloneTune.Live(c.Id, c.Base, CloneTune.Read(c.File));
                    r.Updated = true;
                }
                AddMenu(c);
                if (Game.Instance != null) AddTech(c);
                RefreshMenus?.Invoke(c, existing);
                r.Success = true;
                r.Message = r.Updated ? "Updated existing registration." : "Registered.";
            }
            catch (Exception ex)
            {
                r.Message = ex.Message;
                // The studio shows only the message; keep the stack so a failed live registration names its site.
                LiveLog.Write("LIVEDEV-CLONE RegisterLive " + c.Id + " failed: " + ex);
            }
            finally { publishing = false; }
            return r;
        }

        private static void AddMenu(Clone c)
        {
            // TUNING.BUILDINGS.PLANORDER: category membership, once per ID.
            if (TUNING.BUILDINGS.PLANORDER.Any(p => p.buildingAndSubcategoryData.Any(x => x.Key == c.Id))) return;
            foreach (var pi in TUNING.BUILDINGS.PLANORDER)
            {
                var entry = pi.buildingAndSubcategoryData.FirstOrDefault(x => x.Key == c.Base);
                if (c.Category == null && entry.Key == null) continue;
                ModUtil.AddBuildingToPlanScreen(c.Category == null ? pi.category : c.CategoryHash, c.Id, c.Subcategory ?? entry.Value ?? "default", c.Base);
                return;
            }
            ModUtil.AddBuildingToPlanScreen(c.CategoryHash, c.Id, c.Subcategory ?? "default");
        }

        private static void AddTech(Clone c)
        {
            // Db.TechItems resource index and Tech.unlockedItemIDs/unlockedItems. Native TechItem.IsComplete
            // preserves research and POI semantics; PlanScreen applies sandbox/debug bypasses itself.
            var db = Db.Get();
            var tech = db.Techs.resources.FirstOrDefault(t => c.Tech != null ? t.Id == c.Tech : t.unlockedItemIDs.Contains(c.Base));
            if (tech == null) return;
            if (!tech.unlockedItemIDs.Contains(c.Id)) tech.unlockedItemIDs.Add(c.Id);
            var item = db.TechItems.TryGet(c.Id) ?? db.TechItems.AddTechItem(c.Id, Strings.Get("STRINGS.BUILDINGS.PREFABS." + c.Id.ToUpperInvariant() + ".NAME"),
                Strings.Get("STRINGS.BUILDINGS.PREFABS." + c.Id.ToUpperInvariant() + ".DESC"),
                (name, tint) => Assets.GetBuildingDef(c.Id).GetUISprite(name, tint));
            if (item != null)
            {
                item.Name = Assets.GetBuildingDef(c.Id).Name;
                item.description = Strings.Get("STRINGS.BUILDINGS.PREFABS." + c.Id.ToUpperInvariant() + ".DESC");
            }
        }

        /// <summary>A building starts its DefaultAnimState in KAnimControllerBase.initialMode, which defaults to Once;
        /// the base buildings' own first anims are one frame, a studio kanim's are drawn
        /// animations. A studio clone's first anim loops: CloneConfig.DoPostConfigureComplete sets it at boot, and this
        /// sets it live (from KanimReloader.NewGeneration on each studio save) on the prefab and on every placed copy still
        /// on its first anim. Returns how many placed copies were restarted, or -1 for a def that is not a studio clone.</summary>
        public static int Loop(BuildingDef def)
        {
            if (def == null || pending == null || !pending.Any(c => c.Id == def.PrefabID)) return -1;
            KBatchedAnimController p = def.BuildingComplete != null ? def.BuildingComplete.GetComponent<KBatchedAnimController>() : null;
            if (p != null) p.initialMode = KAnim.PlayMode.Loop;
            if (def.BuildingComplete != null) def.BuildingComplete.AddOrGet<KanimCloneLoop>();
            if (def.BuildingComplete != null) def.BuildingComplete.AddOrGet<LogicGraphRunner>(); // live, no relaunch
            int n = 0;
            foreach (BuildingComplete bc in Components.BuildingCompletes.Items)
            {
                if (bc == null || bc.Def != def) continue;
                bc.gameObject.AddOrGet<LogicGraphRunner>(); // spawns at its Start (KMonoBehaviour.Start -> Spawn)
                KBatchedAnimController k = bc.GetComponent<KBatchedAnimController>();
                if (k == null) continue;
                k.initialMode = KAnim.PlayMode.Loop;
                ISet<string> set = LoopSetOf(def.PrefabID, k.initialAnim);
                if (k.GetMode() != KAnim.PlayMode.Loop && k.CurrentAnim != null && set.Contains(k.CurrentAnim.name))
                {
                    k.Play(k.CurrentAnim.name, KAnim.PlayMode.Loop);
                    n++;
                }
            }
            return n;
        }

        private static void AfterDb()
        {
            if (pending == null) return;
            foreach (Clone c in pending) if (identities.ContainsKey(c.Id)) AddTech(c);
        }

        /// <summary>base= of a building made from nothing: its def is built from the project's PORTS sidecar (KanimPorts + KanimBuildData: size, ports, the
        /// BuildingTemplates.CreateBuildingDef arguments) and what it does is its building logic chart alone.</summary>
        public const string Blank = "none";

        /// <summary>The mod folder a definition file sits in (mod/livedev-buildings/Id.txt).</summary>
        public static string ModRootOf(string file) => Path.GetDirectoryName(Path.GetDirectoryName(file));

        /// <summary>A building with no base. CreateBuildingDef reads the PORTS sidecar: footprint, the def values, one
        /// power in and/or out, the first gas/liquid/solid port of each direction (BuildingDef has one UtilityInputOffset
        /// and one UtilityOutputOffset; secondary ports are skipped with a log line) and every logic port (BuildingLoader
        /// turns def.LogicInputPorts/LogicOutputPorts into LogicPorts, GeneratedBuildings.InitializeLogicPorts). The
        /// components: a Storage (1000 kg) the chart's pipe, Consume, Convert and Store blocks use, an EnergyConsumer for a
        /// power in, a Generator for a power out, and a Light2D that stays off until a Set light block turns it on. Pipes
        /// get no ConduitConsumer or ConduitDispenser: the chart's Take from pipe / Put into pipe blocks move what moves.</summary>
        private sealed class BlankConfig : IBuildingConfig
        {
            private readonly string id, kanim, modRoot;
            private BuildingDef made;

            // GeneratedBuildings.LoadGeneratedBuildings news every concrete IBuildingConfig (CloneConfig's note); this one
            // asks for a DLC that does not exist, so it never registers.
            public BlankConfig() { }

            public BlankConfig(string id, string kanim, string modRoot) { this.id = id; this.kanim = kanim; this.modRoot = modRoot; }

            private string S(string key)
            {
                foreach (KanimBuildData.Field f in KanimBuildData.Fields) if (f.Key == key) return KanimBuildData.Get(kanim, f);
                return "";
            }

            private float N(string key, float fallback)
            {
                string v = S(key);
                return float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x) ? x : fallback;
            }

            public override BuildingDef CreateBuildingDef()
            {
                KanimPorts.Def pd = KanimPorts.Load(modRoot, kanim, out string err); // also loads the def values (KanimBuildData)
                if (err != null) LiveLog.Write($"LIVEDEV-CLONE {id}: {err}");
                foreach (string p in KanimPorts.Problems(pd)) LiveLog.Write($"LIVEDEV-CLONE {id}: PORTS {p} (skipped)");
                if (!Enum.TryParse(S("build_location_rule"), out BuildLocationRule rule)) rule = BuildLocationRule.OnFloor;
                string mat = S("construction_materials");
                BuildingDef d = BuildingTemplates.CreateBuildingDef(id, pd.W, pd.H, kanim + "_kanim", Mathf.Max(1, (int)N("hitpoints", 30f)),
                    N("construction_time", 30f), new[] { Mathf.Max(1f, N("construction_mass", 200f)) }, new[] { mat.Length > 0 ? mat : "Metal" },
                    Mathf.Max(1f, N("melting_point", 1600f)), rule,
                    new EffectorValues((int)N("decor_amount", 0f), (int)N("decor_radius", 1f)), new EffectorValues((int)N("noise_amount", 0f), (int)N("noise_radius", 0f)));
                d.EnergyConsumptionWhenActive = N("energy_consumption_when_active", 0f);
                d.ExhaustKilowattsWhenActive = N("exhaust_kilowatts_when_active", 0f);
                d.SelfHeatKilowattsWhenActive = N("self_heat_kilowatts_when_active", 0f);
                d.OverheatTemperature = N("overheat_temperature", 348.15f);
                d.AudioCategory = "Metal";
                int minX = KanimPorts.MinX(pd.W);
                bool inside(KanimPorts.Port p) => p.X >= minX && p.X < minX + pd.W && p.Y >= 0 && p.Y < pd.H;
                var skipped = new List<string>();
                HashedString? view = null;
                foreach (KanimPorts.Port p in KanimPorts.Sorted(pd))
                {
                    if (!inside(p)) continue;
                    var off = new CellOffset(p.X, p.Y);
                    bool input = p.Dir == "in";
                    if (p.Kind == "power")
                    {
                        if (input && !d.RequiresPowerInput) { d.RequiresPowerInput = true; d.PowerInputOffset = off; }
                        else if (!input && !d.RequiresPowerOutput)
                        {
                            d.RequiresPowerOutput = true; d.PowerOutputOffset = off;
                            if (d.GeneratorWattageRating <= 0f) d.GeneratorWattageRating = 400f;
                            d.GeneratorBaseCapacity = d.GeneratorWattageRating;
                        }
                        else { skipped.Add($"power {p.Dir} at ({p.X}, {p.Y})"); continue; }
                        view = view ?? OverlayModes.Power.ID;
                    }
                    else if (p.Kind == "logic")
                    {
                        string pid = string.IsNullOrEmpty(p.Id) ? (input ? "logic_in" : "logic_out") + "_" + p.X + "_" + p.Y : p.Id;
                        LogicPorts.Port lp = input ? LogicPorts.Port.InputPort(pid, off, pid, pid + ": on", pid + ": off")
                                                   : LogicPorts.Port.OutputPort(pid, off, pid, pid + ": on", pid + ": off");
                        if (input) (d.LogicInputPorts = d.LogicInputPorts ?? new List<LogicPorts.Port>()).Add(lp);
                        else (d.LogicOutputPorts = d.LogicOutputPorts ?? new List<LogicPorts.Port>()).Add(lp);
                        view = view ?? OverlayModes.Logic.ID;
                    }
                    else
                    {
                        ConduitType t = p.Kind == "gas" ? ConduitType.Gas : p.Kind == "liquid" ? ConduitType.Liquid : p.Kind == "solid" ? ConduitType.Solid : ConduitType.None;
                        if (t == ConduitType.None) { skipped.Add($"{p.Kind} {p.Dir} at ({p.X}, {p.Y})"); continue; }
                        if (input && d.InputConduitType == ConduitType.None) { d.InputConduitType = t; d.UtilityInputOffset = off; }
                        else if (!input && d.OutputConduitType == ConduitType.None) { d.OutputConduitType = t; d.UtilityOutputOffset = off; }
                        else { skipped.Add($"{p.Kind} {p.Dir} at ({p.X}, {p.Y}) (one pipe each way)"); continue; }
                        view = view ?? (t == ConduitType.Gas ? OverlayModes.GasConduits.ID : t == ConduitType.Liquid ? OverlayModes.LiquidConduits.ID : OverlayModes.SolidConveyor.ID);
                    }
                }
                if (view != null) d.ViewMode = view.Value;
                CloneTune.ApplyDef(d, CloneTune.Read(FileOf(id))); // the building's own numbers
                LiveLog.Write($"LIVEDEV-CLONE {id}: blank def {pd.W}x{pd.H} {rule}" + (d.RequiresPowerInput ? ", power in" : "") + (d.RequiresPowerOutput ? ", power out" : "")
                    + (d.InputConduitType != ConduitType.None ? ", " + d.InputConduitType + " in" : "") + (d.OutputConduitType != ConduitType.None ? ", " + d.OutputConduitType + " out" : "")
                    + $", logic {d.LogicInputPorts?.Count ?? 0} in {d.LogicOutputPorts?.Count ?? 0} out" + (skipped.Count > 0 ? "; skipped " + string.Join(", ", skipped) : ""));
                made = d;
                return d;
            }

            public override void ConfigureBuildingTemplate(GameObject go, Tag prefab_tag)
            {
                Storage s = BuildingTemplates.CreateDefaultStorage(go);
                s.capacityKg = 1000f;
                s.showInUI = true;
                s.allowItemRemoval = false;
            }

            public override void DoPostConfigureComplete(GameObject go)
            {
                if (made != null && made.RequiresPowerInput) go.AddOrGet<EnergyConsumer>();
                if (made != null && made.RequiresPowerOutput) go.AddOrGet<Generator>();
                Light2D l = go.AddOrGet<Light2D>();
                l.Color = new Color(1f, 0.95f, 0.8f);
                l.overlayColour = l.Color;
                l.Range = 4f;
                l.shape = LightShape.Circle;
                l.Offset = new Vector2(0f, (made != null ? made.HeightInCells : 1) * 0.5f);
                l.drawOverlay = true;
                l.enabled = false; // LogicGraphRunner.SetLight turns it on
                KBatchedAnimController k = go.GetComponent<KBatchedAnimController>();
                if (k != null) k.initialMode = KAnim.PlayMode.Loop; // KanimClones.Loop's note
                go.AddOrGet<KanimCloneLoop>();
                go.AddOrGet<LogicGraphRunner>();
                CloneTune.ApplyPrefab(go, CloneTune.Read(FileOf(id)), id);
            }

            public override string[] GetRequiredDlcIds() => id == null ? new[] { "LIVEDEV_CLONE_TEMPLATE" } : null;
            public override bool ForbidFromLoading() => id == null;
        }

        /// <summary>The base building's config, with the new ID and kanim on its def.</summary>
        private sealed class CloneConfig : IBuildingConfig
        {
            private readonly IBuildingConfig b;
            private bool postConfigured;
            private readonly string id, kanim;

            public CloneConfig(IBuildingConfig b, string id, string kanim) { this.b = b; this.id = id; this.kanim = kanim; }

            // GeneratedBuildings.LoadGeneratedBuildings news up every concrete IBuildingConfig in a mod assembly with
            // Activator.CreateInstance, outside its try: without a parameterless constructor the boot throws
            // MissingMethodException and cuts the building scan short. The empty template it makes requires a DLC that
            // does not exist, so RegisterBuilding returns at IsCorrectDlcSubscribed.
            public CloneConfig() { }

            public override BuildingDef CreateBuildingDef()
            {
                BuildingDef d = b.CreateBuildingDef();
                d.PrefabID = id;
                d.InitDef();
                d.name = id;
                d.AnimFiles = new[] { Assets.GetAnim(kanim + "_kanim") };
                CloneTune.ApplyDef(d, CloneTune.Read(FileOf(id))); // the building's own numbers
                return d;
            }

            public override void ConfigureBuildingTemplate(GameObject go, Tag prefab_tag) => b.ConfigureBuildingTemplate(go, prefab_tag);
            public override void DoPostConfigureComplete(GameObject go)
            {
                b.DoPostConfigureComplete(go);
                KBatchedAnimController k = go.GetComponent<KBatchedAnimController>();
                if (k != null) k.initialMode = KAnim.PlayMode.Loop; // KanimClones.Loop's note
                go.AddOrGet<KanimCloneLoop>();
                go.AddOrGet<LogicGraphRunner>(); // building logic chart (LogicGraphRun.cs)
                CloneTune.ApplyPrefab(go, CloneTune.Read(FileOf(id)), id); // building tuning (LogicGraphRun.cs)
            }
            public override void DoPostConfigurePreview(BuildingDef def, GameObject go) => b.DoPostConfigurePreview(def, go);
            public override void DoPostConfigureUnderConstruction(GameObject go) => b.DoPostConfigureUnderConstruction(go);
            public override void ConfigurePost(BuildingDef def)
            {
                if (postConfigured) return;
                postConfigured = true;
                b.ConfigurePost(def);
            }
            public override string[] GetRequiredDlcIds() => b == null ? new[] { "LIVEDEV_CLONE_TEMPLATE" } : b.GetRequiredDlcIds();
            public override string[] GetForbiddenDlcIds() => b?.GetForbiddenDlcIds();
#pragma warning disable CS0618, CS0672
            public override string[] GetDlcIds() => b?.GetDlcIds();
#pragma warning restore CS0618, CS0672
            public override bool ForbidFromLoading() => b == null || b.ForbidFromLoading();
        }
    }

    /// <summary>The prefab's initialMode Loop (CloneConfig.DoPostConfigureComplete) did not reach the placed copies of a loaded colony,
    /// cause not yet found. On every studio clone: at spawn it logs what the controller holds (the check) and starts the
    /// first anim looping when it is still on it in another mode (the fix).
    /// The base building's own controller can also play a looped bank once and leave it stopped (StorageController
    /// plays "on" that way), so this also
    /// replays every bank in the clone's loop set (KanimClones.LoopSetOf) when it completes in Once mode.
    /// KAnimControllerBase.Play calls Stop() on a running anim, which fires
    /// onAnimComplete for the anim being replaced, so the replay is decided again on the next frame: by then a
    /// replacement anim is current and not stopped, and CloneLoopRule.ShouldReplay refuses it.</summary>
    public sealed class KanimCloneLoop : KMonoBehaviour
    {
        private KBatchedAnimController k;
        private ISet<string> set;
        private string id;
        private HashSet<string> logged;
        private bool scheduled;

        protected override void OnSpawn()
        {
            base.OnSpawn();
            gameObject.AddOrGet<KanimCloneMeterGlide>();
            try
            {
                k = GetComponent<KBatchedAnimController>();
                if (k == null) return;
                KPrefabID pid = GetComponent<KPrefabID>();
                id = pid != null ? pid.PrefabID().Name : name;
                set = KanimClones.LoopSetOf(id, k.initialAnim);
                string cur = k.CurrentAnim != null ? k.CurrentAnim.name : null;
                KAnim.PlayMode was = k.GetMode(), init = k.initialMode;
                k.initialMode = KAnim.PlayMode.Loop;
                bool restart = was != KAnim.PlayMode.Loop && (cur == null || set.Contains(cur));
                if (restart) k.Play(cur ?? k.initialAnim, KAnim.PlayMode.Loop);
                k.onAnimComplete += OnComplete;
                LiveLog.Write($"LIVEDEV-CLONE spawn {name}: initialMode {init}, mode {was}, anim {cur ?? "none"} (initial {k.initialAnim})" +
                    (restart ? ", restarted looping" : "") + ", loop set " + string.Join(",", set));
            }
            catch (Exception ex) { LiveLog.Write("LIVEDEV-CLONE spawn loop: " + ex); }
        }

        protected override void OnCleanUp()
        {
            if (k != null) k.onAnimComplete -= OnComplete;
            base.OnCleanUp();
        }

        private bool Due(HashedString completed, out string bank)
        {
            bank = null;
            if (k == null || set == null) return false;
            KAnim.Anim cur = k.CurrentAnim;
            if (cur == null || cur.hash != completed) return false;
            bank = cur.name;
            return CloneLoopRule.ShouldReplay(bank, cur.name, k.IsStopped(), k.GetMode() == KAnim.PlayMode.Once, set);
        }

        private void OnComplete(HashedString completed)
        {
            try
            {
                if (scheduled || !Due(completed, out _) || GameScheduler.Instance == null) return;
                scheduled = true;
                GameScheduler.Instance.ScheduleNextGameTick("KanimCloneLoop", _ => Replay(completed));
            }
            catch (Exception ex) { LiveLog.Write("LIVEDEV-CLONE reloop: " + ex); }
        }

        private void Replay(HashedString completed)
        {
            scheduled = false;
            try
            {
                if (this == null || !Due(completed, out string bank)) return;
                k.Play(bank, KAnim.PlayMode.Loop);
                if (logged == null) logged = new HashSet<string>(StringComparer.Ordinal);
                if (logged.Add(bank)) LiveLog.Write($"LIVEDEV-CLONE reloop {id} bank={bank}");
            }
            catch (Exception ex) { LiveLog.Write("LIVEDEV-CLONE reloop: " + ex); }
        }
    }
}
