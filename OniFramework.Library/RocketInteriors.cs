using System;
using System.Collections.Generic;
using Delaunay.Geo;
using HarmonyLib;
using Klei;
using KSerialization;
using TemplateClasses;
using TUNING;
using UnityEngine;

namespace OniFramework
{
	/// <summary>What a deck is for. Read by the mod that furnishes it; the composer treats them all alike.</summary>
	public enum DeckKind
	{
		Room,
		Engine,
		Tank,
		Nose,
		Cargo,
		Kennel,
		Service,
		Equipment,
	}

	/// <summary>
	/// One building a deck stands up when it is stamped. X counts from the shaft column (0: the one-tile
	/// hatch and the ladder share it); Y counts from the deck's lowest room row (0).
	/// </summary>
	public sealed class DeckFixture
	{
		public string PrefabId;
		public int X;
		public int Y;
		public Orientation Rotation = Orientation.Neutral;
		public SimHashes Element = SimHashes.Steel;

		/// <summary>A wire or pipe's UtilityConnections bits (Left 1, Right 2, Up 4, Down 8), as a template's
		/// <c>connections</c> (TemplateLoader.PlaceUtilityConnection); 0 for any other building.</summary>
		public int Connections;
	}

	/// <summary>The deck a rocket module gets inside the craft's interior. Registered per module prefab id.</summary>
	public sealed class DeckSpec
	{
		public DeckKind Kind = DeckKind.Room;

		/// <summary>Open rows between the deck's floor and its ceiling.</summary>
		public int RoomRows = 5;

		/// <summary>A ladder up the shaft column through the deck's rooms, boundary to boundary.</summary>
		public bool Ladder = true;

		public List<DeckFixture> Fixtures = new List<DeckFixture>();

		/// <summary>Cells, in fixture coordinates (X from the shaft column, Y from the room bottom), where the
		/// template stamps nothing of its own: no hull wall, deck tile, hatch, ladder, shaft wire or fixture. A deck
		/// the player reshaped leaves its stamp out there and lays <see cref="Furnish"/> instead.</summary>
		public List<Vector2I> Omit = new List<Vector2I>();

		/// <summary>Buildings stamped with the deck, after its own cells, that are NOT fixtures: they count as the
		/// deck's contents (a deck holding them is never cleared) and a cleared deck elsewhere leaves their ids
		/// alone. They may lie outside the deck's rows; a cell off the grid is skipped by TemplateLoader.</summary>
		public List<DeckFixture> Furnish = new List<DeckFixture>();
	}

	/// <summary>A deck as it stands in a craft's interior. All coordinates are world cells.</summary>
	public sealed class DeckInfo
	{
		public RocketModuleCluster Module;
		public string PrefabId;
		public DeckKind Kind;

		/// <summary>-1 below the habitat, +1 above it.</summary>
		public int Side;

		/// <summary>0 is the deck next to the habitat, 1 the one beyond it, and so on.</summary>
		public int Index;

		/// <summary>Every row the deck owns: its rooms and its far boundary (the floor of a deck below the
		/// habitat, the ceiling of one above). The near boundary is the neighbour's. Hull wide.</summary>
		public RectInt Cells;

		public int RoomBottom;
		public int RoomRows;
		public int HatchX;
		public int WorldId;
	}

	/// <summary>
	/// What a tank chamber shows. The module's own Storage is the only mass, and the chamber is a view of it that
	/// empties as the engine burns. A later rocket-physics source (cells as the tank) replaces the
	/// implementation, not the decks.
	/// </summary>
	public interface ITankContentsSource
	{
		float MassKg { get; }
		float CapacityKg { get; }

		/// <summary>The element that makes up most of the stored mass, or Vacuum when empty.</summary>
		SimHashes Element { get; }

		float TemperatureK { get; }
	}

	/// <summary>
	/// <b>ROCKET INTERIORS: ONE WORLD PER CRAFT, ONE DECK PER MODULE.</b> Mod 6 (scope
	/// wk1016/ROCKET-INTERIORS-SCOPE.md, P1). Every crewed craft still gets the single interior world
	/// <c>ClusterManager.CreateRocketInteriorWorld</c> makes for its habitat; this class makes that world
	/// tall enough for the whole stack and lays a deck in it for each module, joined through the
	/// habitat's floor and roof by hatches and a ladder.
	///
	/// <b>THREE UPSTREAM POINTS</b>, nothing per site:
	/// <list type="number">
	/// <item>A prefix on <c>CreateRocketInteriorWorld</c>, ordered after <c>LandedRockets</c>' name swap.
	/// For a habitat template that was registered, it sizes the box (hull width + <see cref="BoxMargin"/>
	/// by <see cref="BoxRows"/>) through the mutable <c>ROCKETRY.ROCKET_INTERIOR_SIZE</c>
	/// (read only by <c>ClusterManager</c> and <c>BestFit</c>), and swaps in a copy of
	/// the template that is shifted down the box and has a hatch in the middle of its floor and roof.
	/// A postfix restores the size. If the box does not fit the grid, nothing changes: the craft gets
	/// the stock 32x32 interior and no decks.</item>
	/// <item><see cref="Sync"/>, run on <c>RocketInteriorComplete</c> and on every
	/// <c>RocketModuleChanged</c> (raised by <c>CraftModuleInterface</c>). It stamps the decks the stack
	/// asks for, clears the ones it no longer does, and rebuilds the zone (<see cref="InteriorZone"/>).</item>
	/// <item>Postfixes on the three gates every stack edit passes through
	/// (<c>ReorderableBuilding.CanMoveVertically</c>, <c>CanRemoveModule</c>, <c>CanChangeModule</c>;
	/// used by <c>SelectModuleSideScreen</c> and <c>RocketModuleSideScreen</c>). An edit
	/// that would move or remove a deck holding the player's buildings, items or creatures is refused.</item>
	/// </list>
	///
	/// <b>DECKS ARE ANCHORED AT THE HABITAT.</b> Decks below it stack downward from its floor in module
	/// order, decks above stack upward from its roof, so the habitat never moves. The habitat's floor and
	/// roof are AIRLOCKS: the habitat's hatch, two rows of shaft with a ladder,
	/// the first deck's near hatch. Past them two neighbouring decks share one boundary row with ONE
	/// hatch in it: a duplicant past the habitat is already suited. A deck that does
	/// not fit the box is SEALED: the module works, it has no room.
	///
	/// <b>MASS.</b> Nothing here writes a cell. Decks are stamped through <c>TemplateLoader</c> with no
	/// cell list, so the only matter they make is the tiles' own, as any built tile; clearing a deck
	/// destroys its fixtures and leaves whatever gas it held in the box.
	/// </summary>
	public static class RocketInteriors
	{
		/// <summary>Rows of the interior box. Read once per interior, at its creation.</summary>
		public static int BoxRows = 64;

		/// <summary>Columns of the box beyond the hull's own width, half on each side of the hull (with
		/// the ship centred in its world, so the camera, which keeps to the world, centres on it too).</summary>
		public static int BoxMargin = 4;

		/// <summary>Rows kept above the habitat's roof. The rest of the box, less the habitat, is below it.</summary>
		public static int RowsAboveHabitat = 20;

		/// <summary>Rows of shaft in the airlock between the habitat and the first deck on each side.</summary>
		internal const int AirlockRows = 2;

		/// <summary>Rows of shaft in the airlock between the habitat and the first deck on each side.</summary>
		public static int AirlockRowCount => AirlockRows;

