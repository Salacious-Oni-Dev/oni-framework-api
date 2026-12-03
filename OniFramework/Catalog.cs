using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;

namespace OniFramework
{
	/// <summary>A substance's or a periodic tile's place on the project's roadmap.</summary>
	public enum CatalogStatus
	{
		/// <summary>Vanilla has it, in every state it should have.</summary>
		Vanilla,
		/// <summary>A mod added it (any substance with this symbol is not vanilla).</summary>
		Added,
		/// <summary>Present, but its substances do not cover solid, liquid and gas.</summary>
		Partial,
		/// <summary>Not in the game yet; the project's planned list names it.</summary>
		Planned,
		/// <summary>Not in the game, and not planned.</summary>
		Missing,
	}

	/// <summary>
	/// One row of <c>ElementLoader.elements</c> as the Navigator shows it. A view over the live
	/// <see cref="Element"/>, never a copy of its numbers, so a mod that edits an element at load
	/// shows its edited values.
	/// </summary>
	public sealed class CatalogSubstance
	{
		public Element Element { get; internal set; }
		public SimHashes Id => Element.id;
		/// <summary>The element's id string (<c>SimHashes</c> name, or the registered id).</summary>
		public string IdName { get; internal set; }
		/// <summary>Chemical symbol when the substance is a pure element, else null.</summary>
		public string Symbol { get; internal set; }
		/// <summary>Formula when the substance is a compound with a known formula, else null.</summary>
		public string Formula { get; internal set; }
		/// <summary>Where the symbol or formula came from: a mod's <see cref="Catalog.SetIdentity"/>, or the shipped table.</summary>
		public string IdentityFrom { get; internal set; }
		/// <summary>True for an element in the game's own element set.</summary>
		public bool IsVanilla { get; internal set; }
		/// <summary>"vanilla", the registering mod's title, or "another mod" when it did not come through <see cref="ElementRegistry"/>.</summary>
		public string Source { get; internal set; }
		/// <summary>"Solid", "Liquid", "Gas", "Vacuum" or "Void".</summary>
		public string StateName { get; internal set; }
		public CatalogStatus Status { get; internal set; }
		/// <summary>The substance's phase chain does not reach solid, liquid and gas.</summary>
		public bool Partial { get; internal set; }
		public CatalogChain Chain { get; internal set; }
	}

	/// <summary>The phase chain through a substance, lowest state first (port of the web page's <c>chainOf</c>).</summary>
	public sealed class CatalogChain
	{
		/// <summary>Element ids, lowest state first. An id not in the game is a dead end.</summary>
		public IList<string> Nodes { get; internal set; }
		/// <summary>One per gap between nodes: "closed" (both ways), "up", "down" or "none".</summary>
		public IList<string> Links { get; internal set; }
		public IList<string> Issues { get; internal set; }
		/// <summary>States among Solid, Liquid and Gas the chain does not reach.</summary>
		public IList<string> Lacking { get; internal set; }
		/// <summary>Every state reached and every link both ways.</summary>
		public bool Closed { get; internal set; }
	}

	/// <summary>An entry of the project's planned list (<c>planned.json</c>).</summary>
	public sealed class CatalogPlanned
	{
		public string Symbol { get; internal set; }
		public string Name { get; internal set; }
		public string Group { get; internal set; }
		public string Target { get; internal set; }
		public IList<string> StatesPlanned { get; internal set; }
		public string Note { get; internal set; }
	}

	/// <summary>
	/// A system or conversion of the project's ledger that names an element in its
	/// <c>elements</c> field (systems.json, conversions.json).
	/// </summary>
	public sealed class CatalogLink
	{
		/// <summary>"system" or "conversion".</summary>
		public string Kind { get; internal set; }
		/// <summary>The row's id.</summary>
		public string Id { get; internal set; }
		/// <summary>The system's name, or the conversion's machine.</summary>
		public string Name { get; internal set; }
		/// <summary>The system's status; for a conversion, its system's status, or "idea" when no system remakes it.</summary>
		public string Status { get; internal set; }
		/// <summary>The web Navigator's route to the row's card: <c>system/&lt;id&gt;</c> or <c>conversion/&lt;id&gt;</c>.</summary>
		public string Route => Kind + "/" + Id;
	}

