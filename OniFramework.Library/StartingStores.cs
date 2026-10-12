using System.Collections.Generic;
using ProcGen;
using TemplateClasses;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// Makes a starting base template's stored contents actually end up in the containers that
	/// declare them.
	///
	/// <b>THE VANILLA PATH LEAVES THEM AT THE WORLD ORIGIN.</b> Worldgen hands each template
	/// building to <c>TemplateLoader.PlaceBuilding</c> with a root cell of ZERO -- the building's
	/// own coordinates are already absolute by then, so the root is not needed and is not passed.
	/// The storage branch does not know that: it spawns each stored item with
	/// <c>Scenario.SpawnPrefab(root_cell, 0, 0, id)</c>, which is cell 0, the bottom-left corner
	/// of the world, and then tries to store it. On this world the result was five chunks of
	/// supplies sitting in the border rock at the origin and three empty crates, with no warning
	/// logged anywhere -- while the ration box beside them, holding a countable item rather than
	/// a material, filled correctly.
	///
	/// <b>SO THIS FINISHES THE JOB RATHER THAN REDOING IT.</b> It does not spawn a second set of
	/// supplies. A frame after the base appears it reads the same template the world named, finds
	/// each declared container, and for anything still missing it ADOPTS the orphan already
	/// standing at the origin, moving it into the container it was meant for. Only if no orphan
	/// is there does it spawn one. That keeps the template the single source of truth -- the same
	/// file the landing manifest reads -- and it leaves nothing stranded.
	///
	/// <b>FINDING THE CONTAINERS WITHOUT TRUSTING COORDINATES.</b> Template coordinates are
	/// relative to a position that worldgen chose and this framework then moved, so they cannot
	/// be turned into cells directly. Instead one building that appears exactly once in the
	/// template is used as an anchor: whatever cell it really landed in fixes the offset for
	/// every other building in the file. Three identical crates are then told apart the way the
	/// manifest tells them apart, by where they stand.
	/// </summary>
	public static class StartingStores
	{
		private static readonly HashSet<string> registered = new HashSet<string>();
		private static bool installed;

		/// <summary>
		/// Declares that this framework, not the template loader, fills the containers of a
		/// world's starting base.
		///
		/// <b>BOTH OF THEM DOING IT PUTS TWO OF EVERYTHING ON THE PLANET.</b> The loader spawns
		/// each declared item the moment the container is placed -- at the corner of the map,
		/// because the root cell it is handed is zero -- and whether that item ever reaches the
		/// container is not something this side can see or undo. So on a registered world the
		/// loader is told the containers are empty, and this fills them afterwards from the same
		/// template file. One spawn, one source of truth, nothing on the floor.
		/// </summary>
		public static bool Register(string worldPath)
		{
			if (string.IsNullOrEmpty(worldPath))
			{
				FrameworkLog.Warn("StartingStores.Register needs a world path. Ignored.");
				return false;
			}
			registered.Add(worldPath);
			return true;
		}

		/// <summary>Patches the template loader. Idempotent.</summary>
		public static void Install(HarmonyLib.Harmony harmony)
		{
			if (installed || harmony == null)
			{
				return;
			}
			installed = true;
			harmony.Patch(
				HarmonyLib.AccessTools.Method(typeof(TemplateLoader), "PlaceBuilding"),
				new HarmonyLib.HarmonyMethod(
					HarmonyLib.AccessTools.Method(typeof(StartingStores), "PlaceBuildingPrefix")));
		}

		/// <summary>
		/// Strips the declared contents off a container on its way to being placed, on a world
		/// that has said it will fill them itself. The Prefab here is worldgen's own deserialised
		/// copy, not the cached template, so the file this framework reads afterwards still has
		/// everything in it.
		/// </summary>
		private static void PlaceBuildingPrefix(Prefab prefab)
		{
			if (prefab == null || prefab.storage == null || prefab.storage.Count == 0
				|| registered.Count == 0 || ClusterManager.Instance == null)
			{
				return;
			}
			WorldContainer start = ClusterManager.Instance.GetStartWorld();
			if (start != null && registered.Contains(start.worldName))
			{
				prefab.storage = null;
			}
		}

		/// <summary>
		/// Fills the containers of the start world's base template. Safe to call more than once:
		/// a container that already holds something is left alone.
		/// </summary>
		internal static void Apply(WorldContainer world)
		{
			if (world == null || string.IsNullOrEmpty(world.worldName))
			{
				return;
			}
			ProcGen.World data = SettingsCache.worlds.GetWorldData(world.worldName);
			if (data == null || string.IsNullOrEmpty(data.startingBaseTemplate))
			{
				return;
			}
			TemplateContainer template = Read(data.startingBaseTemplate);
			if (template == null || template.buildings == null)
			{
				return;
			}

			Prefab anchor = FindAnchor(template);
			if (anchor == null)
			{
				FrameworkLog.Warn("starting stores: '" + data.startingBaseTemplate + "' has no"
					+ " building that appears exactly once, so its containers could not be located.");
				return;
			}
			int anchorCell = FindLiveCell(anchor.id, world.id);
			if (anchorCell < 0)
			{
				FrameworkLog.Warn("starting stores: no live '" + anchor.id + "' on world "
					+ world.id + ", so its containers could not be located.");
				return;
			}
			Grid.CellToXY(anchorCell, out int anchorX, out int anchorY);
			int offsetX = anchorX - anchor.location_x;
			int offsetY = anchorY - anchor.location_y;

			int filled = 0;
			List<int> cells = new List<int>();
			for (int i = 0; i < template.buildings.Count; i++)
			{
				Prefab building = template.buildings[i];
				if (building == null || building.storage == null || building.storage.Count == 0)
				{
					continue;
				}
				int cell = Grid.XYToCell(offsetX + building.location_x,
					offsetY + building.location_y);
				if (!Grid.IsValidCell(cell))
				{
					continue;
				}
				GameObject go = Grid.Objects[cell, (int)ObjectLayer.Building];
				Storage storage = (go != null) ? go.GetComponent<Storage>() : null;
				if (storage == null || storage.items.Count > 0)
				{
					continue;
				}
				cells.Add(cell);
				HashSet<Tag> delivered = new HashSet<Tag>();
				for (int j = 0; j < building.storage.Count; j++)
				{
					if (Deliver(storage, building.storage[j], cell))
					{
						filled++;
						delivered.Add(new Tag(building.storage[j].id));
					}
				}
				Accept(go, delivered);
			}
			if (filled > 0)
			{
				FrameworkLog.Info("starting stores: put " + filled + " item(s) into the base"
					+ " template's containers on '" + world.worldName + "'.");
			}

			// Delivering is not the same as still being there. Three seconds later the log says
			// what each container actually holds, because "it was in the bin when I put it there"
			// is exactly the claim that kept being true while the bins kept being empty.
			List<int> audit = new List<int>(cells);
			if (GameScheduler.Instance != null && audit.Count > 0)
			{
				GameScheduler.Instance.Schedule("StartingStoresAudit", 3f,
					delegate { Audit(audit); });
			}
		}

		/// <summary>
		/// Reports what the containers hold some time after they were filled.
		/// </summary>
		private static void Audit(List<int> cells)
		{
			for (int i = 0; i < cells.Count; i++)
			{
				int cell = cells[i];
				if (!Grid.IsValidCell(cell))
				{
					continue;
				}
				GameObject go = Grid.Objects[cell, (int)ObjectLayer.Building];
				Storage storage = (go != null) ? go.GetComponent<Storage>() : null;
				if (storage == null)
				{
					FrameworkLog.Warn("starting stores AUDIT: nothing with storage at cell " + cell
						+ " any more.");
					continue;
				}
				System.Text.StringBuilder held = new System.Text.StringBuilder();
				for (int j = 0; j < storage.items.Count; j++)
				{
					if (storage.items[j] == null)
					{
						continue;
					}
					if (held.Length > 0)
					{
						held.Append(", ");
					}
					held.Append(storage.items[j].name);
				}
				TreeFilterable filterable = go.GetComponent<TreeFilterable>();
				int accepted = (filterable != null && filterable.GetTags() != null)
					? filterable.GetTags().Count : -1;
				FrameworkLog.Info("starting stores AUDIT: cell " + cell + " holds "
					+ storage.items.Count + " item(s) [" + held.ToString() + "], accepted tags="
					+ accepted + ".");
			}
		}

		/// <summary>
		/// Tells a filterable container to keep what was just put in it.
		///
		/// <b>WITHOUT THIS THE DELIVERY UNDOES ITSELF.</b> A Storage Bin carries a
		/// <c>TreeFilterable</c>, and its accepted set is compared against each stored item's own
		/// PREFAB tag, not against storage categories. A bin placed by a template has an empty
		/// accepted set -- it is filled from whatever the bin already held when it spawned, and a
		/// template's contents arrive after that -- so the next time anything calls
		/// <c>UpdateFilters</c>, and discovering a new resource does, every item in it is
		/// dropped on the floor. That is why the crates on this world reported five deliveries
		/// and still stood empty.
		///
		/// Accepting exactly what the crate was packed with is also the right answer for a supply
		/// crate: the construction crate accepts construction materials.
		/// </summary>
		private static void Accept(GameObject container, HashSet<Tag> tags)
		{
			if (container == null || tags.Count == 0)
			{
				return;
			}
			TreeFilterable filterable = container.GetComponent<TreeFilterable>();
			if (filterable == null)
			{
				return;
			}
			HashSet<Tag> accepted = new HashSet<Tag>(tags);
			accepted.UnionWith(filterable.GetTags());
			filterable.UpdateFilters(accepted);
		}

		/// <summary>
		/// Moves one declared item into its container, preferring the one that already exists.
		/// </summary>
		private static bool Deliver(Storage storage, StorageItem item, int cell)
		{
			if (item == null || string.IsNullOrEmpty(item.id))
			{
				return false;
			}
			Tag tag = new Tag(item.id);
			GameObject go = Adopt(tag);
			if (go == null)
			{
				GameObject prefab = Assets.TryGetPrefab(tag);
				if (prefab == null)
				{
					FrameworkLog.Warn("starting stores: no prefab '" + item.id + "'; skipped.");
					return false;
				}
				go = Util.KInstantiate(prefab, Grid.CellToPosCBC(cell, Grid.SceneLayer.Ore));
				go.SetActive(value: true);
				PrimaryElement element = go.GetComponent<PrimaryElement>();
				if (element != null)
				{
					element.Units = item.units;
					if (item.temperature > 0f)
					{
						element.Temperature = item.temperature;
					}
				}
			}
			// Klei's own template path does this in two steps, and the second one is not
			// optional: Store puts the object in the container's list, and Pickupable.OnStore is
			// what tells the object itself -- and the world inventory and the scene partitioner
			// behind it -- that it is no longer lying loose in the world. Without it the item is
			// in the bin for exactly as long as it takes something to notice it should not be.
			// EVENTS ARE NOT BLOCKED, AND THAT IS THE WHOLE POINT OF THIS LINE. Klei's template
			// path blocks them because it stores into a building that has not woken up yet, so
			// the building reads its own storage when it initialises. This delivery happens a
			// frame later, after the bin has already decided it is empty -- so the bin has to be
			// TOLD. With events blocked the contents are really in there and the bin reports
			// nothing: no meter, no listing, an empty-looking crate holding four hundred
			// kilograms. That is exactly what it did.
			GameObject stored = storage.Store(go, hide_popups: true, block_events: false);
			if (stored != null)
			{
				Pickupable pickupable = stored.GetComponent<Pickupable>();
				if (pickupable != null)
				{
					pickupable.OnStore(storage);
				}
			}
			return true;
		}

		/// <summary>
		/// An item of this kind that worldgen stranded, if there is one.
		///
		/// <b>THIS IS A DUPLICATION GUARD, NOT AN OPTIMISATION.</b> Klei's template path has
		/// already spawned every declared item -- at cell 0, the corner of the map, because the
		/// root cell it was handed was zero -- and left it there. Spawning a second set puts twice
		/// the declared supplies on the planet: half in the crates and half in the border rock.
		/// This project has paid for that mistake once already, in a blueprint that applied its
		/// contents twice and doubled the matter in a pipe, and a duplicated seed looks exactly
		/// like a generous one.
		///
		/// The search is over the pickupable registry rather than the object layer at cell 0: an
		/// item standing inside solid rock is not necessarily registered on that layer, which is
		/// why the first version of this adopted nothing and spawned five duplicates instead.
		/// </summary>
		private static GameObject Adopt(Tag tag)
		{
			foreach (Pickupable pickupable in Components.Pickupables.Items)
			{
				if (pickupable == null || pickupable.storage != null)
				{
					continue;
				}
				KPrefabID id = pickupable.GetComponent<KPrefabID>();
				if (id == null || id.PrefabTag != tag)
				{
					continue;
				}
				if (Grid.PosToCell(pickupable.transform.GetPosition()) == 0)
				{
					return pickupable.gameObject;
				}
			}
			return null;
		}


		/// <summary>A building id that appears exactly once in the template.</summary>
		private static Prefab FindAnchor(TemplateContainer template)
		{
			Dictionary<string, int> counts = new Dictionary<string, int>();
			for (int i = 0; i < template.buildings.Count; i++)
			{
				Prefab building = template.buildings[i];
				if (building == null || string.IsNullOrEmpty(building.id))
				{
					continue;
				}
				int seen;
				counts[building.id] = counts.TryGetValue(building.id, out seen) ? seen + 1 : 1;
			}
			for (int i = 0; i < template.buildings.Count; i++)
			{
				Prefab building = template.buildings[i];
				if (building != null && !string.IsNullOrEmpty(building.id)
					&& counts[building.id] == 1)
				{
					return building;
				}
			}
			return null;
		}

		/// <summary>
		/// Where a template building of this id really ended up, among the buildings the template
		/// loader registered. <c>Components.TemplateBuildings</c> is exactly that list, which is
		/// why it is searched rather than the whole world.
		/// </summary>
		private static int FindLiveCell(string prefabId, int worldId)
		{
			Tag tag = new Tag(prefabId);
			for (int i = 0; i < Components.TemplateBuildings.Count; i++)
			{
				Building building = Components.TemplateBuildings[i];
				if (building == null)
				{
					continue;
				}
				KPrefabID id = building.GetComponent<KPrefabID>();
				if (id == null || id.PrefabTag != tag)
				{
					continue;
				}
				int cell = Grid.PosToCell(building.transform.GetPosition());
				if (Grid.IsValidCell(cell) && Grid.WorldIdx[cell] == worldId)
				{
					return cell;
				}
			}
			return -1;
		}

		private static TemplateContainer Read(string path)
		{
			if (!TemplateCache.Initted)
			{
				TemplateCache.Init();
			}
			if (!TemplateCache.TemplateExists(path))
			{
				return null;
			}
			try
			{
				return TemplateCache.GetTemplate(path);
			}
			catch (System.Exception e)
			{
				FrameworkLog.Warn("starting stores: could not read '" + path + "' (" + e.Message
					+ ").");
				return null;
			}
		}
	}
}