		/// <summary>
		/// When true, the first deck below the habitat leaves its
		/// airlock rows open beside the shaft, so the band between the deck's near hatch and the habitat's floor is two
		/// side bays either side of the ladder instead of solid plating. Only the deck tiles go: the hull walls, the
		/// ladder, the shaft wire, the spec's Fixtures and Furnish are laid as before. Decks above the habitat keep
		/// their plating. Read when a deck is stamped, so set it at load. What the bays hold (air, furniture) is the
		/// consumer's: they are cells of that deck's <see cref="DeckInfo.Cells"/>, the rows between its near hatch
		/// (RoomBottom + RoomRows) and <see cref="RocketDeckLayout.HabitatBottom"/>.
		/// </summary>
		public static bool AirlockBaysBelow;

		/// <summary>
		/// Buildings laid in the bays under the habitat when
		/// <see cref="AirlockBaysBelow"/> is set, with the first deck below it, as that deck's Furnish is: X counts from
		/// the shaft column, Y from the bays' lowest row (0 to <see cref="AirlockRowCount"/> - 1). A <see cref="ShaftWireId"/>
		/// entry at X = -1 or +1 joins the shaft wire from that side, as a spec's fixture lead does. They are handled
		/// exactly as <see cref="DeckSpec.Furnish"/> is, on every stamp of that deck. Read when a deck is stamped, so set
		/// it at load.
		/// </summary>
		public static readonly List<DeckFixture> BayFurnish = new List<DeckFixture>();

		/// <summary>
		/// Rows a deck owns: its rooms and its far boundary, and for the first deck on a side also the
		/// airlock's shaft and the deck's near hatch.
		/// </summary>
		internal static int DeckRows(int rooms, bool first)
		{
			return rooms + 1 + (first ? AirlockRows + 1 : 0);
		}

		/// <summary>The deck-relative row of its lowest room.</summary>
		internal static int RoomBottomOf(int side, bool first)
		{
			return side < 0 ? 1 : (first ? AirlockRows + 1 : 0);
		}

		/// <summary>Prefab ids the decks are built from. The hatch and deck tile are the consumer mod's buildings.</summary>
		public static string HatchId = "Door";
		public static string DeckTileId = "Tile";
		public static string WallTileId = RocketWallTileConfig.ID;
		public static string LadderId = "LadderFast";
		public static SimHashes FixtureElement = SimHashes.Steel;

		/// <summary>
		/// A wire laid up the shaft column through every deck row and the habitat's floor and roof rows, or
		/// null for none (the Rocket Hatches' power and the nose battery ride it). Wire is
		/// BuildLocationRule.Anywhere on its own ObjectLayer.Wire (<c>BaseWireConfig</c>), so it
		/// shares the hatch, ladder and tile cells. Every piece carries Up and Down, so two runs join
		/// whichever is stamped first (UtilityNetworkManager.Reconnect adds a neighbour's bit only when
		/// that neighbour already exists). A habitat template's own wire in the column is kept and joined.
		/// </summary>
		public static string ShaftWireId;

		private const int UpDown = (int)(UtilityConnections.Up | UtilityConnections.Down);
		public static SimHashes LadderElement = SimHashes.Polypropylene;

		/// <summary>Raised once per deck stamped, after its buildings exist.</summary>
		public static event Action<DeckInfo> OnDeckStamped;

		private static readonly Dictionary<string, int> habitats = new Dictionary<string, int>();
		private static readonly Dictionary<string, DeckSpec> decks = new Dictionary<string, DeckSpec>();
		private static readonly HashSet<string> fixtureIds = new HashSet<string>();
		private static bool installed;

		/// <summary>
		/// Opts a habitat interior template into decks. <paramref name="hatchX"/> is the template column
		/// of the shaft: the cabin's ladder column, where the one-tile floor and roof hatches sit. The ladder must run floor to roof in it, which is the
		/// template's job.
		/// </summary>
		public static void RegisterHabitat(string templatePath, int hatchX)
		{
			if (string.IsNullOrEmpty(templatePath))
			{
				FrameworkLog.Warn("RocketInteriors.RegisterHabitat needs a template path. Ignored.");
				return;
			}
			habitats[templatePath] = hatchX;
		}

		/// <summary>Gives every module built from <paramref name="modulePrefabId"/> this deck. Registering twice replaces.</summary>
		public static void RegisterDeck(string modulePrefabId, DeckSpec spec)
		{
			if (string.IsNullOrEmpty(modulePrefabId) || spec == null || spec.RoomRows < 2)
			{
				FrameworkLog.Warn("RocketInteriors.RegisterDeck: '" + modulePrefabId + "' needs a spec with at least 2 room rows. Ignored.");
				return;
			}
			decks[modulePrefabId] = spec;
			foreach (DeckFixture f in spec.Fixtures)
			{
				fixtureIds.Add(f.PrefabId);
			}
		}

		public static bool HasDeck(string modulePrefabId)
		{
			return modulePrefabId != null && decks.ContainsKey(modulePrefabId);
		}

		/// <summary>The decks standing in a craft's interior, nearest the habitat first on each side.</summary>
		public static IList<DeckInfo> GetDecks(Clustercraft craft)
		{
			RocketDeckLayout layout = craft == null ? null : craft.GetComponent<RocketDeckLayout>();
			return layout == null ? new List<DeckInfo>() : layout.Decks();
		}

		/// <summary>The view of a module's tank, cargo or fuel Storage; null for a module that stores nothing.</summary>
		public static ITankContentsSource ContentsOf(GameObject module)
		{
			if (module == null)
			{
				return null;
			}
			IUserControlledCapacity capacity = module.GetComponent<IUserControlledCapacity>();
			Storage storage = module.GetComponent<Storage>();
			return capacity == null || storage == null ? null : new StorageTankSource(storage, capacity);
		}

		/// <summary>Why the deck edit rule refuses an edit that touches this module's deck, or null if nothing does.</summary>
		public static string BlockReason(RocketModuleCluster module)
		{
			if (module == null || module.CraftInterface == null)
			{
				return null;
			}
			RocketDeckLayout layout = module.CraftInterface.GetComponent<RocketDeckLayout>();
			return layout == null || !layout.Initialised ? null : layout.BlockReason(module);
		}

		public static void Install(Harmony harmony)
		{
			if (installed || harmony == null)
			{
				return;
			}
			installed = true;
			fixtureIds.Add(WallTileId);
			// Declared in the patch table. The ClustercraftPrefabCreated hook's install passes
			// Hooks.Harmony, which maps to the framework's patch owner.
			string owner = harmony == Hooks.Harmony ? PatchTable.OwnerOf(typeof(RocketInteriors).Assembly) : harmony.Id;
			// After LandedRockets.InteriorPrefix, which may swap the name this reads.
			PatchTable.Declare(owner, typeof(ClusterManager), "CreateRocketInteriorWorld", null,
				PatchKind.Prefix, typeof(RocketInteriors), "CreatePrefix", PatchFlags.Lazy, Priority.Low);
			PatchTable.Declare(owner, typeof(ClusterManager), "CreateRocketInteriorWorld", null,
				PatchKind.Postfix, typeof(RocketInteriors), "CreatePostfix", PatchFlags.Lazy);
			PatchTable.Declare(owner, typeof(ClusterManager), "CreateRocketInteriorWorld", null,
				PatchKind.Finalizer, typeof(RocketInteriors), "CreateFinalizer", PatchFlags.Lazy);
			PatchTable.Declare(owner, typeof(ClustercraftConfig), "CreatePrefab", null,
				PatchKind.Postfix, typeof(RocketInteriors), "CraftPrefabPostfix", PatchFlags.Lazy);
			PatchTable.Declare(owner, typeof(ReorderableBuilding), "CanMoveVertically", null,
				PatchKind.Postfix, typeof(RocketInteriors), "GatePostfix", PatchFlags.Lazy);
			PatchTable.Declare(owner, typeof(ReorderableBuilding), "CanRemoveModule", null,
				PatchKind.Postfix, typeof(RocketInteriors), "GatePostfix", PatchFlags.Lazy);
			PatchTable.Declare(owner, typeof(ReorderableBuilding), "CanChangeModule", null,
				PatchKind.Postfix, typeof(RocketInteriors), "GatePostfix", PatchFlags.Lazy);
		}