	/// <summary>One of the 118 periodic tiles.</summary>
	public sealed class CatalogTile
	{
		public int Z { get; internal set; }
		public string Symbol { get; internal set; }
		public string Name { get; internal set; }
		/// <summary>1..18, or 0 for the lanthanides and actinides.</summary>
		public int Group { get; internal set; }
		public int Period { get; internal set; }
		public char Block { get; internal set; }
		/// <summary>Grid placement, 1-based: 18 columns, rows 1-7 then the f-block on rows 9 and 10.</summary>
		public int Column { get; internal set; }
		public int Row { get; internal set; }
		public CatalogStatus Status { get; internal set; }
		/// <summary>Present but not in all three states (drawn as a corner on an ADDED tile).</summary>
		public bool Partial { get; internal set; }
		public IList<CatalogSubstance> Substances { get; internal set; }
		/// <summary>The planned entry for this symbol, or null.</summary>
		public CatalogPlanned Plan { get; internal set; }
		/// <summary>Planned states the game does not already have (lower case), for a present element.</summary>
		public IList<string> MorePlanned { get; internal set; }
	}

	/// <summary>
	/// The one in-memory model the Navigator window reads (C27 §3): every substance of
	/// <c>ElementLoader.elements</c>, with an identity (symbol or formula), a source and a status,
	/// the 118 periodic tiles, and the project's planned list. Built lazily on first read, and
	/// again after a registration below.
	///
	/// Pages, systems and conversions belong to <see cref="Codex"/>; nothing here registers them
	/// a second time.
	///
	/// DATA FILES. The public Project Navigator's files (the gen-public output: symbols.json,
	/// planned.json, notes.json, origins.json, systems.json, conversions.json) ship under
	/// <c>&lt;framework mod&gt;/navigator/</c> and are read once. Missing files degrade to "no
	/// data": an element with no symbol is listed as a substance, and no tile is PLANNED.
	///
	/// SOURCE. <see cref="ElementRegistry"/> records the assembly that registered each element, and
	/// the source is that assembly's mod title. An element not in the game's own set that did not
	/// come through the registry reads "another mod". The game's own set is the members of the
	/// <c>SimHashes</c> enum: a mod element's id is a hash of its name, which no enum member has.
	/// </summary>
	public static class Catalog
	{
		public const string SourceVanilla = "vanilla";
		public const string SourceOtherMod = "another mod";

		private static readonly string[] States = { "Solid", "Liquid", "Gas" };

		private static readonly Dictionary<string, KeyValuePair<string, string>> identities =
			new Dictionary<string, KeyValuePair<string, string>>();
		private static readonly Dictionary<string, List<string>> addedNotes = new Dictionary<string, List<string>>();

		private static bool built;
		private static List<CatalogSubstance> substances;
		private static Dictionary<string, CatalogSubstance> byIdName;
		private static Dictionary<SimHashes, CatalogSubstance> byId;
		private static Dictionary<string, List<CatalogSubstance>> bySymbol;
		private static List<CatalogTile> tiles;
		private static List<CatalogPlanned> planned;
		private static JObject notesFile;
		private static JObject originsFile;
		private static Dictionary<string, List<CatalogLink>> touching;
		private static JObject symbolsFile;
		private static bool filesRead;
		private static HashSet<int> vanillaIds;

		/// <summary>Every substance, in <c>ElementLoader.elements</c> order. Empty before the element table exists.</summary>
		public static IList<CatalogSubstance> Substances { get { Ensure(); return substances.AsReadOnly(); } }

		/// <summary>The 118 periodic tiles, in Z order.</summary>
		public static IList<CatalogTile> PeriodicTable { get { Ensure(); return tiles.AsReadOnly(); } }

		/// <summary>The planned list: elements (tiles) and compounds (group "acid-base").</summary>
		public static IList<CatalogPlanned> Planned { get { Ensure(); return planned.AsReadOnly(); } }

		/// <summary>True when the shipped data files were found (the symbol table at least).</summary>
		public static bool HasData { get { Ensure(); return symbolsFile != null; } }

		public static CatalogSubstance Get(SimHashes id)
		{
			Ensure();
			return byId.TryGetValue(id, out var s) ? s : null;
		}

		public static CatalogSubstance Get(string elementId)
		{
			Ensure();
			return elementId != null && byIdName.TryGetValue(elementId, out var s) ? s : null;
		}

