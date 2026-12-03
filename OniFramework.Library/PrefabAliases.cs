using System;
using System.Collections.Generic;
using Database;
using HarmonyLib;
using TemplateClasses;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// A building prefab that is ANOTHER prefab under a new id: the same config, a different recipe. Mod 3's Lander Alloy
	/// copies are the first (Mod3LanderBattery is a Battery built only of the alloy), and
	/// Mod 6's welded hull and tank decks use the same shape.
	///
	/// WHY A REGISTRY. A copy carries the base's components, so almost everything works on it unchanged. What does not are
	/// the places that key on the exact prefab id string, and a copy misses every one of them (LANDER canary gate1
	/// 20261017-164255, archive d0ffe0cd):
	/// <list type="number">
	/// <item>TemplateLoader.PlaceUtilityConnection switches on the template's id ("Wire", "GasConduit", ...),
	/// so a stamped copy's wires and pipes are never joined.</item>
	/// <item><see cref="BuildingSettings"/> is keyed by prefab id, so a copy has none of its base's settings.</item>
	/// <item>ArtableStages.GetPrefabStages matches stage.prefabId, so a copied
	/// canvas or sculpture has nothing to paint.</item>
	/// <item>RoomConstraints.NO_BASIC_MESS_STATIONS tests PrefabID() == "DiningTable", so a
	/// copied table would pass a Great Hall's ban.</item>
	/// </list>
	/// One registry, read by those four sites, instead of one patch per copy and per mod. A copy should also carry its
	/// base's id as a KPrefabID tag, so any check written as HasTag(baseId) finds it without help from here.
	///
	/// KNOWN COSMETIC MISSES, not patched: skins (KleiInventoryScreen, KleiPermitDioramaVis, building
	/// facades by prefab) and LadderSoundEvent's plastic-ladder sound.
	///
	/// Wired by <see cref="Install"/> from the framework's own OnLoad, not attributed, so a consumer's
	/// Harmony.PatchAll(assembly) cannot sweep it up a second time.
	/// </summary>
	public static class PrefabAliases
	{
		private static readonly Dictionary<string, string> Bases = new Dictionary<string, string>();
		private static bool installed;

		/// <summary>
		/// Declares <paramref name="aliasId"/> a copy of <paramref name="baseId"/>. Registering an alias twice replaces
		/// its base; an alias of an alias resolves to the first base. False, with a warning, for an empty or self id.
		/// </summary>
		public static bool Register(string aliasId, string baseId)
		{
			if (string.IsNullOrEmpty(aliasId) || string.IsNullOrEmpty(baseId) || aliasId == baseId)
			{
				FrameworkLog.Warn("PrefabAliases.Register: alias and base ids are both required and must differ ("
					+ aliasId + " -> " + baseId + ")");
				return false;
			}
			if (Bases.TryGetValue(baseId, out string deeper))
			{
				baseId = deeper;
			}
			Bases[aliasId] = baseId;
			return true;
		}

		/// <summary>The base id <paramref name="aliasId"/> is a copy of, or false if it is no registered alias.</summary>
		public static bool TryGetBase(string aliasId, out string baseId)
		{
			baseId = null;
			return aliasId != null && Bases.TryGetValue(aliasId, out baseId);
		}

		internal static void Install(Harmony harmony)
		{
			if (installed)
			{
				return;
			}
			// First in, last out, so every other mod's patch on the call sees the base id too: Mod 5's own postfix
			// joins a stamped data cable only when bc.id is its cable's, and a restore that
			// ran before it would cut every join of a stamped copy's cable.
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(TemplateLoader), nameof(TemplateLoader.PlaceUtilityConnection), null,
				PatchKind.Prefix, typeof(PrefabAliases), nameof(PlaceUtilityConnectionPrefix), priority: Priority.First);
			PatchTable.Declare(harmony.Id, typeof(TemplateLoader), nameof(TemplateLoader.PlaceUtilityConnection), null,
				PatchKind.Postfix, typeof(PrefabAliases), nameof(PlaceUtilityConnectionPostfix), priority: Priority.Last);
			PatchTable.Declare(harmony.Id, typeof(ArtableStages), nameof(ArtableStages.GetPrefabStages), null,
				PatchKind.Postfix, typeof(PrefabAliases), nameof(GetPrefabStagesPostfix));
			PatchTable.Declare(harmony.Id, typeof(Db), nameof(Db.Initialize), null,
				PatchKind.Postfix, typeof(PrefabAliases), nameof(DbInitializePostfix));
			installed = true;
		}

		/// <summary>The setting functions <see cref="BuildingSettings"/> looks up: the alias's own, else its base's.</summary>
		internal static string BaseOrSelf(string prefabId)
		{
			return prefabId != null && Bases.TryGetValue(prefabId, out string b) ? b : prefabId;
		}

		// 1. The vanilla switch, and every other patch on the call, sees the base's id for the length of the call; the
		// shared template keeps the alias.
		private static void PlaceUtilityConnectionPrefix(Prefab bc, out string __state)
		{
			__state = null;
			if (bc != null && TryGetBase(bc.id, out string b))
			{
				__state = bc.id;
				bc.id = b;
			}
		}

		/// <summary>The handler type of <see cref="UtilityConnectionPlaced"/>.</summary>
		public delegate void UtilityConnectionHandler(GameObject spawned, Prefab bc, int rootCell);

		private static readonly HookList<UtilityConnectionHandler> utilityConnectionPlaced =
			new HookList<UtilityConnectionHandler>("PrefabAliases.UtilityConnectionPlaced", Install);

		/// <summary>
		/// After <c>TemplateLoader.PlaceUtilityConnection</c> has joined a stamped building's
		/// connections, with the spawned object, its template entry and the root cell. A copy's
		/// <c>bc.id</c> still reads as its base's here, so a handler that joins its own utility (the
		/// switch has no case for a modded one) tests one id for the base and every copy.
		/// </summary>
		public static event UtilityConnectionHandler UtilityConnectionPlaced
		{
			add { utilityConnectionPlaced.Add(value); }
			remove { utilityConnectionPlaced.Remove(value); }
		}

		private static void PlaceUtilityConnectionPostfix(GameObject spawned, Prefab bc, int root_cell, string __state)
		{
			foreach (UtilityConnectionHandler h in utilityConnectionPlaced.Handlers)
			{
				try
				{
					h(spawned, bc, root_cell);
				}
				catch (Exception e)
				{
					utilityConnectionPlaced.Fail(h, e);
				}
			}
			if (bc != null && __state != null)
			{
				bc.id = __state;
			}
		}

		// 3. A copy with no stages of its own paints from its base's.
		private static void GetPrefabStagesPostfix(ArtableStages __instance, Tag prefab_id, ref List<ArtableStage> __result)
		{
			if ((__result == null || __result.Count == 0) && TryGetBase(prefab_id.Name, out string b))
			{
				__result = __instance.GetPrefabStages(new Tag(b));
			}
		}

		// 4. The Great Hall's ban on basic tables counts their copies. The constraint is a static instance whose
		// delegate is read at each room check, so its criteria are replaced once, after the Db builds.
		private static void DbInitializePostfix()
		{
			RoomConstraints.Constraint ban = RoomConstraints.NO_BASIC_MESS_STATIONS;
			if (ban == null)
			{
				return;
			}
			ban.room_criteria = delegate(Room room)
			{
				foreach (KPrefabID building in room.buildings)
				{
					if (building != null && BaseOrSelf(building.PrefabID().Name) == "DiningTable")
					{
						return false;
					}
				}
				return true;
			};
		}
	}
}