		// ---- creation -------------------------------------------------------------------------

		/// <summary>The geometry a prefix decided on, for the postfix of the same call.</summary>
		private sealed class Pending
		{
			public GameObject Craft;
			public Vector2I OldSize;
			public Vector2I Box;
			public TemplateContainer Template;
			public int Dy;
			/// <summary>The shaft column in the shifted template's coordinates.</summary>
			public int HatchX;
		}

		private static Pending pending;

		private static void CreatePrefix(GameObject craft_go, ref string interiorTemplateName)
		{
			pending = null;
			if (craft_go == null || !habitats.TryGetValue(interiorTemplateName ?? "", out int hatchX))
			{
				return;
			}
			TemplateContainer source = TemplateCache.GetTemplate(interiorTemplateName);
			if (source == null || source.info == null)
			{
				return;
			}
			int w = (int)source.info.size.X;
			int h = (int)source.info.size.Y;
			var box = new Vector2I(w + BoxMargin, BoxRows);
			int floorRow = BoxRows - 1 - RowsAboveHabitat - h;
			if (floorRow < 1)
			{
				FrameworkLog.Warn("RocketInteriors: '" + interiorTemplateName + "' is " + h + " rows; a " + BoxRows
					+ "-row box keeping " + RowsAboveHabitat + " above it has no room below. Stock interior.");
				return;
			}
			Vector2I end = BestFit.GetGridOffset(ClusterManager.Instance.WorldContainers, ClusterManager.Instance.PendingRocketInteriorDestructions, box, out _);
			if (end.X > Grid.WidthInCells || end.Y > Grid.HeightInCells)
			{
				// The grid cannot grow at runtime, so a box that does not
				// fit falls back to the stock interior rather than leaving the craft with none.
				FrameworkLog.Warn("RocketInteriors: no free " + box.x + "x" + box.y + " block in the grid. Stock 32x32 interior, no decks.");
				return;
			}
			// PlaceInteriorTemplate stamps at the box's middle; move the
			// template so its floor ring lands on floorRow instead, and so its left wall stands BoxMargin / 2
			// columns in from the box's left edge. The middle is box.x / 2 (integer), which for an even box
			// leaves an odd-width hull one column right of centre and an even one short of the right edge
			// by w / 2 - (-min.X) columns.
			int dy = floorRow - (BoxRows / 2 + (int)source.info.min.Y);
			int dx = BoxMargin / 2 - (box.x / 2 + (int)source.info.min.X);
			string key = "rocketinteriors::" + interiorTemplateName + "@" + dx + "," + dy;
			TemplateContainer shifted = Shifted(source, key, dx, dy, hatchX);
			Templates()[key] = shifted;
			pending = new Pending
			{
				Craft = craft_go,
				OldSize = ROCKETRY.ROCKET_INTERIOR_SIZE,
				Box = box,
				Template = shifted,
				Dy = dy,
				HatchX = hatchX + dx,
			};
			ROCKETRY.ROCKET_INTERIOR_SIZE = box;
			interiorTemplateName = key;
		}

		private static void CreatePostfix(WorldContainer __result)
		{
			Pending p = pending;
			if (p == null)
			{
				return;
			}
			ROCKETRY.ROCKET_INTERIOR_SIZE = p.OldSize;
			pending = null;
			if (__result == null)
			{
				return;
			}
			RocketDeckLayout layout = p.Craft.GetComponent<RocketDeckLayout>();
			if (layout == null)
			{
				FrameworkLog.Warn("RocketInteriors: craft has no RocketDeckLayout; decks off for world " + __result.id);
				return;
			}
			// The stamp position, exactly as PlaceInteriorTemplate computes it.
			int px = __result.WorldSize.x / 2 + __result.WorldOffset.x;
			int py = __result.WorldSize.y / 2 + __result.WorldOffset.y;
			TemplateContainer t = p.Template;
			int left = px + (int)t.info.min.X;
			int bottom = py + (int)t.info.min.Y;
			layout.Begin(__result.id, __result.WorldOffset, __result.WorldSize, left, left + (int)t.info.size.X - 1,
				bottom, bottom + (int)t.info.size.Y - 1, px + p.HatchX);
			FrameworkLog.Info("RocketInteriors: world " + __result.id + " box " + p.Box.x + "x" + p.Box.y + " at "
				+ __result.WorldOffset + "; habitat rows " + bottom + ".." + (bottom + (int)t.info.size.Y - 1)
				+ " hull x " + left + ".." + (left + (int)t.info.size.X - 1) + " hatch x " + (px + p.HatchX));
		}

		private static Exception CreateFinalizer(Exception __exception)
		{
			if (pending != null)
			{
				ROCKETRY.ROCKET_INTERIOR_SIZE = pending.OldSize;
				pending = null;
			}
			return __exception;
		}

		private static readonly HookList<System.Action<GameObject>> clustercraftPrefabCreated =
			new HookList<System.Action<GameObject>>("RocketInteriors.ClustercraftPrefabCreated", Install);

		/// <summary>
		/// After <c>ClustercraftConfig.CreatePrefab</c>, with the rocket's craft prefab, once it carries
		/// its <see cref="RocketDeckLayout"/>. Mods use this event to add their components instead of
		/// patching the same method themselves.
		/// </summary>
		public static event System.Action<GameObject> ClustercraftPrefabCreated
		{
			add { clustercraftPrefabCreated.Add(value); }
			remove { clustercraftPrefabCreated.Remove(value); }
		}

		private static void CraftPrefabPostfix(GameObject __result)
		{
			if (__result == null)
			{
				return;
			}
			__result.AddOrGet<RocketDeckLayout>();
			foreach (System.Action<GameObject> h in clustercraftPrefabCreated.Handlers)
			{
				try
				{
					h(__result);
				}
				catch (System.Exception e)
				{
					clustercraftPrefabCreated.Fail(h, e);
				}
			}
		}

		private static void GatePostfix(ReorderableBuilding __instance, ref bool __result)
		{
			if (!__result || __instance == null)
			{
				return;
			}
			string reason = BlockReason(__instance.GetComponent<RocketModuleCluster>());
			if (reason != null)
			{
				__result = false;
			}
		}

		/// <summary>TemplateCache keeps its templates in a private static dictionary.</summary>
		private static Dictionary<string, TemplateContainer> Templates()
		{
			return (Dictionary<string, TemplateContainer>)AccessTools.Field(typeof(TemplateCache), "templates").GetValue(null);
		}

