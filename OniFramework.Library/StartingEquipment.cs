using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// What the colonists of a world are already wearing when they arrive.
	///
	/// <b>WHY THIS IS NOT A TEMPLATE ENTRY.</b> A starting base template can place a suit on the
	/// floor or inside a dock, but it cannot put one ON anybody: equipping runs through an
	/// assignable slot on a duplicant that does not exist until the new-base screen spawns them.
	/// So a world that means "you land in a suit" rather than "there are suits here" has to say so
	/// after the fact, which is what this does.
	///
	/// <b>WHERE IT HOOKS, AND WHY THERE.</b> <c>NewBaseScreen.SpawnMinions</c> is the one place in
	/// the game where the starting duplicants come into existence, and it activates each of them
	/// before it returns. A postfix therefore runs with every colonist spawned, awake, and
	/// standing where the base template put them -- the earliest moment an equip can succeed and
	/// the last one before the player sees them.
	///
	/// <b>A SUIT ARRIVES FULL.</b> <c>SuitTank.amount</c> is a serialised field that the tank
	/// turns into a gas chunk in its own storage on spawn, so it has to be set BEFORE the object
	/// is activated. A suit equipped straight off the prefab is an empty suit, and an empty suit
	/// is a duplicant holding their breath.
	/// </summary>
	public static class StartingEquipment
	{
		private static readonly Dictionary<string, List<string>> byWorld =
			new Dictionary<string, List<string>>();
		private static bool installed;

		/// <summary>
		/// Declares what every colonist landing on a world is wearing. Registering a world twice
		/// replaces the first list.
		/// </summary>
		/// <param name="worldPath">The world's file path, e.g. <c>worlds/Mars</c>.</param>
		/// <param name="prefabIds">Equippable prefab ids, e.g. <c>Atmo_Suit</c>.</param>
		/// <returns>False, and logs, if the arguments are unusable.</returns>
		public static bool Register(string worldPath, params string[] prefabIds)
		{
			if (string.IsNullOrEmpty(worldPath) || prefabIds == null || prefabIds.Length == 0)
			{
				FrameworkLog.Warn("StartingEquipment.Register needs a world path and at least one"
					+ " prefab id. Ignored.");
				return false;
			}
			byWorld[worldPath] = new List<string>(prefabIds);
			return true;
		}

		/// <summary>Patches the new-base screen. Idempotent.</summary>
		public static void Install(Harmony harmony)
		{
			if (installed || harmony == null)
			{
				return;
			}
			installed = true;
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(NewBaseScreen), "SpawnMinions", null,
				PatchKind.Postfix, typeof(StartingEquipment), "SpawnPostfix");
		}

		/// <summary>
		/// Dresses the colonists a frame after they are made.
		///
		/// <b>THEY ARE NOT IN THE REGISTRY YET WHEN THIS RETURNS.</b> <c>SpawnMinions</c>
		/// activates each duplicant, but a KMonoBehaviour's <c>OnSpawn</c> is deferred, and
		/// <c>Components.LiveMinionIdentities</c> is filled there. A postfix that reads the
		/// registry immediately finds it empty and dresses nobody -- which is exactly what the
		/// first version of this did, and it said so in the log rather than failing.
		/// </summary>
		/// <summary>
		/// What the <c>SpawnMinions</c> postfix does, for an arrival that spawns its colonists
		/// without it (<see cref="LandedRockets"/>, a craft with no printing pod). Only once installed.
		/// </summary>
		internal static void AfterSpawnMinions()
		{
			if (installed)
			{
				SpawnPostfix();
			}
		}

		private static void SpawnPostfix()
		{
			if (GameScheduler.Instance == null)
			{
				Dress(Attempts);
				return;
			}
			GameScheduler.Instance.ScheduleNextFrame("StartingEquipment", delegate { Dress(0); });
		}

		/// <summary>
		/// How many frames to keep looking for the colonists before giving up. ONE frame was
		/// enough when they appeared at the start world's own printing pod; it is not enough when
		/// the pod is inside a landed craft, because the interior world is stamped across several
		/// frames and the colonists' own deferred OnSpawn lands somewhere in the middle of that.
		/// Waiting on the condition rather than on a frame count is the point -- the count is
		/// only here so a world that never spawns anybody says so instead of retrying forever.
		/// </summary>
		private const int Attempts = 240;

		private static void Dress(int attempt)
		{
			if (ClusterManager.Instance == null)
			{
				return;
			}
			WorldContainer start = ClusterManager.Instance.GetStartWorld();
			if (start == null)
			{
				return;
			}
			List<string> outfit;
			if (!byWorld.TryGetValue(start.worldName, out outfit))
			{
				// Nothing is worn here, but the base template's containers still want filling.
				StartingStores.Apply(start);
				return;
			}

			// THEY ARE NOT NECESSARILY HERE YET. Retry rather than report zero: a colonist
			// reaches Components.LiveMinionIdentities in a deferred OnSpawn, and how many frames
			// that takes depends on what else is being stamped at the time.
			int waiting = 0;
			foreach (MinionIdentity candidate in Components.LiveMinionIdentities.Items)
			{
				if (candidate != null && BelongsTo(candidate, start))
				{
					waiting++;
				}
			}
			if (waiting == 0 && attempt < Attempts && GameScheduler.Instance != null)
			{
				int next = attempt + 1;
				GameScheduler.Instance.ScheduleNextFrame("StartingEquipment",
					delegate { Dress(next); });
				return;
			}

			int dressed = 0;
			foreach (MinionIdentity minion in Components.LiveMinionIdentities.Items)
			{
				if (minion == null || !BelongsTo(minion, start))
				{
					continue;
				}
				for (int i = 0; i < outfit.Count; i++)
				{
					if (Wear(minion, outfit[i]))
					{
						dressed++;
					}
				}
			}
			FrameworkLog.Info("starting equipment: dressed " + dressed + " colonist slot(s) on '"
				+ start.worldName + "' after " + attempt + " frame(s) of waiting ("
				+ Components.LiveMinionIdentities.Count + " live colonist(s) in the world).");
			StartingStores.Apply(start);
		}

		/// <summary>
		/// Whether a colonist counts as having landed on this world.
		///
		/// <b>IT IS NOT ENOUGH TO COMPARE WORLD IDS.</b> A world can start with a landed craft
		/// (see <see cref="LandedRockets"/>), and its colonists then wake up inside the craft --
		/// which is a world of its own, allocated out of the cluster grid at runtime. A strict
		/// id comparison dresses nobody there, silently, and the only sign is a log line saying
		/// zero. A rocket interior's <c>ParentWorldId</c> is the world its door opens onto, so
		/// that is the relationship to ask about.
		/// </summary>
		private static bool BelongsTo(MinionIdentity minion, WorldContainer start)
		{
			int worldId = minion.GetMyWorldId();
			if (worldId == start.id)
			{
				return true;
			}
			if (ClusterManager.Instance == null)
			{
				return false;
			}
			WorldContainer world = ClusterManager.Instance.GetWorld(worldId);
			return world != null && world.IsModuleInterior && world.ParentWorldId == start.id;
		}

		/// <summary>
		/// Puts one item on one colonist, by the same three steps Klei's own suit dock takes:
		/// assign the equippable to the duplicant's identity, cancel the fetch chore the item
		/// creates for itself, then equip it. Doing only the last of those leaves an item that is
		/// worn but unowned, which the game will send somebody to collect.
		///
		/// Public for anything that dresses a duplicant outside the new-base screen --
		/// a rig that spawns its own crew through <c>MinionStartingStats.Deliver</c>, say. A tank
		/// arrives FULL (see the class summary), which is the half a hand-rolled equip gets wrong.
		/// </summary>
		/// <param name="minion">The duplicant to dress. Must already be spawned.</param>
		/// <param name="prefabId">An equippable prefab id, e.g. <c>Oxygen_Mask</c>.</param>
		/// <returns>False, and logs, if the prefab is missing or not equippable.</returns>
		public static bool Wear(MinionIdentity minion, string prefabId)
		{
			GameObject prefab = Assets.TryGetPrefab(new Tag(prefabId));
			if (prefab == null)
			{
				FrameworkLog.Warn("starting equipment: no prefab '" + prefabId + "', so nobody is"
					+ " wearing one.");
				return false;
			}
			Equipment equipment = minion.GetEquipment();
			if (equipment == null)
			{
				return false;
			}

			GameObject item = Util.KInstantiate(prefab);
			item.name = prefab.name;

			// Before activation, on purpose: the tanks turn these into stored gas in their own
			// OnSpawn and zero the field on the way through.
			SuitTank air = item.GetComponent<SuitTank>();
			if (air != null)
			{
				air.amount = air.capacity;
			}
			JetSuitTank fuel = item.GetComponent<JetSuitTank>();
			if (fuel != null)
			{
				fuel.amount = JetSuitTank.FUEL_CAPACITY;
			}
			// A lead suit's reserve is a battery charge rather than a tank, and it is already
			// full on the prefab, so there is nothing to fill here.
			LeadSuitTank shielding = item.GetComponent<LeadSuitTank>();
			if (shielding != null)
			{
				shielding.batteryCharge = 1f;
			}

			item.transform.SetPosition(minion.transform.GetPosition());
			item.SetActive(value: true);

			// Spawn it now, in component order as Start would next frame (KMonoBehaviour.Spawn is a
			// no-op the second time). Equipping an item that has not spawned equips it TWICE: Equip
			// sets isEquipped, and Equippable.OnSpawn then sees it and equips again, so the
			// AttributeModifiers go on twice (Klei's Equipment.Equip). An Atmo Suit's -6 Athletics became
			// -12, which floored a walker's ladder speed at 0.30 (Mod 6 canary f).
			foreach (KMonoBehaviour component in item.GetComponents<KMonoBehaviour>())
			{
				component.Spawn();
			}

			Equippable equippable = item.GetComponent<Equippable>();
			if (equippable == null)
			{
				FrameworkLog.Warn("starting equipment: '" + prefabId + "' is not equippable, so it"
					+ " was left on the ground.");
				return false;
			}
			IAssignableIdentity identity = equipment.GetComponent<IAssignableIdentity>();
			if (identity == null)
			{
				return false;
			}
			equippable.Assign(identity);
			EquippableWorkable fetch = item.GetComponent<EquippableWorkable>();
			if (fetch != null)
			{
				fetch.CancelChore("StartingEquipment");
			}
			equipment.Equip(equippable);
			return true;
		}
	}
}
