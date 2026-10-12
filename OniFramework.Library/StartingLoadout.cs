using System.Collections.Generic;
using ProcGen;
using TemplateClasses;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// One line in a planet's starting loadout: an entity the player wakes up owning.
	///
	/// <b>THE ID IS THE ONLY THING THAT HAS TO BE RIGHT.</b> Everything a row shows -- its name,
	/// its icon, how many there are and what is inside it -- is looked up from the game itself or
	/// counted out of the world's starting template. A loadout that names <c>RationBox</c> gets
	/// the Ration Box's own display name and art in whatever language the player runs, and its
	/// count is however many the template really places. The overrides below exist for the cases
	/// where the game's own wording is wrong for a planet ("Printing Pod" is not what a lander
	/// is), not as the normal way to fill a row in.
	/// </summary>
	public class LoadoutItem
	{
		/// <summary>
		/// The entity's prefab id, exactly as the starting template spells it. This is what the
		/// count is read against, so an id the template does not contain shows a row with no
		/// quantity rather than a wrong one.
		/// </summary>
		public string PrefabId;

		/// <summary>Shown instead of the entity's own name, when the game's wording is wrong here.</summary>
		public string Label;

		/// <summary>The row's tooltip. Empty means no tooltip rather than an empty one.</summary>
		public string Description;

		/// <summary>
		/// A quantity to state outright instead of counting the template. Use it only for
		/// something the template cannot express -- everything the template does place should be
		/// left at zero and counted, because a counted number cannot disagree with the game.
		/// </summary>
		public float Count;

		/// <summary>
		/// Whether this row expands to show what the template stores inside it. A supply crate
		/// wants this; a tank whose contents are its whole point does too. Set false for anything
		/// whose storage is an implementation detail.
		/// </summary>
		public bool ShowContents = true;

		/// <summary>
		/// Names ONE placement of this entity rather than all of them, by the coordinates the
		/// template gives it. Three supply crates are three <c>StorageLocker</c>s and differ only
		/// in where they stand and what is in them, so a row that wants to be "Electrical
		/// Supplies" rather than "Storage Locker x3" has to be able to say which crate it means.
		/// Set <see cref="AtLocation"/> to turn it on; without it the row speaks for every
		/// placement of the id.
		/// </summary>
		public bool AtLocation;

		/// <summary>The placement's column, when <see cref="AtLocation"/> is set.</summary>
		public int AtX;

		/// <summary>The placement's row, when <see cref="AtLocation"/> is set.</summary>
		public int AtY;

		/// <summary>
		/// Rows nested under this one that the template does not describe. They are listed after
		/// whatever the template's own storage contributes, so a declared child never displaces a
		/// real one.
		/// </summary>
		public List<LoadoutItem> Contents = new List<LoadoutItem>();
	}

	/// <summary>
	/// A titled group of loadout rows -- the lander, the capsule, the crates dropped beside it.
	/// Groups are what give a flat template a shape a player can read.
	/// </summary>
	public class LoadoutGroup
	{
		/// <summary>The group's heading.</summary>
		public string Title;

		/// <summary>
		/// An entity id whose art becomes the group's icon. Optional; a group with no icon shows
		/// its heading alone.
		/// </summary>
		public string IconPrefabId;

		/// <summary>Whether the group starts expanded. A long group can start closed.</summary>
		public bool StartExpanded = true;

		public List<LoadoutItem> Items = new List<LoadoutItem>();
	}

	/// <summary>
	/// What a planet gives the player to land with, as the CHOOSE A PLANET screen states it.
	///
	/// <b>THE GROUPS ARE DECLARED AND THE NUMBERS ARE COUNTED.</b> A starting base template is a
	/// flat list of cells, buildings and loose objects, in template order, with forty tiles in the
	/// middle of it; read out literally it tells a player nothing. So the planet declares the
	/// shape -- which groups exist, which entities belong in each, in what order -- and the panel
	/// fills in every quantity and every stored item by reading the template the world actually
	/// names. The wording is ours and the facts are the game's.
	///
	/// <b>THE FAILURE MODE THAT SHAPE HAS, AND WHAT IS DONE ABOUT IT.</b> A declared list is a
	/// promise the template has to keep: change the template, forget the loadout, and the panel
	/// quietly describes a start that no longer happens. Nothing on screen can show that, so the
	/// panel writes it to the log instead -- every entity the template places that no group
	/// claims, once per display, named. <see cref="Ignored"/> is what keeps that list readable.
	/// </summary>
	public class StartingLoadout
	{
		/// <summary>
		/// The loadout's own name, shown above the groups. One loadout per planet today; the field
		/// is here because the first thing a second one needs is a name to tell it apart.
		/// </summary>
		public string Name = "Standard";

		/// <summary>The panel's heading.</summary>
		public string Header = "Starting Loadout";

		public List<LoadoutGroup> Groups = new List<LoadoutGroup>();

		/// <summary>
		/// Entity ids that are deliberately not worth a row -- the floor tiles, the ladder, the
		/// wall the cabin is made of. They are left out of the drift report so that the report
		/// means something.
		/// </summary>
		public List<string> Ignored = new List<string>();

		/// <summary>
		/// The templates every quantity on the panel is counted out of. Empty means the world's
		/// own <c>startingBaseTemplate</c>, which is the right answer for a colony that starts
		/// where worldgen put it.
		///
		/// <b>A START CAN BE SPREAD ACROSS MORE THAN ONE TEMPLATE.</b> A colony that arrives in a
		/// ship has a base template holding the pad and whatever came down beside it, and a
		/// ROCKET INTERIOR template holding everything the crew actually owns -- and the interior
		/// is not reachable from the world file at all, because nothing but the module that
		/// carries it knows its name. Listing both here is what lets one panel state one landing.
		/// </summary>
		public List<string> Templates = new List<string>();
	}

	/// <summary>
	/// The planet-to-loadout map. Keyed by the world's <c>filePath</c> -- the same string a
	/// cluster's <c>worldPlacements</c> names, e.g. <c>worlds/Mars</c> -- because that is the one
	/// identity a world carries everywhere: in the cluster file, in <c>SettingsCache</c>, and on
	/// the <see cref="ProcGen.World"/> the destination panel hands back.
	/// </summary>
	public static class StartingLoadouts
	{
		private static readonly Dictionary<string, StartingLoadout> byWorld =
			new Dictionary<string, StartingLoadout>();

		/// <summary>
		/// Declares what a world starts the player with. Registering a world twice replaces the
		/// first loadout, which is what a mod reloading itself in a dev session needs.
		/// </summary>
		/// <param name="worldPath">The world's file path, e.g. <c>worlds/Mars</c>.</param>
		/// <returns>False, and logs, if the arguments are unusable.</returns>
		public static bool Register(string worldPath, StartingLoadout loadout)
		{
			if (string.IsNullOrEmpty(worldPath) || loadout == null)
			{
				FrameworkLog.Warn("StartingLoadouts.Register needs a world path and a loadout;"
					+ " got '" + (worldPath ?? "null") + "'. Ignored.");
				return false;
			}
			byWorld[worldPath] = loadout;
			return true;
		}

		/// <summary>The loadout declared for a world, or null if the world has none.</summary>
		public static StartingLoadout For(ProcGen.World world)
		{
			if (world == null || string.IsNullOrEmpty(world.filePath))
			{
				return null;
			}
			StartingLoadout loadout;
			return byWorld.TryGetValue(world.filePath, out loadout) ? loadout : null;
		}

		/// <summary>The loadout declared for a world path, or null.</summary>
		public static StartingLoadout For(string worldPath)
		{
			StartingLoadout loadout;
			return (worldPath != null && byWorld.TryGetValue(worldPath, out loadout))
				? loadout : null;
		}
	}

	/// <summary>
	/// One row, ready to draw: the text, the art and the children, with nothing left to look up.
	/// The resolver below produces these so that the panel does no game queries of its own and the
	/// resolution can be reasoned about (and logged) without a screen existing.
	/// </summary>
	internal class ResolvedRow
	{
		internal string Label;
		internal string Tooltip;
		internal string Amount;
		internal Sprite Icon;
		internal Color IconColor = Color.white;
		internal readonly List<ResolvedRow> Children = new List<ResolvedRow>();
	}

	internal class ResolvedGroup
	{
		internal string Title;
		internal Sprite Icon;
		internal bool StartExpanded = true;
		internal readonly List<ResolvedRow> Rows = new List<ResolvedRow>();
	}

	/// <summary>
	/// Turns a declared loadout plus a world's starting template into rows.
	///
	/// <b>WHY THE TEMPLATE IS READ AT DISPLAY TIME.</b> The template is a file the mod ships and
	/// the game caches; reading it when the panel draws means the panel describes the file that is
	/// on disk right now, which in a dev session is the file that was just edited. It also means a
	/// world with no template, or a template that fails to load, degrades to a panel with names
	/// and no numbers rather than to an exception on the new-game screen.
	/// </summary>
	internal static class StartingLoadoutResolver
	{
		/// <summary>
		/// Every placement of one entity id, in template order. Placements are kept apart rather
		/// than summed because a row is allowed to mean one of them.
		/// </summary>
		private class Tally
		{
			internal readonly List<Prefab> Placements = new List<Prefab>();
		}

		internal static List<ResolvedGroup> Resolve(StartingLoadout loadout, ProcGen.World world)
		{
			List<ResolvedGroup> groups = new List<ResolvedGroup>();
			if (loadout == null)
			{
				return groups;
			}

			Dictionary<string, Tally> tallies = ReadTemplates(loadout, world);
			HashSet<Prefab> claimed = new HashSet<Prefab>();

			for (int i = 0; i < loadout.Groups.Count; i++)
			{
				LoadoutGroup group = loadout.Groups[i];
				if (group == null)
				{
					continue;
				}
				ResolvedGroup resolved = new ResolvedGroup();
				resolved.Title = group.Title;
				resolved.StartExpanded = group.StartExpanded;
				resolved.Icon = IconFor(group.IconPrefabId);
				for (int j = 0; j < group.Items.Count; j++)
				{
					ResolvedRow row = ResolveItem(group.Items[j], tallies, claimed);
					if (row != null)
					{
						resolved.Rows.Add(row);
					}
				}
				groups.Add(resolved);
			}

			ReportDrift(loadout, world, tallies, claimed);
			return groups;
		}

		private static ResolvedRow ResolveItem(LoadoutItem item, Dictionary<string, Tally> tallies,
			HashSet<Prefab> claimed)
		{
			if (item == null)
			{
				return null;
			}
			List<Prefab> placements = Placements(item, tallies);
			for (int i = 0; i < placements.Count; i++)
			{
				claimed.Add(placements[i]);
			}

			ResolvedRow row = new ResolvedRow();
			row.Label = !string.IsNullOrEmpty(item.Label) ? item.Label : ProperName(item.PrefabId);
			row.Tooltip = item.Description;
			row.Icon = IconFor(item.PrefabId, ref row.IconColor);

			// A declared count wins, because it was declared for a reason. Otherwise the template
			// speaks: how many of this entity it places, or -- for a loose pile rather than a
			// building -- how much of it, which is where an ore drop keeps its mass.
			if (item.Count > 0f)
			{
				row.Amount = Quantity(item.Count, ore: false);
			}
			else if (placements.Count == 1 && placements[0].type == Prefab.Type.Ore)
			{
				row.Amount = Quantity(placements[0].units, ore: true);
			}
			else if (placements.Count > 1)
			{
				row.Amount = "x" + placements.Count;
			}

			if (item.ShowContents)
			{
				for (int i = 0; i < placements.Count; i++)
				{
					List<StorageItem> stored = placements[i].storage;
					if (stored == null)
					{
						continue;
					}
					for (int j = 0; j < stored.Count; j++)
					{
						if (stored[j] == null)
						{
							continue;
						}
						ResolvedRow child = new ResolvedRow();
						child.Label = StoredName(stored[j]);
						child.Amount = Quantity(stored[j].units, IsMaterial(stored[j]));
						child.Icon = StoredIcon(stored[j], ref child.IconColor);
						row.Children.Add(child);
					}
				}
			}
			for (int i = 0; i < item.Contents.Count; i++)
			{
				ResolvedRow child = ResolveItem(item.Contents[i], tallies, claimed);
				if (child != null)
				{
					row.Children.Add(child);
				}
			}
			return row;
		}

		/// <summary>
		/// The template placements one row speaks for: a single one when the row names
		/// coordinates, otherwise every placement of its id. An id the template does not contain
		/// resolves to nothing, which is what leaves a row with a name and no quantity rather
		/// than with a wrong one.
		/// </summary>
		private static List<Prefab> Placements(LoadoutItem item, Dictionary<string, Tally> tallies)
		{
			List<Prefab> found = new List<Prefab>();
			Tally tally;
			if (string.IsNullOrEmpty(item.PrefabId)
				|| !tallies.TryGetValue(item.PrefabId, out tally))
			{
				return found;
			}
			if (!item.AtLocation)
			{
				found.AddRange(tally.Placements);
				return found;
			}
			for (int i = 0; i < tally.Placements.Count; i++)
			{
				Prefab placement = tally.Placements[i];
				if (placement.location_x == item.AtX && placement.location_y == item.AtY)
				{
					found.Add(placement);
					return found;
				}
			}
			FrameworkLog.Warn("loadout: no '" + item.PrefabId + "' at (" + item.AtX + ", "
				+ item.AtY + ") in the starting template, so that row has no quantity and no"
				+ " contents. The template moved, or the loadout did.");
			return found;
		}

		/// <summary>
		/// Every entity the world's starting template places, by id.
		///
		/// <b>THE TEMPLATE CACHE HAS A PITFALL IN IT.</b> <c>TemplateCache.GetTemplate</c> logs a
		/// warning for a missing file and then dereferences the null it just warned about, so a
		/// mistyped path is an exception on the new-game screen rather than a message. It also
		/// needs its dictionary initialised, which happens on the way into a game and not
		/// necessarily before this screen. Both are checked here rather than hoped for.
		/// </summary>
		private static Dictionary<string, Tally> ReadTemplates(StartingLoadout loadout,
			ProcGen.World world)
		{
			Dictionary<string, Tally> tallies = new Dictionary<string, Tally>();
			List<string> paths = new List<string>();
			if (loadout != null && loadout.Templates != null && loadout.Templates.Count > 0)
			{
				paths.AddRange(loadout.Templates);
			}
			else if (world != null && !string.IsNullOrEmpty(world.startingBaseTemplate))
			{
				paths.Add(world.startingBaseTemplate);
			}
			if (paths.Count == 0)
			{
				return tallies;
			}
			if (!TemplateCache.Initted)
			{
				TemplateCache.Init();
			}
			string who = world == null ? "(no world)" : world.filePath;
			for (int i = 0; i < paths.Count; i++)
			{
				ReadOne(tallies, paths[i], who);
			}
			return tallies;
		}

		private static void ReadOne(Dictionary<string, Tally> tallies, string path, string who)
		{
			if (string.IsNullOrEmpty(path))
			{
				return;
			}
			if (!TemplateCache.TemplateExists(path))
			{
				FrameworkLog.Warn("loadout: world '" + who + "' names template '" + path
					+ "', which no file source has. Rows from it will have no quantities.");
				return;
			}
			TemplateContainer template;
			try
			{
				template = TemplateCache.GetTemplate(path);
			}
			catch (System.Exception e)
			{
				FrameworkLog.Warn("loadout: could not read template '" + path + "' ("
					+ e.Message + ").");
				return;
			}
			if (template == null)
			{
				return;
			}
			Add(tallies, template.buildings);
			Add(tallies, template.pickupables);
			Add(tallies, template.elementalOres);
			Add(tallies, template.otherEntities);
		}

		private static void Add(Dictionary<string, Tally> tallies, List<Prefab> prefabs)
		{
			if (prefabs == null)
			{
				return;
			}
			for (int i = 0; i < prefabs.Count; i++)
			{
				Prefab prefab = prefabs[i];
				if (prefab == null || string.IsNullOrEmpty(prefab.id))
				{
					continue;
				}
				Tally tally;
				if (!tallies.TryGetValue(prefab.id, out tally))
				{
					tally = new Tally();
					tallies[prefab.id] = tally;
				}
				tally.Placements.Add(prefab);
			}
		}

		/// <summary>
		/// Names everything the template places that no group claimed. This is the only way the
		/// drift a declared list is prone to can be seen at all, so it is written whether or not
		/// anyone is looking.
		/// </summary>
		private static void ReportDrift(StartingLoadout loadout, ProcGen.World world,
			Dictionary<string, Tally> tallies, HashSet<Prefab> claimed)
		{
			List<string> missing = new List<string>();
			foreach (KeyValuePair<string, Tally> pair in tallies)
			{
				if (loadout.Ignored.Contains(pair.Key))
				{
					continue;
				}
				int unclaimed = 0;
				for (int i = 0; i < pair.Value.Placements.Count; i++)
				{
					if (!claimed.Contains(pair.Value.Placements[i]))
					{
						unclaimed++;
					}
				}
				if (unclaimed > 0)
				{
					missing.Add(pair.Key + " x" + unclaimed);
				}
			}
			if (missing.Count == 0)
			{
				return;
			}
			missing.Sort();
			FrameworkLog.Info("loadout: '" + (world != null ? world.filePath : "?") + "' places "
				+ missing.Count + " entities its loadout does not list, so the panel is not"
				+ " describing all of the start: " + string.Join(", ", missing.ToArray())
				+ ". Add them to a group, or to the loadout's Ignored list.");
		}

		// ------------------------------------------------------------------------ names and art

		private static string ProperName(string prefabId)
		{
			if (string.IsNullOrEmpty(prefabId))
			{
				return "";
			}
			string name = TagManager.GetProperName(new Tag(prefabId), stripLink: true);
			return string.IsNullOrEmpty(name) ? prefabId : name;
		}

		private static Sprite IconFor(string prefabId)
		{
			Color ignored = Color.white;
			return IconFor(prefabId, ref ignored);
		}

		/// <summary>
		/// An entity's UI art, by the same route the game's own tooltips take.
		/// <c>Assets.TryGetPrefab</c> rather than <c>GetPrefab</c>: the latter logs a warning for
		/// every miss, and a loadout naming something a mod did not register would fill the log
		/// with them.
		/// </summary>
		private static Sprite IconFor(string prefabId, ref Color color)
		{
			if (string.IsNullOrEmpty(prefabId))
			{
				return null;
			}
			object subject = Assets.TryGetPrefab(new Tag(prefabId));
			if (subject == null)
			{
				// A loose ore drop names an element rather than a prefab, and elements have their
				// own art route. This is the second lookup rather than the first because most ids
				// in a template are entities, and an element named like one should still get the
				// entity's icon.
				subject = ElementLoader.FindElementByName(prefabId);
			}
			if (subject == null)
			{
				return null;
			}
			try
			{
				Tuple<Sprite, Color> art = Def.GetUISprite(subject);
				if (art != null)
				{
					color = art.second;
					return art.first;
				}
			}
			catch (System.Exception e)
			{
				FrameworkLog.Warn("loadout: no UI art for '" + prefabId + "' (" + e.Message + ").");
			}
			return null;
		}

		/// <summary>
		/// Whether a stored entry is a quantity of a material rather than a count of objects.
		///
		/// <c>isOre</c> is one way a template says so, but not the only one: the same element can
		/// be stored through the ordinary prefab route, where the flag is absent and
		/// <c>units</c> is still a mass in kilograms. An id that names an element settles it
		/// either way.
		/// </summary>
		private static bool IsMaterial(StorageItem stored)
		{
			return stored.isOre || ElementLoader.FindElementByName(stored.id) != null;
		}

		private static string StoredName(StorageItem stored)
		{
			if (IsMaterial(stored))
			{
				Element element = ElementLoader.FindElementByHash(stored.element);
				if (element != null)
				{
					return element.name;
				}
			}
			return ProperName(stored.id);
		}

		private static Sprite StoredIcon(StorageItem stored, ref Color color)
		{
			if (IsMaterial(stored))
			{
				Element element = ElementLoader.FindElementByHash(stored.element);
				if (element != null)
				{
					try
					{
						Tuple<Sprite, Color> art = Def.GetUISprite(element);
						if (art != null)
						{
							color = art.second;
							return art.first;
						}
					}
					catch (System.Exception)
					{
						return null;
					}
				}
				return null;
			}
			return IconFor(stored.id, ref color);
		}

		/// <summary>
		/// How much of something there is.
		///
		/// <b>THE UNIT DEPENDS ON WHAT THE TEMPLATE MEANT, AND THE TEMPLATE SAYS SO.</b>
		/// <c>TemplateLoader</c> spawns an ore entry through <c>SpawnResource(..., units, ...)</c>,
		/// where the argument is a mass in kilograms, and everything else by setting
		/// <c>PrimaryElement.Units</c>, which is a count. So <c>isOre</c> decides the suffix, and
		/// neither case is a guess.
		/// </summary>
		private static string Quantity(float units, bool ore)
		{
			if (units <= 0f)
			{
				return "";
			}
			if (ore)
			{
				return GameUtil.GetFormattedMass(units);
			}
			return "x" + units.ToString((units < 10f && units != Mathf.Floor(units)) ? "0.0" : "0");
		}
	}
}