		/// <summary>
		/// A copy of the habitat template moved <paramref name="dx"/> columns and <paramref name="dy"/> rows, with the ring cell at the hatch
		/// column in its floor and in its roof turned from RocketWallTile on a Steel cell into a hatch on an
		/// empty one. The hatch is one tile, turned R90 so it lies flat.
		/// </summary>
		private static TemplateContainer Shifted(TemplateContainer s, string name, int dx, int dy, int hatchX)
		{
			int minY = (int)s.info.min.Y;
			int maxY = minY + (int)s.info.size.Y - 1;
			bool IsHatchCell(int x, int y)
			{
				return (y == minY || y == maxY) && x == hatchX;
			}
			var cells = new List<Cell>();
			if (s.cells != null)
			{
				foreach (Cell c in s.cells)
				{
					bool hatch = IsHatchCell(c.location_x, c.location_y);
					cells.Add(new Cell(c.location_x + dx, c.location_y + dy, hatch ? SimHashes.Vacuum : c.element,
						c.temperature, hatch ? 0f : c.mass, c.diseaseName, c.diseaseCount, c.preventFoWReveal,
						c.backwallElement, c.backwallMass, c.backwallTemperature));
				}
			}
			var offset = new Vector2I(dx, dy);
			var buildings = new List<Prefab>();
			var wired = new HashSet<int>();
			if (s.buildings != null)
			{
				foreach (Prefab b in s.buildings)
				{
					if (!IsHatchCell(b.location_x, b.location_y))
					{
						Prefab copy = b.Clone(offset);
						if (ShaftWireId != null && IsShaftWire(b.id) && b.location_x == hatchX)
						{
							// The template's own wire in the column joins the shaft run both ways. It may be a copy of the
							// shaft wire (PrefabAliases: Mod 3's Lander Alloy wire), which would otherwise get a second
							// wire laid on its cell below.
							copy.connections |= UpDown;
							wired.Add(b.location_y);
						}
						buildings.Add(copy);
					}
				}
			}
			foreach (int y in new[] { minY, maxY })
			{
				buildings.Add(new Prefab(HatchId, Prefab.Type.Building, hatchX + dx, y + dy, FixtureElement,
					_rotation: Orientation.R90));
			}
			if (ShaftWireId != null)
			{
				for (int y = minY; y <= maxY; y++)
				{
					if (!wired.Contains(y))
					{
						buildings.Add(new Prefab(ShaftWireId, Prefab.Type.Building, hatchX + dx, y + dy, FixtureElement, _connections: UpDown));
					}
				}
			}
			var t = new TemplateContainer();
			t.Init(cells, buildings, Shift(s.pickupables, offset), Shift(s.elementalOres, offset), Shift(s.otherEntities, offset));
			t.backwallEntities = Shift(s.backwallEntities, offset);
			t.name = name;
			t.priority = s.priority;
			t.info = new global::Info
			{
				size = s.info.size,
				min = new Vector2f(s.info.min.X + dx, s.info.min.Y + dy),
				area = s.info.area,
				tags = s.info.tags,
				discover_tags = s.info.discover_tags,
			};
			return t;
		}

		private static List<Prefab> Shift(List<Prefab> list, Vector2I offset)
		{
			if (list == null)
			{
				return null;
			}
			var copy = new List<Prefab>(list.Count);
			foreach (Prefab p in list)
			{
				copy.Add(p.Clone(offset));
			}
			return copy;
		}

		// ---- decks ---------------------------------------------------------------------------

		/// <summary>
		/// Lays the decks the craft's stack asks for. Safe to call at any time: it does nothing before the
		/// interior is complete, and nothing when the standing decks already match.
		/// </summary>
		public static void Sync(CraftModuleInterface craft)
		{
			RocketDeckLayout layout = craft == null ? null : craft.GetComponent<RocketDeckLayout>();
			if (layout != null && layout.Initialised)
			{
				layout.Sync();
			}
		}

		internal static DeckSpec SpecFor(string prefabId)
		{
			return prefabId != null && decks.TryGetValue(prefabId, out DeckSpec spec) ? spec : null;
		}

		/// <summary>The shaft wire's id, or a registered copy of it (<see cref="PrefabAliases"/>).</summary>
		private static bool IsShaftWire(string prefabId)
		{
			return prefabId == ShaftWireId || (PrefabAliases.TryGetBase(prefabId, out string baseId) && baseId == ShaftWireId);
		}

		internal static bool IsFixture(string prefabId)
		{
			return prefabId == HatchId || prefabId == DeckTileId || prefabId == WallTileId || prefabId == LadderId
				|| (ShaftWireId != null && prefabId == ShaftWireId) || fixtureIds.Contains(prefabId);
		}

		internal static void RaiseStamped(DeckInfo deck)
		{
			try
			{
				OnDeckStamped?.Invoke(deck);
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("RocketInteriors.OnDeckStamped handler threw: " + e);
			}
		}

		/// <summary>
		/// The template for one deck, rooted at the deck's left hull column and lowest row. Rows from the
		/// bottom for a deck below the habitat (Side -1): floor, rooms, and if it is the first, near hatch and
		/// airlock x2. Above (Side +1): airlock x2 and near hatch if first, rooms, ceiling. The far boundary
		/// carries the hatch at the hatch column, so a deck is ready for the next one beyond it;
		/// <see cref="RocketDeckLayout"/> caps the outermost hatch. Past the first deck the near boundary is
		/// the previous deck's far row.
		/// </summary>
		internal static TemplateContainer DeckTemplate(DeckSpec spec, int side, int width, int hatchCol, bool first)
		{
			int rows = DeckRows(spec.RoomRows, first);
			int roomBottom = RoomBottomOf(side, first);
			int far = side < 0 ? 0 : roomBottom + spec.RoomRows;
			int near = !first ? -1 : side < 0 ? roomBottom + spec.RoomRows : AirlockRows;
			var buildings = new List<Prefab>();
			var omit = new HashSet<Vector2I>();
			bool bays = first && side < 0 && AirlockBaysBelow;
			int bayBottom = near + 1;
			// The join bits a bay row's shaft wire needs for a BayFurnish lead beside it (both cells must carry the bit,
			// UtilityNetworkManager.QueueCellForVisit), applied to the composer's shaft wire and to a spec's own wire in
			// the shaft column alike (an owner deck omits the shaft cell and furnishes its own there).
			int BayJoin(int y)
			{
				int join = 0;
				if (bays && ShaftWireId != null)
				{
					foreach (DeckFixture f in BayFurnish)
					{
						if (IsShaftWire(f.PrefabId) && bayBottom + f.Y == y && (f.X == -1 || f.X == 1))
						{
							join |= (int)(f.X < 0 ? UtilityConnections.Left : UtilityConnections.Right);
						}
					}
				}
				return join;
			}
			foreach (Vector2I o in spec.Omit)
			{
				omit.Add(new Vector2I(hatchCol + o.x, roomBottom + o.y));
			}
			void Put(string id, int x, int y, SimHashes element, Orientation rot = Orientation.Neutral, int connections = 0)
			{
				if (!omit.Contains(new Vector2I(x, y)))
				{
					buildings.Add(new Prefab(id, Prefab.Type.Building, x, y, element, _rotation: rot, _connections: connections));
				}
			}
			for (int y = 0; y < rows; y++)
			{
				bool hatchRow = y == far || y == near;
				bool airlock = first && (side < 0 ? y > near : y < near);
				bool bay = airlock && side < 0 && AirlockBaysBelow;
				for (int x = 0; x < width; x++)
				{
					bool edge = x == 0 || x == width - 1;
					bool shaft = x == hatchCol;
					if (edge)
					{
						Put(WallTileId, x, y, FixtureElement);
					}
					else if ((hatchRow || (airlock && !bay)) && !shaft)
					{
						Put(DeckTileId, x, y, FixtureElement);
					}
				}
				if (hatchRow)
				{
					Put(HatchId, hatchCol, y, FixtureElement, Orientation.R90);
				}
				else if (airlock || spec.Ladder)
				{
					Put(LadderId, hatchCol, y, LadderElement);
				}
				if (ShaftWireId != null)
				{
					// A fixture wire beside the shaft (a battery's lead) joins it from this side too.
					int bits = UpDown;
					foreach (DeckFixture f in spec.Fixtures)
					{
						if (f.PrefabId == ShaftWireId && roomBottom + f.Y == y && (f.X == -1 || f.X == 1))
						{
							bits |= (int)(f.X < 0 ? UtilityConnections.Left : UtilityConnections.Right);
						}
					}
					bits |= BayJoin(y);
					Put(ShaftWireId, hatchCol, y, FixtureElement, connections: bits);
				}
			}
			int Joined(DeckFixture f)
			{
				return f.X == 0 && ShaftWireId != null && IsShaftWire(f.PrefabId) ? f.Connections | BayJoin(roomBottom + f.Y) : f.Connections;
			}
			foreach (DeckFixture f in spec.Fixtures)
			{
				Put(f.PrefabId, hatchCol + f.X, roomBottom + f.Y, f.Element, f.Rotation, Joined(f));
			}
			foreach (DeckFixture f in spec.Furnish)
			{
				buildings.Add(new Prefab(f.PrefabId, Prefab.Type.Building, hatchCol + f.X, roomBottom + f.Y, f.Element,
					_rotation: f.Rotation, _connections: Joined(f)));
			}
			if (bays)
			{
				foreach (DeckFixture f in BayFurnish)
				{
					buildings.Add(new Prefab(f.PrefabId, Prefab.Type.Building, hatchCol + f.X, bayBottom + f.Y, f.Element,
						_rotation: f.Rotation, _connections: f.Connections));
				}
			}
			var t = new TemplateContainer();
			t.Init(new List<Cell>(), buildings, new List<Prefab>(), new List<Prefab>(), new List<Prefab>());
			t.name = "rocketinteriors::deck";
			t.info = new global::Info
			{
				size = new Vector2f(width, rows),
				min = new Vector2f(0, 0),
				area = width * rows,
				tags = new Tag[0],
				discover_tags = new Tag[0],
			};
			return t;
		}