		/// <summary>Every substance whose symbol is <paramref name="symbol"/> (e.g. Copper, Molten Copper, Copper Gas for "Cu").</summary>
		public static IList<CatalogSubstance> BySymbol(string symbol)
		{
			Ensure();
			return symbol != null && bySymbol.TryGetValue(symbol, out var list) ? list.AsReadOnly() : (IList<CatalogSubstance>)new CatalogSubstance[0];
		}

		/// <summary>
		/// Gives an element its chemical symbol (a pure element: it then sits on that periodic tile)
		/// or its formula (a compound). Wins over the shipped table. Call from <c>OnLoad</c> or any
		/// time before the window opens; a later call rebuilds the model on the next read.
		/// </summary>
		public static void SetIdentity(string elementId, string symbol = null, string formula = null)
		{
			if (string.IsNullOrEmpty(elementId))
			{
				return;
			}
			identities[elementId] = new KeyValuePair<string, string>(symbol, formula);
			built = false;
		}

		/// <summary>Adds a line to an element's note on its card (after the shipped note, if any).</summary>
		public static void AddNote(string elementId, string text)
		{
			if (string.IsNullOrEmpty(elementId) || string.IsNullOrEmpty(text))
			{
				return;
			}
			if (!addedNotes.TryGetValue(elementId, out var list))
			{
				addedNotes[elementId] = list = new List<string>();
			}
			list.Add(text);
		}

		/// <summary>"vanilla", the title of the mod that registered the element, or "another mod".</summary>
		public static string SourceOf(SimHashes id)
		{
			var s = Get(id);
			return s != null ? s.Source : (IsVanillaId(id) ? SourceVanilla : SourceOtherMod);
		}

		/// <summary>The element's note: the shipped one and every <see cref="AddNote"/> line, or null.</summary>
		public static string NoteOf(string elementId)
		{
			Ensure();
			var parts = new List<string>();
			string shipped = notesFile != null ? (string)notesFile[elementId] : null;
			if (!string.IsNullOrEmpty(shipped))
			{
				parts.Add(shipped);
			}
			if (addedNotes.TryGetValue(elementId, out var list))
			{
				parts.AddRange(list);
			}
			return parts.Count > 0 ? string.Join("\n", parts) : null;
		}

		/// <summary>The element's entry in the shipped <c>origins.json</c>, or null (not shipped, or not scanned).</summary>
		public static JObject OriginOf(string elementId)
		{
			Ensure();
			return elementId != null ? originsFile?["origins"]?[elementId] as JObject : null;
		}

		/// <summary>The origin bins in the file's order (natural, geyser, living, machine, none); empty when origins are not shipped.</summary>
		public static IList<string> OriginBins
		{
			get
			{
				Ensure();
				return originsFile?["bins"] is JArray bins ? bins.Select(b => (string)b).ToList() : new List<string>();
			}
		}

		/// <summary>The element's primary origin bin, or null when origins are not shipped or it was not scanned.</summary>
		public static string OriginBin(string elementId) => (string)OriginOf(elementId)?["primary"];

		/// <summary>
		/// The systems, then the conversions, whose ledger row names <paramref name="elementId"/>
		/// in its <c>elements</c> field. Empty when none does or the ledger files are not shipped.
		/// </summary>
		public static IList<CatalogLink> Touching(string elementId)
		{
			Ensure();
			return elementId != null && touching.TryGetValue(elementId, out var list)
				? list.AsReadOnly()
				: (IList<CatalogLink>)new CatalogLink[0];
		}

		/// <summary>Forces a rebuild on the next read (after a mod reload).</summary>
		public static void Invalidate() => built = false;

		// ---- build ---------------------------------------------------------------------------

		private static void Ensure()
		{
			if (built && substances != null && substances.Count == (ElementLoader.elements?.Count ?? 0))
			{
				return;
			}
			Build();
		}

