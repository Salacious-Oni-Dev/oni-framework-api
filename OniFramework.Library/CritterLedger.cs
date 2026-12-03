using System;
using System.Collections.Generic;
using HarmonyLib;
using Klei.AI;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// A BUILDING THAT HOLDS LIVE CRITTERS WITHOUT THEIR BRAINS.
	///
	/// Vanilla already stores a critter as an item: <c>Storage.Store</c> hides its anim and its
	/// <c>KSelectable</c> (<c>Storage.MakeItemInvisible</c>) and every amount, effect and monitor
	/// stays on the same GameObject. What vanilla never does is stop the BRAIN: a stored critter is
	/// still probed by <c>BrainScheduler</c> every round and still dirties its nav cell. This
	/// component stores critters the vanilla way, stops their brains, and does with public vanilla
	/// calls the three things a brain did for them, once every 4 s of sim time:
	///
	///   eat   <c>Stomach</c>'s diet from <see cref="Feed"/>, raised as vanilla's own
	///         <c>CaloriesConsumed</c> event, so calories and the stomach move exactly as after a meal
	///   poop  <c>CreatureCalorieMonitor.Instance.Poop</c> with <c>PoopData.storage</c> =
	///         <see cref="Output"/> (vanilla's <c>Stomach.PoopInStorage</c>)
	///   eggs  <c>FertilityMonitor.Instance.LayEgg</c> + <c>ShowEgg</c>, the egg stored in <see cref="Output"/>
	///
	/// Hunger, age, fertility, happiness and overcrowding are left to their vanilla monitors, which
	/// tick on the sim clock whether a brain runs or not. A stored critter stays in its room's
	/// creature list (it is still in the room), and the room counts <see cref="BackspaceCells"/>
	/// extra cells for overcrowding, by design.
	///
	/// A critter comes back out (<see cref="Release"/>) to be groomed: when a ranch station picks
	/// it, or, if none has, when it is due a grooming and a running station shares its room. It goes
	/// A released critter rests first, in the condo monitor's own post-visit state (<c>satisfied</c>),
	/// so it does not turn straight round: out for grooming, until it has the groomed effect; any
	/// other release, for <see cref="AwaySeconds"/> of sim time. Then it is sent to look for the
	/// Kennel again and goes
	/// back in on its own through the critter-condo behaviour every adult ranchable already has:
	/// the owner adds <c>CritterCondo.Def</c> with condo tag <c>CritterCondo</c>, and when a
	/// critter finishes its condo visit here it is stored (<see cref="Install"/>'s one patch).
	/// </summary>
	public class CritterLedger : KMonoBehaviour, ISim200ms, ISim4000ms
	{
		/// <summary>Tag on every critter a ledger holds.</summary>
		public static readonly Tag Held = TagManager.Create("OniFrameworkLedgerHeld");

		/// <summary>The critters. Its stored-item modifiers should hide (vanilla's default).</summary>
		public Storage Critters;

		/// <summary>Food the ledger feeds from. May be null: then nobody eats.</summary>
		public Storage Feed;

		/// <summary>Where poop and eggs go. Null puts them in <see cref="Critters"/>' storage.</summary>
		public Storage Output;

		/// <summary>How many critters fit.</summary>
		public int Capacity = 18;

		/// <summary>Cells the room counts for overcrowding on top of its own (D1 b).</summary>
		public int BackspaceCells;

		/// <summary>Who may go in, on top of the ledger's own rules (adult, alive, room for one).
		/// Null admits any critter.</summary>
		public Func<GameObject, bool> Admits;

		/// <summary>The most critters outside at once for grooming.</summary>
		public int MaxOutForGrooming = 2;

		/// <summary>The effect a ranch station's grooming gives (RanchStationConfig).</summary>
		public string GroomedEffect = "Ranched";

		/// <summary>Raised after a critter is stored and its brain stopped.</summary>
		public event Action<GameObject> OnStored;

		/// <summary>Raised after a critter is dropped at the door and its brain started.</summary>
		public event Action<GameObject, string> OnReleased;

		/// <summary>Counters a rig or a status panel can read.</summary>
		public int Meals, Poops, Eggs, GroomingTrips;

		private static readonly List<CritterLedger> all = new List<CritterLedger>();
		private readonly List<GameObject> pending = new List<GameObject>();
		private readonly List<GameObject> outForGrooming = new List<GameObject>();
		// Released and resting: when (GameClock time) to send it back to look for the Kennel.
		private readonly Dictionary<GameObject, float> away = new Dictionary<GameObject, float>();
		// Sim seconds a released critter (not out for grooming) stays out before it looks for the Kennel again.
		private const float AwaySeconds = 60f;
		private bool restop = true;

		/// <summary>Every live ledger.</summary>
		public static IReadOnlyList<CritterLedger> All
		{
			get { return all; }
		}

		/// <summary>The critters held now.</summary>
		public List<GameObject> HeldCritters
		{
			get
			{
				List<GameObject> held = new List<GameObject>();
				if (Critters != null)
				{
					foreach (GameObject go in Critters.items)
					{
						if (go != null && go.HasTag(Held))
						{
							held.Add(go);
						}
					}
				}
				return held;
			}
		}

		/// <summary>The critters held now, as a count.</summary>
		public int Count
		{
			get { return HeldCritters.Count; }
		}

		/// <summary>The cell critters come out at: the building's origin cell.</summary>
		public int DoorCell
		{
			get { return Grid.PosToCell(this); }
		}

		/// <summary>
		/// The one patch: a critter that reaches a ledger building's door on a condo visit goes in
		/// there, at the threshold, before vanilla's climb-into-the-condo anim can show it on the
		/// building's face. Call once from the consuming mod's OnLoad.
		/// </summary>
		public static void Install(Harmony harmony)
		{
			// SetFacing is the first Enter action of CritterCondoStates.interact, which then plays the
			// critter's cc_working anims on SceneLayer.BuildingUse (the climb).
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(CritterCondoStates), "SetFacing", null,
				PatchKind.Postfix, typeof(CritterLedger), nameof(AtCondoDoor));
			PatchTable.Declare(harmony.Id, typeof(OvercrowdingMonitor.Instance), nameof(OvercrowdingMonitor.Instance.RegionSize), null,
				PatchKind.Postfix, typeof(CritterLedger), nameof(AddBackspaceCells), methodType: MethodType.Getter);
		}

		/// <summary>Creature brains in the world, and how many of them run (for a before/after).</summary>
		public static void CountCreatureBrains(out int total, out int running)
		{
			total = 0;
			running = 0;
			foreach (Brain b in Components.Brains.Items)
			{
				if (b is CreatureBrain)
				{
					total++;
					if (b.IsRunning())
					{
						running++;
					}
				}
			}
		}

		/// <summary>Cells added to <paramref name="cavity"/> by the ledgers standing in it.</summary>
		public static int BackspaceCellsIn(CavityInfo cavity)
		{
			int extra = 0;
			if (cavity == null || Game.Instance == null || Game.Instance.roomProber == null)
			{
				return 0;
			}
			foreach (CritterLedger l in all)
			{
				if (l != null && l.BackspaceCells > 0 && Game.Instance.roomProber.GetCavityForCell(l.DoorCell) == cavity)
				{
					extra += l.BackspaceCells;
				}
			}
			return extra;
		}

		private static void AtCondoDoor(CritterCondoStates.Instance smi)
		{
			GameObject condo = smi.sm.targetCondo.Get(smi);
			CritterLedger ledger = condo != null ? condo.GetComponent<CritterLedger>() : null;
			if (ledger == null || ledger.pending.Contains(smi.gameObject))
			{
				return;
			}
			// Gone from view now, as Storage.MakeItemInvisible would; stored on the next Sim200ms,
			// not here, because this runs inside the state machine's Enter. A visitor the ledger
			// would not admit goes the same way and is turned away there: left visible, vanilla's
			// interact plays the climb on the building's face (seen as a hatch whose monitor still targeted
			// a Kennel that had since filled: CritterCondoInteractMontior never clears targetCondo
			// when no condo can be reserved).
			KAnimControllerBase anim = smi.gameObject.GetComponent<KAnimControllerBase>();
			if (anim != null)
			{
				anim.enabled = false;
			}
			ledger.pending.Add(smi.gameObject);
		}

		private static void AddBackspaceCells(OvercrowdingMonitor.Instance __instance, ref int __result)
		{
			if (all.Count > 0 && !__instance.IsFish && __instance.cavity != null)
			{
				__result += BackspaceCellsIn(__instance.cavity);
			}
		}

		protected override void OnSpawn()
		{
			base.OnSpawn();
			all.Add(this);
			if (Output == null)
			{
				Output = Critters;
			}
			restop = true;
		}

		protected override void OnCleanUp()
		{
			all.Remove(this);
			base.OnCleanUp();
		}

		/// <summary>True when <paramref name="critter"/> may go in now.</summary>
		public bool WouldAdmit(GameObject critter)
		{
			if (critter == null || Critters == null || critter.HasTag(Held) || critter.HasTag(GameTags.Dead)
				|| critter.HasTag(GameTags.Creatures.Bagged) || Count >= Capacity)
			{
				return false;
			}
			if (critter.GetComponent<CreatureBrain>() == null || critter.GetComponent<Pickupable>() == null)
			{
				return false;
			}
			// Sent out to be groomed and not groomed yet: stay out until it is.
			if (outForGrooming.Contains(critter) && !HasEffect(critter, GroomedEffect))
			{
				return false;
			}
			return Admits == null || Admits(critter);
		}

		/// <summary>Stores <paramref name="critter"/> and stops its brain. False when not admitted.</summary>
		public bool Store(GameObject critter)
		{
			if (!WouldAdmit(critter))
			{
				return false;
			}
			outForGrooming.Remove(critter);
			Critters.Store(critter, hide_popups: true);
			// Serialized, so a load knows which stored items are held critters (Sim200ms re-stops them).
			critter.GetComponent<KPrefabID>().AddTag(Held, serialize: true);
			Stop(critter);
			OnStored?.Invoke(critter);
			return true;
		}

		/// <summary>Drops <paramref name="critter"/> at the door and starts its brain.</summary>
		public void Release(GameObject critter, string why)
		{
			if (critter == null || !critter.HasTag(Held))
			{
				return;
			}
			Critters.Drop(critter);
			critter.RemoveTag(Held);
			critter.transform.SetPosition(Grid.CellToPosCBC(DoorCell, Grid.SceneLayer.Creatures));
			Brain brain = critter.GetComponent<Brain>();
			if (brain != null)
			{
				brain.Reset("CritterLedger.Release");
			}
			Rest(critter);
			OnReleased?.Invoke(critter, why);
		}

		// A critter stored at the door never finished its condo visit, so its monitor is still in
		// lookingForCondo and would walk straight back (0.1.3/0.1.4 KENNEL). Rest it in vanilla's
		// post-visit state instead; Sim4000ms sends it back once groomed or after AwaySeconds. Its
		// targetCondo is cleared: FindCondoTarget only ever sets it, so a stale one would send it
		// back to this building even while it accepts nobody.
		private void Rest(GameObject critter)
		{
			CritterCondoInteractMontior.Instance condo = critter.GetSMI<CritterCondoInteractMontior.Instance>();
			if (condo != null)
			{
				condo.targetCondo = null;
				condo.GoTo(condo.sm.satisfied);
				away[critter] = GameClock.Instance.GetTime() + AwaySeconds;
			}
		}

		/// <summary>Releases every critter held.</summary>
		public void ReleaseAll(string why)
		{
			foreach (GameObject go in HeldCritters)
			{
				Release(go, why);
			}
		}

		public void Sim200ms(float dt)
		{
			if (restop)
			{
				// A load starts every brain again in Brain.OnSpawn.
				restop = false;
				foreach (GameObject go in HeldCritters)
				{
					Stop(go);
				}
			}
			if (pending.Count == 0)
			{
				return;
			}
			foreach (GameObject go in pending.ToArray())
			{
				if (go == null)
				{
					continue;
				}
				// End the condo visit first: its root Exit unreserves the condo for the next critter,
				// and a hidden critter's anim queue would never finish it.
				go.GetComponent<ChoreDriver>()?.StopChore();
				if (!Store(go))
				{
					KAnimControllerBase anim = go.GetComponent<KAnimControllerBase>();
					if (anim != null)
					{
						anim.enabled = true;
					}
					// Turned away at the door: rest it as a released critter, else its monitor walks
					// it straight back to the same door.
					Rest(go);
				}
			}
			pending.Clear();
		}

		public void Sim4000ms(float dt)
		{
			outForGrooming.RemoveAll(go => go == null || go.HasTag(Held));
			SendBackRested();
			foreach (GameObject go in HeldCritters)
			{
				if (go.HasTag(GameTags.Dead) || go.HasTag(GameTags.Dying))
				{
					Release(go, "died");
					continue;
				}
				Brain brain = go.GetComponent<Brain>();
				if (brain != null && brain.IsRunning())
				{
					Stop(go);
				}
				Eat(go);
				PoopIfReady(go);
				LayEggIfReady(go);
				MaybeGroom(go);
			}
		}

		// The rest is over: groomed (out for grooming) or AwaySeconds gone (any other release).
		private void SendBackRested()
		{
			if (away.Count == 0)
			{
				return;
			}
			float now = GameClock.Instance.GetTime();
			foreach (KeyValuePair<GameObject, float> kv in new List<KeyValuePair<GameObject, float>>(away))
			{
				GameObject go = kv.Key;
				if (go == null || go.HasTag(Held) || go.HasTag(GameTags.Dead))
				{
					away.Remove(go);
					continue;
				}
				bool done = outForGrooming.Contains(go) ? HasEffect(go, GroomedEffect) : now >= kv.Value;
				if (!done)
				{
					continue;
				}
				away.Remove(go);
				CritterCondoInteractMontior.Instance condo = go.GetSMI<CritterCondoInteractMontior.Instance>();
				if (condo != null)
				{
					// satisfied's rest lives in this parameter; root goes back to satisfied while it is > 0.
					Traverse.Create(condo.sm).Field("remainingSecondsForEffect")
						.GetValue<StateMachine<CritterCondoInteractMontior, CritterCondoInteractMontior.Instance, IStateMachineTarget, CritterCondoInteractMontior.Def>.FloatParameter>()
						?.Set(0f, condo);
					condo.GoTo(condo.sm.lookingForCondo);
				}
			}
		}

		private static void Stop(GameObject critter)
		{
			Brain brain = critter.GetComponent<Brain>();
			if (brain != null)
			{
				brain.Stop("CritterLedger");
			}
			Navigator nav = critter.GetComponent<Navigator>();
			if (nav != null)
			{
				nav.Stop();
			}
		}

		private void Eat(GameObject critter)
		{
			CreatureCalorieMonitor.Instance cal = critter.GetSMI<CreatureCalorieMonitor.Instance>();
			if (Feed == null || cal == null || !cal.IsHungry() || cal.stomach == null || cal.stomach.diet == null)
			{
				return;
			}
			float want = cal.calories.GetMax() - cal.calories.value;
			foreach (GameObject food in Feed.items.ToArray())
			{
				if (food == null || want <= 0f)
				{
					continue;
				}
				Tag tag = food.PrefabID();
				Diet.Info info = cal.stomach.diet.GetDietInfo(tag);
				PrimaryElement pe = food.GetComponent<PrimaryElement>();
				if (info == null || pe == null || pe.Mass <= 0f)
				{
					continue;
				}
				float kg = Mathf.Min(pe.Mass, info.ConvertCaloriesToConsumptionMass(want));
				if (kg <= 0f)
				{
					continue;
				}
				Feed.ConsumeIgnoringDisease(tag, kg);
				float kcal = info.ConvertConsumptionMassToCalories(kg);
				critter.BoxingTrigger((int)GameHashes.CaloriesConsumed,
					new CreatureCalorieMonitor.CaloriesConsumedEvent { tag = tag, calories = kcal });
				want -= kcal;
				Meals++;
			}
		}

		private void PoopIfReady(GameObject critter)
		{
			CreatureCalorieMonitor.Instance cal = critter.GetSMI<CreatureCalorieMonitor.Instance>();
			if (cal == null || cal.stomach == null || !cal.stomach.IsReadyToPoop())
			{
				return;
			}
			cal.Poop(new PoopData(skipSpawningPoop: false, Output));
			Poops++;
		}

		private void LayEggIfReady(GameObject critter)
		{
			FertilityMonitor.Instance fert = critter.GetSMI<FertilityMonitor.Instance>();
			if (fert == null || !fert.IsReadyToLayEgg())
			{
				return;
			}
			fert.LayEgg();
			GameObject egg = Traverse.Create(fert).Field("egg").GetValue<GameObject>();
			fert.ShowEgg();
			if (egg != null)
			{
				Output.Store(egg, hide_popups: true);
				Eggs++;
			}
		}

		private void MaybeGroom(GameObject critter)
		{
			RanchableMonitor.Instance ranch = critter.GetSMI<RanchableMonitor.Instance>();
			bool picked = ranch != null && ranch.TargetRanchStation != null && ranch.TargetRanchStation.IsRunning();
			bool due = DueGrooming(critter) && RunningRanchStationInRoom();
			if ((picked || due) && outForGrooming.Count < MaxOutForGrooming)
			{
				outForGrooming.Add(critter);
				GroomingTrips++;
				Release(critter, picked ? "a ranch station picked it" : "due a grooming");
			}
		}

		private bool DueGrooming(GameObject critter)
		{
			return critter.GetSMI<RanchableMonitor.Instance>() != null && !HasEffect(critter, GroomedEffect);
		}

		private static bool HasEffect(GameObject go, string id)
		{
			Effects fx = go.GetComponent<Effects>();
			return fx != null && fx.HasEffect(id);
		}

		private bool RunningRanchStationInRoom()
		{
			CavityInfo cavity = Game.Instance.roomProber.GetCavityForCell(DoorCell);
			if (cavity == null)
			{
				return false;
			}
			foreach (KPrefabID b in cavity.buildings)
			{
				RanchStation.Instance station = b != null ? b.GetSMI<RanchStation.Instance>() : null;
				if (station != null && station.IsRunning())
				{
					return true;
				}
			}
			return false;
		}
	}
}