		/// <summary>Reads the module's capacity (mass) and own Storage (element, temperature). Moves nothing.</summary>
		private sealed class StorageTankSource : ITankContentsSource
		{
			private readonly Storage storage;
			private readonly IUserControlledCapacity capacity;

			public StorageTankSource(Storage storage, IUserControlledCapacity capacity)
			{
				this.storage = storage;
				this.capacity = capacity;
			}

			// AmountStored, not storage.MassStored(): the two agree on every vanilla tank module (FuelTank,
			// OxidizerTank, CargoBayCluster), and a tank that holds more than its Storage (Mod 6 RoomTank) answers
			// AmountStored for the whole tank, so the chamber shows it all and not the inlet share.
			public float MassKg => capacity == null ? 0f : capacity.AmountStored;
			public float CapacityKg => capacity == null ? 0f : capacity.MaxCapacity;

			public SimHashes Element
			{
				get
				{
					SimHashes best = SimHashes.Vacuum;
					float mass = 0f;
					if (storage != null)
					{
						foreach (GameObject item in storage.items)
						{
							PrimaryElement pe = item == null ? null : item.GetComponent<PrimaryElement>();
							if (pe != null && pe.Mass > mass)
							{
								mass = pe.Mass;
								best = pe.ElementID;
							}
						}
					}
					return best;
				}
			}

			public float TemperatureK
			{
				get
				{
					float heat = 0f;
					float cap = 0f;
					if (storage != null)
					{
						foreach (GameObject item in storage.items)
						{
							PrimaryElement pe = item == null ? null : item.GetComponent<PrimaryElement>();
							if (pe != null && pe.Mass > 0f)
							{
								float c = pe.Mass * pe.Element.specificHeatCapacity;
								heat += c * pe.Temperature;
								cap += c;
							}
						}
					}
					return cap > 0f ? heat / cap : 0f;
				}
			}
		}
	}