		private static void Build()
		{
			ReadFiles();
			substances = new List<CatalogSubstance>();
			byIdName = new Dictionary<string, CatalogSubstance>();
			byId = new Dictionary<SimHashes, CatalogSubstance>();
			bySymbol = new Dictionary<string, List<CatalogSubstance>>();
			var knownSymbols = new HashSet<string>(PeriodicRows().Select(r => r.Symbol));
			var registrants = ElementRegistry.RegistrantsById();
			var titles = ModTitlesByAssembly();
			foreach (Element element in ElementLoader.elements ?? new List<Element>())
			{
				if (element == null)
				{
					continue;
				}
				string idName = element.id.ToString();
				if (element.tag.IsValid && !string.IsNullOrEmpty(element.tag.Name))
				{
					idName = element.tag.Name;
				}
				bool vanilla = IsVanillaId(element.id);
				string source = SourceVanilla;
				if (!vanilla)
				{
					source = SourceOtherMod;
					if (registrants.TryGetValue(idName, out Assembly asm) && asm != null)
					{
						source = titles.TryGetValue(asm, out string title) ? title : asm.GetName().Name;
					}
				}
				var sub = new CatalogSubstance
				{
					Element = element,
					IdName = idName,
					IsVanilla = vanilla,
					Source = source,
					StateName = StateName(element),
				};
				Identify(sub);
				substances.Add(sub);
				byIdName[idName] = sub;
				byId[element.id] = sub;
				if (sub.Symbol != null && knownSymbols.Contains(sub.Symbol))
				{
					if (!bySymbol.TryGetValue(sub.Symbol, out var list))
					{
						bySymbol[sub.Symbol] = list = new List<CatalogSubstance>();
					}
					list.Add(sub);
				}
			}
			foreach (var sub in substances)
			{
				sub.Chain = ChainOf(sub);
				if (sub.StateName == "Vacuum" || sub.StateName == "Void")
				{
					sub.Partial = false;
					sub.Status = CatalogStatus.Vanilla;
				}
				else
				{
					sub.Partial = sub.Chain.Lacking.Count > 0;
					sub.Status = !sub.IsVanilla ? CatalogStatus.Added : sub.Partial ? CatalogStatus.Partial : CatalogStatus.Vanilla;
				}
			}
			BuildTiles();
			built = true;
		}

		private static void Identify(CatalogSubstance sub)
		{
			if (identities.TryGetValue(sub.IdName, out var reg))
			{
				sub.Symbol = string.IsNullOrEmpty(reg.Key) ? null : reg.Key;
				sub.Formula = string.IsNullOrEmpty(reg.Value) ? null : reg.Value;
				sub.IdentityFrom = "registered";
				return;
			}
			if (symbolsFile?[sub.IdName] is JObject s)
			{
				sub.Symbol = (string)s["symbol"];
				sub.Formula = sub.Symbol == null ? (string)s["formula"] : null;
				sub.IdentityFrom = "symbols.json";
			}
		}

		private static void BuildTiles()
		{
			var plannedBySymbol = new Dictionary<string, CatalogPlanned>();
			foreach (var p in planned)
			{
				if (p.Group != "acid-base" && p.Symbol != null && !plannedBySymbol.ContainsKey(p.Symbol))
				{
					plannedBySymbol[p.Symbol] = p;
				}
			}
			tiles = new List<CatalogTile>();
			var fCol = new Dictionary<int, int> { { 6, 3 }, { 7, 3 } };
			foreach (var row in PeriodicRows())
			{
				var subs = bySymbol.TryGetValue(row.Symbol, out var list) ? list : new List<CatalogSubstance>();
				plannedBySymbol.TryGetValue(row.Symbol, out CatalogPlanned plan);
				var tile = new CatalogTile
				{
					Z = row.Z, Symbol = row.Symbol, Name = row.Name, Group = row.Group, Period = row.Period, Block = row.Block,
					Substances = subs.AsReadOnly(), Plan = plan,
				};
				if (row.Group > 0)
				{
					tile.Column = row.Group;
					tile.Row = row.Period;
				}
				else
				{
					tile.Column = fCol[row.Period]++;
					tile.Row = row.Period + 3;
				}
				// Port of the web page's elementStatus: a planned entry only fills MISSING.
				if (subs.Count == 0)
				{
					tile.Status = plan != null ? CatalogStatus.Planned : CatalogStatus.Missing;
				}
				else
				{
					var have = new HashSet<string>(subs.Select(s => s.StateName));
					tile.Partial = !States.All(have.Contains);
					tile.Status = subs.Any(s => !s.IsVanilla) ? CatalogStatus.Added : tile.Partial ? CatalogStatus.Partial : CatalogStatus.Vanilla;
				}
				tile.MorePlanned = plan == null || subs.Count == 0
					? (IList<string>)new string[0]
					: plan.StatesPlanned.Where(st => !subs.Any(s => string.Equals(s.StateName, st, StringComparison.OrdinalIgnoreCase))).ToList();
				tiles.Add(tile);
			}
		}

