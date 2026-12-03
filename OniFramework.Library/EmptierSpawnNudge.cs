using HarmonyLib;

namespace OniFramework
{
	/// <summary>
	/// A vanilla fix, on for every emptier: a bottle or canister emptier that SPAWNS already
	/// holding something starts emptying it, instead of waiting forever for a delivery.
	///
	/// Why vanilla stalls:
	/// <list type="number">
	/// <item><c>BottleEmptier.States</c> leaves
	/// <c>waitingfordelivery</c> for <c>emptying</c> ONLY on a <c>GameHashes.OnStorageChange</c>
	/// event with <c>ExactMassStored() &gt; 0</c>. Nothing checks the mass on entry.</item>
	/// <item>Its state machine sets no <c>serializable</c>, so it is
	/// <c>StateMachine.SerializeType.Never</c>: every spawn, loaded or new,
	/// restarts at <c>unoperational</c> and moves to <c>waitingfordelivery</c> on the Operational
	/// tag.</item>
	/// <item>Both ways an emptier can spawn full store with <c>block_events: true</c>, so the event
	/// never fires: a template stamp (<c>TemplateLoader</c>) and a save load
	/// (<c>Storage</c>, <c>is_deserializing: true</c>). <c>Storage.OnSpawn</c> raises
	/// nothing on the building either.</item>
	/// </list>
	/// Vanilla hides it while another canister of that gas or bottle of that liquid exists: the
	/// <c>waitingfordelivery</c> fetch chore brings one, and that store raises the event. A save
	/// with the last canister half-emptied, or a template-stamped emptier (Mod 3's lander cabin:
	/// 0.000 kg/s out with 200 kg in the emptier), stalls for
	/// good.
	///
	/// The fix raises vanilla's own event, once, on the frame after spawn (by then the Operational
	/// tag transition has run). It goes through the state machine's own transition and does not
	/// GoTo. In every other state the event is harmless: <c>unoperational</c> has no handler for it,
	/// and <c>emptying</c> only leaves when the mass is zero.
	///
	/// Wired by <see cref="Install"/> from the framework's own <c>OnLoad</c>, not attributed, so a
	/// consumer's <c>Harmony.PatchAll(assembly)</c> cannot sweep it up a second time.
	/// </summary>
	public static class EmptierSpawnNudge
	{
		private static bool installed;

		/// <summary>
		/// How many emptiers this game found holding something at spawn and nudged. A rig reads
		/// it to show that the fix ran, because a fix that never fires looks exactly like a fix that
		/// is not needed.
		/// </summary>
		public static int Nudged { get; private set; }

		internal static void Install(Harmony harmony)
		{
			if (installed)
			{
				return;
			}
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(BottleEmptier), "OnSpawn", null,
				PatchKind.Postfix, typeof(EmptierSpawnNudge), nameof(OnSpawnPostfix));
			installed = true;
		}

		private static void OnSpawnPostfix(BottleEmptier __instance)
		{
			if (GameScheduler.Instance == null)
			{
				return;
			}
			GameScheduler.Instance.ScheduleNextFrame("EmptierSpawnNudge", delegate
			{
				if (__instance == null)
				{
					return;
				}
				Storage storage = __instance.GetComponent<Storage>();
				if (storage == null || storage.MassStored() <= 0f || storage.items.Count == 0)
				{
					return;
				}
				Nudged++;
				storage.Trigger((int)GameHashes.OnStorageChange, storage.items[0]);
			});
		}
	}
}