	/// <summary>
	/// The deck layout of one craft, on the Clustercraft prefab so it saves with the craft (a component a
	/// mod adds at runtime is not restored: SaveLoadRoot resolves optional components through
	/// <c>Type.GetType</c> on a bare type name, which finds only Assembly-CSharp's).
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public sealed class RocketDeckLayout : KMonoBehaviour
	{
		[Serialize] private int worldId = -1;
		[Serialize] private Vector2I boxOffset;
		[Serialize] private Vector2I boxSize;
		[Serialize] private int hullLeft;
		[Serialize] private int hullRight;
		[Serialize] private int habBottom;
		[Serialize] private int habTop;
		[Serialize] private int hatchX;

		// One entry per standing deck, parallel lists.
		[Serialize] private List<Ref<KPrefabID>> deckModules = new List<Ref<KPrefabID>>();
		[Serialize] private List<string> deckPrefabs = new List<string>();
		[Serialize] private List<int> deckSides = new List<int>();
		[Serialize] private List<int> deckBottoms = new List<int>();
		[Serialize] private List<int> deckRooms = new List<int>();

		// Rows whose hatch-column cell holds a cap (a hatch that leads nowhere is closed off behind).
		[Serialize] private List<int> capRows = new List<int>();

		private bool syncQueued;
		private bool working;

		public bool Initialised => worldId >= 0;
		public int WorldId => worldId;
		public int HabitatBottom => habBottom;
		public int HabitatTop => habTop;
		public int HatchX => hatchX;

		private static readonly EventSystem.IntraObjectHandler<RocketDeckLayout> OnChangedDelegate =
			new EventSystem.IntraObjectHandler<RocketDeckLayout>((c, d) => c.QueueSync());

		protected override void OnSpawn()
		{
			base.OnSpawn();
			Subscribe((int)GameHashes.RocketInteriorComplete, OnChangedDelegate);
			Subscribe((int)GameHashes.RocketModuleChanged, OnChangedDelegate);
			if (Initialised)
			{
				// Nothing is re-stamped on load (the cells and buildings are in the save); this only
				// catches a stack that changed while the layout was not listening.
				QueueSync();
			}
		}

		internal void Begin(int world, Vector2I offset, Vector2I size, int left, int right, int bottom, int top, int hatch)
		{
			worldId = world;
			boxOffset = offset;
			boxSize = size;
			hullLeft = left;
			hullRight = right;
			habBottom = bottom;
			habTop = top;
			hatchX = hatch;
			deckModules.Clear();
			deckPrefabs.Clear();
			deckSides.Clear();
			deckBottoms.Clear();
			deckRooms.Clear();
			capRows.Clear();
		}

		private void QueueSync()
		{
			if (!Initialised || syncQueued || GameScheduler.Instance == null)
			{
				return;
			}
			syncQueued = true;
			// Next frame: a reorder moves several modules in one frame and raises the event for each.
			GameScheduler.Instance.ScheduleNextFrame("RocketInteriors.Sync", _ =>
			{
				syncQueued = false;
				if (this != null)
				{
					Sync();
				}
			});
		}

		private int Width => hullRight - hullLeft + 1;
		private int Floor0 => boxOffset.y + 1;
		private int Ceil0 => boxOffset.y + boxSize.y - 2;

		/// <summary>The modules below and above the habitat, nearest first. Null if the craft has no habitat.</summary>
		private bool Stack(out List<RocketModuleCluster> below, out List<RocketModuleCluster> above)
		{
			below = new List<RocketModuleCluster>();
			above = new List<RocketModuleCluster>();
			CraftModuleInterface craft = GetComponent<CraftModuleInterface>();
			if (craft == null)
			{
				return false;
			}
			var modules = new List<RocketModuleCluster>();
			foreach (Ref<RocketModuleCluster> r in craft.ClusterModules)
			{
				RocketModuleCluster m = r?.Get();
				if (m != null)
				{
					modules.Add(m);
				}
			}
			modules.Sort((a, b) => a.transform.position.y.CompareTo(b.transform.position.y));
			int hab = modules.FindIndex(m => m.GetComponent<PassengerRocketModule>() != null);
			if (hab < 0)
			{
				return false;
			}
			for (int i = hab - 1; i >= 0; i--)
			{
				below.Add(modules[i]);
			}
			for (int i = hab + 1; i < modules.Count; i++)
			{
				above.Add(modules[i]);
			}
			return true;
		}

		/// <summary>One deck the stack asks for, or that stands.</summary>
		private struct Slot
		{
			public KPrefabID Module;
			public string Prefab;
			public int Side;
			public int Bottom;
			public int Rooms;
			public bool First;

			public int Rows => RocketInteriors.DeckRows(Rooms, First);
			public int Top => Bottom + Rows - 1;
		}

		private List<Slot> Wanted(List<RocketModuleCluster> modules, int side)
		{
			var slots = new List<Slot>();
			int edge = side < 0 ? habBottom - 1 : habTop + 1;
			foreach (RocketModuleCluster m in modules)
			{
				KPrefabID id = m.GetComponent<KPrefabID>();
				DeckSpec spec = RocketInteriors.SpecFor(id.PrefabTag.Name);
				if (spec == null)
				{
					// An unregistered module is SEALED and so is everything beyond it: a deck past it
					// would have no way in.
					break;
				}
				bool first = slots.Count == 0;
				int rows = RocketInteriors.DeckRows(spec.RoomRows, first);
				int bottom = side < 0 ? edge - rows + 1 : edge;
				if (bottom < Floor0 || bottom + rows - 1 > Ceil0)
				{
					break;
				}
				slots.Add(new Slot { Module = id, Prefab = id.PrefabTag.Name, Side = side, Bottom = bottom, Rooms = spec.RoomRows, First = first });
				edge = side < 0 ? bottom - 1 : bottom + rows;
			}
			return slots;
		}

		private List<Slot> Standing()
		{
			var slots = new List<Slot>();
			for (int i = 0; i < deckPrefabs.Count; i++)
			{
				int side = deckSides[i];
				int bottom = deckBottoms[i];
				int rooms = deckRooms[i];
				// The first deck on a side is the one against the habitat, airlock included.
				bool first = side < 0
					? bottom + RocketInteriors.DeckRows(rooms, true) - 1 == habBottom - 1
					: bottom == habTop + 1;
				slots.Add(new Slot
				{
					Module = deckModules[i]?.Get(),
					Prefab = deckPrefabs[i],
					Side = side,
					Bottom = bottom,
					Rooms = rooms,
					First = first,
				});
			}
			return slots;
		}

		private static bool Same(Slot a, Slot b)
		{
			return a.Module != null && a.Module == b.Module && a.Side == b.Side && a.Bottom == b.Bottom && a.Rooms == b.Rooms && a.First == b.First;
		}

		internal void Sync()
		{
			if (!Initialised || working || !Stack(out var below, out var above))
			{
				return;
			}
			var wanted = Wanted(below, -1);
			wanted.AddRange(Wanted(above, +1));
			var standing = Standing();

			var keep = new List<Slot>();
			var clear = new List<Slot>();
			foreach (Slot s in standing)
			{
				if (wanted.Exists(w => Same(w, s)))
				{
					keep.Add(s);
				}
				else if (Contents(s) != null)
				{
					// The gates refuse an edit that would get here (deck edit rule); a module destroyed some other
					// way leaves its deck standing as it is rather than lose what is in it.
					FrameworkLog.Warn("RocketInteriors: world " + worldId + " deck of " + s.Prefab + " at row " + s.Bottom
						+ " has contents (" + Contents(s) + "); left standing, no deck beyond it.");
					keep.Add(s);
				}
				else
				{
					clear.Add(s);
				}
			}
			var stamp = new List<Slot>();
			foreach (Slot w in wanted)
			{
				if (keep.Exists(k => Same(k, w)))
				{
					continue;
				}
				// A kept orphan deck occupies rows a new deck would need: nothing beyond it on that side.
				if (keep.Exists(k => k.Side == w.Side && k.Bottom <= w.Top && w.Bottom <= k.Top))
				{
					continue;
				}
				stamp.Add(w);
			}
			var finalSlots = new List<Slot>(keep);
			finalSlots.AddRange(stamp);
			List<int> caps = CapRowsFor(finalSlots);
			bool capsChanged = caps.Count != capRows.Count || !caps.TrueForAll(capRows.Contains);
			if (clear.Count == 0 && stamp.Count == 0 && !capsChanged)
			{
				return;
			}

			working = true;
			var doomed = new HashSet<GameObject>();
			foreach (Slot s in clear)
			{
				CollectFixtures(s.Bottom, s.Top, doomed);
			}
			foreach (int row in capRows)
			{
				if (!caps.Contains(row))
				{
					CollectCap(row, doomed);
				}
			}
			foreach (GameObject go in doomed)
			{
				Util.KDestroyGameObject(go);
			}
			List<int> newCaps = caps.FindAll(r => !capRows.Contains(r));
			Record(finalSlots, caps);
			FrameworkLog.Info("RocketInteriors: world " + worldId + " sync: cleared " + clear.Count + ", stamping "
				+ stamp.Count + ", kept " + keep.Count + ", caps " + string.Join(",", caps));

			// Destroyed buildings leave the grid at the end of the frame; stamp into the cells next frame.
			GameScheduler.Instance.ScheduleNextFrame("RocketInteriors.Stamp", _ =>
			{
				if (this == null)
				{
					return;
				}
				foreach (int row in newCaps)
				{
					StampCap(row);
				}
				int pending = stamp.Count;
				if (pending == 0)
				{
					Finish();
					return;
				}
				foreach (Slot s in stamp)
				{
					Slot slot = s;
					DeckSpec spec = RocketInteriors.SpecFor(slot.Prefab);
					TemplateContainer t = RocketInteriors.DeckTemplate(spec, slot.Side, Width, hatchX - hullLeft, slot.First);
					TemplateLoader.Stamp(t, new Vector2(hullLeft, slot.Bottom), () =>
					{
						RocketInteriors.RaiseStamped(Info(slot, spec));
						if (--pending == 0)
						{
							Finish();
						}
					});
				}
			});
		}

		private void Finish()
		{
			working = false;
			WorldContainer world = ClusterManager.Instance.GetWorld(worldId);
			if (world != null)
			{
				InteriorZone.Rebuild(world, Hull());
			}
			// Another change may have arrived while this one was stamping.
			QueueSync();
		}

		/// <summary>The hull's outer cells: the habitat plus every standing deck.</summary>
		private RectInt Hull()
		{
			int lo = habBottom;
			int hi = habTop;
			foreach (Slot s in Standing())
			{
				lo = Math.Min(lo, s.Bottom);
				hi = Math.Max(hi, s.Top);
			}
			return new RectInt(hullLeft, lo, Width, hi - lo + 1);
		}

		/// <summary>The row beyond each side's outermost hatch, which a cap closes off.</summary>
		private List<int> CapRowsFor(List<Slot> slots)
		{
			int below = habBottom;
			int above = habTop;
			Slot? outerBelow = null;
			Slot? outerAbove = null;
			foreach (Slot s in slots)
			{
				if (s.Side < 0)
				{
					below = Math.Min(below, s.Bottom);
					outerBelow = below == s.Bottom ? s : outerBelow;
				}
				else
				{
					above = Math.Max(above, s.Top);
					outerAbove = above == s.Top ? s : outerAbove;
				}
			}
			// An outermost deck whose spec omits its far hatch (DeckSpec.Omit) has no hatch to cap.
			var caps = new List<int>();
			if (outerBelow == null || !FarHatchOmitted(outerBelow.Value))
			{
				caps.Add(below - 1);
			}
			if (outerAbove == null || !FarHatchOmitted(outerAbove.Value))
			{
				caps.Add(above + 1);
			}
			return caps;
		}

		private static bool FarHatchOmitted(Slot s)
		{
			DeckSpec spec = RocketInteriors.SpecFor(s.Prefab);
			if (spec == null)
			{
				return false;
			}
			int roomBottom = RocketInteriors.RoomBottomOf(s.Side, s.First);
			int far = s.Side < 0 ? 0 : roomBottom + spec.RoomRows;
			return spec.Omit.Contains(new Vector2I(0, far - roomBottom));
		}

		private void Record(List<Slot> slots, List<int> caps)
		{
			deckModules.Clear();
			deckPrefabs.Clear();
			deckSides.Clear();
			deckBottoms.Clear();
			deckRooms.Clear();
			foreach (Slot s in slots)
			{
				deckModules.Add(new Ref<KPrefabID>(s.Module));
				deckPrefabs.Add(s.Prefab);
				deckSides.Add(s.Side);
				deckBottoms.Add(s.Bottom);
				deckRooms.Add(s.Rooms);
			}
			capRows.Clear();
			capRows.AddRange(caps);
		}

		private DeckInfo Info(Slot s, DeckSpec spec)
		{
			int index = 0;
			foreach (Slot o in Standing())
			{
				if (o.Side == s.Side && (s.Side < 0 ? o.Bottom > s.Bottom : o.Bottom < s.Bottom))
				{
					index++;
				}
			}
			return new DeckInfo
			{
				Module = s.Module == null ? null : s.Module.GetComponent<RocketModuleCluster>(),
				PrefabId = s.Prefab,
				Kind = spec == null ? DeckKind.Room : spec.Kind,
				Side = s.Side,
				Index = index,
				Cells = new RectInt(hullLeft, s.Bottom, Width, s.Rows),
				RoomBottom = s.Bottom + RocketInteriors.RoomBottomOf(s.Side, s.First),
				RoomRows = s.Rooms,
				HatchX = hatchX,
				WorldId = worldId,
			};
		}

		internal List<DeckInfo> Decks()
		{
			var list = new List<DeckInfo>();
			foreach (Slot s in Standing())
			{
				list.Add(Info(s, RocketInteriors.SpecFor(s.Prefab)));
			}
			list.Sort((a, b) => a.Side != b.Side ? a.Side.CompareTo(b.Side) : a.Index.CompareTo(b.Index));
			return list;
		}

		// ---- contents --------------------------------------------------------------------

		internal string BlockReason(RocketModuleCluster module)
		{
			KPrefabID id = module.GetComponent<KPrefabID>();
			bool isHab = module.GetComponent<PassengerRocketModule>() != null;
			var standing = Standing();
			int side = 0;
			int bottom = 0;
			foreach (Slot s in standing)
			{
				if (s.Module == id)
				{
					side = s.Side;
					bottom = s.Bottom;
				}
			}
			if (!isHab && side == 0)
			{
				// A SEALED module has no deck, and every deck it could push lies nearer the habitat.
				return null;
			}
			foreach (Slot s in standing)
			{
				// The habitat moves every deck relative to itself; any other module moves its own deck and
				// those beyond it (conservative for an insert: scope section 10 D4).
				bool affected = isHab || s.Side == side && (side < 0 ? s.Bottom <= bottom : s.Bottom >= bottom);
				if (!affected)
				{
					continue;
				}
				string what = Contents(s);
				if (what != null)
				{
					return "Deck of " + s.Prefab + " has contents: " + what;
				}
			}
			return null;
		}

		/// <summary>The player's things in a deck's cells (buildings that are not deck fixtures, items, creatures), or null.</summary>
		private string Contents(Slot s)
		{
			int buildings = 0;
			int items = 0;
			int creatures = 0;
			var seen = new HashSet<GameObject>();
			for (int y = s.Bottom; y <= s.Top; y++)
			{
				for (int x = hullLeft; x <= hullRight; x++)
				{
					int cell = Grid.XYToCell(x, y);
					if (!Grid.IsValidCell(cell))
					{
						continue;
					}
					for (int layer = 0; layer < (int)ObjectLayer.NumLayers; layer++)
					{
						GameObject go = Grid.Objects[cell, layer];
						if (go == null || !seen.Add(go))
						{
							continue;
						}
						KPrefabID pid = go.GetComponent<KPrefabID>();
						if (go.GetComponent<Building>() != null)
						{
							if (pid != null && !RocketInteriors.IsFixture(pid.PrefabTag.Name))
							{
								buildings++;
							}
						}
						else if (go.GetComponent<Pickupable>() != null)
						{
							items++;
						}
					}
				}
			}
			foreach (Pickupable p in Components.Pickupables.Items)
			{
				if (p != null && !seen.Contains(p.gameObject) && p.GetComponent<MinionIdentity>() == null
					&& In(s, Grid.PosToCell(p)))
				{
					if (p.GetComponent<CreatureBrain>() != null)
					{
						creatures++;
					}
					else
					{
						items++;
					}
				}
			}
			foreach (MinionIdentity m in Components.LiveMinionIdentities.Items)
			{
				if (m != null && In(s, Grid.PosToCell(m)))
				{
					creatures++;
				}
			}
			if (buildings + items + creatures == 0)
			{
				return null;
			}
			return buildings + " building(s), " + items + " item(s), " + creatures + " creature(s)";
		}

		private bool In(Slot s, int cell)
		{
			if (!Grid.IsValidCell(cell))
			{
				return false;
			}
			Grid.CellToXY(cell, out int x, out int y);
			return x >= hullLeft && x <= hullRight && y >= s.Bottom && y <= s.Top;
		}

		private void CollectFixtures(int bottom, int top, HashSet<GameObject> into)
		{
			for (int y = bottom; y <= top; y++)
			{
				for (int x = hullLeft; x <= hullRight; x++)
				{
					int cell = Grid.XYToCell(x, y);
					for (int layer = 0; layer < (int)ObjectLayer.NumLayers; layer++)
					{
						GameObject go = Grid.Objects[cell, layer];
						KPrefabID pid = go == null ? null : go.GetComponent<KPrefabID>();
						if (pid != null && go.GetComponent<Building>() != null && RocketInteriors.IsFixture(pid.PrefabTag.Name))
						{
							into.Add(go);
						}
					}
				}
			}
		}

		private void CollectCap(int row, HashSet<GameObject> into)
		{
			GameObject go = Grid.Objects[Grid.XYToCell(hatchX, row), (int)ObjectLayer.FoundationTile];
			KPrefabID pid = go == null ? null : go.GetComponent<KPrefabID>();
			if (pid != null && pid.PrefabTag.Name == RocketInteriors.DeckTileId)
			{
				into.Add(go);
			}
		}

		private void StampCap(int row)
		{
			var buildings = new List<Prefab>
			{
				new Prefab(RocketInteriors.DeckTileId, Prefab.Type.Building, 0, 0, RocketInteriors.FixtureElement),
			};
			var t = new TemplateContainer();
			t.Init(new List<Cell>(), buildings, new List<Prefab>(), new List<Prefab>(), new List<Prefab>());
			t.name = "rocketinteriors::cap";
			t.info = new global::Info
			{
				size = new Vector2f(1, 1),
				min = new Vector2f(0, 0),
				area = 1,
				tags = new Tag[0],
				discover_tags = new Tag[0],
			};
			// ActiveStamp calls its callback unguarded.
			TemplateLoader.Stamp(t, new Vector2(hatchX, row), () => { });
		}
	}