		// Port of the web page's chainOf: walk down low-temperature targets, then up high ones.
		private static CatalogChain ChainOf(CatalogSubstance start)
		{
			var nodes = new List<string> { start.IdName };
			var stubs = new HashSet<string>();
			var seen = new HashSet<string> { start.IdName };
			for (CatalogSubstance cur = start; cur != null;)
			{
				string t = Next(cur, low: true);
				if (t == null || !seen.Add(t))
				{
					break;
				}
				nodes.Insert(0, t);
				byIdName.TryGetValue(t, out cur);
				if (cur == null)
				{
					stubs.Add(t);
				}
			}
			for (CatalogSubstance cur = start; cur != null;)
			{
				string t = Next(cur, low: false);
				if (t == null || !seen.Add(t))
				{
					break;
				}
				nodes.Add(t);
				byIdName.TryGetValue(t, out cur);
				if (cur == null)
				{
					stubs.Add(t);
				}
			}
			var links = new List<string>();
			var issues = new List<string>();
			for (int i = 0; i + 1 < nodes.Count; i++)
			{
				string lo = nodes[i], hi = nodes[i + 1];
				bool up = !stubs.Contains(lo) && Next(byIdName[lo], low: false) == hi;
				bool down = !stubs.Contains(hi) && Next(byIdName[hi], low: true) == lo;
				string kind = up && down ? "closed" : up ? "up" : down ? "down" : "none";
				links.Add(kind);
				if (kind != "closed" && !stubs.Contains(lo) && !stubs.Contains(hi))
				{
					issues.Add("one-way: " + lo + (kind == "up" ? " → " : " ← ") + hi);
				}
			}
			foreach (string n in nodes.Where(stubs.Contains))
			{
				issues.Add("dead-end: " + n + " is not in the game");
			}
			var states = new HashSet<string>(nodes.Where(n => !stubs.Contains(n)).Select(n => byIdName[n].StateName));
			var lacking = States.Where(s => !states.Contains(s)).ToList();
			string first = nodes[0], last = nodes[nodes.Count - 1];
			if (!stubs.Contains(first) && byIdName[first].StateName != "Solid" && lacking.Count > 0)
			{
				issues.Add("dead-end below " + first + " (" + byIdName[first].StateName + ")");
			}
			if (!stubs.Contains(last) && byIdName[last].StateName != "Gas" && lacking.Count > 0)
			{
				issues.Add("dead-end above " + last + " (" + byIdName[last].StateName + ")");
			}
			return new CatalogChain { Nodes = nodes, Links = links, Issues = issues, Lacking = lacking, Closed = issues.Count == 0 && lacking.Count == 0 };
		}

		// A transition to nothing, or to itself, is Klei's "none".
		private static string Next(CatalogSubstance sub, bool low)
		{
			Element e = sub.Element;
			Element target = low ? e.lowTempTransition : e.highTempTransition;
			SimHashes id = low ? e.lowTempTransitionTarget : e.highTempTransitionTarget;
			string name = target != null ? (byId.TryGetValue(target.id, out var t) ? t.IdName : target.id.ToString())
				: (id == 0 || id == SimHashes.Vacuum ? null : (byId.TryGetValue(id, out var u) ? u.IdName : id.ToString()));
			return name == null || name == sub.IdName ? null : name;
		}

		internal static string StateName(Element e)
		{
			if (e.IsSolid) return "Solid";
			if (e.IsLiquid) return "Liquid";
			if (e.IsGas) return "Gas";
			return e.id == SimHashes.Void ? "Void" : "Vacuum";
		}

		private static bool IsVanillaId(SimHashes id)
		{
			if (vanillaIds == null)
			{
				vanillaIds = new HashSet<int>(Enum.GetValues(typeof(SimHashes)).Cast<int>());
			}
			return vanillaIds.Contains((int)id);
		}

		private static Dictionary<Assembly, string> ModTitlesByAssembly()
		{
			var map = new Dictionary<Assembly, string>();
			try
			{
				foreach (KMod.Mod mod in Global.Instance?.modManager?.mods ?? new List<KMod.Mod>())
				{
					var dlls = mod?.loaded_mod_data?.dlls;
					if (dlls == null)
					{
						continue;
					}
					foreach (Assembly asm in dlls)
					{
						map[asm] = mod.title;
					}
				}
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("Catalog: reading mod titles failed: " + e.Message);
			}
			return map;
		}

