using System;
using System.Collections.Generic;
using HarmonyLib;
using Klei.AI;
using Klei.CustomSettings;
using KSerialization;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// What a source building hands a duplicant who uses it for a need: the amount restored, in the need's own units.
	/// <paramref name="wanted"/> is the room left in the duplicant (Max - value); returning more than that is clamped.
	/// The callback owns the matter: it takes what it gives from the building's storage, so a mod that conserves mass
	/// does it here.
	/// </summary>
	public delegate float DuplicantNeedSupply(GameObject source, GameObject duplicant, float wanted);

	/// <summary>One building a need can be met at: its prefab id and the interact kanim a duplicant plays there.</summary>
	public sealed class DuplicantNeedSource
	{
		/// <summary>The building's prefab id, e.g. <c>"WashSink"</c>. A building that does not exist is skipped.</summary>
		public string BuildingId;

		/// <summary>The interact kanim, e.g. <c>"anim_interacts_washbasin_kanim"</c>. Null plays the Workable default.</summary>
		public string InteractAnim;

		public DuplicantNeedSource(string buildingId, string interactAnim)
		{
			BuildingId = buildingId;
			InteractAnim = interactAnim;
		}
	}

	/// <summary>
	/// A duplicant need a mod adds: an Amount that drains, two bands below it (low, then zero), what zero costs, and
	/// the buildings where a personal-needs chore refills it. Filled in at mod load and handed to
	/// <see cref="DuplicantNeeds.Register"/>. Every number is the mod's; the framework only runs the loop.
	///
	/// Standard duplicants only. The Amount goes on <c>MinionConfig</c>, so a bionic (<c>BionicMinionConfig</c>,
	/// which has no Calories or Bladder either) never gets one, which is Stationeers' <c>Entity.IsArtificial</c> skip.
	/// </summary>
	public sealed class DuplicantNeed
	{
		/// <summary>The Amount id, e.g. <c>"Hydration"</c>. Its delta attribute is <c>Id + "Delta"</c>.</summary>
		public string Id;

		/// <summary>The vitals name and tooltip.</summary>
		public string Name;
		public string Tooltip;

		/// <summary>The Amount's range is 0..Max. A duplicant first seen by this need starts at
		/// <see cref="Initial"/>, which covers new duplicants and a save from before the mod alike.</summary>
		public float Max = 100f;
		public float Initial = 100f;

		/// <summary>The vitals bar's unit. Mass reads kg.</summary>
		public GameUtil.UnitClass Unit = GameUtil.UnitClass.Mass;

		/// <summary>The vitals icon sprite.</summary>
		public string Icon = "ui_icon_bladder";

		/// <summary>Drain in need units per cycle (600 s), awake.</summary>
		public float LossPerCycle;

		/// <summary>The drain is multiplied by this while the duplicant carries <c>GameTags.Asleep</c>
		/// (Stationeers halves it in <c>Human</c>).</summary>
		public float SleepFactor = 1f;

		/// <summary>Below this the duplicant is in the low band: <see cref="LowEffectName"/> applies and the chore is
		/// wanted. At 0 the zero band applies instead.</summary>
		public float LowAt;

		public string LowEffectName;
		public string LowEffectTooltip;

		/// <summary>Modifiers carried by the low band's effect, as (attribute id, value).</summary>
		public List<KeyValuePair<string, float>> LowModifiers = new List<KeyValuePair<string, float>>();

		public string ZeroEffectName;
		public string ZeroEffectTooltip;

		/// <summary>Modifiers carried by the zero band's effect, e.g. <c>("HitPointsDelta", -0.02f)</c>.</summary>
		public List<KeyValuePair<string, float>> ZeroModifiers = new List<KeyValuePair<string, float>>();

		/// <summary>Cycles spent at 0 before the duplicant dies of <see cref="DeathName"/>; 0 never kills. The time
		/// at 0 is saved and resets the moment the need rises above 0.</summary>
		public float DeathAfterCycles;

		public string DeathName;
		public string DeathDescription;

		/// <summary>The chore's name, status line and tooltip, as ONI's chore types carry them.</summary>
		public string ChoreName;
		public string ChoreStatus;
		public string ChoreTooltip;

		/// <summary>Seconds a duplicant works at a source.</summary>
		public float WorkTime = 5f;

		/// <summary>The buildings this need is met at.</summary>
		public List<DuplicantNeedSource> Sources = new List<DuplicantNeedSource>();

		/// <summary>Required: what a source gives. See <see cref="DuplicantNeedSupply"/>.</summary>
		public DuplicantNeedSupply Supply;

		/// <summary>Optional: whether a source has anything to give right now. Null means always. A source without
		/// supply offers no chore, so no duplicant walks to an empty building.</summary>
		public Func<GameObject, bool> HasSupply;

		/// <summary>Optional: called once a second with what the drain took, in need units, for a mod that sends that
		/// matter somewhere (a bladder, say). Every fall of the value not made by a source counts as drain.</summary>
		public Action<GameObject, float> Drained;

		/// <summary>The mod's own option. Off by default: a need changes how a colony is played, so a player asks for
		/// it. A save whose playstyle is in <see cref="ForcedOnByPlaystyles"/> has it on regardless.</summary>
		public bool OptionOn;

		/// <summary><see cref="Playstyle.Id"/>s whose games always have this need on. The save's playstyle is read
		/// from its cluster's category (<c>CustomGameSettings.GetCurrentClusterLayout</c>), which the save keeps.</summary>
		public List<string> ForcedOnByPlaystyles = new List<string>();

		// Set by the framework.
		internal Amount Amount;
		internal Effect LowEffect;
		internal Effect ZeroEffect;
		internal Death Death;
		internal ChoreType ChoreType;
		internal Chore.Precondition WantsPrecondition;
		internal Game activeFor;
		internal bool activeValue;

		internal string DeltaId
		{
			get { return Id + "Delta"; }
		}
	}

	/// <summary>
	/// DUPLICANT NEEDS. A mod adds a need the way vanilla has Calories: an Amount on every standard
	/// duplicant, a drain, a low band and a zero band with their effects, death after a time at zero, and a
	/// personal-needs chore at the buildings that refill it. Mod 2's hydration is the first consumer; a second need
	/// is the same record with other numbers.
	///
	/// <b>The pieces are vanilla's.</b> The Amount is <c>Amounts.CreateAmount</c>, so it saves, shows in the vitals
	/// column and takes <c>AttributeModifier</c>s on its delta like any rate. The chore is a <c>WorkChore</c> at the
	/// source, built the way a toilet builds its use chore (<c>FlushToilet</c>: personal-needs class, ignores the
	/// schedule), on a chore type with Eat's priorities. The death is a <c>Death</c> resource and
	/// <c>DeathMonitor.Kill</c>, as starvation (<c>CalorieMonitor</c>).
	///
	/// <b>Off unless asked for.</b> A need runs only where <see cref="IsActive"/> is true: the mod's option, or a
	/// playstyle listed in <see cref="DuplicantNeed.ForcedOnByPlaystyles"/>. While inactive the Amount holds its
	/// value, nothing drains, no band applies and no chore is offered. The Amount is still on every duplicant,
	/// because Amounts are fixed at prefab time, before a save says which playstyle it is.
	///
	/// The per-need numbers are the consumer's.
	///
	/// Call <see cref="Register"/> and <see cref="Install"/> from <c>OnLoad</c>, before <c>Db.Initialize</c>.
	/// </summary>
	public static class DuplicantNeeds
	{
		private static readonly List<DuplicantNeed> needs = new List<DuplicantNeed>();
		private static readonly Dictionary<string, DuplicantNeed> byBuilding = new Dictionary<string, DuplicantNeed>();
		private static bool installed;
		private static bool dbBuilt;

		/// <summary>Every registered need, in registration order.</summary>
		public static IEnumerable<DuplicantNeed> Registered
		{
			get { return needs.ToArray(); }
		}

		/// <summary>
		/// Adds a need. Returns false and logs if the record is unusable, its id is taken, or Db is already built (the
		/// Amount could no longer reach the duplicant prefab). A building may serve one need; a second claim is
		/// refused for that building only.
		/// </summary>
		public static bool Register(DuplicantNeed need)
		{
			if (need == null || string.IsNullOrEmpty(need.Id) || need.Supply == null || need.Max <= 0f)
			{
				FrameworkLog.Error("DuplicantNeeds.Register: a need needs an Id, a Supply and a Max above 0.");
				return false;
			}
			if (dbBuilt)
			{
				FrameworkLog.Error("DuplicantNeeds.Register: '" + need.Id + "' came after Db.Initialize; register at OnLoad.");
				return false;
			}
			for (int i = 0; i < needs.Count; i++)
			{
				if (needs[i].Id == need.Id)
				{
					FrameworkLog.Error("DuplicantNeeds.Register: '" + need.Id + "' is already registered.");
					return false;
				}
			}
			need.Initial = Mathf.Clamp(need.Initial, 0f, need.Max);
			need.LowAt = Mathf.Clamp(need.LowAt, 0f, need.Max);
			needs.Add(need);
			foreach (DuplicantNeedSource source in need.Sources)
			{
				if (source == null || string.IsNullOrEmpty(source.BuildingId))
				{
					continue;
				}
				DuplicantNeed other;
				if (byBuilding.TryGetValue(source.BuildingId, out other))
				{
					FrameworkLog.Warn("DuplicantNeeds.Register: " + source.BuildingId + " already serves '" + other.Id
						+ "'; not a source of '" + need.Id + "'.");
					continue;
				}
				byBuilding[source.BuildingId] = need;
			}
			FrameworkLog.Info("DuplicantNeeds: '" + need.Id + "' registered, max " + need.Max + ", loss " + need.LossPerCycle
				+ "/cycle, " + need.Sources.Count + " source(s), option " + (need.OptionOn ? "on" : "off")
				+ (need.ForcedOnByPlaystyles.Count > 0 ? ", forced by " + string.Join(",", need.ForcedOnByPlaystyles.ToArray()) : ""));
			return true;
		}

		/// <summary>The need with this id, or null.</summary>
		public static DuplicantNeed Get(string id)
		{
			for (int i = 0; i < needs.Count; i++)
			{
				if (needs[i].Id == id)
				{
					return needs[i];
				}
			}
			return null;
		}

		/// <summary>Whether the need runs in the game now loaded: its option, or a forcing playstyle. Cached per
		/// <c>Game</c> instance, so a load re-reads it; false before a game exists.</summary>
		public static bool IsActive(DuplicantNeed need)
		{
			if (need == null || Game.Instance == null)
			{
				return false;
			}
			if (need.activeFor != Game.Instance)
			{
				bool forced = ForcedByPlaystyle(need);
				need.activeFor = Game.Instance;
				need.activeValue = need.OptionOn || forced;
				FrameworkLog.Info("DuplicantNeeds: '" + need.Id + "' " + (need.activeValue ? "ACTIVE" : "inactive")
					+ " in this game (option " + (need.OptionOn ? "on" : "off") + ", playstyle force " + (forced ? "yes" : "no") + ")");
			}
			return need.activeValue;
		}

		/// <summary>The need's AmountInstance on <paramref name="duplicant"/>, or null (a bionic, or not built yet).</summary>
		public static AmountInstance Lookup(DuplicantNeed need, GameObject duplicant)
		{
			return need != null && need.Amount != null && duplicant != null ? need.Amount.Lookup(duplicant) : null;
		}

		private static bool ForcedByPlaystyle(DuplicantNeed need)
		{
			if (need.ForcedOnByPlaystyles.Count == 0 || CustomGameSettings.Instance == null)
			{
				return false;
			}
			ProcGen.ClusterLayout layout = CustomGameSettings.Instance.GetCurrentClusterLayout();
			if (layout == null)
			{
				return false;
			}
			int category = (int)layout.clusterCategory;
			foreach (Playstyle playstyle in PlaystyleRegistry.Registered)
			{
				if (playstyle.ClusterCategory == category && need.ForcedOnByPlaystyles.Contains(playstyle.Id))
				{
					return true;
				}
			}
			return false;
		}

		/// <summary>Patches Db.Initialize, the duplicant prefab and building registration. Idempotent.</summary>
		public static void Install(Harmony harmony)
		{
			if (installed)
			{
				return;
			}
			installed = true;
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(Db), "Initialize", null, PatchKind.Postfix,
				typeof(DuplicantNeeds), nameof(DbInitializePostfix));
			PatchTable.Declare(harmony.Id, typeof(MinionConfig), nameof(MinionConfig.GetAmounts), null,
				PatchKind.Postfix, typeof(DuplicantNeeds), nameof(GetAmountsPostfix));
			PatchTable.Declare(harmony.Id, typeof(MinionConfig), nameof(MinionConfig.CreatePrefab), null,
				PatchKind.Postfix, typeof(DuplicantNeeds), nameof(CreatePrefabPostfix));
			PatchTable.Declare(harmony.Id, typeof(Assets), nameof(Assets.AddBuildingDef), null,
				PatchKind.Postfix, typeof(DuplicantNeeds), nameof(AddBuildingDefPostfix));
		}

		private static void DbInitializePostfix()
		{
			dbBuilt = true;
			foreach (DuplicantNeed need in needs)
			{
				try
				{
					Build(need);
				}
				catch (Exception e)
				{
					need.Amount = null;
					FrameworkLog.Error("DuplicantNeeds: building '" + need.Id + "' failed; the need is off: " + e);
				}
			}
		}

		// The Amount, both band effects, the death and the chore type, into the current Db.
		private static void Build(DuplicantNeed need)
		{
			string upper = need.Id.ToUpperInvariant();
			// CreateAmount reads the delta's name and description with a bare Strings.Get.
			Strings.Add("STRINGS.DUPLICANTS.STATS." + upper + ".NAME", need.Name ?? need.Id);
			Strings.Add("STRINGS.DUPLICANTS.STATS." + upper + ".TOOLTIP", need.Tooltip ?? "");
			Strings.Add("STRINGS.DUPLICANTS.ATTRIBUTES." + upper + "DELTA.NAME", need.Name ?? need.Id);
			Strings.Add("STRINGS.DUPLICANTS.ATTRIBUTES." + upper + "DELTA.DESC", need.Tooltip ?? "");

			Amount amount = Db.Get().Amounts.CreateAmount(need.Id, 0f, need.Max, show_max: true, Units.Flat, 0.01f,
				show_in_ui: true, "STRINGS.DUPLICANTS", need.Icon, null, "mod_bladder");
			amount.SetDisplayer(new StandardAmountDisplayer(need.Unit, GameUtil.TimeSlice.PerCycle));

			Effect low = new Effect(need.Id + "Low", need.LowEffectName ?? need.Id, need.LowEffectTooltip ?? "", 0f,
				show_in_ui: true, trigger_floating_text: true, is_bad: true);
			foreach (KeyValuePair<string, float> m in need.LowModifiers)
			{
				low.Add(new AttributeModifier(m.Key, m.Value, low.Name));
			}
			Db.Get().effects.Add(low);

			Effect zero = new Effect(need.Id + "Zero", need.ZeroEffectName ?? need.Id, need.ZeroEffectTooltip ?? "", 0f,
				show_in_ui: true, trigger_floating_text: true, is_bad: true);
			foreach (KeyValuePair<string, float> m in need.ZeroModifiers)
			{
				zero.Add(new AttributeModifier(m.Key, m.Value, zero.Name));
			}
			Db.Get().effects.Add(zero);

			Death death = null;
			if (need.DeathAfterCycles > 0f)
			{
				death = new Death(need.Id + "Death", Db.Get().Deaths, need.DeathName ?? need.Id,
					need.DeathDescription ?? "", "dead_on_back", "dead_on_back");
			}

			// Eat's priorities, so a need competes the way hunger does. Constructed rather than added through
			// ChoreTypes.Add, which is private and would hand a late type the lowest implicit priority.
			ChoreType eat = Db.Get().ChoreTypes.Eat;
			ChoreType chore = new ChoreType(need.Id + "Need", Db.Get().ChoreTypes, new string[0], "",
				need.ChoreName ?? need.Id, need.ChoreStatus ?? need.ChoreName ?? need.Id, need.ChoreTooltip ?? "",
				new Tag[0], eat.priority, eat.explicitPriority);
			chore.interruptPriority = eat.interruptPriority;

			DuplicantNeed captured = need;
			need.WantsPrecondition = new Chore.Precondition
			{
				id = "Wants" + need.Id,
				description = need.ChoreName ?? need.Id,
				fn = delegate(ref Chore.Precondition.Context context, object data)
				{
					DuplicantNeedMonitor monitor = context.consumerState.gameObject.GetComponent<DuplicantNeedMonitor>();
					return monitor != null && monitor.Wants(captured);
				},
				canExecuteOnAnyThread = false
			};

			need.Amount = amount;
			need.LowEffect = low;
			need.ZeroEffect = zero;
			need.Death = death;
			need.ChoreType = chore;
		}

		private static void GetAmountsPostfix(ref string[] __result)
		{
			if (__result == null)
			{
				return;
			}
			foreach (DuplicantNeed need in needs)
			{
				if (need.Amount != null && Array.IndexOf(__result, need.Id) < 0)
				{
					__result = __result.Append(new[] { need.Id });
				}
			}
		}

		// At prefab time: a component added to a spawned duplicant never gets OnSpawn, and ISim1000ms registers there.
		private static void CreatePrefabPostfix(GameObject __result)
		{
			if (__result == null)
			{
				return;
			}
			foreach (DuplicantNeed need in needs)
			{
				if (need.Amount != null)
				{
					__result.AddOrGet<DuplicantNeedMonitor>();
					return;
				}
			}
		}

		private static void AddBuildingDefPostfix(BuildingDef def)
		{
			DuplicantNeed need;
			if (def == null || def.BuildingComplete == null)
			{
				return;
			}
			// A registered copy of a source is a source too (PrefabAliases): Mod 3's lander Water Cooler
			// is Mod3LanderWaterCooler, and matching the exact id alone would leave the crew with no Drink chore.
			// Mod 3 registers the alias before the copy's def is added, so it resolves here.
			string id = def.PrefabID;
			if (!byBuilding.TryGetValue(id, out need) && PrefabAliases.TryGetBase(id, out string baseId))
			{
				id = baseId;
				byBuilding.TryGetValue(id, out need);
			}
			if (need == null || need.Amount == null)
			{
				return;
			}
			DuplicantNeedSourceWorkable workable = def.BuildingComplete.AddOrGet<DuplicantNeedSourceWorkable>();
			workable.NeedId = need.Id;
			foreach (DuplicantNeedSource source in need.Sources)
			{
				if (source != null && source.BuildingId == id)
				{
					workable.InteractAnim = source.InteractAnim;
				}
			}
			FrameworkLog.Info("DuplicantNeeds: " + def.PrefabID + " is a source of '" + need.Id + "'");
		}

		/// <summary>A duplicant completed a source: what the need's Supply gives, clamped to the room left.</summary>
		internal static void Satisfy(DuplicantNeed need, GameObject source, GameObject duplicant)
		{
			DuplicantNeedMonitor monitor = duplicant != null ? duplicant.GetComponent<DuplicantNeedMonitor>() : null;
			AmountInstance amount = Lookup(need, duplicant);
			if (monitor == null || amount == null || !IsActive(need))
			{
				return;
			}
			float wanted = Mathf.Max(0f, need.Max - amount.value);
			float given = 0f;
			try
			{
				given = Mathf.Clamp(need.Supply(source, duplicant, wanted), 0f, wanted);
			}
			catch (Exception e)
			{
				FrameworkLog.Error("DuplicantNeeds: '" + need.Id + "' Supply threw at " + source.name + ": " + e);
			}
			monitor.Restore(need, given);
		}
	}

	/// <summary>
	/// One standard duplicant's needs, once a second: the drain (halved or otherwise while asleep), the band
	/// effects, the time at zero and the death. Saved: which needs have been seeded with their Initial, and the time
	/// spent at zero; the values themselves are the AmountInstances'. On a save loaded without the framework the
	/// component is skipped whole (SaveLoadRoot skips a component it has no type for).
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public sealed class DuplicantNeedMonitor : KMonoBehaviour, ISim1000ms
	{
		[Serialize] private List<string> seeded = new List<string>();
		[Serialize] private List<string> zeroIds = new List<string>();
		[Serialize] private List<float> zeroSeconds = new List<float>();

		private sealed class Slot
		{
			internal DuplicantNeed Need;
			internal AmountInstance Amount;
			internal AttributeModifier Drain;
			internal float Last;
			internal int Band = -1;
		}

		private readonly List<Slot> slots = new List<Slot>();
		private Klei.AI.Effects effects;
		private KPrefabID prefabId;
		private bool failed;

		protected override void OnSpawn()
		{
			base.OnSpawn();
			try
			{
				effects = GetComponent<Klei.AI.Effects>();
				prefabId = GetComponent<KPrefabID>();
				Klei.AI.Attributes attributes = this.GetAttributes();
				if (zeroIds.Count != zeroSeconds.Count)
				{
					zeroIds.Clear();
					zeroSeconds.Clear();
				}
				foreach (DuplicantNeed need in DuplicantNeeds.Registered)
				{
					AmountInstance amount = DuplicantNeeds.Lookup(need, gameObject);
					if (amount == null)
					{
						continue;
					}
					if (!seeded.Contains(need.Id))
					{
						amount.SetValue(need.Initial);
						seeded.Add(need.Id);
					}
					Slot slot = new Slot { Need = need, Amount = amount, Last = amount.value };
					slot.Drain = new AttributeModifier(need.DeltaId, 0f, need.Name ?? need.Id);
					attributes.Add(slot.Drain);
					slots.Add(slot);
				}
			}
			catch (Exception e)
			{
				failed = true;
				FrameworkLog.Error("DuplicantNeedMonitor: spawn failed on " + name + ": " + e);
			}
		}

		public void Sim1000ms(float dt)
		{
			if (failed)
			{
				return;
			}
			try
			{
				for (int i = 0; i < slots.Count; i++)
				{
					Tick(slots[i], dt);
				}
			}
			catch (Exception e)
			{
				failed = true;
				FrameworkLog.Error("DuplicantNeedMonitor: tick failed on " + name + "; monitor stopped: " + e);
			}
		}

		/// <summary>Whether this duplicant wants a source of <paramref name="need"/>: it runs here and the value is
		/// below the need's LowAt.</summary>
		public bool Wants(DuplicantNeed need)
		{
			if (failed || !DuplicantNeeds.IsActive(need))
			{
				return false;
			}
			for (int i = 0; i < slots.Count; i++)
			{
				if (slots[i].Need == need)
				{
					return slots[i].Amount.value < need.LowAt;
				}
			}
			return false;
		}

		/// <summary>Raise the need by what a source gave and settle the band now, so the low effect drops as the
		/// chore completes rather than a second later.</summary>
		internal void Restore(DuplicantNeed need, float given)
		{
			for (int i = 0; i < slots.Count; i++)
			{
				Slot slot = slots[i];
				if (slot.Need != need)
				{
					continue;
				}
				// The second so far is drain at the old value; book it before the value moves.
				Account(slot);
				if (given > 0f)
				{
					slot.Amount.ApplyDelta(given);
				}
				slot.Last = slot.Amount.value;
				Settle(slot);
				return;
			}
		}

		private void Tick(Slot slot, float dt)
		{
			DuplicantNeed need = slot.Need;
			if (!DuplicantNeeds.IsActive(need))
			{
				slot.Drain.SetValue(0f);
				slot.Last = slot.Amount.value;
				ClearBand(slot);
				return;
			}
			float rate = need.LossPerCycle / 600f;
			if (prefabId != null && prefabId.HasTag(GameTags.Asleep))
			{
				rate *= need.SleepFactor;
			}
			slot.Drain.SetValue(-rate);
			Account(slot);
			Settle(slot);

			if (need.Death == null)
			{
				return;
			}
			int z = zeroIds.IndexOf(need.Id);
			if (slot.Amount.value > 0f)
			{
				if (z >= 0)
				{
					zeroIds.RemoveAt(z);
					zeroSeconds.RemoveAt(z);
				}
				return;
			}
			if (z < 0)
			{
				zeroIds.Add(need.Id);
				zeroSeconds.Add(0f);
				z = zeroIds.Count - 1;
			}
			zeroSeconds[z] += dt;
			if (zeroSeconds[z] >= need.DeathAfterCycles * 600f)
			{
				DeathMonitor.Instance death = gameObject.GetSMI<DeathMonitor.Instance>();
				if (death != null && !death.IsDead())
				{
					FrameworkLog.Info("DuplicantNeeds: " + name + " died of '" + need.Id + "' after " + zeroSeconds[z] + " s at 0");
					death.Kill(need.Death);
				}
			}
		}

		// Every fall since the last look is drain; hand it to the need's Drained.
		private void Account(Slot slot)
		{
			float now = slot.Amount.value;
			float fell = slot.Last - now;
			slot.Last = now;
			if (fell > 0f && slot.Need.Drained != null)
			{
				slot.Need.Drained(gameObject, fell);
			}
		}

		private void Settle(Slot slot)
		{
			if (!DuplicantNeeds.IsActive(slot.Need))
			{
				return;
			}
			float v = slot.Amount.value;
			int band = v <= 0f ? 2 : v < slot.Need.LowAt ? 1 : 0;
			if (band == slot.Band || effects == null)
			{
				return;
			}
			slot.Band = band;
			SetEffect(slot.Need.LowEffect, band == 1);
			SetEffect(slot.Need.ZeroEffect, band == 2);
		}

		private void ClearBand(Slot slot)
		{
			if (slot.Band <= 0 || effects == null)
			{
				slot.Band = slot.Band < 0 ? -1 : 0;
				return;
			}
			slot.Band = 0;
			SetEffect(slot.Need.LowEffect, false);
			SetEffect(slot.Need.ZeroEffect, false);
		}

		private void SetEffect(Effect effect, bool on)
		{
			if (effect == null)
			{
				return;
			}
			if (on)
			{
				effects.Add(effect, should_save: false);
			}
			else if (effects.HasEffect(effect.Id))
			{
				effects.Remove(effect.Id);
			}
		}
	}

	/// <summary>
	/// The source half: on each source building, one personal-needs chore at a time for a duplicant who wants the
	/// need, offered only while the need runs in this game and the building has supply. Built as a toilet builds its
	/// use chore (<c>FlushToilet</c>).
	/// </summary>
	public sealed class DuplicantNeedSourceWorkable : Workable, ISim1000ms
	{
		/// <summary>Set on the prefab by <see cref="DuplicantNeeds"/>.</summary>
		public string NeedId;
		public string InteractAnim;

		private DuplicantNeed need;
		private Chore chore;

		protected override void OnPrefabInit()
		{
			base.OnPrefabInit();
			need = DuplicantNeeds.Get(NeedId);
			if (need != null)
			{
				SetWorkTime(need.WorkTime);
			}
			showProgressBar = true;
			resetProgressOnStop = true;
			synchronizeAnims = false;
			if (!string.IsNullOrEmpty(InteractAnim))
			{
				KAnimFile anim = Assets.GetAnim(InteractAnim);
				if (anim != null)
				{
					overrideAnims = new[] { anim };
				}
			}
		}

		protected override void OnCleanUp()
		{
			CancelChore("cleanup");
			base.OnCleanUp();
		}

		public void Sim1000ms(float dt)
		{
			if (need == null)
			{
				need = DuplicantNeeds.Get(NeedId);
				if (need != null)
				{
					SetWorkTime(need.WorkTime);
				}
			}
			if (need == null || need.ChoreType == null)
			{
				return;
			}
			bool offer = DuplicantNeeds.IsActive(need) && (need.HasSupply == null || need.HasSupply(gameObject));
			if (!offer)
			{
				if (chore != null && worker == null)
				{
					CancelChore("no supply");
				}
				return;
			}
			if (chore == null || chore.isComplete)
			{
				WorkChore<DuplicantNeedSourceWorkable> work = new WorkChore<DuplicantNeedSourceWorkable>(need.ChoreType, this,
					null, run_until_complete: true, null, null, OnChoreEnd, allow_in_red_alert: true, null,
					ignore_schedule_block: true, only_when_operational: false, null, is_preemptable: false,
					allow_in_context_menu: false, allow_prioritization: false, PriorityScreen.PriorityClass.personalNeeds, 5,
					ignore_building_assignment: true, add_to_daily_report: false);
				work.AddPrecondition(need.WantsPrecondition);
				chore = work;
			}
		}

		private void OnChoreEnd(Chore ended)
		{
			if (chore == ended)
			{
				chore = null;
			}
		}

		private void CancelChore(string reason)
		{
			if (chore != null)
			{
				chore.Cancel(reason);
				chore = null;
			}
		}

		protected override void OnCompleteWork(WorkerBase worker)
		{
			base.OnCompleteWork(worker);
			if (need != null && worker != null)
			{
				DuplicantNeeds.Satisfy(need, gameObject, worker.gameObject);
			}
		}
	}
}