	/// <summary>
	/// The interior's zone outline, redrawn when decks change. <c>PlaceInteriorTemplate</c> draws it once
	/// from the template's RocketWallTile ring and keeps it in the save's
	/// <c>clusterDetailSave.overworldCells</c>; this replaces that polygon with the hull's rectangle and
	/// re-marks the box's cells the same way. It sends zone messages only, no matter.
	/// </summary>
	public static class InteriorZone
	{
		/// <summary>
		/// Tells the simulation a cell's zone (14 = rocket interior, 255 = space), as
		/// WorldContainer.PlaceInteriorTemplate does. Set by OniFramework at load: this library never names the
		/// simulation. Unset, only the managed zone map and polygon change.
		/// </summary>
		public static Action<int, byte> SimZone;

		public static void Rebuild(WorldContainer world, RectInt hull)
		{
			if (world == null)
			{
				return;
			}
			WorldDetailSave.OverworldCell zone = Find(world);
			if (zone == null)
			{
				FrameworkLog.Warn("InteriorZone: no zone polygon for world " + world.id + "; left as it is.");
				return;
			}
			// Cell corners as PlaceInteriorTemplate's ring points: the low edge on the wall cells, the high
			// edge half a cell further out.
			var verts = new List<Vector2>
			{
				new Vector2(hull.xMin, hull.yMin),
				new Vector2(hull.xMax - 1 + 0.5f, hull.yMin),
				new Vector2(hull.xMax - 1 + 0.5f, hull.yMax - 1 + 0.5f),
				new Vector2(hull.xMin, hull.yMax - 1 + 0.5f),
			};
			zone.poly = new Polygon(verts);
			SubworldZoneRenderData render = World.Instance.zoneRenderData;
			for (int y = world.WorldOffset.y; y < world.WorldOffset.y + world.WorldSize.y; y++)
			{
				for (int x = world.WorldOffset.x; x < world.WorldOffset.x + world.WorldSize.x; x++)
				{
					int cell = Grid.XYToCell(x, y);
					bool inside = zone.poly.Contains(new Vector2(x, y));
					SimZone?.Invoke(cell, inside ? (byte)14 : byte.MaxValue);
					render.worldZoneTypes[cell] = inside ? ProcGen.SubWorld.ZoneType.RocketInterior : ProcGen.SubWorld.ZoneType.Space;
				}
			}
			render.GenerateTexture();
			FitView(world);
		}