		// ---- the shipped files -----------------------------------------------------------------

		private static void ReadFiles()
		{
			if (filesRead)
			{
				return;
			}
			filesRead = true;
			string dir = Navigator.ContentPath != null ? Path.Combine(Navigator.ContentPath, "navigator") : null;
			symbolsFile = ReadJson(dir, "symbols.json");
			notesFile = ReadJson(dir, "notes.json");
			originsFile = ReadJson(dir, "origins.json");
			ReadLinks(ReadJson(dir, "systems.json"), ReadJson(dir, "conversions.json"));
			planned = new List<CatalogPlanned>();
			if (ReadJson(dir, "planned.json")?["planned"] is JArray rows)
			{
				foreach (JObject p in rows.OfType<JObject>())
				{
					planned.Add(new CatalogPlanned
					{
						Symbol = (string)p["symbol"],
						Name = (string)p["name"],
						Group = (string)p["group"],
						Target = (string)p["target"],
						StatesPlanned = (p["states_planned"] as JArray)?.Select(x => (string)x).ToList() ?? new List<string>(),
						Note = (string)p["note"],
					});
				}
			}
		}

		// The elements -> rows index. A conversion's status is its system's, as on the web page.
		private static void ReadLinks(JObject systems, JObject conversions)
		{
			touching = new Dictionary<string, List<CatalogLink>>();
			var statusById = new Dictionary<string, string>();
			var systemRows = (systems?["systems"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
			foreach (JObject row in systemRows)
			{
				statusById[(string)row["id"] ?? ""] = (string)row["status"];
			}
			foreach (JObject row in systemRows)
			{
				AddLinks(row, new CatalogLink { Kind = "system", Id = (string)row["id"], Name = (string)row["name"], Status = (string)row["status"] });
			}
			foreach (JObject row in (conversions?["conversions"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
			{
				string system = (string)row["real_system"];
				string status = system != null && statusById.TryGetValue(system, out string s) ? s : "idea";
				AddLinks(row, new CatalogLink { Kind = "conversion", Id = (string)row["id"], Name = (string)row["machine"], Status = status });
			}
		}

		private static void AddLinks(JObject row, CatalogLink link)
		{
			if (link.Id == null || !(row["elements"] is JArray elements))
			{
				return;
			}
			foreach (string element in elements.Select(e => (string)e).Where(e => !string.IsNullOrEmpty(e)).Distinct())
			{
				if (!touching.TryGetValue(element, out var list))
				{
					touching[element] = list = new List<CatalogLink>();
				}
				list.Add(link);
			}
		}

		private static JObject ReadJson(string dir, string file)
		{
			if (dir == null)
			{
				return null;
			}
			string path = Path.Combine(dir, file);
			try
			{
				return File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : null;
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("Catalog: " + path + " could not be read: " + e.Message);
				return null;
			}
		}

		// ---- the periodic table: fixed data, the web page's PT_DATA ------------------------------

		internal struct PeriodicRow
		{
			internal int Z;
			internal string Symbol;
			internal string Name;
			internal int Group;
			internal int Period;
			internal char Block;
		}

		private static List<PeriodicRow> periodicRows;

		internal static IList<PeriodicRow> PeriodicRows()
		{
			if (periodicRows != null)
			{
				return periodicRows;
			}
			periodicRows = new List<PeriodicRow>();
			foreach (string row in PtData.Split(new[] { '|', '\n' }, StringSplitOptions.RemoveEmptyEntries))
			{
				string[] f = row.Trim().Split(' ');
				periodicRows.Add(new PeriodicRow
				{
					Z = int.Parse(f[0]), Symbol = f[1], Name = f[2], Group = int.Parse(f[3]), Period = int.Parse(f[4]), Block = f[5][0],
				});
			}
			return periodicRows;
		}

		// Z symbol name group period block; group 0 = lanthanides/actinides. Same placement as the web page.
		private const string PtData =
			"1 H Hydrogen 1 1 s|2 He Helium 18 1 s\n" +
			"3 Li Lithium 1 2 s|4 Be Beryllium 2 2 s|5 B Boron 13 2 p|6 C Carbon 14 2 p|7 N Nitrogen 15 2 p|8 O Oxygen 16 2 p|9 F Fluorine 17 2 p|10 Ne Neon 18 2 p\n" +
			"11 Na Sodium 1 3 s|12 Mg Magnesium 2 3 s|13 Al Aluminium 13 3 p|14 Si Silicon 14 3 p|15 P Phosphorus 15 3 p|16 S Sulfur 16 3 p|17 Cl Chlorine 17 3 p|18 Ar Argon 18 3 p\n" +
			"19 K Potassium 1 4 s|20 Ca Calcium 2 4 s|21 Sc Scandium 3 4 d|22 Ti Titanium 4 4 d|23 V Vanadium 5 4 d|24 Cr Chromium 6 4 d|25 Mn Manganese 7 4 d|26 Fe Iron 8 4 d|27 Co Cobalt 9 4 d|28 Ni Nickel 10 4 d|29 Cu Copper 11 4 d|30 Zn Zinc 12 4 d|31 Ga Gallium 13 4 p|32 Ge Germanium 14 4 p|33 As Arsenic 15 4 p|34 Se Selenium 16 4 p|35 Br Bromine 17 4 p|36 Kr Krypton 18 4 p\n" +
			"37 Rb Rubidium 1 5 s|38 Sr Strontium 2 5 s|39 Y Yttrium 3 5 d|40 Zr Zirconium 4 5 d|41 Nb Niobium 5 5 d|42 Mo Molybdenum 6 5 d|43 Tc Technetium 7 5 d|44 Ru Ruthenium 8 5 d|45 Rh Rhodium 9 5 d|46 Pd Palladium 10 5 d|47 Ag Silver 11 5 d|48 Cd Cadmium 12 5 d|49 In Indium 13 5 p|50 Sn Tin 14 5 p|51 Sb Antimony 15 5 p|52 Te Tellurium 16 5 p|53 I Iodine 17 5 p|54 Xe Xenon 18 5 p\n" +
			"55 Cs Caesium 1 6 s|56 Ba Barium 2 6 s|57 La Lanthanum 0 6 f|58 Ce Cerium 0 6 f|59 Pr Praseodymium 0 6 f|60 Nd Neodymium 0 6 f|61 Pm Promethium 0 6 f|62 Sm Samarium 0 6 f|63 Eu Europium 0 6 f|64 Gd Gadolinium 0 6 f|65 Tb Terbium 0 6 f|66 Dy Dysprosium 0 6 f|67 Ho Holmium 0 6 f|68 Er Erbium 0 6 f|69 Tm Thulium 0 6 f|70 Yb Ytterbium 0 6 f|71 Lu Lutetium 0 6 f|72 Hf Hafnium 4 6 d|73 Ta Tantalum 5 6 d|74 W Tungsten 6 6 d|75 Re Rhenium 7 6 d|76 Os Osmium 8 6 d|77 Ir Iridium 9 6 d|78 Pt Platinum 10 6 d|79 Au Gold 11 6 d|80 Hg Mercury 12 6 d|81 Tl Thallium 13 6 p|82 Pb Lead 14 6 p|83 Bi Bismuth 15 6 p|84 Po Polonium 16 6 p|85 At Astatine 17 6 p|86 Rn Radon 18 6 p\n" +
			"87 Fr Francium 1 7 s|88 Ra Radium 2 7 s|89 Ac Actinium 0 7 f|90 Th Thorium 0 7 f|91 Pa Protactinium 0 7 f|92 U Uranium 0 7 f|93 Np Neptunium 0 7 f|94 Pu Plutonium 0 7 f|95 Am Americium 0 7 f|96 Cm Curium 0 7 f|97 Bk Berkelium 0 7 f|98 Cf Californium 0 7 f|99 Es Einsteinium 0 7 f|100 Fm Fermium 0 7 f|101 Md Mendelevium 0 7 f|102 No Nobelium 0 7 f|103 Lr Lawrencium 0 7 f|104 Rf Rutherfordium 4 7 d|105 Db Dubnium 5 7 d|106 Sg Seaborgium 6 7 d|107 Bh Bohrium 7 7 d|108 Hs Hassium 8 7 d|109 Mt Meitnerium 9 7 d|110 Ds Darmstadtium 10 7 d|111 Rg Roentgenium 11 7 d|112 Cn Copernicium 12 7 d|113 Nh Nihonium 13 7 p|114 Fl Flerovium 14 7 p|115 Mc Moscovium 15 7 p|116 Lv Livermorium 16 7 p|117 Ts Tennessine 17 7 p|118 Og Oganesson 18 7 p\n" +
			"";
	}
}