		/// <summary>Cells of open space kept between the ship and the fog of war.</summary>
		public static int FogMargin = 2;

		/// <summary>
		/// Fits the fog of war and the camera's first view to the ship: the ship centred on screen, with
		/// <see cref="FogMargin"/> cells of empty space between the fog of war and the ship.
		/// The ship is every cell of the world's box holding a tile or a building, so a mod's exterior outside the hull
		/// counts once it stands; a mod that stamps such cells after the decks calls this again. Inside the ship's box
		/// grown by <see cref="FogMargin"/> the fog is lifted; outside it the fog is restored, and
		/// <c>Grid.PreventFogOfWarReveal</c> keeps a duplicant's sight from lifting it again (Grid.Reveal):
		/// vanilla's own reveal is a circle round the template and no fit to the ship. The
		/// world's first view is the ship's centre (UserNavigation.SetWorldCameraStartPosition, the call
		/// WorldContainer makes for a start world); without it a world opens on its box's middle
		/// (UserNavigation).
		/// </summary>
		public static void FitView(WorldContainer world)
		{
			if (world == null)
			{
				return;
			}
			int x0 = world.WorldOffset.x, y0 = world.WorldOffset.y;
			int x1 = x0 + world.WorldSize.x - 1, y1 = y0 + world.WorldSize.y - 1;
			int left = int.MaxValue, right = int.MinValue, bottom = int.MaxValue, top = int.MinValue;
			for (int y = y0; y <= y1; y++)
			{
				for (int x = x0; x <= x1; x++)
				{
					int cell = Grid.XYToCell(x, y);
					if (Grid.Objects[cell, (int)ObjectLayer.FoundationTile] != null || Grid.Objects[cell, (int)ObjectLayer.Building] != null)
					{
						left = Math.Min(left, x);
						right = Math.Max(right, x);
						bottom = Math.Min(bottom, y);
						top = Math.Max(top, y);
					}
				}
			}
			if (left > right)
			{
				FrameworkLog.Warn("InteriorZone: world " + world.id + " has no tile or building yet; fog left as it is.");
				return;
			}
			int m = FogMargin;
			int open = 0;
			for (int y = y0; y <= y1; y++)
			{
				for (int x = x0; x <= x1; x++)
				{
					int cell = Grid.XYToCell(x, y);
					bool inside = x >= left - m && x <= right + m && y >= bottom - m && y <= top + m;
					Grid.PreventFogOfWarReveal[cell] = !inside;
					if (inside)
					{
						Grid.Reveal(cell, byte.MaxValue, true);
						open++;
					}
					else
					{
						Grid.Visible[cell] = 0;
					}
				}
			}
			var centre = new Vector3((left + right + 1) / 2f, (bottom + top + 1) / 2f);
			UserNavigation nav = SaveGame.Instance == null ? null : SaveGame.Instance.GetComponent<UserNavigation>();
			nav?.SetWorldCameraStartPosition(world.id, centre);
			FrameworkLog.Info("InteriorZone: world " + world.id + " ship x " + left + ".." + right + " y " + bottom + ".." + top
				+ " in box x " + x0 + ".." + x1 + " y " + y0 + ".." + y1 + "; fog " + m + " out, " + open + " cells open; view centre "
				+ centre.x + "," + centre.y);
		}

		/// <summary>
		/// The world's own zone entry. The WorldContainer holds it right after creation; after a load only
		/// the save's list does, so it is found there as the rocket-interior entry inside this world's box.
		/// </summary>
		private static WorldDetailSave.OverworldCell Find(WorldContainer world)
		{
			var own = (WorldDetailSave.OverworldCell)AccessTools.Field(typeof(WorldContainer), "overworldCell").GetValue(world);
			if (own != null)
			{
				return own;
			}
			WorldDetailSave save = SaveLoader.Instance == null ? null : SaveLoader.Instance.clusterDetailSave;
			if (save == null)
			{
				return null;
			}
			var box = new Rect(world.WorldOffset.x, world.WorldOffset.y, world.WorldSize.x, world.WorldSize.y);
			foreach (WorldDetailSave.OverworldCell c in save.overworldCells)
			{
				if (c.zoneType == ProcGen.SubWorld.ZoneType.RocketInterior && c.poly != null && box.Contains(c.poly.Centroid()))
				{
					AccessTools.Field(typeof(WorldContainer), "overworldCell").SetValue(world, c);
					return c;
				}
			}
			return null;
		}
	}
}
